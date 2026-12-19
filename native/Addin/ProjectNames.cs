using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private sealed record Term(string Kind, string Name, long? Id = null, string? Key = null, string? Category = null, string? Family = null)
    {
        internal object Data => new { kind = Kind, name = Name, id = Id, key = Key, category = Category, family = Family };
    }

    private static object ProjectNames(Document doc, JsonElement args, CancellationToken token)
    {
        var questions = new List<(string Kind, string Query)>();
        bool resolve = args.TryGetProperty("query_terms", out var input);
        if (resolve)
        {
            foreach (var prop in input.EnumerateObject())
            {
                if (prop.Name == "parameter_names")
                    questions.AddRange(Names(input, prop.Name).Select(s => ("parameter", s)));
                else questions.Add((prop.Name[..^5], Nonblank(input, prop.Name)));
            }
            if (questions.Count == 0 || questions.Any(q => q.Query.Length == 0))
                throw new ArgumentException("Supply nonempty query_terms such as category_name and type_name.");
        }

        string? kind = Text(args, "kind");
        bool Need(string k) => resolve ? questions.Any(q => q.Kind == k) : kind == null || kind == k;
        var rows = new HashSet<Term>();
        var categories = doc.Settings.Categories.Cast<Category>().ToArray();
        if (Need("category"))
            foreach (var c in categories) rows.Add(new("category", c.Name, c.Id.Value, c.BuiltInCategory.ToString()));
        if (Need("level"))
        {
            using var levels = new FilteredElementCollector(doc);
            foreach (Level level in levels.OfClass(typeof(Level))) rows.Add(new("level", level.Name, level.Id.Value));
        }
        if (Need("view") || Need("sheet"))
        {
            using var views = new FilteredElementCollector(doc);
            foreach (View view in views.OfClass(typeof(View)))
            {
                token.ThrowIfCancellationRequested();
                if (view.IsTemplate) continue;
                if (view is ViewSheet sheet)
                {
                    if (Need("sheet")) rows.Add(new("sheet", sheet.Name, sheet.Id.Value, sheet.SheetNumber));
                }
                else if (Need("view")) rows.Add(new("view", view.Name, view.Id.Value, Category: view.ViewType.ToString()));
            }
        }
        if (Need("material"))
        {
            using var materials = new FilteredElementCollector(doc);
            foreach (Material material in materials.OfClass(typeof(Material)))
                rows.Add(new("material", material.Name, material.Id.Value, Category: material.MaterialClass));
        }

        var cat = Text(args, "category_name") is { } name ? CategoryId(doc, name) : null;
        if (resolve && Text(input, "category_name") is { } query)
        {
            var exact = rows.Where(t => t.Kind == "category" && NameScore(t, query) == 0).ToArray();
            if (exact.Length == 1) cat = new ElementId(exact[0].Id!.Value);
        }
        if (Need("family") || Need("type"))
        {
            using var types = new FilteredElementCollector(doc);
            types.WhereElementIsElementType();
            if (cat != null) types.OfCategoryId(cat);
            foreach (ElementType type in types.OfType<ElementType>())
            {
                token.ThrowIfCancellationRequested();
                if (type.Category == null) continue;
                string category = type.Category.Name, family = type.FamilyName;
                if (Need("family")) rows.Add(new("family", family, (type as FamilySymbol)?.Family.Id.Value, Category: category));
                if (Need("type")) rows.Add(new("type", TypeName(type), type.Id.Value, Category: category, Family: family));
            }
        }

        var owners = new HashSet<long>();
        bool sampled = Need("parameter") && !args.TryGetProperty("element_ids", out _);
        if (Need("parameter"))
        {
            void Read(Element e)
            {
                if (!owners.Add(e.Id.Value)) return;
                foreach (Parameter p in e.Parameters)
                {
                    token.ThrowIfCancellationRequested();
                    string key = p.Definition is InternalDefinition d && d.BuiltInParameter != BuiltInParameter.INVALID
                        ? d.BuiltInParameter.ToString() : p.IsShared ? p.GUID.ToString() : $"id:{p.Id.Value}";
                    rows.Add(new("parameter", p.Definition.Name, p.Id.Value, key));
                }
                if (e is not ElementType && doc.GetElement(e.GetTypeId()) is ElementType t) Read(t);
            }
            if (!sampled)
                foreach (long id in Ids(args, "element_ids"))
                    Read(doc.GetElement(new ElementId(id)) ?? throw new ArgumentException($"Missing parameter owner {id}."));
            else
            {
                ElementId[] ids = cat != null ? [cat] : new[]
                {
                    BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Rooms,
                    BuiltInCategory.OST_Floors, BuiltInCategory.OST_Furniture, BuiltInCategory.OST_MechanicalEquipment,
                    BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Sheets
                }.Select(c => new ElementId(c)).ToArray();
                foreach (var id in ids)
                {
                    using var instances = new FilteredElementCollector(doc);
                    if (instances.OfCategoryId(id).WhereElementIsNotElementType().FirstElement() is { } one) Read(one);
                    else
                    {
                        using var types = new FilteredElementCollector(doc);
                        if (types.OfCategoryId(id).WhereElementIsElementType().FirstElement() is { } type) Read(type);
                    }
                }
                using var parameters = new FilteredElementCollector(doc);
                foreach (ParameterElement p in parameters.OfClass(typeof(ParameterElement)))
                {
                    string key = p is SharedParameterElement shared ? shared.GuidValue.ToString() : $"id:{p.Id.Value}";
                    rows.Add(new("parameter", p.Name, p.Id.Value, key));
                }
            }
        }
        var sorted = rows.OrderBy(t => t.Kind, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id).ThenBy(t => t.Category, StringComparer.Ordinal).ToArray();
        if (!resolve)
        {
            string? search = Text(args, "name_contains");
            var matching = sorted.Where(t => Contains(t.Name, search) || Contains(t.Key, search) || Contains(t.Family, search)).ToArray();
            var reply = Page(args, "entries", matching, t => t.Data, 50);
            reply["counts"] = matching.GroupBy(t => t.Kind).ToDictionary(g => g.Key, g => g.Count());
            reply["parameter_sampled"] = sampled;
            reply["parameter_owner_ids"] = owners.Order().ToArray();
            return reply;
        }
        int take = Number(args, "limit", 5);
        string? familyName = Text(input, "family_name");
        var subset = sorted.ToLookup(t => t.Kind);
        var matches = questions.Distinct().Select(q =>
        {
            token.ThrowIfCancellationRequested();
            var choices = subset[q.Kind].AsEnumerable();
            if (q.Kind == "type" && familyName != null)
                choices = choices.Where(t => string.Equals(t.Family, familyName, StringComparison.OrdinalIgnoreCase));
            var ranked = choices.Select(t => (Item: t, Rank: NameScore(t, q.Query))).Where(t => t.Rank < 5)
                .OrderBy(t => t.Rank).ThenBy(t => t.Item.Name.Length).ToArray();
            int exact = ranked.Count(r => r.Rank == 0);
            return new
            {
                kind = q.Kind, query = q.Query, status = exact == 1 ? "exact" : exact > 1 ? "ambiguous" :
                    ranked.Length == 0 ? "missing" : "candidates",
                resolved = exact == 1 ? ranked[0].Item.Data : null, exact_count = exact, total = ranked.Length,
                candidates = ranked.Take(take).Select(t => t.Item.Data).ToArray()
            };
        }).ToArray();
        return new
        {
            status = "success", results = matches, parameter_sampled = sampled, parameter_owner_ids = owners.Order().ToArray(),
            note = "Resolve means a unique exact name or key among listed candidates. Check parameter keys on each owner before editing."
        };
    }

    private static int NameScore(Term term, string query)
    {
        int Rank(string? name)
        {
            if (string.IsNullOrEmpty(name)) return 5;
            if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 2;
            var words = query.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 1 && words.All(w => name.Contains(w, StringComparison.OrdinalIgnoreCase))) return 3;
            return query.Length > 3 && query.EndsWith('s') && name.AsSpan().Equals(query.AsSpan(0, query.Length - 1),
                StringComparison.OrdinalIgnoreCase) ? 4 : 5;
        }
        return Math.Min(Rank(term.Name), Rank(term.Key));
    }
}
