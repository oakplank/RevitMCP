namespace RevitMCP;

internal static class PlanGeometry
{
    private const double Eps = 0.001 / 0.3048; // 1 mm in feet

    public static void Check(HousePlan plan, List<string> notes)
    {
        var walls = plan.Walls.ToDictionary(w => w.Id);
        for (int i = 0; i < plan.Walls.Length; i++)
        {
            var wall = plan.Walls[i];
            if (wall.Length() < Eps) throw new ArgumentException($"{wall.Id} is too short.");
            var u = wall.Direction();
            foreach (var other in plan.Walls.Take(i))
            {
                double a = (other.Start - wall.Start).Dot(u), b = (other.End - wall.Start).Dot(u);
                if (Math.Abs((other.Start - wall.Start).Dot(u.Left())) < Eps &&
                    Math.Abs((other.End - wall.Start).Dot(u.Left())) < Eps &&
                    Math.Min(Math.Max(a, b), wall.Length()) - Math.Max(Math.Min(a, b), 0) > Eps)
                    throw new ArgumentException($"Wall axes {wall.Id} and {other.Id} overlap.");
            }
        }

        var spans = new List<(string Id, string Wall, double Start, double End, double Sill, double Top)>();
        void Opening(string id, string host, double at, double width, double sill, double height)
        {
            double start = at - width / 2, end = at + width / 2, top = sill + height;
            if (start < -Eps || end > walls[host].Length() + Eps || sill < 0 || top > walls[host].Height + Eps)
                throw new ArgumentException($"{id} lies outside wall {host}. Check center, sill and size.");
            foreach (var other in spans)
                if (other.Wall == host && other.Start < end - Eps && start < other.End - Eps &&
                    other.Sill < top - Eps && sill < other.Top - Eps)
                    throw new ArgumentException($"{id} and {other.Id} overlap on {host}.");
            spans.Add((id, host, start, end, sill, top));
        }
        var fixtures = plan.Fixtures.Select(item => (item, outline: item.Footprint())).ToArray();
        foreach (var door in plan.Doors)
        {
            Opening(door.Id, door.Wall, door.At, door.Width, 0, door.Height);
            var wall = walls[door.Wall];
            var open = wall.Normal(door.Swing);
            double leafRadius = door.LeafWidth;
            var leaves = door.Leaves().Select(leaf =>
            {
                var pivot = door.Pivot(wall, leaf);
                return (Pivot: pivot, Closed: (door.Closed(wall, leaf) - pivot) * (1 / leafRadius));
            }).ToArray();
            foreach (var (item, outline) in fixtures)
            {
                if (item.Elevation >= door.Height || item.Elevation + item.Height <= 0) continue;
                foreach (var (pivot, closed) in leaves)
                {
                    var delta = item.Point - pivot;
                    if (outline.Length > 1)
                    {
                        if (TouchesSwing(outline, pivot, closed, open, leafRadius))
                        {
                            notes.Add($"{item.Id} footprint intersects the swing of {door.Id}. Check clearance.");
                            break;
                        }
                    }
                    else if (delta.Length() < leafRadius && delta.Dot(closed) >= 0 && delta.Dot(open) >= 0)
                    {
                        notes.Add($"{item.Id} insertion point is in the swing of {door.Id}. Check clearance.");
                        break;
                    }
                }
            }
        }
        foreach (var window in plan.Windows)
            Opening(window.Id, window.Wall, window.At, window.Width, window.Sill, window.Height);

        for (int i = 0; i < plan.Fixtures.Length; i++)
        {
            var item = plan.Fixtures[i];
            if (item.Anchor == "back_center")
            {
                // The same bounding box can hide a reversed toilet. At a
                // wall face the front must point away from its backing wall.
                foreach (var wall in plan.Walls)
                {
                    var delta = item.Point - wall.Start;
                    var along = delta.Dot(wall.Direction());
                    var normal = wall.Direction().Left();
                    var across = delta.Dot(normal);
                    if (along > Eps && along < wall.Length() - Eps && item.Elevation < wall.Height
                        && item.Elevation + item.Height > 0 && Math.Abs(Math.Abs(across) - wall.Thickness / 2) <= Eps
                        && item.Front().Dot(normal) * Math.Sign(across) < -0.999)
                        throw new ArgumentException($"Fixture {item.Id} faces into wall {wall.Id}. Check its front arrow.");
                }
            }
            foreach (var prior in plan.Fixtures.Take(i))
                if ((prior.Point - item.Point).Length() < Eps && Math.Abs(prior.Elevation - item.Elevation) < Eps)
                    throw new ArgumentException($"Fixtures {item.Id} and {prior.Id} have the same insertion point.");
        }
        for (int i = 0; i < plan.Rooms.Length; i++)
        {
            var room = plan.Rooms[i];
            foreach (var prior in plan.Rooms.Take(i))
                if ((room.Point - prior.Point).Length() < Eps)
                    throw new ArgumentException($"Rooms {room.Id} and {prior.Id} have the same seed point.");
            foreach (var wall in plan.Walls)
            {
                var p = room.Point - wall.Start;
                double t = p.Dot(wall.Direction());
                if (t >= 0 && t <= wall.Length() && Math.Abs(p.Dot(wall.Direction().Left())) <= wall.Thickness / 2)
                    throw new ArgumentException($"Room seed {room.Id} falls inside wall {wall.Id}.");
            }
        }
        foreach (var roof in plan.Roofs)
        {
            CheckFloor(new PlanFloor(roof.Id, roof.TypeId, roof.Boundary));
            if (!roof.Pitched) continue;
            var b = roof.Boundary;
            if (b.Length != 4 || Enumerable.Range(0, 4).Any(i =>
                Math.Abs((b[(i + 1) % 4] - b[i]).Dot(b[(i + 2) % 4] - b[(i + 1) % 4])) >
                1e-6 * roof.EdgeLength(i) * roof.EdgeLength((i + 1) % 4)))
                throw new ArgumentException($"Roof {roof.Id} needs a rectangular pitched footprint. Split complex roofs.");
            if (roof.Rise < Eps) throw new ArgumentException($"Roof {roof.Id} rise is less than 1 mm.");
        }
        foreach (var wall in plan.Walls.Where(w => w.TopRoof != null))
        {
            var roof = plan.Roofs.FirstOrDefault(r => r.Id == wall.TopRoof && r.Pitched)
                ?? throw new ArgumentException($"Wall {wall.Id} needs a pitched top_roof on the same story.");
            var b = roof.Boundary;
            foreach (var p in new[] { wall.Start, wall.End })
                for (int i = 0; i < 2; i++)
                {
                    double size = roof.EdgeLength(i), at = (p - b[i]).Dot(b[i + 1] - b[i]) / size;
                    if (at < -Eps || at > size + Eps)
                        throw new ArgumentException($"Roof {roof.Id} does not cover wall {wall.Id}.");
                }
        }
        for (int i = 0; i < plan.Floors.Length; i++)
        {
            var floor = plan.Floors[i];
            CheckFloor(floor);
            foreach (var prior in plan.Floors.Take(i))
                if (Overlap(floor.Boundary, prior.Boundary))
                    throw new ArgumentException($"Floors {floor.Id} and {prior.Id} overlap on the same story.");
        }
    }

