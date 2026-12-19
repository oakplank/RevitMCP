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
        long[] created, long[] changed, long[] deleted, WarningSignature[] warningsBefore, WarningSignature[] warningsAfter)
    {
        var delta = CommitJournal.ComputeWarningDelta(warningsBefore, warningsAfter);
        var receipt = new CommitReceipt(
            Guid.NewGuid().ToString("N"),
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
            DeletedCount = deleted.Length
        };
        Journal.Record(receipt);
        return receipt;
    }

    private static object GetExecutionJournal(Document doc, JsonElement args)
    {
        string documentId = DocumentId(doc);
        string? previewToken = Text(args, "preview_token");
        if (string.IsNullOrEmpty(previewToken)) previewToken = null;
        string? operation = Text(args, "operation");
        if (string.IsNullOrEmpty(operation)) operation = null;
        bool onlyWithNewWarnings = Flag(args, "only_with_new_warnings");
        var receipts = Journal.Query(documentId, previewToken, operation, onlyWithNewWarnings);
        var result = Page(args, "receipts", receipts, receipt => new
        {
            receipt_id = receipt.ReceiptId,
            document_id = receipt.DocumentId,
            operation = receipt.Operation,
            preview_token = receipt.PreviewToken,
            timestamp_utc = receipt.TimestampUtc,
            revision = receipt.Revision,
            created_count = receipt.CreatedCount,
            created_ids = receipt.CreatedIds,
            changed_count = receipt.ChangedCount,
            changed_ids = receipt.ChangedIds,
            deleted_count = receipt.DeletedCount,
            deleted_ids = receipt.DeletedIds,
            warnings_before = receipt.WarningsBefore,
            warnings_after = receipt.WarningsAfter,
            new_warnings = DescribeWarnings(receipt.NewWarnings)
        }, 50);
        result["document_id"] = documentId;
        return result;
    }

    private static object[] DescribeWarnings(IReadOnlyList<WarningSignature> warnings) =>
        warnings.Select(w => (object)new
        {
            severity = w.Severity,
            description = w.Description,
            element_ids = w.ElementIds
        }).ToArray();

    private static object SnapshotModelState(Document doc, JsonElement args, CancellationToken token)
    {
        string? label = Text(args, "label");
        var categories = Names(args, "category_names").OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var explicitIds = Ids(args, "element_ids").Distinct().Order().ToArray();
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
            warnings);
        Snapshots.Add(snapshot);
        return new
        {
            status = "success",
            snapshot_id = snapshot.SnapshotId,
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
            view_id = snapshot.ViewId
        };
    }

    private static object DiffModelState(Document doc, JsonElement args, CancellationToken token)
    {
        string snapshotId = Text(args, "snapshot_id") ?? "";
        if (snapshotId.Length == 0) throw new ArgumentException("Supply snapshot_id.");
        string documentId = DocumentId(doc);
        var snapshot = Snapshots.Get(documentId, snapshotId)
            ?? throw new ArgumentException("Unknown or expired snapshot_id. Capture snapshot_model_state again in this document.");
        HashSet<long>? allowed = args.TryGetProperty("allowed_changed_ids", out _)
            ? Ids(args, "allowed_changed_ids").ToHashSet() : null;
        int maxDiffs = Number(args, "max_diffs", 100);
        var after = CollectFingerprints(doc, snapshot.Categories, snapshot.ExplicitIds, snapshot.ViewId,
            snapshot.ParameterNames, snapshot.IncludeLocations, snapshot.IncludeMaterials, token,
            requireExplicit: false);
        WarningSignature[] afterWarnings = snapshot.IncludeWarnings ? CaptureWarnings(doc) : Array.Empty<WarningSignature>();
        var diff = SnapshotStore.Diff(snapshot, after, afterWarnings, allowed, maxDiffs);
        return new
        {
            status = "success",
            snapshot_id = snapshot.SnapshotId,
            document_id = documentId,
            label = snapshot.Label,
            snapshot_timestamp_utc = snapshot.TimestampUtc,
            scope = new
            {
                categories = snapshot.Categories,
                explicit_ids = snapshot.ExplicitIds,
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
            allowed_changed_ids = allowed?.Order().ToArray(),
            unchanged = diff.Unchanged,
            added_ids = diff.AddedIds,
            removed_ids = diff.RemovedIds,
            changed_elements = diff.ChangedElements.Select(item => new
            {
                element_id = item.ElementId,
                category = item.Category,
                changes = item.Changes.Select(change => new
                {
                    field = change.Field,
                    before = change.Before,
                    after = change.After
                }).ToArray()
            }).ToArray(),
            unexpected_changed_ids = diff.UnexpectedChangedIds,
            unexpected_change_count = diff.UnexpectedChangeCount,
            new_warnings = DescribeWarnings(diff.NewWarnings),
            resolved_warnings = DescribeWarnings(diff.ResolvedWarnings),
            truncated = diff.Truncated
        };
    }

    private static Dictionary<long, ElementFingerprint> CollectFingerprints(Document doc, string[] categories,
        long[] explicitIds, long? viewId, string[] parameterNames, bool includeLocations, bool includeMaterials,
        CancellationToken token, bool requireExplicit)
    {
        var elements = new Dictionary<long, Element>();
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
                elements[element.Id.Value] = element;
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
            elements[id] = element;
        }
        var result = new Dictionary<long, ElementFingerprint>();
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
                includeMaterials ? MaterialIds(element) : Array.Empty<long>());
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
        LocationPoint point => $"point:{Coordinate(point.Point)}:rotation:{Real(point.Rotation)}",
        LocationCurve { Curve: { } curve } => CurveLocationKey(curve),
        _ => null
    };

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
