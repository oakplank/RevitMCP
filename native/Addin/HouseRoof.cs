using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal sealed partial class HousePlacement
{
    private static void CheckThickness(string id, HostObjAttributes type, double thickness)
    {
        using var layers = type.GetCompoundStructure();
        if (layers == null) throw Error(id, $"Type {type.Id.Value} has no measurable layer assembly.");
        Close(id, $"type {type.Id.Value} thickness", layers.GetWidth(), thickness);
    }

    private FootPrintRoof CreateRoof(PlanRoof r)
    {
        var type = Get<RoofType>(r.TypeId);
        CheckThickness(r.Id, type, r.Thickness);
        using var profile = new CurveArray();
        for (int i = 0; i < r.Boundary.Length; i++)
            profile.Append(Line.CreateBound(Point(r.Boundary[i]), Point(r.Boundary[(i + 1) % r.Boundary.Length])));
        // The Revit API needs a non-null array on entry despite the out signature.
        var edges = new ModelCurveArray();
        var roof = doc.Create.NewFootPrintRoof(profile, level, type, out edges);
        // Revit may reverse or reorder the curves. The input edge number belongs to the drawing.
        foreach (ModelCurve edge in edges)
        {
            int i = EdgeIndex(edge.GeometryCurve, r.Boundary);
            if (i < 0) throw Error(r.Id, "Could not match a footprint edge to the requested boundary.");
            roof.set_DefinesSlope(edge, r.Slopes(i));
            if (r.Slopes(i)) roof.set_SlopeAngle(edge, r.Pitch);
        }
        Offset(r.Id, roof, BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM, r.Underside);
        return roof;
    }

    private void AlignHosts()
    {
        bool changed = false;
        foreach (var w in plan.Walls)
        {
            if (w.Exterior == null) continue;
            var wall = Get<Wall>(ids[w.Id]);
            if (Along(w.Id, wall.Orientation, w.Normal(w.Exterior))) continue;
            wall.Flip();
            changed = true;
        }
        // Measure the lower face before applying one vertical correction to a new roof.
        foreach (var r in plan.Roofs)
        {
            var roof = Get<FootPrintRoof>(ids[r.Id]);
            double bottom = r.Pitched ? RoofFaces(r, roof, false).Low : HorizontalFaces(r.Id, roof, false).Z;
            double correction = z + r.Underside - bottom;
            if (Math.Abs(correction) <= Tol) continue;
            var key = BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM;
            Offset(r.Id, roof, key, Length(roof, key) + correction);
            changed = true;
        }
        if (changed) doc.Regenerate();
    }

    private void AttachWalls()
    {
        bool changed = false;
        foreach (var w in plan.Walls.Where(w => w.TopRoof != null))
        {
#if REVIT2025
            throw Error(w.Id, "top_roof requires Revit 2027. Omit it to use a fixed-height wall in 2025.");
#else
            var wall = Get<Wall>(ids[w.Id]);
            wall.AddAttachment(new ElementId(ids[w.TopRoof!]), AttachmentLocation.Top);
            changed = true;
#endif
        }
        if (changed) doc.Regenerate();
    }

    private void VerifyAttachment(PlanWall w, Wall wall)
    {
#if !REVIT2025
        if (w.TopRoof != null && !wall.GetAttachmentIds(AttachmentLocation.Top).Any(e => e.Value == ids[w.TopRoof]))
            throw Error(w.Id, $"The wall did not attach to {w.TopRoof}.");
#endif
    }

    private static (double Low, double High, double Area, double Pitch) RoofFaces(PlanRoof r, FootPrintRoof roof, bool top)
    {
        // Revit can return unresolved GetBottomFaces references on a new footprint roof.
        // Use the actual solids and check both direction and pitch for every sloping face.
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        using var geometry = roof.get_Geometry(options);
        double low = double.PositiveInfinity, high = double.NegativeInfinity, area = 0, pitch = 0;
        var planes = new HashSet<int>();
        foreach (var solid in geometry.OfType<Solid>().Where(s => s.Volume > 0))
        foreach (Face face in solid.Faces)
        {
            if (face is not PlanarFace plane) throw Error(r.Id, "A roof face is not planar.");
            var n = plane.FaceNormal;
            double vertical = n.Z * (top ? 1 : -1);
            if (vertical < 1e-8) continue; // Vertical fascia or the opposite side.
            pitch = Math.Sqrt(n.X * n.X + n.Y * n.Y) / vertical;
            if (Math.Abs(Math.Atan(pitch) - Math.Atan(r.Pitch)) > AngleTol)
                throw Error(r.Id, $"Expected roof pitch {r.Pitch:G8}, measured {pitch:G8}.");
            var inward = XY(n) * ((top ? -1 : 1) / (pitch * vertical));
            int i = -1;
            for (int j = 0; j < 4; j++)
            {
                var v = r.Boundary[(j + 2) % 4] - r.Boundary[(j + 1) % 4];
                if (r.Slopes(j) && inward.Dot(v) >= Math.Cos(AngleTol) * v.Length()) i = j;
            }
            if (i < 0) throw Error(r.Id, "A roof plane rises from the wrong eave.");
            planes.Add(i);
            using var mesh = face.Triangulate();
            foreach (var p in mesh.Vertices)
            {
                low = Math.Min(low, p.Z);
                high = Math.Max(high, p.Z);
            }
            area += face.Area;
        }
        if (!planes.SetEquals(Enumerable.Range(0, 4).Where(r.Slopes)))
            throw Error(r.Id, $"Expected {r.Shape} planes. Measured {planes.Count} slope directions.");
        return (low, high, area, pitch);
    }

    private static (double Z, double Area) HorizontalFaces(string id, HostObject host, bool top)
    {
        var refs = top ? HostObjectUtils.GetTopFaces(host) : HostObjectUtils.GetBottomFaces(host);
        double? elevation = null;
        double area = 0;
        foreach (var reference in refs)
        {
            if (host.GetGeometryObjectFromReference(reference) is not PlanarFace face
                || face.FaceNormal.Z * (top ? 1 : -1) < Math.Cos(AngleTol))
                throw Error(id, "The resulting slab has a sloped or nonplanar face.");
            elevation ??= face.Origin.Z;
            Close(id, "face elevation", face.Origin.Z, elevation.Value);
            area += face.Area;
        }
        return (elevation ?? throw Error(id, "Cannot measure a horizontal slab face."), area);
    }

    private object MeasureSlab(string id, HostObject host, double expectedTop, double? expectedThickness)
    {
        var (top, area) = HorizontalFaces(id, host, true);
        var (underside, _) = HorizontalFaces(id, host, false);
        Close(id, "top", top, expectedTop);
        if (expectedThickness.HasValue)
        {
            Close(id, "thickness", top - underside, expectedThickness.Value);
            Close(id, "underside", underside, expectedTop - expectedThickness.Value);
        }
        return new
        {
            type_id = host.GetTypeId().Value, top_ft = top, underside_ft = underside,
            thickness_ft = top - underside, area_sq_ft = area
        };
    }

    private object MeasureRoof(PlanRoof r)
    {
        var roof = Get<FootPrintRoof>(ids[r.Id]);
        if (roof.get_Parameter(BuiltInParameter.ROOF_BASE_LEVEL_PARAM)?.AsElementId() != level.Id
            || roof.GetTypeId().Value != r.TypeId || !SameBoundary(roof, r.Boundary))
            throw Error(r.Id, "The resulting roof type, level or boundary changed.");
        if (!r.Pitched) return MeasureSlab(r.Id, roof, z + r.Underside + r.Thickness, r.Thickness);
        var slopes = new List<int>();
        foreach (ModelCurveArray loop in roof.GetProfiles())
        foreach (ModelCurve edge in loop)
        {
            int i = EdgeIndex(edge.GeometryCurve, r.Boundary);
            if (roof.get_DefinesSlope(edge)) slopes.Add(i);
        }
        slopes.Sort();
        if (!slopes.SequenceEqual(Enumerable.Range(0, r.Boundary.Length).Where(r.Slopes)))
            throw Error(r.Id, "Revit changed which edges define the roof slope.");
        var bottom = RoofFaces(r, roof, false);
        var top = RoofFaces(r, roof, true);
        Close(r.Id, "eave underside", bottom.Low, z + r.Underside);
        Close(r.Id, "rise", bottom.High - bottom.Low, r.Rise);
        using var layers = Get<RoofType>(r.TypeId).GetCompoundStructure();
        Close(r.Id, "roof thickness", layers.GetWidth(), r.Thickness);
        return new
        {
            type_id = roof.GetTypeId().Value, shape = r.Shape, slope_edges = slopes, pitch = top.Pitch,
            top_ft = top.High, underside_ft = bottom.Low, rise_ft = bottom.High - bottom.Low,
            thickness_ft = layers.GetWidth(), area_sq_ft = top.Area
        };
    }
}
