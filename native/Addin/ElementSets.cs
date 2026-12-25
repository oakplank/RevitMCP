using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// A session is owned by one pipe and one open document. Retain identities,
// never live element wrappers or the results of parameter reads.
internal sealed partial class BimSession(Document document) : IDisposable
{
    internal Document Document { get; } = document;
    internal string BoundId { get; } = ModelTools.DocumentId(document);
    internal string BoundTitle { get; } = document.Title;
    internal Guid SnapshotOwner { get; } = Guid.NewGuid();
    private sealed record Set(string Handle, string Source, (long Id, string UniqueId)[] Members, bool Explicit,
        string? Label, FilterRule? Rule, ModelTools.SetExclusion[] Exclusions);
    private readonly List<Set> sets = [];
    private const int MaxMembers = 50_000;
    private const int Capacity = 100_000;
    private const int Slots = 12;
    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    // An ordinary lookup may displace another automatic snapshot, never an
    // explicitly saved one. Store all members or none, regardless of the page.
    internal void AttachSet(Dictionary<string, object?> result, IReadOnlyList<ElementId> ids,
        string source, JsonElement args, CancellationToken token, bool required = false,
        string? filter = null, long? viewId = null, int? portCount = null, string? portStates = null,
        ModelTools.QueryCoverage? coverage = null)
    {
        if (args.TryGetProperty("store", out var flag))
        {
            if (!flag.GetBoolean()) return;
            required = true;
        }
        if (!required && ids.Count == 0) return;
        if (ids.Count > MaxMembers)
        {
            const string message = "Narrow the filter to at most 50,000 elements before storing.";
            if (required) throw new ArgumentException(message);
            result["storage_warning"] = message;
            return;
        }
        // Filter queries already report scope, including unstored results.
        var options = filter is "filter_elements" or "filter_stored_elements_by_parameter"
            ? null : new ModelTools.DesignScope(Document);
        var members = ids.Select(id =>
        {
            token.ThrowIfCancellationRequested();
            var e = Document.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            options?.Add(e);
            return (id.Value, e.UniqueId);
        }).ToArray();
        options?.Report(result);
        var label = args.TryGetProperty("label", out var note) ? note.GetString()!.Trim() : null;
        var rule = FilterRule.Capture(filter, args, viewId, portCount, portStates);
        var exclusions = coverage?.Exclusions().ToArray() ?? [];
        if (args.TryGetProperty("result_handle", out var key) && (source == "explicit" || coverage != null))
        {
            var original = Find(key);
            // A frozen refinement may outlive its parent. Keep the original
            // filter caveats without retaining an unlimited chain of samples.
            exclusions = exclusions.Concat(original.Exclusions).Distinct().Take(32).ToArray();
        }
        if (filter == null && source == "explicit" && args.TryGetProperty("result_handle", out key))
        {
            var original = Find(key);
            if (!args.TryGetProperty("snapshot", out var freeze) || !freeze.GetBoolean())
            {
                rule = original.Rule;
                label ??= original.Label;
                source = original.Source;
            }
        }
        if (rule != null) result["verify_on_edit"] = true;
        var same = sets.Find(s => s.Rule == rule && s.Label == label &&
            s.Exclusions.SequenceEqual(exclusions) && s.Members.AsSpan().SequenceEqual(members));
        if (same != null)
        {
            sets.Remove(same);
            sets.Add(same with { Explicit = required || same.Explicit });
            result["result_handle"] = same.Handle;
            return;
        }
        // A changed model can never accept that preview, even if the
        // user later undoes the change. Release only its reservation.
        var reserved = preview is { Expired: false } pending && pending.Revision == Revision()
            ? pending.InputSets : null;
        if (!MakeRoom(members.Length, required, rule?.Parent, reserved))
        {
            result.Remove("verify_on_edit");
            bool pendingInputs = reserved?.Count > 0;
            if (required) throw new ArgumentException("No room within 12 sets or 100,000 members. Narrow the source set." +
                (pendingInputs ? " A pending preview reserves its input sets." : ""));
            result["storage_warning"] = pendingInputs
                ? "No set was stored. Saved sets and pending previews reserve space. Use store=true only to replace a set outside the preview."
                : "No set was stored. Use store=true to replace an older saved set.";
            return;
        }
        var item = new Set(NewToken(), source, members, required, label, rule, exclusions);
        sets.Add(item);
        result["result_handle"] = item.Handle;
    }

