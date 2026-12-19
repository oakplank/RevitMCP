using System.Text;

namespace RevitMCP;

// Everything below this boundary uses Revit feet, world XY and explicit IDs.
// In particular, "left" is relative to a directed wall, never the page.
internal readonly record struct PlanPoint(double X, double Y)
{
    public static PlanPoint operator +(PlanPoint a, PlanPoint b) => new(a.X + b.X, a.Y + b.Y);
    public static PlanPoint operator -(PlanPoint a, PlanPoint b) => new(a.X - b.X, a.Y - b.Y);
    public static PlanPoint operator *(PlanPoint p, double factor) => new(p.X * factor, p.Y * factor);
    public double Dot(PlanPoint b) => X * b.X + Y * b.Y;
    public double Length() => Math.Sqrt(Dot(this));
    public PlanPoint Left() => new(-Y, X);
    public PlanPoint Rotate(double degrees)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        return new(X * cos - Y * sin, X * sin + Y * cos);
    }
    public override string ToString() => FormattableString.Invariant($"({X:0.####}, {Y:0.####})");
}

internal sealed record PlanWall(string Id, long TypeId, PlanPoint Start, PlanPoint End, double Thickness, double Height,
    string Representation = "family", string? Exterior = null, string? Story = null,
    PlanAssembly? Assembly = null, string? TopRoof = null)
{
    public double Length() => (End - Start).Length();
    public PlanPoint Direction() => (End - Start) * (1 / Length());
    public PlanPoint At(double distance) => Start + Direction() * distance;
    public PlanPoint Normal(string side) => Direction().Left() * (side == "left" ? 1 : -1);
}
internal sealed record PlanDoor(string Id, long TypeId, string Wall, double At, double Width, double Height,
    string Hinge, string Swing, bool? HingeAlongHand, bool? SwingAlongFacing, string Representation = "family",
    double? HingeOffset = null, string? Frame = null)
{
    public bool IsDouble => Hinge == "both";
    public double LeafWidth => IsDouble ? Width / 2 : Width;
    public string[] Leaves() => IsDouble ? ["start", "end"] : [Hinge];
    private PlanPoint Jamb(PlanWall wall, double sign) =>
        wall.At(At + sign * Width / 2) + wall.Normal(Swing) * (HingeOffset ?? 0);
    public PlanPoint Pivot(PlanWall wall, string leaf) => Jamb(wall, leaf == "start" ? -1 : 1);
    public PlanPoint Closed(PlanWall wall, string leaf) => IsDouble
        ? wall.At(At) + wall.Normal(Swing) * (HingeOffset ?? 0)
        : Jamb(wall, leaf == "start" ? 1 : -1);
    public PlanPoint Open(PlanWall wall, string leaf) => Pivot(wall, leaf) + wall.Normal(Swing) * LeafWidth;
    public PlanPoint Pivot(PlanWall wall) => Pivot(wall, Hinge);
    public PlanPoint Closed(PlanWall wall) => Closed(wall, Hinge);
    public PlanPoint Open(PlanWall wall) => Open(wall, Hinge);
}
internal sealed record PlanWindow(string Id, long TypeId, string Wall, double At, double Width, double Height,
    double Sill, string Facing, string Representation = "family");
internal sealed record PlanFixture(string Id, long TypeId, PlanPoint Point, double Angle, double Elevation,
    string? Wall, string Kind, double? FrontOffset = null, double? Width = null, double? Depth = null,
    double? Height = null, string Representation = "family", string Anchor = "insertion", string? Story = null)
{
    public PlanPoint Front() => new PlanPoint(1, 0).Rotate(Angle);
    public PlanPoint[] Footprint()
    {
        // The actual dimensions of a loaded family are unknown until Revit resolves its type.
        if (Width is not double width || Depth is not double depth) return [Point];
        var front = Front();
        var side = front.Left() * (width / 2);
        var end = Point + front * depth;
        return [Point - side, Point + side, end + side, end - side];
    }
    // The physical front is offset counterclockwise from Revit's family axis.
    public PlanPoint WantedFacing() => Front().Rotate(-(FrontOffset ?? 0));
    public PlanPoint MeasuredFront(PlanPoint facing) => facing.Rotate(FrontOffset ?? 0);
}
internal sealed record PlanRoom(string Id, string Name, PlanPoint Point, string? Story = null);
internal sealed record PlanFloor(string Id, long TypeId, PlanPoint[] Boundary, double? Thickness = null,
    string Representation = "family", string? Story = null, PlanAssembly? Assembly = null);
