using System.Text.Json;

namespace RevitMCP;

internal sealed record PlanReview(HousePlan Plan, string[] Missing, string[] Notes);

internal static class PlanReader
{
    public static HousePlan Read(JsonElement source)
    {
        var result = Inspect(source);
        if (result.Missing.Length > 0)
            throw new ArgumentException("Resolve before building. " + string.Join(" | ", result.Missing.Take(12)));
        return result.Plan;
    }

    public static PlanReview Inspect(JsonElement source)
    {
        Fields(source, "plan", "units", "level_id", "walls", "doors", "windows", "fixtures", "rooms", "floors", "roofs", "unresolved", "stories", "materials", "assemblies", "stairs");
        double scale = Text(source, "units") switch
        {
            "ft" => 1, "in" => 1.0 / 12, "mm" => 1.0 / 304.8, "m" => 1.0 / 0.3048,
            _ => throw new ArgumentException("Specify plan.units as mm, m, in or ft.")
        };
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        var notes = new List<string>();
        if (source.TryGetProperty("unresolved", out var unknowns))
        {
            if (unknowns.ValueKind != JsonValueKind.Array) throw new ArgumentException("unresolved must be an array.");
            foreach (var item in unknowns.EnumerateArray())
                missing.Add("Drawing question: " + Clean(item, "unresolved", 300));
        }

        long Binding(JsonElement e, string label, string key = "type_id")
        {
            if (key == "type_id" && (e.TryGetProperty("assembly", out _) ||
                e.TryGetProperty("representation", out var rep) && rep.ValueKind == JsonValueKind.String &&
                    rep.GetString() is "generic" or "geometry"))
            {
                if (e.TryGetProperty(key, out _)) throw new ArgumentException("Omit type_id for generic types and geometry.");
                return 0;
            }
            if (!e.TryGetProperty(key, out var value))
            {
                missing.Add($"{label} needs {key}.");
                return 0;
            }
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var id) || id <= 0)
                throw new ArgumentException($"{label}.{key} must be a positive Revit ID.");
            return id;
        }
        bool multi = source.TryGetProperty("stories", out var storyRows);
        if (multi && (source.TryGetProperty("level_id", out _) || storyRows.ValueKind != JsonValueKind.Array
            || storyRows.GetArrayLength() is < 1 or > 12))
            throw new ArgumentException("Use 1 to 12 stories instead of a top-level level_id.");
        long level = multi ? 0 : Binding(source, "plan", "level_id");

        double Length(JsonElement e, string key, bool positive = true)
        {
            double length = Real(Required(e, key), key) * scale;
            if (Math.Abs(length) > 100_000 || (positive && length <= 0))
                throw new ArgumentException($"Invalid length for {key}.");
            return length;
        }
        PlanPoint Point(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2)
                throw new ArgumentException("Expected a point [x, y].");
            var point = new PlanPoint(Real(value[0], "x") * scale, Real(value[1], "y") * scale);
            if (point.Length() >= 100_000) throw new ArgumentException("Use coordinates close to the project origin.");
            return point;
        }

        T[] Rows<T>(string key, string fields, Func<JsonElement, string, T> parse)
        {
            if (!source.TryGetProperty(key, out var rows)) return [];
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 500)
                throw new ArgumentException($"Provide an array with at most 500 {key}.");
            var allowed = ("id " + fields).Split(' ');
            var entries = new List<T>();
            var names = key is "stories" or "materials" or "assemblies" ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ids;
            foreach (var row in rows.EnumerateArray())
            {
                var label = $"{key}[{entries.Count}]";
                Fields(row, label, allowed);
                string id = Text(row, "id");
                if (!names.Add(id)) throw new ArgumentException($"Duplicate source ID '{id}'.");
                try { entries.Add(parse(row, id)); }
                catch (ArgumentException e) { throw new ArgumentException($"{label} ({id}) — {e.Message}"); }
            }
            return entries.ToArray();
        }

        var stories = Rows("stories", "elevation level_id", (e, id) =>
            new PlanStory(id, Length(e, "elevation", false), e.TryGetProperty("level_id", out _) ? Binding(e, id, "level_id") : 0))
            .OrderBy(s => s.Elevation).ToArray();
        for (int i = 1; i < stories.Length; i++)
            if (stories[i].Elevation - stories[i - 1].Elevation <= 2 / 304.8)
                throw new ArgumentException("Story elevations must differ by more than 2 mm.");
        if (stories.Where(s => s.LevelId > 0).GroupBy(s => s.LevelId).Any(g => g.Count() > 1))
            throw new ArgumentException("Two stories cannot use the same level_id.");
        string? Story(JsonElement e)
        {
            if (!multi && !e.TryGetProperty("story", out _)) return null;
            var name = Text(e, "story");
            if (!stories.Any(s => s.Id == name)) throw new ArgumentException($"Unknown story '{name}'.");
            return name;
        }
        var materials = Rows("materials", "material_id color", (e, id) =>
        {
            if (e.TryGetProperty("material_id", out var value))
            {
                if (e.TryGetProperty("color", out _) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var mid) || mid <= 0)
                    throw new ArgumentException("Use a positive existing material_id without a color.");
                return new PlanMaterial(id, mid, null);
            }
            string color = Text(e, "color");
            if (color.Length != 7 || color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit))
                throw new ArgumentException("Use a material color in #RRGGBB format.");
            return new PlanMaterial(id, 0, color.ToUpperInvariant());
        }).ToDictionary(m => m.Id);
        var assemblies = Rows("assemblies", "layers", (e, id) =>
        {
            var rows = Required(e, "layers");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 1 or > 32)
                throw new ArgumentException("Use 1 to 32 material layers.");
            var layers = rows.EnumerateArray().Select(layer =>
            {
                Fields(layer, "layer", "function", "material", "thickness");
                string role = Text(layer, "function");
                if (role is not ("structure" or "substrate" or "insulation" or "finish1" or "finish2"))
                    throw new ArgumentException($"Unknown layer function '{role}'.");
                string mat = Text(layer, "material");
                if (!materials.TryGetValue(mat, out var material)) throw new ArgumentException($"Unknown material '{mat}'.");
                return new PlanLayer(material, role, Length(layer, "thickness"));
            }).ToArray();
            if (!layers.Any(l => l.Function == "structure"))
                throw new ArgumentException("Include a structural core layer.");
            return new PlanAssembly(id, layers);
        }).ToDictionary(a => a.Id);
        PlanAssembly? Assembly(JsonElement e)
        {
            if (!e.TryGetProperty("assembly", out _)) return null;
            var key = Text(e, "assembly");
            if (!assemblies.TryGetValue(key, out var a)) throw new ArgumentException($"Unknown assembly '{key}'.");
            if (e.TryGetProperty("representation", out var rep) && (rep.ValueKind != JsonValueKind.String || !rep.ValueEquals("generic")))
                throw new ArgumentException("Assembly cannot override an existing type.");
            if (e.TryGetProperty("thickness", out _) && Math.Abs(Length(e, "thickness") - a.Thickness) > 1e-6)
                throw new ArgumentException($"Thickness differs from the sum of layers in '{key}'.");
            return a;
        }
        static string Representation(JsonElement e, string alternative) =>
            e.TryGetProperty("assembly", out _) ? "generic" :
            e.TryGetProperty("representation", out _) ? Choice(e, "representation", "family", alternative) : "family";
        var walls = Rows("walls", "type_id start end thickness height representation exterior story assembly top_roof", (e, id) =>
        {
            var a = Assembly(e);
            if (a?.Layers.Length > 1 && !e.TryGetProperty("exterior", out _))
                throw new ArgumentException("Specify exterior for a layered wall.");
            return new PlanWall(id, Binding(e, id), Point(Required(e, "start")), Point(Required(e, "end")),
                a?.Thickness ?? Length(e, "thickness"), Length(e, "height"), Representation(e, "generic"),
                e.TryGetProperty("exterior", out _) ? Choice(e, "exterior", "left", "right") : null,
                Story(e), a, e.TryGetProperty("top_roof", out _) ? Text(e, "top_roof") : null);
        });
        if (walls.Length == 0) throw new ArgumentException("At least one wall is required.");
        var hosts = walls.ToDictionary(w => w.Id);
        string Wall(JsonElement e)
        {
            string name = Text(e, "wall");
            if (!hosts.ContainsKey(name)) throw new ArgumentException($"Unknown wall '{name}'.");
            return name;
        }
        var doors = Rows("doors", "type_id wall at width height hinge swing hinge_along_hand swing_along_facing representation hinge_offset frame", (e, id) =>
        {
            var door = new PlanDoor(id, Binding(e, id), Wall(e), Length(e, "at"), Length(e, "width"),
                Length(e, "height"), Choice(e, "hinge", "start", "end", "both"), Choice(e, "swing", "left", "right"),
                Flag(e, "hinge_along_hand"), Flag(e, "swing_along_facing"), Representation(e, "resize"),
                e.TryGetProperty("hinge_offset", out _) ? Length(e, "hinge_offset", false) : null,
                e.TryGetProperty("frame", out _) ? Choice(e, "frame", "masonry", "drywall") : null);
            if (Math.Abs(door.HingeOffset ?? 0) > hosts[door.Wall].Thickness / 2 + 1e-9)
                throw new ArgumentException("hinge_offset must be inside the host wall.");
            if (door.HingeOffset.HasValue)
                notes.Add($"{id} requires a measured hinge and 90 degree arc. Family axes alone cannot verify a setback.");
            else if (door.IsDouble ? door.SwingAlongFacing == null : (door.HingeAlongHand == null || door.SwingAlongFacing == null))
                notes.Add($"{id} requires a measurable swing arc or verified family calibration in Revit.");
            return door;
        });
        var windows = Rows("windows", "type_id wall at width height sill facing representation", (e, id) =>
            new PlanWindow(id, Binding(e, id), Wall(e), Length(e, "at"), Length(e, "width"), Length(e, "height"),
                Length(e, "sill", false), Choice(e, "facing", "left", "right"), Representation(e, "resize")));
        var fixtures = Rows("fixtures", "type_id point angle elevation wall kind front_along_facing front_offset_degrees width depth height representation anchor story", (e, id) =>
        {
            double angle = Real(Required(e, "angle"), "angle");
            string representation = Representation(e, "geometry");
            if (representation == "geometry")
            {
                if (Text(e, "kind").ToLowerInvariant() is not ("toilet" or "vanity sink" or "lavatory" or "sink" or "kitchen sink" or "shower tray" or "shower"))
                    throw new ArgumentException("Schematic geometry supports toilets, sinks and shower trays. Use a family for other fixtures.");
                if (Text(e, "anchor") != "back_center" || e.TryGetProperty("front_along_facing", out _) || e.TryGetProperty("type_id", out _) ||
                    e.TryGetProperty("front_offset_degrees", out _) || e.TryGetProperty("wall", out _))
                    throw new ArgumentException("Use back_center with an unhosted shape. No family calibration or wall.");
                notes.Add($"{id} is a dimensioned solid without plumbing connections.");
                return new PlanFixture(id, 0, Point(Required(e, "point")), (angle % 360 + 360) % 360,
                    Length(e, "elevation", false), null, Text(e, "kind"), null, Length(e, "width"), Length(e, "depth"),
                    Length(e, "height"), representation, "back_center", Story(e));
            }
            if (e.TryGetProperty("anchor", out var anchor) && (anchor.ValueKind != JsonValueKind.String || anchor.GetString() != "insertion") ||
                e.TryGetProperty("width", out _) || e.TryGetProperty("depth", out _) || e.TryGetProperty("height", out _))
                throw new ArgumentException("Family fixtures use the type size and insertion point.");
            double? offset = Flag(e, "front_along_facing") switch { true => 0, false => 180, null => null };
            if (e.TryGetProperty("front_offset_degrees", out var delta))
            {
                if (offset.HasValue)
                    throw new ArgumentException("Supply only one family front calibration.");
                offset = Real(delta, "front_offset_degrees");
                if (offset is < -180 or > 180)
                    throw new ArgumentException("Use a front offset between -180 and 180 degrees.");
                if (offset == -180) offset = 180;
            }
            var fixture = new PlanFixture(id, Binding(e, id), Point(Required(e, "point")), (angle % 360 + 360) % 360,
                Length(e, "elevation", false), e.TryGetProperty("wall", out _) ? Wall(e) : null, Text(e, "kind"),
                offset, Story: Story(e));
            if (fixture.FrontOffset == null)
                notes.Add($"{id} is preview-only. Check the visible front and set front_offset_degrees before committing.");
            return fixture;
        });
        var rooms = Rows("rooms", "name point story", (e, id) =>
            new PlanRoom(id, Text(e, "name"), Point(Required(e, "point")), Story(e)));
        PlanPoint[] Polygon(JsonElement e)
        {
            var boundary = Required(e, "boundary");
            if (boundary.ValueKind != JsonValueKind.Array || boundary.GetArrayLength() is < 3 or > 500)
                throw new ArgumentException("Supply 3 to 500 vertices without repeating the first.");
            return boundary.EnumerateArray().Select(Point).ToArray();
        }
        var floors = Rows("floors", "type_id boundary thickness representation story assembly", (e, id) =>
        {
            var a = Assembly(e);
            return new PlanFloor(id, Binding(e, id), Polygon(e), a?.Thickness ?? (e.TryGetProperty("thickness", out _) ||
                Representation(e, "generic") == "generic" ? Length(e, "thickness") : (double?)null), Representation(e, "generic"), Story(e), a);
        });
        var stairs = Rows("stairs", "story top_floor start end width opening_width risers guard_offset", (e, id) =>
        {
            var from = Story(e) ?? throw new ArgumentException("Stairs require stories.");
            var floor = Text(e, "top_floor");
            var to = floors.SingleOrDefault(f => f.Id == floor)?.Story;
            if (to == null || Array.FindIndex(stories, s => s.Id == to) != Array.FindIndex(stories, s => s.Id == from) + 1)
                throw new ArgumentException("top_floor must be a floor on the next story.");
            var count = Required(e, "risers");
            if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int risers) || risers is < 2 or > 100)
                throw new ArgumentException("Supply 2 through 100 risers.");
            var stair = new PlanStair(id, from, to, floor, Point(Required(e, "start")), Point(Required(e, "end")),
                Length(e, "width"), Length(e, "opening_width"), risers, e.TryGetProperty("guard_offset", out _) ? Length(e, "guard_offset") : null);
            if (stair.OpeningWidth < stair.Width || stair.Tread < 1 / 304.8)
                throw new ArgumentException("Use a positive run and an opening at least as wide as the stair.");
            return stair;
        });
        var roofs = Rows("roofs", "type_id boundary thickness underside representation story assembly shape pitch slope_edge", (e, id) =>
        {
            var a = Assembly(e);
            var shape = e.TryGetProperty("shape", out _) ? Text(e, "shape") : "flat";
            if (shape is not ("flat" or "gable" or "hip" or "shed"))
                throw new ArgumentException("Use flat, gable, hip or shed.");
            bool hasPitch = e.TryGetProperty("pitch", out var slope);
            if (hasPitch != (shape != "flat")) throw new ArgumentException("Supply pitch only for a pitched roof.");
            double pitch = hasPitch ? Real(slope, "pitch") : 0;
            if (hasPitch && pitch is <= 0 or > 12) throw new ArgumentException("Use positive rise/run pitch up to 12.");
            int edge = 0;
            if (e.TryGetProperty("slope_edge", out var index) != (shape is "gable" or "shed") ||
                (index.ValueKind != JsonValueKind.Undefined && (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out edge) || edge is < 0 or > 3)))
                throw new ArgumentException("Specify slope_edge 0 to 3 for gable and shed only.");
            return new PlanRoof(id, Binding(e, id), Polygon(e), Length(e, "underside"),
                a?.Thickness ?? Length(e, "thickness"), Representation(e, "generic"), Story(e), a, shape, pitch, edge);
        });
        var plan = new HousePlan(level, walls, doors, windows, fixtures, rooms, floors, roofs) { Stories = stories, Stairs = stairs };
        if (multi)
        {
            foreach (var f in fixtures.Where(f => f.Wall != null))
                if (hosts[f.Wall!].Story != f.Story) throw new ArgumentException($"Fixture {f.Id} and its wall must share a story.");
            foreach (var s in stories)
            {
                var part = plan.On(s);
                if (part.Walls.Length == 0) throw new ArgumentException($"Story {s.Id} needs walls.");
                PlanGeometry.Check(part, notes);
            }
            PlanGeometry.CheckStack(plan);
        }
        else PlanGeometry.Check(plan, notes);
        return new(plan, missing.ToArray(), notes.ToArray());
    }

    private static void Fields(JsonElement row, string label, params string[] allowed)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{label} must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in row.EnumerateObject())
        {
            if (!allowed.Contains(field.Name)) throw new ArgumentException($"Unknown field {label}.{field.Name}.");
            if (!seen.Add(field.Name)) throw new ArgumentException($"Duplicate field {label}.{field.Name}.");
        }
    }

    private static JsonElement Required(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) ? value : throw new ArgumentException($"Missing {key}.");
    private static string Clean(JsonElement value, string key, int max)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 } text ||
            text.Length > max || text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException($"Provide plain text for {key} (1 to {max} characters).");
        return text;
    }
    private static string Text(JsonElement row, string key) => Clean(Required(row, key), key, 80);
    private static string Choice(JsonElement row, string key, params string[] allowed)
    {
        string text = Text(row, key);
        return allowed.Contains(text) ? text : throw new ArgumentException($"{key} must be {string.Join(" or ", allowed)}.");
    }
    private static bool? Flag(JsonElement row, string key) => row.TryGetProperty(key, out var v)
        ? v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean()
            : throw new ArgumentException($"{key} must be true or false.") : null;
    private static double Real(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double n) && double.IsFinite(n)
            ? n : throw new ArgumentException($"Use a finite number for {key}.");
}
