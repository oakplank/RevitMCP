using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // A filter can style elements only during phases in which they exist.
    // Revit rejects requests for the presentation of Past and Future.
    private static (PhaseStatusPresentation? Presentation, bool? Shown) PhaseDisplay(
        PhaseFilter? filter, ElementOnPhaseStatus status)
    {
        if (status is ElementOnPhaseStatus.Past or ElementOnPhaseStatus.Future) return (null, false);
        if (status == ElementOnPhaseStatus.None || filter == null) return (null, null);
        try
        {
            var presentation = filter.GetPhaseStatusPresentation(status);
            return (presentation, presentation != PhaseStatusPresentation.DontShow);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return (null, null); }
    }

    private static string PhaseReason(Element element, ElementId phaseId, ElementOnPhaseStatus status, PhaseFilter? filter)
    {
        string Name(ElementId id) => $"'{element.Document.GetElement(id)?.Name}' ({id.Value})";
        return status switch
        {
            ElementOnPhaseStatus.Future => $"Created in {Name(element.CreatedPhaseId)}, after view phase {Name(phaseId)}.",
            ElementOnPhaseStatus.Past => $"Demolished in {Name(element.DemolishedPhaseId)}, before view phase {Name(phaseId)}.",
            _ => $"Phase filter '{filter?.Name}' hides {status} elements in view phase {Name(phaseId)}."
        };
    }

    private sealed class GraphicPatternIndex
    {
        private readonly Document doc;
        private readonly Dictionary<long, string> lineNames = [];
        private readonly Dictionary<long, string> fillNames = [];
        private readonly long solidLineId;

        internal GraphicPatternIndex(Document document)
        {
            doc = document;
            foreach (var pattern in new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement))
                         .Cast<LinePatternElement>())
                lineNames[pattern.Id.Value] = pattern.Name;
            foreach (var pattern in new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement))
                         .Cast<FillPatternElement>())
                fillNames[pattern.Id.Value] = pattern.GetFillPattern().Name;
            solidLineId = LinePatternElement.GetSolidPatternId().Value;
        }

        internal string? LineLabel(ElementId? id)
        {
            if (id == null || id == ElementId.InvalidElementId) return null;
            long key = id.Value;
            if (lineNames.TryGetValue(key, out var name)) return name;
            if (key == solidLineId) return "Solid";
            using var pattern = LinePatternElement.GetLinePattern(doc, id);
            if (pattern != null)
            {
                name = pattern.Name;
                lineNames[key] = name;
                return name;
            }
            return key < 0 ? "Solid" : $"pattern {key}";
        }

        internal string? FillLabel(ElementId? id)
        {
            if (id == null || id == ElementId.InvalidElementId) return null;
            if (fillNames.TryGetValue(id.Value, out var name)) return name;
            if (doc.GetElement(id) is FillPatternElement element)
            {
                name = element.GetFillPattern().Name;
                fillNames[id.Value] = name;
                return name;
            }
            return $"pattern {id.Value}";
        }
    }

    private static object DiagnoseElementGraphics(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var view = GraphicsView(ui, args);
        var doc = session.Document;
        var ids = session.Resolve(ui, args, token);
        bool trace = Flag(args, "include_trace", true);
        bool includeGeometry = Flag(args, "include_geometry_subcategories", true);
        bool includeMaterials = Flag(args, "include_materials", true);
        var selection = ui.Selection.GetElementIds().ToHashSet();
        var patterns = new GraphicPatternIndex(doc);

        var template = view.ViewTemplateId == ElementId.InvalidElementId
            ? null : doc.GetElement(view.ViewTemplateId) as View;
        bool Locked(BuiltInParameter parameter) => template != null && TemplateControlled(view, parameter);
        bool modelLocked = Locked(BuiltInParameter.VIS_GRAPHICS_MODEL);
        bool annotationLocked = Locked(BuiltInParameter.VIS_GRAPHICS_ANNOTATION);
        bool filtersLocked = Locked(BuiltInParameter.VIS_GRAPHICS_FILTERS);
        bool phaseFilterLocked = Locked(BuiltInParameter.VIEW_PHASE_FILTER);
        bool displayStyleLocked = Locked(BuiltInParameter.VIEW_MODEL_DISPLAY_MODE);
        bool detailLevelLocked = Locked(BuiltInParameter.VIEW_DETAIL_LEVEL);
        var templateControl = new
        {
            has_template = template != null,
            template_id = template?.Id.Value,
            template_name = template?.Name,
            model_categories = modelLocked,
            annotation_categories = annotationLocked,
            filters = filtersLocked,
            phase_filter = phaseFilterLocked,
            display_style = displayStyleLocked,
            detail_level = detailLevelLocked
        };

        var phaseParameter = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
        var viewPhase = phaseParameter == null ? null : doc.GetElement(phaseParameter) as Phase;
        var filterParameter = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId();
        var phaseFilter = filterParameter == null ? null : doc.GetElement(filterParameter) as PhaseFilter;
        // Revit's public API exposes only the phase status presentation
        // (ShowByCategory / ShowOverriden / DontShow), not the phase override
        // line colors or patterns, so an overridden status is reported as a
        // phase_override layer with unknown attribute values.
        var phaseStatus = new
        {
            phase_id = viewPhase?.Id.Value,
            phase_name = viewPhase?.Name,
            phase_filter_id = phaseFilter?.Id.Value,
            phase_filter_name = phaseFilter?.Name,
            locked_by_template = phaseFilterLocked,
            statuses = new[]
                {
                    ElementOnPhaseStatus.Existing, ElementOnPhaseStatus.New, ElementOnPhaseStatus.Demolished,
                    ElementOnPhaseStatus.Temporary, ElementOnPhaseStatus.Future, ElementOnPhaseStatus.Past
                }.Select(status =>
                {
                    var (presentation, shown) = PhaseDisplay(phaseFilter, status);
                    return new
                    {
                        status = status.ToString(),
                        presentation = presentation?.ToString(),
                        overridden = presentation == PhaseStatusPresentation.ShowOverriden,
                        shown
                    };
                }).ToArray()
        };

        var enabledFilters = view.GetOrderedFilters().Where(id => view.GetIsFilterEnabled(id))
            .Select(id => doc.GetElement(id)).OfType<Element>().ToArray();

        var result = Page(args, "elements", ids, id =>
        {
            token.ThrowIfCancellationRequested();
            var element = doc.GetElement(id) ?? throw new ArgumentException($"Element {id.Value} does not exist.");
            var cat = element.Category;
            bool categoryLocked = cat?.CategoryType == CategoryType.Annotation ? annotationLocked : modelLocked;
            var layers = new List<GraphicLayer>();

            using var overrides = view.GetElementOverrides(id);
            layers.Add(new GraphicLayer(GraphicsPrecedence.ElementOverride, "Element override", id.Value,
                categoryLocked, OverrideValues(overrides, patterns)));

            var filterRows = new List<object>();
            var hiddenByFilters = new List<long>();
            foreach (var filter in enabledFilters)
            {
                if (!FilterMatches(filter, element, cat, id)) continue;
                using var filterOverrides = view.GetFilterOverrides(filter.Id);
                bool visible = view.GetFilterVisibility(filter.Id);
                if (!visible) hiddenByFilters.Add(filter.Id.Value);
                if (trace) filterRows.Add(new
                {
                    filter_id = filter.Id.Value, name = filter.Name, kind = filter.GetType().Name, visible,
                    overrides = Settings(filterOverrides)
                });
                layers.Add(new GraphicLayer(GraphicsPrecedence.ViewFilter, filter.Name, filter.Id.Value,
                    filtersLocked, OverrideValues(filterOverrides, patterns)));
            }

            var status = ElementOnPhaseStatus.None;
            if (element.HasPhases() && viewPhase != null) status = element.GetPhaseStatus(viewPhase.Id);
            var (presentation, shown) = PhaseDisplay(phaseFilter, status);
            bool phaseOverridden = presentation == PhaseStatusPresentation.ShowOverriden;
            if (phaseOverridden && phaseFilter != null)
                layers.Add(new GraphicLayer(GraphicsPrecedence.PhaseOverride,
                    $"Phase filter '{phaseFilter.Name}' ({status})", phaseFilter.Id.Value,
                    phaseFilterLocked, new GraphicValues()));

            using var categoryOverride = cat != null && view.IsCategoryOverridable(cat.Id)
                ? view.GetCategoryOverrides(cat.Id) : null;
            if (categoryOverride != null)
                layers.Add(new GraphicLayer(GraphicsPrecedence.CategoryOverride, $"Category override: {cat!.Name}",
                    cat.Id.Value, categoryLocked, OverrideValues(categoryOverride, patterns)));

            var subcategoryRows = new List<object>();
            if (includeGeometry)
            {
                foreach (var subcategory in SubcategoriesForElement(doc, element, view, token))
                {
                    var styleValues = CategoryStyleValues(subcategory, patterns);
                    bool subcategoryLocked = subcategory.CategoryType == CategoryType.Annotation
                        ? annotationLocked : modelLocked;
                    bool overridable = view.IsCategoryOverridable(subcategory.Id);
                    using var subcategoryOverride = overridable ? view.GetCategoryOverrides(subcategory.Id) : null;
                    bool? hidden = null;
                    if (trace && overridable)
                    {
                        try { hidden = view.GetCategoryHidden(subcategory.Id); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    }
                    if (trace) subcategoryRows.Add(new
                    {
                        category_id = subcategory.Id.Value,
                        name = subcategory.Name,
                        parent_category = subcategory.Parent?.Name ?? cat?.Name,
                        parent_category_id = IdValue(subcategory.Parent?.Id) ?? cat?.Id.Value,
                        kind = subcategory.CategoryType.ToString(),
                        hidden,
                        object_style = ObjectStyleInfo(subcategory, styleValues),
                        view_override = subcategoryOverride == null ? null : Settings(subcategoryOverride)
                    });
                    if (subcategoryOverride != null)
                        layers.Add(new GraphicLayer(GraphicsPrecedence.SubcategoryOverride,
                            $"Subcategory override: {subcategory.Name}", subcategory.Id.Value,
                            subcategoryLocked, OverrideValues(subcategoryOverride, patterns)));
                    layers.Add(new GraphicLayer(GraphicsPrecedence.ObjectStyle,
                        $"Subcategory object style: {subcategory.Name}", subcategory.Id.Value, false, styleValues));
                }
            }
            if (cat != null)
                layers.Add(new GraphicLayer(GraphicsPrecedence.ObjectStyle, $"Category object style: {cat.Name}",
                    cat.Id.Value, false, CategoryStyleValues(cat, patterns)));

            var materialRows = new List<object>();
            if (includeMaterials)
            {
                HashSet<ElementId> painted = [];
                try { painted = element.GetMaterialIds(true).ToHashSet(); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                var materialIds = element.GetMaterialIds(false).Concat(painted).Distinct()
                    .OrderByDescending(materialId => painted.Contains(materialId))
                    .ThenBy(materialId => materialId.Value).ToArray();
                foreach (var materialId in materialIds)
                {
                    if (doc.GetElement(materialId) is not Material material) continue;
                    bool paint = painted.Contains(materialId);
                    if (trace) materialRows.Add(new
                    {
                        material_id = material.Id.Value,
                        name = material.Name,
                        paint,
                        color = Hex(material.Color),
                        color_description = GraphicsPrecedence.DescribeColor(Hex(material.Color)),
                        transparency = material.Transparency,
                        surface_pattern_id = IdValue(material.SurfaceForegroundPatternId),
                        surface_pattern = patterns.FillLabel(material.SurfaceForegroundPatternId),
                        surface_pattern_color = Hex(material.SurfaceForegroundPatternColor),
                        cut_pattern_id = IdValue(material.CutForegroundPatternId),
                        cut_pattern = patterns.FillLabel(material.CutForegroundPatternId),
                        cut_pattern_color = Hex(material.CutForegroundPatternColor)
                    });
                    layers.Add(new GraphicLayer(GraphicsPrecedence.Material,
                        $"Material: {material.Name}{(paint ? " (painted)" : "")}", material.Id.Value, false,
                        MaterialValues(material, patterns)));
                }
            }

            layers.Add(new GraphicLayer(GraphicsPrecedence.ViewDefault, "Revit view default", null, false,
                new GraphicValues()));
            var resolution = GraphicsPrecedence.Resolve(layers);
            var elementPhase = new
            {
                phase_id = viewPhase?.Id.Value,
                phase_name = viewPhase?.Name,
                phase_filter_id = phaseFilter?.Id.Value,
                phase_filter_name = phaseFilter?.Name,
                status = status.ToString(),
                presentation = presentation?.ToString(),
                overridden = phaseOverridden,
                shown
            };
            if (!trace)
                return new
                {
                    element_id = id.Value,
                    name = element.Name,
                    category = cat?.Name,
                    category_id = cat?.Id.Value,
                    selected = selection.Contains(id),
                    hidden = element.IsHidden(view),
                    template_locked = categoryLocked,
                    phase_status = elementPhase,
                    hidden_by_filters = hiddenByFilters,
                    sources = resolution.GroupBy(p => p.Value with { Value = null }).Select(group => new
                    {
                        source_kind = group.Key.SourceKind,
                        source_name = group.Key.SourceName,
                        source_id = group.Key.SourceId,
                        locked_by_template = group.Key.LockedByTemplate,
                        operation = group.Key.Operation,
                        values = group.ToDictionary(p => p.Key, p => p.Value.Value)
                    }).ToArray()
                };
            return new
            {
                element_id = id.Value,
                name = element.Name,
                category = cat?.Name,
                category_id = cat?.Id.Value,
                selected = selection.Contains(id),
                hidden = element.IsHidden(view),
                template_locked = categoryLocked,
                overrides = Settings(overrides),
                category_overrides = categoryOverride == null ? null : Settings(categoryOverride),
                filters = filterRows.ToArray(),
                phase_status = elementPhase,
                subcategories = subcategoryRows.ToArray(),
                materials = materialRows.ToArray(),
                effective = EffectiveMap(resolution),
                layers = layers.Select(LayerInfo).ToArray(),
                summary = DiagnosisSummary(resolution, template?.Name, phaseFilter?.Name, status, presentation)
            };
        }, 25);
        result["view_id"] = view.Id.Value;
        result["view_name"] = view.Name;
        result["template_control"] = templateControl;
        result["phase_status"] = phaseStatus;
        if (!trace) result["hint"] = "Use include_trace=true for all layers. On element overrides, color=default clears only line colors.";
        result["temporary_isolation"] = view.IsTemporaryHideIsolateActive();
        return result;
    }

    private static object ListGraphicPatterns(Document doc, JsonElement args)
    {
        string kind = Text(args, "kind") ?? "all";
        string? name = Text(args, "name_contains");
        var rows = new List<object>();
        if (kind is "line" or "all")
        {
            var solid = LinePatternElement.GetSolidPatternId();
            if (Contains("Solid", name))
                rows.Add(new
                {
                    type = "line", id = IdValue(solid), name = "Solid", built_in = true, is_solid = true,
                    target = (string?)null
                });
            foreach (var pattern in new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement))
                         .Cast<LinePatternElement>().Where(pattern => Contains(pattern.Name, name))
                         .OrderBy(pattern => pattern.Name, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(pattern => pattern.Id.Value))
                rows.Add(new
                {
                    type = "line", id = (long?)pattern.Id.Value, name = pattern.Name, built_in = false, is_solid = false,
                    target = (string?)null
                });
        }
        if (kind is "fill" or "all")
        {
            var fills = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement))
                .Cast<FillPatternElement>().Select(pattern => (Element: pattern, Fill: pattern.GetFillPattern()))
                .Where(item => Contains(item.Fill.Name, name))
                .OrderBy(item => item.Fill.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Element.Id.Value).ToArray();
            foreach (var item in fills)
                rows.Add(new
                {
                    type = "fill", id = (long?)item.Element.Id.Value, name = item.Fill.Name, built_in = false,
                    is_solid = item.Fill.IsSolidFill, target = item.Fill.Target.ToString()
                });
        }
        return Page(args, "patterns", rows, row => row);
    }

    private static bool TemplateControlled(View view, BuiltInParameter parameter)
    {
        if (view.ViewTemplateId == ElementId.InvalidElementId) return false;
        if (view.Document.GetElement(view.ViewTemplateId) is not View template) return false;
        var id = new ElementId(parameter);
        return template.GetTemplateParameterIds().Contains(id) &&
            !template.GetNonControlledTemplateParameterIds().Contains(id);
    }

    private static IReadOnlyList<Category> TargetSubcategories(Document doc, JsonElement args)
    {
        var result = new List<Category>();
        if (args.TryGetProperty("subcategory_ids", out _))
        {
            var seen = new HashSet<long>();
            foreach (var value in args.GetProperty("subcategory_ids").EnumerateArray())
            {
                if (!long.TryParse(value.ToString(), System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out long id) || id is 0 or -1 or < int.MinValue)
                    throw new ArgumentException("Supply valid Revit subcategory IDs.");
                if (!seen.Add(id)) throw new ArgumentException($"Duplicate subcategory ID {id}.");
                var category = FindCategory(doc, new ElementId(id))
                    ?? throw new ArgumentException($"No subcategory with ID {id}.");
                if (category.Parent == null)
                    throw new ArgumentException($"{id} is a top-level category. Use set_category_graphics instead.");
                result.Add(category);
            }
            if (result.Count == 0) throw new ArgumentException("Supply at least one subcategory ID.");
            return result;
        }
        var parentId = CategoryId(doc, Nonblank(args, "category_name"));
        var parent = Category.GetCategory(doc, parentId)
            ?? throw new ArgumentException($"Category {parentId.Value} does not exist.");
        var available = parent.SubCategories == null
            ? Array.Empty<Category>() : parent.SubCategories.Cast<Category>().OrderBy(category => category.Name).ToArray();
        var names = Names(args, "subcategory_names");
        if (names.Length == 0) throw new ArgumentException("Supply at least one subcategory name.");
        var seenIds = new HashSet<long>();
        foreach (var name in names)
        {
            var match = CategoryByName(available, name, subcategory: true)
                ?? throw new ArgumentException(
                    $"Subcategory '{name}' was not found in {parent.Name}. Available subcategories: {string.Join(", ", available.Select(category => category.Name))}.");
            if (seenIds.Add(match.Id.Value)) result.Add(match);
        }
        return result;
    }

    private static Category? FindCategory(Document doc, ElementId id)
    {
        if (Category.GetCategory(doc, id) is { } found) return found;
        foreach (Category top in doc.Settings.Categories.Cast<Category>())
        {
            if (top.Id == id) return top;
            foreach (Category subcategory in top.SubCategories.Cast<Category>())
                if (subcategory.Id == id) return subcategory;
        }
        return null;
    }

    private static bool FilterMatches(Element filter, Element element, Category? category, ElementId id) => filter switch
    {
        ParameterFilterElement parameter => category != null && parameter.GetCategories().Contains(category.Id) &&
            (parameter.GetElementFilter()?.PassesFilter(element) ?? true),
        SelectionFilterElement selection => selection.GetElementIds().Contains(id),
        _ => false
    };

    private static IReadOnlyList<Category> SubcategoriesForElement(Document doc, Element element, View view,
        CancellationToken token)
    {
        var styleIds = new HashSet<long>();
        try
        {
            using var options = new Options { View = view, IncludeNonVisibleObjects = false };
            using var geometry = element.get_Geometry(options);
            CollectGraphicsStyles(geometry, styleIds, 0, token);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        var result = new List<Category>();
        var seen = new HashSet<long>();
        foreach (var styleId in styleIds.OrderBy(value => value))
        {
            if (doc.GetElement(new ElementId(styleId)) is not GraphicsStyle style) continue;
            Category? category;
            try { category = style.GraphicsStyleCategory; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
            if (category == null || !seen.Add(category.Id.Value)) continue;
            result.Add(category);
        }
        return result;
    }

    private static void CollectGraphicsStyles(GeometryElement? geometry, HashSet<long> styleIds, int depth,
        CancellationToken token)
    {
        if (geometry == null || depth > 8) return;
        foreach (var item in geometry)
        {
            token.ThrowIfCancellationRequested();
            var styleId = item.GraphicsStyleId;
            if (styleId != null && styleId != ElementId.InvalidElementId) styleIds.Add(styleId.Value);
            if (item is not GeometryInstance instance) continue;
            CollectGraphicsStyles(instance.GetSymbolGeometry() ?? instance.GetInstanceGeometry(), styleIds, depth + 1,
                token);
        }
    }

    private static GraphicValues OverrideValues(OverrideGraphicSettings settings, GraphicPatternIndex patterns) =>
        new(
            ProjectionColor: Hex(settings.ProjectionLineColor),
            CutColor: Hex(settings.CutLineColor),
            ProjectionWeight: PositiveWeight(settings.ProjectionLineWeight),
            CutWeight: PositiveWeight(settings.CutLineWeight),
            ProjectionPattern: patterns.LineLabel(settings.ProjectionLinePatternId),
            CutPattern: patterns.LineLabel(settings.CutLinePatternId),
            SurfaceFillColor: Hex(settings.SurfaceForegroundPatternColor),
            SurfaceFillPattern: patterns.FillLabel(settings.SurfaceForegroundPatternId),
            CutFillColor: Hex(settings.CutForegroundPatternColor),
            CutFillPattern: patterns.FillLabel(settings.CutForegroundPatternId),
            SurfaceBackgroundColor: Hex(settings.SurfaceBackgroundPatternColor),
            SurfaceBackgroundPattern: patterns.FillLabel(settings.SurfaceBackgroundPatternId),
            CutBackgroundColor: Hex(settings.CutBackgroundPatternColor),
            CutBackgroundPattern: patterns.FillLabel(settings.CutBackgroundPatternId),
            SurfaceFillVisible: settings.IsSurfaceForegroundPatternVisible,
            CutFillVisible: settings.IsCutForegroundPatternVisible,
            SurfaceBackgroundVisible: settings.IsSurfaceBackgroundPatternVisible,
            CutBackgroundVisible: settings.IsCutBackgroundPatternVisible,
            Transparency: settings.Transparency > 0 ? settings.Transparency : null,
            Halftone: settings.Halftone ? true : null);

    private static GraphicValues CategoryStyleValues(Category category, GraphicPatternIndex patterns)
    {
        string? color = Hex(category.LineColor);
        return new GraphicValues(
            ProjectionColor: color,
            CutColor: color,
            ProjectionWeight: PositiveWeight(category.GetLineWeight(GraphicsStyleType.Projection)),
            CutWeight: PositiveWeight(category.GetLineWeight(GraphicsStyleType.Cut)),
            ProjectionPattern: patterns.LineLabel(category.GetLinePatternId(GraphicsStyleType.Projection)),
            CutPattern: patterns.LineLabel(category.GetLinePatternId(GraphicsStyleType.Cut)));
    }

    private static GraphicValues MaterialValues(Material material, GraphicPatternIndex patterns)
    {
        string? color = Hex(material.Color);
        return new GraphicValues(
            SurfaceFillColor: Hex(material.SurfaceForegroundPatternColor) ?? color,
            SurfaceFillPattern: patterns.FillLabel(material.SurfaceForegroundPatternId),
            CutFillColor: Hex(material.CutForegroundPatternColor) ?? color,
            CutFillPattern: patterns.FillLabel(material.CutForegroundPatternId),
            SurfaceBackgroundColor: IdValue(material.SurfaceBackgroundPatternId) == null ? null : Hex(material.SurfaceBackgroundPatternColor),
            SurfaceBackgroundPattern: patterns.FillLabel(material.SurfaceBackgroundPatternId),
            CutBackgroundColor: IdValue(material.CutBackgroundPatternId) == null ? null : Hex(material.CutBackgroundPatternColor),
            CutBackgroundPattern: patterns.FillLabel(material.CutBackgroundPatternId),
            Transparency: material.Transparency > 0 ? material.Transparency : null);
    }

    private static object ObjectStyleInfo(Category category, GraphicValues values)
    {
        var projectionPattern = category.GetLinePatternId(GraphicsStyleType.Projection);
        var cutPattern = category.GetLinePatternId(GraphicsStyleType.Cut);
        return new
        {
            color = values.ProjectionColor,
            color_description = GraphicsPrecedence.DescribeColor(values.ProjectionColor),
            projection_weight = values.ProjectionWeight,
            cut_weight = values.CutWeight,
            projection_pattern_id = IdValue(projectionPattern),
            projection_pattern = values.ProjectionPattern,
            cut_pattern_id = IdValue(cutPattern),
            cut_pattern = values.CutPattern
        };
    }

    private static object LayerInfo(GraphicLayer layer) => new
    {
        source_kind = layer.SourceKind,
        source_name = layer.SourceName,
        source_id = layer.SourceId,
        locked_by_template = layer.LockedByTemplate,
        values = new
        {
            projection_color = layer.Values.ProjectionColor,
            cut_color = layer.Values.CutColor,
            projection_weight = layer.Values.ProjectionWeight,
            cut_weight = layer.Values.CutWeight,
            projection_pattern = layer.Values.ProjectionPattern,
            cut_pattern = layer.Values.CutPattern,
            surface_fill_color = layer.Values.SurfaceFillColor,
            surface_fill_pattern = layer.Values.SurfaceFillPattern,
            cut_fill_color = layer.Values.CutFillColor,
            cut_fill_pattern = layer.Values.CutFillPattern,
            surface_background_color = layer.Values.SurfaceBackgroundColor,
            surface_background_pattern = layer.Values.SurfaceBackgroundPattern,
            cut_background_color = layer.Values.CutBackgroundColor,
            cut_background_pattern = layer.Values.CutBackgroundPattern,
            surface_fill_visible = layer.Values.SurfaceFillVisible,
            cut_fill_visible = layer.Values.CutFillVisible,
            surface_background_visible = layer.Values.SurfaceBackgroundVisible,
            cut_background_visible = layer.Values.CutBackgroundVisible,
            transparency = layer.Values.Transparency,
            halftone = layer.Values.Halftone
        }
    };

    private static Dictionary<string, object> EffectiveMap(IReadOnlyDictionary<string, EffectiveAttribute> resolved)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, attribute) in resolved)
            result[name] = new
            {
                value = attribute.Value,
                description = name.EndsWith("_color", StringComparison.Ordinal)
                    ? GraphicsPrecedence.DescribeColor(attribute.Value) : null,
                source_kind = attribute.SourceKind,
                source_name = attribute.SourceName,
                source_id = attribute.SourceId,
                locked_by_template = attribute.LockedByTemplate,
                recommended_action = attribute.RecommendedAction
            };
        return result;
    }

    private static string DiagnosisSummary(IReadOnlyDictionary<string, EffectiveAttribute> effective,
        string? templateName, string? phaseFilterName, ElementOnPhaseStatus status, PhaseStatusPresentation? presentation)
    {
        var parts = effective.Where(pair => pair.Value.SourceKind != GraphicsPrecedence.ViewDefault &&
                pair.Value.Value != null)
            .Select(pair => pair.Key.EndsWith("_color", StringComparison.Ordinal)
                ? $"{pair.Key}={GraphicsPrecedence.DescribeColor(pair.Value.Value)} from {pair.Value.SourceName} ({pair.Value.SourceKind})"
                : $"{pair.Key}={pair.Value.Value} from {pair.Value.SourceName} ({pair.Value.SourceKind})")
            .ToArray();
        var summary = parts.Length == 0
            ? "No graphic overrides apply; Revit view defaults govern."
            : string.Join("; ", parts) + ".";
        if (templateName != null)
            summary += $" View template '{templateName}' controls the locked layers.";
        if (status is ElementOnPhaseStatus.Future or ElementOnPhaseStatus.Past)
            summary += $" This element is outside the view phase ({status}).";
        else if (phaseFilterName != null && presentation == PhaseStatusPresentation.ShowOverriden)
            summary += $" Phase filter '{phaseFilterName}' overrides {status} graphics; the Revit API does not expose phase override colors.";
        else if (phaseFilterName != null && presentation == PhaseStatusPresentation.DontShow)
            summary += $" Phase filter '{phaseFilterName}' hides {status} elements.";
        return summary;
    }

    private static int? PositiveWeight(int? weight) => weight > 0 ? weight : null;
}
