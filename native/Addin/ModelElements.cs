using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static ElementId CategoryId(Document doc, string name)
    {
        var category = name.StartsWith("OST_", StringComparison.OrdinalIgnoreCase)
            && Enum.TryParse<BuiltInCategory>(name, true, out var key)
            ? Category.GetCategory(doc, key)
            : doc.Settings.Categories.Cast<Category>()
                .FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return category?.Id ?? throw new ArgumentException($"Unknown category '{name}'. Use an exact local name or OST_ key.");
    }

    private static ElementId? LevelId(Document doc, JsonElement args)
    {
        var name = Text(args, "level_name");
        if (args.TryGetProperty("level_id", out var value))
        {
            if (name != null) throw new ArgumentException("Supply either level_id or level_name.");
            var id = new ElementId(ParseId(value));
            if (doc.GetElement(id) is not Level) throw new ArgumentException($"No level with ID {id.Value}.");
            return id;
        }
        if (name == null) return null;
        using var collector = new FilteredElementCollector(doc);
        var levels = collector.OfClass(typeof(Level)).Cast<Level>()
            .Where(level => level.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return levels.Length == 1 ? levels[0].Id
            : throw new ArgumentException($"Found {levels.Length} levels named '{name}'. Use list_levels and supply level_id.");
    }

    private static FilteredElementCollector Instances(Document doc, JsonElement args)
    {
        var category = CategoryId(doc, Text(args, "category_name")!);
        var level = LevelId(doc, args);
        var view = args.TryGetProperty("view_id", out var value) ? new ElementId(ParseId(value)) : null;
        if (view != null && !FilteredElementCollector.IsViewValidForElementIteration(doc, view))
            throw new ArgumentException($"Cannot collect elements from view {view.Value}.");
        var collector = view == null ? new FilteredElementCollector(doc) : new FilteredElementCollector(doc, view);
        collector.OfCategoryId(category).WhereElementIsNotElementType();
        if (level != null) collector.WherePasses(new ElementLevelFilter(level));
        return collector;
    }

    private static object Filter(Document doc, JsonElement args, CancellationToken token)
    {
        using var collector = Instances(doc, args);
        if (!args.TryGetProperty("where", out var where))
            return Elements(doc, collector.ToElementIds().OrderBy(id => id.Value).ToArray(), args);

        var parameter = Text(where, "parameter_name")!;
        var state = Text(where, "state")!;
        var value = where.TryGetProperty("value", out var field) ? field.GetString() : null;
        var expected = new GroupKey(state, value);
        var classify = Classifier(doc, "parameter", parameter);
        var matches = new List<ElementId>();
        foreach (Element element in collector)
        {
            token.ThrowIfCancellationRequested();
            if (classify(element) == expected) matches.Add(element.Id);
        }
        matches.Sort((a, b) => a.Value.CompareTo(b.Value));
        return Elements(doc, matches, args);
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
            type_name = TypeName(t), revit_class = t.GetType().Name
        }, 150);
        result["truncated"] = result["has_more"];
        return result;
    }

    private static object Elements(Document doc, IReadOnlyList<ElementId> ids, JsonElement args, bool details = false)
    {
        var names = Names(args, "parameter_names");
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
            if (details)
            {
                row["unique_id"] = element.UniqueId;
                row["revit_class"] = element.GetType().Name;
                row["host_id"] = (element as FamilyInstance)?.Host?.Id.Value;
                row["location_ft"] = Location(element);
                if (element is FamilyInstance instance && instance.Location is LocationPoint)
                {
                    // A flip changes these axes without moving the insertion point.
                    row["hand_axis"] = instance.HandOrientation is XYZ hand ? Point(hand) : null;
                    row["facing_axis"] = instance.FacingOrientation is XYZ facing ? Point(facing) : null;
                }
                if (element is Room room) row["room"] = RoomInfo(room);
            }
            if (details || names.Length > 0) row["typed_properties"] = Parameters(element, type, names);
            return row;
        }
        return Page(args, "elements", ids, Describe, details && names.Length == 0 ? 10 : 100);
    }

    private static double[] Point(XYZ p) => [p.X, p.Y, p.Z];

    private static object? Location(Element element) => element.Location switch
    {
        LocationPoint p => new { point = Point(p.Point) },
        LocationCurve { Curve: { } c } => CurveInfo(c),
        _ => null
    };

    private static object CurveInfo(Curve curve)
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
        if (Enum.TryParse<BuiltInParameter>(name, out var key) && Enum.IsDefined(key))
            return owner.get_Parameter(key) is { } parameter ? [parameter] : [];
        return owner.GetParameters(name);
    }

    private static Dictionary<string, object?> Parameters(Element element, ElementType? type, string[] names)
    {
        var result = new Dictionary<string, object?>();
        if (names.Length == 0)
        {
            foreach (var group in element.Parameters.Cast<Parameter>().GroupBy(p => p.Definition.Name))
                result[group.Key] = ParameterValues(group, element is ElementType);
            return result;
        }
        foreach (string name in names)
        {
            var found = FindParameter(element, name);
            bool fromType = element is ElementType || (found.Count == 0 && type != null);
            if (found.Count == 0 && type != null && element is not ElementType) found = FindParameter(type, name);
            result[name] = ParameterValues(found, fromType);
        }
        return result;
    }

    private static object? ParameterValues(IEnumerable<Parameter> parameters, bool fromType)
    {
        var matches = parameters.Select(p =>
        {
            object? raw = !p.HasValue ? null : p.StorageType switch
            {
                StorageType.Double => p.AsDouble(),
                StorageType.Integer => p.AsInteger(),
                StorageType.String => p.AsString(),
                StorageType.ElementId => p.AsElementId().Value,
                _ => null
            };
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
