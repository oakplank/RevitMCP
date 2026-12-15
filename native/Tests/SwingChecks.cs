using RevitMCP;
using RevitMCP.Addin;

internal static class SwingChecks
{
    internal static void Run()
    {
        int arcs = 0, orientations = 0;
        foreach (double degrees in new[] { 0, 90, 180, 270, 31.8, 154.37 })
        foreach (int jamb in new[] { -1, 1 })
        foreach (int side in new[] { -1, 1 })
        foreach (bool reverse in new[] { false, true })
        {
            // Construct the observed leaf without calling the plan's door helpers.
            double angle = degrees * Math.PI / 180, c = Math.Cos(angle), s = Math.Sin(angle);
            PlanPoint World(double x, double y) => new(12 + c * x - s * y, -4 + s * x + c * y);
            var wall = new PlanWall("W", 1, World(0, 0), World(15, 0), 0.5, 9);
            var door = new PlanDoor("D", 2, "W", 6, 3, 7, "start", "left", null, null);
            const double radius = 2.95;
            double x = 6 + jamb * 1.5, y = -side * 0.19, diagonal = radius / Math.Sqrt(2);
            var pivot = World(x, y);
            var closed = World(x - jamb * radius, y);
            var middle = World(x - jamb * diagonal, y + side * diagonal);
            var open = World(x, y + side * radius);
            var arc = HouseSwing.Inspect(door, wall, pivot, reverse ? open : closed, middle,
                reverse ? closed : open, radius, Math.PI / 2);
            if (arc == null || arc.Hinge != (jamb > 0 ? "end" : "start") || arc.Swing != (side > 0 ? "left" : "right")
                || arc.Closed != closed || arc.Open != open)
                throw new Exception($"Incorrect swing at {degrees} degrees, jamb {jamb}, side {side}, reverse {reverse}.");
            arcs++;

            foreach (bool handTowardEnd in new[] { false, true })
            foreach (bool facingLeft in new[] { false, true })
            {
                var axes = HouseDoorAxes.Resolve(door, arc, handTowardEnd, facingLeft);
                var calibrated = door with { HingeAlongHand = axes.HingeAlongHand, SwingAlongFacing = axes.SwingAlongFacing };
                if (HouseDoorAxes.Resolve(calibrated, null, handTowardEnd, facingLeft) != axes)
                    throw new Exception("Explicit family calibration changed when the plan arc was absent.");
                foreach (string hinge in new[] { "start", "end" })
                foreach (string swing in new[] { "left", "right" })
                {
                    var wanted = door with { Hinge = hinge, Swing = swing };
                    bool hand = hinge == arc.Hinge ? handTowardEnd : !handTowardEnd;
                    bool facing = swing == arc.Swing ? facingLeft : !facingLeft;
                    var left = new PlanPoint(-s, c);
                    if (axes.WantHandTowardEnd(wanted) != hand || axes.Hinge(hand) != hinge || axes.Swing(facing) != swing
                        || axes.WantedFacing(wanted, wall).Dot(left) * (facing ? 1 : -1) < 0.999999)
                        throw new Exception($"Incorrect door orientation for hinge {hinge}, swing {swing} at {degrees} degrees.");
                    orientations++;
                }
            }

            if (HouseSwing.Inspect(door, wall, pivot, closed, middle, open, 0.2, Math.PI / 2) != null
                || HouseSwing.Inspect(door, wall, World(6, 0), closed, middle, open, radius, Math.PI / 2) != null)
                throw new Exception("A small arc or central pivot was accepted as a door swing.");
            Reject(door, null);
            Reject(door with { HingeAlongHand = true }, null);
            Reject(door with { HingeAlongHand = jamb < 0 }, arc);
            Reject(door with { SwingAlongFacing = side < 0 }, arc);
        }
        if (arcs != 48 || orientations != 768) throw new Exception("Incomplete door coverage.");
    }

    private static void Reject(PlanDoor door, HouseSwing? arc)
    {
        try { HouseDoorAxes.Resolve(door, arc, true, true); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Missing or contradictory calibration was accepted.");
    }
}
