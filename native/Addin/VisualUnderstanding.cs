using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static readonly HashSet<BuiltInCategory> NonSolidCategories =
    [
        BuiltInCategory.OST_Grids, BuiltInCategory.OST_Levels, BuiltInCategory.OST_CLines,
        BuiltInCategory.OST_ReferenceLines, BuiltInCategory.OST_Constraints,
        BuiltInCategory.OST_SectionBox, BuiltInCategory.OST_Viewers, BuiltInCategory.OST_Cameras,
        BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Areas, BuiltInCategory.OST_VolumeOfInterest
    ];

    private static double RoundVisual(double value) => Math.Round(value, 5, MidpointRounding.AwayFromZero);

    private static NormBox? ReadNormRegion(JsonElement args)
    {
        if (!args.TryGetProperty("region_norm", out var region)) return null;
        var values = region.EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (values.Length != 4 || !(values[0] < values[2]) || !(values[1] < values[3]))
            throw new ArgumentException("region_norm must be [left, top, right, bottom] with left < right and top < bottom.");
        return new NormBox(values[0], values[1], values[2], values[3]);
    }

    private static (double X, double Y)? ReadNormPoint(JsonElement args)
    {
        if (!args.TryGetProperty("point_norm", out var point)) return null;
        var values = point.EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (values.Length != 2) throw new ArgumentException("point_norm must be [x, y].");
        return (values[0], values[1]);
    }

    private static BoundingBoxXYZ? ViewCropBoxForInspection(View view)
    {
        try { return view.CropBox; }
        catch { return null; }
    }

    private static BoundingBoxXYZ? ViewSectionBox(View3D view)
    {
        try { return view.GetSectionBox(); }
        catch { return null; }
    }

    // Project the 8 model-aligned bounding box corners into view-local
    // coordinates (crop.Transform maps local to model, so inverse maps back).
    private static bool TryLocalBounds(Element element, View view, Transform inverse,
        out double minX, out double maxX, out double minY, out double maxY, out double maxZ)
    {
        minX = maxX = minY = maxY = maxZ = 0;
        BoundingBoxXYZ? box = null;
        try { box = element.get_BoundingBox(view); } catch { }
        if (box == null)
        {
            try { box = element.get_BoundingBox(null); } catch { }
        }
        if (box == null) return false;
        double lowX = double.PositiveInfinity, highX = double.NegativeInfinity;
        double lowY = double.PositiveInfinity, highY = double.NegativeInfinity;
        double highZ = double.NegativeInfinity;
        try
        {
            foreach (var point in BoxPoints(box))
            {
                var local = inverse.OfPoint(point);
                lowX = Math.Min(lowX, local.X); highX = Math.Max(highX, local.X);
                lowY = Math.Min(lowY, local.Y); highY = Math.Max(highY, local.Y);
                highZ = Math.Max(highZ, local.Z);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            box.Dispose();
        }
        if (!(lowX <= highX) || !(lowY <= highY)) return false;
        minX = lowX; maxX = highX; minY = lowY; maxY = highY; maxZ = highZ;
        return true;
    }

    private static bool IncludeMappedElement(Element element, HashSet<ElementId> categoryIds,
        HashSet<long>? wanted, bool includeAnnotations)
    {
        if (wanted != null && !wanted.Contains(element.Id.Value)) return false;
        var category = element.Category;
        if (category?.CategoryType == CategoryType.Internal) return false;
        if (!includeAnnotations && category?.CategoryType == CategoryType.Annotation) return false;
        if (categoryIds.Count > 0 && (category == null || !categoryIds.Contains(category.Id))) return false;
        return true;
    }

    private static object VisualElementRow(long id, string? name, string? category, string? kind,
        NormBox box, double depth, int width, int height)
    {
        var clamped = box.Clamp01();
        var center = clamped.Center;
        return new
        {
            element_id = id,
            name,
            category,
            kind,
            bbox_norm = new
            {
                left = RoundVisual(clamped.Left), top = RoundVisual(clamped.Top),
                right = RoundVisual(clamped.Right), bottom = RoundVisual(clamped.Bottom)
            },
            bbox_px = clamped.ToPixelBox(width, height),
            center_norm = new[] { RoundVisual(center.X), RoundVisual(center.Y) },
            depth_ft = RoundVisual(depth)
        };
    }

    private static object MapViewElements(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        int pixelSize = Number(args, "pixel_size", 1200);
        bool includeAnnotations = Flag(args, "include_annotations");
        bool store = Flag(args, "store");
        var region = ReadNormRegion(args);
        var point = ReadNormPoint(args);
        if (region.HasValue && point.HasValue)
            throw new ArgumentException("Use either region_norm or point_norm, not both.");
        var categoryIds = Names(args, "category_names").Select(n => CategoryId(doc, n)).ToHashSet();
        var wanted = args.TryGetProperty("element_ids", out _) ? Ids(args, "element_ids").ToHashSet() : null;

        if (view is ViewSheet sheet)
        {
            if (sheet.IsPlaceholder) throw new ArgumentException("A placeholder sheet has no content to map.");
            var page = Paper(sheet);
            if (!(page.Width > 0) || !(page.Height > 0))
                throw new ArgumentException("The sheet has no printable paper extent.");
            var (imageWidth, imageHeight) = ViewProjection.ImageDimensions(page.Width, page.Height, pixelSize);
            var sheetRows = new List<(long Id, double Depth, object Row)>();
            foreach (var item in SheetItems(sheet))
            {
                token.ThrowIfCancellationRequested();
                var target = doc.GetElement(item.ViewId);
                var category = target?.Category;
                if (categoryIds.Count > 0 && (category == null || !categoryIds.Contains(category.Id))) continue;
                if (wanted != null && !wanted.Contains(item.Id) && !wanted.Contains(item.ViewId.Value)) continue;
                var projected = ViewProjection.ProjectBox(item.Box.Left, item.Box.Right, item.Box.Bottom, item.Box.Top,
                    page.Left, page.Right, page.Bottom, page.Top);
                if (projected is not { } box || !ViewProjection.MatchesRegion(box, region, point)) continue;
                sheetRows.Add((item.Id, 0,
                    VisualElementRow(item.Id, target?.Name, category?.Name,
                        item.Item is Viewport ? "viewport" : "schedule", box, 0, imageWidth, imageHeight)));
            }
            sheetRows.Sort((a, b) => a.Id.CompareTo(b.Id));
            var sheetResult = Page(args, "elements", sheetRows.Count, i => sheetRows[i].Row, 100, "limit");
            sheetResult["view_id"] = view.Id.Value;
            sheetResult["view_name"] = view.Name;
            sheetResult["view_type"] = view.ViewType.ToString();
            sheetResult["image_size_px"] = new { width = imageWidth, height = imageHeight };
            sheetResult["frame_source"] = "paper";
            if (store)
                sheetResult["result_handle"] = session.Store(
                    sheetRows.Select(row => new ElementId(row.Id)).ToArray(), $"map sheet {sheet.Id.Value}", token);
            return sheetResult;
        }

        if (view is not (ViewPlan or ViewSection or View3D or ViewDrafting))
            throw new ArgumentException("Use a graphical view (plan, section, elevation, 3D or drafting) or a sheet.");
        if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id))
            throw new ArgumentException($"Cannot collect elements in '{view.Name}'.");

        using var crop = ViewCropBoxForInspection(view);
        var inverse = (crop?.Transform ?? Transform.Identity).Inverse;
        bool cropActive = false;
        try { cropActive = crop != null && view.CropBoxActive; } catch { }
        double frameMinX, frameMaxX, frameMinY, frameMaxY;
        string frameSource;
        var items = new List<(Element Element, double MinX, double MaxX, double MinY, double MaxY, double MaxZ)>();

        if (cropActive)
        {
            var activeCrop = crop!;
            frameMinX = activeCrop.Min.X; frameMaxX = activeCrop.Max.X;
            frameMinY = activeCrop.Min.Y; frameMaxY = activeCrop.Max.Y;
            if (!(frameMaxX > frameMinX) || !(frameMaxY > frameMinY))
                throw new ArgumentException("The active crop box has no area.");
            frameSource = "crop_box";
            using var collector = new FilteredElementCollector(doc, view.Id);
            collector.WhereElementIsNotElementType();
            if (categoryIds.Count > 0) collector.WherePasses(new ElementMulticategoryFilter(categoryIds.ToArray()));
            foreach (Element element in collector.ToElements())
            {
                token.ThrowIfCancellationRequested();
                if (!IncludeMappedElement(element, categoryIds, wanted, includeAnnotations)) continue;
                if (TryLocalBounds(element, view, inverse,
                    out double minX, out double maxX, out double minY, out double maxY, out double maxZ))
                    items.Add((element, minX, maxX, minY, maxY, maxZ));
            }
        }
        else
        {
            using var collector = new FilteredElementCollector(doc, view.Id);
            collector.WhereElementIsNotElementType();
            var all = new List<(Element Element, double MinX, double MaxX, double MinY, double MaxY, double MaxZ)>();
            foreach (Element element in collector.ToElements())
            {
                token.ThrowIfCancellationRequested();
                if (TryLocalBounds(element, view, inverse,
                    out double minX, out double maxX, out double minY, out double maxY, out double maxZ))
                    all.Add((element, minX, maxX, minY, maxY, maxZ));
            }
            if (all.Count == 0) throw new ArgumentException("This view has no visible elements with bounds to map.");
            frameMinX = all.Min(item => item.MinX); frameMaxX = all.Max(item => item.MaxX);
            frameMinY = all.Min(item => item.MinY); frameMaxY = all.Max(item => item.MaxY);
            frameSource = "element_bounds";
            items = all.Where(item => IncludeMappedElement(item.Element, categoryIds, wanted, includeAnnotations)).ToList();
        }

        var (width, height) = ViewProjection.ImageDimensions(frameMaxX - frameMinX, frameMaxY - frameMinY, pixelSize);
        var rows = new List<(long Id, double Depth, object Row)>();
        foreach (var item in items)
        {
            var projected = ViewProjection.ProjectBox(item.MinX, item.MaxX, item.MinY, item.MaxY,
                frameMinX, frameMaxX, frameMinY, frameMaxY);
            if (projected is not { } box || !ViewProjection.MatchesRegion(box, region, point)) continue;
            var element = item.Element;
            rows.Add((element.Id.Value, item.MaxZ,
                VisualElementRow(element.Id.Value, element.Name, element.Category?.Name,
                    element.GetType().Name, box, item.MaxZ, width, height)));
        }
        rows.Sort((a, b) =>
        {
            int byDepth = b.Depth.CompareTo(a.Depth); // front (toward viewer, larger local Z) first
            return byDepth != 0 ? byDepth : a.Id.CompareTo(b.Id);
        });

        var result = Page(args, "elements", rows.Count, i => rows[i].Row, 100, "limit");
        result["view_id"] = view.Id.Value;
        result["view_name"] = view.Name;
        result["view_type"] = view.ViewType.ToString();
        result["image_size_px"] = new { width, height };
        result["frame_source"] = frameSource;
        if (store)
            result["result_handle"] = session.Store(
                rows.Select(row => new ElementId(row.Id)).ToArray(), $"map view {view.Id.Value}", token);
        return result;
    }

    private static bool SheetContainsTarget(Document doc, ViewSheet sheet, ElementId id)
    {
        if (sheet.IsPlaceholder) return false;
        var element = doc.GetElement(id);
        if (element is Viewport viewport && viewport.OwnerViewId == sheet.Id) return true;
        if (element is ScheduleSheetInstance schedule && schedule.OwnerViewId == sheet.Id) return true;
        return sheet.GetAllPlacedViews().Contains(id);
    }

    private static ReferenceIntersector? TryCreateIntersector(View3D view)
    {
        try { return new ReferenceIntersector(view); }
        catch { return null; }
    }

    private static bool IsSolidOccluder(Element element)
    {
        var category = element.Category;
        if (category == null) return false;
        if (category.CategoryType is CategoryType.Annotation or CategoryType.AnalyticalModel
            or CategoryType.Internal or CategoryType.Invalid) return false;
        return !NonSolidCategories.Contains(category.BuiltInCategory);
    }

    private static object VisualOccluderInfo(Document doc, long id, double? depth, double? proximity, string source)
    {
        var element = doc.GetElement(new ElementId(id));
        return new
        {
            element_id = id,
            name = element?.Name,
            category = element?.Category?.Name,
            depth_ft = depth.HasValue ? RoundVisual(depth.Value) : (double?)null,
            proximity_ft = proximity.HasValue ? RoundVisual(proximity.Value) : (double?)null,
            source = source
        };
    }

    private static bool? SectionBoxIntersects(Element element, BoundingBoxXYZ section)
    {
        BoundingBoxXYZ? box = null;
        try { box = element.get_BoundingBox(null); } catch { }
        if (box == null) return null;
        try
        {
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
            var inverse = section.Transform.Inverse;
            foreach (var point in BoxPoints(box))
            {
                var local = inverse.OfPoint(point);
                minX = Math.Min(minX, local.X); maxX = Math.Max(maxX, local.X);
                minY = Math.Min(minY, local.Y); maxY = Math.Max(maxY, local.Y);
                minZ = Math.Min(minZ, local.Z); maxZ = Math.Max(maxZ, local.Z);
            }
            return maxX >= section.Min.X && minX <= section.Max.X &&
                maxY >= section.Min.Y && minY <= section.Max.Y &&
                maxZ >= section.Min.Z && minZ <= section.Max.Z;
        }
        catch
        {
            return null;
        }
        finally
        {
            box.Dispose();
        }
    }

    private static List<(long Id, double Proximity)> FindOccluders3D(Document doc, Element target, ElementId targetId,
        XYZ eye, ReferenceIntersector intersector, int maxOccluders)
    {
        var found = new Dictionary<long, double>();
        BoundingBoxXYZ? box = null;
        try { box = target.get_BoundingBox(null); } catch { }
        if (box == null) return [];
        try
        {
            var min = box.Min;
            var max = box.Max;
            var center = new XYZ((min.X + max.X) / 2, (min.Y + max.Y) / 2, (min.Z + max.Z) / 2);
            var samples = new List<XYZ>
            {
                center,
                center + (new XYZ(min.X, min.Y, min.Z) - center) * .5,
                center + (new XYZ(max.X, max.Y, min.Z) - center) * .5,
                center + (new XYZ(min.X, max.Y, max.Z) - center) * .5,
                center + (new XYZ(max.X, min.Y, max.Z) - center) * .5
            };
            foreach (var sample in samples)
            {
                var offset = sample - eye;
                double distance = offset.GetLength();
                if (distance < 1e-6) continue;
                var direction = offset.Normalize();
                ReferenceWithContext? hit = null;
                try { hit = intersector.FindNearest(eye, direction); } catch { continue; }
                if (hit == null) continue;
                var reference = hit.GetReference();
                if (reference == null) continue;
                var hitId = reference.ElementId;
                if (hitId == null || hitId == ElementId.InvalidElementId || hitId == targetId) continue;
                if (hit.Proximity >= distance - 1e-3) continue;
                var hitElement = doc.GetElement(hitId);
                if (hitElement == null || !IsSolidOccluder(hitElement)) continue;
                if (!found.TryGetValue(hitId.Value, out var previous) || hit.Proximity < previous)
                    found[hitId.Value] = hit.Proximity;
            }
        }
        finally
        {
            box.Dispose();
        }
        return found.OrderBy(pair => pair.Value).Take(maxOccluders)
            .Select(pair => (Id: pair.Key, Proximity: pair.Value)).ToList();
    }

    private static object InspectViewVisibility(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        var ids = RequiredTargets(ui, session, args, token, 5000);
        bool checkOcclusion = Flag(args, "check_occlusion");
        int maxOccluders = Number(args, "max_occluders", 5);
        bool sheet = view is ViewSheet;

        HashSet<long>? collectorIds = null;
        List<Element>? visibleElements = null;
        if (!sheet)
        {
            if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view.Id))
                throw new ArgumentException($"Cannot inspect elements in '{view.Name}'.");
            using var collector = new FilteredElementCollector(doc, view.Id);
            if (checkOcclusion)
            {
                visibleElements = collector.WhereElementIsNotElementType().ToElements().ToList();
                collectorIds = visibleElements.Select(e => e.Id.Value).ToHashSet();
            }
            else
            {
                collectorIds = collector.WhereElementIsNotElementType().ToElementIds()
                    .Select(id => id.Value).ToHashSet();
            }
        }

        bool temporaryActive = false;
        if (!sheet)
        {
            try { temporaryActive = view.IsTemporaryHideIsolateActive(); } catch { }
        }

        var filterContext = new List<(FilterElement Filter, bool Enabled, bool Visible)>();
        if (!sheet)
        {
            try
            {
                foreach (var filterId in view.GetOrderedFilters())
                {
                    if (doc.GetElement(filterId) is not FilterElement filter) continue;
                    bool enabled = true, visible = true;
                    try { enabled = view.GetIsFilterEnabled(filterId); } catch { }
                    try { visible = view.GetFilterVisibility(filterId); } catch { }
                    filterContext.Add((filter, enabled, visible));
                }
            }
            catch { }
        }

        using var crop = sheet ? null : ViewCropBoxForInspection(view);
        bool cropActive = false;
        if (!sheet)
        {
            try { cropActive = crop != null && view.CropBoxActive; } catch { }
        }

        BoundingBoxXYZ? sectionBox = null;
        if (!sheet && view is View3D { IsSectionBoxActive: true } sectionView)
            sectionBox = ViewSectionBox(sectionView);
        using var section = sectionBox;

        (double Cut, double Bottom, double Top, double Depth)? planRange = null;
        if (!sheet && view is ViewPlan planView)
        {
            try
            {
                var range = planView.GetViewRange();
                if (range != null)
                {
                    double? PlaneZ(PlanViewPlane plane)
                    {
                        var level = planView.GenLevel;
                        try
                        {
                            var levelId = range.GetLevelId(plane);
                            if (levelId != null && levelId != ElementId.InvalidElementId)
                                level = doc.GetElement(levelId) as Level;
                        }
                        catch { }
                        if (level == null) return null;
                        double offset;
                        try { offset = range.GetOffset(plane); } catch { return null; }
                        return level.ProjectElevation + offset;
                    }
                    var cut = PlaneZ(PlanViewPlane.CutPlane);
                    var bottom = PlaneZ(PlanViewPlane.BottomClipPlane);
                    var top = PlaneZ(PlanViewPlane.TopClipPlane);
                    var depth = PlaneZ(PlanViewPlane.ViewDepthPlane);
                    if (cut.HasValue && bottom.HasValue && top.HasValue && depth.HasValue)
                        planRange = (cut.Value, bottom.Value, top.Value, depth.Value);
                }
            }
            catch { }
        }

        ElementId? viewPhaseId = null;
        PhaseFilter? phaseFilter = null;
        if (!sheet)
        {
            try
            {
                var phase = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                if (phase != null && phase != ElementId.InvalidElementId) viewPhaseId = phase;
                var filter = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId();
                if (filter != null && filter != ElementId.InvalidElementId)
                    phaseFilter = doc.GetElement(filter) as PhaseFilter;
            }
            catch { }
        }

        WorksetTable? worksetTable = null;
        if (!sheet && doc.IsWorkshared)
        {
            try { worksetTable = doc.GetWorksetTable(); } catch { }
        }

        ElementId? activeDesignOption = null;
        if (!sheet)
        {
            try { activeDesignOption = DesignOption.GetActiveDesignOptionId(doc); } catch { }
        }

        List<ProjectedBox>? orthoBoxes = null;
        Dictionary<long, (NormBox Box, double Depth)>? orthoLookup = null;
        if (checkOcclusion && !sheet && (view is ViewPlan or ViewSection) && visibleElements != null)
        {
            var inverse = (crop?.Transform ?? Transform.Identity).Inverse;
            var raw = new List<(long Id, Element Element, double MinX, double MaxX, double MinY, double MaxY, double MaxZ)>();
            foreach (var element in visibleElements)
            {
                if (TryLocalBounds(element, view, inverse,
                    out double minX, out double maxX, out double minY, out double maxY, out double maxZ))
                    raw.Add((element.Id.Value, element, minX, maxX, minY, maxY, maxZ));
            }
            if (raw.Count > 0)
            {
                double fx0 = raw.Min(r => r.MinX), fx1 = raw.Max(r => r.MaxX);
                double fy0 = raw.Min(r => r.MinY), fy1 = raw.Max(r => r.MaxY);
                if (fx1 - fx0 < 1e-6) { fx0 -= 1; fx1 += 1; }
                if (fy1 - fy0 < 1e-6) { fy0 -= 1; fy1 += 1; }
                orthoBoxes = new List<ProjectedBox>();
                orthoLookup = new Dictionary<long, (NormBox Box, double Depth)>();
                foreach (var item in raw)
                {
                    var projected = ViewProjection.ProjectBox(item.MinX, item.MaxX, item.MinY, item.MaxY,
                        fx0, fx1, fy0, fy1);
                    if (projected is not { } norm) continue;
                    bool opaque = IsSolidOccluder(item.Element);
                    orthoBoxes.Add(new ProjectedBox(item.Id, norm, item.MaxZ, opaque));
                    orthoLookup[item.Id] = (norm, item.MaxZ);
                }
            }
        }

        ReferenceIntersector? intersector = null;
        var rows = new object[ids.Length];
        for (int index = 0; index < ids.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var id = ids[index];
            var element = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} was not found.");
            var reasons = new List<string>();
            var checks = new Dictionary<string, object?>();
            var occluders = new List<object>();
            bool hidden = false, clipped = false, isOccluded = false;
            bool? inCollector = null;

            if (sheet)
            {
                var viewSheet = (ViewSheet)view;
                bool onSheet = SheetContainsTarget(doc, viewSheet, id);
                inCollector = onSheet;
                checks["in_view_collector"] = onSheet;
                checks["sheet_placement"] = onSheet;
                checks["occlusion"] = new { @checked = false, method = (string?)null, occluded = false };
                string status = onSheet ? "visible" : "not_in_view";
                if (!onSheet)
                    reasons.Add("not_on_sheet: Element is not a viewport, schedule placement or placed view on this sheet. Use map_view_elements to map sheet placements.");
                rows[index] = new Dictionary<string, object?>
                {
                    ["element_id"] = id.Value,
                    ["name"] = element.Name,
                    ["category"] = element.Category?.Name,
                    ["status_summary"] = status,
                    ["reasons"] = reasons,
                    ["checks"] = checks,
                    ["occluders"] = occluders
                };
                continue;
            }

            inCollector = collectorIds!.Contains(id.Value);
            checks["in_view_collector"] = inCollector;

            bool? individuallyHidden = null;
            try { individuallyHidden = element.IsHidden(view); } catch { }
            checks["per_element_hidden"] = individuallyHidden;
            if (individuallyHidden == true)
            {
                hidden = true;
                reasons.Add("hidden_in_view: Element is individually hidden in this view.");
            }

            bool? temporaryVisible = null;
            if (temporaryActive)
            {
                try
                {
                    temporaryVisible = view.IsElementVisibleInTemporaryViewMode(
                        TemporaryViewMode.TemporaryHideIsolate, id);
                }
                catch { }
                if (temporaryVisible == false)
                {
                    hidden = true;
                    reasons.Add("temporary_hide_isolate: Temporary hide/isolate is active and excludes this element.");
                }
            }
            checks["temporary_hide_isolate"] = new { active = temporaryActive, element_visible = temporaryVisible };

            var category = element.Category;
            var categoryCheck = new Dictionary<string, object?>
            {
                ["name"] = category?.Name,
                ["category_type"] = category?.CategoryType.ToString()
            };
            if (category != null)
            {
                bool? categoryHidden = null, parentHidden = null;
                try { categoryHidden = view.GetCategoryHidden(category.Id); } catch { }
                if (category.Parent != null)
                {
                    try { parentHidden = view.GetCategoryHidden(category.Parent.Id); } catch { }
                }
                bool? modelHidden = null, annotationHidden = null, importHidden = null, analyticalHidden = null;
                try
                {
                    modelHidden = view.AreModelCategoriesHidden;
                    annotationHidden = view.AreAnnotationCategoriesHidden;
                    importHidden = view.AreImportCategoriesHidden;
                    analyticalHidden = view.AreAnalyticalModelCategoriesHidden;
                }
                catch { }
                categoryCheck["hidden"] = categoryHidden;
                categoryCheck["parent_name"] = category.Parent?.Name;
                categoryCheck["parent_hidden"] = parentHidden;
                categoryCheck["model_categories_hidden"] = modelHidden;
                categoryCheck["annotation_categories_hidden"] = annotationHidden;
                categoryCheck["import_categories_hidden"] = importHidden;
                categoryCheck["analytical_categories_hidden"] = analyticalHidden;
                if (categoryHidden == true)
                {
                    hidden = true;
                    reasons.Add($"category_hidden: Category '{category.Name}' is hidden in this view.");
                }
                if (parentHidden == true)
                {
                    hidden = true;
                    reasons.Add($"parent_category_hidden: Parent category '{category.Parent!.Name}' is hidden in this view.");
                }
                bool typeHidden = category.CategoryType switch
                {
                    CategoryType.Model => modelHidden == true,
                    CategoryType.Annotation => annotationHidden == true,
                    CategoryType.AnalyticalModel => analyticalHidden == true,
                    _ => false
                };
                if (typeHidden)
                {
                    hidden = true;
                    reasons.Add($"category_type_hidden: {category.CategoryType} categories are hidden in this view.");
                }
                if (element is ImportInstance && importHidden == true)
                {
                    hidden = true;
                    reasons.Add("import_categories_hidden: Import categories are hidden in this view.");
                }
            }
            checks["category"] = categoryCheck;

            var matchedFilters = new List<object>();
            foreach (var (filter, enabled, visible) in filterContext)
            {
                bool matches;
                try
                {
                    matches = filter switch
                    {
                        ParameterFilterElement parameter => category != null &&
                            parameter.GetCategories().Contains(category.Id) &&
                            (parameter.GetElementFilter()?.PassesFilter(element) ?? true),
                        SelectionFilterElement selection => selection.GetElementIds().Contains(id),
                        _ => false
                    };
                }
                catch { matches = false; }
                if (!matches) continue;
                matchedFilters.Add(new
                {
                    filter_id = filter.Id.Value, name = filter.Name,
                    kind = filter is ParameterFilterElement ? "parameter" : "selection",
                    enabled, visible
                });
                if (enabled && !visible)
                {
                    hidden = true;
                    reasons.Add($"filter_hidden: Enabled view filter '{filter.Name}' hides this element.");
                }
            }
            checks["filters"] = matchedFilters.ToArray();

            if (planRange is { } range)
            {
                BoundingBoxXYZ? modelBox = null;
                try { modelBox = element.get_BoundingBox(null); } catch { }
                if (modelBox != null)
                {
                    try
                    {
                        var relation = ViewProjection.ClassifyViewRange(modelBox.Min.Z, modelBox.Max.Z,
                            range.Cut, range.Bottom, range.Top, range.Depth);
                        bool inRange = relation is "cut" or "below_cut_above_bottom" or "view_depth" or "above_cut_below_top";
                        checks["view_range"] = new
                        {
                            applies = true, relationship = relation, in_range = inRange,
                            cut_z_ft = RoundVisual(range.Cut), bottom_z_ft = RoundVisual(range.Bottom),
                            top_z_ft = RoundVisual(range.Top), depth_z_ft = RoundVisual(range.Depth),
                            element_min_z_ft = RoundVisual(modelBox.Min.Z),
                            element_max_z_ft = RoundVisual(modelBox.Max.Z)
                        };
                        if (!inRange)
                        {
                            clipped = true;
                            reasons.Add(relation == "above_top"
                                ? "view_range_above_top: Element lies above the plan view's top clip plane."
                                : "view_range_below_depth: Element lies below the plan view's view depth.");
                        }
                    }
                    finally { modelBox.Dispose(); }
                }
                else checks["view_range"] = new { applies = true, relationship = (string?)null, in_range = (bool?)null };
            }
            else checks["view_range"] = null;

            if (crop != null && cropActive)
            {
                bool? intersects = null;
                if (TryLocalBounds(element, view, crop.Transform.Inverse,
                    out double lminX, out double lmaxX, out double lminY, out double lmaxY, out _))
                {
                    intersects = lmaxX >= crop.Min.X && lminX <= crop.Max.X &&
                        lmaxY >= crop.Min.Y && lminY <= crop.Max.Y;
                    if (intersects == false)
                    {
                        clipped = true;
                        reasons.Add("crop_box_clipped: Element is outside the active crop region.");
                    }
                }
                checks["crop"] = new { active = true, intersects };
            }
            else checks["crop"] = new { active = cropActive, intersects = (bool?)null };

            bool? sectionIntersects = section == null ? null : SectionBoxIntersects(element, section);
            checks["section_box"] = section == null ? null : new { active = true, intersects = sectionIntersects };
            if (sectionIntersects == false)
            {
                clipped = true;
                reasons.Add("section_box_clipped: Element is outside the active 3D section box.");
            }

            if (viewPhaseId != null)
            {
                ElementOnPhaseStatus? phaseStatus = null;
                try { phaseStatus = element.GetPhaseStatus(viewPhaseId); } catch { }
                if (phaseStatus.HasValue)
                {
                    string? presentation = null;
                    bool phaseHidden = false;
                    if (phaseStatus == ElementOnPhaseStatus.None)
                    {
                        // Annotations and other elements without phase status are not gated by phases.
                    }
                    else if (phaseFilter != null)
                    {
                        try
                        {
                            var shown = phaseFilter.GetPhaseStatusPresentation(phaseStatus.Value);
                            presentation = shown.ToString();
                            phaseHidden = shown == PhaseStatusPresentation.DontShow;
                        }
                        catch { }
                    }
                    else
                    {
                        phaseHidden = phaseStatus.Value is ElementOnPhaseStatus.Future or ElementOnPhaseStatus.Past;
                    }
                    checks["phase"] = new Dictionary<string, object?>
                    {
                        ["applies"] = true,
                        ["view_phase_id"] = viewPhaseId.Value,
                        ["view_phase_name"] = doc.GetElement(viewPhaseId)?.Name,
                        ["status"] = phaseStatus.Value.ToString(),
                        ["filter_id"] = phaseFilter?.Id.Value,
                        ["filter_name"] = phaseFilter?.Name,
                        ["presentation"] = presentation,
                        ["hidden"] = phaseHidden
                    };
                    if (phaseHidden)
                    {
                        hidden = true;
                        reasons.Add($"phase_hidden: Element phase status '{phaseStatus}' is not shown by the view phase or phase filter.");
                    }
                }
                else
                {
                    checks["phase"] = new
                    {
                        applies = true, view_phase_id = viewPhaseId.Value,
                        status = (string?)null, hidden = (bool?)null
                    };
                }
            }
            else checks["phase"] = new { applies = false };

            if (worksetTable != null && element.WorksetId != WorksetId.InvalidWorksetId)
            {
                Workset? workset = null;
                try { workset = worksetTable.GetWorkset(element.WorksetId); } catch { }
                WorksetVisibility? worksetVisibility = null;
                try { worksetVisibility = view.GetWorksetVisibility(element.WorksetId); } catch { }
                // Rules for how a given view's rules handle worksets are only
                // meaningful when the workset exists in the table.
                bool worksetHidden = worksetVisibility == WorksetVisibility.Hidden ||
                    (workset != null && !workset.IsOpen);
                checks["workset"] = new Dictionary<string, object?>
                {
                    ["applies"] = true,
                    ["workset_id"] = element.WorksetId.IntegerValue,
                    ["name"] = workset?.Name,
                    ["is_open"] = workset?.IsOpen,
                    ["view_visibility"] = worksetVisibility?.ToString(),
                    ["hidden"] = worksetHidden
                };
                if (worksetHidden)
                {
                    hidden = true;
                    reasons.Add("workset_hidden: Element's workset is hidden in this view or closed.");
                }
            }
            else checks["workset"] = new { applies = false };

            var option = element.DesignOption;
            if (option != null)
            {
                bool optionVisible = activeDesignOption != null &&
                    activeDesignOption != ElementId.InvalidElementId && option.Id == activeDesignOption;
                checks["design_option"] = new
                {
                    applies = true, element_option_id = option.Id.Value, element_option_name = option.Name,
                    active_option_id = IdValue(activeDesignOption), visible = optionVisible
                };
                if (!optionVisible)
                {
                    hidden = true;
                    reasons.Add($"design_option_hidden: Element belongs to design option '{option.Name}', which is not active.");
                }
            }
            else
            {
                checks["design_option"] = new
                {
                    applies = false, element_option_id = (long?)null, element_option_name = (string?)null,
                    active_option_id = IdValue(activeDesignOption), visible = true
                };
            }

            checks["occlusion"] = new { @checked = false, method = (string?)null, occluded = false };
            if (checkOcclusion && !hidden && !clipped && inCollector != false)
            {
                if (view is View3D space3d && visibleElements != null)
                {
                    intersector ??= TryCreateIntersector(space3d);
                    if (intersector != null)
                    {
                        XYZ eye;
                        using (var orientation = space3d.GetOrientation()) eye = orientation.EyePosition;
                        var found = FindOccluders3D(doc, element, id, eye, intersector, maxOccluders);
                        foreach (var hit in found)
                            occluders.Add(VisualOccluderInfo(doc, hit.Id, null, hit.Proximity, "ray_cast"));
                        isOccluded = occluders.Count > 0;
                        checks["occlusion"] = new
                        {
                            @checked = true, method = "ray_cast", candidates = (int?)null, occluded = isOccluded
                        };
                        if (isOccluded)
                            reasons.Add($"occluded: Closer element(s) block the view: {string.Join(", ", found.Select(hit => hit.Id))}.");
                    }
                }
                else if ((view is ViewPlan or ViewSection) && orthoBoxes != null && orthoLookup != null &&
                    orthoLookup.TryGetValue(id.Value, out var targetInfo))
                {
                    var hits = ViewProjection.Estimate2DOcclusion(orthoBoxes, id.Value,
                        targetInfo.Box, targetInfo.Depth, maxOccluders);
                    foreach (var hitId in hits)
                    {
                        double? depth = orthoLookup.TryGetValue(hitId, out var hitInfo) ? hitInfo.Depth : null;
                        occluders.Add(VisualOccluderInfo(doc, hitId, depth, null, "2d_box_estimate"));
                    }
                    isOccluded = hits.Length > 0;
                    checks["occlusion"] = new
                    {
                        @checked = true, method = "2d_box_estimate", candidates = (int?)orthoBoxes.Count,
                        occluded = isOccluded
                    };
                    if (isOccluded)
                        reasons.Add($"occluded: Closer element bounds cover this element in the view: {string.Join(", ", hits)}.");
                }
            }

            string statusSummary;
            if (hidden) statusSummary = "hidden";
            else if (clipped) statusSummary = "clipped";
            else if (inCollector == false)
            {
                statusSummary = "not_in_view";
                reasons.Add("not_in_view: Element is not present in this view's visible element collector.");
            }
            else if (isOccluded) statusSummary = "occluded";
            else statusSummary = "visible";

            rows[index] = new Dictionary<string, object?>
            {
                ["element_id"] = id.Value,
                ["name"] = element.Name,
                ["category"] = element.Category?.Name,
                ["status_summary"] = statusSummary,
                ["reasons"] = reasons,
                ["checks"] = checks,
                ["occluders"] = occluders
            };
        }

        var response = Page(args, "elements", ids.Length, i => rows[i], 100, "limit");
        response["view_id"] = view.Id.Value;
        response["view_name"] = view.Name;
        response["view_type"] = view.ViewType.ToString();
        response["temporary_isolation"] = temporaryActive;
        return response;
    }
}
