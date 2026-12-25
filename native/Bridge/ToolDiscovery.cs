using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitMCP;

// Only exact, authorized names can run. Search is a local read, even if the
// query is an exact match. No last-search state is needed to call a tool.
internal sealed class ToolDiscovery
{
    private const string Read = "revit_read", Preview = "revit_preview", Action = "revit_action";
    private static readonly ToolSpec Find = new("find_revit_tools",
        "Use query=index once for operations by route and guide names. Use operation for a schema, operation and field for one input, guide for steps or compare for up to five competing options. Optional keyword query. Use intent=read or edit to narrow results.",
        """{"type":"object","properties":{"intent":{"type":"string","enum":["read","edit"]},"guide":{"type":"string","minLength":1,"maxLength":40},"query":{"type":"string","maxLength":512},"compare":{"type":"array","minItems":1,"maxItems":5,"items":{"type":"string","minLength":1,"maxLength":100}},"operation":{"type":"string","minLength":1,"maxLength":100},"field":{"type":"string","minLength":1,"maxLength":160}},"additionalProperties":false}""");

    private const string CallSchema = """
        {"type":"object","properties":{"operation":{"type":"string","minLength":1,"maxLength":100},"input":{"type":"object"}},"required":["operation"],"additionalProperties":false}
        """;
    private static readonly ToolSpec[] Routes =
    [
        new(Read, "Read data or capture_revit_view. Pages default to 5 rows or 50 with table. Follow next_offset. Use filter_elements with limit=0 for a result_handle.", CallSchema),
        new(Preview, "Preview BIM edits with input.document_id. Rolls back and replaces the previous BIM preview. Combine related edits in one workflow. Inspect before commit_bim_edit.", CallSchema),
        new(Action, "Immediate selection, view activation, notes or PDF/DWG export.", CallSchema)
    ];

    private sealed record Entry(ToolSpec Spec, string Topic, string Tool, SavedWorkflow? Workflow = null, string? Receipt = null)
    {
        internal bool ReadOnly => !ToolCatalog.HasSideEffects(Tool);
        private readonly HashSet<string>[] requests = RevitRequests.Phrases.GetValueOrDefault(Spec.Name, "")
            .Split('|', StringSplitOptions.RemoveEmptyEntries).Select(Words).Where(p => p.Count >= 2).ToArray();

        private readonly HashSet<string> purpose = Words(Spec.Description.Split('.', 2)[0]);
        internal readonly HashSet<string> Name = Words(Spec.Name);
        private readonly HashSet<string>[] choices = Spec.Input.GetProperty("properties").EnumerateObject()
            .Where(p => !BimCatalog.PreviewField(p.Name) && p.Value.TryGetProperty("enum", out _))
            .SelectMany(p => p.Value.GetProperty("enum").EnumerateArray()).Select(v => Words(v.GetString()!)).ToArray();
        private readonly HashSet<string> details = Words(Spec.Description + " " + string.Join(' ',
            Spec.Input.GetProperty("properties").EnumerateObject().Select(p => p.Name).Where(p => !BimCatalog.PreviewField(p))));

        private readonly HashSet<string> use = Words(BimGuides.Purposes.GetValueOrDefault(Spec.Name, ""));

        internal readonly HashSet<string> Verbs = Words(Spec.Name.Split('_')[0] + " " + Spec.Description.Split(' ')[0] + " " +
            BimGuides.Purposes.GetValueOrDefault(Spec.Name, "").Split(' ')[0]);
        internal string Guide => BimGuides.For(Spec.Name, Topic);

        internal bool WeakMatch(HashSet<string> terms)
        {
            if (requests.Any(p => p.IsSubsetOf(terms))) return false;
            int overlap = terms.Count(t => Name.Contains(t) || purpose.Contains(t) || use.Contains(t));
            return overlap < Math.Min(terms.Count, 2) || overlap * 3 < terms.Count;
        }

