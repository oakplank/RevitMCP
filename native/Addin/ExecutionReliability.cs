using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    internal static readonly CommitJournal Journal = new();
    private static readonly SnapshotStore Snapshots = new();

    // Snapshot of the document's current warnings. The order is deterministic so
    // warning deltas can be compared exactly between two points in time.
    internal static WarningSignature[] CaptureWarnings(Document doc)
    {
        var warnings = doc.GetWarnings()
            .Select(w => new WarningSignature(
                w.GetSeverity().ToString(),
                w.GetDescriptionText(),
                w.GetFailingElements().Select(id => id.Value).Distinct().Order().ToArray()))
            .ToArray();
        Array.Sort(warnings, CompareWarnings);
        return warnings;
    }

    private static int CompareWarnings(WarningSignature left, WarningSignature right)
    {
        int result = string.CompareOrdinal(left.Severity, right.Severity);
        if (result != 0) return result;
        result = string.CompareOrdinal(left.Description, right.Description);
        if (result != 0) return result;
        int shared = Math.Min(left.ElementIds.Length, right.ElementIds.Length);
        for (int i = 0; i < shared; i++)
        {
            result = left.ElementIds[i].CompareTo(right.ElementIds[i]);
            if (result != 0) return result;
        }
        return left.ElementIds.Length.CompareTo(right.ElementIds.Length);
    }

    internal static CommitReceipt RecordCommit(Document doc, string operation, string? previewToken, long revision,
        long[] created, long[] changed, long[] deleted, WarningSignature[] warningsBefore, WarningSignature[] warningsAfter,
        string? receiptId = null, JsonElement? steps = null, string? sharedSnapshotId = null, object? verification = null, string[]? relativeChanges = null, string? approval = null)
    {
        var delta = CommitJournal.ComputeWarningDelta(warningsBefore, warningsAfter);
        var receipt = new CommitReceipt(
            receiptId ?? Guid.NewGuid().ToString("N"),
            DocumentId(doc),
            operation,
            previewToken,
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            revision,
            created.Take(500).ToArray(),
            changed.Take(500).ToArray(),
            deleted.Take(500).ToArray(),
            warningsBefore.Length,
            warningsAfter.Length,
            delta.Added)
        {
            CreatedCount = created.Length,
            ChangedCount = changed.Length,
            DeletedCount = deleted.Length,
            Steps = steps,
            SharedSnapshotId = sharedSnapshotId,
            Verification = verification, RelativeChanges = relativeChanges, Approval = approval
        };
        Journal.Record(receipt);
        ReceiptHistory.Record(doc, receipt);
        return receipt;
    }

    private static object GetExecutionJournal(BimSession session, JsonElement args)
    {
        string documentId = DocumentId(session.Document);
        if (Text(args, "kind") == "history") return ReceiptHistory.Query(session.Document, args);
        if (Text(args, "kind") == "snapshots")
        {
            var items = Snapshots.List(documentId, session.SnapshotOwner);
            var page = Page(args, "snapshots", items, s => new
            {
                snapshot_id = s.SnapshotId, label = s.Label, timestamp_utc = s.TimestampUtc,
                shared = s.Shared, element_count = s.Elements.Count, explicit_id_count = s.ExplicitIds.Length,
                categories = s.Categories, parameter_names = s.ParameterNames, view_id = s.ViewId,
                include_locations = s.IncludeLocations, include_materials = s.IncludeMaterials,
                include_warnings = s.IncludeWarnings
            }, 5);
            page["document_id"] = documentId;
            return page;
        }
        string? previewToken = Text(args, "preview_token");
        if (string.IsNullOrEmpty(previewToken)) previewToken = null;
        string? operation = Text(args, "operation");
        if (string.IsNullOrEmpty(operation)) operation = null;
        bool onlyWithNewWarnings = Flag(args, "only_with_new_warnings");
        var receipts = Journal.Query(documentId, previewToken, operation, onlyWithNewWarnings);
        if (args.TryGetProperty("receipt_id", out var id))
            receipts = receipts.Where(r => id.ValueEquals(r.ReceiptId)).ToArray();
        int limit = Number(args, "id_limit", 500);
        var result = Page(args, "receipts", receipts, receipt => new
        {
            receipt_id = receipt.ReceiptId,
            document_id = documentId,
            committed_document_id = receipt.DocumentId,
            operation = receipt.Operation,
            approval = receipt.Approval,
            preview_token = receipt.PreviewToken,
            timestamp_utc = receipt.TimestampUtc,
            revision = receipt.Revision,
            created_count = receipt.CreatedCount,
            created_ids = receipt.CreatedIds.Take(limit),
            created_ids_truncated = receipt.CreatedCount > limit,
            changed_count = receipt.ChangedCount,
            changed_ids = receipt.ChangedIds.Take(limit),
            changed_ids_truncated = receipt.ChangedCount > limit,
            deleted_count = receipt.DeletedCount,
            deleted_ids = receipt.DeletedIds,
            deleted_ids_truncated = receipt.DeletedCount > receipt.DeletedIds.Length,
            steps = receipt.Steps,
            verified_snapshot_id = receipt.SharedSnapshotId, verification = receipt.Verification,
            undo_observed = receipt.UndoOrder != 0,
            warnings_before = receipt.WarningsBefore,
            warnings_after = receipt.WarningsAfter,
            new_warnings = DescribeWarnings(receipt.NewWarnings)
        }, 50);
        result["document_id"] = documentId;
        if (receipts.Length == 0 && operation != null && Journal.Query(documentId).Length is > 0 and var others)
            result["other_receipts"] = $"{others} commits are recorded. Prepared and saved workflows appear as {BimCatalog.Workflow}. Use preview_token or omit the operation filter.";
        if (receipts.Length == 0)
        {
            result["note"] = "No matching receipts in this open document. A commit may be in another project, " +
                "an earlier session or outside the retained history. An empty result does not prove the edit failed. " +
                "Inspect the affected elements before repeating it. After Save As, check the new file too.";
            if (ReceiptHistory.For(session.Document)?.Enabled == true)
                result["hint"] = "For earlier sessions use kind=history.";
        }
        return result;
    }

    private static object[] DescribeWarnings(IReadOnlyList<WarningSignature> warnings) =>
        warnings.Select(w => (object)new
        {
            severity = w.Severity,
            description = w.Description,
            element_ids = w.ElementIds
        }).ToArray();

    private static object SnapshotModelState(BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        string? label = Text(args, "label");
        var categories = Names(args, "category_names").OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var explicitIds = args.TryGetProperty("result_handle", out var key)
            ? session.ResolveSet(key, token).Select(id => id.Value).Order().ToArray()
            : Ids(args, "element_ids").Distinct().Order().ToArray();
        var parameterNames = Names(args, "parameter_names").OrderBy(n => n, StringComparer.Ordinal).ToArray();
        bool includeLocations = Flag(args, "include_locations");
        bool includeMaterials = Flag(args, "include_materials");
        bool includeWarnings = Flag(args, "include_warnings", true);
        long? viewId = args.TryGetProperty("view_id", out var view) ? ParseId(view) : null;
        if (viewId.HasValue && !FilteredElementCollector.IsViewValidForElementIteration(doc, new ElementId(viewId.Value)))
            throw new ArgumentException($"Cannot collect elements from view {viewId.Value}.");

        var elements = CollectFingerprints(doc, categories, explicitIds, viewId, parameterNames,
            includeLocations, includeMaterials, token, requireExplicit: true);
        WarningSignature[] warnings = includeWarnings ? CaptureWarnings(doc) : Array.Empty<WarningSignature>();
        var snapshot = new ModelSnapshot(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            DocumentId(doc),
            label,
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            categories,
            explicitIds,
            parameterNames,
            includeLocations,
            includeMaterials,
            includeWarnings,
            viewId,
            elements,
            warnings) { Owner = session.SnapshotOwner, Shared = Flag(args, "share_in_journal") };
        snapshot = snapshot with { Expect = Expectation(session, args, snapshot, token) };
        Snapshots.Add(snapshot);
        return new
        {
            status = "success",
            snapshot_id = snapshot.SnapshotId,
            verify_snapshot_id = snapshot.Expect == null ? null : snapshot.SnapshotId,
            document_id = snapshot.DocumentId,
            label = snapshot.Label,
            timestamp_utc = snapshot.TimestampUtc,
            element_count = snapshot.Elements.Count,
            warning_count = snapshot.Warnings.Length,
            categories = snapshot.Categories,
            explicit_id_count = snapshot.ExplicitIds.Length,
            parameter_names = snapshot.ParameterNames,
            include_locations = snapshot.IncludeLocations,
            include_materials = snapshot.IncludeMaterials,
            include_warnings = snapshot.IncludeWarnings,
            view_id = snapshot.ViewId, not_recorded = NotCompared(snapshot)
        };
    }

    private static string[] NotCompared(ModelSnapshot s) => new[]
    {
        s.ParameterNames.Length == 0 ? "parameter values" : null, s.IncludeLocations ? null : "locations",
        s.IncludeMaterials ? null : "materials", s.IncludeWarnings ? null : "warnings"
    }.OfType<string>().ToArray();

    private static ModelSnapshot Snapshot(Document doc, JsonElement args) =>
        Snapshots.Get(DocumentId(doc), args.GetProperty("snapshot_id").GetString()!)
            ?? throw new ArgumentException("Unknown or expired snapshot_id. A new snapshot cannot recover the previous changes. Check get_execution_journal with kind=snapshots for a shared baseline.");

    private static Dictionary<long, ElementFingerprint> CurrentState(Document doc, ModelSnapshot snapshot, CancellationToken token) =>
        CollectFingerprints(doc, snapshot.Categories, snapshot.ExplicitIds, snapshot.ViewId, snapshot.ParameterNames,
            snapshot.IncludeLocations, snapshot.IncludeMaterials, token, requireExplicit: false);

    private static ElementId[] ChangeTargets(Document doc, JsonElement filter, CancellationToken token)
    {
        var snapshot = Snapshot(doc, filter);
        var match = new ElementChange(filter.GetProperty("field").GetString()!,
            filter.GetProperty("before").GetString(), filter.GetProperty("after").GetString());
        return SnapshotStore.Changes(snapshot, CurrentState(doc, snapshot, token))
            .Where(row => row.Changes.Contains(match)).Select(row => new ElementId(row.ElementId)).ToArray();
    }

    private static object DiffModelState(BimSession session, JsonElement args, CancellationToken token)
    {
        var doc = session.Document;
        var snapshot = Snapshot(doc, args);
        bool byHandle = args.TryGetProperty("allowed_changed_handle", out var allowedHandle);
        HashSet<long>? allowed = byHandle
            ? session.ResolveSet(allowedHandle, token).Select(id => id.Value).ToHashSet()
            : args.TryGetProperty("allowed_changed_ids", out _) ? Ids(args, "allowed_changed_ids").ToHashSet() : null;
        int maxDiffs = Number(args, "max_diffs", byHandle ? SetPageSize : 100);
        int offset = Number(args, "offset", 0);
        var after = CurrentState(doc, snapshot, token);
        WarningSignature[] afterWarnings = snapshot.IncludeWarnings ? CaptureWarnings(doc) : Array.Empty<WarningSignature>();
        var diff = SnapshotStore.Diff(snapshot, after, afterWarnings, allowed, maxDiffs, offset, Flag(args, "group_changes"));
        bool more = (long)offset + maxDiffs < Math.Max(diff.DetailCount, diff.UnexpectedChangeCount);
        return new
        {
            status = "success",
            snapshot_id = snapshot.SnapshotId,
            document_id = snapshot.DocumentId,
            label = snapshot.Label,
            snapshot_timestamp_utc = snapshot.TimestampUtc,
            scope = new
            {
                categories = snapshot.Categories,
                explicit_id_count = snapshot.ExplicitIds.Length,
                explicit_ids = snapshot.ExplicitIds.Take(maxDiffs),
                explicit_ids_truncated = snapshot.ExplicitIds.Length > maxDiffs,
                parameter_names = snapshot.ParameterNames,
                include_locations = snapshot.IncludeLocations,
                include_materials = snapshot.IncludeMaterials,
                include_warnings = snapshot.IncludeWarnings,
                view_id = snapshot.ViewId
            },
            before_element_count = snapshot.Elements.Count,
            after_element_count = after.Count,
            before_warning_count = snapshot.Warnings.Length,
            after_warning_count = afterWarnings.Length,
            allowed_changed_ids = byHandle ? null : allowed?.Order().Take(maxDiffs),
            allowed_changed_ids_truncated = !byHandle && allowed?.Count > maxDiffs,
            allowed_changed_handle = byHandle ? allowedHandle.GetString() : null,
            allowed_changed_count = allowed?.Count,
            added_count = diff.AddedCount,
            removed_count = diff.RemovedCount,
            changed_count = diff.ChangedCount,
            unchanged = diff.Unchanged,
            added_ids = diff.AddedIds,
            removed_ids = diff.RemovedIds,
            changed_elements = diff.ChangedElements,
            change_group_count = diff.GroupCount,
            change_groups = diff.Groups.Select(group => new
            {
                where_change = new
                {
                    snapshot_id = snapshot.SnapshotId, field = group.Change.Field,
                    before = group.Change.Before, after = group.Change.After
                },
                count = group.Count, sample_ids = group.Sample
            }),
            unexpected_changed_ids = allowed == null ? null : diff.UnexpectedChangedIds.Skip(offset).Take(maxDiffs),
            unexpected_change_count = allowed == null ? (int?)null : diff.UnexpectedChangeCount,
            not_compared = NotCompared(snapshot),
            new_warning_count = diff.NewWarningCount, resolved_warning_count = diff.ResolvedWarningCount,
            new_warnings = DescribeWarnings(diff.NewWarnings),
            resolved_warnings = DescribeWarnings(diff.ResolvedWarnings),
            offset, has_more = more, next_offset = more ? offset + maxDiffs : (int?)null,
            truncated = diff.Truncated || diff.UnexpectedChangeCount > maxDiffs
        };
    }

    private static Dictionary<long, ElementFingerprint> CollectFingerprints(Document doc, string[] categories,
        long[] explicitIds, long? viewId, string[] parameterNames, bool includeLocations, bool includeMaterials,
        CancellationToken token, bool requireExplicit)
    {
        var elements = new Dictionary<long, Element>();
        void Include(Element element)
        {
            elements[element.Id.Value] = element;
            if (elements.Count > SnapshotStore.MaxElements ||
                (long)elements.Count * parameterNames.Length > SnapshotStore.MaxValues)
                throw new ArgumentException("A snapshot can hold up to 200,000 elements and 750,000 parameter values. Narrow the scope or fields.");
        }
        if (categories.Length > 0)
        {
            var categoryIds = categories.Select(name => CategoryId(doc, name)).ToArray();
            using var collector = viewId.HasValue
                ? new FilteredElementCollector(doc, new ElementId(viewId.Value))
                : new FilteredElementCollector(doc);
            collector.WhereElementIsNotElementType();
            collector.WherePasses(new ElementMulticategoryFilter(categoryIds));
            foreach (Element element in collector)
            {
                token.ThrowIfCancellationRequested();
                Include(element);
            }
        }
        foreach (long id in explicitIds)
        {
            token.ThrowIfCancellationRequested();
            if (elements.ContainsKey(id)) continue;
            var element = doc.GetElement(new ElementId(id));
            if (element == null)
            {
                if (requireExplicit) throw new ArgumentException($"Element {id} was not found.");
                continue;
            }
            Include(element);
        }
        long weight = 0;
        var result = new Dictionary<long, ElementFingerprint>(elements.Count);
        foreach (var pair in elements.OrderBy(p => p.Key))
        {
            token.ThrowIfCancellationRequested();
            var element = pair.Value;
            result[pair.Key] = new ElementFingerprint(
                pair.Key,
                element.Category?.Name,
                IdValue(element.GetTypeId()),
                includeLocations ? LocationKey(element) : null,
                ParameterFingerprint(doc, element, parameterNames),
                includeMaterials ? MaterialIds(element) : Array.Empty<long>()) { UniqueId = element.UniqueId };
            weight += SnapshotStore.Estimate(result[pair.Key]);
            if (weight > SnapshotStore.MaxWeight)
                throw new ArgumentException("Snapshot is too large. Capture fewer fields or split the scope.");
        }
        return result;
    }

    private static Dictionary<string, string?> ParameterFingerprint(Document doc, Element element, string[] names)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (names.Length == 0) return values;
        ElementType? type = null;
        bool typeLoaded = false;
        foreach (string name in names)
        {
            var found = FindParameter(element, name);
            if (found.Count == 0 && element is not ElementType)
            {
                if (!typeLoaded)
                {
                    typeLoaded = true;
                    type = doc.GetElement(element.GetTypeId()) as ElementType;
                }
                if (type != null) found = FindParameter(type, name);
            }
            if (found.Count == 0)
            {
                values[name] = null;
            }
            else if (found.Count > 1)
            {
                values[name] = "ambiguous:" + string.Join("|",
                    found.OrderBy(p => p.Id.Value).Select(ParameterText));
            }
            else
            {
                values[name] = ParameterText(found[0]);
            }
        }
        return values;
    }

    private static string? ParameterText(Parameter parameter)
    {
        if (!parameter.HasValue) return null;
        return parameter.StorageType switch
        {
            StorageType.String => parameter.AsString(),
            StorageType.Double => parameter.AsDouble().ToString("R", CultureInfo.InvariantCulture),
            StorageType.Integer => parameter.AsInteger().ToString(CultureInfo.InvariantCulture),
            StorageType.ElementId => parameter.AsElementId().Value.ToString(CultureInfo.InvariantCulture),
            _ => parameter.AsValueString()
        };
    }

    private static long[] MaterialIds(Element element) =>
        element.GetMaterialIds(false)
            .Concat(element.GetMaterialIds(true))
            .Select(id => id.Value)
            .Where(id => id > 0)
            .Distinct()
            .Order()
            .ToArray();

    private static string? LocationKey(Element element) => element.Location switch
    {
        LocationPoint point => $"point:{Coordinate(point.Point)}:rotation:{Rotation(point)}",
        LocationCurve { Curve: { } curve } => CurveLocationKey(curve),
        _ => BoundsKey(element)
    };

    // Rooms, groups, assemblies, model text and spot dimensions have a point
    // but no rotation. Revit throws for them.
    private static string Rotation(LocationPoint point)
    {
        try { return Real(point.Rotation); }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return "none"; }
    }

    // Floors, roofs, ceilings and many tags have neither a point nor a curve.
    // Round, because a box is measured geometry and not a stored value.
    private static string? BoundsKey(Element element)
    {
        using var box = element.get_BoundingBox(element.Document.GetElement(element.OwnerViewId) as View);
        return box == null ? null : $"bounds:{Rounded(box.Min)}:{Rounded(box.Max)}";
        static string Rounded(XYZ p) => $"{Real(Math.Round(p.X, 6) + 0.0)},{Real(Math.Round(p.Y, 6) + 0.0)},{Real(Math.Round(p.Z, 6) + 0.0)}";
    }

    private static string Real(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Coordinate(XYZ point) => $"{Real(point.X)},{Real(point.Y)},{Real(point.Z)}";

    private static string CurveLocationKey(Curve curve)
    {
        string key = curve.IsBound
            ? $"{curve.GetType().Name}:{Coordinate(curve.GetEndPoint(0))}:{Coordinate(curve.GetEndPoint(1))}:length:{Real(curve.Length)}"
            : curve.IsCyclic
                ? $"{curve.GetType().Name}:cyclic:length:{Real(curve.Length)}"
                : $"{curve.GetType().Name}:unbound";
        if (curve is Arc arc)
            key += $":center:{Coordinate(arc.Center)}:radius:{Real(arc.Radius)}:normal:{Coordinate(arc.Normal)}";
        return key;
    }
}
