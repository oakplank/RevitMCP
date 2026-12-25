using System.Globalization;
using System.Text.Json;

namespace RevitMCP;

// The original JSON stays on this connection. Reading a page never calls
// Revit or replays an edit, regardless of how the tools are listed.
internal sealed class ResultPages(bool discovery = true)
{
    internal const int TextBudget = 12 * 1024;
    private const int CacheBudget = 32 * 1024 * 1024;
    private const int LifetimeMs = 10 * 60 * 1000;
    private const int Keep = 64;
    private sealed record Entry(string Id, long Accessed, int Size, bool Committed, byte[] Digest, JsonElement Value, string? Document);
    private readonly List<Entry> entries = [];
    private int size;

    internal static readonly ToolSpec Spec = new("get_result_page",
        "Read a stored reply on this connection. It preserves the original values. Check source_document_id and read the model again after edits or a project switch. Use result_id and a JSON Pointer path like /elements or /result/steps/2. Use format=keys to list object fields. For rows, select top-level fields and follow next_offset. Add format=table for columns and compact row arrays. missing_cells lists zero-based [row,column] positions on this page where null means the field was absent. A wide row or object returns field_page. Follow field_page.next_offset at field_page.path with the same fields. Read each omitted path without fields. Use limit to cap rows or fields. For an exact JSON copy, concatenate text pages with format=text. Never repeat the original edit.",
        """
        {"type":"object","properties":{
          "result_id":{"type":"string","minLength":1,"maxLength":64},
          "path":{"type":"string","maxLength":1024},
          "fields":{"type":"array","minItems":1,"maxItems":32,"items":{"type":"string","maxLength":256}},
          "offset":{"type":"integer","minimum":0,"maximum":2147483647},
          "limit":{"type":"integer","minimum":1,"maximum":2000},
          "format":{"type":"string","enum":["data","keys","text","table"]}
        },"required":["result_id"],"additionalProperties":false}
        """);

    private object Request(object input) => discovery
        ? new { tool = "revit_read", operation = Spec.Name, input }
        : new { tool = Spec.Name, input };

