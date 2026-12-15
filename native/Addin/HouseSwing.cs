namespace RevitMCP.Addin;

// A geometric check for a single leaf, independent of FamilyInstance flip flags.
// All input coordinates are plan coordinates in feet, including the arc samples.
internal sealed record HouseSwing(string Hinge, string Swing, PlanPoint Pivot, PlanPoint Closed,
    PlanPoint Midpoint, PlanPoint Open, double Radius, double Sweep)
{
    internal static HouseSwing? Inspect(PlanDoor door, PlanWall wall, PlanPoint pivot,
        PlanPoint first, PlanPoint middle, PlanPoint last, double radius, double sweep)
    {
        // A symbol can also contain handles, panels and trim. Require a jamb
        // pivot, a leaf-sized radius and a closed end pointing across the opening.
        // These bounds classify symbols. They do not relax placement tolerances.
        var u = wall.Direction();
        var delta = pivot - wall.At(door.At);
        double along = delta.Dot(u);
        if (Math.Abs(Math.Abs(along) - door.Width / 2) > door.Width * 0.1
            || Math.Abs(delta.Dot(u.Left())) > wall.Thickness / 2 + door.Width * 0.05
            || radius < 0.8 * door.Width || radius > 1.05 * door.Width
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
}
