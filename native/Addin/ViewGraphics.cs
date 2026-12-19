using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static BimResult Visibility(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var view = GraphicsView(ui, args);
        var ids = RequiredTargets(ui, session, args, token);
        var elements = ids.Select(session.Document.GetElement).ToArray();
        bool hide = Flag(args, "hidden");
        var changes = elements.Where(e => e.IsHidden(view) != hide).ToList();
        if (changes.Count > 0)
        {
            if (hide)
            {
                var blocked = changes.FirstOrDefault(e => !e.CanBeHidden(view));
                if (blocked != null) throw new ArgumentException($"Element {blocked.Id.Value} cannot be hidden in this view.");
                view.HideElements(changes.Select(e => e.Id).ToArray());
            }
            else view.UnhideElements(changes.Select(e => e.Id).ToArray());
        }
        object Read()
        {
            if (elements.Any(e => e.IsHidden(view) != hide))
                throw new InvalidOperationException("Revit did not retain the requested per-element visibility.");
            return new { view_id = view.Id.Value, hidden = hide, modified = changes.Count, already_set = ids.Length - changes.Count };
        }
        return new(Read, ViewId: view.Id);
    }

    private static Category[] Categories(View view, JsonElement args)
    {
        var doc = view.Document;
        string? name = Text(args, "name_contains");
        var names = Names(args, "category_names");
        var categories = names.Length == 0 ? doc.Settings.Categories.Cast<Category>() :
            names.Select(n => Category.GetCategory(doc, CategoryId(doc, n)));
        return categories.DistinctBy(c => c.Id.Value)
            .Where(c => Contains(c.Name, name) || Contains(c.BuiltInCategory.ToString(), name))
            .OrderBy(c => c.Name).ThenBy(c => c.Id.Value).ToArray();
    }

    private static object CategorySettings(View view, Category c)
    {
        bool overridable = view.IsCategoryOverridable(c.Id);
        using var graphics = overridable ? view.GetCategoryOverrides(c.Id) : null;
        return new
        {
            name = c.Name, category_id = c.Id.Value, key = c.BuiltInCategory.ToString(), kind = c.CategoryType.ToString(),
            hidden = view.GetCategoryHidden(c.Id), can_hide = view.CanCategoryBeHidden(c.Id),
            object_style_color = Hex(c.LineColor), overrides = graphics == null ? null : Settings(graphics)
        };
    }

    private static object CategoryGraphics(View view, JsonElement args)
    {
        var response = Page(args, "categories", Categories(view, args), c => CategorySettings(view, c));
        response["view_id"] = view.Id.Value;
        response["template_id"] = IdValue(view.ViewTemplateId);
        return response;
    }

    private static BimResult CategoryOverride(View view, JsonElement args)
    {
        var patch = GraphicPatch(view.Document, args);
        bool setVisibility = args.TryGetProperty("hidden", out var hidden);
        if (patch == null && !setVisibility) throw new ArgumentException("Set visibility or one or more override fields.");
        var categories = Categories(view, args);
        var before = categories.Select(c => CategorySettings(view, c)).ToArray();
        var expected = new Dictionary<long, string>();
        foreach (var c in categories)
        {
            if (setVisibility)
            {
                if (!view.CanCategoryBeHidden(c.Id)) throw new ArgumentException($"Cannot change visibility for {c.Name}.");
                view.SetCategoryHidden(c.Id, hidden.GetBoolean());
            }
            if (patch == null) continue;
            if (!view.IsCategoryOverridable(c.Id)) throw new ArgumentException($"Cannot override {c.Name} in this view.");
            using var old = view.GetCategoryOverrides(c.Id);
            using var settings = patch(old);
            expected.Add(c.Id.Value, JsonSerializer.Serialize(Settings(settings)));
            view.SetCategoryOverrides(c.Id, settings);
        }
        object Read()
        {
            foreach (var c in categories)
            {
                using var settings = patch == null ? null : view.GetCategoryOverrides(c.Id);
                if ((setVisibility && view.GetCategoryHidden(c.Id) != hidden.GetBoolean()) ||
                    (settings != null && expected[c.Id.Value] != JsonSerializer.Serialize(Settings(settings))))
                    throw new InvalidOperationException($"Revit did not retain the settings for {c.Name}. Check template controls.");
            }
            return new { view_id = view.Id.Value, before, after = categories.Select(c => CategorySettings(view, c)).ToArray() };
        }
        return new(Read, ViewId: view.Id);
    }

    private static object ViewFilters(View view)
    {
        var filters = view.GetOrderedFilters().Select(id =>
        {
            var element = view.Document.GetElement(id);
            using var settings = view.GetFilterOverrides(id);
            return new
            {
                filter_id = id.Value, name = element.Name, kind = element.GetType().Name,
                visible = view.GetFilterVisibility(id), enabled = view.GetIsFilterEnabled(id), overrides = Settings(settings),
                element_count = (element as SelectionFilterElement)?.GetElementIds().Count,
                categories = (element as ParameterFilterElement)?.GetCategories()
                    .Select(c => Category.GetCategory(view.Document, c)?.Name).ToArray()
            };
        }).ToArray();
        return new { status = "success", view_id = view.Id.Value, template_id = IdValue(view.ViewTemplateId), filters };
    }

    private static BimResult EditFilter(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        if (op == "create_selection_filter")
        {
            bool attach = Flag(args, "apply_to_view");
            if (!attach && (args.TryGetProperty("view_id", out _) || args.TryGetProperty("view_name", out _)))
                throw new ArgumentException("Use apply_to_view=true to attach the selection filter.");
            var target = attach ? GraphicsView(ui, args) : null;
            var ids = RequiredTargets(ui, session, args, token);
            var selection = SelectionFilterElement.Create(doc, Nonblank(args, "filter_name"));
            selection.SetElementIds(ids);
            target?.AddFilter(selection.Id);
            object Result()
            {
                if (!selection.GetElementIds().ToHashSet().SetEquals(ids) || target?.GetFilters().Contains(selection.Id) == false)
                    throw new InvalidOperationException("Revit did not retain the selection or attachment.");
                return new { filter_id = selection.Id.Value, name = selection.Name, count = ids.Length, view_id = target?.Id.Value };
            }
            return new(Result, ViewId: target?.Id, ResultIds: [selection.Id]);
        }

        var view = GraphicsView(ui, args);
        var filter = Required<FilterElement>(doc, args, "filter_id");
        var id = filter.Id;
        var patch = GraphicPatch(doc, args);
        bool remove = Flag(args, "remove"), found = view.GetFilters().Contains(id);
        bool visible = args.TryGetProperty("visible", out var show), enabled = args.TryGetProperty("enabled", out var on);
        string? expected = null;
        if (remove)
        {
            if (!found || patch != null || visible || enabled)
                throw new ArgumentException("Use remove=true alone on a filter already assigned to this view.");
            view.RemoveFilter(id);
        }
        else
        {
            if (!found) view.AddFilter(id);
            if (visible) view.SetFilterVisibility(id, show.GetBoolean());
            if (enabled) view.SetIsFilterEnabled(id, on.GetBoolean());
            if (patch != null)
            {
                using var current = view.GetFilterOverrides(id);
                using var updated = patch(current);
                expected = JsonSerializer.Serialize(Settings(updated));
                view.SetFilterOverrides(id, updated);
            }
        }
        object Read()
        {
            if (view.GetFilters().Contains(id) == remove ||
                (visible && view.GetFilterVisibility(id) != show.GetBoolean()) ||
                (enabled && view.GetIsFilterEnabled(id) != on.GetBoolean()) ||
                (expected != null && JsonSerializer.Serialize(Settings(view.GetFilterOverrides(id))) != expected))
                throw new InvalidOperationException("Revit did not retain the filter edit. Check template controls.");
            return ViewFilters(view);
        }
        return new(Read, ViewId: view.Id);
    }
}