    // The door sweeps a quarter disk. Clip each footprint edge to the two
    // interior half-planes, then test its closest point to the hinge.
    private static bool TouchesSwing(PlanPoint[] box, PlanPoint pivot, PlanPoint closed, PlanPoint open, double radius)
    {
        if (Inside(pivot + (closed + open) * Eps, box)) return true;
        for (int i = 0; i < box.Length; i++)
        {
            var a = box[i] - pivot;
            var b = box[(i + 1) % box.Length] - pivot;
            double start = 0, end = 1;
            bool Clip(PlanPoint axis)
            {
                double x = a.Dot(axis) - Eps, y = b.Dot(axis) - Eps;
                if (x < 0 && y < 0) return false;
                if (x < 0) start = Math.Max(start, x / (x - y));
                if (y < 0) end = Math.Min(end, x / (x - y));
                return start <= end;
            }
            if (!Clip(closed) || !Clip(open)) continue;
            var edge = b - a;
            double t = Math.Clamp(-a.Dot(edge) / edge.Dot(edge), start, end);
            if ((a + edge * t).Length() < radius - Eps) return true;
        }
        return false;
    }

    internal static void CheckStack(HousePlan plan)
    {
        for (int i = 0; i < plan.Stairs.Length; i++)
        {
            var s = plan.Stairs[i];
            var opening = s.GuardOffset.HasValue ? s.Guard() : s.Opening();
            var floor = plan.Floors.Single(f => f.Id == s.TopFloor);
            if (!opening.All(p => Inside(p, floor.Boundary)) || Intersects(opening, floor.Boundary))
                throw new ArgumentException($"Stair {s.Id} opening must lie inside {s.TopFloor}.");
            foreach (var prior in plan.Stairs.Take(i).Where(t => t.TopFloor == s.TopFloor))
            {
                var other = prior.GuardOffset.HasValue ? prior.Guard() : prior.Opening();
                if (Intersects(opening, other) || Inside(other[0], opening) || Inside(opening[0], other))
                    throw new ArgumentException($"Stair openings {s.Id} and {prior.Id} overlap.");
            }
            foreach (var w in plan.Walls.Where(w => w.Story == s.TopStory || w.Story == s.Story))
            {
                var normal = w.Normal("left") * (w.Thickness / 2);
                PlanPoint[] body = [w.Start + normal, w.End + normal, w.End - normal, w.Start - normal];
                if (Intersects(opening, body) || Inside(body[0], opening) || Inside(opening[0], body))
                    throw new ArgumentException($"Stair {s.Id} overlaps wall {w.Id}.");
            }
            if (plan.Rooms.Any(room => room.Story == s.TopStory && Inside(room.Point, opening)))
                throw new ArgumentException($"A room seed is inside the opening for {s.Id}.");
        }
        var elevations = plan.Stories.ToDictionary(s => s.Id, s => s.Elevation);
        foreach (var lower in plan.Walls)
        {
            double z = elevations[lower.Story!];
            foreach (var upper in plan.Walls)
            {
                double dz = elevations[upper.Story!] - z;
                if (dz <= 0 || dz >= lower.Height - Eps) continue;
                var u = lower.Direction();
                var a = upper.Start - lower.Start;
                var b = upper.End - lower.Start;
                if (Math.Abs(a.Dot(u.Left())) <= Eps && Math.Abs(b.Dot(u.Left())) <= Eps &&
                    Math.Min(Math.Max(a.Dot(u), b.Dot(u)), lower.Length()) - Math.Max(Math.Min(a.Dot(u), b.Dot(u)), 0) > Eps)
                    throw new ArgumentException($"Walls {lower.Id} and {upper.Id} overlap vertically across stories.");
            }
        }
    }

