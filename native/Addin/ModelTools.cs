using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Revit's document hash is stable across wrappers for this open document.
    internal static string DocumentId(Document doc) => $"{Environment.ProcessId}-{doc.GetHashCode()}";

    internal static object Run(UIApplication app, string name, JsonElement args, CancellationToken token)
    {
        if (name == "get_revit_project_info") return ProjectInfo(app);
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a Revit document first.");
        var doc = ui.Document;
        return name switch
        {
            "get_active_view_info" => new { status = "success", view = ViewInfo(WorkingView.Require(ui)) },
            "list_views" => Views(doc, args),
            "list_sheets" => Sheets(doc, args),
            "list_levels" => Levels(doc),
            "get_active_selection" => Elements(doc, ui.Selection.GetElementIds().OrderBy(id => id.Value).ToArray(), args),
            "filter_elements" => Filter(doc, args, token),
            "summarize_elements" => Summarize(doc, args, token),
            "list_model_warnings" => Warnings(doc, args),
            "get_element_properties" => Elements(doc, Ids(args, "element_ids").Select(id => new ElementId(id)).ToArray(), args, true),
            "list_family_types" => Types(doc, args),
            "list_schedules" => Schedules(doc, args),
            "get_schedule_info" => ScheduleInfo(ResolveSchedule(doc, args)),
            "list_schedule_available_fields" => AvailableFields(ResolveSchedule(doc, args), args),
            "compare_schedule_fields" => CompareFields(ResolveSchedule(doc, args), ScheduleById(doc, args.GetProperty("other_schedule_id")), args),
            "get_schedule_rows" => ScheduleRows(ResolveSchedule(doc, args), args),
            "capture_revit_view" => new
            {
                status = "success",
                captures = Capture(app, Text(args, "capture") ?? "active", Ids(args, "focus_ids"), Number(args, "pixel_size", 1200))
            },
            _ => throw new ArgumentException($"Unknown Revit tool '{name}'.")
        };
    }

    private static object ProjectInfo(UIApplication app)
    {
        var ui = app.ActiveUIDocument;
        var doc = ui?.Document;
        var view = WorkingView.Current(ui);
        var project = doc is { IsFamilyDocument: false } ? doc.ProjectInformation : null;
        return new
        {
            status = "success",
            revit_version = app.Application.VersionNumber,
            revit_build = app.Application.VersionBuild,
            document_id = doc == null ? null : DocumentId(doc),
            document_title = doc?.Title,
            file_path = doc?.PathName,
            is_family_document = doc?.IsFamilyDocument,
            is_read_only = doc?.IsReadOnly,
            project_name = project?.Name,
            project_number = project?.Number,
            active_view = view?.Name,
            active_view_id = view?.Id.Value,
            length_unit = doc?.GetUnits().GetFormatOptions(SpecTypeId.Length).GetUnitTypeId().TypeId
        };
    }

    private static object Views(Document doc, JsonElement args)
    {
        string? kind = Text(args, "view_type"), name = Text(args, "name_contains");
        using var collector = new FilteredElementCollector(doc);
        var views = collector.OfClass(typeof(View)).Cast<View>()
            .Where(v => !v.IsTemplate && Contains(v.Name, name)
                && (kind == null || v.ViewType.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(v => v.Id.Value).ToArray();
        return Page(args, "views", views, ViewInfo);
    }

    private static object ViewInfo(View v) => new
    {
        id = v.Id.Value,
        name = v.Name,
        view_type = v.ViewType.ToString(),
        scale = v.Scale,
        level_id = v.GenLevel?.Id.Value,
        template_id = IdValue(v.ViewTemplateId),
        sheet_number = (v as ViewSheet)?.SheetNumber
    };

    private static object Levels(Document doc)
    {
        using var collector = new FilteredElementCollector(doc);
        var levels = collector.OfClass(typeof(Level)).Cast<Level>().OrderBy(level => level.ProjectElevation)
            .Select(level => new
            {
                id = level.Id.Value, name = level.Name,
                elevation_ft = level.Elevation, project_elevation_ft = level.ProjectElevation
            }).ToArray();
        return new { status = "success", levels };
    }

    // Only materialize the requested rows. In particular, filtering must not read
    // thousands of parameter sets when the caller needs the first 20 elements.
    private static Dictionary<string, object?> Page<T>(JsonElement args, string key, IReadOnlyList<T> items,
        Func<T, object> describe, int defaultLimit = 100) =>
        Page(args, key, items.Count, i => describe(items[i]), defaultLimit, "limit");

    private static Dictionary<string, object?> Page(JsonElement args, string key, int total,
        Func<int, object> describe, int defaultLimit, string limitName)
    {
        int offset = Number(args, "offset", 0);
        int limit = Number(args, limitName, defaultLimit);
        var rows = Enumerable.Range(offset, Math.Clamp(total - offset, 0, limit)).Select(describe).ToArray();
        int next = offset + rows.Length;
        return new()
        {
            ["status"] = "success", [key] = rows, ["count"] = rows.Length, ["total"] = total,
            ["has_more"] = next < total, ["next_offset"] = next < total ? next : null
        };
    }

    private static long? IdValue(ElementId? id) => id == ElementId.InvalidElementId ? null : id?.Value;
    private static bool Contains(string? value, string? part) =>
        part == null || value?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
    private static string? Text(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.GetString()?.Trim() : null;
    private static int Number(JsonElement args, string key, int fallback) =>
        args.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;
    private static long ParseId(JsonElement value) =>
        long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new ArgumentException("Supply positive Revit element IDs.");
    private static long[] Ids(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.EnumerateArray().Select(ParseId).ToArray() : [];
    private static string[] Names(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value)
            ? value.EnumerateArray().Select(item => item.GetString()!.Trim()).Distinct().ToArray() : [];
}
