using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

// Explicit schematic geometry only. Overall dimensions come from the plan.
// Internal proportions are illustrative and have no family or connector data.
internal static class HouseProxy
{
    internal const string Marker = "RevitMCP.SchematicFixture.v1";
    private const double Tol = 1.0 / 304.8;

    private static XYZ Origin(PlanFixture f, double z) => new(f.Point.X, f.Point.Y, z + f.Elevation);
    private static XYZ Front(PlanFixture f) => new(f.Front().X, f.Front().Y, 0);

    internal static DirectShape Create(Document doc, PlanFixture fixture, double z)
    {
        if (fixture.Representation != "geometry" || fixture.Anchor != "back_center" || fixture.Wall != null ||
            fixture.Width is not > 0 || fixture.Depth is not > 0 || fixture.Height is not > 0)
            throw new ArgumentException("Schematic fixtures need a back center, width, depth and height with no host.");
        double w = fixture.Width.Value, d = fixture.Depth.Value, h = fixture.Height.Value;
        string kind = fixture.Kind.ToLowerInvariant();
        var origin = Origin(fixture, z);
        var front = Front(fixture);
        var right = front.CrossProduct(XYZ.BasisZ);
        var parts = new List<GeometryObject>();

        // Width runs from -0.5 to 0.5. Depth and height run from 0 to 1.
        XYZ Point(double x, double y, double t) =>
            origin + right * (w * x) + front * (d * y) + XYZ.BasisZ * (h * t);
        CurveLoop Rect(double left, double rightEdge, double back, double face, double t)
        {
            XYZ a = Point(left, back, t), b = Point(rightEdge, back, t);
            XYZ c = Point(rightEdge, face, t), e = Point(left, face, t);
            return CurveLoop.Create([Line.CreateBound(a, b), Line.CreateBound(b, c),
                Line.CreateBound(c, e), Line.CreateBound(e, a)]);
        }
        CurveLoop Oval(double rx, double y, double ry, double t)
        {
            var loop = new CurveLoop();
            for (int i = 0; i < 4; i++)
                loop.Append(Ellipse.CreateCurve(Point(0, y, t), rx * w, ry * d, right, front,
                    i * Math.PI / 2, (i + 1) * Math.PI / 2));
            return loop;
        }
        CurveLoop Circle(double y, double radius, double t) => Oval(radius / w, y, radius / d, t);
        void Raise(double thickness, CurveLoop outer, CurveLoop? hole = null)
        {
            using (outer)
            using (hole)
                parts.Add(GeometryCreationUtilities.CreateExtrusionGeometry(
                    hole == null ? [outer] : [outer, hole], XYZ.BasisZ, thickness * h));
        }
        void Box(double x1, double x2, double y1, double y2, double bottom, double top, CurveLoop? hole = null) =>
            Raise(top - bottom, Rect(x1, x2, y1, y2, bottom), hole);

        double span = Math.Min(w, d);
        try
        {
            switch (kind)
            {
                case "toilet":
                    Raise(.055, Oval(.33, .45, .29, 0));
                    Raise(.245, Oval(.28, .44, .25, .055));
                    Box(-.25, .25, .10, .41, .30, .36);
                    Box(-.475, .475, .015, .24, .36, .955);
                    Box(-.50, .50, 0, .25, .955, 1);
                    Raise(.04, Oval(.45, .625, .375, .36));
                    Raise(.09, Oval(.45, .625, .375, .40), Oval(.32, .64, .27, .40));
                    Raise(.05, Oval(.47, .625, .375, .49), Oval(.32, .64, .27, .49));
                    break;
                case "vanity sink" or "lavatory" or "sink" or "kitchen sink":
                    CurveLoop Basin(double t) => kind == "kitchen sink"
                        ? Rect(-.37, .37, .24, .88, t) : Oval(.36, .58, .29, t);
                    Box(-.405, .405, .035, .90, 0, .07);
                    Box(-.45, .45, .02, .95, .07, .49);
                    Box(-.45, .45, .02, .95, .49, .72, Basin(.49));
                    Box(-.5, .5, 0, 1, .72, .78, Basin(.72));
                    Box(-.445, -.005, .95, .975, .09, .70);
                    Box(.005, .445, .95, .975, .09, .70);
                    foreach (double x in new[] { -.06, .06 })
                        Box(x - .012, x + .012, .975, 1, .46, .60);
                    Raise(.015, Circle(.58, .04 * span, .49), Circle(.58, .025 * span, .49));
                    Raise(.17, Circle(.13, .033 * span, .78));
                    Box(-.032, .032, .095, .39, .95, 1);
                    Raise(.04, Circle(.355, .028 * span, .91));
                    break;
                case "shower tray" or "shower":
                    Box(-.5, .5, 0, 1, 0, .34);
                    Box(-.5, .5, 0, .045, .34, 1);
                    Box(-.5, -.455, .045, .955, .34, .84);
                    Box(.455, .5, .045, .955, .34, .84);
                    Box(-.5, .5, .955, 1, .34, .62);
                    Raise(.08, Circle(.25, .05 * span, .34), Circle(.25, .033 * span, .34));
                    break;
                default:
                    throw new ArgumentException($"No schematic fixture for '{fixture.Kind}'.");
            }
            var category = new ElementId(BuiltInCategory.OST_PlumbingFixtures);
            if (!DirectShape.IsValidCategoryId(category, doc)) category = new ElementId(BuiltInCategory.OST_GenericModel);
            var shape = DirectShape.CreateElement(doc, category);
            shape.ApplicationId = Marker;
            shape.ApplicationDataId = fixture.Id;
            shape.SetName($"Schematic {kind}");
            shape.SetShape(parts);
            return shape;
        }
        finally
        {
            foreach (var part in parts) part.Dispose();
        }
    }

