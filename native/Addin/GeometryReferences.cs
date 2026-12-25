using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Walk symbol geometry with its transform. Revit's transformed instance
    // copies do not carry usable references for associative dimensions.
    private static object GeometryReferences(Document doc, JsonElement args, CancellationToken token)
    {
        var element = Required<Element>(doc, args, "element_id");
        int limit = Number(args, "limit", 100);
        int offset = Number(args, "offset", 0);
        string? filter = Text(args, "kind");
        bool Include(string kind) => filter == null || kind == filter;
        var seen = new HashSet<string>();
        var references = new List<object>();
        bool more = false;
        void Add(Reference? r, string kind, object? geometry)
        {
            if (r == null || more) return;
            var key = r.ConvertToStableRepresentation(doc);
            if (!seen.Add(key) || seen.Count <= offset) return;
            if (references.Count >= limit) { more = true; return; }
            references.Add(new { kind, stable_reference = key, geometry_ft = geometry });
        }
        if (element is FamilyInstance instance)
        {
            foreach (var kind in Enum.GetValues<FamilyInstanceReferenceType>())
            {
                if (more) break;
                if (kind == FamilyInstanceReferenceType.NotAReference || !Include(kind.ToString())) continue;
                foreach (var reference in instance.GetReferences(kind) ?? [])
                {
                    token.ThrowIfCancellationRequested();
                    Add(reference, kind.ToString(), null);
                    if (more) break;
                }
            }
        }
        void Walk(GeometryElement? geometry, Transform t, int depth)
        {
            if (geometry == null || depth > 12) return;
            foreach (var item in geometry)
            {
                token.ThrowIfCancellationRequested();
                if (more) break;
                if (item is GeometryInstance child)
                    Walk(child.GetSymbolGeometry(), t.Multiply(child.Transform), depth + 1);
                if (Include("line") && item is Line { IsBound: true } line)
                    Add(line.Reference, "line", CurveInfo(line.CreateTransformed(t)));
                if (item is not Solid solid) continue;
                if (Include("planar_face"))
                {
                    foreach (Face face in solid.Faces)
                    {
                        if (more) break;
                        token.ThrowIfCancellationRequested();
                        if (face is PlanarFace plane && plane.Reference != null)
                            Add(plane.Reference, "planar_face", new
                            {
                                origin = Point(t.OfPoint(plane.Origin)), normal = Point(t.OfVector(plane.FaceNormal).Normalize()),
                                area_sq_ft = plane.Area, material_id = IdValue(plane.MaterialElementId),
                                painted_material_id = element is HostObject && doc.IsPainted(element.Id, plane)
                                    ? IdValue(doc.GetPaintedMaterial(element.Id, plane)) : null
                            });
                    }
                }
                if (!Include("straight_edge") || more) continue;
                foreach (Edge edge in solid.Edges)
                {
                    if (more) break;
                    token.ThrowIfCancellationRequested();
                    if (edge.AsCurve() is Line { IsBound: true } axis)
                        Add(edge.Reference, "straight_edge", CurveInfo(axis.CreateTransformed(t)));
                }
            }
        }
        if (!more && filter is null or "line" or "planar_face" or "straight_edge")
        {
            using var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            Walk(element.get_Geometry(options), Transform.Identity, 0);
        }
        return new
        {
            status = "success", element_id = element.Id.Value, references, truncated = more,
            has_more = more, next_offset = more ? offset + references.Count : (int?)null
        };
    }
}
