using System.Globalization;
using System.Text.Json;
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
    internal JsonElement? Steps { get; init; }
    internal string? SharedSnapshotId { get; init; }
    internal string? Approval { get; init; }
    internal object? Verification { get; init; }
    internal long UndoOrder { get; init; }
    // Only the in-memory journal can flag a possible repeat. Never persist edit inputs.
    internal string[]? RelativeChanges { get; init; }
    internal long RecordedAt { get; } = Environment.TickCount64;
    internal string Transaction => Operation switch
    {
        "execute_revit_code" => "RevitMCP script",
        "build_alder_bend" => "RevitMCP build Alder Bend",
        _ => "RevitMCP " + Operation.Replace('_', ' ')
    };
}

internal sealed class CommitJournal
{
    internal const int MaxReceiptsPerDocument = 100;
    internal const int MaxDocuments = 20;

    private readonly object gate = new();
    private readonly Dictionary<string, LinkedList<CommitReceipt>> logs = new(StringComparer.Ordinal);
    private readonly LinkedList<string> order = new();

    private long nextUndo;

    // Revit names Undo transactions. Repeated edits can use the same name.
    // Match the most recent live one on Undo, and the last undone one on Redo.
    internal void ObserveUndo(string documentId, IEnumerable<string> transactions, bool redo)
    {
        lock (gate)
        {
            if (!logs.TryGetValue(documentId, out var log)) return;
            foreach (string name in transactions)
            {
                LinkedListNode<CommitReceipt>? found = null;
                for (var node = log.Last; node != null; node = node.Previous)
                {
                    var receipt = node.Value;
                    if (receipt.Transaction != name || redo != (receipt.UndoOrder != 0)) continue;
                    if (!redo) { found = node; break; }
                    if (receipt.UndoOrder > (found?.Value.UndoOrder ?? 0)) found = node;
                }
                if (found != null) found.Value = found.Value with { UndoOrder = redo ? 0 : ++nextUndo };
            }
        }
    }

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

    internal string? RepeatWarning(string documentId, string[]? changes, bool committed = false)
    {
        if (changes is not { Length: > 0 }) return null;
        lock (gate)
        {
            if (!logs.TryGetValue(documentId, out var log)) return null;
            long cutoff = Environment.TickCount64 - 600_000;
            var keys = changes.ToHashSet(StringComparer.Ordinal);
            for (var node = log.Last; node != null && node.Value.RecordedAt >= cutoff; node = node.Previous)
            {
                var receipt = node.Value;
                if (receipt.UndoOrder == 0 && receipt.RelativeChanges?.Any(keys.Contains) == true)
                    return $"Receipt {receipt.ReceiptId} includes the same move, rotation or copy on the same targets in the last ten minutes. " +
                        (committed ? "This edit repeated that change. Check the model before doing anything else." : "Confirm that repeating it is intended.");
            }
        }
        return null;
    }

    // Save As keeps the same open model, including the edits in its Undo list.
    // Preserve receipt identity, time and original document ID as evidence.
    internal void SavedAs(string previousId, string currentId)
    {
        lock (gate)
        {
            if (!logs.Remove(previousId, out var log)) return;
            order.Remove(previousId);
            order.AddLast(currentId);
            logs.Add(currentId, log);
        }
    }