        internal int Score(HashSet<string> terms, string? action, HashSet<string> requestWords)
        {
            // A match in an operation name is stronger than a mention in an
            // example. The first sentence describes the purpose of most tools.
            var choice = choices.Length == 0 ? null : choices.MaxBy(c => c.Count(terms.Contains));
            int ScoreTerm(string t) => Name.Contains(t) ? 12 : choice?.Contains(t) == true ? 10 :
                purpose.Contains(t) ? 7 : use.Contains(t) ? 5 : details.Contains(t) ? 3 : 0;
            // A shared verb alone is no evidence that the requested object
            // is supported. Generic operations work on arbitrary elements.
            int matched = 0;
            foreach (var request in requests)
            {
                if (request.Count <= matched || !request.IsSubsetOf(requestWords)) continue;
                // Do not promote an incidental subject over an explicit operation.
                if (action != null && !request.Contains(action) && !Verbs.Contains(action) && !request.SetEquals(requestWords)) continue;
                matched = request.Count;
            }
            bool subject = matched > 0 || terms.Any(t => t != action && ScoreTerm(t) >= 5);
            if (!subject && terms.Count > 1 && action is "create" or "edit" or "export" or "sync") return 0;
            var score = terms.Sum(ScoreTerm) + 12 * matched;
            if (score <= 3 && terms.Count > 1) return 0;
            if (action != null && subject)
            {
                if (Verbs.Contains(action)) score += 8;
                else if (use.Contains(action) || purpose.Contains(action)) score += 5;
            }
            if (action != null && Verbs.Contains(action)) score += Name.Contains(action) ? 7 : 4;
            if (action is "delete" or "remove" or "hide" or "pin" or "rotate" &&
                Name.Contains("element") && (Verbs.Contains(action) || purpose.Contains(action))) score += 10;
            if (action == "move" && Name.Contains("element")) score += 3;
            // A single tag request must not default to the view-wide operation.
            if (Spec.Name == "tag_all_in_view" && !terms.Overlaps(["all", "untag", "every", "bulk"])) score -= 12;
            return score;
        }
    }

    private static readonly Regex Question = new(@"\b(read[- ]only|no (edit|change)s?|which|what|where|why|who|how|list|show|tell|is|are|does)\b");

    private readonly Dictionary<string, Entry> entries;
    private readonly HashSet<string> verbs;
    internal IEnumerable<ToolSpec> Tools => entries.Values.Where(e => e.Tool == e.Spec.Name).Select(e => e.Spec)
        .Append(Find).Concat(Routes.Where(r => entries.Values.Any(e => e.Tool == r.Name)));

    internal ToolDiscovery(IReadOnlyDictionary<string, ToolSpec> allowed, BimTopic[] groups, IReadOnlyDictionary<string, SavedWorkflow>? workflows)
    {
        var topics = groups.SelectMany(g => g.Members.Select(t => (t.Name, Topic: g.Spec.Name[4..])))
            .ToDictionary(p => p.Name, p => p.Topic);
        topics.Add("list_levels", "project");
        topics.Add("capture_revit_view", "views");
        topics.Add("lookup_revit_api", "project");
        topics.Add(ResultPages.Spec.Name, "project");
        topics.Add(SessionWorkflows.Prepare.Name, "project");
        IEnumerable<ToolSpec> local = allowed.Values.Append(ResultPages.Spec);
        if (allowed.ContainsKey("commit_bim_edit")) local = local.Append(SessionWorkflows.Prepare);
        entries = local.Select(spec =>
        {
            if (!topics.TryGetValue(spec.Name, out string? topic))
                return new Entry(spec, spec == HouseCatalog.Build ? "plans" : "project", spec.Name);
            var action = BimCatalog.Entries.GetValueOrDefault(spec.Name)?.Action ?? BimAction.Read;
            return new Entry(spec, topic, action switch
            {
                BimAction.Read => Read,
                BimAction.Preview => Preview,
                BimAction.Ui => Action,
                _ => throw new InvalidOperationException("Commits require a dedicated tool.")
            });
        }).ToDictionary(e => e.Spec.Name);
        if (workflows != null)
            foreach (var (name, workflow) in workflows)
                entries.Add(name, new Entry(workflow.Spec, "workflows", Preview, workflow));
        verbs = entries.Values.SelectMany(e => e.Verbs).ToHashSet();
    }