    private static void CheckFloor(PlanFloor floor)
    {
        var p = floor.Boundary;
        double twiceArea = 0;
        for (int i = 0; i < p.Length; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Length];
            if ((b - a).Length() < Eps) throw new ArgumentException($"Floor {floor.Id} has a repeated point or short edge.");
            twiceArea += a.Left().Dot(b);
            for (int j = i + 2; j < p.Length; j++)
            {
                if (i == 0 && j == p.Length - 1) continue;
                var c = p[j];
                var d = p[(j + 1) % p.Length];
                if (Crosses(a, b, c, d)) throw new ArgumentException($"Floor {floor.Id} crosses itself.");
            }
        }
        if (Math.Abs(twiceArea) < Eps * Eps) throw new ArgumentException($"Floor {floor.Id} has zero area.");
    }

    private static bool Inside(PlanPoint p, PlanPoint[] loop)
    {
        bool inside = false;
        for (int i = 0; i < loop.Length; i++)
        {
            var a = loop[i];
            var b = loop[(i + 1) % loop.Length];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < a.X + (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y)) inside = !inside;
        }
        return inside;
    }

    // Slabs may meet at a seam but cannot occupy the same area. Between
    // vertex heights the order of the edges is fixed unless two edges cross.
    private static bool Overlap(PlanPoint[] a, PlanPoint[] b)
    {
        double bottom = Math.Max(a.Min(p => p.Y), b.Min(p => p.Y));
        double top = Math.Min(a.Max(p => p.Y), b.Max(p => p.Y));
        if (top - bottom <= Eps ||
            Math.Min(a.Max(p => p.X), b.Max(p => p.X)) - Math.Max(a.Min(p => p.X), b.Min(p => p.X)) <= Eps)
            return false;
        for (int i = 0; i < a.Length; i++)
        for (int j = 0; j < b.Length; j++)
            if (Crosses(a[i], a[(i + 1) % a.Length], b[j], b[(j + 1) % b.Length], interiorOnly: true)) return true;

        // A horizontal slice of a simple polygon consists of paired entry/exit points.
        static List<double> Slice(PlanPoint[] loop, double y)
        {
            var xs = new List<double>();
            for (int i = 0; i < loop.Length; i++)
            {
                var p = loop[i];
                var q = loop[(i + 1) % loop.Length];
                if ((p.Y > y) != (q.Y > y))
                    xs.Add(p.X + (y - p.Y) * (q.X - p.X) / (q.Y - p.Y));
            }
            xs.Sort();
            return xs;
        }
        double last = bottom;
        foreach (var next in a.Concat(b).Select(p => p.Y).Where(y => y > bottom && y <= top).Distinct().Order())
        {
            var left = Slice(a, (last + next) / 2);
            var right = Slice(b, (last + next) / 2);
            for (int i = 0, j = 0; i < left.Count && j < right.Count;)
            {
                if (Math.Min(left[i + 1], right[j + 1]) - Math.Max(left[i], right[j]) > Eps) return true;
                if (left[i + 1] < right[j + 1]) i += 2;
                else j += 2;
            }
            last = next;
        }
        return false;
    }

    private static bool Intersects(PlanPoint[] a, PlanPoint[] b)
    {
        for (int i = 0; i < a.Length; i++)
        for (int j = 0; j < b.Length; j++)
            if (Crosses(a[i], a[(i + 1) % a.Length], b[j], b[(j + 1) % b.Length])) return true;
        return false;
    }

    private static bool Crosses(PlanPoint a, PlanPoint b, PlanPoint c, PlanPoint d, bool interiorOnly = false)
    {
        static bool Apart(double a, double b, double c, double d) =>
            Math.Min(a, b) > Math.Max(c, d) || Math.Min(c, d) > Math.Max(a, b);
        if (Apart(a.X, b.X, c.X, d.X) || Apart(a.Y, b.Y, c.Y, d.Y)) return false;
        var n = (b - a).Left();
        var m = (d - c).Left();
        if (interiorOnly)
        {
            static bool Straddles(double x, double y, double tolerance) =>
                Math.Min(x, y) < -tolerance && Math.Max(x, y) > tolerance;
            return Straddles(n.Dot(c - a), n.Dot(d - a), n.Length() * Eps) &&
                Straddles(m.Dot(a - c), m.Dot(b - c), m.Length() * Eps);
        }
        return n.Dot(c - a) * n.Dot(d - a) <= 0 && m.Dot(a - c) * m.Dot(b - c) <= 0;
    }
}
