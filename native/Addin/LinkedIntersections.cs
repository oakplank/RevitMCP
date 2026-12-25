using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private readonly record struct IntersectionHit(Element Target, long? SourcePartId = null, double? VolumeMm3 = null);

    // Revit's interference filter can use a simplified family on the target side.
    // Use the bounds only to find candidates, then test both solids at Fine detail.
    private sealed class ClashGeometry : IDisposable
    {
        internal readonly List<(Solid Body, XYZ Lo, XYZ Hi, long PartId)> Solids = [];
        internal string? Gap;
        private int objects;

        private void Collect(long partId, GeometryElement? geometry, Transform placement, int depth, CancellationToken token)
        {
            if (geometry == null || depth > 12)
            {
                Gap ??= "Missing or deeply nested geometry.";
                return;
            }
            foreach (var item in geometry)
            {
                token.ThrowIfCancellationRequested();
                if (++objects > 4096 || Solids.Count >= 64)
                {
                    Gap ??= "Geometry exceeds the solid check limit.";
                    return;
                }
                if (item is GeometryInstance instance)
                {
                    using var nested = instance.GetSymbolGeometry();
                    using var combined = placement.Multiply(instance.Transform);
                    Collect(partId, nested, combined, depth + 1, token);
                }
                else if (item is Mesh) Gap ??= "Mesh encountered. Only solids were checked.";
                else if (item is Solid solid && solid.Faces.Size > 0)
                {
                    if (solid.Volume == 0)
                    {
                        Gap ??= "Geometry without volume.";
                        continue;
                    }
                    // A solid's box is relative to its own axes. Keep a copy of
                    // the solid while the enclosing geometry is disposed.
                    using var bounds = solid.GetBoundingBox();
                    using var axes = placement.Multiply(bounds.Transform);
                    var corners = BoxPoints(bounds).Select(axes.OfPoint).ToArray();
                    var lo = new XYZ(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Min(p => p.Z));
                    var hi = new XYZ(corners.Max(p => p.X), corners.Max(p => p.Y), corners.Max(p => p.Z));
                    Solids.Add((SolidUtils.CreateTransformed(solid, placement), lo, hi, partId));
                }
            }
        }

        internal void Read(Element part, Transform placement, Options options, CancellationToken token)
        {
            if (part is Wall { CurtainGrid: not null })
            {
                Gap ??= "Supply curtain panels and mullions separately.";
                return;
            }
            int before = Solids.Count;
            try
            {
                using var geometry = part.get_Geometry(options);
                Collect(part.Id.Value, geometry, placement, 0, token);
                if (Solids.Count == before) Gap ??= $"No usable solid for {part.Id.Value}.";
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                Gap ??= $"Revit could not read all solids for {part.Id.Value}.";
            }
        }

        internal Outline Extent() => new(
            new XYZ(Solids.Min(s => s.Lo.X), Solids.Min(s => s.Lo.Y), Solids.Min(s => s.Lo.Z)),
            new XYZ(Solids.Max(s => s.Hi.X), Solids.Max(s => s.Hi.Y), Solids.Max(s => s.Hi.Z)));

        internal IntersectionHit? FirstOverlap(Element item, ClashGeometry target, ref int remaining, CancellationToken token)
        {
            foreach (var a in Solids)
            foreach (var b in target.Solids)
            {
                if (a.Hi.X < b.Lo.X || a.Lo.X > b.Hi.X || a.Hi.Y < b.Lo.Y || a.Lo.Y > b.Hi.Y ||
                    a.Hi.Z < b.Lo.Z || a.Lo.Z > b.Hi.Z) continue;
                token.ThrowIfCancellationRequested();
                if (--remaining < 0) return null;
                try
                {
                    using var common = BooleanOperationsUtils.ExecuteBooleanOperation(a.Body, b.Body, BooleanOperationsType.Intersect);
                    double volume = Math.Abs(common.Volume);
                    if (volume > 0) return new IntersectionHit(item, a.PartId, volume * 304.8 * 304.8 * 304.8);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    target.Gap ??= "Revit could not resolve the solid intersection.";
                }
            }
            return null;
        }

        public void Dispose()
        {
            foreach (var item in Solids) item.Body.Dispose();
        }
    }

    // Only the source crosses the document boundary, in the coordinates of this placement.
    private static (IntersectionHit[] Hits, string? Gap, int Nearby) LinkedIntersections(Element source, Document linked,
        Transform toLink, ElementMulticategoryFilter categories, int limit, CancellationToken token)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        using var shape = new ClashGeometry();
        var parts = new Queue<Element>([source]);
        var seen = new HashSet<ElementId> { source.Id };
        while (parts.TryDequeue(out var part))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var id in MeasurementParts(part))
                {
                    if (!seen.Add(id)) continue;
                    if (seen.Count > 64) { shape.Gap ??= "Source has more than 64 parts."; break; }
                    if (part.Document.GetElement(id) is { } child) parts.Enqueue(child);
                    else shape.Gap ??= $"Could not read part {id.Value}.";
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                shape.Gap ??= $"Revit could not read parts of {part.Id.Value}.";
            }
            shape.Read(part, toLink, options, token);
        }
        if (shape.Solids.Count == 0) return ([], shape.Gap, 0);

        using var extent = shape.Extent();
        using var near = new BoundingBoxIntersectsFilter(extent, 1e-5);
        using var candidates = new FilteredElementCollector(linked);
        var hits = new List<IntersectionHit>();
        int remaining = 4096, inspected = 0;
        foreach (var item in candidates.WhereElementIsNotElementType().WherePasses(categories).WherePasses(near))
        {
            token.ThrowIfCancellationRequested();
            if (inspected == 2048) return (hits.ToArray(), "Too many nearby targets. Narrow the categories.", inspected);
            inspected++;
            using var target = new ClashGeometry();
            target.Read(item, Transform.Identity, options, token);
            if (shape.FirstOverlap(item, target, ref remaining, token) is { } hit)
            {
                hits.Add(hit);
                if (hits.Count > limit) break;
            }
            else if (target.Gap != null) shape.Gap ??= $"Linked target {item.Id.Value}: {target.Gap}";
            if (remaining < 0) return (hits.ToArray(), "Too many solid pairs. Narrow the categories.", inspected);
        }
        return (hits.ToArray(), shape.Gap, inspected);
    }
}
