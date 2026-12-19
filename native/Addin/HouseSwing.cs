namespace RevitMCP.Addin;

// Geometric checks for single- and equal-leaf double-door swings, independent of
// FamilyInstance flip flags. All input coordinates are plan coordinates in feet.
internal sealed record HouseSwing(string Hinge, string Swing, PlanPoint Pivot, PlanPoint Closed,
    PlanPoint Midpoint, PlanPoint Open, double Radius, double Sweep)
{
    internal static HouseSwing? Inspect(PlanDoor door, PlanWall wall, PlanPoint pivot,
        PlanPoint first, PlanPoint middle, PlanPoint last, double radius, double sweep) =>
        InspectLeaf(door, wall, door.LeafWidth, pivot, first, middle, last, radius, sweep);

    internal static HouseSwing? InspectLeaf(PlanDoor door, PlanWall wall, double leafWidth, PlanPoint pivot,
        PlanPoint first, PlanPoint middle, PlanPoint last, double radius, double sweep)
    {
        // A symbol can also contain handles, panels and trim. Require a jamb
        // pivot, a leaf-sized radius and a closed end pointing across the opening.
        // These bounds classify symbols. They do not relax placement tolerances.
        var u = wall.Direction();
        var delta = pivot - wall.At(door.At);
        double along = delta.Dot(u);
        if (Math.Abs(Math.Abs(along) - door.Width / 2) > leafWidth * 0.1
            || Math.Abs(delta.Dot(u.Left())) > wall.Thickness / 2 + leafWidth * 0.05
            || radius < 0.8 * leafWidth || radius > 1.05 * leafWidth
            || sweep < Math.PI / 6 || sweep > Math.PI + 1e-6) return null;
        var toLatch = u * (along < 0 ? 1 : -1);
        var closed = first;
        var open = last;
        if ((last - pivot).Dot(toLatch) > (first - pivot).Dot(toLatch)) (closed, open) = (open, closed);
        if ((closed - pivot).Dot(toLatch) < radius * Math.Cos(Math.PI / 36)) return null;
        double side = (middle - pivot).Dot(u.Left());
        if (Math.Abs(side) < 0.15 * radius) return null;
        return new(along < 0 ? "start" : "end", side > 0 ? "left" : "right", pivot, closed, middle, open, radius, sweep);
    }
}

internal sealed record HouseDoubleSwing(HouseSwing Start, HouseSwing End)
{
    public string Swing => Start.Swing;
}

internal readonly record struct HouseDoorAxes(bool HingeAlongHand, bool SwingAlongFacing)
{
    public string Hinge(bool handTowardEnd) => handTowardEnd == HingeAlongHand ? "end" : "start";
    public string Swing(bool facingLeft) => facingLeft == SwingAlongFacing ? "left" : "right";
    public bool WantHandTowardEnd(PlanDoor door) => (door.Hinge == "end") == HingeAlongHand;
    public PlanPoint WantedFacing(PlanDoor door, PlanWall wall) => wall.Normal(door.Swing) * (SwingAlongFacing ? 1 : -1);

    internal static HouseDoorAxes Resolve(PlanDoor door, HouseSwing? arc, bool handTowardEnd, bool facingLeft)
    {
        string label = $"Door '{door.Id}' type {door.TypeId}.";
        if (arc == null)
        {
            if (door.HingeAlongHand is not bool hand || door.SwingAlongFacing is not bool facing)
                throw new InvalidOperationException($"{label} No unique swing arc. Use a floor plan displaying the swing " +
                    "or supply verified hinge_along_hand and swing_along_facing values.");
            return new(hand, facing);
        }
        var measured = new HouseDoorAxes(handTowardEnd == (arc.Hinge == "end"), facingLeft == (arc.Swing == "left"));
        if ((door.HingeAlongHand.HasValue && door.HingeAlongHand != measured.HingeAlongHand)
            || (door.SwingAlongFacing.HasValue && door.SwingAlongFacing != measured.SwingAlongFacing))
            throw new InvalidOperationException($"{label} The plan-view arc contradicts the supplied calibration.");
        return measured;
    }

    internal static HouseDoorAxes ResolveDouble(PlanDoor door, HouseDoubleSwing? pair, bool facingLeft)
    {
        string label = $"Double door '{door.Id}' type {door.TypeId}.";
        if (pair == null)
        {
            if (door.SwingAlongFacing is not bool facing)
                throw new InvalidOperationException($"{label} No matching double-leaf swing arcs. Use a floor plan displaying both swings " +
                    "or supply a verified swing_along_facing value.");
            return new(door.HingeAlongHand ?? false, facing);
        }
        bool swingAlongFacing = facingLeft == (pair.Swing == "left");
        if (door.SwingAlongFacing.HasValue && door.SwingAlongFacing != swingAlongFacing)
            throw new InvalidOperationException($"{label} The plan-view swing arcs contradict the supplied swing_along_facing calibration.");
        return new(door.HingeAlongHand ?? false, swingAlongFacing);
    }
}
