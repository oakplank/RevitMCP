using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP;

internal static class PlanChecks
{
    static void Expect(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    static void Reject(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Accepted invalid case: " + message);
    }

    public static void Run()
    {
        CheckDrawing("Holdout", "Cedar-Walk.json");
        CheckDrawing("Second", "Alder-Bend.json");
        CheckFamilyFronts();
    }

    private static void CheckFamilyFronts()
    {
        var input = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Examples", "Fixture-Check.json")))!;
        HousePlan Inspect() => PlanReader.Inspect(JsonSerializer.SerializeToElement(input)).Plan;
        // This family points 90 degrees clockwise from the Revit facing vector.
        var wanted = new PlanPoint[] { new(1, 0), new(0, -1), new(-1, 0), new(0, 1) };
        var fixtures = Inspect().Fixtures;
        Expect(fixtures.Length == wanted.Length, "Incomplete fixture check.");
        for (int i = 0; i < wanted.Length; i++)
        {
            Expect((fixtures[i].WantedFacing() - wanted[i]).Length() < 1e-9, "Wrong family axis.");
            Expect((fixtures[i].MeasuredFront(wanted[i]) - fixtures[i].Front()).Length() < 1e-9, "Wrong visual front.");
        }
        var wc = input["fixtures"]![0]!.AsObject();
        wc["front_offset_degrees"] = 181;
        Reject(() => Inspect(), "offset out of range");
        wc["front_offset_degrees"] = 45;
        wc["angle"] = 90;
        var axis = Inspect().Fixtures[0].WantedFacing();
        Expect(Math.Abs(axis.X - Math.Sqrt(0.5)) < 1e-9 && Math.Abs(axis.Y - axis.X) < 1e-9, "Oblique family.");
        wc["front_along_facing"] = false;
        Reject(() => Inspect(), "contradictory calibration");
        wc.Remove("front_offset_degrees");
        Expect(Inspect().Fixtures[0].FrontOffset == 180, "Opposing family.");
        wc["front_along_facing"] = true;
        Expect(Inspect().Fixtures[0].FrontOffset == 0, "Aligned family.");
        wc.Remove("front_along_facing");
        Expect(Inspect().Fixtures[0].FrontOffset == null, "Do not infer a family front.");
        Console.WriteLine("Passed visible front and family axis checks.");
    }

    private static void CheckDrawing(string folder, string input)
    {
        string examples = Path.Combine(AppContext.BaseDirectory, "Examples");
        string root = Path.Combine(examples, folder);
        var source = JsonElementOf(File.ReadAllText(Path.Combine(examples, input)));
        var key = JsonElementOf(File.ReadAllText(Path.Combine(root, "expected", "geometry.json")));
        foreach (var file in key.GetProperty("source").EnumerateArray())
        {
            byte[] png = File.ReadAllBytes(Path.Combine(root, file.GetProperty("file").GetString()!));
            Expect(Convert.ToHexString(SHA256.HashData(png)).Equals(file.GetProperty("sha256").GetString(),
                StringComparison.OrdinalIgnoreCase), "The drawing revision changed. Check the reference before scoring.");
        }
        var session = new PlanSession();
        HouseCatalog.Check.Validate(JsonSerializer.SerializeToElement(new { plan = source }));
        var report = session.Check(source);
        var id = report.GetProperty("plan_token").GetString();
        var plan = PlanReader.Inspect(source).Plan;
        Match(key, plan);
        Expect(report.GetProperty("captures")[0].GetProperty("data").GetBytesFromBase64()
            .AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "No valid PNG.");
        Reject(() => PlanReader.Read(source), "missing model bindings");
        var bindings = plan.Doors.Select(d => d.Id).Concat(plan.Windows.Select(w => w.Id))
            .ToDictionary(mark => mark, _ => 123L);
        JsonElement Bind() => JsonSerializer.SerializeToElement(new { plan_token = id, level_id = 99, type_ids = bindings });
        var bound = PlanReader.Read(session.Expand(Bind()).GetProperty("plan"));
        Expect(bound.LevelId == 99 && bound.Doors.All(d => d.TypeId == 123), "Wrong binding.");
        bindings.Add("UNSEEN", 123);
        Reject(() => session.Expand(Bind()), "wrong drawing mark");
        bindings.Remove("UNSEEN");
        session.Check(source);
        Reject(() => session.Expand(Bind()), "superseded plan handle");

        void Bad(Action<JsonNode> mutate)
        {
            var node = JsonNode.Parse(source.GetRawText())!;
            mutate(node);
            Reject(() => PlanReader.Inspect(JsonSerializer.SerializeToElement(node)), "bad geometry or an ambiguous input");
        }
        Bad(p => p["doors"]![0]!["at"] = 1);
        Bad(p => p["doors"]![0]!["hinge"] = "unknown");
        Bad(p => p["doors"]![0]!["hinge_offset"] = 1000);
        Bad(p => p["doors"]![0]!["frame"] = "unknown");
        Bad(p => p["doors"]![0]!["wall"] = "W99");
        Bad(p => p["doors"]![0]!.AsObject().Remove("swing"));
        Bad(p => p["windows"]![0]!["at"] = p["doors"]![0]!["at"]!.DeepClone());
        Bad(p => p["windows"]![0]!["sill"] = 2000);
        Bad(p => p["fixtures"]![0]!["id"] = "D01");
        Bad(p => p["fixtures"]![0]!.AsObject().Remove("angle"));
        Bad(p => p["fixtures"]![0]!["angle"] = plan.Fixtures[0].Angle + 180);
        Bad(p => p["fixtures"]![0]!["kind"] = "unspecified");
        Bad(p => p["fixtures"]![0]!["front_offset_degrees"] = 90);
        Bad(p => p["rooms"]![0]!["point"] = JsonNode.Parse("[0, 0]"));
        Bad(p => p["walls"]![2]!["start"] = p["walls"]![2]!["end"]!.DeepClone());
        Bad(p => p["floors"]![0]!["boundary"] = JsonNode.Parse("[[0,0],[100,100],[100,0],[0,100]]"));
        Bad(p => p["units"] = "yards");
        var sample = PlanReader.Inspect(JsonElementOf(File.ReadAllText(Path.Combine(examples, "studio.json"))));
        Expect(sample.Plan.Doors[0].Pivot(sample.Plan.Walls[0]) == new PlanPoint(3.5, 0), "Inch conversion failed.");
        Console.WriteLine("Passed plan handles, units, missing bindings and invalid geometry controls.");
    }

    private static JsonElement JsonElementOf(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    // Check the compiled plan in world coordinates. The key contains absolute
    // hinge and tip locations. It never supplies inputs to the plan reader.
    private static void Match(JsonElement key, HousePlan p)
    {
        double mm = key.GetProperty("units").GetString() switch
        {
            "mm" => 1, "in" => 25.4, _ => throw new InvalidDataException("Unknown drawing units.")
        };
        bool Near(double ft, double value) => Math.Abs(ft * 304.8 - value * mm) <= 1;
        bool XY(PlanPoint actual, JsonElement expected) =>
            Near(actual.X, expected[0].GetDouble()) && Near(actual.Y, expected[1].GetDouble());
        static bool Axis(PlanPoint actual, JsonElement expected) =>
            Math.Abs(actual.X - expected[0].GetDouble()) < 1e-6 && Math.Abs(actual.Y - expected[1].GetDouble()) < 1e-6;
        var walls = p.Walls.ToDictionary(w => w.Id);
        var ids = new HashSet<string>();
        var failures = new List<string>();
        foreach (var category in new[] { "walls", "doors", "windows", "fixtures", "slabs" })
        foreach (var expected in key.GetProperty(category).EnumerateArray())
        {
            string Text(string field) => expected.GetProperty(field).GetString()!;
            double Number(string field) => expected.GetProperty(field).GetDouble();
            bool At(PlanPoint actual, string field) => XY(actual, expected.GetProperty(field));
            string id = Text("id");
            Expect(ids.Add(id), "Duplicate drawing reference.");
            bool ok;
            if (category == "walls")
            {
                var w = walls[id];
                var normal = expected.GetProperty("outward").GetString() switch
                {
                    "N" => new PlanPoint(0, 1), "S" => new PlanPoint(0, -1),
                    "E" => new PlanPoint(1, 0), "W" => new PlanPoint(-1, 0), _ => default
                };
                ok = At(w.Start, "start") && At(w.End, "end") && Near(w.Thickness, Number("thickness"))
                    && Near(w.Height, Number("top_z")) && (w.Exterior == null ? normal == default : w.Normal(w.Exterior) == normal);
            }
            else if (category == "doors")
            {
                var d = p.Doors.Single(d => d.Id == id);
                var wall = walls[d.Wall];
                ok = d.Wall == Text("host") && At(wall.At(d.At), "center") && Near(d.Width, Number("width"))
                    && Near(d.Height, Number("height")) && At(d.Pivot(wall), "hinge")
                    && At(d.Closed(wall), "closed_tip") && At(d.Open(wall), "open_tip");
            }
            else if (category == "windows")
            {
                var w = p.Windows.Single(w => w.Id == id);
                var wall = walls[w.Wall];
                ok = w.Wall == Text("host") && At(wall.At(w.At), "center") && Near(w.Width, Number("width"))
                    && Near(w.Height, Number("height")) && Near(w.Sill, Number("sill_z")) && Near(w.Sill + w.Height, Number("head_z"))
                    && Axis(wall.Normal(w.Facing), expected.GetProperty("outward_xy"));
            }
            else if (category == "fixtures")
            {
                var f = p.Fixtures.Single(f => f.Id == id);
                var wall = walls[Text("wall")];
                ok = f.Kind.Equals(Text("kind"), StringComparison.OrdinalIgnoreCase) && f.Anchor == "back_center"
                    && At(f.Point, "back_center") && Axis(f.Front(), expected.GetProperty("front_xy"))
                    && At(f.Point + f.Front() * (f.Depth!.Value / 2), "center") && Near(f.Elevation, Number("base_z"))
                    && Near(f.Width!.Value, Number("width")) && Near(f.Depth.Value, Number("depth")) && Near(f.Height!.Value, Number("height"))
                    && Math.Abs(Math.Abs((f.Point - wall.Start).Dot(wall.Direction().Left())) - wall.Thickness / 2) < 1e-6;
            }
            else
            {
                var floor = p.Floors.SingleOrDefault(f => f.Id == id);
                var roof = p.Roofs.SingleOrDefault(r => r.Id == id);
                var boundary = floor?.Boundary ?? roof!.Boundary;
                double thickness = floor?.Thickness ?? roof!.Thickness;
                double bottom = roof?.Underside ?? -thickness;
                var outline = expected.GetProperty("outline");
                ok = boundary.Length == outline.GetArrayLength() && boundary.Select((q, i) => XY(q, outline[i])).All(v => v)
                    && Near(thickness, Number("thickness")) && Near(bottom, Number("base_z")) && Near(bottom + thickness, Number("top_z"));
            }
            if (!ok) failures.Add(id);
        }
        Expect(ids.Count == p.Walls.Length + p.Doors.Length + p.Windows.Length + p.Fixtures.Length + p.Floors.Length + p.Roofs.Length,
            "Extra elements in compiled plan.");
        var zones = p.Rooms.SelectMany(r => r.Name.Split(" / ")).ToHashSet();
        Expect(zones.SetEquals(key.GetProperty("zones").EnumerateArray().Select(z => z.GetString()!)), "Missing zone labels.");
        Console.WriteLine($"{key.GetProperty("project")}. Drawing geometry {ids.Count - failures.Count}/{ids.Count}. Zone names {zones.Count}. No Revit assertions.");
        Expect(failures.Count == 0, "Mismatched source marks " + string.Join(", ", failures));
    }
}
