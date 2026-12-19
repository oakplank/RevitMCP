using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// An operation edits inside the transaction. Readback runs after the inner
// commit so Revit has updated joins, parameters, viewports and schedules.
internal sealed record BimResult(Func<object> Read, long[]? Focus = null, ElementId? ViewId = null,
    ICollection<ElementId>? AllowedDeletes = null, Func<long[], string?>? CheckDeleted = null,
    ElementId[]? ResultIds = null, bool ForceChanged = false,
    Func<Document, long[], long[]>? FilterRegeneratedDeletes = null);

// Pre-transaction preparation for operations that touch family documents or
// external files. Freezes exact staged artifact bytes across preview -> commit
// and guarantees cleanup on rollback, cancellation, expiry or disconnect.
internal sealed class PreparedBimEdit : IDisposable
{
    internal string? TempDirectory { get; init; }
    internal string? TempFilePath { get; init; }
    internal string? ArtifactSha256 { get; init; }
    internal object? ReviewInfo { get; init; }
    internal Action? BeforeCommitAssimilate { get; init; }
    internal object? State { get; init; }
    private bool disposed;

    internal static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal void VerifyArtifact()
    {
        if (TempFilePath == null || ArtifactSha256 == null) return;
        if (!File.Exists(TempFilePath))
            throw new InvalidOperationException("Staged preview artifact is no longer available. Preview again.");
        if (!ComputeSha256(TempFilePath).Equals(ArtifactSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Staged preview artifact changed before commit. Preview again.");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (TempDirectory != null)
        {
            try { if (Directory.Exists(TempDirectory)) Directory.Delete(TempDirectory, recursive: true); }
            catch { }
        }
        else if (TempFilePath != null)
        {
            try { if (File.Exists(TempFilePath)) File.Delete(TempFilePath); }
            catch { }
        }
    }
}

internal sealed partial class BimSession
{
    private sealed record Preview(string Token, Request Request, long View, long[] Selection, long Revision,
        long Started, ScriptEdits Edits, long[] GeometryIds, string Details, PreparedBimEdit? Prepared);

    private Preview? preview;
    internal bool ReadProject { get; set; }

    internal void Revoke()
    {
        var prior = preview;
        preview = null;
        prior?.Prepared?.Dispose();
    }

    public void Dispose() => Revoke();

    private static long[] GeneratedGeometry(Document doc, ScriptEdits edits, long[] extra)
    {
        if (extra.Length == 0) return [];
        var families = edits.Changed.Concat(edits.Deleted).Select(id => doc.GetElement(new ElementId(id)))
            .OfType<FamilyInstance>().Select(f => f.Symbol.Family.Id).ToHashSet();
        if (families.Count == 0) return [];
        using var collector = new FilteredElementCollector(doc);
        var types = collector.OfClass(typeof(FamilySymbol)).ToElementIds().ToHashSet();
        return extra.Where(id => doc.GetElement(new ElementId(id)) is FamilySymbol s &&
            !types.Contains(s.Id) && families.Contains(s.Family.Id) && !s.Family.GetFamilySymbolIds().Contains(s.Id)).ToArray();
    }

    internal object Execute(UIApplication app, Request request, Func<long> revision, CancellationToken token)
    {
        var ui = app.ActiveUIDocument;
        var doc = Document;
        var view = WorkingView.Require(ui);
        var args = request.Arguments;
        string documentId = ModelTools.DocumentId(doc);
        if (!args.GetProperty("document_id").ValueEquals(documentId))
            throw new InvalidOperationException("Wrong document_id. Read the current project before requesting an edit.");
        var automatic = request.Name == BimCatalog.AutomaticCommit.Name;
        var action = automatic ? BimAction.Commit : BimCatalog.Entries[request.Name].Action;
        if (action == BimAction.Ui) return ModelTools.UiAction(ui, this, request, token);
        if (doc.IsReadOnly || doc.IsModifiable || doc.IsLinked)
            throw new InvalidOperationException("A writable top-level document with no open transaction is required.");

        bool commit = action == BimAction.Commit;
        var priorPreview = preview;
        preview = null; // One use, including a failed attempt or a cancelled review.
        Preview? saved = null;
        PreparedBimEdit? prepared = null;
        bool transferPrepared = false;
        if (commit)
        {
            saved = priorPreview;
            prepared = saved?.Prepared;
        }
        else
        {
            priorPreview?.Prepared?.Dispose();
        }
        try
        {
            long[] Selection() => ui.Selection.GetElementIds().Select(i => i.Value).Order().ToArray();
            var selected = Selection();
            long viewId = view.Id.Value;
            bool Stale(Preview p) => !doc.IsValidObject || !doc.Equals(app.ActiveUIDocument?.Document) ||
                p.View != WorkingView.Current(app.ActiveUIDocument)?.Id.Value || !p.Selection.SequenceEqual(Selection()) ||
                p.Revision != revision() || Environment.TickCount64 - p.Started >= 300_000;
            if (commit)
            {
                if (saved == null || !args.GetProperty("preview_token").ValueEquals(saved.Token) || Stale(saved))
                    throw new InvalidOperationException("Missing, stale or mismatched BIM preview. Preview again in this document and view.");
                if (automatic && !args.GetProperty("auto_document_id").ValueEquals(documentId))
                    throw new InvalidOperationException("This connection is bound to a different document.");
                request = saved.Request;
                args = request.Arguments;
            }
            string capture = args.TryGetProperty("capture", out var image) ? image.GetString()! : "none";
            int pixels = args.TryGetProperty("pixel_size", out var size) ? size.GetInt32() : 1200;
            if (saved != null && !automatic)
            {
                ScriptReview.Ask(app.MainWindowHandle, string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName,
                    view.Name, saved.Details, saved.Edits.Summary, capture, token, bim: true);
                if (Stale(saved)) throw new InvalidOperationException("Preview expired or the project changed during review.");
            }
            token.ThrowIfCancellationRequested();

            // Pre-transaction preparation (when doc.IsModifiable == false):
            // on preview, stage family/external artifacts cleanly; on commit,
            // verify the exact frozen bytes approved during preview.
            if (!commit)
                prepared = ModelTools.PrepareEdit(ui, this, request, token);
            else
                prepared?.VerifyArtifact();
            token.ThrowIfCancellationRequested();

            var captureId = args.TryGetProperty("capture_view_id", out var specific)
                ? new ElementId(ModelTools.ParseId(specific)) : null;
            var compareId = captureId ?? view.Id;
            var area = args.TryGetProperty("capture_placement_id", out var placement)
                ? ModelTools.SheetFocus.Create(doc, compareId, [ModelTools.ParseId(placement)]) : null;
            byte[] Take(string role) => area == null ? ModelTools.ViewPng(doc, compareId, role, pixels)
                : area.Render((ViewSheet)doc.GetElement(compareId), role, pixels);
            var before = capture == "compare" ? Take("before") : null;
            var warningsBefore = ModelTools.CaptureWarnings(doc);
            var label = $"RevitMCP {request.Name.Replace('_', ' ')}";
            using var group = new TransactionGroup(doc, label);
            ScriptEdits.Expect(group.Start(), TransactionStatus.Started);
            try
            {
                var edits = new ScriptEdits();
                BimResult outcome = null!;
                edits.Apply(app, doc, label, () => outcome = ModelTools.Apply(ui, this, request, token, prepared), token);
                var extra = edits.Deleted.Except(outcome.AllowedDeletes?.Select(id => id.Value) ?? []).ToArray();
                var block = outcome.CheckDeleted?.Invoke(edits.Deleted);
                if (commit && block != null) throw new InvalidOperationException(block);
                saved?.Edits.Verify(edits);
                token.ThrowIfCancellationRequested();
                var result = JsonSerializer.SerializeToElement(outcome.Read());
                var warningsAfter = ModelTools.CaptureWarnings(doc);
                var warningDelta = CommitJournal.ComputeWarningDelta(warningsBefore, warningsAfter);
                object[] captures;
                object? comparison = null;
                if (before != null)
                {
                    var after = Take("after");
                    comparison = ModelTools.CompareViews(compareId, before, after);
                    captures = [ModelTools.PngContent("before", before), ModelTools.PngContent("after", after)];
                }
                else captures = capture == "target"
                    ? ModelTools.CaptureTarget(doc, captureId ?? outcome.ViewId ?? view.Id, pixels)
                    : ModelTools.Capture(app, capture, outcome.Focus?.Take(500).ToArray() ?? [], pixels);
                token.ThrowIfCancellationRequested();
                if (!doc.IsValidObject || !doc.Equals(app.ActiveUIDocument?.Document) ||
                    viewId != WorkingView.Current(app.ActiveUIDocument)?.Id.Value ||
                    !selected.Except(edits.Deleted).SequenceEqual(Selection().Except(edits.Deleted)))
                    throw new InvalidOperationException("The model, selection or view changed during the operation.");
                // A type change can discard a private per-instance geometry symbol.
                // Only inspect such IDs after rollback, when their owners exist again.
                if (!commit) ScriptEdits.Expect(group.RollBack(), TransactionStatus.RolledBack);
                var geometryIds = saved?.GeometryIds ??
                    GeneratedGeometry(doc, edits, extra)
                        .Concat(outcome.FilterRegeneratedDeletes?.Invoke(doc, extra) ?? [])
                        .Distinct().ToArray();
                if (extra.Except(geometryIds).Any())
                {
                    string DescribeDeleted(long id)
                    {
                        var e = doc.GetElement(new ElementId(id));
                        return e == null ? id.ToString() : $"{id} ({e.GetType().Name}, cat={e.Category?.Name ?? "none"}, owner={e.OwnerViewId.Value})";
                    }
                    throw new InvalidOperationException($"Unexpected deletion of {string.Join(", ", extra.Except(geometryIds).Take(10).Select(DescribeDeleted))}. Rolled back.");
                }
                bool changed = outcome.ForceChanged || edits.Created.Length + edits.Changed.Length + edits.Deleted.Length != 0;
                string? next = commit || !changed || block != null ? null : NewToken();
                var reply = new
                {
                    status = "success", operation = request.Name, document_id = documentId, view_id = viewId,
                    transaction = commit ? "Committed" : "RolledBack",
                    approval = !commit ? "typed_preview" : automatic ? "document" : "once",
                    changed, commit_blocked = block, preview_token = next, expires_in_seconds = next == null ? (int?)null : 300,
                    created_count = edits.Created.Length, created_ids = edits.Created.Take(500),
                    changed_count = edits.Changed.Length, changed_ids = edits.Changed.Take(500),
                    deleted_count = edits.Deleted.Length, deleted_ids = edits.Deleted.Take(500),
                    regenerated_geometry_ids = geometryIds.Take(500),
                    warnings_before = warningsBefore.Length, warnings_after = warningsAfter.Length,
                    new_warnings_count = warningDelta.Added.Length,
                    new_warnings = warningDelta.Added.Take(20).Select(w => new { severity = w.Severity, description = w.Description, element_ids = w.ElementIds }),
                    result, comparison, captures
                };
                // A response too large for the pipe must not leave an unreported commit.
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                if (bytes.Length > Protocol.ReplyLimit)
                    throw new ArgumentException("Response exceeds 24 MiB. Request fewer elements or smaller images.");
                token.ThrowIfCancellationRequested();
                if (commit)
                {
                    prepared?.BeforeCommitAssimilate?.Invoke();
                    ScriptEdits.Expect(group.Assimilate(), TransactionStatus.Committed);
                    ModelTools.RecordCommit(doc, request.Name, saved?.Token, revision(), edits.Created, edits.Changed, edits.Deleted,
                        warningsBefore, warningsAfter);
                }
                else
                {
                    if (next != null)
                    {
                        var details = JsonSerializer.Serialize(new
                        {
                            operation = request.Name, input = args, review = prepared?.ReviewInfo,
                            measured = result, modified = edits.Changed.Take(500), deleted = edits.Deleted.Take(500)
                        }, new JsonSerializerOptions { WriteIndented = true });
                        preview = new(next, request, viewId, selected, revision(), Environment.TickCount64, edits, geometryIds, details, prepared);
                        transferPrepared = true;
                    }
                }
                return bytes;
            }
            finally
            {
                if (group.GetStatus() == TransactionStatus.Started)
                    ScriptEdits.Expect(group.RollBack(), TransactionStatus.RolledBack);
                if (group.GetStatus() == TransactionStatus.RolledBack)
                    WorkingView.RestoreSelection(ui, selected);
            }
        }
        finally
        {
            if (!transferPrepared) prepared?.Dispose();
        }
    }
}

internal static partial class ModelTools
{
    internal static PreparedBimEdit? PrepareEdit(UIDocument ui, BimSession session, Request request, CancellationToken token)
    {
        var args = request.Arguments;
        var doc = session.Document;
        return request.Name switch
        {
            "load_family" => PrepareLoadFamily(doc, args),
            "create_project_parameter" => PrepareCreateProjectParameter(doc, args),
            "edit_tag_family" => PrepareEditTagFamily(doc, args, token),
            _ => null
        };
    }

    internal static BimResult Apply(UIDocument ui, BimSession session, Request request, CancellationToken token, PreparedBimEdit? prepared = null)
    {
        var args = request.Arguments;
        var doc = session.Document;
        return request.Name switch
        {
            "override_element_graphics" => Override(ui, session, args, token),
            "isolate_elements_in_view" or "clear_temporary_isolate" =>
                Isolate(ui, session, args, request.Name == "clear_temporary_isolate", token),
            "update_element_parameters" => UpdateParameters(ui, session, args, token),
            "sync_element_parameter_values" => SyncParameters(ui, session, args, token),
            "duplicate_element_type" or "rename_element_type" or "change_element_type" =>
                EditType(ui, session, request.Name, args, token),
            "move_elements" or "copy_elements" or "rotate_elements" or "orient_family_instances" or "set_element_pinned" =>
                TransformTargets(ui, session, request.Name, args, token),
            "delete_elements" => Delete(doc, RequiredTargets(ui, session, args, token, 500), args, token),
            "create_schedule" or "update_schedule" or "duplicate_schedule" => EditSchedule(doc, request.Name, args),
            "split_schedule" => SplitSchedule(doc, args),
            "delete_schedule" => Delete(doc, [EditableSchedule(doc, args).Id], args, token, schedule: true),
            "create_view" or "duplicate_view" or "update_view" or "create_view_template" => EditView(ui, request.Name, args),
            "fit_view_crop" => FitViewCrop(ui, session, args, token),
            "create_sheet" or "update_sheet" or "place_view_on_sheet" or "move_viewport" => EditSheet(ui, request.Name, args, token),
            "tag_elements_by_id" or "tag_all_in_view" or "tag_rooms" => TagView(ui, session, request.Name, args, token),
            "create_dimension" or "create_text_note" or "draw_detail_lines" or "update_annotation" =>
                Annotate(ui, request.Name, args, token),
            "set_element_visibility" => Visibility(ui, session, args, token),
            "set_category_graphics" => CategoryOverride(GraphicsView(ui, args), args),
            "set_subcategory_graphics" => SubcategoryOverride(GraphicsView(ui, args), args),
            "create_selection_filter" or "set_view_filter" => EditFilter(ui, session, request.Name, args, token),
            "create_revision" or "set_sheet_revisions" => EditRevisions(doc, request.Name, args),
            "remove_view_from_sheet" or "align_viewports" => EditSheetComposition(ui, request.Name, args, token),
            "create_revision_cloud" or "create_filled_region" or "place_detail_components" or "create_spot_dimension" =>
                EditDetailAnnotation(ui, request.Name, args, token),
            "load_family" => LoadFamilyEdit(doc, args, prepared),
            "create_project_parameter" => CreateProjectParameter(doc, args, prepared),
            "edit_tag_family" => EditTagFamily(doc, args, prepared, token),
            "create_workset" => CreateWorksetEdit(doc, args),
            "set_element_workset" => SetElementWorksetEdit(ui, session, args, token),
            "set_element_phase" => SetElementPhaseEdit(ui, session, args, token),
            "update_project_info" => UpdateProjectInfo(doc, args),
            BimCatalog.Workflow => ApplySteps(ui, session, args, token),
            "repair_wall_opening" => RepairOpening(session.Document, args),
#if !REVIT2025
            "set_wall_attachment" => AttachWalls(doc, args, token),
#endif
            "create_level" or "create_grids" or "create_walls" or "create_columns" or "create_beams" or
                "place_family_instances" or "create_rooms" or "create_floor" or "create_ceiling" or "create_roof" =>
                CreateModel(doc, request.Name, args, token),
            "create_material" or "update_material" => EditMaterial(doc, args, request.Name == "create_material"),
            "set_layer_materials" => EditLayers(doc, args),
            "paint_faces" or "remove_face_paint" => PaintFaces(doc, args, request.Name == "paint_faces", token),
            _ => throw new ArgumentException("Unknown fixed BIM edit.")
        };
    }

    internal static object UiAction(UIDocument ui, BimSession session, Request request, CancellationToken token)
    {
        var args = request.Arguments;
        if (request.Name == "select_elements_by_id")
        {
            var ids = RequiredTargets(ui, session, args, token);
            if (Flag(args, "focus"))
            {
                var view = WorkingView.Require(ui);
                var window = ui.GetOpenUIViews().SingleOrDefault(w => w.ViewId == view.Id)
                    ?? throw new InvalidOperationException("Open a drawing to focus the selection.");
                var points = Bounds(session.Document, ids.Select(i => i.Value).ToArray());
                window.ZoomAndCenterRectangle(new XYZ(points.Min(p => p.X) - 2, points.Min(p => p.Y) - 2, points.Min(p => p.Z) - 2),
                    new XYZ(points.Max(p => p.X) + 2, points.Max(p => p.Y) + 2, points.Max(p => p.Z) + 2));
            }
            ui.Selection.SetElementIds(ids);
            return new { status = "success", count = ids.Length, element_ids = ui.Selection.GetElementIds().Select(i => i.Value).Order() };
        }
        if (request.Name == "clear_selection")
        {
            ui.Selection.SetElementIds(Array.Empty<ElementId>());
            return new { status = "success", count = ui.Selection.GetElementIds().Count };
        }
        if (request.Name == "activate_view") return Activate(ui, args);
        if (request.Name is "export_views_pdf" or "export_views_dwg") return ExportDocuments(ui.Document, request.Name, args, token);
        throw new ArgumentException("Unknown Revit interface action.");
    }

    private static ElementId[] RequiredTargets(UIDocument ui, BimSession session, JsonElement args, CancellationToken token, int max = 5000)
    {
        var ids = session.Resolve(ui, args, token, max);
        if (ids.Length == 0) throw new ArgumentException("The selection or set is empty.");
        foreach (var id in ids)
            if (session.Document.GetElement(id) == null) throw new ArgumentException($"Element {id.Value} was not found.");
        return ids;
    }

    private static View ResolveView(UIDocument ui, JsonElement args, bool require = false)
    {
        var doc = ui.Document;
        var name = Text(args, "view_name");
        if (args.TryGetProperty("view_id", out var id))
        {
            if (name != null) throw new ArgumentException("Use either view_id or view_name.");
            return doc.GetElement(new ElementId(ParseId(id))) is View { IsTemplate: false } target
                ? target : throw new ArgumentException($"No non-template view with ID {id}.");
        }
        if (name == null)
            return !require ? WorkingView.Require(ui) : throw new ArgumentException("Supply view_id or an exact view_name.");
        using var collector = new FilteredElementCollector(doc);
        var views = collector.OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate &&
            v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return views.Length == 1 ? views[0] : throw new ArgumentException("Missing or ambiguous view name. Use list_views and view_id.");
    }

    internal static object[] CaptureTarget(Document doc, ElementId viewId, int pixels) =>
        doc.GetElement(viewId) is View view ? [Export(doc, view, "target", pixels)] : throw new ArgumentException("No target view.");
}
