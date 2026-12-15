using System.Text.Json;
using System.Text.Json.Nodes;

namespace RevitMCP;

// Keep exactly one checked input for this MCP session. The model doesn't
// retype hundreds of coordinates between the drawing and the Revit preview.
internal sealed class PlanSession(string? autoBuild = null)
{
    private bool spent;
    private string? handle;
    private JsonElement source;

    public JsonElement Check(JsonElement plan)
    {
        handle = null;
        var review = PlanReader.Inspect(plan);
        var png = PlanDrawing.Draw(review.Plan);
        source = plan.Clone();
        handle = Guid.NewGuid().ToString("N");
        return JsonSerializer.SerializeToElement(new
        {
            plan_token = handle,
            report = Report(review),
            captures = new[] { new { view = "plan_check", mime_type = "image/png", data = Convert.ToBase64String(png) } }
        });
    }

    public JsonElement Match(JsonElement arguments)
    {
        if (handle == null || arguments.GetProperty("plan_token").GetString() != handle)
            throw new ArgumentException("Use the latest check_house_plan token from this session.");
        return arguments.TryGetProperty("material_query", out var query)
            ? JsonSerializer.SerializeToElement(new { plan = source, material_query = query })
            : JsonSerializer.SerializeToElement(new { plan = source });
    }

    public JsonElement Expand(JsonElement arguments)
    {
        bool commit = arguments.TryGetProperty("mode", out var mode) && mode.ValueEquals("commit");
        bool hasHandle = arguments.TryGetProperty("plan_token", out var token);
        if (commit)
        {
            if (arguments.EnumerateObject().Any(k => k.Name is not ("mode" or "preview_token")) ||
                !arguments.TryGetProperty("preview_token", out _))
                throw new ArgumentException("For commit send only mode and the Revit preview_token.");
            if (autoBuild == null) return arguments;
            // Only the launch command can opt in. Spend the attempt before sending it.
            if (spent) throw new InvalidOperationException("Automatic build already used. Inspect Revit before another build.");
            spent = true;
            return JsonSerializer.SerializeToElement(new
            {
                mode = "commit", preview_token = arguments.GetProperty("preview_token"),
                auto_document_id = autoBuild
            });
        }
        if (!hasHandle || handle == null || token.GetString() != handle || arguments.TryGetProperty("preview_token", out _))
            throw new ArgumentException("First run check_house_plan and supply its latest plan_token in this session.");
        var fields = arguments.EnumerateObject().Where(f => f.Name is not ("plan_token" or "level_id" or "type_ids"))
            .ToDictionary(f => f.Name, f => f.Value);
        var plan = JsonNode.Parse(source.GetRawText())!.AsObject();
        if (arguments.TryGetProperty("level_id", out var level)) plan.Add("level_id", level.GetInt64());
        if (arguments.TryGetProperty("type_ids", out var map))
        {
            var bindings = map.EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetInt64());
            foreach (string key in new[] { "walls", "doors", "windows", "fixtures", "floors", "roofs" })
                if (plan[key] is JsonArray rows)
                    foreach (var row in rows)
                        if (bindings.Remove(row!["id"]!.GetValue<string>(), out long id)) row.AsObject().Add("type_id", id);
            if (bindings.Count > 0) throw new ArgumentException($"Unknown source marks {string.Join(", ", bindings.Keys)}.");
        }
        fields["plan"] = JsonSerializer.SerializeToElement(plan);
        PlanReader.Read(fields["plan"]);
        return JsonSerializer.SerializeToElement(fields);
    }

    public static object Report(PlanReview review)
    {
        var p = review.Plan;
        var walls = p.Walls.ToDictionary(w => w.Id);
        static double[] Pair(PlanPoint p) => [Math.Round(p.X, 7), Math.Round(p.Y, 7)];
        return new
        {
            source = "drawing geometry only",
            units = "ft",
            unresolved = review.Missing, notes = review.Notes,
            counts = new { stairs = p.Stairs.Length, walls = p.Walls.Length, doors = p.Doors.Length, windows = p.Windows.Length,
                fixtures = p.Fixtures.Length, rooms = p.Rooms.Length, floors = p.Floors.Length, roofs = p.Roofs.Length },
            stories = p.Stories.Select(s => new { id = s.Id, elevation = s.Elevation, level_id = s.LevelId > 0 ? s.LevelId : (long?)null }),
            stairs = p.Stairs.Select(s => new { id = s.Id, story = s.Story, top_floor = s.TopFloor, risers = s.Risers,
                tread = s.Tread, width = s.Width, opening = s.Opening().Select(Pair),
                guard_path = s.GuardOffset.HasValue ? s.Guard().Select(Pair) : null }),
            roofs = p.Roofs.Select(r => new { id = r.Id, story = r.Story, shape = r.Shape, pitch = r.Pitch,
                slope_edges = Enumerable.Range(0, r.Boundary.Length).Where(r.Slopes), rise = r.Rise,
                underside = r.Underside, thickness = r.Thickness, assembly = r.Assembly?.Id,
                attached_walls = p.Walls.Where(w => w.TopRoof == r.Id).Select(w => w.Id) }),
            assemblies = p.Assemblies.Select(a => new { id = a.Id, thickness = a.Thickness,
                layers = a.Layers.Select(l => new { material = l.Material.Id, color = l.Material.Color,
                    material_id = l.Material.MaterialId > 0 ? l.Material.MaterialId : (long?)null,
                    function = l.Function, thickness = l.Thickness }),
                used_by = p.Walls.Where(w => w.Assembly == a).Select(w => w.Id)
                    .Concat(p.Floors.Where(f => f.Assembly == a).Select(f => f.Id))
                    .Concat(p.Roofs.Where(r => r.Assembly == a).Select(r => r.Id)) }),
            doors = p.Doors.Select(d => new
            {
                id = d.Id, story = walls[d.Wall].Story, hinge = Pair(d.Pivot(walls[d.Wall])), closed_tip = Pair(d.Closed(walls[d.Wall])),
                open_tip = Pair(d.Open(walls[d.Wall]))
            }),
            windows = p.Windows.Select(w => new
            {
                id = w.Id, story = walls[w.Wall].Story, center = Pair(walls[w.Wall].At(w.At)), facing = Pair(walls[w.Wall].Normal(w.Facing)), sill = w.Sill
            }),
            fixtures = p.Fixtures.Select(f => new { id = f.Id, story = f.Story, point = Pair(f.Point), front = Pair(f.Front()),
                front_offset_degrees = f.FrontOffset, facing_axis = f.Representation == "family" ? Pair(f.WantedFacing()) : null,
                anchor = f.Anchor, center = f.Depth.HasValue ? Pair(f.Point + f.Front() * (f.Depth.Value / 2)) : null,
                width = f.Width, depth = f.Depth, height = f.Height })
        };
    }
}
