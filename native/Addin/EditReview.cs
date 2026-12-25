using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RevitMCP.Addin;

// Keep the original PNG for review. System.Text.Json encodes byte arrays
// as base64 on the wire. No second export or temporary file is needed.
internal sealed class ViewImage(string role, byte[] bytes)
{
    public string view => role;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? view_id { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long[]? focus_ids { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? omitted_categories { get; init; }
    public string mime_type => "image/png";
    public byte[] data => bytes;
}

// All fields come from the rolled-back preview, never from the commit request.
internal sealed record EditReview(JsonElement Report, object[] Captures)
{
    private static string Label(string key) => key.Length == 0 ? "(empty key)" : char.ToUpperInvariant(key[0]) + key[1..].Replace('_', ' ');
    private JsonElement Result => Report.GetProperty("measured");
    private JsonElement Input => Report.GetProperty("input");
    private string Operation => Report.GetProperty("operation").GetString()!;
    private bool Workflow => Operation == "plan_and_execute_workflow";
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // GetRawText() returns \u0022 for an inch mark. Show the characters Revit will hold.
    // Keep codes only for characters a person cannot see, such as direction overrides.
    private static string Code(Match hidden) => $"\\u{(int)hidden.Value[0]:X4}";
    private static string Plain(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => Regex.Replace(v.GetString()!.ReplaceLineEndings("\n"), @"[\p{Cc}\p{Cf}-[\n]]", Code),
        JsonValueKind.Null => "(unset)",
        JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(x => x.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? $"({Plain(x)})" : Plain(x))),
        JsonValueKind.Object => string.Join("  ·  ", v.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => $"{Label(p.Name)} {Plain(p.Value)}")),
        _ => v.GetRawText()
    };

