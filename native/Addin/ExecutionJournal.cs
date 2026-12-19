using System.Globalization;
using System.Text.Json.Serialization;

namespace RevitMCP.Addin;

// Pure data structures and algorithms for the execution reliability layer,
// kept free of Autodesk.Revit dependencies.

internal sealed record WarningSignature(
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("element_ids")] long[] ElementIds)
{
    // Canonical key: element order is irrelevant for warning identity.
    internal string Key()
    {
        var ids = ElementIds.Length <= 1 ? ElementIds : ElementIds.Order().ToArray();
        return $"{Severity}\u001f{Description}\u001f{string.Join(",", ids)}";
    }

    public bool Equals(WarningSignature? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (!string.Equals(Severity, other.Severity, StringComparison.Ordinal) ||
            !string.Equals(Description, other.Description, StringComparison.Ordinal) ||
            ElementIds.Length != other.ElementIds.Length) return false;
        if (ElementIds.Length < 2) return ElementIds.SequenceEqual(other.ElementIds);
        return ElementIds.Order().SequenceEqual(other.ElementIds.Order());
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Severity, StringComparer.Ordinal);
        hash.Add(Description, StringComparer.Ordinal);
        if (ElementIds.Length > 1)
            foreach (long id in ElementIds.Order()) hash.Add(id);
        else if (ElementIds.Length == 1) hash.Add(ElementIds[0]);
        return hash.ToHashCode();
    }
}

internal sealed record CommitReceipt(
    string ReceiptId,
    string DocumentId,
    string Operation,
    string? PreviewToken,
    string TimestampUtc,
    long Revision,
    long[] CreatedIds,
    long[] ChangedIds,
    long[] DeletedIds,
    int WarningsBefore,
    int WarningsAfter,
    WarningSignature[] NewWarnings)
{
    // Arrays are bounded by the recorder; these keep the true totals.
    internal int CreatedCount { get; init; } = CreatedIds.Length;
    internal int ChangedCount { get; init; } = ChangedIds.Length;
    internal int DeletedCount { get; init; } = DeletedIds.Length;
}

internal sealed class CommitJournal
{
    internal const int MaxReceiptsPerDocument = 100;
    internal const int MaxDocuments = 20;

    private readonly object gate = new();
    private readonly Dictionary<string, LinkedList<CommitReceipt>> logs = new(StringComparer.Ordinal);
    private readonly LinkedList<string> order = new();

    internal void Record(CommitReceipt receipt)
    {
        lock (gate)
        {
            if (!logs.TryGetValue(receipt.DocumentId, out var log))
            {
                if (logs.Count >= MaxDocuments)
                {
                    var oldest = order.First!.Value;
                    order.RemoveFirst();
                    logs.Remove(oldest);
                }
                log = new LinkedList<CommitReceipt>();
                logs[receipt.DocumentId] = log;
                order.AddLast(receipt.DocumentId);
            }
            else
            {
                order.Remove(receipt.DocumentId);
                order.AddLast(receipt.DocumentId);
            }
            log.AddLast(receipt);
            while (log.Count > MaxReceiptsPerDocument) log.RemoveFirst();
        }
    }

    internal CommitReceipt[] Query(string documentId, string? previewToken = null, string? operation = null,
        bool onlyWithNewWarnings = false)
    {
        lock (gate)
        {
            if (!logs.TryGetValue(documentId, out var log)) return [];
            var results = new List<CommitReceipt>();
            for (var node = log.Last; node != null; node = node.Previous)
            {
                var receipt = node.Value;
                if (previewToken != null && !string.Equals(receipt.PreviewToken, previewToken, StringComparison.Ordinal))
                    continue;
                if (operation != null && !string.Equals(receipt.Operation, operation, StringComparison.Ordinal))
                    continue;
                if (onlyWithNewWarnings && receipt.NewWarnings.Length == 0) continue;
                results.Add(receipt);
            }
            return results.ToArray();
        }
    }

