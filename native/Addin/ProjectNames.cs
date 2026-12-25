using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private sealed record Term(string Kind, string Name, long? Id = null, string? Key = null, string? Category = null, string? Family = null,
        object? Collection = null)
    {
        internal object Data => Kind == "sheet"
            ? new { kind = Kind, name = Name, id = Id, key = Key, sheet_collection = Collection }
            : new { kind = Kind, name = Name, id = Id, key = Key, category = Category, family = Family };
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
                    if (Need("sheet")) rows.Add(new("sheet", sheet.Name, sheet.Id.Value, sheet.SheetNumber, Collection: SheetCollectionInfo(sheet)));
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
        bool needsCategory = false;
        if (resolve && Text(input, "category_name") is { } query)
        {
            var exact = rows.Where(t => t.Kind == "category" && NameScore(t, query) == 0).ToArray();
            if (exact.Length == 1) cat = new ElementId(exact[0].Id!.Value);
            else needsCategory = true;
        }
        if (!needsCategory && (Need("family") || Need("type")))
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

        string? search = Text(args, "name_contains");
        long? selector = ParameterSelectorId(search);
        var owners = new HashSet<long>();
        bool fields = !needsCategory && Need("parameter");
        bool sampled = fields && !args.TryGetProperty("element_ids", out _);
        bool limited = false;
        var targetIds = fields && !sampled ? Ids(args, "element_ids").Distinct().ToArray() : [];
        // For explicit targets retain the mapping to each element. A union
        // alone cannot establish that a field is present on every target.
        var byElement = new Dictionary<long, HashSet<long>>();
        if (fields)
        {
            var requested = questions.Where(q => q.Kind == "parameter").Select(q => ParameterSelectorId(q.Query))
                .Append(selector).OfType<long>().Distinct().ToArray();
            void Read(Element e)
            {
                if (!owners.Add(e.Id.Value)) return;
                if (!sampled) byElement[e.Id.Value] = [];
                foreach (Parameter p in AvailableParameters(e, requested))
                {
                    token.ThrowIfCancellationRequested();
                    rows.Add(new("parameter", p.Definition.Name, p.Id.Value, ParameterKey(p)));
                    if (!sampled) byElement[e.Id.Value].Add(p.Id.Value);
                }
                if (e is not ElementType && doc.GetElement(e.GetTypeId()) is ElementType t)
                {
                    Read(t);
                    if (!sampled) byElement[e.Id.Value].UnionWith(byElement[t.Id.Value]);
                }
            }
            if (!sampled)
            {
                foreach (long id in targetIds)
                {
                    var owner = doc.GetElement(new ElementId(id)) ?? throw new ArgumentException($"Missing parameter owner {id}.");
                    if (cat != null && owner.Category?.Id != cat)
                        throw new ArgumentException($"Element {id} ({owner.Category?.Name ?? "no category"}) is outside category_name. Check the IDs or omit category_name.");
                    Read(owner);
                }
            }
            else if (cat != null)
            {
                // A category can contain families with different parameters.
                // A project definition alone is no evidence that this category uses it.
                var seen = new HashSet<long>();
                using var instances = new FilteredElementCollector(doc);
                int scanned = 0;
                foreach (var instance in instances.OfCategoryId(cat).WhereElementIsNotElementType())
                {
                    token.ThrowIfCancellationRequested();
                    if (++scanned > 2048) { limited = true; break; }
                    if (!seen.Add(instance.GetTypeId().Value)) continue;
                    if (seen.Count > 32) { limited = true; break; }
                    Read(instance);
                }
                if (seen.Count == 0)
                {
                    using var types = new FilteredElementCollector(doc);
                    foreach (var type in types.OfCategoryId(cat).WhereElementIsElementType())
                    {
                        if (owners.Count == 32) { limited = true; break; }
                        Read(type);
                    }
                }
            }
            else
            {
                ElementId[] ids = new[]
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
        long[] Missing(Term term) => term.Kind == "parameter" && term.Id is long id
            ? targetIds.Where(e => !byElement[e].Contains(id)).ToArray() : [];

        object Data(Term term)
        {
            if (term.Kind != "parameter" || targetIds.Length == 0) return term.Data;
            var missing = Missing(term);
            return new
            {
                kind = term.Kind, name = term.Name, id = term.Id, key = term.Key,
                matched_count = targetIds.Length - missing.Length, missing_element_ids = missing
            };
        }

        const string coverage = "parameter_owner_ids lists all scanned elements and types. missing_element_ids lists targets without that key on the element or its type.";
        var sorted = rows.OrderBy(t => t.Kind, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id).ThenBy(t => t.Category, StringComparer.Ordinal).ToArray();
        if (!resolve)
        {
            var matching = sorted.Where(t => Contains(t.Name, search) || Contains(t.Key, search) || Contains(t.Family, search) ||
                t.Kind == "parameter" && selector != null && t.Id == selector).ToArray();
            var reply = Page(args, "entries", matching, Data, 50);
            reply["counts"] = matching.GroupBy(t => t.Kind).ToDictionary(g => g.Key, g => g.Count());
            reply["parameter_sampled"] = sampled;
            if (limited) reply["parameter_sample_limited"] = true;
            reply["parameter_owner_ids"] = owners.Order().ToArray();
            if (targetIds.Length > 0) reply["note"] = coverage;
            return reply;
        }
        int take = Number(args, "limit", 5);
        string? familyName = Text(input, "family_name");
        var subset = sorted.ToLookup(t => t.Kind);
        var matches = questions.Distinct().Select(q =>
        {
            token.ThrowIfCancellationRequested();
            bool deferred = needsCategory && q.Kind is "family" or "type" or "parameter";
            var choices = subset[q.Kind].AsEnumerable();
            if (q.Kind == "type" && familyName != null)
                choices = choices.Where(t => string.Equals(t.Family, familyName, StringComparison.OrdinalIgnoreCase));
            var id = q.Kind == "parameter" ? ParameterSelectorId(q.Query) : null;
            var lookup = q.Kind == "parameter" && Guid.TryParse(q.Query, out var guid) ? guid.ToString() : q.Query;
            var ranked = choices.Select(t => (Item: t, Rank: id != null && t.Id == id ? 0 : NameScore(t, lookup))).Where(t => t.Rank < 5)
                .OrderBy(t => t.Rank).ThenBy(t => t.Item.Name.Length).ToArray();
            int exact = ranked.Count(r => r.Rank == 0);
            bool someMissing = exact == 1 && Missing(ranked[0].Item).Length > 0;
            return new
            {
                kind = q.Kind, query = q.Query, status = deferred ? "needs_category" : someMissing ? "some_missing" : exact == 1 ? "exact" : exact > 1 ? "ambiguous" :
                    ranked.Length == 0 ? "missing" : "candidates",
                resolved = exact == 1 && !someMissing ? Data(ranked[0].Item) : null, exact_count = deferred ? (int?)null : exact,
                total = deferred ? (int?)null : ranked.Length,
                candidates = ranked.Take(take).Select(t => Data(t.Item)).ToArray()
            };
        }).ToArray();
        return new
        {
            status = "success", results = matches, parameter_sampled = sampled, parameter_sample_limited = limited,
            parameter_owner_ids = owners.Order().ToArray(),
            note = needsCategory ? "Choose an exact category name or OST_ key. Family, type and parameter lookups need that category." :
                sampled ? "Parameter names are sampled. Check the target element_ids before editing. Use the returned keys." :
                fields ? coverage + " Use the key. Display names are case-sensitive." : null
        };
    }

    private static int NameScore(Term term, string query)
    {
        int Rank(string? name)
        {
            if (string.IsNullOrEmpty(name)) return 5;
            if (name.Equals(query, term.Kind == "parameter" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return 0;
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