    // The direct edit, or each workflow step, with what Revit measured for it.
    private IEnumerable<(string Name, JsonElement Input, JsonElement Result)> Edits()
    {
        if (!Workflow) { yield return (Operation, Input, Result); yield break; }
        var measured = Result.TryGetProperty("steps", out var steps) ? steps.EnumerateArray().Select(s => s.TryGetProperty("result", out var r) ? r : default).ToArray() : [];
        int i = 0;
        foreach (var step in Input.GetProperty("steps").EnumerateArray())
        {
            yield return (step.GetProperty("operation").GetString()!, step.GetProperty("input"), i < measured.Length ? measured[i] : default);
            i++;
        }
    }
    private static int Count(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var n) &&
        n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int value) ? value : 0;
    private static bool ParameterEdit(string name) => name is "update_element_parameters" or "sync_element_parameter_values";
    private static bool Is(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.True;
    internal string Title
    {
        get
        {
            if (!Workflow) return Label(Operation);
            var steps = Input.GetProperty("steps");
            var first = steps[0].GetProperty("operation").GetString()!;
            if (steps.GetArrayLength() == 1) return Label(first);
            return steps.EnumerateArray().All(s => s.GetProperty("operation").ValueEquals(first))
                ? $"{Label(first)}  ·  {steps.GetArrayLength()} steps" : $"Review {steps.GetArrayLength()} workflow steps";
        }
    }

    internal string Context()
    {
        var parts = new List<string>();
        if (Report.TryGetProperty("target_view", out var target) && target.ValueKind == JsonValueKind.String)
            parts.Add((Workflow && Input.GetProperty("steps").GetArrayLength() > 1 ? "Last target view  " : "Target view  ") + Plain(target));
        if (Report.TryGetProperty("image_view", out var capture) && capture.ValueKind == JsonValueKind.String)
            parts.Add($"Image  {Plain(capture)}");
        void Add(int n, string one, string many) { if (n > 0) parts.Add(n == 1 ? $"1 {one}" : $"{n:N0} {many}"); }
        var writes = Edits().Where(e => ParameterEdit(e.Name)).ToArray();
        Add(writes.Sum(e => Count(e.Result, "written")), "parameter value written", "parameter values written");
        Add(writes.Sum(e => Count(e.Result, "unchanged")), "already had this value", "already had this value");
        if (Operation == "override_element_graphics") Add(Count(Result, "verified"), "target checked", "targets checked");
        if (Report.GetProperty("verification") is { ValueKind: JsonValueKind.Object } check)
        {
            Add(Count(check, "no_measured_change_count"), "related record with no measured field change", "related records with no measured field change");
        }
        if (Captures.Length == 0 && Edits().Any(e => e.Name is "fit_view_crop" or "place_view_on_sheet" or "create_selection_filter"))
            parts.Add("No drawing image requested");
        return string.Join("     •     ", parts);
    }

    internal string Attention()
    {
        var flags = new List<string>();
        if (Report.TryGetProperty("repeat_warning", out var repeat) && repeat.ValueKind == JsonValueKind.String)
            flags.Add(Plain(repeat));
        if (Report.GetProperty("new_warnings_count").GetInt32() is > 0 and var warnings)
            flags.Add((warnings == 1 ? "1 new Revit warning: " : $"{warnings} new Revit warnings: ") + string.Join("  /  ",
                Report.GetProperty("new_warnings").EnumerateArray().Select(w => Plain(w.GetProperty("description"))).Distinct().Take(3)));
        if (Report.TryGetProperty("set_exclusions", out var exclusions) && exclusions.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in exclusions.EnumerateArray().Take(3))
            {
                string when = Is(row, "rechecked") ? "Filter" : "Saved filter";
                string example = row.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String
                    ? Plain(label) + ", " : "";
                int excluded = Count(row, "count");
                string key = Plain(row.GetProperty("parameter_name"));
                if (key == "DOOR_WIDTH") key = "Door width";
                flags.Add($"{when} excluded {excluded:N0} {(excluded == 1 ? "element" : "elements")}. " +
                    $"{key} is {Plain(row.GetProperty("state"))} ({example}ID {Plain(row.GetProperty("example_id"))}). Check separately.");
            }
            if (exclusions.GetArrayLength() > 3) flags.Add("More filter exclusions in the recorded details.");
        }
        var v = Report.GetProperty("verification");
        if (Edits().Any(e => e.Name == "rename_element_type" || Is(e.Result, "writes_type") || Is(e.Result, "affects_all_instances")) ||
            v.ValueKind == JsonValueKind.Object && v.TryGetProperty("type_owned_values", out var owned) &&
            owned.ValueKind == JsonValueKind.Array && owned.GetArrayLength() > 0)
            flags.Add("Type edit. Every instance of this type is affected.");
        if (Edits().Any(e => Is(e.Result, "affects_all_uses")))
            flags.Add("Material edit. This changes the material everywhere it is used.");
        var review = Report.GetProperty("review");
        if (Is(review, "will_write_shared_parameter_file"))
        {
            var file = Plain(review.GetProperty("shared_parameters_file"));
            flags.Add(Is(review, "creates_shared_parameter_file")
                ? $"No file exists at {file}. Creates this file with a new parameter GUID. Undo cannot remove the file."
                : $"Adds a definition to {file}. Undo cannot remove the definition from the file.");
        }
        int number = 0;
        foreach (var (name, _, result) in Edits())
        {
            number++;
            string step = Workflow ? $"Step {number}  ·  " : "";
            if (result.ValueKind != JsonValueKind.Object) continue;
            if (Is(result, "cloud_outside_paper"))
                flags.Add(step + "The cloud extends past the paper. Its revision can appear in the schedule without a printed cloud.");
            if (name == "set_sheet_revisions" && result.TryGetProperty("renumbered_revision_count", out var changed) && changed.GetInt32() > 0)
                flags.Add(step + "Revisions that stay on the sheet will change number. Check the old and new numbers.");
            if (name == "set_sheet_revisions" && result.TryGetProperty("retained_by_cloud_count", out var retained) && retained.GetInt32() > 0)
                flags.Add(step + "Revision clouds keep entries on the sheet. Check the revision schedule before issue.");
            if (name is "place_view_on_sheet" or "move_viewport" &&
                result.TryGetProperty("placements", out var placements) && placements.ValueKind == JsonValueKind.Array)
            {
                var releases = placements.EnumerateArray()
                    .Where(p => p.TryGetProperty("released_saved_position_id", out var id) && id.ValueKind == JsonValueKind.Number)
                    .Select(p => $"{Plain(p.GetProperty("name"))} ({Plain(p.GetProperty("released_saved_position_id"))})").ToArray();
                if (releases.Length > 0)
                    flags.Add(step + "Releases Saved Position for " + string.Join(", ", releases.Take(3)) +
                        (releases.Length > 3 ? $" and {releases.Length - 3} more." : "."));
            }
            if (result.TryGetProperty("views", out var views) && views.ValueKind == JsonValueKind.Array)
            {
                int invalid = views.EnumerateArray().Count(view => view.ValueKind == JsonValueKind.Object &&
                    view.TryGetProperty("view_range", out var range) && !Is(range, "valid"));
                int detached = views.EnumerateArray().Count(view => view.ValueKind == JsonValueKind.Object &&
                    view.TryGetProperty("cleared_template_id", out _));
                if (detached > 0) flags.Add(step + (name == "duplicate_view"
                    ? "Detaches the view template from the copy."
                    : detached == 1 ? "Detaches the view template." : $"Detaches templates from {detached} views."));
                if (invalid > 0) flags.Add($"Check the view range on {invalid} plan(s). Revit reports errors or the range could not be read.");
            }
            if (Count(result, "outside_view_count") is > 0 and var outside)
                flags.Add(step + (Count(result, "count") == 1 ? "The target is" : $"{outside:N0} of {Count(result, "count"):N0} targets are") +
                    $" outside view {Plain(result.GetProperty("view_id"))}.");
            else if (result.TryGetProperty("view_check", out var note) && !result.TryGetProperty("in_view_count", out _))
                flags.Add(Plain(note));
            if (Is(result, "allow_empty_view")) flags.Add(step + "Stores graphics without a confirmed target in this view.");
            if (Is(result, "allow_empty_crop")) flags.Add("Crop uses model extents even though no target was confirmed in this view.");
            if (Count(result, "unfitted_count") is > 0 and var unfitted)
                flags.Add($"{unfitted} targets have no usable extents for this crop.");
            if (name == "fit_view_crop")
            {
                var changes = new List<string>();
                int Size(string key) => result.TryGetProperty(key, out var rows) && rows.ValueKind == JsonValueKind.Array ? rows.GetArrayLength() : 0;
                if (Size("hidden_overflow_ids") is > 0 and var hidden) changes.Add($"{hidden} hidden");
                if (Size("trimmed_datum_ids") is > 0 and var trimmed) changes.Add($"{trimmed} grid or level extents trimmed");
                if (Count(result, "overflow_count") is > 0 and var overflow) changes.Add($"{overflow} still outside");
                if (changes.Count > 0) flags.Add(step + "Crop  ·  " + string.Join(", ", changes) + ".");
            }
            void WarnRows(string key, string text)
            {
                if (result.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0)
                    flags.Add($"{step}{array.GetArrayLength():N0} {text}");
            }
            WarnRows("conflicts", "sheet conflicts. Check the placement results.");
            WarnRows("issues", "reported issues. Check the results.");
            WarnRows("shared_family_conflicts", "shared family conflicts.");
            if (Count(result, "skipped_existing") is > 0 and var existing)
            {
                var details = new List<string>();
                if (result.TryGetProperty("existing_tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                {
                    int hidden = tags.EnumerateArray().Count(tag => Is(tag, "hidden_in_view"));
                    int orphaned = tags.EnumerateArray().Count(tag => Is(tag, "orphaned"));
                    if (hidden > 0) details.Add($"{hidden} hidden");
                    if (orphaned > 0) details.Add($"{orphaned} orphaned");
                    if (Is(result, "existing_tags_truncated")) details.Add("partial list");
                }
                flags.Add($"{existing:N0} skipped because tags already exist" +
                    (details.Count > 0 ? $" ({string.Join(", ", details)})" : ""));
            }
            var reasons = result.TryGetProperty("skipped_reasons", out var why) || result.TryGetProperty("skipped", out why) ? why : default;
            var counts = reasons.ValueKind == JsonValueKind.Object ? reasons.EnumerateObject().Select(p => (Label(p.Name).ToLowerInvariant(), Count(reasons, p.Name))).Where(p => p.Item2 > 0).ToArray() : [];
            int total = Math.Max(counts.Sum(p => p.Item2), Count(result, "skipped_count") + Count(result, "skipped"));
            if (total > 0) flags.Add($"{(Workflow ? Label(name) + ": " : "")}{total:N0} skipped" + (counts.Length > 0 ? $" ({string.Join(", ", counts.Select(p => $"{p.Item1} {p.Item2:N0}"))})" : ""));
        }
        if (Count(v, "other_change_count") is > 0 and var other)
        {
            string[] fields = v.TryGetProperty("other_changes", out var more) && more.ValueKind == JsonValueKind.Array
                ? more.EnumerateArray().Select(o => Plain(o.GetProperty("field"))).ToArray() : [];
            flags.Add($"{other} additional field changes" + (fields.Length == 0 ? "" : $"  ·  {string.Join(", ", fields)}"));
        }
        int unknown = Count(v, "unverified_record_count") - Count(v, "no_measured_change_count");
        if (unknown > 0) flags.Add($"{unknown:N0} unverified " + (unknown == 1 ? "record" : "records"));
        else if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("records_inspected", out var inspected) && inspected.ValueKind == JsonValueKind.False)
            flags.Add("Some records could not be inspected.");
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("unrecorded_change", out var unrecorded) && unrecorded.ValueKind == JsonValueKind.True)
            flags.Add("Changes outside the recorded elements");
        if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("ignored_record_ids", out var ignored) &&
            ignored.ValueKind == JsonValueKind.Array && ignored.GetArrayLength() > 0)
            flags.Add($"{ignored.GetArrayLength()} records excluded from verification");
        if (Report.GetProperty("comparison") is { ValueKind: JsonValueKind.Object } pair &&
            pair.TryGetProperty("status", out var status) && status.ValueEquals("unchanged"))
            flags.Add("No visible difference in the image");
        if (Report.GetProperty("comparison") is { ValueKind: JsonValueKind.Object } diff &&
            diff.TryGetProperty("status", out var state) && !state.ValueEquals("changed") && !state.ValueEquals("unchanged"))
            flags.Add("Could not compare the two images. Check both tabs.");
        return string.Join("\n", flags);
    }

    internal FrameworkElement Body()
    {
        var tabs = new TabControl { Padding = new Thickness(0) };
        void Add(string name, object content) => tabs.Items.Add(new TabItem
        {
            Header = name, Content = content, Padding = new Thickness(12, 5, 12, 5)
        });
        // Far-apart tags come back as separate close-ups. Say how many there are and which marks each one shows.
        int details = Captures.OfType<ViewImage>().Count(p => p.view.StartsWith("detail_", StringComparison.Ordinal));
        string Marks(ViewImage png) => string.Join(", ", Edits().SelectMany(e => e.Result.ValueKind == JsonValueKind.Object &&
                e.Result.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array ? tags.EnumerateArray().ToArray() : [])
            .Where(t => t.ValueKind == JsonValueKind.Object && t.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                png.focus_ids?.Contains(id.GetInt64()) == true && t.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
            .Select(t => Plain(t.GetProperty("text"))).Where(t => t.Length is > 0 and <= 12 && !t.Contains('\n')).Distinct().Take(2));
        foreach (var png in Captures.OfType<ViewImage>())
        {
            string title = png.view switch { "3d" => "3D", "active" => "Active view", "after" => "Preview", _ => Label(png.view) };
            if (png.view.StartsWith("detail_", StringComparison.Ordinal)) title += $" of {details}" + (Marks(png) is { Length: > 0 } marks ? $"  ·  {marks}" : "");
            Add(title, Picture(png));
            if (png.view == "after") tabs.SelectedIndex = tabs.Items.Count - 1;
        }
        int changesIndex = tabs.Items.Count;
        Add(Workflow ? "Steps" : "Changes", Changes());
        if (Report.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array &&
            (records.GetArrayLength() > 0 || Count(Report, "created_count") > 0))
            Add("Records", Records(records));
        var raw = new TextBox
        {
            IsReadOnly = true, FontFamily = new FontFamily("Consolas"), AcceptsReturn = true, Padding = new Thickness(10),
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        raw.Loaded += (_, _) => { if (raw.Text.Length == 0) raw.Text = Regex.Replace(JsonSerializer.Serialize(Report, Readable), @"\p{Cf}", Code); };
        Add("Request and results", raw);
        // Names, staged files and dependencies matter more than a picture here.
        if (Report.GetProperty("review").ValueKind != JsonValueKind.Null || Operation is "delete_elements" or "delete_schedule")
            tabs.SelectedIndex = changesIndex;
        return tabs;
    }

    private FrameworkElement Records(JsonElement records)
    {
        var panel = new DockPanel { Margin = new Thickness(10) };
        int total = Count(Report, "modified_count") + Count(Report, "deleted_count");
        var lines = new List<string>();
        if (Report.TryGetProperty("created_kinds", out var created) && created.GetArrayLength() > 0)
        {
            int n = created.EnumerateArray().Sum(c => Count(c, "count"));
            int count = Count(Report, "created_count");
            // Keep a new sheet and its view ahead of internal sketch records.
            var kinds = created.EnumerateArray().Select(c => (Name: Plain(c.GetProperty("kind")), N: Count(c, "count")))
                .OrderBy(c => c.Name switch
                {
                    "DrawingSheet" or "FloorPlan" or "CeilingPlan" or "Section" or "Elevation" or "Schedule" => 0,
                    "Element" or "Record" or "SketchPlane" or "Sketch" or "<Sketch>" or "Automatic Sketch Dimensions" => 2,
                    _ => 1
                });
            lines.Add((n == count ? $"Created {count:N0}" : $"First {n:N0} of {count:N0} created") + "  ·  " +
                string.Join("  ·  ", kinds.Take(8).Select(c => $"{c.N} {Regex.Replace(c.Name, "(?<=[a-z])(?=[A-Z])", " ")}")) +
                (created.GetArrayLength() > 8 ? "  ·  See all kinds in the last tab." : ""));
        }
        if (total > 0) lines.Add($"Showing {records.GetArrayLength():N0} of {total:N0} existing records marked by Revit. " +
            "Names are from before the edit. A modified record can be an indirect change.");
        var header = new TextBlock
        {
            Text = string.Join("\n", lines),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 10)
        };
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        if (total == 0) return panel;
        var table = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserReorderColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, HorizontalGridLinesBrush = SystemColors.ControlLightBrush, RowHeight = 29,
            ItemsSource = records.EnumerateArray().Select(row => new
            {
                Action = Plain(row.GetProperty("action")), Id = row.GetProperty("id").GetInt64(),
                Kind = row.TryGetProperty("kind", out var kind) ? Regex.Replace(Plain(kind), "(?<=[a-z])(?=[A-Z])", " ") : "Record",
                Element = Plain(row.GetProperty("label")).ReplaceLineEndings(" ")
            }).ToArray()
        };
        var cell = new Style(typeof(TextBlock));
        cell.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        cell.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(5, 0, 5, 0)));
        cell.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        cell.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Text") { RelativeSource = System.Windows.Data.RelativeSource.Self }));
        void Column(string key, string title, DataGridLength width) => table.Columns.Add(new DataGridTextColumn
        {
            Header = title, Binding = new System.Windows.Data.Binding(key), Width = width, ElementStyle = cell
        });
        Column("Action", "Change", 96);
        Column("Id", "Element ID", 110);
        Column("Kind", "Kind", 132);
        Column("Element", "Original name or mark", new DataGridLength(1, DataGridLengthUnitType.Star));
        panel.Children.Add(table);
        return panel;
    }

    private FrameworkElement Changes()
    {
        var list = new StackPanel { Margin = new Thickness(12, 8, 12, 8) };
        int step = 0;
        foreach (var (name, input, result) in Edits())
        {
            if (Workflow)
            {
                string title = $"{step + 1}. {Label(name)}";
                if (Result.TryGetProperty("steps", out var rows) && step < rows.GetArrayLength() &&
                    rows[step].TryGetProperty("target_view", out var view) && view.ValueKind == JsonValueKind.String)
                    title += "    ·    " + Plain(view);
                list.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontSize = 15,
                    FontWeight = FontWeights.SemiBold, Margin = new Thickness(3, step++ == 0 ? 2 : 14, 0, 2) });
            }
            list.Children.Add(Table(name, input, result));
        }
        return new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static string PlaneText(JsonElement plane)
    {
        string basis = plane.GetProperty("reference").GetString()!;
        if (basis == "unlimited") return "Unlimited";
        var level = plane.GetProperty("level_name");
        string label = level.ValueKind == JsonValueKind.String ? Plain(level) : Label(basis);
        double offset = plane.GetProperty("offset_mm").GetDouble();
        var elevation = plane.TryGetProperty("project_z_ft", out var z) && z.ValueKind == JsonValueKind.Number
            ? $"  ·  Project elevation {z.GetDouble() * 304.8:0.##} mm" : "";
        return $"{label}  {offset:+0.######;-0.######;0} mm{elevation}";
    }

    private static string Position(JsonElement state)
    {
        if (state.ValueKind == JsonValueKind.Null) return "No point or curve reported";
        if (state.ValueKind == JsonValueKind.True) return "Pinned";
        if (state.ValueKind == JsonValueKind.False) return "Unpinned";
        if (state.TryGetProperty("hand_flipped", out _))
            return $"Hand {(Is(state, "hand_flipped") ? "flipped" : "not flipped")}\nFacing {(Is(state, "facing_flipped") ? "flipped" : "not flipped")}";
        static string Coord(JsonElement point) =>
            "(" + string.Join(", ", point.EnumerateArray().Select(p => p.GetDouble().ToString("0.######", System.Globalization.CultureInfo.InvariantCulture))) + ")";
        if (state.TryGetProperty("point", out var point))
            return Coord(point) + (state.TryGetProperty("degrees", out var angle) && angle.ValueKind == JsonValueKind.Number ?
                $"\nRotation {angle.GetDouble():0.######}°" : "");
        if (state.TryGetProperty("start", out var start) && state.TryGetProperty("end", out var end))
            return $"{Plain(state.GetProperty("curve"))} from {Coord(start)}\nto {Coord(end)}";
        return Plain(state);
    }

    private Grid Table(string name, JsonElement input, JsonElement result)
    {
        var grid = new Grid();
        JsonElement items = default;
        bool Has(string key) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty(key, out items) && items.ValueKind == JsonValueKind.Array;
        bool parameters = ParameterEdit(name) && Has("updates");
        bool deletes = (name is "delete_elements" or "delete_schedule") && Has("targets");
        bool transform = !parameters && !deletes && Has("transforms");
        foreach (double weight in transform ? new[] { 1.1, 1.25, 1.25 } : parameters ? new[] { 1.4, 1.2, 1.7, 1.9 } : deletes ? [1, 1.4, 2.4, 0.7] : [1, 2.6])
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
        void Row(params string[] fields)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < fields.Length; ++i)
            {
                string field = fields[i];
                var cell = new TextBlock
                {
                    Text = field.Length <= 400 ? field : field[..(char.IsHighSurrogate(field[399]) ? 399 : 400)] + "… (all in the last tab)",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 5, 10, 5),
                    FontWeight = row == 0 || fields[0] == "Preview result" || transform && fields.Length == 3 && fields[0] == "Element" ? FontWeights.SemiBold : FontWeights.Normal
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, i);
                if (i == fields.Length - 1) Grid.SetColumnSpan(cell, grid.ColumnDefinitions.Count - i);
                grid.Children.Add(cell);
            }
        }
        // A stored set is only a handle. Say which elements it holds and how they were chosen.
        bool Chosen()
        {
            if (!input.TryGetProperty("result_handle", out var handle) || !Report.TryGetProperty("sets", out var sets)) return false;
            var match = sets.EnumerateArray().FirstOrDefault(s => s.GetProperty("handle").ValueEquals(handle.GetString()));
            if (match.ValueKind != JsonValueKind.Object) return false;
            var source = match.GetProperty("source");
            int count = Count(match, "count");
            string population = count == 1 ? "1 element" : $"{count:N0} elements";
            Row("Element set", population + (source.ValueEquals("explicit") ? " selected by ID" : $" from {Plain(source)}") +
                (match.GetProperty("criteria").ValueKind == JsonValueKind.Object ? $"\n{Plain(match.GetProperty("criteria"))}" : ""));
            return true;
        }
        if (parameters)
        {
            // Use Revit's display text. Keep the ID for references and
            // disambiguate different values rounded to the same text.
            static string Value(JsonElement row, string key, string display)
            {
                var raw = row.GetProperty(key);
                if (raw.ValueKind == JsonValueKind.String) return raw.ValueEquals("") ? "(empty)" : $"“{Plain(raw)}”";
                if (raw.ValueKind != JsonValueKind.Number || !row.TryGetProperty(display, out var text) ||
                    text.ValueKind != JsonValueKind.String || text.ValueEquals("") || Plain(text) == Plain(raw))
                    return Plain(raw);
                if (row.TryGetProperty("storage", out var storage) && storage.ValueEquals("ElementId"))
                    return $"{Plain(text)}  (ID {Plain(raw)})";
                if (row.TryGetProperty(key == "before" ? "display_value" : "before_display", out var other) &&
                    other.ValueKind == JsonValueKind.String && other.ValueEquals(text.GetString()))
                    return $"{Plain(text)}  (raw {Plain(raw)})";
                return Plain(text);
            }
            Row("Element", "Parameter", "Before", "After");
            Chosen();
            int shown = items.GetArrayLength(), written = Count(result, "written");
            if (shown < written) Row($"Showing {shown} of {written:N0}", "Split the edit to inspect every value.");
            foreach (var u in items.EnumerateArray())
                Row(u.TryGetProperty("element", out var label) ? $"{Plain(label)}  ({u.GetProperty("element_id")})" : u.GetProperty("element_id").ToString(),
                    Plain(u.GetProperty("parameter_name")), Value(u, "before", "before_display"), Value(u, "after", "display_value"));
            return grid;
        }
        if (deletes)
        {
            Row("Element ID", "Category", "Mark and name", "Pinned");
            Chosen();
            foreach (var t in items.EnumerateArray())
            {
                string label = Plain(t.GetProperty("name"));
                if (t.TryGetProperty("mark", out var mark) && mark.ValueKind == JsonValueKind.String && !mark.ValueEquals(""))
                    label = $"{Plain(mark)}  ·  {label}";
                Row(t.GetProperty("element_id").ToString() + (Is(t, "dependent") ? " (dependent)" : ""),
                    Plain(t.GetProperty("category")), label, Is(t, "pinned") ? "Yes" : "No");
            }
            return grid;
        }
        if (!Workflow && Report.GetProperty("review") is { ValueKind: JsonValueKind.Object } staged)
        {
            Row("File", "Prepared for this edit");
            foreach (var field in staged.EnumerateObject()) Row(Label(field.Name), Plain(field.Value));
        }
        Row("Input", "Requested value");
        foreach (var field in input.EnumerateObject())
        {
            if (field.Name is "document_id" or "pixel_size" or "verify_snapshot_id" || field.Name.StartsWith("capture", StringComparison.Ordinal)) continue;
            if (field.Name == "result_handle" && Chosen()) continue;
            string label = field.Name switch
            {
                "element_ids" => "Element IDs", "view_id" => "View ID",
                "offset_ft" => "Offset (ft)", "pivot_ft" => "Pivot (ft)", "degrees" => "Rotation (degrees)",
                _ => Label(field.Name)
            };
            Row(label, Plain(field.Value));
        }
        if (transform)
        {
            bool copy = name == "copy_elements";
            if (name is "move_elements" or "rotate_elements" or "copy_elements")
                Row("Location", "X, Y, Z in model feet. Rounded to six decimals.");
            int count = Count(result, "count");
            if (items.GetArrayLength() < count)
                Row($"Showing {items.GetArrayLength()} of {count:N0}", "Split the edit to inspect every target.");
            Row("Element", "Before", "After");
            foreach (var row in items.EnumerateArray())
            {
                string id = copy ? "New in preview" : $"ID {row.GetProperty("element_id")}";
                Row($"{Plain(row.GetProperty("element"))}\n{id}", copy ? "—" : Position(row.GetProperty("before")),
                    Position(row.GetProperty("after")));
            }
            return grid;
        }
        // Revit already resolved names for the requested IDs. Repeat them here, one line per item.
        if (result.ValueKind != JsonValueKind.Object) return grid;
        Row("Preview result", "Measured by Revit");
        foreach (var field in result.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Null || field.Name == "status" ||
                field.Value.ValueKind == JsonValueKind.Number && field.Value.GetRawText() == "0" && Regex.IsMatch(field.Name, "(count|targets|skipped.*|unchanged)$") ||
                input.TryGetProperty(field.Name, out var same) && same.GetRawText() == field.Value.GetRawText()) continue;
            if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() == 0 || field.Value[0].ValueKind != JsonValueKind.Object)
            {
                if (Plain(field.Value) is { Length: > 0 } text) Row(Label(field.Name), text);
                continue;
            }
            int n = field.Value.GetArrayLength();
            for (int i = 0; i < Math.Min(n, 20); i++)
            {
                var value = field.Value[i];
                if (field.Name == "placements" && value.TryGetProperty("title_on_sheet", out var title) &&
                    title.ValueKind == JsonValueKind.String && value.TryGetProperty("name", out var viewName))
                    Row("Title setting", Plain(title) + (title.ValueEquals(viewName.GetString()) ? "" : $"  ·  View {Plain(viewName)}")
                        + (value.TryGetProperty("label_measured", out var label) && label.ValueKind == JsonValueKind.False
                            ? "  ·  No label measured" : ""));
                if (field.Name == "sheets" && value.TryGetProperty("renumbered_revision_ids", out var renumbered))
                {
                    string caption = Plain(value.GetProperty("sheet_number")) + "  ·  " + Plain(value.GetProperty("sheet_name"));
                    if (value.TryGetProperty("sheet_collection", out var collection) && collection.ValueKind == JsonValueKind.Object)
                        caption += "  ·  " + Plain(collection.GetProperty("name"));
                    Row("Sheet", caption + "  ·  " + Plain(value.GetProperty("sheet_id")));
                    Row("Explicit revisions", Plain(value.GetProperty("previous_revision_ids")) + "  →  " + Plain(value.GetProperty("revision_ids")));
                    foreach (var id in renumbered.EnumerateArray())
                    {
                        string key = id.GetRawText();
                        Row("Revision " + key, Plain(value.GetProperty("previous_revision_numbers").GetProperty(key))
                            + "  →  " + Plain(value.GetProperty("revision_numbers").GetProperty(key)));
                    }
                    continue;
                }
                if (field.Name == "views" && value.ValueKind == JsonValueKind.Object &&
                    value.TryGetProperty("view_range", out var range) && range.ValueKind == JsonValueKind.Object)
                {
                    bool prior = value.TryGetProperty("previous_view_range", out var before) && before.ValueKind == JsonValueKind.Object;
                    Row("Plan", $"{Plain(value.GetProperty("name"))}  ·  {value.GetProperty("id")}");
                    static string Control(JsonElement r) => Is(r, "template_controlled") ? "View template" : "View";
                    Row("Range control", prior ? $"{Control(before)}  →  {Control(range)}" : Control(range));
                    foreach (var key in new[] { "cut", "top", "bottom", "depth" })
                    {
                        string after = PlaneText(range.GetProperty(key));
                        Row(Label(key), prior ? $"{PlaneText(before.GetProperty(key))}  →  {after}" : after);
                    }
                    if (!Is(range, "valid")) Row("Range errors", Plain(range.GetProperty("errors")));
                    Row("View settings", string.Join("  ·  ", value.EnumerateObject()
                        .Where(p => p.Name is not ("view_range" or "previous_view_range" or "id" or "name") && p.Value.ValueKind != JsonValueKind.Null)
                        .Select(p => $"{Label(p.Name)} {Plain(p.Value)}")));
                }
                else Row(i == 0 ? Label(field.Name) : "", Plain(value));
            }
            if (n > 20) Row("", $"First 20 of {n}. The rest are in the last tab.");
        }
        return grid;
    }

    private readonly List<Action> pictures = [];
    private int shownArea;
    private bool zoom = true;

    private FrameworkElement Picture(ViewImage png)
    {
        using var source = new MemoryStream(png.data, writable: false);
        var full = BitmapFrame.Create(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var image = new Image { Source = full, Stretch = Stretch.Uniform };
        var area = new DockPanel { LastChildFill = true, Background = Brushes.White };
        var crops = new List<Int32Rect>();
        if (Report.GetProperty("comparison") is { ValueKind: JsonValueKind.Object } pair &&
            pair.TryGetProperty("bounds_inclusive_px", out var box) && box.ValueKind == JsonValueKind.Object)
            foreach (var b in Report.TryGetProperty("areas_inclusive_px", out var areas) && areas.ValueKind == JsonValueKind.Array &&
                areas.GetArrayLength() > 0 ? areas.EnumerateArray().ToArray() : [box])
            {
                int x = Math.Max(0, b.GetProperty("left").GetInt32() - 96);
                int y = Math.Max(0, b.GetProperty("top").GetInt32() - 96);
                int w = Math.Min(full.PixelWidth, b.GetProperty("right").GetInt32() + 97) - x;
                int h = Math.Min(full.PixelHeight, b.GetProperty("bottom").GetInt32() + 97) - y;
                if (w > 0 && h > 0) crops.Add(new(x, y, w, h));
            }
        if (crops.Count > 1 || crops.Count == 1 && (crops[0].Width < full.PixelWidth * .8 || crops[0].Height < full.PixelHeight * .8))
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 6, 10, 6) };
            var toggle = new CheckBox { Foreground = Brushes.Black, IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
            var next = new Button { Content = "Next area", Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2), Visibility = crops.Count > 1 ? Visibility.Visible : Visibility.Collapsed };
            bar.Children.Add(toggle);
            bar.Children.Add(next);
            DockPanel.SetDock(bar, Dock.Bottom);
            area.Children.Add(bar);
            // The before and preview tabs share one position.
            void Update()
            {
                toggle.Content = crops.Count == 1 ? "Focus on changed area" : $"Focus on area {shownArea + 1} of {crops.Count}";
                toggle.IsChecked = zoom;
                image.Source = zoom ? new CroppedBitmap(full, crops[shownArea]) : full;
            }
            pictures.Add(Update);
            toggle.Click += (_, _) => { zoom = toggle.IsChecked == true; pictures.ForEach(p => p()); };
            next.Click += (_, _) => { zoom = true; shownArea = (shownArea + 1) % crops.Count; pictures.ForEach(p => p()); };
            Update();
        }
        area.Children.Add(image);
        return area;
    }
}