    internal void Register(SavedWorkflow workflow, string receipt, string? retireName)
    {
        lock (entries)
        {
            var name = workflow.Spec.Name;
            // Never silently evict a template, shadow a library or give an existing
            // operation a different meaning. A receipt can refine its own template.
            if (entries.TryGetValue(name, out var old) && old.Receipt != receipt)
                throw new ArgumentException("Workflow name in use. Inspect its steps or choose a new name.");
            var next = new Entry(workflow.Spec, "workflows", Preview, workflow, receipt);
            if (retireName != null)
            {
                string retire = "workflow." + SavedWorkflow.Identifier(retireName);
                if (old != null || !entries.TryGetValue(retire, out var previous) || previous.Receipt == null)
                    throw new ArgumentException("Use a new name and set retire_name to a different template prepared on this connection.");
                entries.Remove(retire);
            }
            else if (old == null && entries.Values.Count(e => e.Receipt != null) >= 8)
                throw new ArgumentException("Eight templates are in use. Check query=index. To replace workflow.floor_plan with a new template, pass retire_name=floor_plan.");
            entries[name] = next;
        }
    }

    // Keep all schema constraints at startup. The longer usage notes, including
    // C# examples, are available via the same lookup as every other operation.
    internal static ToolSpec Listing(ToolSpec spec)
    {
        if (spec.Name == "execute_revit_code")
        {
            var schema = JsonNode.Parse(spec.Schema)!;
            foreach (var field in schema["properties"]!.AsObject()) field.Value!.AsObject().Remove("description");
            return new(spec.Name, "C# fallback with Revit approval. Check or preview with code. No transactions, saves, selection, files, network or background work. Preview rolls back. Commit with mode=commit and preview_token alone. Never retry.", schema.ToJsonString());
        }
        return spec.Name switch
        {
            "get_revit_project_info" => spec with { Description = "Read the active Revit document, view and units." },
            "commit_bim_edit" => spec with { Description = "Keep a reviewed BIM preview. Reverse it with Undo in Revit. Never retry. To repeat it with other targets use prepare_workflow." },
            "build_house" => spec with { Description = "Preview with plan_token from check_house_plan. Review, then commit with mode=commit and preview_token alone." },
            _ => spec
        };
    }

    internal static bool Writes(string name) => name is Preview or Action;

    internal string? RouteHint(string name)
    {
        lock (entries)
            return entries.TryGetValue(name, out var entry) && entry.Tool != name
                ? $"Call {entry.Tool} with operation={entry.Spec.Name} and its arguments inside input. Nothing ran."
                : null;
    }

    internal (ToolSpec? Tool, JsonElement Data) Resolve(ToolSpec tool, JsonElement args)
    {
        if (tool == Find) { lock (entries) return (null, Search(args)); }
        if (tool.Name is not (Read or Preview or Action)) return (tool, args);
        var name = args.GetProperty("operation").GetString()!;
        Entry entry;
        lock (entries)
            if (!entries.TryGetValue(name, out entry!))
                throw new ArgumentException(entries.ContainsKey("workflow." + name) ? $"Use operation workflow.{name}." : "Unknown or disabled operation. Search with find_revit_tools.");
        if (entry.Tool != tool.Name)
            throw new ArgumentException(entry.Tool == name
                ? $"Call {name} directly with its arguments. This request did not run."
                : $"Use {entry.Tool} for {name}. Nothing ran.");
        var data = args.TryGetProperty("input", out var input) ? input : McpServer.Empty;
        var (spec, values) = entry.Workflow?.Bind(data) ?? (entry.Spec, data);
        if (spec.Name == BimCatalog.Workflow && !values.TryGetProperty("report", out _))
        {
            var inputFields = values.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            inputFields.Add("report", JsonSerializer.SerializeToElement("steps"));
            values = JsonSerializer.SerializeToElement(inputFields);
        }
        return (spec, tool.Name == Read ? ReadDefaults(spec, values) : values);
    }