internal sealed record PlanRoof(string Id, long TypeId, PlanPoint[] Boundary, double Underside, double Thickness,
    string Representation = "family", string? Story = null, PlanAssembly? Assembly = null,
    string Shape = "flat", double Pitch = 0, int SlopeEdge = 0)
{
    public bool Pitched => Shape != "flat";
    public bool Slopes(int edge) => Shape == "hip" || Pitched && (edge == SlopeEdge ||
        Shape == "gable" && edge == (SlopeEdge + 2) % 4);
    public double EdgeLength(int i) => (Boundary[(i + 1) % Boundary.Length] - Boundary[i]).Length();
    public double Rise => Pitch * (Shape switch
    {
        "gable" => EdgeLength((SlopeEdge + 1) % 4) / 2,
        "hip" => Math.Min(EdgeLength(0), EdgeLength(1)) / 2,
        "shed" => EdgeLength((SlopeEdge + 1) % 4),
        _ => 0
    });
}

internal sealed record PlanStair(string Id, string Story, string TopStory, string TopFloor, PlanPoint Start,
    PlanPoint End, double Width, double OpeningWidth, int Risers, double? GuardOffset)
{
    public double Tread => (End - Start).Length() / (Risers - 1);
    public PlanPoint[] Guard()
    {
        var run = (End - Start) * (1 / (End - Start).Length());
        double offset = GuardOffset!.Value;
        var side = run.Left() * (OpeningWidth / 2 + offset);
        var back = Start - run * offset;
        return [End - side, back - side, back + side, End + side];
    }

    public PlanPoint[] Opening()
    {
        var side = (End - Start).Left() * (OpeningWidth / (2 * (End - Start).Length()));
        return [Start - side, Start + side, End + side, End - side];
    }
}

internal sealed record PlanStory(string Id, double Elevation, long LevelId);
internal sealed record PlanMaterial(string Id, long MaterialId, string? Color);
internal sealed record PlanLayer(PlanMaterial Material, string Function, double Thickness);
internal sealed record PlanAssembly(string Id, PlanLayer[] Layers)
{
    public double Thickness => Layers.Sum(l => l.Thickness);
}