    private static string? Transaction(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("transaction", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() : null;

    internal JsonElement Shorten(byte[] bytes, string? sourceDocument = null)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(bytes);
        string? transaction = Transaction(root);
        string id = Remember(root, bytes, transaction == "Committed", sourceDocument);

        // Each value shown is whole and at its usual path. Anything absent is
        // listed by its JSON Pointer, or counted if the list itself is full.
        var omitted = new Dictionary<string, object>();
        int values = 8 * 1024, index = 3 * 1024 - 256, unlisted = 0;
        string? rest = null;
        static bool Charge(ref int room, int cost)
        {
            if (cost > room) return false;
            room -= cost;
            return true;
        }
        Dictionary<string, object> Copy(JsonElement source, string path)
        {
            var shown = new Dictionary<string, object>();
            foreach (var field in source.EnumerateObject()
                .OrderBy(Priority).ThenBy(p => Priority(p) <= 0 ? 0 : Length(p.Value)))
            {
                var value = field.Value;
                string at = path + "/" + field.Name.Replace("~", "~0").Replace("/", "~1");
                int length = Length(value), cost = JsonEncodedText.Encode(field.Name).EncodedUtf8Bytes.Length + 4;
                if (length <= (Priority(field) <= 0 ? 4096 : 1024) && Charge(ref values, length + cost)) { shown[field.Name] = value; continue; }
                object note = Describe(value, length);
                int listing = JsonSerializer.SerializeToUtf8Bytes(note).Length + JsonEncodedText.Encode(at).EncodedUtf8Bytes.Length + 4;
                // The start of a long error usually names the cause.
                if (Priority(field) <= 0 && value.ValueKind == JsonValueKind.String && values >= 4096 + cost && Charge(ref index, listing + 16))
                {
                    string head = Head(value.GetString()!);
                    shown[field.Name] = head;
                    Charge(ref values, cost + JsonEncodedText.Encode(head).EncodedUtf8Bytes.Length);
                    omitted[at] = new { json_bytes = length, shown = "start" };
                }
                // Warnings, conflicts and skipped items are inside result. Never
                // show an empty object or sample a large dictionary by value size.
                else if (path == "" && value.ValueKind == JsonValueKind.Object && values > 2048 &&
                    value.EnumerateObject().Take(65).Count() <= 64 &&
                    value.EnumerateObject().Any(p => Length(p.Value) <= 1024 && p.Name.Length <= 128) && Charge(ref values, cost + 2))
                    shown[field.Name] = Copy(value, at);
                // Never spend more on a listing than the value itself needs.
                else if (length > listing && Charge(ref index, listing)) omitted[at] = note;
                else { unlisted++; rest = rest == null || rest == path ? path : ""; }
            }
            return shown;
        }
        var summary = Copy(root, "");
        // Source paging and cached paging have independent cursors. In a
        // partial reply has_more=false only means Revit returned its last page.
        summary["partial"] = true;
        // Show changes before long ID lists. All omitted paths remain available.
        var paths = omitted.Keys.Where(k => k.Length <= 128);
        string first = rest ?? (transaction == null ? paths.FirstOrDefault() :
            paths.OrderBy(k => k.EndsWith("_ids", StringComparison.Ordinal))
                 .ThenByDescending(k => k == "/result" || k.StartsWith("/result/", StringComparison.Ordinal)).FirstOrDefault()) ?? "";
        summary["result_page"] = new
        {
            result_id = id, source_document_id = sourceDocument, json_bytes = bytes.Length, omitted, unlisted_fields = unlisted,
            read = Request(new { result_id = id, path = first.Length <= 128 ? first : "" }),
            note = transaction switch
            {
                "Committed" => "Already committed. Read each needed omitted path on this connection. Never send the edit again.",
                "RolledBack" => "Rolled back. Read each needed omitted path on this connection before any commit. Preview IDs can be temporary.",
                _ when summary.ContainsKey("has_more") => "Counts and has_more describe the source query. Read omitted rows on this connection with get_result_page until next_offset is null. Also follow every field_page.next_offset and read its omitted paths. Use fields with format=table for fewer bytes.",
                _ => "Partial view. Read omitted paths on this connection before disconnecting."
            }
        };
        var page = JsonSerializer.SerializeToElement(summary);
        if (Length(page) <= TextBudget) return page;

        // Even exceptionally long field names must leave room for the outcome.
        var essential = new Dictionary<string, object>();
        foreach (var field in root.EnumerateObject().Where(p => Priority(p) < 0))
            if (Length(field.Value) <= (field.Name == "attention" ? 4096 : 512)) essential[field.Name] = field.Value;
        essential["partial"] = true;
        essential["result_page"] = new { result_id = id, source_document_id = sourceDocument, json_bytes = bytes.Length,
            note = "Partial view. Use get_result_page with format=keys or text. Never replay an edit." };
        return JsonSerializer.SerializeToElement(essential);
    }

    // The bridge writes JSON with the default ASCII encoder.
    private static int Length(JsonElement value)
    {
#if NET10_0_OR_GREATER
        return System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value).Length;
#else
        return value.GetRawText().Length;
#endif
    }