    internal void Release(string documentId)
    {
        lock (gate)
        {
            logs.Remove(documentId);
            order.Remove(documentId);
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
    long[] MaterialIds)
{
    internal string? UniqueId { get; init; }
}

internal sealed record EditExpectation(int Changed, int Added, int Removed, HashSet<long>? Ids,
    Dictionary<string, string?>? Values, bool StrictRecords)
{
    internal HashSet<long>? RemovedIds { get; init; }
    internal HashSet<long> IgnoredRecords { get; init; } = [];
}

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
    WarningSignature[] Warnings)
{
    // A connection can lose its conversation history without losing the session.
    // Never keep the Revit document or the session itself alive through this index.
    internal Guid Owner { get; init; }
    internal bool Shared { get; init; }
    internal EditExpectation? Expect { get; init; }
}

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
    [property: JsonPropertyName("added_count")] int AddedCount,
    [property: JsonPropertyName("removed_count")] int RemovedCount,
    [property: JsonPropertyName("changed_count")] int ChangedCount,
    [property: JsonPropertyName("added_ids")] long[] AddedIds,
    [property: JsonPropertyName("removed_ids")] long[] RemovedIds,
    [property: JsonPropertyName("changed_elements")] ChangedElement[] ChangedElements,
    [property: JsonPropertyName("unexpected_changed_ids")] long[] UnexpectedChangedIds,
    [property: JsonPropertyName("unexpected_change_count")] int UnexpectedChangeCount,
    [property: JsonPropertyName("new_warnings")] WarningSignature[] NewWarnings,
    [property: JsonPropertyName("resolved_warnings")] WarningSignature[] ResolvedWarnings,
    [property: JsonPropertyName("truncated")] bool Truncated)
{
    internal ChangeGroup[] Groups { get; init; } = [];
    internal int? GroupCount { get; init; }
    internal int NewWarningCount { get; init; }
    internal int ResolvedWarningCount { get; init; }
    internal int DetailCount => AddedCount + RemovedCount + (GroupCount ?? ChangedCount) + NewWarningCount + ResolvedWarningCount;
}

internal sealed record ChangeGroup(ElementChange Change, int Count, long[] Sample);

internal sealed class SnapshotStore
{
    internal const int MaxSnapshotsPerDocument = 16;
    internal const int MaxDocuments = 20;

    // Bound retention across documents as well as per document. The weights
    // estimate managed storage, including field text and the per-row maps.
    internal const int MaxElements = 200_000, MaxValues = 750_000;
    internal const long MaxWeight = 128L << 20;
    private const long StoreWeight = 256L << 20;
    private readonly LinkedList<(ModelSnapshot Snapshot, long Weight)> history = new();
    private long weight;

    internal static long Estimate(ElementFingerprint row) =>
        512L + 2L * (row.LocationKey?.Length ?? 0) + row.MaterialIds.Length * 8L +
        row.Parameters.Sum(p => 64L + 2L * (p.Value?.Length ?? 0));

    internal void Add(ModelSnapshot snapshot)
    {
        long size = snapshot.Elements.Values.Sum(Estimate)
            + snapshot.Warnings.Sum(w => 128L + 2L * w.Description.Length + 8L * w.ElementIds.Length);
        if (size > MaxWeight)
            throw new ArgumentException("Snapshot is too large. Capture fewer fields or split the scope.");
        lock (history)
        {
            void Remove(LinkedListNode<(ModelSnapshot Snapshot, long Weight)> node)
            {
                weight -= node.Value.Weight;
                history.Remove(node);
            }
            int count = history.Count(p => p.Snapshot.DocumentId == snapshot.DocumentId);
            if (count == 0 && history.Select(p => p.Snapshot.DocumentId).Distinct().Count() >= MaxDocuments)
                Release(history.First!.Value.Snapshot.DocumentId);
            if (count >= MaxSnapshotsPerDocument)
            {
                var node = history.First!;
                while (node.Value.Snapshot.DocumentId != snapshot.DocumentId) node = node.Next!;
                Remove(node);
            }
            while (weight + size > StoreWeight) Remove(history.First!);
            history.AddLast((snapshot, size));
            weight += size;
        }
    }

    internal void Release(string documentId)
    {
        lock (history)
        {
            for (var node = history.First; node != null;)
            {
                var next = node.Next;
                if (node.Value.Snapshot.DocumentId == documentId)
                {
                    weight -= node.Value.Weight;
                    history.Remove(node);
                }
                node = next;
            }
        }
    }

