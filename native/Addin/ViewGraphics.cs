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
                throw new InvalidOperationException("Element visibility no longer matches this step. In a workflow set it once per element.");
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
        Category[] categories;
        if (Text(args, "parent_category_name") is { } parentName)
        {
            if (args.TryGetProperty("category_names", out _))
                throw new ArgumentException("Use parent_category_name alone to list its subcategories.");
            var parent = Category.GetCategory(view.Document, CategoryId(view.Document, parentName));
            var sub = parent.SubCategories?.Cast<Category>() ?? [];
            categories = sub.Where(c => Contains(c.Name, Text(args, "name_contains"))).OrderBy(c => c.Name).ToArray();
        }
        else categories = Categories(view, args);
        var response = Page(args, "categories", categories, c => CategorySettings(view, c));
        response["view_id"] = view.Id.Value;
        response["template_id"] = IdValue(view.ViewTemplateId);
        return response;
    }

    private static void CheckTemplate(View view, BuiltInParameter setting)
    {
        if (!TemplateControlled(view, setting)) return;
        var template = view.Document.GetElement(view.ViewTemplateId);
        throw new InvalidOperationException($"View template '{template.Name}' controls {setting} in '{view.Name}'. No template settings were changed.");
    }

    private static BimResult CategoryOverride(View view, JsonElement args, WorkflowGraphics? graphics, bool subcategories = false)
    {
        var patch = GraphicPatch(view, args, graphics, "category");
        bool setVisibility = args.TryGetProperty("hidden", out var hidden);
        if (patch == null && !setVisibility) throw new ArgumentException("Set visibility or one or more override fields.");
        var categories = subcategories ? TargetSubcategories(view.Document, args) : Categories(view, args);
        foreach (var setting in categories.Select(c => c.CategoryType == CategoryType.Annotation
            ? BuiltInParameter.VIS_GRAPHICS_ANNOTATION : BuiltInParameter.VIS_GRAPHICS_MODEL).Distinct())
            CheckTemplate(view, setting);
        var before = categories.Select(c => CategorySettings(view, c)).ToArray();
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
            using var settings = patch.Apply(old, c.Id);
            view.SetCategoryOverrides(c.Id, settings);
        }
        object Read()
        {
            foreach (var c in categories)
            {
                using var settings = patch == null ? null : view.GetCategoryOverrides(c.Id);
                if (setVisibility && view.GetCategoryHidden(c.Id) != hidden.GetBoolean())
                    throw new InvalidOperationException($"Visibility for {c.Name} no longer matches this step. In a workflow set hidden once per category.");
                if (settings != null) patch!.Verify(settings, c.Id, c.Name);
            }
            return new { view_id = view.Id.Value, before, after = categories.Select(c => CategorySettings(view, c)).ToArray() };
        }
        return new(Read, ViewId: view.Id, ResultIds: subcategories ? categories.Select(c => c.Id).ToArray() : null);
    }

    private static Dictionary<string, object?> ViewFilters(View view, JsonElement args = default, ElementId? edited = null)
    {
        string? part = args.ValueKind == JsonValueKind.Object ? Text(args, "name_contains") : null;
        var ids = view.GetOrderedFilters().Where(id => part == null || Contains(view.Document.GetElement(id)?.Name, part)).ToArray();
        object Row(ElementId id)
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
        }
        if (args.ValueKind == JsonValueKind.Undefined)
            return new()
            {
                ["status"] = "success", ["view_id"] = view.Id.Value, ["template_id"] = IdValue(view.ViewTemplateId),
                ["affected_filter_id"] = edited?.Value, ["filters"] = ids.Select(Row).ToArray()
            };
        var page = Page(args, "filters", ids, Row, Math.Max(1, ids.Length));
        page["view_id"] = view.Id.Value;
        page["template_id"] = IdValue(view.ViewTemplateId);
        return page;
    }

    private static BimResult EditFilter(UIDocument ui, BimSession session, string op, JsonElement args, CancellationToken token, WorkflowGraphics? graphics)
    {
        var doc = ui.Document;
        string? scopeBlock = null;
        if (op == "create_selection_filter")
        {
            bool attach = Flag(args, "apply_to_view");
            if (!attach && (args.TryGetProperty("view_id", out _) || args.TryGetProperty("view_name", out _)))
                throw new ArgumentException("Use apply_to_view=true to attach the selection filter.");
            if (!attach && Flag(args, "allow_empty_view"))
                throw new ArgumentException("allow_empty_view requires apply_to_view=true.");
            var target = attach ? GraphicsView(ui, args) : null;
            if (target != null) CheckTemplate(target, BuiltInParameter.VIS_GRAPHICS_FILTERS);
            var ids = RequiredTargets(ui, session, args, token);
            var selection = SelectionFilterElement.Create(doc, Nonblank(args, "filter_name"));
            selection.SetElementIds(ids);
            target?.AddFilter(selection.Id);
            object Result()
            {
                if (!selection.GetElementIds().ToHashSet().SetEquals(ids) || target?.GetFilters().Contains(selection.Id) == false)
                    throw new InvalidOperationException("Revit did not retain the selection or attachment.");
                var report = target == null
                    ? new Dictionary<string, object?> { ["count"] = ids.Length, ["view_id"] = null }
                    : GraphicsScope(doc, target, ids, isolate: false);
                if (target != null && target.GetFilterVisibility(selection.Id) && target.GetIsFilterEnabled(selection.Id))
                    scopeBlock = RequireGraphicTargets(args, report, target);
                report["filter_id"] = selection.Id.Value;
                report["name"] = selection.Name;
                return report;
            }
            return new(Result, ViewId: target?.Id, ResultIds: [selection.Id], CheckScope: () => scopeBlock);
        }

        var view = GraphicsView(ui, args);
        CheckTemplate(view, BuiltInParameter.VIS_GRAPHICS_FILTERS);
        var filter = Required<FilterElement>(doc, args, "filter_id");
        var id = filter.Id;
        var patch = GraphicPatch(view, args, graphics, "filter");
        bool remove = Flag(args, "remove"), found = view.GetFilters().Contains(id);
        bool visible = args.TryGetProperty("visible", out var show), enabled = args.TryGetProperty("enabled", out var on);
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
                using var updated = patch.Apply(current, id);
                view.SetFilterOverrides(id, updated);
            }
        }
        object Read()
        {
            if (view.GetFilters().Contains(id) == remove ||
                (visible && view.GetFilterVisibility(id) != show.GetBoolean()) ||
                (enabled && view.GetIsFilterEnabled(id) != on.GetBoolean()))
                throw new InvalidOperationException("The filter no longer matches this step. Check template controls. In a workflow set visible, enabled or remove once per filter.");
            if (patch != null)
            {
                using var actual = view.GetFilterOverrides(id);
                patch.Verify(actual, id, filter.Name);
            }
            var report = ViewFilters(view, edited: id);
            if (!remove && filter is SelectionFilterElement selected && view.GetFilterVisibility(id) && view.GetIsFilterEnabled(id) &&
                (!found || visible || enabled || patch is { Empty: false }))
            {
                var scope = GraphicsScope(doc, view, selected.GetElementIds().ToArray(), isolate: false);
                scopeBlock = RequireGraphicTargets(args, scope, view);
                foreach (var item in scope) report[item.Key] = item.Value;
            }
            return report;
        }
        return new(Read, ViewId: view.Id, CheckScope: () => scopeBlock);
    }
}
