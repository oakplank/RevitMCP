using System.Text.Json;

namespace RevitMCP.Addin;

internal sealed partial class BimSession
{
    // Exact measurements are private to the connection. The document journal
    // keeps only the step numbers, operation names and committed output IDs.
    private sealed record WorkflowReport(string Id, byte[] Data);
    private readonly Queue<WorkflowReport> reports = new(4);
    private const int ReportBudget = 8 * 1024 * 1024;

    private void Remember(WorkflowReport report)
    {
        while (reports.Count >= 4 || reports.Sum(r => r.Data.Length) + report.Data.Length > ReportBudget)
            reports.Dequeue();
        reports.Enqueue(report);
    }

    internal object WorkflowResult(JsonElement args)
    {
        var key = args.GetProperty("report_id");
        var report = reports.FirstOrDefault(r => key.ValueEquals(r.Id))
            ?? throw new ArgumentException("Unknown or expired workflow report. Check get_execution_journal for commits. Do not repeat an edit.");
        var data = JsonSerializer.Deserialize<JsonElement>(report.Data);
        if (!args.TryGetProperty("step", out var step)) return data;
        var rows = data.GetProperty("result").GetProperty("steps");
        int index = step.GetInt32() - 1;
        if (index < 0 || index >= rows.GetArrayLength())
            throw new ArgumentException($"Choose a step from 1 to {rows.GetArrayLength()}.");
        return new
        {
            report_id = report.Id, document_id = data.GetProperty("document_id"),
            transaction = data.GetProperty("transaction"), step = rows[index]
        };
    }

    private static Dictionary<string, object> StepIds(JsonElement row)
    {
        var fields = new Dictionary<string, object>
        {
            ["step"] = row.GetProperty("step"), ["operation"] = row.GetProperty("operation"),
            ["result_id"] = row.GetProperty("result_id")
        };
        var ids = row.GetProperty("result_ids");
        if (ids.ValueKind == JsonValueKind.Array)
        {
            fields["result_count"] = ids.GetArrayLength();
            fields["result_ids"] = ids.EnumerateArray().Take(ModelTools.SetPageSize);
            fields["result_ids_truncated"] = ids.GetArrayLength() > ModelTools.SetPageSize;
        }
        return fields;
    }

    private static JsonElement WorkflowIndex(JsonElement result) =>
        JsonSerializer.SerializeToElement(result.GetProperty("steps").EnumerateArray().Select(StepIds));