    private Set Find(JsonElement key) => sets.Find(s => key.ValueEquals(s.Handle))
        ?? throw new ArgumentException("Unknown or expired result_handle. Run the filter again on this connection.");

    private sealed record FilterRule(string Operation, string Input, string? Parent, int? PortCount, string? PortStates)
    {
        internal static FilterRule? Capture(string? operation, JsonElement args, long? viewId, int? portCount, string? portStates)
        {
            if (operation == null || !args.TryGetProperty("verify_on_edit", out var check) || !check.GetBoolean())
                return null;
            // A page and an edit must describe the same population. Store only
            // membership criteria and bind an implicit view to its actual ID.
            var fields = args.EnumerateObject()
                .Where(p => p.Name is not ("limit" or "offset" or "store" or "label" or "verify_on_edit" or "parameter_names" or "table"))
                .OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value);
            if (viewId != null)
            {
                fields.Remove("view_name");
                fields["view_id"] = JsonSerializer.SerializeToElement(viewId.Value);
            }
            return new(operation, JsonSerializer.Serialize(fields),
                fields.TryGetValue("result_handle", out var parent) ? parent.GetString() : null, portCount, portStates);
        }
    }

    // Evict a leaf so no retained filter loses its input. Plan all evictions
    // first: an unsuccessful reservation must not retire any existing handle.
    private bool MakeRoom(int size, bool required, string? parent, HashSet<string>? reserved)
    {
        var keep = sets.ToList();
        while (keep.Count >= Slots || keep.Sum(s => s.Members.Length) + size > Capacity)
        {
            bool Leaf(Set item) => item.Handle != parent && reserved?.Contains(item.Handle) != true &&
                !keep.Any(s => s.Rule?.Parent == item.Handle);
            var victim = keep.Find(s => !s.Explicit && Leaf(s)) ?? (required ? keep.Find(Leaf) : null);
            if (victim == null) return false;
            keep.Remove(victim);
        }
        sets.RemoveAll(s => !keep.Contains(s));
        return true;
    }

    internal sealed class ConnectionUnavailableException(string message) : InvalidOperationException(message);

    private sealed class StaleMemberException(string handle, long id)
        : InvalidOperationException($"Stored element {id} is missing or replaced in source set {handle}. Refresh that set and its refinements.")
    {
        internal string Handle { get; } = handle;
        internal long MemberId { get; } = id;
    }

    internal object List(JsonElement args, CancellationToken token)
    {
        object Describe(Set s) => new
        {
            result_handle = s.Handle, count = s.Members.Length, source = s.Source, label = s.Label,
            saved = s.Explicit, verify_on_edit = s.Rule != null
        };
        if (!args.TryGetProperty("result_handle", out var key))
            return new { status = "success", sets = sets.Select(Describe) };

        var target = Find(key);
        var checks = new List<object>();
        bool current;
        try { current = Check(target, token, [], checks); }
        catch (StaleMemberException error)
        {
            // Inspection can explain the stale source. Resolving it for use must still fail.
            return new { status = "success", set = Describe(target), current = false, checks,
                stale_source_handle = error.Handle, missing_or_replaced_id = error.MemberId, reason = error.Message };
        }
        catch (ConnectionUnavailableException error)
        {
            return new { status = "success", set = Describe(target), current = false, checks, recheck_incomplete = true, reason = error.Message };
        }
        return new { status = "success", set = Describe(target), current, checks };
    }

    // Recheck once per distinct input before starting the transaction group.
    // Never silently change the targets to today's matches. Reads and diffs
    // still use the original identities, including after our own edits.
    private HashSet<string> VerifyEditTargets(JsonElement args, CancellationToken token, List<ModelTools.SetExclusion> exclusions)
    {
        var seen = new HashSet<string>();
        void Verify(JsonElement input)
        {
            if (input.TryGetProperty("result_handle", out var key))
                Check(Find(key), token, seen, null, exclusions);
        }
        Verify(args);
        if (args.TryGetProperty("steps", out var steps))
            foreach (var step in steps.EnumerateArray()) Verify(step.GetProperty("input"));
        return seen;
    }

    // A handle means little to the reviewer. Include the population and
    // actual criteria, including any earlier sets used by a refinement.
    private IEnumerable<object> ReviewSets(HashSet<string> handles) =>
        sets.Where(s => handles.Contains(s.Handle)).Select(s => new
        {
            handle = s.Handle, source = s.Source, count = s.Members.Length,
            criteria = s.Rule is { } rule ? JsonSerializer.Deserialize<JsonElement>(rule.Input) : (JsonElement?)null,
            ids = s.Members.Take(500).Select(m => m.Id), ids_truncated = s.Members.Length > 500
        });

    private bool Check(Set set, CancellationToken token, HashSet<string> seen, List<object>? details,
        List<ModelTools.SetExclusion>? exclusions = null)
    {
        if (!seen.Add(set.Handle)) return true;
        if (set.Rule is not { } rule)
        {
            if (details != null) ValidateMembers(set, token);
            exclusions?.AddRange(set.Exclusions);
            return true;
        }
        using var query = JsonDocument.Parse(rule.Input);
        var args = query.RootElement;
        if (args.TryGetProperty("result_handle", out var parent) && !Check(Find(parent), token, seen, details, exclusions))
            return false;
        var coverage = exclusions != null && rule.Operation is "filter_elements" or "filter_stored_elements_by_parameter"
            ? new ModelTools.QueryCoverage(Document, args, exclusionsOnly: true) : null;
        int? currentPorts = null;
        string? currentStates = null;
        IReadOnlyList<ElementId> matches = rule.Operation switch
        {
            "filter_elements" => ModelTools.MatchingIds(Document, args, token, out _, this, coverage),
            "inspect_mep_connections" => ModelTools.ConnectionMatches(this, args, token, out currentPorts, out currentStates),
            "filter_stored_elements_by_parameter" => ModelTools.RefinedIds(this, args, token, coverage),
            "get_active_view_elements" => ModelTools.ViewIds(Document, new ElementId(args.GetProperty("view_id").GetInt64()), args),
            _ => throw new InvalidOperationException("Unknown stored filter. Refresh the set.")
        };
        if (coverage != null) exclusions!.AddRange(coverage.Exclusions());
        var remaining = set.Members.Select(m => m.Id).ToHashSet();
        var added = matches.Where(id => !remaining.Remove(id.Value)).Select(id => id.Value).ToArray();
        bool sameOwners = remaining.Count == 0 && added.Length == 0;
        bool same = sameOwners && rule.PortCount == currentPorts && rule.PortStates == currentStates;
        if (details != null)
        {
            var comparison = new Dictionary<string, object?>
            {
                ["result_handle"] = set.Handle, ["operation"] = rule.Operation, ["input"] = args.Clone(),
                ["saved_count"] = set.Members.Length, ["current_count"] = matches.Count,
                ["added_count"] = added.Length, ["removed_count"] = remaining.Count,
                ["added_sample"] = added.Take(5), ["removed_sample"] = remaining.Order().Take(5)
            };
            if (currentPorts != null)
            {
                comparison["saved_matching_ports"] = rule.PortCount;
                comparison["current_matching_ports"] = currentPorts;
                if (sameOwners) comparison["port_states_changed"] = rule.PortStates != currentStates;
            }
            details.Add(comparison);
            // Keep the comparison even when a removed member was deleted.
            ValidateMembers(set, token);
        }
        else if (sameOwners && !same && currentPorts == rule.PortCount)
            throw new InvalidOperationException("The same elements have different port states. Nothing ran. Inspect the connections again.");
        else if (sameOwners && !same)
            throw new InvalidOperationException($"The same elements now have {currentPorts} matching ports instead of {rule.PortCount}. Nothing ran. Inspect the connections again.");
        else if (!same)
            throw new InvalidOperationException($"Filter membership changed for {set.Handle}: {added.Length} added, {remaining.Count} removed. Nothing ran. Inspect with list_stored_elements and rerun the filter. If your edit changed the filtered field, use store_elements with this handle and snapshot=true to keep the original IDs.");
        return same;
    }

    // A handle alone always means exact equality. A small difference can
    // identify every changed element without repeating a long list of IDs.
    private (string? Exact, object? Delta) ChangedTargets(JsonElement args, long[] changed)
    {
        if (changed.Length == 0 || !args.TryGetProperty("result_handle", out var key)) return default;
        var set = sets.Find(s => key.ValueEquals(s.Handle));
        if (set == null || Math.Abs(set.Members.Length - changed.Length) > ModelTools.SetPageSize) return default;
        var remaining = set.Members.Select(m => m.Id).ToHashSet();
        var additional = new List<long>();
        foreach (long id in changed)
        {
            if (remaining.Remove(id)) continue;
            if (additional.Count == ModelTools.SetPageSize) return default;
            additional.Add(id);
        }
        if (remaining.Count + additional.Count > ModelTools.SetPageSize) return default;
        if (remaining.Count == 0 && additional.Count == 0) return (set.Handle, null);
        if (changed.Length <= 20 && additional.Count == 0) return default;
        return (null, new { base_handle = set.Handle, except_ids = remaining.Order(), additional_ids = additional });
    }

    internal ElementId[] ResolveSet(JsonElement key, CancellationToken token, int limit = MaxMembers)
    {
        var stored = Find(key);
        if (stored.Members.Length > limit) throw new ArgumentException($"Narrow the set to {limit} elements or fewer.");
        var ids = ValidateMembers(stored, token);
        sets.Remove(stored);
        sets.Add(stored);
        return ids;
    }

    private ElementId[] ValidateMembers(Set stored, CancellationToken token) =>
        stored.Members.Select(member =>
        {
            token.ThrowIfCancellationRequested();
            var id = new ElementId(member.Id);
            if (Document.GetElement(id)?.UniqueId != member.UniqueId)
                throw new StaleMemberException(stored.Handle, member.Id);
            return id;
        }).ToArray();

    internal ElementId[] Resolve(UIDocument ui, JsonElement args, CancellationToken token, int limit = MaxMembers)
    {
        ElementId[] ids;
        if (args.TryGetProperty("result_handle", out var key))
            ids = ResolveSet(key, token, limit);
        else if (args.TryGetProperty("use_active_selection", out var use) && use.GetBoolean())
        {
            var picked = WorkingView.Selection(ui);
            if (picked.Any(p => p.Detail != null))
                throw new ArgumentException("The selection includes linked elements or parts. Read get_active_selection and supply whole host element_ids. Nothing was selected by inference.");
            ids = picked.Select(p => new ElementId(p.Host)).ToArray();
        }
        else ids = ModelTools.Ids(args, "element_ids").Select(i => new ElementId(i)).ToArray();
        if (ids.Length > limit) throw new ArgumentException($"Use at most {limit} elements.");
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Duplicate element ID.");
        return ids;
    }
}

