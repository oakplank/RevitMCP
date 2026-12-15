using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP;

internal static class StoryChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Examples", "Juniper.json"));
        JsonElement Source(Action<JsonNode>? change = null)
        {
            var node = JsonNode.Parse(json)!;
            change?.Invoke(node);
            return JsonSerializer.SerializeToElement(node);
        }
        void Reject(string message, Action<JsonNode> change)
        {
            try { PlanReader.Inspect(Source(change)); }
            catch (ArgumentException) { check(true, message); return; }
            throw new Exception($"Incorrectly accepted {message}");
        }
        static bool Near(double x, double y) => Math.Abs(x - y) < 1e-7;
        var source = Source();
        HouseCatalog.Check.Validate(JsonSerializer.SerializeToElement(new { plan = source }));
        var p = PlanReader.Inspect(source).Plan;
        var first = p.On(p.Stories[0]);
        var second = p.On(p.Stories[1]);
        check(p.Stories.Length == 2 && Near(p.Stories[1].Elevation, 10), "story elevations use plan units");
        check(first.Doors.Length == 1 && second.Doors.Length == 2 && second.Windows.Length == 8 &&
              second.Fixtures.Length == 2, "openings follow their hosts across stories");
        check(first.Walls[0].Assembly != second.Walls[0].Assembly && Near(first.Walls[0].Thickness, 8d/12)
              && Near(first.Walls[0].Thickness, second.Walls[0].Thickness), "equal width does not merge different finishes");
        check(p.Assemblies.Count() == 5 && Near(p.Floors[0].Thickness!.Value, 1) &&
              p.Floors[0].Assembly == p.Floors[1].Assembly, "shared finish stack and total slab width");
        check(p.Roofs[0].Slopes(0) && !p.Roofs[0].Slopes(2) && Near(p.Roofs[0].Rise, 1), "3 in 12 canopy");
        check(p.Roofs[1].Slopes(1) && p.Roofs[1].Slopes(3) && !p.Roofs[1].Slopes(0)
              && Near(p.Roofs[1].Rise, 8.25), "6 in 12 gable and ridge");
        var hip = PlanReader.Inspect(Source(n =>
        {
            var r = n["roofs"]![1]!.AsObject();
            r.Remove("slope_edge");
            r["shape"] = "hip";
        })).Plan.Roofs[1];
        check(Enumerable.Range(0, 4).All(hip.Slopes) && Near(hip.Rise, 6.25), "hip uses the shorter span");
        var stair = p.Stairs.Single();
        check(Near(stair.Tread, 11d/12) && Near((stair.Opening()[1] - stair.Opening()[0]).Length(), 56d/12)
              && Near((stair.Guard()[2] - stair.Guard()[1]).Length(), 5), "straight stair, floor opening and U railing");
        check(p.ToReviewText().Contains("Story Upper") && p.ToReviewText().Contains("#55746A") &&
              p.ToReviewText().Contains("18 risers"), "approval shows stories, materials and stair dimensions");
        var session = new PlanSession();
        var response = session.Check(source);
        var token = response.GetProperty("plan_token").GetString();
        var q = JsonSerializer.SerializeToElement(new { plan_token = token, material_query = "Oak" });
        HouseCatalog.Match.Validate(q);
        var search = session.Match(q);
        HouseCatalog.MatchHost.Validate(search);
        check(search.GetProperty("material_query").ValueEquals("Oak"), "material search survives MCP expansion");
        var ids = p.Doors.Select(d => d.Id).Concat(p.Windows.Select(w => w.Id)).ToDictionary(id => id, _ => 321L);
        var request = JsonSerializer.SerializeToElement(new { plan_token = token, type_ids = ids, mode = "preview" });
        var bound = PlanReader.Read(session.Expand(request).GetProperty("plan"));
        check(bound.Stories.Length == 2 && bound.Doors.All(d => d.TypeId == 321), "multi-story build without a root level");
        var existing = PlanReader.Inspect(Source(n =>
        {
            var m = n["materials"]![0]!.AsObject();
            m.Remove("color"); m["material_id"] = 123;
        })).Plan;
        check(existing.Walls[0].Assembly!.Layers[0].Material.MaterialId == 123, "existing material binding");
        Reject("mixed root and story levels", n => n["level_id"] = 3);
        Reject("coincident stories", n => n["stories"]![1]!["elevation"] = 0);
        Reject("missing story", n => n["fixtures"]![0]!.AsObject().Remove("story"));
        Reject("unknown story", n => n["rooms"]![2]!["story"] = "Missing");
        Reject("vertical collision", n => n["walls"]![0]!["height"] = 121);
        Reject("wrong story for attachment", n => n["walls"]![0]!["top_roof"] = "Main");
        Reject("roof misses attached wall", n => n["walls"]![4]!["start"]![0] = -20);
        Reject("nonrectangular pitched roof", n => n["roofs"]![1]!["boundary"]![0]![0] = 0);
        Reject("missing pitch", n => n["roofs"]![0]!.AsObject().Remove("pitch"));
        Reject("invalid slope edge", n => n["roofs"]![1]!["slope_edge"] = "1");
        Reject("flat with slope", n => n["roofs"]![0]!["shape"] = "flat");
        Reject("hip with single edge", n => n["roofs"]![1]!["shape"] = "hip");
        Reject("unknown finish", n => n["assemblies"]![0]!["layers"]![0]!["material"] = "missing");
        Reject("material recolor", n => n["materials"]![0]!["material_id"] = 34);
        Reject("invalid color", n => n["materials"]![0]!["color"] = "#apple");
        Reject("missing structural core", n => n["assemblies"]![0]!["layers"]![2]!["function"] = "substrate");
        Reject("layer thickness disagreement", n => n["floors"]![0]!["thickness"] = 10);
        Reject("type and assembly", n => n["walls"]![0]!["type_id"] = 34);
        Reject("unknown exterior orientation", n => n["walls"]![0]!.AsObject().Remove("exterior"));
        Reject("stair landing on same floor", n => n["stairs"]![0]!["top_floor"] = "F1");
        Reject("stair crosses a wall", n => n["stairs"]![0]!["end"]![1] = 185);
        Reject("stair extends past floor", n => n["stairs"]![0]!["start"]![0] = -10);
        Reject("narrow opening", n => n["stairs"]![0]!["opening_width"] = 2);
        Reject("noninteger risers", n => n["stairs"]![0]!["risers"] = 17.5);
        Reject("overlapping stair openings", n =>
        {
            var second = n["stairs"]![0]!.DeepClone();
            second["id"] = "other";
            n["stairs"]!.AsArray().Add(second);
        });
    }
}