    // Do not let a paged result hide information needed before approval.
    private static object? EditAttention(string operation, JsonElement measured, EditCheck? check, RecordDelta? delta,
        List<ModelTools.SetExclusion> exclusions, JsonElement? comparison)
    {
        var steps = new List<Dictionary<string, object>>();
        void Inspect(int step, string name, JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object) return;
            var flags = new Dictionary<string, object>();
            void Add(string key, int count) { if (count > 0) flags[key] = count; }
            foreach (var field in result.EnumerateObject())
            {
                var value = field.Value;
                switch (field.Name)
                {
                    case "renumbered_revision_count" or "retained_by_cloud_count" or "outside_view_count" or "unfitted_count" or "overflow_count" or "skipped_existing" or "skipped_count" or "skipped":
                        int Count(JsonElement item) => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n) ? n : 0;
                        Add(field.Name, value.ValueKind == JsonValueKind.Object
                            ? value.EnumerateObject().Sum(p => Count(p.Value)) : Count(value));
                        break;
                    case "issues" when name == "sync_element_parameter_values" &&
                        result.TryGetProperty("skipped", out var skipped) && skipped.ValueKind == JsonValueKind.Object:
                        // Each skipped target has one issue. The rows are only a sample.
                        Add("issues_count", skipped.EnumerateObject().Sum(p => Count(p.Value)));
                        break;
                    case "issues" or "conflicts" or "shared_family_conflicts" or "hidden_overflow_ids" or "trimmed_datum_ids":
                        if (value.ValueKind == JsonValueKind.Array)
                            Add(field.Name.Replace("_ids", "") + "_count", value.GetArrayLength());
                        break;
                    case "cloud_outside_paper" or "affects_all_instances" or "affects_all_uses" or "writes_type" or "allow_empty_crop" or "allow_empty_view":
                        if (value.ValueKind == JsonValueKind.True) flags[field.Name] = true;
                        break;
                    case "view_check" when !result.TryGetProperty("in_view_count", out _):
                        flags["view_unchecked"] = true;
                        break;
                    case "placements" when value.ValueKind == JsonValueKind.Array:
                        Add("released_saved_position_count", value.EnumerateArray().Count(p => p.ValueKind == JsonValueKind.Object &&
                            p.TryGetProperty("released_saved_position_id", out var id) && id.ValueKind == JsonValueKind.Number));
                        break;
                    case "views" when value.ValueKind == JsonValueKind.Array:
                        Add("cleared_template_count", value.EnumerateArray().Count(v => v.ValueKind == JsonValueKind.Object &&
                            v.TryGetProperty("cleared_template_id", out _)));
                        Add("invalid_range_count", value.EnumerateArray().Count(v => v.ValueKind == JsonValueKind.Object &&
                            v.TryGetProperty("view_range", out var range) && (range.ValueKind != JsonValueKind.Object ||
                            !range.TryGetProperty("valid", out var valid) || valid.ValueKind != JsonValueKind.True)));
                        break;
                }
            }
            if (flags.Count == 0) return;
            flags["step"] = step;
            flags["operation"] = name;
            if (result.TryGetProperty("view_id", out var view)) flags["view_id"] = view;
            steps.Add(flags);
        }
        bool workflow = operation == BimCatalog.Workflow;
        if (workflow)
            foreach (var row in measured.GetProperty("steps").EnumerateArray())
                Inspect(row.GetProperty("step").GetInt32(), row.GetProperty("operation").GetString()!, row.GetProperty("result"));
        else Inspect(1, operation, measured);

        var verification = new Dictionary<string, object>();
        if (check != null && delta != null)
        {
            if (check.TypeOwned.Length > 0) verification["type_owned_values"] = true;
            if (check.Unrecorded) verification["unrecorded_change"] = true;
            if (!delta.Complete || delta.Unreadable.Length > 0) verification["records_inspected"] = false;
            if (delta.OtherCount > 0) verification["other_change_count"] = delta.OtherCount;
            if (delta.UnmeasuredCount > delta.NoFieldChange)
                verification["unverified_record_count"] = delta.UnmeasuredCount - delta.NoFieldChange;
            if (delta.Accepted.Length > 0) verification["ignored_record_count"] = delta.Accepted.Length;
        }
        string? image = comparison is { } pair && pair.TryGetProperty("status", out var mode) && !mode.ValueEquals("changed")
            ? mode.GetString() : null;
        return steps.Count == 0 && verification.Count == 0 && exclusions.Count == 0 && image == null ? null : new
        {
            step_count = steps.Count, steps = steps.Take(8), truncated = steps.Count > 8,
            verification = verification.Count == 0 ? null : verification,
            set_exclusions = exclusions.Count == 0 ? null : exclusions.Take(5),
            more_exclusions = exclusions.Count > 5, image_comparison = image,
            note = workflow ? "Check the flagged steps and verification before relying on the result. Steps can share targets."
                : "Review the flagged measurements before relying on this edit."
        };
    }

    // Only reduce known, successful measurement shapes. Unknown operations,
    // conflicts, failures, skips and validation output must remain visible.
    private static object Measurement(string operation, JsonElement result)
    {
        if (operation == "override_element_graphics" && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("verified", out _) && result.TryGetProperty("before", out var before) &&
            result.TryGetProperty("after", out var after) && before.ValueKind == JsonValueKind.Array &&
            after.ValueKind == JsonValueKind.Array && before.GetArrayLength() > ModelTools.SetPageSize)
        {
            var summary = result.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
            summary["before"] = before.EnumerateArray().Take(ModelTools.SetPageSize);
            summary["after"] = after.EnumerateArray().Take(ModelTools.SetPageSize);
            summary["truncated"] = true;
            return summary;
        }
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) ||
            !status.ValueEquals("success")) return result;
        if (operation is "create_schedule" or "update_schedule" or "duplicate_schedule" &&
            result.TryGetProperty("schedule", out var schedule) && schedule.ValueKind == JsonValueKind.Object &&
            result.EnumerateObject().Count() == 2 && schedule.TryGetProperty("fields", out var columns))
        {
            return new
            {
                schedule_id = schedule.GetProperty("id"), name = schedule.GetProperty("name"),
                is_itemized = schedule.GetProperty("is_itemized"), field_count = schedule.GetProperty("field_count"),
                headings = columns.EnumerateArray().Select(c => c.GetProperty("heading")),
                placement_count = schedule.GetProperty("placement_count")
            };
        }
        if (operation == "set_view_filter" &&
            result.TryGetProperty("affected_filter_id", out var filter) && filter.ValueKind == JsonValueKind.Number &&
            result.TryGetProperty("filters", out var filters))
        {
            var all = filters.EnumerateArray().ToArray();
            var index = Array.FindIndex(all, row => row.GetProperty("filter_id").GetInt64() == filter.GetInt64());
            var summary = result.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            summary["filter_count"] = all.Length;
            summary["removed"] = index < 0;
            summary["position"] = index < 0 ? null : index + 1;
            summary["filters"] = index < 0 ? Array.Empty<JsonElement>() : [all[index]];
            return summary;
        }
        if (operation is "create_sheet" or "update_sheet" or "place_view_on_sheet" or "move_viewport" &&
            result.TryGetProperty("sheet_number", out var number) &&
            result.TryGetProperty("affected_placements", out var changed) &&
            result.TryGetProperty("conflicts", out var conflicts) && conflicts.GetArrayLength() == 0)
        {
            var affected = changed.EnumerateArray().Select(i => i.GetInt64()).ToHashSet();
            var placements = result.GetProperty("placements");
            return new
            {
                sheet_number = number, sheet_name = result.GetProperty("sheet_name"), conflicts,
                placement_count = placements.GetArrayLength(),
                placements = placements.EnumerateArray().Where(p => affected.Contains(p.GetProperty("placement_id").GetInt64()))
            };
        }
        return result;
    }

    private static object StepReport(string id, JsonElement measured)
    {
        var steps = measured.GetProperty("steps").EnumerateArray().Select(row =>
        {
            var step = StepIds(row);
            step.Add("result", Measurement(row.GetProperty("operation").GetString()!, row.GetProperty("result")));
            return step;
        });
        return new { report_id = id, read = "get_workflow_result", target_view_id = measured.GetProperty("target_view_id"), steps };
    }
}
