using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

// Captured-scope result of one pass. Verified holds the elements whose captured
// fields matched the expectation.
internal sealed record EditCheck(HashSet<long> Added, HashSet<long> Verified, HashSet<long> Removed,
    int Entered, int Left, string[] TypeOwned, bool Unrecorded, string[] ChangedFields);

// What the records of the edit itself show beyond the captured fields.
internal sealed record RecordDelta(bool Complete, int OtherCount, object[] Other, int UnmeasuredCount, long[] Unmeasured, long[] Accepted, long[] Unreadable, int NoFieldChange);

internal static partial class ModelTools
{
    private const int MaxInspectedRecords = 2000;

    private static EditExpectation? Expectation(BimSession session, JsonElement args, ModelSnapshot snapshot,
        CancellationToken token)
    {
        if (!args.TryGetProperty("expect", out var expected)) return null;
        HashSet<long>? ids = expected.TryGetProperty("changed_handle", out var handle)
            ? session.ResolveSet(handle, token).Select(id => id.Value).ToHashSet()
            : expected.TryGetProperty("changed_ids", out _) ? Ids(expected, "changed_ids").ToHashSet() : null;
        HashSet<long>? gone = expected.TryGetProperty("removed_ids", out _) ? Ids(expected, "removed_ids").ToHashSet() : null;
        if (ids != null && gone != null && ids.Overlaps(gone))
            throw new ArgumentException("An element cannot be both changed and removed.");
        if (ids != null && !ids.IsSubsetOf(snapshot.Elements.Keys) || gone != null && !gone.IsSubsetOf(snapshot.Elements.Keys))
            throw new ArgumentException("The expected IDs must all be in this snapshot.");
        int count = Number(expected, "changed_count", ids?.Count ?? 0);
        int removed = Number(expected, "removed_count", gone?.Count ?? 0);
        int added = Number(expected, "added_count", 0);
        if (ids != null && count != ids.Count || gone != null && removed != gone.Count || (long)count + removed > snapshot.Elements.Count)
            throw new ArgumentException("Expected count does not match the requested set or exceeds the snapshot.");
        if (snapshot.Elements.Count == 0 && added == 0)
            throw new ArgumentException("A guarded snapshot needs at least one element or a positive added_count.");
        if (count > 0 && Flag(expected, "strict_records") && !expected.TryGetProperty("values", out _))
            throw new ArgumentException("For strict_records, list the expected fields and final values in expect.values.");
        Dictionary<string, string?>? values = null;
        if (expected.TryGetProperty("values", out var fields))
        {
            if (count == 0) throw new ArgumentException("For values, provide changed_ids, changed_handle or a positive changed_count.");
            values = fields.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString(), StringComparer.Ordinal);
            foreach (string field in values.Keys)
            {
                if (field == "type_id" || field == "materials" && snapshot.IncludeMaterials ||
                    field == "location" && snapshot.IncludeLocations ||
                    field.StartsWith("parameter:", StringComparison.Ordinal) && snapshot.ParameterNames.Contains(field[10..])) continue;
                throw new ArgumentException("Each expected field must be captured. Use parameter:NAME, type_id, materials or location.");
            }
            // Such an element cannot be reported as changed. Say so before any edit runs.
            var done = ids?.Where(id => values.Any(v => Captured(snapshot.Elements[id], v.Key) == v.Value)).Order().ToArray() ?? [];
            if (done.Length != 0)
                throw new ArgumentException($"{done.Length} expected elements already have at least one requested final value. Leave them out of the expected set: [{string.Join(", ", done.Take(5))}].");
        }
        return new(count, added, removed, ids, values, Flag(expected, "strict_records"))
        {
            RemovedIds = gone, IgnoredRecords = Ids(expected, "ignore_record_ids").ToHashSet()
        };
    }

    private static string? Captured(ElementFingerprint item, string field) => field switch
    {
        "type_id" => item.TypeId?.ToString(CultureInfo.InvariantCulture),
        "location" => item.LocationKey,
        "materials" => string.Join(",", item.MaterialIds),
        _ => item.Parameters.GetValueOrDefault(field[10..])
    };

    // Recheck the captured fields before either pass. A previously changed
    // value cannot satisfy a check on behalf of the proposed operation.
    internal static ModelSnapshot? BeginVerification(BimSession session, JsonElement args,
        WarningSignature[] warnings, CancellationToken token, ModelSnapshot? kept = null)
    {
        if (!args.TryGetProperty("verify_snapshot_id", out var id)) return null;
        var doc = session.Document;
        // The preview holds its own baseline. Other clients can push it out of
        // the shared store while a person reviews the edit.
        var snapshot = kept ?? Snapshots.Get(DocumentId(doc), id.GetString()!)
            ?? throw new ArgumentException($"Unknown or expired verify_snapshot_id. Each document keeps up to {SnapshotStore.MaxSnapshotsPerDocument} recent snapshots within the memory limit. Capture the baseline again.");
        if (snapshot.Expect == null) throw new ArgumentException("That snapshot has no expect. Capture the baseline again with expect.");
        if (snapshot.Owner != session.SnapshotOwner)
            throw new ArgumentException("That snapshot belongs to another connection. Capture the baseline on this one.");
        var prior = SnapshotStore.Diff(snapshot, CurrentState(doc, snapshot, token),
            snapshot.IncludeWarnings ? warnings : [], null, 1);
        if (!prior.Unchanged)
            throw new InvalidOperationException("The recorded scope changed before the edit. Nothing ran. Inspect diff_model_state and capture a new baseline.");
        return snapshot;
    }

    // This runs after regeneration, while the entire transaction group can
    // still roll back. Check membership first so a stray element is named as such.
    internal static EditCheck? VerifyEdit(Document doc, ModelSnapshot? snapshot, ScriptEdits edits,
        int newWarnings, bool unrecorded, CancellationToken token)
    {
        if (snapshot?.Expect is not { } expect) return null;
        var after = CurrentState(doc, snapshot, token);
        var added = after.Keys.Except(snapshot.Elements.Keys).ToHashSet();
        var removed = snapshot.Elements.Keys.Except(after.Keys).ToHashSet();
        var changes = SnapshotStore.Changes(snapshot, after).ToArray();
        var changed = changes.Select(c => c.ElementId).ToHashSet();
        RequireSet("changed", expect.Ids, changed);
        RequireSet("removed", expect.RemovedIds, removed);
        if (added.Count != expect.Added || changed.Count != expect.Changed || removed.Count != expect.Removed)
            FailCheck($"Expected {expect.Added} added, {expect.Changed} changed, {expect.Removed} removed in the snapshot. Measured {added.Count}, {changed.Count}, {removed.Count}.");
        var typeOwned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in changes)
        {
            token.ThrowIfCancellationRequested();
            var actual = item.Changes.ToDictionary(c => c.Field, StringComparer.Ordinal);
            if (actual.ContainsKey("unique_id")) FailCheck($"Revit replaced element {item.ElementId}.");
            if (expect.Values is not { } values) continue;
            var element = doc.GetElement(new ElementId(item.ElementId))!;
            foreach (var (field, target) in values)
            {
                Parameter? parameter = null;
                if (field.StartsWith("parameter:", StringComparison.Ordinal))
                {
                    // A missing parameter and an empty parameter both display as null.
                    var found = FindParameter(element, field[10..]);
                    if (found.Count == 0 && doc.GetElement(element.GetTypeId()) is ElementType type)
                    {
                        found = FindParameter(type, field[10..]);
                        if (found.Count == 1) typeOwned.Add(field);
                    }
                    if (found.Count != 1) FailCheck($"Expected one {field} on element {item.ElementId}. Found {found.Count}.");
                    parameter = found[0];
                }
                if (!actual.Remove(field, out var change)) FailCheck($"Element {item.ElementId} changed, but {field} did not.");
                if (!Reached(parameter, change!.After, target))
                    FailCheck($"Element {item.ElementId} {field}: expected {Quote(target)}, measured {Quote(change.After)}.");
            }
            if (actual.Values.FirstOrDefault() is { } extra)
                FailCheck($"Element {item.ElementId} also changed {extra.Field} from {Quote(extra.Before)} to {Quote(extra.After)}.");
        }
        if (expect.RemovedIds != null && removed.Except(edits.Deleted).Any())
            FailCheck("A requested deletion only left the captured scope. Use removed_count for a change to view membership.");
        if (newWarnings != 0) FailCheck($"Revit introduced {newWarnings} warnings.");
        if (typeOwned.Count > 0 && expect.StrictRecords)
            FailCheck($"This change affects a type ({string.Join(", ", typeOwned.Take(3))}) and may affect other instances. Capture the type itself.");
        if (unrecorded && expect.StrictRecords) FailCheck("The edit also changes project data that Revit does not report as elements, such as a workset.");
        return new(added, changed, removed, added.Except(edits.Created).Count(), removed.Except(edits.Deleted).Count(),
            [.. typeOwned.Order(StringComparer.Ordinal)], unrecorded,
            [.. changes.SelectMany(c => c.Changes).Select(c => c.Field).Distinct().Order(StringComparer.Ordinal)]);

        static void RequireSet(string kind, HashSet<long>? wanted, HashSet<long> actual)
        {
            if (wanted != null && !wanted.SetEquals(actual))
                FailCheck($"Wrong {kind} set. Missing [{string.Join(", ", wanted.Except(actual).Order().Take(5))}], unexpected [{string.Join(", ", actual.Except(wanted).Order().Take(5))}].");
        }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void FailCheck(string reason) => throw new InvalidOperationException($"Edit verification failed. {reason} Rolled back.");
    private static string Quote(string? text) => text == null ? "blank" : $"\"{(text.Length > 80 ? text[..80] + "..." : text)}\"";

    // Use the same tolerance and blank rule as the parameter writer's readback.
    private static bool Reached(Parameter? parameter, string? actual, string? expected)
    {
        if (actual == expected) return true;
        return parameter?.StorageType switch
        {
            StorageType.Double => double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out double a) &&
                double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out double b) && SameValue(a, b),
            StorageType.String => string.IsNullOrEmpty(actual) && string.IsNullOrEmpty(expected),
            _ => false
        };
    }

    // Read every own field of just the records Revit reported. The cost follows
    // the size of the edit, not the size of the snapshot.
    internal static Dictionary<long, Dictionary<string, string?>>? RecordState(Document doc, ModelSnapshot? snapshot,
        ScriptEdits edits, CancellationToken token)
    {
        if (snapshot?.Expect == null || edits.Changed.Length > MaxInspectedRecords) return null;
        // New elements can get different IDs when the edit runs again.
        var created = edits.Created.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var rows = new Dictionary<long, Dictionary<string, string?>>();
        long fields = 0, characters = 0;
        foreach (long id in edits.Changed)
        {
            token.ThrowIfCancellationRequested();
            Dictionary<string, string?> row;
            try { row = OwnFields(doc.GetElement(new ElementId(id)), created); }
            // Some internal records refuse ordinary reads. Do not count those as measured.
            catch (Autodesk.Revit.Exceptions.ApplicationException) { row = []; }
            fields += row.Count;
            characters += row.Sum(p => (long)p.Key.Length + (p.Value?.Length ?? 0));
            if (fields > 250_000 || characters > 8_000_000) return null;
            rows.Add(id, row);
        }
        return rows;
    }

    private static Dictionary<string, string?> OwnFields(Element? element, Dictionary<long, int> created)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (element == null) return fields;
        string? Stable(long? id) => id == null ? null : created.TryGetValue(id.Value, out int index)
            ? $"created:{index}" : id.Value.ToString(CultureInfo.InvariantCulture);
        fields["type_id"] = Stable(IdValue(element.GetTypeId()));
        fields["location"] = LocationKey(element);
        fields["pinned"] = element.Pinned ? "true" : "false";
        fields["materials"] = string.Join(",", MaterialIds(element).Select(id => Stable(id)));
        if (element is FamilyInstance family)
            fields["orientation"] = $"hand_flipped={family.HandFlipped}, facing_flipped={family.FacingFlipped}, mirrored={family.Mirrored}";
        foreach (Parameter p in element.Parameters)
        {
            // Borrowing an element for any edit fills this in on a workshared model.
            if (p.Id.Value == (long)BuiltInParameter.EDITED_BY) continue;
            fields[$"id:{p.Id.Value}"] = p.StorageType == StorageType.ElementId && p.HasValue
                ? Stable(p.AsElementId().Value) : ParameterText(p);
        }
        return fields;
    }

    // The commit must reproduce every field the reviewer saw, captured or not.
    internal static void RequireSameRecords(Dictionary<long, Dictionary<string, string?>>? preview,
        Dictionary<long, Dictionary<string, string?>>? current)
    {
        if ((preview == null) != (current == null)) FailCheck("The set of measurable records changed since preview.");
        if (preview == null || current == null) return;
        foreach (var (id, fields) in current)
            foreach (string field in fields.Keys.Union(preview[id].Keys))
                if (fields.GetValueOrDefault(field) != preview[id].GetValueOrDefault(field))
                    FailCheck($"Element {id} {field} measured {Quote(preview[id].GetValueOrDefault(field))} in the preview and {Quote(fields.GetValueOrDefault(field))} now.");
    }

    // Call after the preview rolled back. The document again holds the values
    // before the edit, so the same reads give an exact delta for every record.
    internal static RecordDelta MeasureRecords(Document doc, ModelSnapshot snapshot, EditCheck check, ScriptEdits edits,
        Dictionary<long, Dictionary<string, string?>>? after, CancellationToken token)
    {
        var expect = snapshot.Expect!;
        var before = after == null ? null : RecordState(doc, snapshot, edits, token);
        var other = new Dictionary<string, (int Count, List<long> Sample, string? Before, string? After)>(StringComparer.Ordinal);
        var unreadable = new List<long>();
        int noFieldChange = 0;
        var unmeasured = edits.Created.Where(id => !check.Added.Contains(id))
            .Concat(edits.Deleted.Where(id => !check.Removed.Contains(id))).ToList();
        if (before == null) unmeasured.AddRange(edits.Changed);
        else foreach (long id in edits.Changed)
        {
            token.ThrowIfCancellationRequested();
            if (before[id].Count == 0 || after![id].Count == 0)
            {
                unreadable.Add(id);
                unmeasured.Add(id);
                continue;
            }
            var fields = after[id].Keys.Union(before[id].Keys)
                .Where(k => after[id].GetValueOrDefault(k) != before[id].GetValueOrDefault(k)).ToHashSet(StringComparer.Ordinal);
            if (check.Verified.Contains(id)) fields.ExceptWith(CapturedKeys(doc.GetElement(new ElementId(id))!, snapshot));
            else if (fields.Count == 0)
            {
                // Revit can regenerate a neighbour without a measurable change.
                // Keep strict mode conservative and distinguish this in review.
                noFieldChange++;
                unmeasured.Add(id);
            }
            foreach (string field in fields)
            {
                var row = other.TryGetValue(field, out var known) ? known : (0, [], before[id].GetValueOrDefault(field), after[id].GetValueOrDefault(field));
                if (row.Sample.Count < 5) row.Sample.Add(id);
                other[field] = row with { Count = row.Count + 1 };
            }
        }
        var groups = other.OrderByDescending(p => p.Value.Count).ThenBy(p => p.Key, StringComparer.Ordinal).ToArray();
        if (expect.StrictRecords)
        {
            if (before == null) FailCheck($"strict_records requires at most {MaxInspectedRecords} modified records, 250,000 fields and 8 million characters. Split the edit.");
            if (unreadable.Count != 0)
                FailCheck($"Could not inspect {unreadable.Count} modified records before and after the edit. IDs include {string.Join(", ", unreadable.Take(5))}. Unreadable records cannot be ignored.");
            if (groups.Length != 0)
                FailCheck($"Unexpected changes in {groups.Length} additional field(s). {Label(groups[0].Key, groups[0].Value.Sample[0])} on [{string.Join(", ", groups[0].Value.Sample)}] went from {Quote(groups[0].Value.Before)} to {Quote(groups[0].Value.After)}.");
            var unknown = unmeasured.Where(id => !expect.IgnoredRecords.Contains(id) ||
                !before.ContainsKey(id) || check.Verified.Contains(id)).ToArray();
            if (unknown.Length != 0)
            {
                string records = unknown.Length <= 5 ? string.Join("; ", unknown.Select(Describe))
                    : string.Join(", ", unknown.Take(BimCatalog.MaxIgnoredRecordIds));
                string next = unknown.Length > BimCatalog.MaxIgnoredRecordIds
                    ? $"Only the first {BimCatalog.MaxIgnoredRecordIds} are listed. Split the edit."
                    : unknown.Any(id => !before.ContainsKey(id))
                        ? "A creation or deletion outside the snapshot cannot be ignored. Check the scope."
                        : "Inspect these IDs before including known secondary records in ignore_record_ids.";
                FailCheck($"{unknown.Length} Revit records have no measured change: {records}. {next}");
            }
        }
        return new(before != null, groups.Length, groups.Take(5).Select(p => (object)new
        {
            field = Label(p.Key, p.Value.Sample[0]), key = p.Key, count = p.Value.Count, sample_ids = p.Value.Sample,
            sample_before = Abbreviate(p.Value.Before), sample_after = Abbreviate(p.Value.After)
        }).ToArray(), unmeasured.Count, unmeasured.Take(BimCatalog.MaxIgnoredRecordIds).ToArray(),
            unmeasured.Intersect(expect.IgnoredRecords).ToArray(), unreadable.ToArray(), noFieldChange);

        static string? Abbreviate(string? value) => value is { Length: > 80 } ? value[..80] + "..." : value;

        string Label(string key, long id) => !key.StartsWith("id:", StringComparison.Ordinal) ? key :
            doc.GetElement(new ElementId(id))?.Parameters.Cast<Parameter>().FirstOrDefault(p => $"id:{p.Id.Value}" == key)?.Definition.Name ?? key;
        string Describe(long id) => doc.GetElement(new ElementId(id)) is { } e
            ? $"{id} {e.GetType().Name} {e.Category?.Name ?? "no category"} \"{e.Name}\"" : $"{id} new";
    }

    // Only own fields count here. A value read from the type belongs to the type's record.
    private static HashSet<string> CapturedKeys(Element element, ModelSnapshot snapshot)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { "type_id" };
        if (snapshot.IncludeLocations) keys.Add("location");
        if (snapshot.IncludeMaterials) keys.Add("materials");
        foreach (string name in snapshot.ParameterNames)
            foreach (var p in FindParameter(element, name)) keys.Add($"id:{p.Id.Value}");
        return keys;
    }

    internal static object Verification(ModelSnapshot snapshot, EditCheck check, RecordDelta delta) => new
    {
        snapshot_id = snapshot.SnapshotId, scope = "recorded_fields", added = check.Added.Count, changed = check.Verified.Count, removed = check.Removed.Count,
        entered_scope = check.Entered, left_scope = check.Left,
        exact_ids = snapshot.Expect!.Ids != null, removed_ids_exact = snapshot.Expect.RemovedIds != null,
        strict_records = snapshot.Expect.StrictRecords, checked_values = snapshot.Expect.Values?.Keys, type_owned_values = check.TypeOwned,
        changed_fields = check.ChangedFields, unrecorded_change = check.Unrecorded,
        records_inspected = delta.Complete && delta.Unreadable.Length == 0,
        unreadable_record_count = delta.Unreadable.Length, unreadable_record_ids = delta.Unreadable.Take(BimCatalog.MaxIgnoredRecordIds),
        unreadable_record_ids_truncated = delta.Unreadable.Length > BimCatalog.MaxIgnoredRecordIds,
        other_change_count = delta.OtherCount, other_changes = delta.Other,
        unverified_record_count = delta.UnmeasuredCount, unverified_record_ids = delta.Unmeasured,
        no_measured_change_count = delta.NoFieldChange,
        unverified_record_ids_truncated = delta.UnmeasuredCount > delta.Unmeasured.Length, ignored_record_ids = delta.Accepted
    };
}
