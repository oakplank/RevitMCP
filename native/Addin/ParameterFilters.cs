using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Rules = Autodesk.Revit.DB.ParameterFilterRuleFactory;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static ElementId[] FilterCategories(Document doc, JsonElement args)
    {
        var valid = ParameterFilterUtilities.GetAllFilterableCategories().ToHashSet();
        var ids = Names(args, "category_names").Select(n => CategoryId(doc, n)).Distinct().ToArray();
        foreach (var id in ids)
            if (!valid.Contains(id))
                throw new ArgumentException($"Revit cannot filter category {Category.GetCategory(doc, id)?.Name} in a view.");
        return ids;
    }

    private static string FilterFieldKey(Document doc, ElementId id) =>
        NativeParameter(id.Value)?.ToString() ?? (doc.GetElement(id) as SharedParameterElement)?.GuidValue.ToString() ?? $"id:{id.Value}";

    private static object FilterParameters(Document doc, JsonElement args)
    {
        var categories = FilterCategories(doc, args);
        string? part = Text(args, "name_contains");
        long? selector = ParameterSelectorId(part);
        var fields = ParameterFilterUtilities.GetFilterableParametersInCommon(doc, categories).Select(id =>
        {
            string key = FilterFieldKey(doc, id);
            string? name = null;
            StorageType? storage = null;
            if (NativeParameter(id.Value) is { } parameter)
            {
                try
                {
                    name = LabelUtils.GetLabelFor(parameter);
                    storage = doc.GetTypeOfStorage(ParameterUtils.GetParameterTypeId(parameter));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { } // Some built-ins have no display label.
            }
            else
            {
                name = doc.GetElement(id)?.Name;
                storage = RuleStorage(RuleSpec(doc, categories, id));
            }
            return new { key, name, parameter_id = id.Value, storage = storage?.ToString() };
        }).Where(f => f.parameter_id == selector || Contains(f.key, part) || Contains(f.name, part))
            .OrderBy(f => f.name).ThenBy(f => f.parameter_id).ToArray();
        return Page(args, "parameters", fields, f => f);
    }

    private static BimResult CreateParameterFilter(Document doc, JsonElement args, CancellationToken token)
    {
        var name = Nonblank(args, "filter_name");
        var categories = FilterCategories(doc, args);
        var common = ParameterFilterUtilities.GetFilterableParametersInCommon(doc, categories).ToHashSet();
        var rules = new List<FilterRule>();
        foreach (var field in args.GetProperty("rules").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string key = Nonblank(field, "parameter_name");
            var id = ParameterSelectorId(key) is long number ? new ElementId(number)
                : Guid.TryParse(key, out var guid) ? SharedParameterElement.Lookup(doc, guid)?.Id : null;
            if (id == null || !common.Contains(id))
                throw new ArgumentException($"Use a parameter key filterable for all selected categories. Check '{key}' with list_filter_parameters for the same categories.");
            rules.Add(ViewRule(doc, categories, field, id));
        }
        bool any = Text(args, "match") == "any";
        using ElementFilter filter = any && rules.Count > 1
            ? new LogicalOrFilter(rules.Select(r => (ElementFilter)new ElementParameterFilter(r)).ToList())
            : new ElementParameterFilter(rules);
        if (!ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, categories.ToHashSet(), filter))
            throw new ArgumentException("Revit cannot use this combination of rules for a view filter.");
        var created = ParameterFilterElement.Create(doc, name, categories, filter);
        object Read()
        {
            if (!created.GetCategories().ToHashSet().SetEquals(categories) || created.Name != name)
                throw new InvalidOperationException("Revit changed the requested filter name or categories.");
            return FilterDefinition(created, args, token);
        }
        return new(Read, ResultIds: [created.Id]);
    }

    // Templates may have no instances. Use the definition directly when the API supports it.
    private static ForgeTypeId? RuleSpec(Document doc, ElementId[] categories, ElementId id)
    {
        if (NativeParameter(id.Value) is not { } key)
            return (doc.GetElement(id) as ParameterElement)?.GetDefinition().GetDataType();
#if REVIT2025
        using var populated = new ElementParameterFilter(Rules.CreateHasValueParameterRule(id));
        using var accepted = new ElementMulticategoryFilter(categories);
        using var items = new FilteredElementCollector(doc);
        var e = items.WhereElementIsNotElementType().WherePasses(accepted).WherePasses(populated).FirstElement();
        if (e == null) return null;
        return (e.get_Parameter(key) ?? doc.GetElement(e.GetTypeId())?.get_Parameter(key))?.Definition.GetDataType();
#else
        using var definition = ParameterUtils.GetDefinition(ParameterUtils.GetParameterTypeId(key));
        return definition?.GetDataType();
#endif
    }

    private static StorageType? RuleStorage(ForgeTypeId? spec) => spec == null ? null :
        UnitUtils.IsMeasurableSpec(spec) ? StorageType.Double :
        spec == SpecTypeId.Boolean.YesNo || spec == SpecTypeId.Int.Integer || spec == SpecTypeId.Int.NumberOfPoles ? StorageType.Integer :
        spec == SpecTypeId.String.Text || spec == SpecTypeId.String.MultilineText || spec == SpecTypeId.String.Url ? StorageType.String :
        StorageType.ElementId;

    private static FilterRule ViewRule(Document doc, ElementId[] categories, JsonElement field, ElementId id)
    {
        string op = Nonblank(field, "operator");
        string? unit = Text(field, "unit");
        bool hasValue = field.TryGetProperty("value", out var value);
        bool hasId = field.TryGetProperty("element_id", out var other);
        if (op is "has_value" or "has_no_value")
            return op == "has_value" ? Rules.CreateHasValueParameterRule(id) : Rules.CreateHasNoValueParameterRule(id);
        // A filter parameter may be type-owned. Read a real definition before converting units.
        StorageType? storage = NativeParameter(id.Value) is { } key
            ? doc.GetTypeOfStorage(ParameterUtils.GetParameterTypeId(key)) : null;
        ForgeTypeId? spec = null;
        if (storage is null or StorageType.Double or StorageType.Integer)
        {
            spec = RuleSpec(doc, categories, id);
            storage ??= RuleStorage(spec);
        }
        if (unit != null && storage != StorageType.Double && !(storage == StorageType.Integer && unit == "internal"))
            throw new ArgumentException("Supply unit only for measurements, or use internal for integer fields.");
        if (hasId && storage == StorageType.ElementId)
        {
            var parameter = NativeParameter(id.Value);
            bool phase = parameter is BuiltInParameter.PHASE_CREATED or BuiltInParameter.PHASE_DEMOLISHED;
            var target = new ElementId(phase ? ParsePhaseId(other) : ParseId(other));
            var referenced = doc.GetElement(target) ?? throw new ArgumentException("The rule element_id does not exist.");
            if (phase && referenced is not Phase)
                throw new ArgumentException("Use a phase ID from get_project_context.");
            if (referenced is not Level && (FilterElementIdRule.UsesLevelFiltering(doc, id) ||
                parameter is BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM or BuiltInParameter.FAMILY_LEVEL_PARAM
                    or BuiltInParameter.LEVEL_PARAM or BuiltInParameter.WALL_BASE_CONSTRAINT or BuiltInParameter.WALL_HEIGHT_TYPE))
                throw new ArgumentException("Use a level ID from list_levels.");
            return op switch
            {
                "equals" => Rules.CreateEqualsRule(id, target), "not_equals" => Rules.CreateNotEqualsRule(id, target),
                _ => throw new ArgumentException("Use equals or not_equals for a reference.")
            };
        }
        if (storage == StorageType.String && value.ValueKind == JsonValueKind.String)
        {
            string text = value.GetString()!;
            return op switch
            {
                "equals" => Rules.CreateEqualsRule(id, text), "not_equals" => Rules.CreateNotEqualsRule(id, text),
                "contains" => Rules.CreateContainsRule(id, text), "starts_with" => Rules.CreateBeginsWithRule(id, text),
                "ends_with" => Rules.CreateEndsWithRule(id, text), "not_contains" => Rules.CreateNotContainsRule(id, text),
                "not_starts_with" => Rules.CreateNotBeginsWithRule(id, text), "not_ends_with" => Rules.CreateNotEndsWithRule(id, text),
                _ => throw new ArgumentException("Choose a text comparison for a string parameter.")
            };
        }
        if (storage == StorageType.Integer)
        {
            int n = value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt32(out int number) => number,
                JsonValueKind.True or JsonValueKind.False when spec == SpecTypeId.Boolean.YesNo => value.GetBoolean() ? 1 : 0,
                _ => throw new ArgumentException("Use an integer, or a boolean for a Yes/No parameter.")
            };
            if (spec == SpecTypeId.Boolean.YesNo && n is not (0 or 1))
                throw new ArgumentException("Use true, false, 1 or 0 for a Yes/No parameter.");
            return op switch
            {
                "equals" => Rules.CreateEqualsRule(id, n), "not_equals" => Rules.CreateNotEqualsRule(id, n),
                "lt" => Rules.CreateLessRule(id, n), "lte" => Rules.CreateLessOrEqualRule(id, n),
                "gt" => Rules.CreateGreaterRule(id, n), "gte" => Rules.CreateGreaterOrEqualRule(id, n),
                _ => throw new ArgumentException("Choose a numeric comparison for an integer.")
            };
        }
        if (storage == StorageType.Double && spec != null && hasValue)
        {
            double x = Measure(doc, spec, value, unit);
            const double epsilon = 1e-8;
            return op switch
            {
                "equals" => Rules.CreateEqualsRule(id, x, epsilon), "not_equals" => Rules.CreateNotEqualsRule(id, x, epsilon),
                "lt" => Rules.CreateLessRule(id, x, epsilon), "lte" => Rules.CreateLessOrEqualRule(id, x, epsilon),
                "gt" => Rules.CreateGreaterRule(id, x, epsilon), "gte" => Rules.CreateGreaterOrEqualRule(id, x, epsilon),
                _ => throw new ArgumentException("Choose a numeric comparison for a measurement.")
            };
        }
        throw new ArgumentException(storage switch
        {
            StorageType.String => "Supply text in value for a string parameter.",
            StorageType.ElementId => "Supply element_id for a reference parameter.",
            StorageType.Double when spec != null => "Supply value and unit for a measured parameter.",
            _ => "Revit could not provide this parameter definition. Check list_filter_parameters and whether any instance has the field."
        });
    }

    private static object ReadViewFilters(UIDocument ui, JsonElement args, CancellationToken token)
    {
        bool project = Flag(args, "project"), detail = args.TryGetProperty("filter_id", out _);
        if (!project && !detail) return ViewFilters(GraphicsView(ui, args), args);
        if (args.TryGetProperty("view_id", out _) || args.TryGetProperty("view_name", out _))
            throw new ArgumentException("Omit the view when inspecting project filters.");
        if (detail)
        {
            if (args.TryGetProperty("name_contains", out _) || args.TryGetProperty("offset", out _))
                throw new ArgumentException("Use filter_id alone for a filter definition.");
            return FilterDefinition(Required<FilterElement>(ui.Document, args, "filter_id"), args, token);
        }
        using var all = new FilteredElementCollector(ui.Document);
        string? part = Text(args, "name_contains");
        var filters = all.OfClass(typeof(FilterElement)).OfType<FilterElement>().Where(f => Contains(f.Name, part))
            .OrderBy(f => f.Name).ThenBy(f => f.Id.Value).ToArray();
        return Page(args, "filters", filters, f => new { filter_id = f.Id.Value, name = f.Name, kind = f.GetType().Name });
    }

    private static object FilterDefinition(FilterElement element, JsonElement args, CancellationToken token)
    {
        var doc = element.Document;
        var filter = element as ParameterFilterElement;
        var categories = filter?.GetCategories();
        using var tree = filter?.GetElementFilter();
        int count = 0;
        var sample = new List<long>();
        void Count(ElementId id)
        {
            token.ThrowIfCancellationRequested();
            if (count++ < 5) sample.Add(id.Value);
        }
        if (element is SelectionFilterElement selection)
        {
            foreach (var id in selection.GetElementIds()) Count(id);
        }
        else if (categories is { Count: > 0 })
        {
            using var items = new FilteredElementCollector(doc);
            using var accepted = new ElementMulticategoryFilter(categories);
            items.WhereElementIsNotElementType().WherePasses(accepted);
            if (tree != null) items.WherePasses(tree);
            using var cursor = items.GetElementIdIterator();
            cursor.Reset();
            while (cursor.MoveNext()) Count(cursor.Current);
        }
        else throw new ArgumentException("Unsupported filter definition.");
        if (args.TryGetProperty("expected_count", out var expected) && count != expected.GetInt32())
            throw new InvalidOperationException($"Expected {expected} matching instances. The Revit filter matches {count} in the project.");
        string[] Categories(IEnumerable<ElementId> ids) => ids.Select(id => Category.GetCategory(doc, id)?.BuiltInCategory.ToString() ?? $"id:{id.Value}").ToArray();
        object Rule(FilterRule rule)
        {
            if (rule is FilterInverseRule inverse) return new { inverse = Rule(inverse.GetInnerRule()) };
            if (rule is FilterCategoryRule category) return new { category_names = Categories(category.GetCategories()) };
            var id = rule.GetRuleParameter();
            if (id == ElementId.InvalidElementId) return new { unsupported = rule.GetType().Name };
            var key = FilterFieldKey(doc, id);
            string comparison = rule switch
            {
                FilterStringRule s => s.GetEvaluator().GetType().Name,
                FilterNumericValueRule number => number.GetEvaluator().GetType().Name,
                _ => rule.GetType().Name
            };
            if (rule is FilterElementIdRule reference)
            {
                var target = doc.GetElement(reference.RuleValue);
                return new { parameter_name = key, comparison, element_id = reference.RuleValue.Value, name = target?.Name, revit_class = target?.GetType().Name };
            }
            object? value = rule switch
            {
                FilterGlobalParameterAssociationRule global => global.RuleValue.Value,
                FilterStringRule s => s.RuleString, FilterIntegerRule i => i.RuleValue,
                FilterDoubleRule d => d.RuleValue,
                _ => null
            };
            return new { parameter_name = key, comparison, value, unit = rule is FilterDoubleRule ? "internal" : null };
        }
        object Node(ElementFilter test) => test switch
        {
            ElementParameterFilter p => new { match = "all", inverted = p.Inverted, rules = p.GetRules().Select(Rule).ToArray() },
            ElementLogicalFilter l => new { match = l is LogicalOrFilter ? "any" : "all", inverted = l.Inverted,
                filters = l.GetFilters().Select(Node).ToArray() },
            _ => new { unsupported = test.GetType().Name }
        };
        return new
        {
            status = "success", filter_id = element.Id.Value, name = element.Name, kind = element.GetType().Name,
            category_names = categories == null ? null : Categories(categories),
            definition = tree == null ? null : Node(tree), project_count = count, sample_ids = sample
        };
    }
}
