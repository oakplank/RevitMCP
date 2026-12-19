using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object GeometryPage(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        var ids = session.Resolve(ui, args, token, op == "find_intersections" ? 50 : 50_000);
        var hosts = op == "get_element_relationships" && Flag(args, "include_dependents")
            ? HostedFamilies(doc, ids.Skip(Number(args, "offset", 0)).Take(Number(args, "limit", 25)), token)
            : null;
        var data = Page(args, "elements", ids, id =>
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            return op switch
            {
                "get_element_locations" => Placement(e, args),
                "get_element_relationships" => Relationships(e, args, hosts),
                "check_wall_openings" => new { element_id = e.Id.Value, host_id = (e as FamilyInstance)?.Host?.Id.Value, opening = WallOpening.Inspect(e).Report() },
                "get_related_element_properties" => RelatedParameters(e, args),
                "get_element_materials" => Materials(e),
                "find_intersections" => Intersections(e, args),
                _ => throw new ArgumentException("Unknown geometry query.")
            };
        }, 25);
        if (op == "get_element_locations") data["length_unit"] = Text(args, "length_unit") ?? "ft";
        return data;
    }

    private static object Placement(Element e, JsonElement args)
    {
        string unit = Text(args, "length_unit") ?? "ft";
        double scale = UnitUtils.ConvertFromInternalUnits(1, DisplayUnit(unit));
        double[] Scaled(XYZ p) => Point(p * scale);
        object? placement = null;
        if (e.Location is LocationPoint site)
        {
            double? degrees = null;
            try { degrees = site.Rotation * 180 / Math.PI; }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { } // Rooms and groups have points but no rotation.
            placement = new { point = Scaled(site.Point), rotation_degrees = degrees };
        }
        if (e.Location is LocationCurve { Curve: { } curve })
        {
            var values = CurveInfo(curve);
            foreach (var key in new[] { "start", "end", "center", "midpoint" })
                if (values.GetValueOrDefault(key) is double[] point) values[key] = point.Select(v => v * scale).ToArray();
            foreach (var key in new[] { "radius", "length" })
                if (values.GetValueOrDefault(key) is double value) values[key] = value * scale;
            placement = values;
        }
        var view = args.TryGetProperty("view_id", out _) ? Required<View>(e.Document, args, "view_id") : null;
        using var box = Flag(args, "include_bounding_box", true) ? e.get_BoundingBox(view) : null;
        var family = e as FamilyInstance;
        var instance = (e as Instance)?.GetTransform();
        var adaptive = new List<object>();
        if (Flag(args, "include_adaptive_points") && family != null && AdaptiveComponentInstanceUtils.IsAdaptiveComponentInstance(family))
            foreach (var id in AdaptiveComponentInstanceUtils.GetInstancePlacementPointElementRefIds(family))
                if (e.Document.GetElement(id) is ReferencePoint p) adaptive.Add(new { id = id.Value, point = Scaled(p.Position) });
        return new
        {
            element_id = e.Id.Value, unique_id = e.UniqueId, category = e.Category?.Name, location = placement, pinned = e.Pinned,
            bounds = box == null ? null : new { min = Scaled(box.Min), max = Scaled(box.Max) },
            origin = instance == null ? null : Scaled(instance.Origin),
            hand_axis = family?.HandOrientation is XYZ h ? Point(h) : null,
            facing_axis = family?.FacingOrientation is XYZ f ? Point(f) : null,
            hand_flipped = family?.HandFlipped, facing_flipped = family?.FacingFlipped, mirrored = family?.Mirrored,
            adaptive_points = adaptive
        };
    }

    private static IEnumerable<(string Kind, Element Item, int Depth)> Parents(Element source, int depth)
    {
        var seen = new HashSet<ElementId> { source.Id };
        var queue = new Queue<(Element E, int Depth)>();
        queue.Enqueue((source, 0));
        while (queue.TryDequeue(out var entry))
        {
            if (entry.Depth >= depth || entry.E is not FamilyInstance f) continue;
            foreach (var (role, related) in new[] { ("host", f.Host), ("super_component", f.SuperComponent) })
            {
                if (related == null || !seen.Add(related.Id)) continue;
                yield return (role, related, entry.Depth + 1);
                queue.Enqueue((related, entry.Depth + 1));
            }
        }
    }

    private static object Identity(Element e) => new
    {
        element_id = e.Id.Value, revit_class = e.GetType().Name, category = e.Category?.Name,
        name = e.Name, type_id = IdValue(e.GetTypeId())
    };

    // A face-hosted family can survive deletion of the host. Revit then omits
    // it from both dependents and inserts. Ask each instance for its actual
    // host once for the requested page, only for the extended query.
    private static Dictionary<ElementId, List<ElementId>> HostedFamilies(Document doc, IEnumerable<ElementId> page, CancellationToken token)
    {
        var result = page.Distinct().ToDictionary(i => i, _ => new List<ElementId>());
        if (result.Count == 0) return result;
        using var collector = new FilteredElementCollector(doc);
        foreach (FamilyInstance child in collector.OfClass(typeof(FamilyInstance)))
        {
            token.ThrowIfCancellationRequested();
            if (child.Host is { } host && result.TryGetValue(host.Id, out var children)) children.Add(child.Id);
        }
        return result;
    }

    private static object Relationships(Element e, JsonElement args, Dictionary<ElementId, List<ElementId>>? hosts)
    {
        var family = e as FamilyInstance;
        var doc = e.Document;
        int max = Number(args, "max_children", 50);
        var inserts = (e as HostObject)?.FindInserts(true, true, true, true) ?? [];
        using var familyFilter = new ElementClassFilter(typeof(FamilyInstance));
        IEnumerable<ElementId> hosted = hosts != null ? hosts[e.Id] : e is HostObject
            ? e.GetDependentElements(familyFilter).Where(id => doc.GetElement(id) is FamilyInstance f && f.Host?.Id == e.Id) : [];
        var children = (family?.GetSubComponentIds() ?? []).Concat(inserts).Concat(hosted)
            .Distinct().OrderBy(i => i.Value).ToArray();
        var deps = Flag(args, "include_dependents") ? e.GetDependentElements(null).Where(i => i != e.Id).OrderBy(i => i.Value).ToArray() : null;
        return new
        {
            element_id = e.Id.Value, host_id = family?.Host?.Id.Value, parent_id = family?.SuperComponent?.Id.Value,
            level_id = IdValue(e.LevelId), group_id = IdValue(e.GroupId), owner_view_id = IdValue(e.OwnerViewId),
            room_id = family?.Room?.Id.Value, from_room_id = family?.FromRoom?.Id.Value, to_room_id = family?.ToRoom?.Id.Value,
            parents = Parents(e, Number(args, "max_depth", 5)).Select(p => new { kind = p.Kind, depth = p.Depth, element = Identity(p.Item) }).ToArray(),
#if !REVIT2025
            attached_top_ids = (e as Wall)?.GetAttachmentIds(AttachmentLocation.Top).Select(i => i.Value).ToArray(),
            attached_base_ids = (e as Wall)?.GetAttachmentIds(AttachmentLocation.Base).Select(i => i.Value).ToArray(),
#endif
            checked_hosted_families = hosts != null, insert_count = inserts.Count, child_count = children.Length, children = children.Take(max).Select(doc.GetElement).OfType<Element>().Select(Identity).ToArray(),
            dependent_count = deps?.Length, dependent_ids = deps?.Take(max).Select(i => i.Value).ToArray()
        };
    }

    private static object RelatedParameters(Element e, JsonElement args)
    {
        var doc = e.Document;
        var names = Names(args, "related_parameter_names");
        var source = Names(args, "source_parameter_names");
        var related = Parents(e, Number(args, "max_depth", 5)).ToList();
        if (doc.GetElement(e.LevelId) is Level level) related.Add(("level", level, 1));
        return new
        {
            element_id = e.Id.Value,
            source = source.Length == 0 ? null : Parameters(e, doc.GetElement(e.GetTypeId()) as ElementType, source),
            related = related.Select(r => new
            {
                kind = r.Kind, depth = r.Depth, element = Identity(r.Item),
                typed_properties = Parameters(r.Item, doc.GetElement(r.Item.GetTypeId()) as ElementType, names)
            }).ToArray()
        };
    }

    private static object Materials(Element e)
    {
        var doc = e.Document;
        var host = e as HostObjAttributes ?? doc.GetElement(e.GetTypeId()) as HostObjAttributes;
        using var assembly = host?.GetCompoundStructure();
        var materials = new List<object>();
        foreach (bool paint in new[] { false, true })
        foreach (var id in e.GetMaterialIds(paint))
        {
            if (doc.GetElement(id) is not Material material) continue;
            materials.Add(new
            {
                material_id = id.Value, name = material.Name, color = Hex(material.Color), transparency = material.Transparency,
                painted = paint, area_sq_ft = e.GetMaterialArea(id, paint), volume_cu_ft = paint ? (double?)null : e.GetMaterialVolume(id)
            });
        }
        return new
        {
            element_id = e.Id.Value, materials,
            layers = assembly?.GetLayers().Select((layer, index) => new
            {
                index, function = layer.Function.ToString(), width_ft = layer.Width, material_id = IdValue(layer.MaterialId),
                name = doc.GetElement(layer.MaterialId)?.Name
            }).ToArray()
        };
    }

    private static object Intersections(Element e, JsonElement args)
    {
        if (!ElementIntersectsFilter.IsElementSupported(e))
            return new { element_id = e.Id.Value, supported = false, reason = "Unsupported Revit interference source." };
        var doc = e.Document;
        var categories = Names(args, "category_names").Select(name => CategoryId(doc, name)).ToArray();
        using var collector = args.TryGetProperty("view_id", out var id)
            ? new FilteredElementCollector(doc, new ElementId(ParseId(id))) : new FilteredElementCollector(doc);
        using var filter = new ElementIntersectsElementFilter(e);
        int max = Number(args, "max_hits", 50);
        var items = collector.WhereElementIsNotElementType().WherePasses(new ElementMulticategoryFilter(categories))
            .WherePasses(filter).Where(x => x.Id != e.Id).Take(max + 1).ToArray();
        return new
        {
            element_id = e.Id.Value, supported = true, hits = items.Take(max).Select(Identity).ToArray(), truncated = items.Length > max
        };
    }
}
