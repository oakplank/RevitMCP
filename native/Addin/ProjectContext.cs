using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static void Scope(Document doc, JsonElement args, FilteredElementCollector elements)
    {
        if (args.TryGetProperty("workset_id", out var workset))
        {
            var id = new WorksetId(workset.GetInt32());
            if (doc.GetWorksetTable().GetWorkset(id) == null) throw new ArgumentException("Unknown workset_id.");
            elements.WherePasses(new ElementWorksetFilter(id));
        }
        if (args.TryGetProperty("design_option_id", out _))
            elements.WherePasses(new ElementDesignOptionFilter(Required<DesignOption>(doc, args, "design_option_id").Id));
        if (Flag(args, "main_model_only"))
            elements.WherePasses(new ElementDesignOptionFilter(ElementId.InvalidElementId));
        if (args.TryGetProperty("phase_id", out _))
        {
            var phase = Required<Phase>(doc, args, "phase_id");
            var statuses = Names(args, "phase_statuses").Select(s => Enum.Parse<ElementOnPhaseStatus>(s, true)).ToArray();
            elements.WherePasses(new ElementPhaseStatusFilter(phase.Id, statuses));
        }
    }

    private static object LinkInfo(RevitLinkInstance link)
    {
        var linked = link.GetLinkDocument();
        var type = (RevitLinkType)link.Document.GetElement(link.GetTypeId());
        using var t = link.GetTransform();
        return new
        {
            link_instance_id = link.Id.Value, link_unique_id = link.UniqueId, link_type_id = type.Id.Value,
            name = link.Name, loaded = linked != null, nested = type.IsNestedLink,
            to_host = new { origin_ft = Point(t.Origin), x_axis = Point(t.BasisX), y_axis = Point(t.BasisY),
                z_axis = Point(t.BasisZ), mirrored = t.HasReflection }
        };
    }

    private static Document LoadedLink(RevitLinkInstance link) => link.GetLinkDocument()
        ?? throw new ArgumentException($"Link {link.Id.Value} is unloaded. Read get_project_context for available placements.");

    private static object ProjectContext(Document host, JsonElement args)
    {
        var source = args.TryGetProperty("link_instance_id", out _) ? Required<RevitLinkInstance>(host, args, "link_instance_id") : null;
        var doc = source == null ? host : LoadedLink(source);
        using var worksets = new FilteredWorksetCollector(doc);
        using var options = new FilteredElementCollector(doc);
        using var links = new FilteredElementCollector(host);
        return new
        {
            status = "success", document_id = DocumentId(host), link_instance_id = source?.Id.Value,
            phases = doc.Phases.Cast<Phase>().Select(p => new { id = p.Id.Value, name = p.Name }).ToArray(),
            workshared = doc.IsWorkshared,
            worksets = worksets.OfKind(WorksetKind.UserWorkset).ToWorksets().OrderBy(w => w.Id.IntegerValue)
                .Select(w => new { id = w.Id.IntegerValue, name = w.Name, open = w.IsOpen }).ToArray(),
            active_design_option_id = IdValue(DesignOption.GetActiveDesignOptionId(doc)),
            design_options = options.OfClass(typeof(DesignOption)).Cast<DesignOption>().OrderBy(o => o.Id.Value).Select(o =>
            {
                var set = o.get_Parameter(BuiltInParameter.OPTION_SET_ID)?.AsElementId();
                return new { id = o.Id.Value, name = o.Name, primary = o.IsPrimary, set_id = IdValue(set),
                    set_name = set == null ? null : doc.GetElement(set)?.Name };
            }).ToArray(),
            links = source != null ? null : links.OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
                .OrderBy(l => l.Id.Value).Select(LinkInfo).ToArray()
        };
    }

    // Linked IDs are scoped to their document. Keep them out of host selection
    // handles, and transform points and vectors separately (no offset for axes).
    private static object LinkedElements(Document host, JsonElement args, CancellationToken token)
    {
        var link = Required<RevitLinkInstance>(host, args, "link_instance_id");
        var doc = LoadedLink(link);
        var matches = MatchingIds(doc, args, token, out _);
        using var transform = link.GetTransform();
        var names = Names(args, "parameter_names");
        var page = Page(args, "elements", matches, id =>
        {
            token.ThrowIfCancellationRequested();
            var e = doc.GetElement(id);
            var type = doc.GetElement(e.GetTypeId()) as ElementType;
            var family = e as FamilyInstance;
            object? bounds = null;
            if (Flag(args, "include_bounds"))
            {
                using var box = e.get_BoundingBox(null);
                if (box != null)
                {
                    var corners = BoxPoints(box).Select(transform.OfPoint).ToArray();
                    bounds = new
                    {
                        min = new[] { corners.Min(p => p.X), corners.Min(p => p.Y), corners.Min(p => p.Z) },
                        max = new[] { corners.Max(p => p.X), corners.Max(p => p.Y), corners.Max(p => p.Z) }
                    };
                }
            }
            object? location = null;
            if (e.Location is LocationPoint point)
                location = new { point = Point(transform.OfPoint(point.Point)) };
            else if (e.Location is LocationCurve { Curve: { } curve })
            {
                using var axis = curve.CreateTransformed(transform);
                location = CurveInfo(axis);
            }
            return new
            {
                linked_element_id = e.Id.Value, linked_unique_id = e.UniqueId, linked_type_id = IdValue(e.GetTypeId()),
                linked_level_id = IdValue(e.LevelId), linked_host_id = family?.Host?.Id.Value,
                has_phase_parameters = e.HasPhases(), phase_status = args.TryGetProperty("phase_id", out var phase)
                    ? e.GetPhaseStatus(new ElementId(ParseId(phase))).ToString() : null,
                category = e.Category?.Name, name = e.Name, family_name = type?.FamilyName, type_name = type == null ? null : TypeName(type),
                host_location_ft = location, host_bounds_ft = bounds,
                host_facing_axis = family?.FacingOrientation is XYZ front ? Point(transform.OfVector(front)) : null,
                host_hand_axis = family?.HandOrientation is XYZ hand ? Point(transform.OfVector(hand)) : null,
                typed_properties = names.Length > 0 ? Parameters(e, type, names) : null
            };
        }, 50);
        page["link"] = LinkInfo(link);
        page["document_id"] = DocumentId(host);
        return page;
    }
}
