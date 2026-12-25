using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// Bound the local review independently of the rows requested by the client.
// A workflow shares the allowance across its steps.
internal sealed class ReviewRows
{
    internal const int Limit = 500;
    private int remaining = Limit;
    internal int Take(int count)
    {
        int rows = Math.Min(remaining, count);
        remaining -= rows;
        return rows;
    }
}

// An operation edits inside the transaction. Readback runs after the inner
// commit so Revit has updated joins, parameters, viewports and schedules.
internal sealed record BimResult(Func<object> Read, long[]? Focus = null, ElementId? ViewId = null,
    ICollection<ElementId>? AllowedDeletes = null, Func<long[], string?>? CheckDeleted = null,
    ElementId[]? ResultIds = null, bool ForceChanged = false,
    Func<Document, long[], long[]>? FilterRegeneratedDeletes = null,
    Func<ReviewRows, object>? Review = null, bool Unrecorded = false, NewTag[]? Arrange = null,
    Func<long, string>? RelatedSteps = null, string[]? RelativeChanges = null, Func<string?>? CheckScope = null);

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
    private sealed record Preview(string Token, Request Request, long View, WorkingView.Pick[] Selection, long Revision,
        long Started, ScriptEdits Edits, long[] GeometryIds, EditReview Review, PreparedBimEdit? Prepared,
        ModelSnapshot? Snapshot, Dictionary<long, Dictionary<string, string?>>? Records, RecordDelta? Delta,
        TagPosition[] Positions, HashSet<string> InputSets)
    {
        internal long ExpiresAt => Started + 300_000;
        internal bool Expired => Environment.TickCount64 >= ExpiresAt;
    }

    private Preview? preview;
    internal bool ReadProject { get; set; }
    internal Func<long> Revision { get; init; } = () => 0;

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
        var automatic = request.Name == BimCatalog.AutomaticCommit.Name;
        var action = automatic ? BimAction.Commit : BimCatalog.Entries[request.Name].Action;
        if (!args.GetProperty("document_id").ValueEquals(documentId))
        {
            if (action == BimAction.Commit)
                throw new InvalidPreviewException("document_changed",
                    "Wrong document_id. The project may have changed or reopened. Confirm the original project with get_revit_project_info.");
            throw new InvalidOperationException("Wrong document_id. Check get_revit_project_info and find the targets in that project again. IDs from another project do not apply.");
        }
        if (action == BimAction.Ui) return ModelTools.UiAction(ui, this, request, token);
        if (doc.IsReadOnly || doc.IsModifiable || doc.IsLinked)
            throw new InvalidOperationException("A writable top-level document with no open transaction is required.");

        bool commit = action == BimAction.Commit;
        var priorPreview = preview;
        if (commit && priorPreview != null && !args.GetProperty("preview_token").ValueEquals(priorPreview.Token))
            throw new InvalidPreviewException("token_mismatch", "This token does not match the last BIM preview. This request did not replace that preview.");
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
            var selected = WorkingView.Selection(ui);
            long viewId = view.Id.Value;
            void ValidatePreview(Preview p)
            {
                if (!doc.IsValidObject || !doc.Equals(app.ActiveUIDocument?.Document) || documentId != ModelTools.DocumentId(doc))
                    throw new InvalidPreviewException("document_changed", "The BIM preview is stale. The active document changed.");
                if (p.View != WorkingView.Current(app.ActiveUIDocument)?.Id.Value)
                    throw new InvalidPreviewException("view_changed", "The BIM preview is stale. The active view changed.");
                if (!WorkingView.SameSelection(ui, p.Selection))
                    throw new InvalidPreviewException("selection_changed", "The BIM preview is stale. The selection changed.");
                if (p.Revision != revision())
                    throw new InvalidPreviewException("model_changed", "The BIM preview is stale. The model changed.");
                if (p.Expired)
                    throw new InvalidPreviewException("expired", "The BIM preview is stale. Its five minutes elapsed.");
            }
            if (commit)
            {
                if (saved == null)
                    throw new InvalidPreviewException("no_pending_preview", "Missing or stale BIM preview. A new preview replaces the previous one on this connection.");
                ValidatePreview(saved);
                if (automatic && !args.GetProperty("auto_document_id").ValueEquals(documentId))
                    throw new InvalidOperationException("This connection is bound to a different document.");
                request = saved.Request;
                SessionActivity.CommitOperation(request.Name);
                args = request.Arguments;
            }
            var setExclusions = new List<ModelTools.SetExclusion>();
            var checkedSets = VerifyEditTargets(args, token, setExclusions);
            string capture = args.TryGetProperty("capture", out var image) ? image.GetString()! : "none";
            int pixels = args.TryGetProperty("pixel_size", out var size) ? size.GetInt32() : 1200;
            if (saved != null && !automatic)
            {
                ScriptReview.Ask(app.MainWindowHandle, string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName,
                    view.Name, request.Name, saved.Edits.Summary, capture, token, edit: saved.Review, expiresAt: saved.ExpiresAt);
                ValidatePreview(saved);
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
            var snapshot = ModelTools.BeginVerification(this, args, warningsBefore, token, saved?.Snapshot);
            var label = $"RevitMCP {request.Name.Replace('_', ' ')}";
            using var group = new EditGroup(doc, label);
            try
            {
                var edits = new ScriptEdits();
                BimResult outcome = null!;
                edits.Apply(app, doc, label, () =>
                {
                    outcome = ModelTools.Apply(ui, this, request, token, prepared);
                    edits.RelatedSteps = outcome.RelatedSteps;
                }, token);
                var (positions, layoutBlock) = ModelTools.ArrangeNewTags(app, outcome.Arrange ?? [],
                    edits, saved?.Positions, token);
                var extra = edits.Deleted.Except(outcome.AllowedDeletes?.Select(id => id.Value) ?? []).ToArray();
                var block = layoutBlock ?? outcome.CheckDeleted?.Invoke(edits.Deleted);
                if (commit && block != null) throw new InvalidOperationException(block);
                saved?.Edits.Verify(edits);
                token.ThrowIfCancellationRequested();
                var result = JsonSerializer.SerializeToElement(outcome.Read());
                block ??= outcome.CheckScope?.Invoke();
                if (commit && block != null) throw new InvalidOperationException(block);
                var measured = !commit && outcome.Review != null
                    ? JsonSerializer.SerializeToElement(outcome.Review(new ReviewRows())) : result;
                var warningsAfter = ModelTools.CaptureWarnings(doc);
                var warningDelta = CommitJournal.ComputeWarningDelta(warningsBefore, warningsAfter);
                var check = ModelTools.VerifyEdit(doc, snapshot, edits, warningDelta.Added.Length, outcome.Unrecorded, token);
                var records = ModelTools.RecordState(doc, snapshot, edits, token);
                if (commit) ModelTools.RequireSameRecords(saved!.Records, records);
                object[] captures;
                JsonElement? comparison = null;
                var areas = !commit && before != null ? new List<object>() : null;
                if (before != null)
                {
                    var after = Take("after");
                    comparison = JsonSerializer.SerializeToElement(ModelTools.CompareViews(compareId, before, after, areas));
                    captures = [ModelTools.PngContent("before", before), ModelTools.PngContent("after", after)];
                }
                else if (capture == "detail") captures = ModelTools.AnnotationCloseUp(app, outcome, pixels);
                else captures = capture == "target"
                    ? ModelTools.CaptureTarget(doc, captureId ?? outcome.ViewId ?? view.Id, pixels)
                    : ModelTools.Capture(app, capture, outcome.Focus?.Take(500).ToArray() ?? [], pixels);
                token.ThrowIfCancellationRequested();
                if (!doc.IsValidObject || !doc.Equals(app.ActiveUIDocument?.Document) ||
                    viewId != WorkingView.Current(app.ActiveUIDocument)?.Id.Value ||
                    !WorkingView.SameSelection(ui, selected, edits.Deleted))
                    throw new InvalidOperationException("The model, selection or view changed during the operation.");
                // Read the name now. A newly created view disappears at rollback.
                string? Caption(ElementId? id) => !commit && id != null && doc.GetElement(id) is View v
                    ? $"{v.Name} ({id.Value})" : null;
                var targetView = Caption(outcome.ViewId);
                var imageView = capture switch
                {
                    "compare" => compareId, "target" => captureId ?? outcome.ViewId ?? view.Id,
                    "active" or "both" => view.Id, _ => null
                };
                var imageName = imageView == outcome.ViewId ? null : Caption(imageView);
                // A type change can discard a private per-instance geometry symbol.
                // Only inspect such IDs after rollback, when their owners exist again.
                // Created IDs can change at commit. Summarize what Revit
                // made while these preview elements are still available.
                var createdKinds = commit ? null : ModelTools.CreatedKinds(doc, edits.Created);
                if (!commit) group.RollBack();
                var delta = check == null ? null : saved?.Delta ?? ModelTools.MeasureRecords(doc, snapshot!, check, edits, records, token);
                var verification = check == null ? null : ModelTools.Verification(snapshot!, check, delta!);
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
                var (changedHandle, targetDelta) = ChangedTargets(args, edits.Changed);
                string transaction = commit ? "Committed" : "RolledBack";
                bool workflow = request.Name == BimCatalog.Workflow;
                var stepIndex = workflow && commit ? WorkflowIndex(result) : (JsonElement?)null;
                WorkflowReport? report = null;
                if (workflow && args.TryGetProperty("report", out var format) && format.ValueEquals("steps"))
                {
                    string id = Guid.NewGuid().ToString("N");
                    var data = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        report_id = id, document_id = documentId, transaction, result,
                        created_count = edits.Created.Length, created_ids = edits.Created.Take(500),
                        changed_count = edits.Changed.Length, changed_ids = edits.Changed.Take(500)
                    });
                    if (data.Length <= ReportBudget) report = new(id, data);
                }
                int createdLimit = report == null ? 500 : ModelTools.SetPageSize;
                int changedLimit = edits.Changed.Length <= 20 ? 20 :
                    changedHandle != null || targetDelta != null ? ModelTools.SetPageSize : createdLimit;
                string? receiptId = commit ? report?.Id ?? Guid.NewGuid().ToString("N") : null;
                var repeat = ModelTools.Journal.RepeatWarning(documentId, outcome.RelativeChanges, commit);
                long issued = Environment.TickCount64;
                var reply = new
                {
                    status = "success", operation = request.Name, document_id = documentId, view_id = viewId,
                    target_view_id = outcome.ViewId?.Value, transaction,
                    approval = !commit ? "typed_preview" : automatic ? "document" : "once",
                    repeat_warning = repeat, attention = EditAttention(request.Name, result, check, delta, setExclusions, comparison),
                    changed, verification, receipt_id = receiptId, commit_blocked = block ?? (!commit && !changed ? "No model changes to keep. No preview token was issued." : null),
                    preview_token = next, expires_in_seconds = next == null ? (int?)null : 300,
                    expires_at_utc = next == null ? (DateTimeOffset?)null : DateTimeOffset.UtcNow.AddMinutes(5),
                    created_count = edits.Created.Length, created_ids = edits.Created.Take(createdLimit),
                    created_ids_truncated = edits.Created.Length > createdLimit,
                    changed_count = edits.Changed.Length, changed_ids = edits.Changed.Take(changedLimit),
                    changed_ids_truncated = edits.Changed.Length > changedLimit, changed_handle = changedHandle, changed_delta = targetDelta,
                    deleted_count = edits.Deleted.Length, deleted_ids = edits.Deleted.Take(500),
                    deleted_ids_truncated = edits.Deleted.Length > 500,
                    regenerated_geometry_ids = geometryIds.Take(500),
                    warnings_before = warningsBefore.Length, warnings_after = warningsAfter.Length,
                    new_warnings_count = warningDelta.Added.Length,
                    new_warnings = warningDelta.Added.Take(20).Select(w => new { severity = w.Severity, description = w.Description, element_ids = w.ElementIds }),
                    result = report == null ? result : StepReport(report.Id, result), comparison, captures
                };
                // A response too large for the pipe must not leave an unreported commit.
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                if (bytes.Length > Protocol.ReplyLimit)
                    throw new ArgumentException("Response exceeds 24 MiB. Request fewer elements or smaller images.");
                token.ThrowIfCancellationRequested();
                if (commit)
                {
                    prepared?.BeforeCommitAssimilate?.Invoke();
                    group.Commit();
                    try
                    {
                        ModelTools.RecordCommit(doc, request.Name, saved?.Token, revision(), edits.Created, edits.Changed, edits.Deleted,
                            warningsBefore, warningsAfter, receiptId, stepIndex, snapshot?.Shared == true ? snapshot.SnapshotId : null,
                            check == null ? null : new
                            {
                                changed = check.Verified.Count, added = check.Added.Count, removed = check.Removed.Count,
                                strict_records = snapshot!.Expect!.StrictRecords, other_change_count = delta!.OtherCount,
                                unverified_record_count = delta.UnmeasuredCount, ignored_record_count = delta.Accepted.Length,
                                unrecorded_change = check.Unrecorded, unreadable_record_count = delta.Unreadable.Length,
                                records_inspected = delta.Complete && delta.Unreadable.Length == 0
                            }, outcome.RelativeChanges, reply.approval);
                    }
                    catch (Exception) { return ScriptEdits.IncompleteReceipt(bytes); }
                }
                else
                {
                    if (next != null)
                    {
                        var details = JsonSerializer.SerializeToElement(new
                        {
                            operation = request.Name, input = args, review = prepared?.ReviewInfo,
                            target_view = targetView, image_view = imageName, comparison, areas_inclusive_px = areas,
                            reply.new_warnings_count, reply.new_warnings, reply.repeat_warning, verification,
                            sets = ReviewSets(checkedSets), set_exclusions = setExclusions.Select(x => ModelTools.ReviewExclusion(doc, x)),
                            modified_count = edits.Changed.Length, deleted_count = edits.Deleted.Length,
                            created_count = edits.Created.Length, created_kinds = createdKinds,
                            records = ModelTools.ReviewRecords(doc, edits.Changed, edits.Deleted),
                            measured, modified = edits.Changed.Take(500), deleted = edits.Deleted.Take(500)
                        });
                        preview = new(next, request, viewId, selected, revision(), issued, edits,
                            geometryIds, new EditReview(details, captures), prepared, snapshot, records, delta, positions, checkedSets);
                        transferPrepared = true;
                    }
                }
                if (report != null)
                {
                    try { Remember(report); }
                    catch (Exception) when (commit) { return ScriptEdits.IncompleteReceipt(bytes); }
                }
                return bytes;
            }
            catch (Exception e)
            {
                if (group.GetStatus() == TransactionStatus.Started)
                    group.RollBack();
                if (group.GetStatus() != TransactionStatus.RolledBack) throw;
                throw new RolledBackException(e is OperationCanceledException
                    ? "Cancelled. Revit rolled back this edit." : e.Message, e);
            }
            finally
            {
                if (group.GetStatus() == TransactionStatus.RolledBack && doc.IsValidObject && doc.Equals(app.ActiveUIDocument?.Document))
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
    internal static object ReviewExclusion(Document doc, SetExclusion x)
    {
        // A snapshot's old example may no longer refer to the same element.
        string? label = null;
        try
        {
            if (x.rechecked && doc.GetElement(new ElementId(x.example_id)) is { } e)
                label = ReviewElement(e);
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { }
        return new { x.parameter_name, x.state, x.count, x.example_id, x.rechecked, label };
    }

    internal static object[] CreatedKinds(Document doc, long[] created)
    {
        string Kind(long id)
        {
            try
            {
                var item = doc.GetElement(new ElementId(id));
                if (item is View view) return view.ViewType.ToString();
                return item?.Category?.Name ?? item?.GetType().Name ?? "Record";
            }
            catch (Exception ex) when (RecoverableReadError(ex)) { return "Record"; }
        }
        return created.Take(ReviewRows.Limit).GroupBy(Kind).OrderByDescending(g => g.Count())
            .Select(g => new { kind = g.Key, count = g.Count() }).ToArray();
    }

    // The preview has rolled back. Identify existing records by their original
    // names, including views and related elements that were not input targets.
    internal static object[] ReviewRecords(Document doc, long[] changed, long[] deleted)
    {
        object Row(long id, string action)
        {
            string kind = "Record", label = "No element name available";
            try
            {
                if (doc.GetElement(new ElementId(id)) is { } e)
                {
                    // Revit can mark a view and a separate record with the same
                    // name. Keep the class and ID so a reviewer can tell them apart.
                    kind = e is View view ? view.ViewType.ToString() : e.GetType().Name;
                    string description = e is View || e.GetType() == typeof(Element) ? e.Name : ReviewElement(e);
                    if (!string.IsNullOrWhiteSpace(description)) label = description;
                }
            }
            catch (Exception ex) when (RecoverableReadError(ex)) { }
            return new { action, id, kind, label };
        }
        return deleted.Take(ReviewRows.Limit).Select(id => Row(id, "Deleted"))
            .Concat(changed.Take(ReviewRows.Limit).Select(id => Row(id, "Modified"))).ToArray();
    }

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

    internal static BimResult Apply(UIDocument ui, BimSession session, Request request, CancellationToken token, PreparedBimEdit? prepared = null) =>
        Apply(ui, session, request, token, prepared, null);

    private static BimResult Apply(UIDocument ui, BimSession session, Request request, CancellationToken token,
        PreparedBimEdit? prepared, WorkflowGraphics? graphics)
    {
        var args = request.Arguments;
        var doc = session.Document;
        return request.Name switch
        {
            "override_element_graphics" => Override(ui, session, args, token, graphics),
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
            "set_category_graphics" => CategoryOverride(GraphicsView(ui, args), args, graphics),
            "set_subcategory_graphics" => CategoryOverride(GraphicsView(ui, args), args, graphics, subcategories: true),
            "create_parameter_filter" => CreateParameterFilter(doc, args, token),
            "create_selection_filter" or "set_view_filter" => EditFilter(ui, session, request.Name, args, token, graphics),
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
                var points = Bounds(session.Document, ids.Select(i => i.Value).ToArray(), view);
                window.ZoomAndCenterRectangle(new XYZ(points.Min(p => p.X) - 2, points.Min(p => p.Y) - 2, points.Min(p => p.Z) - 2),
                    new XYZ(points.Max(p => p.X) + 2, points.Max(p => p.Y) + 2, points.Max(p => p.Z) + 2));
            }
            ui.Selection.SetElementIds(ids);
            var actual = ui.Selection.GetElementIds().OrderBy(id => id.Value).ToArray();
            bool matches = actual.SequenceEqual(ids.OrderBy(id => id.Value));
            var result = new Dictionary<string, object?>
            {
                ["status"] = "success", ["count"] = actual.Length, ["selection_matches"] = matches
            };
            if (actual.Length <= 20) result["element_ids"] = actual.Select(id => id.Value);
            else result["element_ids_sample"] = actual.Take(5).Select(id => id.Value);
            if (matches && args.TryGetProperty("result_handle", out var handle))
                result["result_handle"] = handle;
            else if (actual.Length > 20)
                session.AttachSet(result, actual, "selection", args, token);
            return result;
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
            v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(7).ToArray();
        if (views.Length == 1) return views[0];
        if (views.Length == 0) throw new ArgumentException("View name not found. Use list_views and view_id.");
        var options = views.Take(6).Select(v => $"{v.ViewType} {v.Id.Value}");
        throw new ArgumentException($"Ambiguous view name. Use view_id. Matches include {string.Join(", ", options)}." +
            (views.Length > 6 ? " See list_views for more." : ""));
    }

    internal static object[] CaptureTarget(Document doc, ElementId viewId, int pixels) =>
        doc.GetElement(viewId) is View view ? [Export(doc, view, "target", pixels)] : throw new ArgumentException("No target view.");
}