internal static partial class ModelTools
{
    internal const int SetPageSize = 5;

    private static bool Flag(JsonElement args, string key, bool fallback = false) =>
        args.TryGetProperty(key, out var value) ? value.GetBoolean() : fallback;

    private static Dictionary<string, object?> SetPage(BimSession session, IReadOnlyList<ElementId> ids, JsonElement args,
        string source, CancellationToken token, bool store = false, string? filter = null, long? viewId = null,
        QueryCoverage? coverage = null)
    {
        var result = args.TryGetProperty("table", out var table)
            ? ParameterTable(session.Document, ids, args, table, token)
            : Elements(session.Document, ids, args);
        session.AttachSet(result, ids, source, args, token, store, filter, viewId, coverage: coverage);
        return result;
    }

    private static object ActiveSelection(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var picks = WorkingView.Selection(ui);
        if (picks.All(p => p.Detail == null))
            return SetPage(session, picks.Select(p => new ElementId(p.Host)).ToArray(), args, "selection", token);
        // Never promote a picked face to its owner or a linked item to an
        // entire link. Mixed selections cannot form a host element set.
        int offset = Number(args, "offset", 0);
        int limit = Number(args, "limit", SetPageSize);
        var references = picks.Skip(offset).Take(limit).Select(p => new
        {
            host_element_id = p.Linked == null ? (long?)p.Host : null,
            link_instance_id = p.Linked != null ? (long?)p.Host : null,
            linked_element_id = p.Linked,
            kind = p.Linked != null ? "linked" : p.Detail != null ? "part" : "element"
        }).ToArray();
        bool more = limit > 0 && offset + (long)references.Length < picks.Length;
        return new
        {
            status = "success", references, count = references.Length, total = picks.Length,
            has_more = more, next_offset = more ? (int?)(offset + references.Length) : null,
            note = "Linked or partial references selected. No host set was stored. Use both linked IDs for linked reads. Only supply whole host element_ids for host edits."
        };
    }