internal sealed record HousePlan(long LevelId, PlanWall[] Walls, PlanDoor[] Doors, PlanWindow[] Windows,
    PlanFixture[] Fixtures, PlanRoom[] Rooms, PlanFloor[] Floors, PlanRoof[] Roofs)
{
    public PlanStory[] Stories { get; init; } = [];
    public PlanStair[] Stairs { get; init; } = [];

    // Source marks are unique across stories. Openings always inherit their host's story.
    public HousePlan On(PlanStory story)
    {
        var walls = Walls.Where(w => w.Story == story.Id).ToArray();
        var hosts = walls.Select(w => w.Id).ToHashSet();
        return new HousePlan(story.LevelId, walls, Doors.Where(d => hosts.Contains(d.Wall)).ToArray(),
            Windows.Where(w => hosts.Contains(w.Wall)).ToArray(), Fixtures.Where(f => f.Story == story.Id).ToArray(),
            Rooms.Where(r => r.Story == story.Id).ToArray(), Floors.Where(f => f.Story == story.Id).ToArray(),
            Roofs.Where(r => r.Story == story.Id).ToArray())
        {
            Stairs = Stairs.Where(s => s.Story == story.Id || s.TopStory == story.Id).ToArray()
        };
    }

    public IEnumerable<PlanAssembly> Assemblies => Walls.Select(w => w.Assembly)
        .Concat(Floors.Select(f => f.Assembly)).Concat(Roofs.Select(r => r.Assembly))
        .OfType<PlanAssembly>().DistinctBy(a => a.Id);

    public string ToReviewText()
    {
        var text = new StringBuilder();
        if (Stories.Length > 0)
        {
            foreach (var s in Stories)
            {
                string target = s.LevelId > 0 ? $"level {s.LevelId}" : "reuse at elevation or create level and plan";
                text.AppendLine($"Story {s.Id} at {s.Elevation:G8} ft. {target}.");
                text.AppendLine(On(s).ToReviewText());
            }
            return text.ToString();
        }
        foreach (var a in Assemblies)
        {
            text.AppendLine($"{a.Id} from exterior or top");
            foreach (var l in a.Layers)
                text.AppendLine($"  {l.Function}  {l.Thickness:G7} ft  {l.Material.Id}  {l.Material.Color ?? $"Revit material {l.Material.MaterialId}"}");
        }
        text.AppendLine($"Level {(LevelId > 0 ? LevelId.ToString() : "by elevation")}. Lengths in feet. Coordinates are model XY. Angles are counterclockwise from +X.");
        text.AppendLine($"{Walls.Length} walls, {Doors.Length} doors, {Windows.Length} windows, {Fixtures.Length} fixtures, {Rooms.Length} rooms, {Floors.Length} floors, {Roofs.Length} roofs.");
        text.AppendLine("Generic and resized types can create project types. Geometry fixtures are unconnected shapes.");
        foreach (var w in Walls)
            text.AppendLine($"{w.Id}   Wall {w.Assembly?.Id ?? w.Representation} {w.TypeId}  top roof {w.TopRoof ?? "none"}   {w.Start} to {w.End}   thickness {w.Thickness:G6}   height {w.Height:G6}   exterior {w.Exterior}");
        foreach (var d in Doors)
            text.AppendLine(d.IsDouble
                ? $"{d.Id}   Double Door {d.Representation} {d.TypeId}   {d.Wall} at {d.At:G6}   {d.Width:G6} x {d.Height:G6}   hinges both, opens {d.Swing}, offset toward swing {d.HingeOffset?.ToString("G6") ?? "family default"}, frame {d.Frame ?? "family default"}   swing along facing {d.SwingAlongFacing?.ToString() ?? "from arc"}"
                : $"{d.Id}   Door {d.Representation} {d.TypeId}   {d.Wall} at {d.At:G6}   {d.Width:G6} x {d.Height:G6}   hinge toward {d.Hinge}, opens {d.Swing}, offset toward swing {d.HingeOffset?.ToString("G6") ?? "family default"}, frame {d.Frame ?? "family default"}   hinge along hand {d.HingeAlongHand?.ToString() ?? "from arc"}   swing along facing {d.SwingAlongFacing?.ToString() ?? "from arc"}");
        foreach (var w in Windows)
            text.AppendLine($"{w.Id}   Window {w.Representation} {w.TypeId}   {w.Wall} at {w.At:G6}   {w.Width:G6} x {w.Height:G6}   sill {w.Sill:G6}   facing {w.Facing}");
        foreach (var f in Fixtures)
            text.AppendLine($"{f.Id}   {f.Kind} {f.Representation} {f.TypeId}   {f.Anchor} {f.Point}   elevation {f.Elevation:G6}   front {f.Angle:G6}°   {f.Wall}   " +
                (f.Representation == "geometry" ? $"{f.Width:G6} x {f.Depth:G6} x {f.Height:G6}" : $"offset from facing {f.FrontOffset:G6}°"));
        foreach (var s in Stairs)
            text.AppendLine($"{s.Id}   Stair from {s.Story} to {s.TopStory}   {s.Start} to {s.End}   width {s.Width:G6}   {s.Risers} risers   opening {s.OpeningWidth:G6} wide in {s.TopFloor}   guard offset {s.GuardOffset?.ToString("G6") ?? "none"}");
        foreach (var r in Rooms) text.AppendLine($"{r.Id}   Room   {r.Name}   {r.Point}");
        foreach (var f in Floors) text.AppendLine($"{f.Id}   Floor {f.Assembly?.Id ?? f.Representation} {f.TypeId}   thickness {f.Thickness:G6}   {string.Join("  ", f.Boundary)}");
        foreach (var r in Roofs) text.AppendLine($"{r.Id}   {r.Shape} roof {r.Assembly?.Id ?? r.Representation} pitch {r.Pitch:G8} slope edges [{string.Join(",", Enumerable.Range(0, r.Boundary.Length).Where(r.Slopes))}] {r.TypeId}   underside {r.Underside:G6}   thickness {r.Thickness:G6}   {string.Join("  ", r.Boundary)}");
        return text.ToString();
    }
}