    // Exact multiset delta: one identical warning appearing twice is still two
    // warnings when counting what was introduced or resolved.
    internal static (WarningSignature[] Added, WarningSignature[] Resolved) ComputeWarningDelta(
        IReadOnlyList<WarningSignature> before, IReadOnlyList<WarningSignature> after)
    {
        var beforeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var afterCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var beforeByKey = new Dictionary<string, WarningSignature>(StringComparer.Ordinal);
        var afterByKey = new Dictionary<string, WarningSignature>(StringComparer.Ordinal);
        foreach (var warning in before)
        {
            var key = warning.Key();
            beforeCounts[key] = beforeCounts.GetValueOrDefault(key) + 1;
            beforeByKey.TryAdd(key, warning);
        }
        foreach (var warning in after)
        {
            var key = warning.Key();
            afterCounts[key] = afterCounts.GetValueOrDefault(key) + 1;
            afterByKey.TryAdd(key, warning);
        }

        var added = new List<WarningSignature>();
        foreach (var key in afterCounts.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            int surplus = afterCounts[key] - beforeCounts.GetValueOrDefault(key);
            for (int i = 0; i < surplus; i++) added.Add(afterByKey[key]);
        }
        var resolved = new List<WarningSignature>();
        foreach (var key in beforeCounts.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            int surplus = beforeCounts[key] - afterCounts.GetValueOrDefault(key);
            for (int i = 0; i < surplus; i++) resolved.Add(beforeByKey[key]);
        }
        return (added.ToArray(), resolved.ToArray());
    }
}

internal sealed record ElementFingerprint(
    long ElementId,
    string? Category,
    long? TypeId,
    string? LocationKey,
    Dictionary<string, string?> Parameters,
    long[] MaterialIds);

internal sealed record ModelSnapshot(
    string SnapshotId,
    string DocumentId,
    string? Label,
    string TimestampUtc,
    string[] Categories,
    long[] ExplicitIds,
    string[] ParameterNames,
    bool IncludeLocations,
    bool IncludeMaterials,
    bool IncludeWarnings,
    long? ViewId,
    Dictionary<long, ElementFingerprint> Elements,
    WarningSignature[] Warnings);

internal sealed record ElementChange(
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("before")] string? Before,
    [property: JsonPropertyName("after")] string? After);

internal sealed record ChangedElement(
    [property: JsonPropertyName("element_id")] long ElementId,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("changes")] ElementChange[] Changes);

internal sealed record ModelStateDiff(
    [property: JsonPropertyName("unchanged")] bool Unchanged,
    [property: JsonPropertyName("added_ids")] long[] AddedIds,
    [property: JsonPropertyName("removed_ids")] long[] RemovedIds,
    [property: JsonPropertyName("changed_elements")] ChangedElement[] ChangedElements,
    [property: JsonPropertyName("unexpected_changed_ids")] long[] UnexpectedChangedIds,
    [property: JsonPropertyName("unexpected_change_count")] int UnexpectedChangeCount,
    [property: JsonPropertyName("new_warnings")] WarningSignature[] NewWarnings,
    [property: JsonPropertyName("resolved_warnings")] WarningSignature[] ResolvedWarnings,
    [property: JsonPropertyName("truncated")] bool Truncated);

internal sealed class SnapshotStore
{
    internal const int MaxSnapshotsPerDocument = 16;
    internal const int MaxDocuments = 20;

    private readonly object gate = new();
    private readonly Dictionary<string, List<ModelSnapshot>> snapshots = new(StringComparer.Ordinal);
    private readonly LinkedList<string> order = new();

    internal void Add(ModelSnapshot snapshot)
    {
        lock (gate)
        {
            if (!snapshots.TryGetValue(snapshot.DocumentId, out var list))
            {
                if (snapshots.Count >= MaxDocuments)
                {
                    var oldest = order.First!.Value;
                    order.RemoveFirst();
                    snapshots.Remove(oldest);
                }
                list = new List<ModelSnapshot>();
                snapshots[snapshot.DocumentId] = list;
                order.AddLast(snapshot.DocumentId);
            }
            list.Add(snapshot);
            if (list.Count > MaxSnapshotsPerDocument)
                list.RemoveRange(0, list.Count - MaxSnapshotsPerDocument);
        }
    }

    internal ModelSnapshot? Get(string documentId, string snapshotId)
    {
        lock (gate)
        {
            if (!snapshots.TryGetValue(documentId, out var list)) return null;
            return list.LastOrDefault(s => string.Equals(s.SnapshotId, snapshotId, StringComparison.Ordinal));
        }
    }