    private static object ActiveElements(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var view = ResolveView(ui, args);
        var ids = ViewIds(session.Document, view.Id, args);
        return SetPage(session, ids, args, $"view {view.Id.Value}", token,
            filter: "get_active_view_elements", viewId: view.Id.Value);
    }

    internal static ElementId[] ViewIds(Document doc, ElementId view, JsonElement args)
    {
        if (!FilteredElementCollector.IsViewValidForElementIteration(doc, view))
            throw new ArgumentException($"Cannot collect elements in view {view.Value}.");
        using var collector = new FilteredElementCollector(doc, view);
        var categories = Names(args, "category_names").Select(n => CategoryId(doc, n)).ToArray();
        if (categories.Length > 0) collector.WherePasses(new ElementMulticategoryFilter(categories));
        return collector.WhereElementIsNotElementType().ToElementIds().OrderBy(id => id.Value).ToArray();
    }

    private static object Refine(BimSession session, JsonElement args, CancellationToken token)
    {
        var coverage = new QueryCoverage(session.Document, args);
        var page = SetPage(session, RefinedIds(session, args, token, coverage), args,
            $"{Text(args, "parameter_name")} {Text(args, "operator") ?? "equals"}", token, true, "filter_stored_elements_by_parameter", coverage: coverage);
        coverage.Report(page);
        return page;
    }

