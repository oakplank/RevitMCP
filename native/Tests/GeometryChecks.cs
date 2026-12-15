using System.Drawing;
using RevitMCP;

internal static class GeometryChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var wall = new PlanWall("South", 0, new(0, 0), new(10, 0), 0.5, 9);
        var shell = new HousePlan(0, [wall], [], [], [], [], [], []);
        var vanity = new PlanFixture("V", 0, new(5.7, 1), 180, 0, null, "sink",
            Width: 2, Depth: 2.5, Height: 2.5, Representation: "geometry", Anchor: "back_center");
        var door = new PlanDoor("D", 0, "South", 4, 3, 7, "start", "left", null, null);
        bool Hits(PlanFixture fixture, PlanDoor? other = null)
        {
            var notes = new List<string>();
            PlanGeometry.Check(shell with { Doors = [other ?? door], Fixtures = [fixture] }, notes);
            return notes.Any(n => n.Contains("swing", StringComparison.OrdinalIgnoreCase));
        }
        check(Hits(vanity), "fixture body crosses the swing, back center is clear");
        check(Hits(vanity with { Point = new(6.2, 2.5), Angle = 225, Width = 1 }),
            "angled fixture reaches the swing");
        check(Hits(vanity with { Point = new(4, 2.9), Angle = 90, Width = 4 }),
            "swing clips the middle of an edge with every corner clear");
        check(!Hits(vanity with { Point = new(5.7, 1), Angle = 0 }) && !Hits(vanity with { Elevation = 8 }) &&
            !Hits(vanity with { Elevation = -3 }) && !Hits(vanity, door with { Swing = "right" }),
            "fixtures beyond the arc, outside door height or across the wall do not interfere");
        check(Hits(vanity with { Point = new(2, -1), Angle = 0 }, door with { Hinge = "end", Swing = "right" }),
            "opposite hinge and swing use the directed wall");

        void Verify(HousePlan plan, bool valid, string label)
        {
            try { PlanGeometry.Check(plan, []); }
            catch (ArgumentException) when (!valid) { check(true, label); return; }
            check(valid, label);
        }
        var first = new PlanFloor("A", 0, [new(0, 0), new(12, 0), new(12, 9), new(0, 9)]);
        void Slabs(PlanPoint[] other, bool valid, string label) =>
            Verify(shell with { Floors = [first, new PlanFloor("B", 0, other)] }, valid, label);
        Slabs([new(10, 0), new(21, 0), new(21, 9), new(10, 9)], false, "partial slab overlap on collinear edges");
        Slabs([new(12, 0), new(21, 0), new(21, 9), new(12, 9)], true, "adjacent slabs sharing a seam");
        Slabs([new(12, 4), new(15, 4), new(12, 0)], true, "partial seam, opposite winding");
        Slabs([new(0, 3), new(6, 9), new(12, 3), new(6, 0)], false, "nested slab with corners on parent edges");
        Slabs([new(0, 0), new(12, 0), new(12, 9), new(20, 9), new(20, -1), new(0, -1)], true,
            "concave footprint wrapping two seams");
        Slabs([new(-1, 8), new(13, 6), new(13, 4), new(-1, 6)], false, "slab crossing with no vertex inside");
        var room = new PlanRoom("R1", "Hall", new(2, 2));
        Verify(shell with { Rooms = [room, room with { Id = "R2", Name = "Kitchen" }] }, false,
            "coincident room points");

        static bool ClearHeader(HousePlan plan)
        {
            using var stream = new MemoryStream(PlanDrawing.Draw(plan));
            using var image = new Bitmap(stream);
            // No part of the drawing should cross into the title and element counts.
            int rule = image.GetPixel(80, 108).ToArgb();
            return Enumerable.Range(80, image.Width - 160).All(x => image.GetPixel(x, 108).ToArgb() == rule);
        }
        var toilet = vanity with { Kind = "toilet", Point = new(7, .25), Angle = 90, Width = 1.5 };
        check(ClearHeader(shell with { Fixtures = [toilet] }),
            "full schematic fixture fits below the review header");
        check(ClearHeader(shell with { Walls = [wall with { End = new(3, 3) }],
            Doors = [door with { At = 2, Width = 4 }] }), "diagonal swing stays below the review header");
    }
}
