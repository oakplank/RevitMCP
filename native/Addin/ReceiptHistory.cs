using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace RevitMCP.Addin;

// Opt-in per saved local file. A receipt records an observed commit. Even a
// matching saved sample cannot prove the original values are still current.
internal sealed class ReceiptHistory
{
    private const int Format = 2, MaxReceipts = 50, MaxIds = 20, MaxBytes = 512 * 1024;

    // Saved: digest of Element.VersionGuid right after the first save that held the commit.
    private sealed record Item(long Id, string? Identity, string? Saved = null);
    private sealed record Receipt(string Id, string Operation, DateTimeOffset Utc, string? PreviewKey,
        int Created, int Changed, int Deleted, int NewWarnings, Item[] Added, Item[] Modified, long[] Removed,
        string Session, int? SaveNumber = null, string? SaveVersion = null, bool Undone = false, string[]? Steps = null, string? Approval = null);
    private sealed record Log<T>(int Format, string Key, DateTimeOffset Since, DateTimeOffset? Gap, T[] Entries);

    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 12 };
    private static readonly string Folder = Path.Combine(
        Path.GetDirectoryName(typeof(ReceiptHistory).Assembly.Location)!, "History");
    private static readonly HashSet<string> errors = [];
    private static readonly Dictionary<string, List<Receipt>> unwritten = [];
    private readonly string key, file;

    private ReceiptHistory(string key)
    {
        this.key = key;
        file = Path.Combine(Folder, key + ".json");
    }

    internal bool Enabled => File.Exists(file);
    internal bool HadError => errors.Contains(key);
    // The session window calls this when it opens, so it never claims that a damaged log is healthy.
    internal bool HasGap()
    {
        try { return Enabled && Load().Gap != null; }
        catch (Exception) { return true; }
    }

    internal bool CanRecord { get; private init; }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    // Enough to compare a sample. Keeps the larger rows below the previous file size.
    private static string Short(string text) => Digest(text)[..24];

    internal static ReceiptHistory? For(Document? doc) => Locate(doc, forRemoval: false);
    internal static ReceiptHistory? ForSession(Document? doc) => Locate(doc, forRemoval: true);

    private static ReceiptHistory? Locate(Document? doc, bool forRemoval)
    {
        try
        {
            if (doc == null || !doc.IsValidObject || doc.IsLinked || doc.IsFamilyDocument || doc.IsModelInCloud ||
                string.IsNullOrWhiteSpace(doc.PathName) || !Path.IsPathFullyQualified(doc.PathName) ||
                doc.CreationGUID == Guid.Empty) return null;
            var path = Path.GetFullPath(doc.PathName);
            bool local = !doc.IsWorkshared && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
                new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed;
            if (!local && !forRemoval) return null;
            var store = new ReceiptHistory(Digest($"{Target.Year}|{doc.CreationGUID:N}|{path.ToUpperInvariant()}"))
            {
                CanRecord = local
            };
            return local || store.Enabled ? store : null;
        }
        catch (Exception) { return null; } // Unsupported paths must not affect edits.
    }

    internal void Enable()
    {
        if (!CanRecord) throw new InvalidOperationException("Local history is unavailable for this project.");
        if (!Enabled) Update(log => log, create: true);
    }

    internal void Forget()
    {
        using var guard = Acquire();
        try
        {
            // The log first, then crash leftovers and a file that was set aside.
            File.Delete(file);
            File.Delete(file + ".bad");
            if (Directory.Exists(Folder))
                foreach (var temp in Directory.EnumerateFiles(Folder, key + ".json.*.tmp"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(temp)[(key.Length + 6)..], "N", out _))
                        File.Delete(temp);
            errors.Remove(key);
            unwritten.Remove(key);
        }
        finally { guard.ReleaseMutex(); }
    }

    private Mutex Acquire()
    {
        var mutex = new Mutex(false, @"Local\RevitMCP.Receipts." + key);
        try
        {
            if (mutex.WaitOne(100)) return mutex;
        }
        catch (AbandonedMutexException) { return mutex; }
        mutex.Dispose();
        throw new IOException("The local history is busy.");
    }

    private Log<Receipt> Fresh(DateTimeOffset? gap) => new(Format, key, DateTimeOffset.UtcNow, gap, []);

    // A second Revit process can forget this log and start another one while
    // a file lock delays a write here. Never merge the previous recording.
    private IEnumerable<Receipt> Entries(Log<Receipt> log)
    {
        if (!unwritten.TryGetValue(key, out var pending)) return log.Entries;
        pending.RemoveAll(row => row.Utc < log.Since);
        if (pending.Count == 0)
        {
            unwritten.Remove(key);
            errors.Remove(key);
            return log.Entries;
        }
        return pending.Concat(log.Entries).DistinctBy(row => row.Id).Take(MaxReceipts);
    }

    private Log<Receipt> Load()
    {
        using var guard = Acquire();
        try { return Read(out _); }
        finally { guard.ReleaseMutex(); }
    }

    // One bad row costs that row. A bad file costs the older rows, not the recording.
    private Log<Receipt> Read(out bool damaged)
    {
        byte[] data;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            data = new byte[Math.Min(stream.Length, MaxBytes + 1)];
            stream.ReadExactly(data);
        }
        damaged = false;
        try
        {
            var log = data.Length > MaxBytes ? null : JsonSerializer.Deserialize<Log<JsonElement>>(data, Json);
            if (log is { Entries: not null } && log.Format == Format && log.Key == key)
            {
                var rows = log.Entries.Select(Row).ToArray();
                return new(Format, key, log.Since, rows.Contains(null) ? DateTimeOffset.UtcNow : log.Gap,
                    rows.OfType<Receipt>().Take(MaxReceipts).ToArray());
            }
        }
        catch (JsonException) { }
        damaged = true;
        return Fresh(DateTimeOffset.UtcNow);
    }

    private static Receipt? Row(JsonElement item)
    {
        static bool Valid(Item[]? items) => items is { Length: <= MaxIds } &&
            items.All(i => i is { Id: > 0 } && i.Identity is null or { Length: 24 } && i.Saved is null or { Length: 24 });
        try
        {
            var r = item.Deserialize<Receipt>(Json);
            return r is { Operation.Length: > 0 and <= 100, Session.Length: 24, Removed.Length: <= MaxIds, Created: >= 0, Changed: >= 0, Deleted: >= 0, NewWarnings: >= 0 } &&
                r.PreviewKey is null or { Length: 64 } && r.SaveVersion is null or { Length: 64 } &&
                (r.Steps == null || r.Steps.Length <= 64 && r.Steps.All(s => s is { Length: > 0 and <= 100 })) &&
                Valid(r.Added) && Valid(r.Modified) &&
                Guid.TryParseExact(r.Id, "N", out _) ? r : null;
        }
        catch (JsonException) { return null; }
    }

    private void Update(Func<Log<Receipt>, Log<Receipt>> change, bool create = false, DateTimeOffset? currentEdit = null)
    {
        using var guard = Acquire();
        try
        {
            if (create == Enabled) return;
            bool damaged = false;
            var log = create ? Fresh(null) : Read(out damaged);
            // A damaged file has lost its start time. Retain only the current
            // commit on recovery, never a pending edit of unknown origin.
            if (damaged && currentEdit is { } now) log = log with { Since = now };
            log = change(log);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(log, Json);
            if (bytes.Length > MaxBytes) throw new InvalidDataException();
            Directory.CreateDirectory(Folder);
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    writer.Write(bytes);
                    writer.Flush(true); // The rename must never become durable before the content.
                }
                if (damaged && !File.Exists(file + ".bad") && new FileInfo(file).Length <= MaxBytes) File.Copy(file, file + ".bad", overwrite: false);
                for (int wait = 10; ; wait *= 2)
                {
                    try { File.Move(temp, file, overwrite: !create); break; }
                    catch (Exception e) when (wait <= 40 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(wait); }
                }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            errors.Remove(key);
        }
        finally { guard.ReleaseMutex(); }
    }

    internal static void Record(Document doc, CommitReceipt receipt)
    {
        ReceiptHistory? store = null;
        try
        {
            store = For(doc);
            if (store?.Enabled != true) return;
            var steps = receipt.Steps?.EnumerateArray().ToArray() ?? [];
            var primary = steps.Select(s => s.GetProperty("result_id"))
                .Where(id => id.ValueKind == JsonValueKind.Number).Select(id => id.GetInt64()).ToHashSet();
            Item[] Sample(long[] ids) => ids.OrderByDescending(primary.Contains).Take(MaxIds).Select(id =>
                new Item(id, doc.GetElement(new ElementId(id)) is { } e ? Short(e.UniqueId) : null)).ToArray();
            var row = new Receipt(receipt.ReceiptId, receipt.Operation, DateTimeOffset.Parse(receipt.TimestampUtc, CultureInfo.InvariantCulture),
                receipt.PreviewToken == null ? null : Digest(receipt.PreviewToken),
                receipt.CreatedCount, receipt.ChangedCount, receipt.DeletedCount, receipt.NewWarnings.Length,
                Sample(receipt.CreatedIds), Sample(receipt.ChangedIds), receipt.DeletedIds.Take(MaxIds).ToArray(),
                Short(receipt.DocumentId), Steps: steps.Length == 0 ? null :
                    steps.Select(s => s.GetProperty("operation").GetString()!).ToArray(), Approval: receipt.Approval);
            // Keep the row until a write succeeds. The next commit or save tries again.
            if (!unwritten.TryGetValue(store.key, out var late)) unwritten[store.key] = late = [];
            late.Insert(0, row);
            if (late.Count > MaxReceipts) late.RemoveAt(MaxReceipts);
            store.Update(log => log with { Entries = store.Entries(log).ToArray() }, currentEdit: row.Utc);
            unwritten.Remove(store.key);
        }
        catch (Exception) { if (store != null) errors.Add(store.key); } // The edit is already committed.
    }

    private static (int Number, string Version) FileVersion(Document doc)
    {
        using var version = Document.GetDocumentVersion(doc);
        return (version.NumberOfSaves, Digest($"{version.VersionGUID:N}|{version.NumberOfSaves}"));
    }

    private static string? ElementVersion(Element e)
    {
        try { return Short(e.VersionGuid.ToString("N")); }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return null; }
    }

    internal static void Saved(object? sender, DocumentSavedEventArgs args) => Stamp(args.Document, args.Status);

    // Save As, Compact and a first save raise this event instead of DocumentSaved.
    internal static void SavedAs(object? sender, DocumentSavedAsEventArgs args) => Stamp(args.Document, args.Status);

    private static void Stamp(Document? doc, RevitAPIEventStatus status)
    {
        ReceiptHistory? store = null;
        try
        {
            if (doc == null || status != RevitAPIEventStatus.Succeeded) return;
            store = For(doc);
            if (store?.Enabled != true) return;
            var (number, version) = FileVersion(doc);
            string document = ModelTools.DocumentId(doc);
            string session = Short(document);
            var undone = Undone(document);
            Item[] Seal(Item[] items) => items.Select(i => doc.GetElement(new ElementId(i.Id)) is { } e
                ? i with { Saved = ElementVersion(e) } : i).ToArray();
            Receipt Next(Receipt r) => r.Session != session || r.SaveNumber != null && !r.Undone && !undone.Contains(r.Id) ? r :
                undone.Contains(r.Id) ? r with { Undone = true } : r with
                {
                    Undone = false, SaveNumber = number, SaveVersion = version, Added = Seal(r.Added), Modified = Seal(r.Modified)
                };
            store.Update(log => log with { Entries = store.Entries(log).Select(Next).ToArray() });
            unwritten.Remove(store.key);
        }
        catch (Exception) { if (store != null) errors.Add(store.key); }
    }

    private static HashSet<string> Undone(string document) => ModelTools.Journal.Query(document)
        .Where(r => r.UndoOrder > 0).Select(r => r.ReceiptId).ToHashSet();

    internal static object Query(Document doc, JsonElement args)
    {
        var store = For(doc);
        if (store?.Enabled != true)
            return new { status = store == null ? "unavailable" : "disabled", receipts = Array.Empty<object>(),
                hint = "Local history is opt-in from RevitMCP Session for a saved, non-workshared, local project. Use kind=commits for this open document." };
        Log<Receipt> log;
        try { log = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Cannot read local history now. Try once more, or inspect the model and current journal. Never replay a lost edit.");
        }
        var (number, version) = FileVersion(doc);
        bool clean = !doc.IsModified;
        string document = ModelTools.DocumentId(doc);
        string session = Short(document);
        var undone = Undone(document);
        // Compare the sampled elements themselves. The file version alone cannot tell an ordinary
        // later save from a restored backup, and it says nothing about an Undo before the save.
        string State(Receipt r)
        {
            if (r.Session == session ? undone.Contains(r.Id) : r.Undone) return "undo_observed";
            if (r.SaveNumber == null || r.Undone) return "no_save_observed";
            if (r.SaveNumber > number) return "newer_save_observed";
            if (!clean) return "open_model_modified";
            var samples = r.Added.Concat(r.Modified).Select(Compare).ToArray();
            if (samples.Any(s => s is "missing" or "replaced" or "differs_from_save") ||
                r.Removed.Any(id => doc.GetElement(new ElementId(id)) != null)) return "sample_differs_from_save";
            if (samples.Length > 0 && samples.All(s => s == "unchanged_since_save")) return "sample_matches_save";
            return "save_observed";
        }
        string? preview = args.TryGetProperty("preview_token", out var token) ? Digest(token.GetString()!) : null;
        bool warns = args.TryGetProperty("only_with_new_warnings", out var warnings) && warnings.GetBoolean();
        int limit = args.TryGetProperty("id_limit", out var count) ? Math.Min(count.GetInt32(), MaxIds) : 5;
        var receipts = store.Entries(log).Where(r =>
            (preview == null || preview == r.PreviewKey) &&
            (!args.TryGetProperty("receipt_id", out var id) || id.ValueEquals(r.Id)) &&
            (!args.TryGetProperty("operation", out var op) || op.ValueEquals(r.Operation)) &&
            (!warns || r.NewWarnings != 0)).ToArray();
        string Compare(Item item)
        {
            var e = doc.GetElement(new ElementId(item.Id));
            if (e == null) return "missing";
            if (item.Identity == null) return "unknown";
            if (Short(e.UniqueId) != item.Identity) return "replaced";
            // Revit defines element versions between saves only, so an edited open model proves nothing here.
            return item.Saved == null || !clean || ElementVersion(e) is not { } now ? "present" :
                now == item.Saved ? "unchanged_since_save" : "differs_from_save";
        }
        object[] Check(Item[] items) => items.Take(limit).Select(i => (object)new { element_id = i.Id, record = Compare(i) }).ToArray();
        var data = ModelTools.Page(args, "receipts", receipts, r => new
        {
            receipt_id = r.Id,
            approval = r.Approval is "document" or "trusted_session" or "automatic_house" or "once" or "sample_command" ? r.Approval : null,
            operation = r.Operation is "execute_revit_code" or "build_house" || BimCatalog.Entries.ContainsKey(r.Operation) ? r.Operation : "unknown",
            timestamp_utc = r.Utc, state = State(r),
            step_counts = r.Steps?.GroupBy(s => BimCatalog.Entries.ContainsKey(s) ? s : "unknown")
                .ToDictionary(g => g.Key, g => g.Count()),
            save_version_matches = r.SaveVersion == null ? (bool?)null : version == r.SaveVersion,
            created_count = r.Created, changed_count = r.Changed, deleted_count = r.Deleted, new_warnings_count = r.NewWarnings,
            created_sample = Check(r.Added), changed_sample = Check(r.Modified),
            deleted_sample = r.Removed.Take(limit).Select(id => new { element_id = id, record = doc.GetElement(new ElementId(id)) == null ? "absent" : "present" })
        }, 5);
        data["document_id"] = ModelTools.DocumentId(doc);
        data["recording_since_utc"] = log.Since;
        data["history_incomplete"] = log.Gap != null || store.HadError;
        data["gap_utc"] = log.Gap;
        data["scope"] = receipts.Length == 0
            ? "No matching receipt is not proof that nothing was committed. Inspect the model before acting."
            : "A sample compares with the first observed save after a commit. Values can change before that save. Check current values. Never replay a lost edit.";
        return data;
    }
}
