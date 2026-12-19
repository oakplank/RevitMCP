using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static class TypeMatch
{
    private sealed record Need(string Kind, double? Width, double? Height, BuiltInCategory Category, bool Resize = false);
    internal sealed record Candidate(long Id, string Family, string Name, double? Width, double? Height,
        BuiltInCategory Category, string Placement);
    internal sealed record Match(string[] Marks, string Kind, double? Width, double? Height, BuiltInCategory Category,
        Candidate[] Candidates)
    {
        internal bool? NameMatch(Candidate t) =>
            Category == BuiltInCategory.OST_PlumbingFixtures ? FixtureKind.Matches(Kind, t.Family) : null;
        internal bool Exact(Candidate t) => Close(Width, t.Width) && Close(Height, t.Height);
    }

    private static bool Close(double? wanted, double? actual) => wanted == null ||
        (actual != null && Math.Abs(actual.Value - wanted.Value) <= 1 / 304.8);

    internal static Match[] Groups(Document doc, HousePlan plan)
    {
        var requirements = new List<(string Mark, Need Need)>();
        foreach (var w in plan.Walls.Where(w => w.Representation != "generic"))
            requirements.Add((w.Id, new("wall", w.Thickness, null, BuiltInCategory.OST_Walls)));
        foreach (var d in plan.Doors)
            requirements.Add((d.Id, new("door", d.Width, d.Height, BuiltInCategory.OST_Doors, d.Representation == "resize")));
        foreach (var w in plan.Windows)
            requirements.Add((w.Id, new("window", w.Width, w.Height, BuiltInCategory.OST_Windows, w.Representation == "resize")));
        foreach (var f in plan.Floors.Where(f => f.Representation != "generic"))
            requirements.Add((f.Id, new("floor", f.Thickness, null, BuiltInCategory.OST_Floors)));
        foreach (var r in plan.Roofs.Where(r => r.Representation != "generic"))
            requirements.Add((r.Id, new($"{r.Shape} roof", r.Thickness, null, BuiltInCategory.OST_Roofs)));
        foreach (var f in plan.Fixtures.Where(f => f.Representation != "geometry"))
            requirements.Add((f.Id, new(f.Kind, null, null, f.Kind.ToLowerInvariant() switch
            {
                "furniture" => BuiltInCategory.OST_Furniture,
                "appliance" => BuiltInCategory.OST_SpecialityEquipment,
                _ => BuiltInCategory.OST_PlumbingFixtures
            })));

        var categories = requirements.Select(r => r.Need.Category).Distinct().ToList();
        if (categories.Count == 0) return [];
        using var collector = new FilteredElementCollector(doc);
        using var filter = new ElementMulticategoryFilter(categories);
        var types = collector.WhereElementIsElementType().WherePasses(filter).OfType<ElementType>()
            .Select(Describe).OfType<Candidate>().OrderBy(t => t.Id).ToLookup(t => t.Category);
        return requirements.GroupBy(r => r.Need).Select(group =>
        {
            var need = group.Key;
            bool Exact(Candidate t) => Close(need.Width, t.Width) && Close(need.Height, t.Height);
            var candidates = types[need.Category].Where(t => Exact(t) || (need.Resize && t.Width != null && t.Height != null))
                .OrderByDescending(Exact).ThenBy(t => Math.Abs((t.Width - need.Width) ?? 0) + Math.Abs((t.Height - need.Height) ?? 0)).ToArray();
            return new Match(group.Select(item => item.Mark).ToArray(), need.Kind, need.Width, need.Height, need.Category, candidates);
        }).ToArray();
    }

    private static object? Materials(Document doc, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        using var materials = new FilteredElementCollector(doc);
        var hits = materials.OfClass(typeof(Material)).Cast<Material>()
            .Where(m => m.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new
        {
            count = hits.Length, truncated = hits.Length > 24,
            candidates = hits.Take(24).Select(m => new { material_id = m.Id.Value, name = m.Name,
                material_class = m.MaterialClass }).ToArray()
        };
    }

    internal static object Find(Document doc, HousePlan plan, string? materialQuery = null)
    {
        var matches = Groups(doc, plan).Select(group =>
        {
            var choices = group.Candidates.Where(t => group.NameMatch(t) != false)
                .OrderByDescending(t => group.NameMatch(t) == true).ToArray();
            return new
            {
                marks = group.Marks, kind = group.Kind, category = group.Category.ToString(),
                width_or_thickness_ft = group.Width, height_ft = group.Height, count = choices.Length,
                truncated = choices.Length > 12, name_conflicts = group.Candidates.Length - choices.Length,
                guidance = choices.Length != 0 ? null : group.Kind is "door" or "window"
                    ? "No compatible size. Load the specified type or explicitly allow representation=resize and check a new plan."
                    : "No match. Check the loaded library and the required family, placement or thickness.",
                candidates = choices.Take(12).Select(t => new
                {
                    type_id = t.Id, family = t.Family, name = t.Name, placement = t.Placement,
                    resize_required = !group.Exact(t), fixture_name_match = group.NameMatch(t),
                    width_or_thickness_ft = t.Width, height_ft = t.Height
                }).ToArray()
            };
        }).ToArray();
        return new
        {
            document_id = ModelTools.DocumentId(doc), tolerance_mm = 1, matches, materials = Materials(doc, materialQuery),
            note = "No types selected. Slabs filter by thickness when supplied. Fixture names are hints. Obvious plumbing conflicts are excluded. Check the actual family, host and front. Sizes marked resize_required are possible seeds only. Use list_family_types for longer lists."
        };
    }

    private static Candidate? Describe(ElementType type)
    {
        if (type.Category == null) return null;
        var cat = (BuiltInCategory)type.Category.Id.Value;
        string name = type.get_Parameter(BuiltInParameter.SYMBOL_NAME_PARAM)?.AsString() ?? ((Element)type).Name;
        Candidate Info(double? width, double? height, string placement) =>
            new(type.Id.Value, type.FamilyName, name, width, height, cat, placement);
        if (type is WallType { Kind: WallKind.Basic } wall) return Info(wall.Width, null, "basic");
        if (type is FloorType { IsFoundationSlab: false } or RoofType)
        {
            using var layers = ((HostObjAttributes)type).GetCompoundStructure();
            return Info(layers?.GetWidth(), null, type is RoofType ? "footprint" : "level");
        }
        if (type is not FamilySymbol symbol) return null;
        var host = symbol.Family.FamilyPlacementType;
        if (cat is not (BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows))
            return Info(null, null, host.ToString());
        if (host != FamilyPlacementType.OneLevelBasedHosted) return null;
        bool door = cat == BuiltInCategory.OST_Doors;
        return Info(symbol.get_Parameter(door ? BuiltInParameter.DOOR_WIDTH : BuiltInParameter.WINDOW_WIDTH)?.AsDouble(),
            symbol.get_Parameter(door ? BuiltInParameter.DOOR_HEIGHT : BuiltInParameter.WINDOW_HEIGHT)?.AsDouble(), host.ToString());
    }
}
