using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static ElementId CategoryId(Document doc, string name) => RequireCategory(doc, name).Id;

    private static Category? CategoryByName(IEnumerable<Category> categories, string name, bool subcategory = false)
    {
        var matches = categories.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(c => c.Id.Value).ToArray();
        if (matches.Length <= 1) return matches.FirstOrDefault();
        var exact = matches.Where(c => c.Name == name).ToArray();
        if (exact.Length == 1) return exact[0];
        var options = string.Join(", ", matches.Take(8).Select(c => $"{c.Name} ({c.Id.Value})"));
        var hint = subcategory ? "Use subcategory_ids." : "Use an exact name or an OST_ key.";
        throw new ArgumentException($"Ambiguous category '{name}'. Matches include {options}. {hint}");
    }

    private static Category RequireCategory(Document doc, string name)
    {
        bool builtIn = name.StartsWith("OST_", StringComparison.OrdinalIgnoreCase);
        // Enum.TryParse combines comma-separated values. The result can name
        // a third category. A local category name may itself contain a comma.
        if (builtIn && name.Contains(','))
            throw new ArgumentException("Use one OST_ key per category. Supply separate entries in category_names where available, or run separate queries.");
        var category = builtIn && Enum.TryParse<BuiltInCategory>(name, true, out var key)
            ? Category.GetCategory(doc, key)
            : CategoryByName(doc.Settings.Categories.Cast<Category>(), name);
        if (category != null) return category;

        // Suggest categories in the requested model without changing scope.
        string requested = (builtIn ? name[4..] : name).Replace(" ", "");
        var matches = doc.Settings.Categories.Cast<Category>()
            .Where(c => c.Name.Length >= 4 && requested.EndsWith(c.Name.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Name.Length).Take(3)
            .Select(c => $"{c.Name} ({c.BuiltInCategory})").ToArray();
        string hint = matches.Length == 0 ? "Use an exact local name or OST_ key. Check host names with get_revit_schema_context and kind=category."
            : "Check these categories in the model: " + string.Join(", ", matches) + ".";
        throw new ArgumentException($"Unknown category '{name}'. {hint}");
    }

    private static ElementId[] QueryLevels(Document doc, JsonElement args)
    {
        var name = Text(args, "level_name");
        string source = args.TryGetProperty("link_instance_id", out _)
            ? "Use get_linked_elements with category_name=OST_Levels in this link. Host IDs do not apply."
            : "Use list_levels and choose level_id or level_ids.";
        var ids = args.TryGetProperty("level_id", out var single) ? [ParseId(single)] : Ids(args, "level_ids");
        if (ids.Length > 0)
        {
            if (name != null) throw new ArgumentException("Choose level_id, level_ids or level_name.");
            var levels = ids.Select(id => new ElementId(id)).Distinct().ToArray();
            if (ids.Length != levels.Length) throw new ArgumentException("Use distinct level IDs.");
            foreach (var id in levels)
                if (doc.GetElement(id) is not Level) throw new ArgumentException($"No level with ID {id.Value}. {source}");
            return levels;
        }
        if (name == null) return [];
        using var collector = new FilteredElementCollector(doc);
        var all = collector.OfClass(typeof(Level)).Cast<Level>().ToArray();
        var exact = all.Where(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length == 1) return [exact[0].Id];
        var examples = all.Where(l => Contains(l.Name, name)).Take(6).Select(l => $"{l.Name} ({l.Id.Value})").ToArray();
        string hint = examples.Length > 0 ? " Candidates: " + string.Join(", ", examples) + "." : "";
        throw new ArgumentException($"Found {exact.Length} levels named '{name}'.{hint} {source}");
    }

    // Assigned levels and reference levels are different relationships. Use
    // the same relationship to count, group, select and recheck a stored set.
    internal sealed class InstanceScope(Document doc, JsonElement args)
    {
        private readonly HashSet<ElementId> selected = [.. QueryLevels(doc, args)];
        private readonly string? parameter = Text(args, "level_parameter");
        private readonly bool unassigned = Flag(args, "without_level");
        private readonly Dictionary<ElementId, string> names = [];
        private readonly List<long> examples = [];
        private int missing, references;
        private readonly ElementId? type = args.TryGetProperty("type_id", out _) ? Required<ElementType>(doc, args, "type_id").Id : null;
        private readonly bool group = Text(args, "group_by") == "level";
        internal TagScope? Tags { get; set; }
        internal bool Filtered => Tags != null || type != null || unassigned || selected.Count != 0;

        private string Name(ElementId id)
        {
            if (names.TryGetValue(id, out var name)) return name;
            if (doc.GetElement(id) is not Level level)
                throw new ArgumentException($"{parameter ?? "LevelId"} refers to {id.Value}, which is not a level.");
            return names[id] = level.Name;
        }

        private ElementId Resolve(Element element)
        {
            if (parameter == null) return element.LevelId;
            var fields = FindParameter(element, parameter);
            if (fields.Count == 0) return ElementId.InvalidElementId;
            if (fields.Count > 1) throw AmbiguousParameter(parameter, fields);
            var field = fields[0];
            if (field.StorageType != StorageType.ElementId)
                throw new ArgumentException($"level_parameter '{parameter}' must store a level ID.");
            if (!field.HasValue || field.AsElementId().Value <= 0) return ElementId.InvalidElementId;
            var id = field.AsElementId();
            Name(id);
            return id;
        }

        internal bool Matches(Element element, out ElementId level)
        {
            level = ElementId.InvalidElementId;
            if (type != null && element.GetTypeId() != type) return false;
            if (!group && !unassigned && selected.Count == 0) return true;
            level = Resolve(element);
            if (level == ElementId.InvalidElementId)
            {
                missing++;
                if (examples.Count < 3) examples.Add(element.Id.Value);
                if (parameter == null && element.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)
                    is { HasValue: true, StorageType: StorageType.ElementId } reference && reference.AsElementId().Value > 0)
                    references++;
            }
            if (unassigned) return level == ElementId.InvalidElementId;
            return selected.Count == 0 || selected.Contains(level);
        }

        internal string? Label(ElementId id) => id == ElementId.InvalidElementId ? null : Name(id);

        internal void Report(Dictionary<string, object?> output, bool linked)
        {
            if (Tags != null) output["tag_scope"] = Tags.Report();
            if (selected.Count != 0)
                output[linked ? "linked_levels" : "levels"] = selected.Select(id => new { id = id.Value, name = Name(id) }).ToArray();
            if (parameter == null && missing == 0 && !unassigned) return;
            var scope = new Dictionary<string, object>
            {
                ["parameter"] = parameter ?? "LevelId", ["without_level"] = missing,
                ["stage"] = "before_parameter_filters"
            };
            if (missing > 0)
            {
                scope["excluded"] = selected.Count != 0;
                scope[linked ? "sample_linked_ids" : "sample_ids"] = examples;
            }
            if (references > 0)
            {
                scope["with_reference_level"] = references;
                scope["hint"] = "Group or filter by level_parameter=INSTANCE_REFERENCE_LEVEL_PARAM to use reference levels.";
            }
            output["level_scope"] = scope;
        }
    }

    private static FilteredElementCollector? Instances(Document doc, JsonElement args, BimSession? session, CancellationToken token,
        InstanceScope scope, RevitLinkInstance? link)
    {
        var category = Text(args, "category_name") is { } name ? CategoryId(doc, name) : null;
        string viewKey = link == null ? "view_id" : "host_view_id";
        var owner = link?.Document ?? doc;
        var view = args.TryGetProperty(viewKey, out var value) ? new ElementId(ParseId(value)) : null;
        if (view != null && !FilteredElementCollector.IsViewValidForElementIteration(owner, view))
            throw new ArgumentException($"Cannot collect elements from view {view.Value}.");
        if (Text(args, "tag_status") is { } status)
            scope.Tags = new TagScope(Required<View>(owner, args, viewKey), link?.Id.Value, status, args, token);
        ElementId[]? subset = null;
        if (args.TryGetProperty("result_handle", out var key))
        {
            if (session == null) throw new ArgumentException("A host set cannot select linked elements.");
            subset = session.ResolveSet(key, token);
        }
        else if (args.TryGetProperty("linked_element_ids", out _))
        {
            subset = Ids(args, "linked_element_ids").Select(i => new ElementId(i)).Distinct().ToArray();
            if (subset.FirstOrDefault(i => doc.GetElement(i) == null) is { } missing)
                throw new ArgumentException($"Element {missing.Value} does not exist in the selected link.");
        }
        if (args.TryGetProperty("where_change", out var change))
        {
            var targets = ChangeTargets(doc, change, token);
            subset = subset == null ? targets : subset.Intersect(targets).ToArray();
        }
        // Never fall back to the whole project for an empty stored selection.
        if (subset is { Length: 0 }) return null;
        if (category == null && subset == null) throw new ArgumentException("Provide category_name or result_handle.");
        using var host = link != null && view != null ? new FilteredElementCollector(owner, view) : null;
        var collector = host != null ? VisibleLink(host, (View)owner.GetElement(view!), link)!
            : view != null ? new FilteredElementCollector(doc, view) : subset != null
            ? new FilteredElementCollector(doc, subset) : new FilteredElementCollector(doc);
        try
        {
            if (view != null && subset != null)
            {
                using var filter = new ElementIdSetFilter(subset);
                collector.WherePasses(filter);
            }
            if (category != null) collector.OfCategoryId(category);
            collector.WhereElementIsNotElementType();
            Scope(doc, args, collector);
            return collector;
        }
        catch { collector.Dispose(); throw; }
    }

    private static object Filter(Document doc, JsonElement args, CancellationToken token, BimSession session)
    {
        var coverage = new QueryCoverage(doc, args);
        var matches = MatchingIds(doc, args, token, out var source, session, coverage);
        var page = SetPage(session, matches, args, source, token, filter: "filter_elements", coverage: coverage);
        coverage.Report(page);
        return page;
    }

    internal static IReadOnlyList<ElementId> MatchingIds(Document doc, JsonElement args, CancellationToken token,
        out string source, BimSession? session = null, QueryCoverage? coverage = null, RevitLinkInstance? link = null)
    {
        var scope = coverage?.Scope ?? new InstanceScope(doc, args);
        using var collector = Instances(doc, args, session, token, scope, link);
        var tests = Conditions(doc, args, coverage);
        var groups = new Dictionary<string, GroupKey>();
        if (args.TryGetProperty("where_all", out var fields))
            foreach (var field in fields.EnumerateObject())
                groups.Add(field.Name, field.Value.ValueKind == JsonValueKind.String
                    ? new("value", field.Value.GetString()) : new(Text(field.Value, "state")!));
        if (args.TryGetProperty("where", out var where))
            groups.Add(Text(where, "parameter_name")!,
                new(Text(where, "state")!, where.TryGetProperty("value", out var value) ? value.GetString() : null));
        source = Text(args, "category_name") ?? "subset";
        if (args.TryGetProperty("where_change", out var change)) source += " / " + change.GetProperty("field").GetString();
        if (collector == null) return [];
        if (!scope.Filtered && tests == null && groups.Count == 0 && coverage?.CheckScope != true)
            return collector.ToElementIds().OrderBy(id => id.Value).ToArray();

        var checks = groups.Select(p => (p.Key, Read: Classifier(doc, p.Key), Expected: p.Value)).ToArray();
        if (checks.Length > 0) source += " / " + string.Join(", ", groups.Keys);

        bool InGroup(Element element)
        {
            foreach (var check in checks)
            {
                var actual = check.Read(element);
                if (actual == check.Expected) continue;
                if (actual.State == "ambiguous") coverage?.AmbiguousGroup(check.Key, element.Id.Value);
                return false;
            }
            return true;
        }
        var matches = new List<ElementId>();
        foreach (Element element in collector)
        {
            token.ThrowIfCancellationRequested();
            if (!scope.Matches(element, out _)) continue;
            if (!InGroup(element) || (tests != null && !tests(element))) continue;
            if (scope.Tags?.Matches(element.Id.Value) == false) continue;
            coverage?.Include(element);
            matches.Add(element.Id);
        }
        matches.Sort((a, b) => a.Value.CompareTo(b.Value));
        return matches;
    }

    private static string TypeName(ElementType type)
    {
        // ElementType hides the base Name getter. The built-in parameter works in any UI language.
        var name = type.get_Parameter(BuiltInParameter.SYMBOL_NAME_PARAM)?.AsString();
        return string.IsNullOrWhiteSpace(name) ? ((Element)type).Name : name;
    }

    private static object Types(Document doc, JsonElement args)
    {
        var categories = Names(args, "category_names").Select(n => CategoryId(doc, n)).ToArray();
        var family = Text(args, "family_name_contains");
        var name = Text(args, "type_name_contains");
        using var collector = new FilteredElementCollector(doc);
        collector.WhereElementIsElementType();
        if (categories.Length > 0) collector.WherePasses(new ElementMulticategoryFilter(categories));
        var types = collector.OfType<ElementType>()
            .Where(t => t.Category != null && (family == null || Contains(t.FamilyName, family))
                && (name == null || Contains(TypeName(t), name)))
            .OrderBy(t => t.Id.Value).ToArray();
        var result = Page(args, "family_types", types, t => new
        {
            symbol_id = t.Id.Value, category = t.Category.Name, family_name = t.FamilyName,
            type_name = TypeName(t), revit_class = t.GetType().Name,
            placement = (t as FamilySymbol)?.Family.FamilyPlacementType.ToString(), wall_kind = (t as WallType)?.Kind.ToString()
        }, 150);
        result["truncated"] = result["has_more"];
        return result;
    }

    private static Dictionary<string, object?> Elements(Document doc, IReadOnlyList<ElementId> ids, JsonElement args, bool details = false)
    {
        var names = Names(args, "parameter_names");
        bool includeParameters = names.Length > 0 || (details && Flag(args, "include_parameters", true));
        var types = new Dictionary<long, ElementType?>();
        object Describe(ElementId id)
        {
            var element = doc.GetElement(id);
            if (element == null) return new { element_id = id.Value, error = "Element not found." };
            var type = element as ElementType;
            if (type == null && element.GetTypeId() is { } typeId && typeId != ElementId.InvalidElementId
                && !types.TryGetValue(typeId.Value, out type))
                types[typeId.Value] = type = doc.GetElement(typeId) as ElementType;

            var row = new Dictionary<string, object?>
            {
                ["element_id"] = id.Value, ["category"] = element.Category?.Name,
                ["name"] = element is ElementType t ? TypeName(t) : element.Name,
                ["type_id"] = type?.Id.Value, ["type_name"] = type == null ? null : TypeName(type),
                ["family_name"] = type?.FamilyName, ["level_id"] = IdValue(element.LevelId)
            };
            bool phased = (details || element is Wall) && element.HasPhases();
            if (details || element is Wall) row["has_phase_parameters"] = phased;
            if (args.TryGetProperty("phase_id", out var phase))
                row["phase_status"] = element.GetPhaseStatus(new ElementId(ParsePhaseId(phase))).ToString();
            if (details)
            {
                row["unique_id"] = element.UniqueId;
                row["workset_id"] = doc.IsWorkshared && element.WorksetId != WorksetId.InvalidWorksetId
                    ? element.WorksetId.IntegerValue : null;
                row["design_option_id"] = element.DesignOption?.Id.Value;
                if (phased)
                {
                    row["created_phase_id"] = IdValue(element.CreatedPhaseId);
                    row["demolished_phase_id"] = IdValue(element.DemolishedPhaseId);
                }
                row["revit_class"] = element.GetType().Name;
                row["host_id"] = (element as FamilyInstance)?.Host?.Id.Value;
                row["location_ft"] = Location(element);
                if (element is FamilyInstance instance && instance.Location is LocationPoint)
                {
                    // A flip changes these axes without moving the insertion point.
                    row["hand_flipped"] = instance.HandFlipped;
                    row["facing_flipped"] = instance.FacingFlipped;
                    row["mirrored"] = instance.Mirrored;
                    row["can_flip_hand"] = instance.CanFlipHand;
                    row["can_flip_facing"] = instance.CanFlipFacing;
                    row["hand_axis"] = instance.HandOrientation is XYZ hand ? Point(hand) : null;
                    row["facing_axis"] = instance.FacingOrientation is XYZ facing ? Point(facing) : null;
                }
                if (element is Room room) row["room"] = RoomInfo(room);
            }
            if (includeParameters) row["typed_properties"] = Parameters(element, type, names, Flag(args, "populated_only"));
            return row;
        }
        int limit = !details || args.TryGetProperty("result_handle", out _) ? SetPageSize : names.Length == 0 ? 10 : 100;
        var page = Page(args, "elements", ids, Describe, limit);
        if (details && !includeParameters)
        {
            page["parameters_omitted"] = true;
            page["hint"] = "Use parameter_names for selected values or include_parameters=true for all.";
        }
        return page;
    }

    private static double[] Point(XYZ p) => [p.X, p.Y, p.Z];

    private static object? Location(Element element) => element.Location switch
    {
        LocationPoint p => new { point = Point(p.Point) },
        LocationCurve { Curve: { } c } => CurveInfo(c),
        _ => null
    };

    private static Dictionary<string, object?> CurveInfo(Curve curve)
    {
        var info = new Dictionary<string, object?> { ["curve"] = curve.GetType().Name };
        if (curve.IsBound)
        {
            info["start"] = Point(curve.GetEndPoint(0));
            info["end"] = Point(curve.GetEndPoint(1));
        }
        if (curve.IsBound || curve.IsCyclic) info["length"] = curve.Length;
        if (curve is Arc arc)
        {
            info["center"] = Point(arc.Center);
            info["radius"] = arc.Radius;
            info["normal"] = Point(arc.Normal);
            if (arc.IsBound) info["midpoint"] = Point(arc.Evaluate(0.5, true));
        }
        else if (curve is not Line || !curve.IsBound) info["partial_geometry"] = true;
        return info;
    }

    private static object RoomInfo(Room room)
    {
        var settings = AreaVolumeSettings.GetAreaVolumeSettings(room.Document);
        var location = settings.GetSpatialElementBoundaryLocation(SpatialElementType.Room);
        using var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = location };
        var loops = room.Location == null ? null : room.GetBoundarySegments(options);
        return new
        {
            number = room.Number, placed = room.Location != null,
            area_sq_ft = room.Area, perimeter_ft = room.Perimeter,
            volume_cu_ft = settings.ComputeVolumes && room.Area > 0 ? room.Volume : (double?)null,
            boundary_location = location.ToString(),
            boundary_loops = loops?.Select(loop => loop.Select(segment =>
            {
                using var curve = segment.GetCurve();
                return new
                {
                    element_id = IdValue(segment.ElementId), link_element_id = IdValue(segment.LinkElementId),
                    geometry_ft = CurveInfo(curve)
                };
            }).ToArray()).ToArray()
        };
    }

    private static IList<Parameter> FindParameter(Element owner, string name)
    {
        if (ParameterSelectorId(name) is long id)
        {
            if (NativeParameter(id) is { } key) return Owned(owner.get_Parameter(key));
            return owner.Parameters.Cast<Parameter>().Where(p => p.Id.Value == id).ToArray();
        }
        if (Guid.TryParse(name, out var guid))
            return Owned(owner.get_Parameter(guid));
        return owner.GetParameters(name);

        // Revit can return an empty instance proxy for a type parameter such
        // as DOOR_WIDTH. Only a real blank on this owner hides the type value.
        IList<Parameter> Owned(Parameter? field)
        {
            if (field == null) return [];
            if (field.HasValue) return [field];
            return owner.Parameters.Cast<Parameter>().Where(p => p.Id == field.Id).ToArray();
        }
    }

    private static Dictionary<string, object?> Parameters(Element element, ElementType? type, string[] names, bool populated = false)
    {
        var result = new Dictionary<string, object?>();
        if (names.Length == 0)
        {
            foreach (var group in element.Parameters.Cast<Parameter>().GroupBy(p => p.Definition.Name))
                if (!populated || ParameterGroup(group.ToArray()).State != "blank")
                    result[group.Key] = ParameterValues(group, element is ElementType);
            return result;
        }
        foreach (string name in names)
        {
            var found = FindParameter(element, name);
            bool fromType = element is ElementType || (found.Count == 0 && type != null);
            if (found.Count == 0 && type != null && element is not ElementType) found = FindParameter(type, name);
            if (!populated || ParameterGroup(found).State is not ("blank" or "missing"))
                result[name] = ParameterValues(found, fromType);
        }
        return result;
    }

    private static object? ParameterValues(IEnumerable<Parameter> parameters, bool fromType)
    {
        var matches = parameters.Select(p =>
        {
            var raw = Raw(p);
            return new
            {
                parameter_id = p.Id.Value, source = fromType ? "type" : "instance",
                storage_type = p.StorageType.ToString(), data_type = p.Definition.GetDataType().TypeId,
                has_value = p.HasValue, value = raw,
                display_value = raw == null ? null : raw as string ?? p.AsValueString() ?? raw.ToString(),
                is_read_only = p.IsReadOnly
            };
        }).ToArray();
        // Different shared and built-in parameters may have identical display names.
        return matches.Length switch { 0 => null, 1 => matches[0], _ => new { ambiguous = true, matches } };
    }
}