    private sealed record Bounds(XYZ Anchor, XYZ Front, double Width, double Depth, double Height);

    private static Bounds Inspect(DirectShape instance)
    {
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        using var geometry = instance.get_Geometry(options);
        var points = new List<XYZ>();
        double highest = double.NegativeInfinity;
        XYZ? axis = null;
        foreach (var solid in geometry.OfType<Solid>().Where(s => s.Volume > 0))
        foreach (Edge edge in solid.Edges)
        {
            var samples = edge.Tessellate();
            points.AddRange(samples);
            var a = samples[0];
            var b = samples[^1];
            if (a.Z > highest && Math.Abs(a.Z - b.Z) < 1e-8 && a.DistanceTo(b) > 1e-8)
            {
                highest = a.Z;
                axis = new XYZ(b.X - a.X, b.Y - a.Y, 0).Normalize();
            }
        }
        if (axis == null) throw new InvalidOperationException("No measurable schematic fixture solids.");

        // Each design has a flat rectangular top behind its center (tank lid,
        // faucet or back lip). Recover facing from the model without using the
        // requested angle. A reversed fixture has the same overall dimensions.
        double minZ = points.Min(p => p.Z), maxZ = points.Max(p => p.Z);
        var top = points.Where(p => maxZ - p.Z < 1e-8).ToList();
        static double Mid(List<XYZ> vertices, XYZ dir) =>
            (vertices.Min(dir.DotProduct) + vertices.Max(dir.DotProduct)) / 2;
        XYZ Shift(XYZ dir) => dir * (Mid(points, dir) - Mid(top, dir));
        var front = (Shift(axis) + Shift(XYZ.BasisZ.CrossProduct(axis))).Normalize();
        if (front.IsZeroLength()) throw new InvalidOperationException("Cannot measure schematic fixture facing.");
        var right = front.CrossProduct(XYZ.BasisZ);
        double back = points.Min(front.DotProduct);
        var anchor = right * Mid(points, right) + front * back + XYZ.BasisZ * minZ;
        return new(anchor, front, points.Max(right.DotProduct) - points.Min(right.DotProduct),
            points.Max(front.DotProduct) - back, maxZ - minZ);
    }

    internal static bool Occupies(DirectShape existing, PlanFixture fixture, double z)
    {
        if (existing.ApplicationId != Marker) return false;
        var point = Origin(fixture, z);
        using var box = existing.get_BoundingBox(null);
        if (box != null && (Math.Abs(box.Min.Z - point.Z) > Tol || point.X < box.Min.X - Tol ||
            point.X > box.Max.X + Tol || point.Y < box.Min.Y - Tol || point.Y > box.Max.Y + Tol)) return false;
        return Inspect(existing).Anchor.DistanceTo(point) <= Tol;
    }

    internal static object Measure(DirectShape instance, PlanFixture fixture, double z)
    {
        var actual = Inspect(instance);
        if (instance.ApplicationId != Marker || instance.ApplicationDataId != fixture.Id ||
            actual.Anchor.DistanceTo(Origin(fixture, z)) > Tol || actual.Front.DotProduct(Front(fixture)) < Math.Cos(Math.PI / 720) ||
            Math.Abs(actual.Width - fixture.Width!.Value) > Tol || Math.Abs(actual.Depth - fixture.Depth!.Value) > Tol ||
            Math.Abs(actual.Height - fixture.Height!.Value) > Tol)
            throw new InvalidOperationException($"Fixture '{fixture.Id}' failed the solid size, position or facing check.");
        return new
        {
            representation = "geometry", schematic = true, parametric = false, plumbing_connectors = false,
            evidence = "direct_shape_solid_extents", anchor = "back_center",
            back_center_ft = new[] { actual.Anchor.X, actual.Anchor.Y, actual.Anchor.Z },
            elevation_ft = actual.Anchor.Z - z, width_ft = actual.Width, depth_ft = actual.Depth, height_ft = actual.Height,
            angle_degrees = (Math.Atan2(actual.Front.Y, actual.Front.X) * 180 / Math.PI + 360) % 360
        };
    }
}