    internal ModelSnapshot[] List(string documentId, Guid owner)
    {
        lock (history)
            return history.Reverse().Select(p => p.Snapshot)
                .Where(s => s.DocumentId == documentId && (s.Owner == owner || s.Shared)).ToArray();
    }

    internal ModelSnapshot? Get(string documentId, string snapshotId)
    {
        lock (history)
            return history.Reverse().Select(p => p.Snapshot)
                .FirstOrDefault(s => s.DocumentId == documentId && s.SnapshotId == snapshotId);
    }

    // The diff and the later element query must compare the same recorded fields.
    internal static IEnumerable<ChangedElement> Changes(ModelSnapshot before,
        Dictionary<long, ElementFingerprint> afterElements)
    {
        foreach (long id in before.Elements.Keys.Where(afterElements.ContainsKey).Order())
        {
            var prior = before.Elements[id];
            var current = afterElements[id];
            var changes = new List<ElementChange>();
            if (prior.UniqueId != current.UniqueId)
                changes.Add(new("unique_id", prior.UniqueId, current.UniqueId));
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
                yield return new ChangedElement(id, current.Category ?? prior.Category, changes.ToArray());
        }
    }

    internal static ModelStateDiff Diff(ModelSnapshot before, Dictionary<long, ElementFingerprint> afterElements,
        WarningSignature[] afterWarnings, HashSet<long>? allowedChangedIds, int maxDiffs, int offset = 0, bool groupChanges = false)
    {
        var added = afterElements.Keys.Where(id => !before.Elements.ContainsKey(id)).Order().ToList();
        var removed = before.Elements.Keys.Where(id => !afterElements.ContainsKey(id)).Order().ToList();
        var changed = Changes(before, afterElements).ToList();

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
        // The page covers additions, removals, changes, then warning deltas.
        // All counts and policy checks use the full population.
        int skip = offset, budget = Math.Max(1, maxDiffs);
        bool truncated = offset > 0;
        T[] Page<T>(IReadOnlyList<T> items)
        {
            var start = Math.Min(skip, items.Count);
            skip -= start;
            int size = Math.Min(budget, items.Count - start);
            budget -= size;
            truncated |= start + size < items.Count;
            return items.Skip(start).Take(size).ToArray();
        }

        var addedOut = Page(added);
        var removedOut = Page(removed);
        ChangeGroup[] groups = [];
        int? groupCount = null;
        if (groupChanges)
        {
            // Keep counts and a small sample per exact tuple. One element may
            // contribute once to each of several different fields.
            var counts = new Dictionary<ElementChange, (int Count, List<long> Sample)>();
            foreach (var item in changed)
            {
                foreach (var change in item.Changes)
                {
                    if (!counts.TryGetValue(change, out var row)) row = (0, []);
                    if (row.Sample.Count < 5) row.Sample.Add(item.ElementId);
                    counts[change] = (row.Count + 1, row.Sample);
                }
            }
            groupCount = counts.Count;
            // First occurrence is stable: Changes visits elements and fields in order.
            groups = Page(counts.OrderByDescending(p => p.Value.Count).ThenBy(p => p.Value.Sample[0])
                .ThenBy(p => p.Key.Field, StringComparer.Ordinal).ToArray())
                .Select(p => new ChangeGroup(p.Key, p.Value.Count, p.Value.Sample.ToArray())).ToArray();
        }
        ChangedElement[] changedOut = groupChanges ? [] : Page(changed);
        var newWarningsOut = Page(newWarnings);
        var resolvedWarningsOut = Page(resolvedWarnings);
        return new ModelStateDiff(
            unchanged, added.Count, removed.Count, changed.Count,
            addedOut, removedOut, changedOut, unexpected.ToArray(), unexpected.Count,
            newWarningsOut, resolvedWarningsOut, truncated)
        {
            Groups = groups, GroupCount = groupCount,
            NewWarningCount = newWarnings.Length, ResolvedWarningCount = resolvedWarnings.Length
        };
    }
}
