using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private sealed record OpenProject(string Id, string Path, string? SavedFrom = null);
    private static readonly Dictionary<Document, OpenProject> DocumentIds = [];

    // Revit reuses the Document across Save As. A grant for an existing
    // file must not follow its copy. A first save just names the same project.
    internal static string DocumentId(Document doc)
    {
        if (DocumentIds.Count > 8) ReleaseDocumentId();
        string path = doc.PathName;
        if (DocumentIds.TryGetValue(doc, out var prior))
        {
            if (string.Equals(path, prior.Path, StringComparison.OrdinalIgnoreCase)) return prior.Id;
            if (string.IsNullOrEmpty(prior.Path))
            {
                DocumentIds[doc] = prior with { Path = path };
                return prior.Id;
            }
        }
        string id = $"{Environment.ProcessId}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";
        if (prior != null)
        {
            Snapshots.Release(prior.Id);
            Journal.SavedAs(prior.Id, id);
        }
        DocumentIds[doc] = new(id, path, prior?.Id);
        return id;
    }

    private static void Release(OpenProject project)
    {
        Snapshots.Release(project.Id);
        Journal.Release(project.Id);
    }

    internal static void ReleaseDocumentId(Document? closed = null) =>
        DropClosed(DocumentIds, closed, Release);

    // A closed Document throws even from GetHashCode. Only hash live keys.
    internal static void DropClosed<T>(Dictionary<Document, T> entries, Document? closed, Action<T>? release = null)
    {
        bool Open(Document d) => d.IsValidObject && !ReferenceEquals(d, closed);
        if (entries.Keys.All(Open)) return;
        var all = entries.ToArray();
        entries.Clear();
        foreach (var (doc, value) in all)
            if (Open(doc)) entries.Add(doc, value);
            else release?.Invoke(value);
    }

    internal static string StagingRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RevitMCP", "staging");

    internal static void SweepStaleStaging()
    {
        try
        {
            string root = StagingRoot();
            if (!Directory.Exists(root)) return;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    internal static object Run(UIApplication app, string name, JsonElement args, CancellationToken token, BimSession? state)
    {
        if (name == "get_revit_project_info") return ProjectInfo(app);
        if (name == "get_revit_diagnostics") return Diagnostics(app, args);
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a Revit document first.");
        var doc = ui.Document;
        var session = state ?? throw new InvalidOperationException("Read the current project first.");
        return name switch
        {
            "get_active_view_info" => new { status = "success", view = ViewInfo(WorkingView.Require(ui)) },
            "list_views" => Views(doc, args),
            "list_sheets" => Sheets(doc, args),
            "list_levels" => Levels(doc),
            "get_element_graphics" => Graphics(ui, session, args, token),
            "diagnose_element_graphics" => DiagnoseElementGraphics(ui, session, args, token),
            "list_graphic_patterns" => ListGraphicPatterns(doc, args),
            "map_view_elements" => MapViewElements(ui, session, args, token),
            "inspect_view_visibility" => InspectViewVisibility(ui, session, args, token),
            "get_execution_journal" => GetExecutionJournal(session, args),
            "get_workflow_result" => session.WorkflowResult(args),
            "snapshot_model_state" => SnapshotModelState(session, args, token),
            "diff_model_state" => DiffModelState(session, args, token),
            "list_revisions" => ListRevisions(doc, args),
            "list_detail_types" => ListDetailTypes(doc, args),
            "inspect_family" => InspectFamily(doc, args, token),
            "resolve_family_placement" => ResolveFamilyPlacement(doc, args, token),
            "list_project_parameters" => ListProjectParameters(doc, args),
            "get_project_coordinates" => GetProjectCoordinates(doc, args),
            "get_workset_details" => GetWorksetDetails(ui, args, token),
            "inspect_revit_links" => InspectRevitLinks(doc, args, token),
            "audit_model_health" => AuditModelHealth(doc, args, token),
            "list_element_parameters" => ParameterList(doc, args),
            "list_compatible_types" => ValidTypes(ui, session, args, token),
            "measure_distance" => MeasureDistance(session, args, token),
            "inspect_mep_connections" => InspectConnections(session, args, token),
            "get_geometry_references" => GeometryReferences(doc, args, token),
            "get_element_locations" or "get_element_relationships" or "get_related_element_properties" or
                "get_element_materials" or "check_wall_openings" or "find_intersections" => GeometryPage(ui, session, name, args, token),
            "compare_schedules" => CompareSchedules(app, args, token),
            "audit_schedule_capabilities" => AuditSchedule(ui, args, token),
            "list_view_types" => ViewTypes(doc),
            "list_view_templates" => Views(doc, args, true),
            "get_view_settings" => new { status = "success", view = ViewData(ResolveView(ui, args), includeRange: true) },
            "analyze_view_naming_patterns" or "suggest_view_name_corrections" =>
                ViewNames(doc, args, name == "suggest_view_name_corrections"),
            "list_title_blocks" => TitleBlocks(doc, args),
            "get_sheet_layout" => SheetLayout(Required<ViewSheet>(doc, args, "sheet_id"), args),
            "list_annotation_types" => AnnotationTypes(doc, args),
            "get_view_annotations" => Annotations(ResolveView(ui, args), session, args, token),
            "get_category_graphics" => CategoryGraphics(GraphicsView(ui, args), args),
            "list_filter_parameters" => FilterParameters(doc, args),
            "list_view_filters" => ReadViewFilters(ui, args, token),
            "check_annotation_layout" => CheckLabels(app, ResolveView(ui, args), args, token),
            "analyze_model_statistics" => Statistics(doc, args, token),
            "get_revit_schema_context" or "resolve_revit_targets" => ProjectNames(doc, args, token),
            "list_materials" => MaterialList(doc, args),
            "get_project_context" => ProjectContext(doc, args),
            "get_linked_elements" => LinkedElements(doc, args, token),
            "get_active_selection" => ActiveSelection(ui, session, args, token),
            "filter_elements" => Filter(doc, args, token, session),
            "get_active_view_elements" => ActiveElements(ui, session, args, token),
            "store_elements" => SetPage(session, session.Resolve(ui, args, token), args, "explicit", token, true),
            "list_stored_elements" => session.List(args, token),
            "filter_stored_elements_by_parameter" => Refine(session, args, token),
            "summarize_elements" => Summarize(session, args, token),
            "list_model_warnings" => Warnings(doc, args),
            "get_element_properties" => Elements(doc, session.Resolve(ui, args, token), args, true),
            "list_family_types" => Types(doc, args),
            "list_schedules" => Schedules(doc, args),
            "get_schedule_info" => ScheduleInfo(ResolveSchedule(doc, args)),
            "list_schedule_available_fields" => AvailableFields(ResolveSchedule(doc, args), args),
            "compare_schedule_fields" => CompareFields(ResolveSchedule(doc, args), ScheduleById(doc, args.GetProperty("other_schedule_id")), args),
            "get_schedule_rows" => ScheduleRows(ResolveSchedule(doc, args), args),
            "capture_revit_view" or "export_element_snapshot" => Snapshot(app, session, args, token, name == "export_element_snapshot"),
            _ => throw new ArgumentException($"Unknown Revit tool '{name}'.")
        };
    }

    private static object ProjectInfo(UIApplication app)
    {
        var ui = app.ActiveUIDocument;
        var doc = ui?.Document;
        var view = WorkingView.Current(ui);
        var project = doc is { IsFamilyDocument: false } ? doc.ProjectInformation : null;
        string? id = doc == null ? null : DocumentId(doc);
        return new
        {
            status = "success",
            addin_version = Target.Version,
            revit_version = app.Application.VersionNumber,
            revit_build = app.Application.VersionBuild,
            document_id = id,
            save_as = doc != null && DocumentIds[doc].SavedFrom is { } previous ? new
            {
                from_document_id = previous,
                note = "Save As kept this open model and its commit journal. The old file on disk may lack recent edits. " +
                    "Check this journal and the model before repeating an edit. Earlier approvals, sets, snapshots, previews and session notes expired."
            } : null,
            document_title = doc?.Title,
            file_path = doc?.PathName,
            is_family_document = doc?.IsFamilyDocument,
            is_read_only = doc?.IsReadOnly,
            project_info_element_id = project?.Id.Value,
            project_info_id = project?.UniqueId,
            project_name = project?.Name,
            project_number = project?.Number,
            active_view = view?.Name,
            active_view_id = view?.Id.Value,
            length_unit = doc?.GetUnits().GetFormatOptions(SpecTypeId.Length).GetUnitTypeId().TypeId
        };
    }

    private static object Views(Document doc, JsonElement args, bool templates = false)
    {
        string? kind = Text(args, "view_type"), name = Text(args, "name_contains");
        using var collector = new FilteredElementCollector(doc);
        var views = collector.OfClass(typeof(View)).Cast<View>()
            .Where(v => v.IsTemplate == templates && Contains(v.Name, name)
                && (kind == null || v.ViewType.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(v => v.Id.Value).ToArray();
        if (Text(args, "placement") is not { } placement)
            return Page(args, "views", views, ViewInfo);

        // Page actual placements. A legend can occur on hundreds of sheets and a
        // schedule can have several segments on one. A single sheet number loses both.
        using var ports = new FilteredElementCollector(doc);
        var viewports = ports.OfClass(typeof(Viewport)).Cast<Viewport>();
        if (placement == "unplaced")
        {
            var placed = viewports.Select(p => p.ViewId.Value).ToHashSet();
            return Page(args, "views", views.Where(v => IsGraphicalView(v) && !placed.Contains(v.Id.Value)).ToArray(), ViewInfo);
        }

        using var schedules = new FilteredElementCollector(doc);
        var byView = viewports.Select(p => (View: p.ViewId.Value, Item: (Element)p))
            .Concat(schedules.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                .Where(s => !s.IsTitleblockRevisionSchedule).Select(s => (View: s.ScheduleId.Value, Item: (Element)s)))
            .OrderBy(p => p.Item.Id.Value).ToLookup(p => p.View, p => p.Item);
        var rows = views.SelectMany(v => byView[v.Id.Value], (view, item) => (view, item)).ToArray();
        return Page(args, "views", rows, p =>
        {
            var row = ViewInfo(p.view);
            var sheetId = p.item is Viewport port ? port.SheetId : p.item.OwnerViewId;
            row["sheet_id"] = sheetId.Value;
            if (doc.GetElement(sheetId) is ViewSheet sheet)
            {
                row["sheet_number"] = sheet.SheetNumber;
                AddSheetCollection(row, sheet);
            }
            row["placement_id"] = p.item.Id.Value;
            if (p.item is ScheduleSheetInstance s) row["segment_index"] = s.SegmentIndex;
            return row;
        });
    }

    // A scale of 1 is valid for a drafting view. On a schedule or
    // perspective it does not describe a ratio between paper and model.
    private static int? DrawingScale(View? view) => view switch
    {
        null or View3D { IsPerspective: true } => null,
        { ViewType: ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.EngineeringPlan or ViewType.AreaPlan
            or ViewType.DraftingView or ViewType.Section or ViewType.Elevation or ViewType.Detail
            or ViewType.Legend or ViewType.ThreeD } when view.Scale > 0 => view.Scale,
        _ => null
    };

    private static Dictionary<string, object?> ViewInfo(View v)
    {
        var row = new Dictionary<string, object?>
        {
            ["id"] = v.Id.Value,
            ["name"] = v.Name,
            ["view_type"] = v.ViewType.ToString(),
            ["scale"] = DrawingScale(v),
            ["level_id"] = v.GenLevel?.Id.Value,
            ["template_id"] = IdValue(v.ViewTemplateId),
            ["sheet_number"] = (v as ViewSheet)?.SheetNumber
        };
        AddPlanFamily(row, v);
        if (v is ViewSheet sheet) AddSheetCollection(row, sheet);
        return row;
    }

    // Revit allows the same sheet number in different collections. A parameter
    // lookup by display name can return the view's collection instead of the sheet's.
    private static object? SheetCollectionInfo(ViewSheet sheet) => IdValue(sheet.SheetCollectionId) is { } id
        ? new { id, name = sheet.Document.GetElement(sheet.SheetCollectionId)?.Name } : null;

    private static void AddSheetCollection(Dictionary<string, object?> row, ViewSheet sheet)
    {
        row["sheet_collection"] = SheetCollectionInfo(sheet);
    }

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
    internal static Dictionary<string, object?> Page<T>(JsonElement args, string key, IReadOnlyList<T> items,
        Func<T, object> describe, int defaultLimit = 100) =>
        Page(args, key, items.Count, i => describe(items[i]), defaultLimit, "limit");

    private static Dictionary<string, object?> Page(JsonElement args, string key, int total,
        Func<int, object> describe, int defaultLimit, string limitName)
    {
        int offset = Number(args, "offset", 0);
        int limit = Number(args, limitName, defaultLimit);
        var rows = Enumerable.Range(offset, Math.Clamp(total - offset, 0, limit)).Select(describe).ToArray();
        return PageRows(key, rows, total, offset, limit, rows.Length);
    }

    // The cursor advances by input rows, even when clear sources are omitted.
    private static Dictionary<string, object?> PageRows(string key, object rows, int total, int offset, int limit, int sourceCount)
    {
        int next = offset + sourceCount;
        var page = new Dictionary<string, object?>
        {
            ["status"] = "success", [key] = rows, ["count"] = sourceCount, ["total"] = total,
            ["has_more"] = next < total, ["next_offset"] = next < total && limit > 0 ? next : null
        };
        if (limit == 0) page["count_only"] = true;
        return page;
    }

    private static long? IdValue(ElementId? id) => id == ElementId.InvalidElementId ? null : id?.Value;
    private static bool Contains(string? value, string? part) =>
        part == null || value?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
    private static string? Text(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.GetString()?.Trim() : null;
    private static int Number(JsonElement args, string key, int fallback) =>
        args.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;
    // Unlike ordinary edit targets a phase may be numbered zero.
    private static long ParsePhaseId(JsonElement value) =>
        long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id >= 0
            ? id : throw new ArgumentException("Use a nonnegative phase ID from this document.");
    internal static long ParseId(JsonElement value) =>
        long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new ArgumentException("Supply positive Revit element IDs.");
    internal static long[] Ids(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value) ? value.EnumerateArray().Select(ParseId).ToArray() : [];
    private static string[] Names(JsonElement args, string key) =>
        args.TryGetProperty(key, out var value)
            ? value.EnumerateArray().Select(item => item.GetString()!.Trim()).Distinct().ToArray() : [];
}
