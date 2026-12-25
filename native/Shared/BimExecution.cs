using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    internal const int MaxIgnoredRecordIds = 50;

    internal static ToolSpec Job { get; } = new("revit_job",
        "Use action=result for the original reply. Only result accepts wait_seconds. Keep it below your timeout. A preview expires at expires_at_utc even if read later. Ending a wait leaves work running. Use action=cancel to request cancellation. After reconnect use status only. Check reason. Never repeat a pending edit.",
        JsonSerializer.Serialize(Obj(new() { ["job_id"] = Str(48, 48), ["action"] = One("status", "result", "cancel"),
            ["wait_seconds"] = Int(0, 30) }, "job_id", "action")), args =>
        {
            if (args.TryGetProperty("wait_seconds", out var seconds) && seconds.GetInt32() > 0 && !args.GetProperty("action").ValueEquals("result"))
                throw new ArgumentException("wait_seconds applies only to action=result.");
        });

    private static IEnumerable<BimOperation> ExecutionTools()
    {
        const string topic = "bim_project";
        var journal = Page();
        journal.Add("kind", One("commits", "snapshots", "history"));
        journal.Add("preview_token", Str(64));
        journal.Add("operation", Str(80));
        journal.Add("receipt_id", Str(32, 32));
        journal.Add("id_limit", Int(0, 500));
        journal.Add("only_with_new_warnings", Flag);
        yield return Op(topic, "get_execution_journal",
            "List changes from recent commits and workflow runs, or recover saved model snapshots. Use kind=snapshots for snapshot IDs after reconnecting or kind=history for optional local receipts after restart. History compares sampled element versions to an observed save. An empty lookup cannot rule out a commit in another session or project. Check current values. Commit filters include preview_token and receipt_id. Use id_limit for samples.",
            journal, check: args =>
            {
                if (args.TryGetProperty("kind", out var kind) && kind.ValueEquals("snapshots") &&
                    args.EnumerateObject().Any(p => p.Name is not ("kind" or "limit" or "offset")))
                    throw new ArgumentException("For snapshots use only kind, limit and offset.");
            });
        yield return Op(topic, "snapshot_model_state",
            "Record IDs, category and type. Specify parameter_names, include_locations and include_materials for those comparisons. A handle captures the whole set. With label and share_in_journal=true it can be found after reconnect. For a guarded preview set expect, then pass verify_snapshot_id. Counts default to zero. changed_handle, changed_ids and removed_ids match exact sets. removed_ids requires actual deletion. Counts in view scope include entries and exits. Each changed element must change exactly the captured fields in values (parameter:NAME, type_id, location or materials) to the given strings in internal units. New warnings fail. Review other_changes and unverified_record_ids. strict_records requires values for expected modifications. It rejects extra changes and unreadable records. Only acknowledge known secondary record IDs with ignore_record_ids. Created geometry is not verified.",
            new()
            {
                ["label"] = Str(120), ["share_in_journal"] = Flag,
                ["category_names"] = Many(Str(50), 50),
                ["element_ids"] = Many(Id, 5000),
                ["result_handle"] = Str(64),
                ["parameter_names"] = Many(Str(256), 50),
                ["include_locations"] = Flag,
                ["include_materials"] = Flag,
                ["include_warnings"] = Flag,
                ["expect"] = Obj(new()
                {
                    ["changed_count"] = Int(0, int.MaxValue), ["added_count"] = Int(0, int.MaxValue),
                    ["removed_count"] = Int(0, int.MaxValue), ["changed_handle"] = Str(64),
                    ["changed_ids"] = Many(Id, 5000), ["removed_ids"] = Many(Id, 5000), ["strict_records"] = Flag,
                    ["ignore_record_ids"] = Many(Id, MaxIgnoredRecordIds),
                    ["values"] = new { type = "object", minProperties = 1, maxProperties = 50,
                        additionalProperties = new { type = new[] { "string", "null" }, maxLength = 16_384 } }
                }),
                ["view_id"] = Id
            }, check: args =>
            {
                if (args.TryGetProperty("share_in_journal", out var share) && share.GetBoolean() &&
                    (!args.TryGetProperty("label", out var label) || string.IsNullOrWhiteSpace(label.GetString())))
                    throw new ArgumentException("Provide a descriptive label to share this snapshot in the journal.");
                if (args.TryGetProperty("expect", out var expect))
                {
                    if (!expect.EnumerateObject().Any(p => p.Name is "changed_count" or "added_count" or "removed_count" or "changed_handle" or "changed_ids" or "removed_ids"))
                        throw new ArgumentException("Specify the expected changed, added or removed count or IDs.");
                    if (expect.TryGetProperty("ignore_record_ids", out _) &&
                        (!expect.TryGetProperty("strict_records", out var strict) || !strict.GetBoolean()))
                        throw new ArgumentException("ignore_record_ids requires strict_records=true.");
                    if (expect.TryGetProperty("strict_records", out var enforce) && enforce.GetBoolean() &&
                        !expect.TryGetProperty("values", out _) && (expect.TryGetProperty("changed_ids", out _) ||
                         expect.TryGetProperty("changed_handle", out _) || expect.TryGetProperty("changed_count", out var count) && count.GetInt32() > 0))
                        throw new ArgumentException("For strict_records, list the expected fields and final values in expect.values.");
                    if (expect.TryGetProperty("changed_handle", out _) && expect.TryGetProperty("changed_ids", out _))
                        throw new ArgumentException("Specify changed_handle or changed_ids, not both.");
                }
                bool categories = args.TryGetProperty("category_names", out _);
                bool elements = args.TryGetProperty("element_ids", out _);
                bool handle = args.TryGetProperty("result_handle", out _);
                if (elements && handle) throw new ArgumentException("Use element_ids or result_handle, not both.");
                bool warnings = args.TryGetProperty("include_warnings", out var include) && include.GetBoolean();
                if (!categories && !elements && !handle && !warnings)
                    throw new ArgumentException("Supply category_names, element_ids, result_handle or include_warnings=true.");
            });
        yield return Op(topic, "diff_model_state",
            "Compare the model since a snapshot using only the recorded fields. Check not_compared. Supply allowed_changed_ids or allowed_changed_handle to check for unexpected changes. Otherwise unexpected_change_count is null. group_changes counts each exact field change. Pass where_change to filter_elements for its instances. Use group_changes=false for individual changes. Page with max_diffs and offset.",
            new()
            {
                ["snapshot_id"] = Str(64),
                ["allowed_changed_ids"] = Many(Id, 5000, 0),
                ["allowed_changed_handle"] = Str(64),
                ["max_diffs"] = Int(1, 500), ["offset"] = Int(0, int.MaxValue), ["group_changes"] = Flag
            }, ["snapshot_id"], check: args =>
            {
                if (args.TryGetProperty("allowed_changed_ids", out _) && args.TryGetProperty("allowed_changed_handle", out _))
                    throw new ArgumentException("Use allowed_changed_ids or allowed_changed_handle, not both.");
            });
    }
}
