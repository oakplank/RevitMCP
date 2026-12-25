using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object Diagnostics(UIApplication app, JsonElement args)
    {
        var ui = app.ActiveUIDocument;
        var doc = ui?.Document;
        var selected = ui == null ? [] : WorkingView.Selection(ui);
        bool editable = doc is { IsReadOnly: false, IsModifiable: false, IsLinked: false };
        string probe = "not_requested";
        if (Flag(args, "check_write_context"))
        {
            probe = "unavailable";
            if (editable)
            {
                ScriptEdits.CheckWriteContext(doc!);
                probe = "rolled_back";
            }
        }
        return new
        {
            status = "success", process_id = Environment.ProcessId, transport = "named_pipe",
            addin_version = Target.Version,
            project = ProjectInfo(app), active_view = WorkingView.Current(ui) is { } v ? ViewInfo(v) : null,
            documents = app.Application.Documents.Cast<Document>().Where(d => !d.IsLinked).Select(d => new
            {
                document_id = DocumentId(d), name = d.Title, is_family = d.IsFamilyDocument, is_active = d.Equals(doc)
            }).ToArray(),
            selection_count = selected.Length,
            selection = selected.Where(p => p.Detail == null).Select(p => p.Host).Take(Number(args, "selection_limit", 20)).ToArray(),
            linked_or_partial_count = selected.Count(p => p.Detail != null),
            editable, write_probe = probe, workshared = doc?.IsWorkshared,
            warning_count = doc?.GetWarnings().Count
        };
    }

    private static object Statistics(Document doc, JsonElement args, CancellationToken token)
    {
        int top = Number(args, "top_n", 15);
        bool types = Flag(args, "include_detailed_types");
        bool levels = Flag(args, "include_levels", true);
        int elements = 0, records = 0, models = 0, views = 0, templates = 0, sheets = 0, placeholders = 0;
        int revisionSchedules = 0, internalSchedules = 0, rooms = 0, enclosed = 0, levelCount = 0, families = 0, schedules = 0;
        var categories = new Dictionary<(string Name, string Key), int>();
        var graphicalTypes = new Dictionary<long, bool>();
        var byLevel = new Dictionary<long, int>();
        var byType = new Dictionary<long, int>();
        using var collector = new FilteredElementCollector(doc);
        foreach (var e in collector.WhereElementIsNotElementType())
        {
            token.ThrowIfCancellationRequested();
            elements++;
            switch (e)
            {
                case View { IsTemplate: true }: templates++; continue;
                case ViewSheet sheet: sheets++; if (sheet.IsPlaceholder) placeholders++; continue;
                case ViewSchedule schedule:
                    if (schedule.IsInternalKeynoteSchedule) { internalSchedules++; continue; }
                    if (schedule.IsTitleblockRevisionSchedule) revisionSchedules++;
                    schedules++;
                    continue;
                case View: views++; continue;
                case Family: families++; continue;
                case Level level:
                    levelCount++;
                    if (levels) byLevel.TryAdd(level.Id.Value, 0);
                    continue;
                case Room room: rooms++; if (room.Area > 0) enclosed++; break;
            }
            if (e.Category is not { CategoryType: CategoryType.Model } c || e.ViewSpecific) continue;
            records++;
            // Revit assigns Model to materials, internal categories and pipe
            // segments too. Require an instance type, or explicit untyped content.
            long? typeId = IdValue(e.GetTypeId());
            if (e is not (SpatialElement or DirectShape or Part))
            {
                if (typeId is not { } key) continue;
                if (!graphicalTypes.TryGetValue(key, out bool modelType))
                    graphicalTypes[key] = modelType = doc.GetElement(new ElementId(key)) is ElementType and not ViewFamilyType;
                if (!modelType) continue;
            }
            models++;
            var category = (c.Name, c.BuiltInCategory.ToString());
            categories[category] = categories.GetValueOrDefault(category) + 1;
            if (levels)
            {
                var id = IdValue(e.LevelId) ?? -1;
                byLevel[id] = byLevel.GetValueOrDefault(id) + 1;
            }
            if (types && typeId is { } type)
                byType[type] = byType.GetValueOrDefault(type) + 1;
        }
        using var typeCollector = new FilteredElementCollector(doc);
        return new
        {
            status = "success", document_id = DocumentId(doc),
            non_type_elements = elements, model_category_records = records, model_instances = models, element_types = typeCollector.WhereElementIsElementType().GetElementCount(),
            loaded_families = families, views = views + schedules + internalSchedules + sheets,
            other_views = views, view_templates = templates, schedules, revision_schedules = revisionSchedules,
            sheets, placeholder_sheets = placeholders,
            levels = levelCount, rooms, enclosed_rooms = enclosed, warnings = doc.GetWarnings().Count,
            top_categories = categories.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Key).Take(top)
                .Select(p => new { category = p.Key.Name, key = p.Key.Key, count = p.Value }).ToArray(),
            level_distribution = byLevel.OrderBy(p => p.Key).Select(p => new
            {
                level_id = p.Key == -1 ? (long?)null : p.Key, level_name = doc.GetElement(new ElementId(p.Key))?.Name, count = p.Value
            }).ToArray(),
            top_types = byType.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(top).Select(entry =>
            {
                var t = doc.GetElement(new ElementId(entry.Key)) as ElementType;
                return new { type_id = entry.Key, family = t?.FamilyName, type = t == null ? null : TypeName(t), count = entry.Value };
            }).ToArray(),
            basis = "Model instances count typed non-view-specific model elements (excluding view types), spatial elements, parts and direct shapes. Model category records also include definitions such as materials. Views include sheets and schedules. Links are not traversed."
        };
    }

    private static BimResult UpdateProjectInfo(Document doc, JsonElement args)
    {
        if (doc.IsFamilyDocument)
            throw new ArgumentException("Open a project document to update Project Information.");
        var info = doc.ProjectInformation
            ?? throw new InvalidOperationException("Project Information is unavailable in this document.");

        var fields = new (string Key, BuiltInParameter Param, Func<ProjectInfo, string?> Get, Action<ProjectInfo, string> Set)[]
        {
            ("project_name", BuiltInParameter.PROJECT_NAME, p => p.Name, (p, v) => p.Name = v),
            ("project_number", BuiltInParameter.PROJECT_NUMBER, p => p.Number, (p, v) => p.Number = v),
            ("client_name", BuiltInParameter.CLIENT_NAME, p => p.ClientName, (p, v) => p.ClientName = v),
            ("project_address", BuiltInParameter.PROJECT_ADDRESS, p => p.Address, (p, v) => p.Address = v),
            ("project_status", BuiltInParameter.PROJECT_STATUS, p => p.Status, (p, v) => p.Status = v),
            ("issue_date", BuiltInParameter.PROJECT_ISSUE_DATE, p => p.IssueDate, (p, v) => p.IssueDate = v),
            ("author", BuiltInParameter.PROJECT_AUTHOR, p => p.Author, (p, v) => p.Author = v),
            ("building_name", BuiltInParameter.PROJECT_BUILDING_NAME, p => p.BuildingName, (p, v) => p.BuildingName = v),
            ("organization_name", BuiltInParameter.PROJECT_ORGANIZATION_NAME, p => p.OrganizationName, (p, v) => p.OrganizationName = v),
            ("organization_description", BuiltInParameter.PROJECT_ORGANIZATION_DESCRIPTION, p => p.OrganizationDescription, (p, v) => p.OrganizationDescription = v)
        };

        var requested = new List<(string Key, Func<ProjectInfo, string?> Get, string Before, string Target)>();
        int changedCount = 0;
        foreach (var (key, param, get, set) in fields)
        {
            if (!args.TryGetProperty(key, out var raw)) continue;
            string desired = raw.GetString() ?? "";
            string before = get(info) ?? "";
            var parameter = info.get_Parameter(param);
            if (parameter is { IsReadOnly: true })
                throw new InvalidOperationException($"Project Information field '{key}' is read-only.");
            requested.Add((key, get, before, desired));
            if (before != desired)
            {
                set(info, desired);
                changedCount++;
            }
        }
        if (requested.Count == 0)
            throw new ArgumentException("Supply at least one Project Information field to update.");
        doc.Regenerate();

        object Read()
        {
            var updated = new List<object>(requested.Count);
            foreach (var (key, get, before, target) in requested)
            {
                string actual = get(info) ?? "";
                if (actual != target)
                    throw new InvalidOperationException($"Project Information readback mismatch for '{key}'. Rolled back.");
                updated.Add(new { field = key, before, after = actual, changed = before != actual });
            }
            return new
            {
                element_id = info.Id.Value,
                unique_id = info.UniqueId,
                changed_count = changedCount,
                updated_fields = updated.ToArray(),
                project_info = new
                {
                    project_name = info.Name ?? "",
                    project_number = info.Number ?? "",
                    client_name = info.ClientName ?? "",
                    project_address = info.Address ?? "",
                    project_status = info.Status ?? "",
                    issue_date = info.IssueDate ?? "",
                    author = info.Author ?? "",
                    building_name = info.BuildingName ?? "",
                    organization_name = info.OrganizationName ?? "",
                    organization_description = info.OrganizationDescription ?? ""
                }
            };
        }
        return new(Read, [info.Id.Value], ResultIds: [info.Id]);
    }
}