    internal static ModelStateDiff Diff(ModelSnapshot before, Dictionary<long, ElementFingerprint> afterElements,
        WarningSignature[] afterWarnings, HashSet<long>? allowedChangedIds, int maxDiffs)
    {
        int budget = Math.Max(1, maxDiffs);
        var added = afterElements.Keys.Where(id => !before.Elements.ContainsKey(id)).Order().ToList();
        var removed = before.Elements.Keys.Where(id => !afterElements.ContainsKey(id)).Order().ToList();
        var changed = new List<ChangedElement>();
        foreach (long id in before.Elements.Keys.Where(afterElements.ContainsKey).Order())
        {
            var prior = before.Elements[id];
            var current = afterElements[id];
            var changes = new List<ElementChange>();
            if (!string.Equals(prior.Category, current.Category, StringComparison.Ordinal))
                changes.Add(new("category", prior.Category, current.Category));
            if (prior.TypeId != current.TypeId)
                changes.Add(new("type_id",
                    prior.TypeId?.ToString(CultureInfo.InvariantCulture),
                    current.TypeId?.ToString(CultureInfo.InvariantCulture)));
            if (!string.Equals(prior.LocationKey, current.LocationKey, StringComparison.Ordinal))
                changes.Add(new("location", prior.LocationKey, current.LocationKey));
            foreach (string name in prior.Parameters.Keys.Union(current.Parameters.Keys)
                         .OrderBy(n => n, StringComparer.Ordinal))
            {
                bool had = prior.Parameters.TryGetValue(name, out var oldValue);
                bool has = current.Parameters.TryGetValue(name, out var newValue);
                if (had != has || !string.Equals(oldValue, newValue, StringComparison.Ordinal))
                    changes.Add(new($"parameter:{name}", oldValue, newValue));
            }
            var priorMaterials = prior.MaterialIds.Order().ToArray();
            var currentMaterials = current.MaterialIds.Order().ToArray();
            if (!priorMaterials.SequenceEqual(currentMaterials))
                changes.Add(new("materials", string.Join(",", priorMaterials), string.Join(",", currentMaterials)));
            if (changes.Count > 0)
                changed.Add(new ChangedElement(id, current.Category ?? prior.Category, changes.ToArray()));
        }

        var (newWarnings, resolvedWarnings) = CommitJournal.ComputeWarningDelta(before.Warnings, afterWarnings);
        var unexpected = new List<long>();
        if (allowedChangedIds != null)
        {
            foreach (long id in added)
                if (!allowedChangedIds.Contains(id)) unexpected.Add(id);
            foreach (long id in removed)
                if (!allowedChangedIds.Contains(id)) unexpected.Add(id);
            foreach (var item in changed)
                if (!allowedChangedIds.Contains(item.ElementId)) unexpected.Add(item.ElementId);
            unexpected.Sort();
        }

        bool unchanged = added.Count == 0 && removed.Count == 0 && changed.Count == 0 &&
            newWarnings.Length == 0 && resolvedWarnings.Length == 0;
        bool truncated = false;

        long[] TakeIds(List<long> ids)
        {
            if (ids.Count <= budget)
            {
                var all = ids.ToArray();
                budget -= all.Length;
                return all;
            }
            truncated = true;
            var part = ids.Take(budget).ToArray();
            budget = 0;
            return part;
        }

        var addedOut = TakeIds(added);
        var removedOut = TakeIds(removed);
        ChangedElement[] changedOut;
        if (changed.Count <= budget)
        {
            changedOut = changed.ToArray();
            budget -= changedOut.Length;
        }
        else
        {
            truncated = true;
            changedOut = changed.Take(budget).ToArray();
            budget = 0;
        }
        WarningSignature[] TakeWarnings(WarningSignature[] warnings)
        {
            if (warnings.Length <= budget)
            {
                budget -= warnings.Length;
                return warnings;
            }
            truncated = true;
            var part = warnings.Take(budget).ToArray();
            budget = 0;
            return part;
        }
        var newWarningsOut = TakeWarnings(newWarnings);
        var resolvedWarningsOut = TakeWarnings(resolvedWarnings);

        return new ModelStateDiff(
            unchanged,
            addedOut,
            removedOut,
            changedOut,
            unexpected.ToArray(),
            unexpected.Count,
            newWarningsOut,
            resolvedWarningsOut,
            truncated);
    }
}