    // Bound the work inside Revit. Page at the source so totals, next_offset,
    // full result sets and explicit limits keep their native meaning.
    private static JsonElement ReadDefaults(ToolSpec spec, JsonElement data)
    {
        var fields = spec.Input.GetProperty("properties");
        if (spec == ResultPages.Spec || !fields.TryGetProperty("offset", out _)) return data;
        string page = fields.TryGetProperty("max_rows", out _) ? "max_rows" : "limit";
        Dictionary<string, JsonElement>? input = null;
        void Default<T>(string name, T value)
        {
            if (!fields.TryGetProperty(name, out _) || data.TryGetProperty(name, out _)) return;
            input ??= data.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            input.Add(name, JsonSerializer.SerializeToElement(value));
        }
        if (spec.Name == "diff_model_state" && !data.TryGetProperty("max_diffs", out _))
        {
            Default("max_diffs", 5);
            Default("group_changes", true);
        }
        Default(page, spec.Name == "find_intersections" || data.TryGetProperty("table", out _) ? 50 : 5);
        if (!data.TryGetProperty("link_instance_id", out _)) Default("verify_on_edit", true);
        if (spec.Name == "inspect_view_visibility" && !data.TryGetProperty("check_occlusion", out _))
            Default("include_checks", false);
        if (spec.Name == "get_element_properties" && !data.TryGetProperty("parameter_names", out _) &&
            !data.TryGetProperty("populated_only", out _))
            Default("include_parameters", false);
        if (spec.Name == "diagnose_element_graphics" && !data.TryGetProperty("include_geometry_subcategories", out _) &&
            !data.TryGetProperty("include_materials", out _))
            Default("include_trace", false);
        if (spec.Name == "get_execution_journal" && (!data.TryGetProperty("kind", out var kind) || !kind.ValueEquals("snapshots")) &&
            !data.TryGetProperty("preview_token", out _) &&
            !data.TryGetProperty("receipt_id", out _))
            Default("id_limit", 5);
        return input == null ? data : JsonSerializer.SerializeToElement(input);
    }