    internal static ElementId[] RefinedIds(BimSession session, JsonElement args, CancellationToken token, QueryCoverage? coverage = null)
    {
        var op = Text(args, "operator") ?? "equals";
        var values = args.TryGetProperty("values", out var input) ? input.EnumerateArray().Select(v => v.GetString()!).ToArray() : [];
        if ((op is "blank" or "missing" or "blank_or_missing" or "populated" or "ambiguous") != (values.Length == 0))
            throw new ArgumentException("Provide values for text comparisons only. Use blank, missing, blank_or_missing, ambiguous or populated without values.");
        var name = Text(args, "parameter_name")!;
        if (name.Length == 0) throw new ArgumentException("Provide a nonblank parameter_name.");
        var classify = Classifier(session.Document, name,
            compareText: op is not ("blank" or "missing" or "ambiguous"));
        var comparison = Flag(args, "case_sensitive") ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool Matches(ElementId id)
        {
            token.ThrowIfCancellationRequested();
            var element = session.Document.GetElement(id);
            var result = CompareText(classify(element), op, values, comparison);
            if (result.Pass) coverage?.Include(element);
            else if (result.State != null) coverage?.Record(0, result.State, id.Value);
            return result.Pass;
        }
        return session.ResolveSet(args.GetProperty("result_handle"), token).Where(Matches).ToArray();
    }
}
