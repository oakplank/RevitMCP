using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private sealed class FamilyFailureAbort : IFailuresPreprocessor
    {
        internal string? Failure { get; private set; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            if (accessor.GetSeverity() == FailureSeverity.None) return FailureProcessingResult.Continue;
            Failure = string.Join("\n", accessor.GetFailureMessages()
                .OrderByDescending(m => m.GetSeverity()).Take(5)
                .Select(m => $"{m.GetSeverity()} {m.GetDescriptionText()} [{string.Join(", ", m.GetFailingElementIds().Take(10).Select(id => id.Value))}]"));
            return FailureProcessingResult.ProceedWithRollBack;
        }
    }

    internal sealed record TagUsageSummary(
        int TotalInstances,
        int PinnedCount,
        int GroupedCount,
        string? LongestTagText,
        int AffectedViewCount,
        object[] AffectedViews,
        int AffectedSheetCount,
        object[] AffectedSheets)
    {
        internal object ToPayload() => new
        {
            total_tag_instances = TotalInstances,
            pinned_count = PinnedCount,
            grouped_count = GroupedCount,
            longest_tag_text = LongestTagText,
            affected_view_count = AffectedViewCount,
            affected_views = AffectedViews,
            affected_sheet_count = AffectedSheetCount,
            affected_sheets = AffectedSheets
        };
    }

    private sealed record PreparedTagEdit(
        long SourceFamilyId,
        string SourceFamilyName,
        string TargetFamilyName,
        bool IsClone,
        bool OverwriteExisting,
        bool OverwriteParameterValues,
        long[] ApplyToTagIds,
        object[] TextStylesBefore,
        object[] TextStylesAfter,
        int ScaledCurveCount,
        string[] UpdatedFamilyParameters,
        TagUsageSummary SourceUsage);

    private static TagUsageSummary CollectTagUsage(Document doc, HashSet<long> symbolIds,
        Dictionary<long, int>? perSymbolCounts, CancellationToken token)
    {
        int total = 0, pinned = 0, grouped = 0;
        string? longest = null;
        var byView = new Dictionary<long, int>();

        void Tally(Element tag)
        {
            long typeId = tag.GetTypeId().Value;
            if (!symbolIds.Contains(typeId)) return;
            total++;
            if (perSymbolCounts != null)
                perSymbolCounts[typeId] = perSymbolCounts.GetValueOrDefault(typeId) + 1;
            if (tag.Pinned) pinned++;
            if (tag.GroupId != ElementId.InvalidElementId) grouped++;
            long vid = tag.OwnerViewId.Value;
            if (vid > 0) byView[vid] = byView.GetValueOrDefault(vid) + 1;
            var text = SafeTagText(tag);
            if (!string.IsNullOrEmpty(text) && (longest == null || text.Length > longest.Length))
                longest = text;
        }

        using (var indep = new FilteredElementCollector(doc).OfClass(typeof(IndependentTag)))
            foreach (Element tag in indep) { token.ThrowIfCancellationRequested(); Tally(tag); }
        using (var spatial = new FilteredElementCollector(doc).OfClass(typeof(SpatialElementTag)))
            foreach (Element tag in spatial) { token.ThrowIfCancellationRequested(); Tally(tag); }

        var affectedViews = byView.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(50)
            .Select(p => new { view_id = p.Key, view_name = doc.GetElement(new ElementId(p.Key))?.Name, count = p.Value })
            .ToArray<object>();

        var sheetRows = new List<(long Id, string? Number, string? Name)>();
        if (byView.Count > 0)
        {
            using var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet));
            foreach (ViewSheet sheet in sheets)
            {
                token.ThrowIfCancellationRequested();
                if (sheet.IsPlaceholder) continue;
                bool matches = false;
                foreach (var placedId in sheet.GetAllPlacedViews())
                    if (byView.ContainsKey(placedId.Value)) { matches = true; break; }
                if (matches) sheetRows.Add((sheet.Id.Value, sheet.SheetNumber, sheet.Name));
            }
        }
        sheetRows.Sort((a, b) => string.Compare(a.Number, b.Number, StringComparison.OrdinalIgnoreCase));
        var affectedSheets = sheetRows.Take(50)
            .Select(s => new { sheet_id = s.Id, sheet_number = s.Number, sheet_name = s.Name })
            .ToArray<object>();

        return new TagUsageSummary(total, pinned, grouped, longest,
            byView.Count, affectedViews, sheetRows.Count, affectedSheets);
    }

    private static object ReadTextStyleInfo(TextElementType textType, IReadOnlyList<long>? usedByIds = null)
    {
        double? sizeFt = textType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble();
        double? widthScale = textType.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.AsDouble();
        string? font = textType.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString();
        int? bold = textType.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD)?.AsInteger();
        int? italic = textType.get_Parameter(BuiltInParameter.TEXT_STYLE_ITALIC)?.AsInteger();
        int? bg = textType.get_Parameter(BuiltInParameter.TEXT_BACKGROUND)?.AsInteger();
        int? border = textType.get_Parameter(BuiltInParameter.TEXT_BOX_VISIBILITY)?.AsInteger();
        return new
        {
            type_id = textType.Id.Value,
            name = textType.Name,
            text_size_mm = sizeFt.HasValue ? Math.Round(sizeFt.Value * PaperMm, 4) : (double?)null,
            font,
            width_factor = widthScale.HasValue ? Math.Round(widthScale.Value, 4) : (double?)null,
            bold = bold.HasValue ? bold.Value != 0 : (bool?)null,
            italic = italic.HasValue ? italic.Value != 0 : (bool?)null,
            opaque_background = bg.HasValue ? bg.Value == (int)TextElementBackground.TBGR_OPAQUE : (bool?)null,
            show_text_border = border.HasValue ? border.Value != 0 : (bool?)null,
            used_by_element_ids = usedByIds
        };
    }

    private static (List<string> Blockers, int DetailCurveCount, int FilledRegionCount,
        int DimensionCount, int LockedOrLabeledDimensions, int NestedFamilyCount, string[] NestedFamilyNames)
        AnalyzeTagFamilyGeometry(Document familyDoc, CancellationToken token)
    {
        int detailCurves = 0, filledRegions = 0, dimensions = 0, lockedOrLabeled = 0;
        var nestedNames = new List<string>();
        using (var curves = new FilteredElementCollector(familyDoc).OfClass(typeof(CurveElement)).WhereElementIsNotElementType())
            foreach (CurveElement ce in curves)
            {
                token.ThrowIfCancellationRequested();
                if (ce is DetailCurve) detailCurves++;
            }
        using (var regions = new FilteredElementCollector(familyDoc).OfClass(typeof(FilledRegion)).WhereElementIsNotElementType())
            filledRegions = regions.GetElementCount();
        using (var dims = new FilteredElementCollector(familyDoc).OfClass(typeof(Dimension)).WhereElementIsNotElementType())
        {
            foreach (Dimension d in dims)
            {
                token.ThrowIfCancellationRequested();
                dimensions++;
                bool locked = false;
                try { locked = d.IsLocked; } catch (Exception e) when (RecoverableReadError(e)) { }
                bool labeled = false;
                try { labeled = d.FamilyLabel != null; } catch (Exception e) when (RecoverableReadError(e)) { }
                if (locked || labeled) lockedOrLabeled++;
            }
        }
        using (var nested = new FilteredElementCollector(familyDoc).OfClass(typeof(FamilyInstance)).WhereElementIsNotElementType())
        {
            foreach (FamilyInstance fi in nested)
            {
                token.ThrowIfCancellationRequested();
                string label = fi.Symbol?.FamilyName ?? fi.Name;
                if (!nestedNames.Contains(label, StringComparer.OrdinalIgnoreCase))
                    nestedNames.Add(label);
            }
        }

        var blockers = new List<string>();
        if (lockedOrLabeled > 0)
            blockers.Add($"locked_or_labeled_dimensions: {lockedOrLabeled} constrained dimension(s) control geometry; use family_parameters or text-only resize.");
        if (filledRegions > 0)
            blockers.Add($"masking_or_filled_regions: {filledRegions} filled/masking region(s) cannot be safely resized in place without losing draw order or edge styles.");
        if (nestedNames.Count > 0)
            blockers.Add($"nested_annotation_families: {nestedNames.Count} nested family instance(s) ({string.Join(", ", nestedNames.Take(5))}) cannot be uniformly scaled.");

        return (blockers, detailCurves, filledRegions, dimensions, lockedOrLabeled, nestedNames.Count, nestedNames.ToArray());
    }

    private static void CloseTemporaryFamilyDoc(Document? familyDoc)
    {
        if (familyDoc == null || !familyDoc.IsValidObject) return;
        bool closed = familyDoc.Close(false);
        if (!closed)
            throw new InvalidOperationException("Revit or another add-in cancelled closing the temporary tag family document.");
    }

    private static object InspectTagLayout(Document doc, Family family, bool isTagFamily, CancellationToken token)
    {
        if (!isTagFamily)
            return new { supported = false, reason = "Family is not a tag category." };
        if (doc.IsFamilyDocument || !family.IsEditable || family.IsInPlace)
            return new { supported = false, reason = "Family is not an editable loaded tag family." };
        if (doc.IsModifiable || doc.IsReadOnly)
            return new { supported = false, reason = "Cannot open tag family while the project document is modifiable or read-only." };

        Document? familyDoc = null;
        try
        {
            familyDoc = doc.EditFamily(family);
            if (familyDoc == null)
                return new { supported = false, reason = "Revit did not open the tag family document." };

            var textTypes = new FilteredElementCollector(familyDoc).OfClass(typeof(TextElementType))
                .Cast<TextElementType>().OrderBy(t => t.Id.Value).ToArray();
            var textTypeIdSet = textTypes.Select(t => t.Id.Value).ToHashSet();
            var usedBy = textTypes.ToDictionary(t => t.Id.Value, _ => new List<long>());

            var labelRows = new List<object>();
            using (var elements = new FilteredElementCollector(familyDoc).WhereElementIsNotElementType())
            {
                foreach (Element element in elements)
                {
                    token.ThrowIfCancellationRequested();
                    long tid = element.GetTypeId().Value;
                    bool isTextElem = element is TextElement;
                    bool isKnownTextType = textTypeIdSet.Contains(tid);
#if !REVIT2025
                    bool isAnnotationLabel = element is AnnotationLabel;
#else
                    bool isAnnotationLabel = false;
#endif
                    if (!isTextElem && !isKnownTextType && !isAnnotationLabel) continue;
                    if (usedBy.TryGetValue(tid, out var list)) list.Add(element.Id.Value);

                    var te = element as TextElement;
                    string kind = element is TextNote ? "text_note" : "label";
                    object? bindings = null;
#if !REVIT2025
                    if (element is AnnotationLabel annLabel)
                    {
                        try
                        {
                            var formatting = annLabel.GetParameterFormatting();
                            bindings = formatting.Select(f =>
                            {
                                Definition? def = null;
                                try { def = f.GetParameterDefinition(familyDoc); }
                                catch (Exception e) when (RecoverableReadError(e)) { }
                                return new
                                {
                                    parameter_id = def is InternalDefinition idf ? (long?)idf.Id.Value : null,
                                    parameter_name = def?.Name,
                                    prefix = f.Prefix,
                                    suffix = f.Suffix,
                                    leading_spaces = f.LeadingSpaces,
                                    leading_line_break = f.LeadingLineBreak,
                                    sample_text = f.SampleText
                                };
                            }).ToArray();
                        }
                        catch (Exception e) when (RecoverableReadError(e)) { }
                    }
#endif
                    double? widthMm = null, minWidthMm = null, maxWidthMm = null;
                    bool? wrapping = null;
                    double[]? coordMm = null;
                    if (te != null)
                    {
                        try
                        {
                            widthMm = Math.Round(te.Width * PaperMm, 3);
                            minWidthMm = Math.Round(te.GetMinimumAllowedWidth() * PaperMm, 3);
                            maxWidthMm = Math.Round(te.GetMaximumAllowedWidth() * PaperMm, 3);
                            wrapping = te.IsTextWrappingActive;
                            coordMm = [Math.Round(te.Coord.X * PaperMm, 3), Math.Round(te.Coord.Y * PaperMm, 3), Math.Round(te.Coord.Z * PaperMm, 3)];
                        }
                        catch (Exception e) when (RecoverableReadError(e)) { }
                    }

                    labelRows.Add(new
                    {
                        element_id = element.Id.Value,
                        kind,
                        text_type_id = tid > 0 ? (long?)tid : null,
                        text_type_name = textTypes.FirstOrDefault(t => t.Id.Value == tid)?.Name,
                        sample_text = te?.Text?.TrimEnd('\r', '\n'),
                        width_mm = widthMm,
                        min_allowed_width_mm = minWidthMm,
                        max_allowed_width_mm = maxWidthMm,
                        is_wrapping = wrapping,
                        coord_mm = coordMm,
                        parameter_bindings = bindings
                    });
                }
            }

            var geo = AnalyzeTagFamilyGeometry(familyDoc, token);
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            using (var curves = new FilteredElementCollector(familyDoc).OfClass(typeof(CurveElement)).WhereElementIsNotElementType())
            {
                foreach (CurveElement ce in curves)
                {
                    if (ce is not DetailCurve dc || dc.GeometryCurve is not { } curve) continue;
                    foreach (var pt in curve.Tessellate())
                    {
                        minX = Math.Min(minX, pt.X); maxX = Math.Max(maxX, pt.X);
                        minY = Math.Min(minY, pt.Y); maxY = Math.Max(maxY, pt.Y);
                    }
                }
            }
            object? borderBoundsMm = double.IsFinite(minX)
                ? new
                {
                    min_x_mm = Math.Round(minX * PaperMm, 3), max_x_mm = Math.Round(maxX * PaperMm, 3),
                    min_y_mm = Math.Round(minY * PaperMm, 3), max_y_mm = Math.Round(maxY * PaperMm, 3),
                    width_mm = Math.Round((maxX - minX) * PaperMm, 3),
                    height_mm = Math.Round((maxY - minY) * PaperMm, 3)
                }
                : null;

            var familyParams = new List<object>();
            var familyTypes = new List<string>();
            if (familyDoc.FamilyManager is { } fm)
            {
                foreach (FamilyType ft in fm.Types)
                    if (!string.IsNullOrWhiteSpace(ft.Name)) familyTypes.Add(ft.Name);
                foreach (FamilyParameter fp in fm.Parameters)
                {
                    if (fp.IsReadOnly || fp.IsDeterminedByFormula) continue;
                    var dt = fp.Definition.GetDataType();
                    familyParams.Add(new
                    {
                        name = fp.Definition.Name,
                        storage_type = fp.StorageType.ToString(),
                        data_type = dt.TypeId,
                        is_instance = fp.IsInstance,
                        is_shared = fp.IsShared
                    });
                }
            }

            return new
            {
                supported = true,
                label_bindings_api =
#if !REVIT2025
                    "read_only_2027",
#else
                    "unavailable_2025",
#endif
                text_types = textTypes.Select(t => ReadTextStyleInfo(t, usedBy[t.Id.Value])).ToArray(),
                labels = labelRows.ToArray(),
                detail_curve_count = geo.DetailCurveCount,
                border_bounds_mm = borderBoundsMm,
                filled_region_count = geo.FilledRegionCount,
                dimension_count = geo.DimensionCount,
                locked_or_labeled_dimensions = geo.LockedOrLabeledDimensions,
                nested_family_count = geo.NestedFamilyCount,
                nested_family_names = geo.NestedFamilyNames,
                border_scale_supported = geo.Blockers.Count == 0 && geo.DetailCurveCount > 0,
                geometry_scaling_blockers = geo.Blockers.ToArray(),
                family_types = familyTypes.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray(),
                writable_family_parameters = familyParams.ToArray()
            };
        }
        finally
        {
            CloseTemporaryFamilyDoc(familyDoc);
        }
    }

    private static bool IsInstalledFont(string fontName)
    {
        foreach (var family in System.Windows.Media.Fonts.SystemFontFamilies)
        {
            if (family.Source.Equals(fontName, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var localized in family.FamilyNames.Values)
                if (localized.Equals(fontName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static PreparedBimEdit PrepareEditTagFamily(Document doc, JsonElement args, CancellationToken token)
    {
        if (doc.IsFamilyDocument) throw new ArgumentException("Open a project to edit loaded tag families.");
        if (doc.IsModifiable || doc.IsReadOnly)
            throw new InvalidOperationException("Cannot prepare tag family edit while project document is modifiable or read-only.");

        Family sourceFamily;
        if (args.TryGetProperty("type_id", out _))
            sourceFamily = Required<FamilySymbol>(doc, args, "type_id").Family;
        else
            sourceFamily = Required<Family>(doc, args, "family_id");

        var category = sourceFamily.FamilyCategory ?? sourceFamily.Category;
        var sourceSymbols = sourceFamily.GetFamilySymbolIds().Select(id => doc.GetElement(id)).OfType<FamilySymbol>().ToArray();
        bool isTag = category?.IsTagCategory == true || sourceSymbols.Any(s => s.Category?.IsTagCategory == true);
        if (!isTag)
            throw new ArgumentException($"Family '{sourceFamily.Name}' ({category?.Name ?? "unknown"}) is not a tag family.");
        if (!sourceFamily.IsEditable || sourceFamily.IsInPlace)
            throw new ArgumentException($"Tag family '{sourceFamily.Name}' is not editable.");

        string? saveAsName = Text(args, "save_as_name")?.Trim();
        bool isClone = !string.IsNullOrEmpty(saveAsName);
        bool overwrite = Flag(args, "overwrite_existing");
        bool overwriteValues = Flag(args, "overwrite_parameter_values");
        string targetFamilyName = isClone ? saveAsName! : sourceFamily.Name;

        if (isClone && FindFamilyByName(doc, targetFamilyName) != null)
            throw new ArgumentException($"A family named '{targetFamilyName}' already exists in this project. Choose a unique save_as_name.");

        if (overwrite && doc.IsWorkshared)
        {
            var checkout = WorksharingUtils.GetCheckoutStatus(doc, sourceFamily.Id, out string owner);
            if (checkout == CheckoutStatus.OwnedByOtherUser)
                throw new InvalidOperationException($"Tag family '{sourceFamily.Name}' is owned by another user ('{owner}') in this workshared model.");
        }

        string? wantedFont = Text(args, "font")?.Trim();
        if (wantedFont != null && !IsInstalledFont(wantedFont))
            throw new ArgumentException($"Font '{wantedFont}' is not installed on this machine. Choose an installed system font to avoid silent font substitution.");

        var sourceSymbolIds = sourceSymbols.Select(s => s.Id.Value).ToHashSet();
        var applyTagIds = args.TryGetProperty("apply_to_tag_ids", out _) ? Ids(args, "apply_to_tag_ids").Distinct().ToArray() : [];
        foreach (long tagId in applyTagIds)
        {
            var elem = doc.GetElement(new ElementId(tagId))
                ?? throw new ArgumentException($"apply_to_tag_ids element {tagId} was not found.");
            if (elem is not (IndependentTag or SpatialElementTag))
                throw new ArgumentException($"Element {tagId} is not a tag.");
            if (elem.Pinned)
                throw new ArgumentException($"Tag {tagId} is pinned and cannot be reassigned.");
            if (!sourceSymbolIds.Contains(elem.GetTypeId().Value))
                throw new ArgumentException($"Tag {tagId} does not belong to source tag family '{sourceFamily.Name}'.");
        }

        var usage = CollectTagUsage(doc, sourceSymbolIds, null, token);

        double? textSizeMm = args.TryGetProperty("text_size_mm", out var ts) ? ts.GetDouble() : null;
        double? widthFactor = args.TryGetProperty("width_factor", out var wf) ? wf.GetDouble() : null;
        double? wrapWidthMm = args.TryGetProperty("wrap_width_mm", out var ww) ? ww.GetDouble() : null;
        bool? bold = args.TryGetProperty("bold", out var b) ? b.GetBoolean() : null;
        bool? italic = args.TryGetProperty("italic", out var it) ? it.GetBoolean() : null;
        bool? opaqueBg = args.TryGetProperty("opaque_background", out var bg) ? bg.GetBoolean() : null;
        double? borderScale = args.TryGetProperty("border_scale", out var bs) ? bs.GetDouble() : null;
        var requestedTextTypeIds = args.TryGetProperty("target_text_type_ids", out _)
            ? Ids(args, "target_text_type_ids").ToHashSet() : null;

        string stagingDir = Path.Combine(StagingRoot(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        string stagedPath = Path.Combine(stagingDir, targetFamilyName + ".rfa");
        if (stagedPath.Length >= 255)
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
            throw new ArgumentException("Staged family path exceeds Windows MAX_PATH. Use a shorter save_as_name.");
        }

        Document? familyDoc = null;
        try
        {
            familyDoc = doc.EditFamily(sourceFamily)
                ?? throw new InvalidOperationException($"Revit did not open tag family '{sourceFamily.Name}' for editing.");

            var geoBefore = AnalyzeTagFamilyGeometry(familyDoc, token);
            if (borderScale.HasValue)
            {
                if (geoBefore.Blockers.Count > 0)
                    throw new ArgumentException("Refusing border_scale on this tag family to prevent corrupting geometry: " +
                        string.Join(" ", geoBefore.Blockers));
                if (geoBefore.DetailCurveCount == 0)
                    throw new ArgumentException("This tag family has no detail border curves to scale.");
            }

            var allTextTypes = new FilteredElementCollector(familyDoc).OfClass(typeof(TextElementType))
                .Cast<TextElementType>().OrderBy(t => t.Id.Value).ToArray();
            var allTextTypeIds = allTextTypes.Select(t => t.Id.Value).ToHashSet();
            var usedTypeIds = new HashSet<long>();
            var textElements = new List<TextElement>();
            using (var elemCol = new FilteredElementCollector(familyDoc).WhereElementIsNotElementType())
            {
                foreach (Element elem in elemCol)
                {
                    token.ThrowIfCancellationRequested();
                    long tid = elem.GetTypeId().Value;
                    if (allTextTypeIds.Contains(tid)) usedTypeIds.Add(tid);
                    if (elem is TextElement te) textElements.Add(te);
                }
            }

            TextElementType[] targetTextTypes;
            if (requestedTextTypeIds != null)
            {
                targetTextTypes = allTextTypes.Where(t => requestedTextTypeIds.Contains(t.Id.Value)).ToArray();
                if (targetTextTypes.Length != requestedTextTypeIds.Count)
                    throw new ArgumentException("One or more target_text_type_ids were not found in the tag family. Call inspect_family with include_tag_layout=true.");
            }
            else
            {
                targetTextTypes = allTextTypes.Where(t => usedTypeIds.Contains(t.Id.Value)).ToArray();
                if (targetTextTypes.Length == 0) targetTextTypes = allTextTypes;
            }

            bool anyTextStyleChange = textSizeMm.HasValue || wantedFont != null || widthFactor.HasValue ||
                bold.HasValue || italic.HasValue || opaqueBg.HasValue;
            if (anyTextStyleChange && targetTextTypes.Length == 0)
                throw new ArgumentException("This tag family has no TextElementType definitions to restyle.");

            var stylesBefore = targetTextTypes.Select(t => ReadTextStyleInfo(t)).ToArray();
            int scaledCurves = 0;
            var updatedFamilyParams = new List<string>();

            var failureHandler = new FamilyFailureAbort();
            using (var tx = new Transaction(familyDoc, "RevitMCP edit tag family"))
            {
                ScriptEdits.Expect(tx.Start(), TransactionStatus.Started);
                try
                {
                    using var fopts = tx.GetFailureHandlingOptions();
                    fopts.SetForcedModalHandling(true).SetClearAfterRollback(true).SetFailuresPreprocessor(failureHandler);
                    tx.SetFailureHandlingOptions(fopts);

                    if (anyTextStyleChange)
                    {
                        foreach (var tt in targetTextTypes)
                        {
                            token.ThrowIfCancellationRequested();
                            if (textSizeMm.HasValue)
                            {
                                var p = tt.get_Parameter(BuiltInParameter.TEXT_SIZE)
                                    ?? throw new InvalidOperationException($"Text type '{tt.Name}' has no TEXT_SIZE parameter.");
                                if (p.IsReadOnly || !p.Set(textSizeMm.Value / PaperMm))
                                    throw new InvalidOperationException($"Could not set text_size_mm on '{tt.Name}'.");
                            }
                            if (wantedFont != null)
                            {
                                var p = tt.get_Parameter(BuiltInParameter.TEXT_FONT)
                                    ?? throw new InvalidOperationException($"Text type '{tt.Name}' has no TEXT_FONT parameter.");
                                if (p.IsReadOnly || !p.Set(wantedFont))
                                    throw new InvalidOperationException($"Could not set font on '{tt.Name}'.");
                            }
                            if (widthFactor.HasValue)
                            {
                                var p = tt.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)
                                    ?? throw new InvalidOperationException($"Text type '{tt.Name}' has no TEXT_WIDTH_SCALE parameter.");
                                if (p.IsReadOnly || !p.Set(widthFactor.Value))
                                    throw new InvalidOperationException($"Could not set width_factor on '{tt.Name}'.");
                            }
                            if (bold.HasValue)
                            {
                                var p = tt.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD)
                                    ?? throw new InvalidOperationException($"Text type '{tt.Name}' has no TEXT_STYLE_BOLD parameter.");
                                if (p.IsReadOnly || !p.Set(bold.Value ? 1 : 0))
                                    throw new InvalidOperationException($"Could not set bold on '{tt.Name}'.");
                            }
                            if (italic.HasValue)
                            {
                                var p = tt.get_Parameter(BuiltInParameter.TEXT_STYLE_ITALIC)
                                    ?? throw new InvalidOperationException($"Text type '{tt.Name}' has no TEXT_STYLE_ITALIC parameter.");
                                if (p.IsReadOnly || !p.Set(italic.Value ? 1 : 0))
                                    throw new InvalidOperationException($"Could not set italic on '{tt.Name}'.");
                            }
                            if (opaqueBg.HasValue)
                            {
                                var p = tt.get_Parameter(BuiltInParameter.TEXT_BACKGROUND)
                                    ?? throw new InvalidOperationException($"Text type '{tt.Name}' has no TEXT_BACKGROUND parameter.");
                                int bgVal = (int)(opaqueBg.Value ? TextElementBackground.TBGR_OPAQUE : TextElementBackground.TBGR_TRANSPARENT);
                                if (p.IsReadOnly || !p.Set(bgVal))
                                    throw new InvalidOperationException($"Could not set opaque_background on '{tt.Name}'.");
                            }
                        }
                        familyDoc.Regenerate();
                    }

                    if (wrapWidthMm.HasValue)
                    {
                        var targetIds = targetTextTypes.Select(t => t.Id.Value).ToHashSet();
                        var targetTextElems = textElements.Where(te => targetIds.Contains(te.GetTypeId().Value)).ToArray();
                        if (targetTextElems.Length == 0)
                            throw new ArgumentException("No TextElement labels were found matching the targeted text types for wrap_width_mm.");
                        double widthFt = wrapWidthMm.Value / PaperMm;
                        foreach (var te in targetTextElems)
                        {
                            double minW = te.GetMinimumAllowedWidth();
                            double maxW = te.GetMaximumAllowedWidth();
                            if (widthFt < minW - 1e-6 || widthFt > maxW + 1e-6)
                                throw new ArgumentException($"wrap_width_mm={wrapWidthMm.Value} is outside allowed bounds [{minW * PaperMm:F2}, {maxW * PaperMm:F2}] mm for element {te.Id.Value}.");
                            te.Width = widthFt;
                        }
                    }

                    if (borderScale.HasValue && Math.Abs(borderScale.Value - 1.0) > 1e-6)
                    {
                        var xform = Transform.Identity.ScaleBasis(borderScale.Value);
                        var curves = new FilteredElementCollector(familyDoc).OfClass(typeof(CurveElement))
                            .WhereElementIsNotElementType().Cast<CurveElement>().OfType<DetailCurve>().ToArray();
                        foreach (var dc in curves)
                        {
                            token.ThrowIfCancellationRequested();
                            if (dc.GeometryCurve is not { } curve) continue;
                            using var scaled = curve.CreateTransformed(xform);
                            dc.SetGeometryCurve(scaled, true);
                            scaledCurves++;
                        }
                    }

                    if (args.TryGetProperty("family_parameters", out var fpList))
                    {
                        var fm = familyDoc.FamilyManager
                            ?? throw new InvalidOperationException("FamilyManager is unavailable on this tag family.");
                        var types = fm.Types.Cast<FamilyType>().ToArray();
                        if (types.Length == 0)
                        {
                            fm.NewType(targetFamilyName);
                            types = fm.Types.Cast<FamilyType>().ToArray();
                        }
                        var priorType = fm.CurrentType;
                        foreach (var entry in fpList.EnumerateArray())
                        {
                            string pName = Nonblank(entry, "name");
                            var fp = fm.get_Parameter(pName)
                                ?? throw new ArgumentException($"Family parameter '{pName}' not found in '{sourceFamily.Name}'.");
                            if (fp.IsReadOnly || fp.IsDeterminedByFormula)
                                throw new ArgumentException($"Family parameter '{pName}' is read-only or formula-driven.");
                            var valElem = entry.GetProperty("value");
                            foreach (var ft in types)
                            {
                                fm.CurrentType = ft;
                                switch (fp.StorageType)
                                {
                                    case StorageType.Double:
                                        double num = valElem.GetDouble();
                                        if (fp.Definition.GetDataType() == SpecTypeId.Length) num /= PaperMm;
                                        fm.Set(fp, num);
                                        break;
                                    case StorageType.Integer:
                                        if (fp.Definition.GetDataType() == SpecTypeId.Boolean.YesNo)
                                            fm.Set(fp, valElem.ValueKind == JsonValueKind.True || (valElem.ValueKind == JsonValueKind.Number && valElem.GetInt32() != 0) ? 1 : 0);
                                        else
                                            fm.Set(fp, valElem.GetInt32());
                                        break;
                                    case StorageType.String:
                                        fm.Set(fp, valElem.ValueKind == JsonValueKind.String ? valElem.GetString()! : valElem.ToString());
                                        break;
                                    default:
                                        throw new ArgumentException($"Family parameter '{pName}' storage type {fp.StorageType} is not supported.");
                                }
                            }
                            updatedFamilyParams.Add(pName);
                        }
                        if (priorType != null) fm.CurrentType = priorType;
                    }

                    familyDoc.Regenerate();
                    var status = tx.Commit();
                    if (failureHandler.Failure != null)
                        throw new InvalidOperationException($"Revit rejected the tag family edits. {failureHandler.Failure}");
                    ScriptEdits.Expect(status, TransactionStatus.Committed);
                }
                finally
                {
                    if (tx.GetStatus() == TransactionStatus.Started)
                        ScriptEdits.Expect(tx.RollBack(), TransactionStatus.RolledBack);
                }
            }

            // Readback inside familyDoc before saving to confirm edits stuck.
            if (textSizeMm.HasValue)
            {
                foreach (var tt in targetTextTypes)
                {
                    double actualMm = (tt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0) * PaperMm;
                    if (Math.Abs(actualMm - textSizeMm.Value) > 0.02)
                        throw new InvalidOperationException($"Text type '{tt.Name}' did not retain text_size_mm={textSizeMm.Value} (measured {actualMm:F3} mm).");
                }
            }
            var stylesAfter = targetTextTypes.Select(t => ReadTextStyleInfo(t)).ToArray();

            familyDoc.SaveAs(stagedPath, new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 });
            CloseTemporaryFamilyDoc(familyDoc);
            familyDoc = null;

            string sha256 = PreparedBimEdit.ComputeSha256(stagedPath);
            var state = new PreparedTagEdit(
                sourceFamily.Id.Value, sourceFamily.Name, targetFamilyName,
                isClone, overwrite, overwriteValues || updatedFamilyParams.Count > 0,
                applyTagIds, stylesBefore, stylesAfter, scaledCurves,
                updatedFamilyParams.ToArray(), usage);
            return new PreparedBimEdit
            {
                TempDirectory = stagingDir,
                TempFilePath = stagedPath,
                ArtifactSha256 = sha256,
                State = state,
                ReviewInfo = new
                {
                    mode = isClone ? "clone" : "overwrite_existing",
                    source_family_name = sourceFamily.Name,
                    target_family_name = targetFamilyName,
                    source_usage_instances = usage.TotalInstances,
                    source_affected_views = usage.AffectedViewCount,
                    source_affected_sheets = usage.AffectedSheetCount,
                    apply_to_tag_count = applyTagIds.Length,
                    text_size_mm = textSizeMm,
                    border_scale = borderScale,
                    artifact_sha256 = sha256
                }
            };
        }
        catch
        {
            try { CloseTemporaryFamilyDoc(familyDoc); } catch { }
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            throw;
        }
    }

    private static BimResult EditTagFamily(Document doc, JsonElement args, PreparedBimEdit? prepared, CancellationToken token)
    {
        if (prepared?.State is not PreparedTagEdit state || prepared.TempFilePath == null)
            throw new InvalidOperationException("Missing staged tag family artifact. Preview again.");

        var priorFamily = state.OverwriteExisting ? FindFamilyByName(doc, state.TargetFamilyName) : null;
        var priorId = priorFamily?.Id;
        var priorSymbols = priorFamily?.GetFamilySymbolIds().ToArray() ?? [];
        var policy = new FamilyLoadPolicy(state.OverwriteExisting, state.OverwriteParameterValues, rejectSharedConflicts: true);

        bool unchanged = false;
        Family loaded;
        if (!doc.LoadFamily(prepared.TempFilePath, policy, out Family? loadedOut) || loadedOut == null)
        {
            if (policy.SharedConflictRejected)
                throw new InvalidOperationException($"Rejected unexpected shared nested family conflict(s): {string.Join(", ", policy.SharedConflicts)}.");
            if (priorFamily != null && state.OverwriteExisting && !policy.FamilyFoundCalled)
            {
                loaded = priorFamily;
                unchanged = true;
            }
            else
            {
                throw new InvalidOperationException($"Revit could not load staged tag family '{state.TargetFamilyName}'.");
            }
        }
        else
        {
            loaded = loadedOut;
        }

        var loadedSymbols = loaded.GetFamilySymbolIds().OrderBy(id => id.Value)
            .Select(id => doc.GetElement(id)).OfType<FamilySymbol>().ToArray();
        if (loadedSymbols.Length == 0)
            throw new InvalidOperationException($"Loaded tag family '{loaded.Name}' has no symbols.");

        var byName = new Dictionary<string, FamilySymbol>(StringComparer.OrdinalIgnoreCase);
        foreach (var sym in loadedSymbols) byName.TryAdd(TypeName(sym), sym);

        var reassigned = new List<(long TagId, long PreviousTypeId, long NewTypeId)>();
        foreach (long tagId in state.ApplyToTagIds)
        {
            token.ThrowIfCancellationRequested();
            var tag = doc.GetElement(new ElementId(tagId))
                ?? throw new InvalidOperationException($"Tag {tagId} was not found.");
            var prevTypeId = tag.GetTypeId();
            var prevSym = doc.GetElement(prevTypeId) as FamilySymbol;
            FamilySymbol targetSym = prevSym != null && byName.TryGetValue(TypeName(prevSym), out var matched)
                ? matched : loadedSymbols[0];
            if (!targetSym.IsActive) targetSym.Activate();
            if (prevTypeId != targetSym.Id)
            {
                tag.ChangeTypeId(targetSym.Id);
                reassigned.Add((tagId, prevTypeId.Value, targetSym.Id.Value));
            }
        }
        if (reassigned.Count > 0) doc.Regenerate();

        var familyId = loaded.Id;
        var resultIds = new List<ElementId> { familyId };
        resultIds.AddRange(loadedSymbols.Select(s => s.Id));
        var focusIds = reassigned.Count > 0
            ? reassigned.Select(r => r.TagId).ToArray()
            : new[] { familyId.Value };
        ElementId? viewId = reassigned.Count > 0
            ? doc.GetElement(new ElementId(reassigned[0].TagId))?.OwnerViewId
            : null;

        object Read()
        {
            if (doc.GetElement(familyId) is not Family current)
                throw new InvalidOperationException($"Loaded tag family '{state.TargetFamilyName}' is missing after load.");
            var currentSymbols = current.GetFamilySymbolIds().OrderBy(id => id.Value)
                .Select(id => doc.GetElement(id)).OfType<FamilySymbol>().ToArray();
            if (currentSymbols.Length == 0)
                throw new InvalidOperationException($"Loaded tag family '{current.Name}' has no symbols.");

            foreach (var (tagId, _, expectedTypeId) in reassigned)
            {
                var tag = doc.GetElement(new ElementId(tagId))
                    ?? throw new InvalidOperationException($"Tag {tagId} is missing after reassignment.");
                if (tag.GetTypeId().Value != expectedTypeId)
                    throw new InvalidOperationException($"Tag {tagId} did not retain new type {expectedTypeId} (actual {tag.GetTypeId().Value}).");
            }

            if (state.OverwriteExisting)
            {
                var afterSymbolIds = currentSymbols.Select(s => s.Id.Value).ToHashSet();
                var afterUsage = CollectTagUsage(doc, afterSymbolIds, null, token);
                if (afterUsage.TotalInstances < state.SourceUsage.TotalInstances)
                    throw new InvalidOperationException(
                        $"Overwrite reload dropped tag instances ({afterUsage.TotalInstances} remaining vs {state.SourceUsage.TotalInstances} before). Rolled back.");
            }

            return new
            {
                mode = state.IsClone ? "clone" : "overwrite_existing",
                source_family_id = state.SourceFamilyId,
                source_family_name = state.SourceFamilyName,
                family_id = current.Id.Value,
                family_name = current.Name,
                category = (current.FamilyCategory ?? current.Category)?.Name,
                types = currentSymbols.Select(s => new { type_id = s.Id.Value, name = TypeName(s) }).ToArray(),
                text_styles_before = state.TextStylesBefore,
                text_styles_after = state.TextStylesAfter,
                scaled_curve_count = state.ScaledCurveCount,
                updated_family_parameters = state.UpdatedFamilyParameters,
                overwritten = policy.FamilyFoundCalled && policy.OverwriteAccepted,
                overwrote_parameter_values = policy.OverwroteParameterValues,
                unchanged,
                reassigned_tags = reassigned.Select(r => new
                {
                    tag_id = r.TagId,
                    previous_type_id = r.PreviousTypeId,
                    new_type_id = r.NewTypeId
                }).ToArray(),
                source_usage = state.SourceUsage.ToPayload(),
                artifact_sha256 = prepared.ArtifactSha256
            };
        }

        return new(Read, Focus: focusIds, ViewId: viewId,
            AllowedDeletes: state.OverwriteExisting ? priorSymbols : null,
            ResultIds: resultIds.ToArray(),
            ForceChanged: !unchanged || reassigned.Count > 0,
            FilterRegeneratedDeletes: state.OverwriteExisting && priorId != null
                ? (d, extra) => FilterFamilyOverwriteDeletes(d, priorId, extra)
                : null);
    }
}