    // Compare exact names from the active catalog. Return the same field
    // names and choices the validator sees, without copying five schemas.
    private JsonElement Compare(JsonElement names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = new List<object>();
        var unavailable = new List<string>();
        bool hasPreview = false;
        foreach (var name in names.EnumerateArray())
        {
            var key = name.GetString()!;
            if (!seen.Add(key)) throw new ArgumentException($"Repeated operation {key}. Supply distinct names.");
            if (!entries.TryGetValue(key, out var entry))
            {
                unavailable.Add(key);
                continue;
            }
            var spec = entry.Spec;
            var fields = spec.Input.GetProperty("properties").EnumerateObject().ToArray();
            var choices = fields.Where(p => p.Value.TryGetProperty("enum", out _))
                .ToDictionary(p => p.Name, p => p.Value.GetProperty("enum"));
            var nested = new Dictionary<string, string[]>();
            foreach (var field in fields)
            {
                var value = field.Value.TryGetProperty("items", out var row) ? row : field.Value;
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("properties", out var properties))
                    nested[field.Name] = properties.EnumerateObject().Select(p => p.Name).ToArray();
            }
            // A limit can occur anywhere in a description. Share only the
            // fixed preview notice, never shorten an operation's own text.
            var description = spec.Description;
            if (entry.Tool == Preview && description.EndsWith(BimCatalog.PreviewNote, StringComparison.Ordinal))
            {
                hasPreview = true;
                description = description[..^BimCatalog.PreviewNote.Length];
            }
            var option = new Dictionary<string, object>
            {
                ["operation"] = key, ["tool"] = entry.Tool, ["description"] = description,
                ["required"] = spec.Input.TryGetProperty("required", out var required) ? required : JsonSerializer.SerializeToElement(Array.Empty<string>()),
                ["inputs"] = fields.Select(p => p.Name), ["choices"] = choices
            };
            if (nested.Count != 0) option.Add("nested", nested);
            options.Add(option);
        }
        if (options.Count == 0)
            throw new ArgumentException($"Unknown or disabled operation(s) {string.Join(", ", unavailable)}. Use query=index for available names.");
        var reply = new Dictionary<string, object>
        {
            ["options"] = options,
            ["hint"] = "Nothing ran. Use operation for its schema and guide for steps." + (hasPreview ? BimCatalog.PreviewNote : "")
        };
        if (unavailable.Count > 0) reply.Add("unknown_or_disabled", unavailable);
        return JsonSerializer.SerializeToElement(reply);
    }

    private JsonElement Search(JsonElement args)
    {
        if (args.TryGetProperty("compare", out var names))
        {
            if (args.EnumerateObject().Any(p => p.Name != "compare"))
                throw new ArgumentException("Use compare alone with up to five operation names from query=index.");
            return Compare(names);
        }
        string? intent = args.TryGetProperty("intent", out var mode) ? mode.GetString() : null;
        bool Include(Entry e) => intent == null || e.ReadOnly == (intent == "read");
        var catalog = entries.Values.Where(Include);
        if (intent != null && !catalog.Any()) throw new ArgumentException("No such operations on this connection.");
        if (args.TryGetProperty("guide", out var guide))
        {
            if (args.EnumerateObject().Any(p => p.Name is not ("guide" or "intent")))
                throw new ArgumentException("Use guide with one topic and optional intent.");
            string topic = guide.GetString()!.Trim().ToLowerInvariant();
            if (!BimGuides.Topics.TryGetValue(topic, out var section) || !GuideEnabled(topic))
                throw new ArgumentException("Unknown or disabled guide. Omit inputs to list guides.");
            var steps = section.Steps.Where(s => entries.TryGetValue(s.Operation, out var entry) && Include(entry)).ToArray();
            if (steps.Length == 0 && intent != null)
                throw new ArgumentException($"No {intent} steps in this guide. Use query=index with intent={intent} to see available operations.");
            return JsonSerializer.SerializeToElement(new
            {
                guide = topic, advice = section.Advice,
                steps = steps.Select(s => new { tool = entries[s.Operation].Tool, operation = s.Operation, use = s.Use }),
                other_steps = intent == null ? null : section.Steps.Select(s => s.Operation).Where(n => entries.TryGetValue(n, out var entry) && !Include(entry)),
                commit = steps.Any(s => entries[s.Operation].Tool == Preview) ? BimGuides.Commit : null
            });
        }
        bool GuideEnabled(string topic) => topic != "code" || entries.ContainsKey("execute_revit_code");
        IEnumerable<string> Guides() => BimGuides.Topics.Where(g => GuideEnabled(g.Key) &&
            g.Value.Steps.Any(s => entries.TryGetValue(s.Operation, out var step) && Include(step))).Select(g => g.Key);
        bool query = args.TryGetProperty("query", out var q);
        bool field = args.TryGetProperty("field", out var path);
        if (args.TryGetProperty("operation", out var op))
        {
            if (query || intent != null) throw new ArgumentException("Use query and intent for search, or operation for one schema.");
            string name = op.GetString()!;
            if (!entries.TryGetValue(name, out var e))
                throw new ArgumentException(entries.ContainsKey("workflow." + name) ? $"Use operation workflow.{name}." : "Unknown or disabled operation. Use query to find available names.");
            var schema = e.Spec.Input;
            if (field)
            {
                if (e.Workflow != null && path.ValueEquals("steps"))
                    return JsonSerializer.SerializeToElement(new { tool = e.Tool, operation = name, steps = e.Workflow.Steps, require_verification = e.Workflow.RequiresVerification });
                if (e.Workflow != null && path.ValueEquals("library"))
                    return JsonSerializer.SerializeToElement(new { tool = e.Tool, operation = name, library = e.Workflow.Library });
                foreach (string key in path.GetString()!.Split('.'))
                {
                    if (schema.TryGetProperty("items", out var items)) schema = items;
                    if (!schema.TryGetProperty("properties", out var props) || !props.TryGetProperty(key, out schema))
                        throw new ArgumentException("Unknown field. Omit field for the full operation schema.");
                }
                return JsonSerializer.SerializeToElement(new { tool = e.Tool, operation = name, field = path, schema });
            }
            return JsonSerializer.SerializeToElement(new { tool = e.Tool, operation = name, description = e.Spec.Description, guide = GuideEnabled(e.Guide) ? e.Guide : e.Topic, inputSchema = schema });
        }
        if (field) throw new ArgumentException("Use field with operation.");
        string text = query ? q.GetString()!.Trim().ToLowerInvariant().Replace('\u2019', '\'') : "";
        if (text.StartsWith("bim_", StringComparison.Ordinal)) text = text[4..];
        if (intent != null && text.Length == 0) text = "index";
        if (intent != null && entries.TryGetValue(text, out var requested) && !Include(requested))
            throw new ArgumentException($"This operation does not match intent={intent}. Use operation to check its schema.");
        if (text.Length == 0) return JsonSerializer.SerializeToElement(new
        {
            topics = entries.Values.Select(e => e.Topic).Distinct().Order(StringComparer.Ordinal),
            guides = Guides(),
            hint = "Use query=index for names by route, then operation for a schema. A guide covers common steps. For a one-off search use short keywords."
        });
        if (text is "undo" or "redo" || Regex.IsMatch(text, @"^(undo|redo) (my |the |that |this )?(last |latest )?(change|edit|operation|commit|step)s?[.!?]?$"))
            return JsonSerializer.SerializeToElement(new
            {
                matches = Array.Empty<string>(),
                hint = "Use Undo or Redo in Revit. Check the original project and its Undo list first. Use get_execution_journal to identify recent commits. A new preview can clear Redo."
            });
        if (text == "index")
        {
            // List only enabled names, even in short descriptions.
            var scope = RevitRequests.Scope.Where(p => entries.TryGetValue(p.Key, out var e) && Include(e))
                .ToDictionary(p => p.Key, p => p.Value);
            return JsonSerializer.SerializeToElement(new
            {
                direct = catalog.Where(e => e.Tool == e.Spec.Name).Select(e => e.Spec.Name).Order(StringComparer.Ordinal),
                routes = catalog.Where(e => e.Tool != e.Spec.Name).GroupBy(e => e.Tool)
                    .ToDictionary(g => g.Key, g => g.GroupBy(e => e.Topic)
                        .ToDictionary(t => t.Key, t => t.Select(e => e.Spec.Name).Order(StringComparer.Ordinal))),
                guides = Guides(), scope, limits = RevitRequests.Limits,
                hint = "Use find_revit_tools with operation to check a schema, compare for up to five options or guide for steps. " +
                    "Send operation and input to its route. Direct tools take their own inputs." +
                    (catalog.Any(e => e.Tool == Preview) ? " revit_preview rolls back. Keep a reviewed edit with commit_bim_edit." : "") +
                    (entries.ContainsKey("execute_revit_code") ? " For gaps, check the API and preview C# with approval." : "")
            });
        }
        var group = catalog.Where(e => e.Topic == text).ToArray();
        if (group.Length != 0) return JsonSerializer.SerializeToElement(new
        {
            topic = text,
            tools = group.GroupBy(e => e.Tool == e.Spec.Name ? "direct" : e.Tool)
                .ToDictionary(g => g.Key, g => g.Select(e => e.Spec.Name))
        });

        string task = RequestIntent.MainRequest(text, out bool readOnly);
        if (readOnly && intent == "edit")
            return JsonSerializer.SerializeToElement(new { matches = Array.Empty<string>(), hint = "The query asks to avoid edits. Check the requested action or use intent=read." });
        var terms = Words(task);
        // Keep the words the client actually wrote for multi-word requests.
        var requestWords = new HashSet<string>(terms, StringComparer.Ordinal);
        // A color in a question concerns existing graphics. In an edit it is the new value.
        bool color = terms.Overlaps(["red", "blue", "green", "gray", "grey", "black", "white", "colour"]);
        if (color) terms.Add("color");
        if ((color || terms.Contains("dash")) && terms.Overlaps(["why", "which", "what"])) terms.UnionWith(["graphic", "diagnose"]);
        else if (color && !terms.Overlaps(["paint", "material"])) terms.Add("override");
        if (terms.Contains("why") && terms.Overlaps(["color", "edge", "line", "fill", "weight", "override"]))
            terms.Add("graphic");
        if (!terms.Overlaps(["filter", "count", "color"]) && terms.Overlaps(["rating", "mark", "comment", "value"]) && !terms.Contains("schedule") && !task.StartsWith("mark ", StringComparison.Ordinal))
            terms.Add("parameter");
        // A read verb ranks reads first, but a noun such as "filter" in
        // "create selection filter" must not demote the requested edit.
        var first = task.Split([' ', '_', ',', ':'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(s => s is not ("please" or "can" or "could" or "you" or "i" or "would"));
        bool read = first is "find" or "list" or "get" or "read" or "count" or "show" or "see" or "inspect" or "search" or "check" or "review"
            or "which" or "where" or "why" or "what" or "who" or "when"
            or "recent" or "previous" or "prior" or "last" or "past" or "does" or "did" or "was" or "were" or "are" or "is";
        read |= text.EndsWith('?') && first is "do" or "have" or "has";
        read |= Question.IsMatch(task) && (readOnly || first is "tell" or "how" ||
            terms.Overlaps(["why", "which", "what", "where", "who", "when"]));
        // Generic read verbs select the route. Rank the remaining subject.
        if (terms.Count > 1 && first is "read" or "get" or "check" or "which" or "where" or "why" or "what" or "when" or "who") terms.Remove(first);
        if (text.Contains("how many", StringComparison.Ordinal)) terms.Add("count");
        if (terms.Contains("tag") && text.Split(' ').Contains("all")) terms.Add("all");
        if (terms.Contains("group") && !terms.Contains("schedule")) terms.Add("count");
        if (!terms.Contains("schedule") && (first is "total" or "sum" || terms.Contains("takeoff"))) terms.Add("count");
        if (terms.Contains("count") && !terms.Overlaps(["create", "edit", "schedule"])) read = true;
        if (terms.Contains("schedule") && terms.Overlaps(["group", "sort", "grand"]))
        {
            if (first == "show" && terms.Contains("grand") && !readOnly) read = false;
            if (!read) terms.Add("edit");
        }
        if (terms.Contains("size") && terms.Overlaps(["tag", "label", "text"]))
        {
            terms.Remove("create");
            if (terms.Contains("label")) terms.Add("tag");
        }
        bool? route = readOnly || intent == "read" ? true : intent == "edit" ? false : null;
        read = route ?? read;
        var action = read && terms.Contains("count") ? "count" : read || first == null ? null : Words(first).FirstOrDefault();
        if (action != null && (!terms.Contains(action) || !verbs.Contains(action))) action = null;
        bool removal = terms.Contains("paint") && terms.Overlaps(["off", "strip"]) || terms.Overlaps(["delete", "deletion", "remove", "unplace", "erase", "purge"]);
        bool exact = entries.ContainsKey(text);
        string? primary = exact ? null : RequestIntent.Prefer(task, terms, Words(RequestIntent.Subject(task)), route, ref read);
        if (!exact && RequestIntent.Unsupported(task, read, primary) is { } hint)
            return JsonSerializer.SerializeToElement(new { matches = Array.Empty<string>(), hint });
        var matches = catalog.Where(e => e.Workflow == null || terms.Contains("workflow") ||
            e.Name.All(t => t == "workflow" || terms.Contains(t)))
            .Where(e => !read || e.ReadOnly || e.Spec.Name == text)
            .Where(e => e.Tool != "commit_bim_edit" || first == "commit")
            .Where(e => e.Spec.Name == text || e.Spec.Name switch
            {
                "delete_schedule" => removal && terms.Contains("schedule"),
                "delete_revit_memory_note" => removal && terms.Overlaps(["note", "memory"]),
                "remove_face_paint" => removal && terms.Contains("paint"),
                "remove_view_from_sheet" => primary == e.Spec.Name || removal && (terms.Overlaps(["sheet", "placement", "viewport"]) ||
                    terms.Contains("unplace") && terms.Overlaps(["view", "schedule"])),
                "delete_elements" => removal,
                "export_views_pdf" => terms.Overlaps(["pdf", "export"]),
                "export_views_dwg" => terms.Overlaps(["dwg", "cad", "export"]),
                "execute_revit_code" => terms.Overlaps(["code", "script", "c#", "compile"]),
                _ => true
            })
            .Select(e => (Entry: e, Score: e.Spec.Name == text ? int.MaxValue : e.Spec.Name == primary ? int.MaxValue - 1 : e.Score(terms, action, requestWords)))
            .Where(pair => pair.Score > 0).OrderByDescending(pair => pair.Score)
            .ThenByDescending(pair => pair.Entry.ReadOnly).ThenBy(pair => pair.Entry.Name.Count).ThenBy(pair => pair.Entry.Spec.Name, StringComparer.Ordinal)
            .Take(5).Select(pair => pair.Entry).ToArray();
        if (matches.Length == 0)
            return JsonSerializer.SerializeToElement(new { matches = Array.Empty<string>(), hint = intent == null ? "No close match. Use query=index for available operations." : $"No close match for intent={intent}. Repeat without intent or use query=index." });
        var top = matches[0];
        var properties = top.Spec.Input.GetProperty("properties");
        // List saved workflows apart from the ranking, so they never push out an operation.
        var saved = top.Workflow != null ? null : catalog.Where(e => e.Workflow != null &&
            (terms.Contains("workflow") || e.Name.Where(w => w != "workflow").All(terms.Contains))).Select(e => e.Spec.Name).Take(16).ToArray();
        // Only shorten a read suggestion. Exact lookups and edit warnings
        // always include the full instructions.
        string description = top.Spec.Description;
        if (top.Tool == Read && top.Spec.Name != text && description.Length > 320)
        {
            int end = description.IndexOf(". ", StringComparison.Ordinal);
            if (end > 0) description = description[..(end + 1)] + " Use operation for full instructions.";
        }
        return JsonSerializer.SerializeToElement(new
        {
            weak_match = top.Spec.Name != text && top.WeakMatch(terms)
                ? "Partial overlap only. No reliable match. Choose from query=index and check the schema. The task may be unsupported." : null,
            saved = saved is { Length: > 0 } ? saved : null,
            tool = top.Tool, operation = top.Spec.Name, description,
            guide = GuideEnabled(top.Guide) ? top.Guide : top.Topic,
            required = top.Spec.Input.TryGetProperty("required", out var required) ? required : JsonSerializer.SerializeToElement(Array.Empty<string>()),
            inputs = properties.EnumerateObject().Select(p => p.Name),
            alternatives = matches.Skip(top.Spec.Name == text ? matches.Length : 1).Select(e => new { tool = e.Tool, operation = e.Spec.Name })
        });
    }

    // "Renaming views" asks for the same operation as "rename view".
    private static readonly HashSet<string> Actions = [.. BimCatalog.Entries.Keys.Select(k => k.Split('_')[0]).Except(["set", "draw", "map", "plan"]), "hide"];
    private static string Root(string s) => s.Length > 5 && s.EndsWith("ing", StringComparison.Ordinal)
        ? new[] { s[..^3], s[..^3] + "e", s[..^4] }.FirstOrDefault(Actions.Contains) ?? s : s;

    private static HashSet<string> Words(string text) => text.ToLowerInvariant()
        .Replace("titleblock", "title block").Replace("floorplan", "floor plan").Replace("'", " ")
        .Split([' ', '_', '.', ',', '(', ')', '-', '/', ':', '=', ';', '?', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
        .Where(s => s.Length > 1 && s is not ("the" or "all" or "any" or "of" or "for" or "in" or "to" or "an" or "on" or "me" or "my" or "and" or "by" or "is" or "or" or "with" or "after" or "before" or "revit" or "this" or "those" or "that" or "these" or "please" or "could" or "would" or "you" or "anything"))
        .Select(Root).Select(s => s switch
        {
            "add" or "make" or "insert" or "new" or "draw" => "create",
            "find" or "search" => "filter",
            "show" or "inspect" or "see" => "list",
            "clone" or "copy" => "duplicate",
            "switch" or "open" => "activate",
            "larger" or "bigger" or "smaller" or "enlarge" => "size",
            "obscure" or "obscures" or "obscured" => "overlap",
            "print" or "plot" => "export",
            "shift" or "relocate" or "reposition" or "nudge" => "move",
            "put" => "place",
            "placed" or "placements" => "placement",
            "overlaps" or "overlapping" or "collisions" or "collision" => "overlap",
            "positions" or "position" => "locate",
            "surfaces" or "surface" or "faces" => "face",
            "clash" or "clashes" or "interference" => "intersect",
            "planview" or "plans" => "plan",
            "gridlines" => "grid",
            "swing" or "facing" or "handing" => "orient",
            "fixtures" => "fixture",
            "orientation" => "orient",
            "location" or "locations" or "located" => "locate",
            "intersecting" or "intersections" => "intersect",
            "summarize" => "count",
            "saved" or "stored" => "stored",
            "changed" => "change",
            "changes" or "edited" or "edits" => "edit",
            "modify" or "change" or "update" => "edit",
            "sizing" or "resize" => "size",
            "screenshot" or "picture" => "capture",
            "selected" => "selection",
            "deselect" => "clear",
            "pinned" => "pin",
            "tagged" => "tagged", // A tag status, distinct from the action to tag an element.
            "grouping" => "group",
            _ when s.Length > 4 && s.EndsWith("ed", StringComparison.Ordinal) =>
                s.Length > 5 && s[^3] == s[^4] ? s[..^3] : s[..^2],
            _ when s.Length > 4 && s.EndsWith("ies", StringComparison.Ordinal) => s[..^3] + "y",
            _ when s.Length > 3 && s.EndsWith('s') && !s.EndsWith("ss", StringComparison.Ordinal) => s[..^1],
            _ => s
        })
        .ToHashSet(StringComparer.Ordinal);
}