    private static string Head(string text)
    {
        for (int count = Math.Min(text.Length, 2048); ; count /= 2)
        {
            // Half of a surrogate pair cannot be encoded.
            if (count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
            if (JsonEncodedText.Encode(text.AsSpan(0, count)).EncodedUtf8Bytes.Length <= 4096) return text[..count];
        }
    }

    // Field names only. Never present some of the values as the complete list.
    private static object Describe(JsonElement value, int length)
    {
        bool list = value.ValueKind == JsonValueKind.Array;
        int rows = list ? value.GetArrayLength() : 0;
        var first = rows > 0 ? value[0] : value;
        string[]? keys = first.ValueKind == JsonValueKind.Object ? first.EnumerateObject()
            .OrderByDescending(p => p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array).Take(12).Select(p => p.Name).ToArray() : null;
        if (keys != null && JsonSerializer.SerializeToUtf8Bytes(keys).Length > 512) keys = null;
        return (list, keys) switch
        {
            (true, null) => new { rows },
            (true, _) => new { rows, sample_keys = keys },
            (false, null) => new { json_bytes = length },
            _ => new { json_bytes = length, sample_keys = keys }
        };
    }

    private static int Priority(JsonProperty p) => p.Name switch
    {
        "status" or "transaction" or "preview_token" or "expires_at_utc" or "commit_blocked" or "is_error" or "document_id" or
        "attention" or "repeat_warning" or "project_changed" or "save_as" or "project_warning" or "interrupted_operation" or "receipt_id" or "report_id" or "job_id" or "target_view_id" or "new_warnings_count" => -1,
        "error" or "not_recorded" or "not_compared" or "unexpected_change_count" or "journal_warning" or "new_warnings" or "unverified_record_ids" or "totals" or "units" or "verification" or "columns" or "page_fields" or "condition_exclusions" or "matched_zeros" or "where_exclusions" or "multiple_field_exclusions" or
        "scan_id" or "model_revision" or "page_inconclusive" or "outside_page" or "hits_by_category" or "small_first_overlap_count" or
        "coverage_note" or "closed_target_workset_count" or "target_count" or "nearby_pairs" or "occlusion_note" or "unsupported_categories" or "empty_categories" or "checked" or "not_checked" or "page_complete" or "source_issues" or "hits_truncated" or "status_counts" or "unavailable" or "complete" or "page_details_incomplete" or "by_domain" or "owner_counts" or "owners_in_domain" or "outside_domain_elements" or "without_connectors" or "unloaded_links_not_scanned" or "loaded_links_not_scanned" or "by_category" or "query_scope" or "tag_scope" or "measure_suggestions" or "phase_scope" or "level_scope" or "design_option_scope" or "linked_levels" or "levels" or "link_instance_id" or
        "warnings" or "conflicts" or "skipped" or "issues" or "errors" or "unresolved" or "truncated" => 0,
        _ when p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array => 2,
        _ => 1
    };

    private string Remember(JsonElement value, byte[] bytes, bool committed, string? document)
    {
        byte[] digest = System.Security.Cryptography.SHA256.HashData(bytes);
        lock (entries)
        {
            Expire();
            // revit_job can return the same finished result several times.
            int same = entries.FindIndex(e => e.Document == document && e.Size == bytes.Length && e.Digest.AsSpan().SequenceEqual(digest));
            if (same >= 0)
            {
                var known = entries[same];
                entries.RemoveAt(same);
                entries.Add(known with { Accessed = Environment.TickCount64 });
                return known.Id;
            }
            while (entries.Count > 0 && (entries.Count >= Keep || size + bytes.Length > CacheBudget))
                Drop(Math.Max(0, entries.FindIndex(e => !e.Committed)));
            string id = Guid.NewGuid().ToString("N");
            entries.Add(new(id, Environment.TickCount64, bytes.Length, committed, digest, value, document));
            size += bytes.Length;
            return id;
        }
    }

    private void Drop(int index)
    {
        size -= entries[index].Size;
        entries.RemoveAt(index);
    }
    private void Expire()
    {
        for (int i = entries.Count - 1; i >= 0; i--)
            if (Environment.TickCount64 - entries[i].Accessed >= LifetimeMs) Drop(i);
    }

    internal JsonElement Read(JsonElement args, string? currentDocument = null)
    {
        var id = args.GetProperty("result_id").GetString()!;
        Entry entry;
        lock (entries)
        {
            Expire();
            int index = entries.FindIndex(e => e.Id == id);
            if (index < 0)
                throw new ArgumentException("Result expired, unknown or from another connection. Reissue reads as needed. For an edit check get_execution_journal before taking any action.");
            entry = entries[index];
            entries.RemoveAt(index);
            entries.Add(entry with { Accessed = Environment.TickCount64 });
        }
        // The stored data never changes when a different model is activated.
        // Reserve the label before fitting rows, fields and escaped text.
        bool labelProject = entry.Document != null || currentDocument != null;
        string origin = Transaction(entry.Value) switch
        {
            "RolledBack" => "rolled-back preview",
            "Committed" => "committed edit",
            null => "original read",
            _ => "original reply"
        };
        var page = ReadPage(args, id, entry.Value, TextBudget - 48 - (labelProject ? 192 : 0));
        var fields = page.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        fields["values_from"] = JsonSerializer.SerializeToElement(origin);
        if (labelProject) fields["source_document_id"] = JsonSerializer.SerializeToElement(entry.Document);
        if (entry.Document != currentDocument)
            fields["project_warning"] = JsonSerializer.SerializeToElement(
                entry.Document == null ? "No project was confirmed for this page. Check the targets before using any IDs." :
                currentDocument == null ? "Confirm the active document before using IDs from this page." :
                "Stored in a different document. Do not reuse its IDs, sets or previews.");
        return JsonSerializer.SerializeToElement(fields);
    }

    private JsonElement ReadPage(JsonElement args, string id, JsonElement root, int budget)
    {
        string path = args.TryGetProperty("path", out var p) ? p.GetString()! : "";
        if (path == "/" && !(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("", out _))) path = "";
        var value = Locate(root, path);
        // The last saved row is not the last row when Revit limited the list.
        bool partial = false;
        int cut = path.LastIndexOf('/');
        if (cut >= 0 && value.ValueKind == JsonValueKind.Array && Locate(root, path[..cut]) is { ValueKind: JsonValueKind.Object } parent)
        {
            string leaf = path[(cut + 1)..];
            bool Flag(string name) => parent.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;
            // Older add-ins can cap ID lists without a truncated flag.
            partial = Flag("has_more") || Flag("hits_truncated") || Flag("truncated") || Flag(leaf + "_truncated") ||
                leaf.EndsWith("_ids", StringComparison.Ordinal) && (Flag("ids_truncated") ||
                    leaf.Contains("sample", StringComparison.Ordinal) && Flag("samples_truncated")) ||
                leaf.EndsWith("_ids", StringComparison.Ordinal) && parent.TryGetProperty(leaf[..^3] + "count", out var all) &&
                all.ValueKind == JsonValueKind.Number && all.TryGetInt32(out int n) && n > value.GetArrayLength();
        }
        int offset = args.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
        bool selected = args.TryGetProperty("fields", out var fields);
        bool limited = args.TryGetProperty("limit", out var l);
        if (args.TryGetProperty("format", out var f) && f.ValueEquals("text"))
        {
            if (selected || limited) throw new ArgumentException("Use only offset and path with format=text.");
            // The bridge serializes JSON with its default ASCII encoder. The
            // escaped JSON text is reassembled before it is parsed.
#if NET10_0_OR_GREATER
            var bytes = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value);
            if (offset > bytes.Length) throw new ArgumentException("Offset exceeds the JSON text length.");
            var json = System.Text.Encoding.ASCII.GetString(bytes.Slice(offset, Math.Min(bytes.Length - offset, budget - 256)));
            int totalLength = bytes.Length;
#else
            var json = value.GetRawText();
            if (offset > json.Length) throw new ArgumentException("Offset exceeds the JSON text length.");
            int totalLength = json.Length;
            json = json.Substring(offset, Math.Min(json.Length - offset, budget - 256));
#endif
            // Escape costs vary. Fit the longest prefix using the same encoder as the reply.
            int count = 0, upper = json.Length;
            while (count < upper)
            {
                int end = upper == json.Length ? upper : (count + upper + 1) / 2;
                if (JsonEncodedText.Encode(json.AsSpan(0, end)).EncodedUtf8Bytes.Length <= budget - 256)
                    count = end;
                else upper = end - 1;
            }
            return JsonSerializer.SerializeToElement(new
            {
                result_id = id, offset, next_offset = offset + count == totalLength ? (int?)null : offset + count,
                text = json[..count]
            });
        }

        if (f.ValueKind == JsonValueKind.String && f.ValueEquals("keys"))
        {
            if (selected || value.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Use format=keys on an object without fields.");
            value = JsonSerializer.SerializeToElement(value.EnumerateObject().Select(p => p.Name));
        }
        var keys = selected ? fields.EnumerateArray().Select(x => x.GetString()!).Distinct().ToArray() : [];
        bool table = f.ValueKind == JsonValueKind.String && f.ValueEquals("table");
        if (table && (!selected || value.ValueKind != JsonValueKind.Array))
            throw new ArgumentException("Use format=table with fields on a list of objects.");

        JsonElement Project(JsonElement row)
        {
            if (keys.Length == 0) return row;
            if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("fields requires an object or rows of objects.");
            var keep = new Dictionary<string, JsonElement>();
            foreach (var key in keys)
                if (row.TryGetProperty(key, out var v)) keep[key] = v;
            return JsonSerializer.SerializeToElement(keep);
        }

        // Optional fields differ between rows. Report the gaps instead of failing.
        Dictionary<string, int>? Missing(List<JsonElement> shown)
        {
            var gaps = keys.Select(k => (k, Count: shown.Count(r => !r.TryGetProperty(k, out _)))).Where(g => g.Count > 0).ToDictionary(g => g.k, g => g.Count);
            return gaps.Count == 0 ? null : gaps;
        }

        // Keep a field value whole. With a wide row the outer cursor stays on
        // rows. The nested cursor reads fields of one object at its own path.
        JsonElement Wide(JsonElement item, int? row = null)
        {
            string at = row.HasValue ? path + "/" + row.Value.ToString(CultureInfo.InvariantCulture) : path;
            var reply = new Dictionary<string, object?>
            {
                ["result_id"] = id, ["partial"] = true
            };
            if (partial) reply["source_truncated"] = true;
            if (row is int index)
            {
                int saved = value.GetArrayLength();
                reply["saved_rows"] = saved;
                reply["row_index"] = index;
                reply["next_offset"] = index + 1 < saved ? index + 1 : null;
                reply["has_more"] = index + 1 < saved;
            }
            object ReadAt(string child, bool asText, int from = 0) =>
                Request(new { result_id = id, path = child, format = asText ? "text" : "data", offset = from });
            JsonElement TextOnly()
            {
                // An exceptionally long key may not fit in a JSON Pointer.
                string target = f.ValueKind == JsonValueKind.String && f.ValueEquals("keys") || at.Length > 1024 ? path : at;
                reply.Remove("field_page");
                reply.Remove("missing_fields");
                bool list = item.ValueKind == JsonValueKind.Array && at.Length <= 1024;
                reply["read"] = ReadAt(target, !list);
                reply["note"] = list ? "This row is a list. Read its values at its own path."
                    : "This item exceeds the page size. Read its original JSON in text pages.";
                var result = JsonSerializer.SerializeToElement(reply);
                return Length(result) <= budget ? result : JsonSerializer.SerializeToElement(new
                {
                    result_id = id, partial = true, read = ReadAt("", true),
                    note = "Read the full original reply in text pages."
                });
            }
            if (item.ValueKind != JsonValueKind.Object || at.Length > 1024) return TextOnly();

            int start = row.HasValue ? 0 : offset;
            int full = budget - 768 - 2 * JsonEncodedText.Encode(at).EncodedUtf8Bytes.Length -
                keys.Sum(k => JsonEncodedText.Encode(k).EncodedUtf8Bytes.Length + 6);
            if (full <= 0) return TextOnly();
            int available = full, cursor = 0;
            var data = new Dictionary<string, JsonElement>();
            var skipped = new Dictionary<string, object>();
            object? read = null;
            foreach (var property in item.EnumerateObject())
            {
                if (cursor < start) { cursor++; continue; }
                if (!row.HasValue && limited && cursor - start >= l.GetInt32()) break;
                int size = Length(property.Value) + JsonEncodedText.Encode(property.Name).EncodedUtf8Bytes.Length + 4;
                if (size <= full)
                {
                    if (size > available) break;
                    if (!data.TryAdd(property.Name, property.Value)) return TextOnly();
                    available -= size;
                }
                else
                {
                    string child = at + "/" + property.Name.Replace("~", "~0").Replace("/", "~1");
                    if (child.Length > 1024) return TextOnly();
                    var info = Describe(property.Value, Length(property.Value));
                    int name = JsonEncodedText.Encode(child).EncodedUtf8Bytes.Length;
                    available -= JsonSerializer.SerializeToUtf8Bytes(info).Length + 5 + (read == null ? 2 * name : name);
                    if (available < 0)
                    {
                        if (cursor == start) return TextOnly();
                        break;
                    }
                    if (!skipped.TryAdd(child, info)) return TextOnly();
                    read ??= ReadAt(child, property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array));
                }
                cursor++;
            }
            int count = item.EnumerateObject().Count();
            if (start > count) throw new ArgumentException("Offset exceeds the object field count.");
            reply["field_page"] = new { path = at, offset = start, saved_fields = count,
                next_offset = cursor < count ? (int?)cursor : null, data, omitted = skipped };
            if (Missing([item]) is { } missing) reply["missing_fields"] = missing;
            if (read == null && cursor < count)
                read = selected ? Request(new { result_id = id, path = at, fields = keys, offset = cursor }) : ReadAt(at, false, cursor);
            if (read != null) reply["read"] = read;
            reply["note"] = "Merge field_page.data at field_page.path. Follow field_page.next_offset there until null" +
                (selected ? " with the same fields." : ".") + (skipped.Count > 0 ? " Read every omitted path without fields." : "");
            var output = JsonSerializer.SerializeToElement(reply);
            return Length(output) <= budget ? output : TextOnly();
        }
        if (value.ValueKind != JsonValueKind.Array)
        {
            var item = Project(value);
            if (Length(item) > budget - 256 || item.ValueKind == JsonValueKind.Object && (offset != 0 || limited)) return Wide(item);
            if (offset != 0 || limited) throw new ArgumentException("Use an offset or limit only for rows or object fields.");
            var answer = Missing([item]) is { } none ? JsonSerializer.SerializeToElement(new { result_id = id, data = item, missing_fields = none })
                : JsonSerializer.SerializeToElement(new { result_id = id, data = item });
            return Length(answer) <= budget ? answer : Wide(item);
        }
        int total = value.GetArrayLength();
        if (offset > total) throw new ArgumentException("Offset exceeds the row count.");
        int room = budget - 384 - keys.Sum(k => JsonEncodedText.Encode(k).EncodedUtf8Bytes.Length + 14);
        var rows = new List<JsonElement>();
        var absent = new List<int[]>();
        foreach (var row in value.EnumerateArray().Skip(offset).Take(limited ? l.GetInt32() : int.MaxValue))
        {
            var item = Project(row);
            var data = item;
            int start = absent.Count;
            if (table)
            {
                // Keep JSON types, including null. A separate list distinguishes
                // absent fields without repeating every column name on every row.
                var cells = new JsonElement?[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                {
                    if (item.TryGetProperty(keys[i], out var cell)) cells[i] = cell;
                    else absent.Add([rows.Count, i]);
                }
                data = JsonSerializer.SerializeToElement(cells);
                room -= 16 * (absent.Count - start);
            }
            room -= Length(data) + 1;
            if (room < 0)
            {
                if (rows.Count == 0) return Wide(item, offset);
                absent.RemoveRange(start, absent.Count - start);
                break;
            }
            rows.Add(data);
        }
        var page = new Dictionary<string, object?>
        {
            ["result_id"] = id, ["saved_rows"] = total, ["offset"] = offset,
            ["count"] = rows.Count, ["has_more"] = offset + rows.Count < total,
            ["next_offset"] = offset + rows.Count == total ? null : offset + rows.Count, ["data"] = rows
        };
        if (partial) page["source_truncated"] = true;
        if (table)
        {
            page["columns"] = keys;
            if (absent.Count > 0) page["missing_cells"] = absent;
        }
        else if (Missing(rows) is { } gaps) page["missing_fields"] = gaps;
        return JsonSerializer.SerializeToElement(page);
    }

    private static JsonElement Locate(JsonElement value, string path)
    {
        if (path == "") return value;
        if (path[0] != '/') throw new ArgumentException("Use a JSON Pointer beginning with /.");
        foreach (string raw in path[1..].Split('/'))
        {
            for (int i = 0; i < raw.Length; i++)
                if (raw[i] == '~' && (++i == raw.Length || raw[i] is not ('0' or '1')))
                    throw new ArgumentException("Use ~0 for ~ and ~1 for / in the path.");
            string key = raw.Replace("~1", "/").Replace("~0", "~");
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child)) value = child;
            else if (value.ValueKind == JsonValueKind.Array && (key.Length == 1 || !key.StartsWith('0')) &&
                int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < value.GetArrayLength())
                value = value[index];
            else throw new ArgumentException("Path not found in this result.");
        }
        return value;
    }
}
