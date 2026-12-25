using System.Text.RegularExpressions;

namespace RevitMCP;

// Prefer the requested outcome to a noun that only locates it. These hints
// only affect discovery. The caller still has to inspect and invoke a tool.
internal static class RequestIntent
{
    // Match an unsupported action with its object, not a bare category.
    // For example, we can audit or tag pipes even though we can't route them.
    private static readonly Regex FileAction = new(
        @"\b(?:relinquish|(?:sync|synchroni[sz]e)(?: (?:with|to))? (?:the )?central|detach from central|" +
        @"(?:bind|load|unload|reload|repath) (?:all |the |this )?(?:revit |rvt |architectural |architect's |structural |mep )?links?|" +
        @"(?:reload|link) (?:the |a )?(?:rvt|revit|cad|dwg|ifc) (?:model|file)|(?:acquire|publish) (?:shared )?coordinates|" +
        @"(?:import|export|publish|save|convert|write|send|issue)\b.{0,45}\b(?:ifc|xlsx?|csv|dxf|gbxml|nwc|navisworks|excel|dgn)|" +
        @"(?:ifc|excel|csv|nwc) (?:export|import)|(?:email|e-mail)\b.{0,36}\b(?:client|contractor|engineer|sheets?|drawings?|pdf|file|set)|" +
        @"(?:open|save|close|restore|rollback|roll back) (?:the |this |a )?(?:revit |central |active )?(?:file|model|project|document)" +
        @"(?!\s+(?:state|snapshot|parameter|information|notes?|history)\b)|(?:create|start) a new project(?! (?:parameter|phase))|" +
        @"save as(?! (?:template|workflow|pdf|dwg))|photoreal(?:istic)?|navisworks|en[ -]?scape|dynamo (?:script|graph)|" +
        @"(?:roll|restore) (?:the )?(?:model|central model|file) back)\b");

    private static readonly Regex ModelAction = new(
        @"\b(?:(?:create|add|draw|model|place|build|route|connect|join|lay out|generate|make)\s+" +
        @"(?:(?:a|an|the|new|some|this|these|two|three|a pair of|supply|return|spiral|steel|straight|concrete|rectangular|round|" +
        @"rigid|flex|domestic|hot|cold|water|sanitary|electrical|plumbing|fire)\s+){0,6}" +
        @"(?:stairs?|staircase|railings?|handrails?|ramps?|shafts?|openings?|rebars?|conduits?|cable trays?|pipes?|ducts?|ductwork|" +
        @"circuits?|toposolids?|toposurfaces?|design options?|phases?|legends?|assemblies|assembly|model groups?|area plans?|areas?|spaces?|zones?)" +
        @"(?!\s+(?:schedules?|tags?|filters?|views?|types?|families|family|accessor(?:y|ies)|fittings?|terminals?|parameters?|" +
        @"runs? to|quantities|numbers?|annotations?|sheets?|dimensions?|details?|sections?|labels?|levels?|red|blue|green|visible|transparent)\b)|" +
        @"(?:tie|hook|connect)\b.{0,34}\b(?:diffusers?|equipment|pipes?|ducts?|fixtures?|conduits?|sprinklers?|supply main|panel|circuits?)|" +
        @"(?:cut|punch|drill)\b.{0,24}\b(?:openings?|holes?|shafts?)|colou?r (?:scheme|legend|fill (?:rooms|spaces|areas))|(?:create|assign|add) (?:a |the )?(?:revision|keynote|color|room) legend)\b");

    private static readonly Regex Undo = new(@"^(?:(?:please|can|could|you|i|want|to|how|do|we) )*(?:undo|redo|revert)\b");
    private static readonly Regex DrawingNumber = new(@"\b[a-z]{1,4}[-.]?\d{2,4}(?:[.-]\d+)?\b");
    private static readonly Regex Steel = new(@"\b(?:w|s|hss|ub|ipe)\s?\d+(?:\.\d+)?[x×]\d+");
    private static readonly Regex Lead = new(@"^(?:(?:can|you|please|could|would|we|i|need|like|want|help|to|just|let|me|how|do) )*(?<verb>[a-z]+)\b");
    private static readonly Regex Scope = new(@"\s+(?:between|along|from|against|outside|at|under|inside|in|on|onto|with|for|to|by|using|through|beside|next to|near)\s+");

    private static readonly Regex Restriction = new(
        @"\b(?:read[- ]only|no (?:edits?|changes?)|(?:don'?t|do not|never|avoid|without|before (?:i|we|you)) " +
        @"(?:chang|edit|modif|delet|remov|eras|purg|renam|mov|tag|load|touch)\w*)(?: (?:anything|yet|it|them))*\b");
    private static readonly Regex WholeRequest = new(
        @"\b(?:read[- ]only|no (?:edits?|changes?)|(?:don'?t|do not|never|without) (?:chang|edit|modif|touch)\w* " +
        @"(?:anything(?! else)|the model|the file|the project))\b");
    private static readonly Regex Condition = new(@"\s+(?:where|which|who|what)\s+");
    private static readonly Regex ClauseEnd = new(@"[,.;:!?\s]+(?:(?:but|and|just)\s*)?$");
    private static readonly HashSet<string> Commands = [.. BimCatalog.Entries.Values
        .Where(e => e.Action != BimAction.Read).Select(e => e.Tool.Name.Split('_')[0]),
        "add", "make", "put", "insert", "drop", "hide", "change", "edit", "swap", "colour", "color", "unpin", "cut"];

    // The text is used only to find operations. "Change the mark where..."
    // names the action. "Do not change the mark" forbids that action.
    internal static string MainRequest(string text, out bool inspect)
    {
        var limit = Restriction.Match(text);
        var verb = Lead.Match(text).Groups["verb"];
        inspect = WholeRequest.IsMatch(text) || limit.Success &&
            (!verb.Success || verb.Index >= limit.Index || verb.Value is "only" or "just" or "before");
        if (inspect) return Restriction.Replace(text, " ").Trim();
        if (limit.Success) text = ClauseEnd.Replace(text[..limit.Index], "");
        if (Commands.Contains(verb.Value) && Condition.Match(text) is { Success: true } condition)
            text = text[..condition.Index];
        return text;
    }

    internal static string? Unsupported(string task, bool read, string? primary)
    {
        if (Undo.IsMatch(task) && !task.Contains("isolat", StringComparison.Ordinal))
            return "Use Undo or Redo in Revit. Inspect the original project and get_execution_journal before repeating an edit. A new preview can clear Redo.";
        if (FileAction.IsMatch(task) || Verb(task) is "mirror" or "mirroring" or "purge" ||
            !read && ModelAction.IsMatch(task) && (primary == null || task.Contains("color fill", StringComparison.Ordinal)))
            return "No built-in operation covers that entire request. Check query=index for supported parts. Verify each operation's scope before promising the result.";
        return null;
    }

    private static string Verb(string task) => Lead.Match(task).Groups["verb"].Value;
    internal static string Subject(string task) => Scope.Split(task, 2)[0];

    internal static string? Prefer(string text, HashSet<string> words, HashSet<string> subject, bool? route, ref bool read)
    {
        bool Has(string term) => words.Contains(term);
        bool Any(params string[] terms) => terms.Any(Has);
        bool Head(params string[] terms) => terms.Any(subject.Contains);
        bool Contains(string phrase) => text.Contains(phrase, StringComparison.Ordinal);

        string verb = Verb(text);
        bool view = Any("view", "plan", "section", "drawing", "elevation", "detail", "viewport");
        bool sheet = Has("sheet") || view && DrawingNumber.IsMatch(text);
        bool schedule = Has("schedule");
        bool field = Any("field", "column", "header", "parameter");
        bool directAdd = verb is "add" or "insert" or "include";
        bool newSchedule = Head("schedule") && Head("create", "build", "generate", "new") && !(directAdd && field);
        bool create = verb is "create" or "make" or "new" or "add" or "insert" or "place" or "draw" or "build" or
            "put" or "drop" or "model" or "run" or "generate" || Contains("set up ");
        bool question = verb is "what" or "why" or "which" or "who" or "when" or "where" or "tell" or "verify" or
            "report" or "look" or "identify" or "locate";
        bool setup = !question && (verb == "get" && (Contains(" onto ") || Contains(" rid of ")) ||
            verb == "show" && (Any("again", "boundary", "unhide", "alone", "grand") ||
                Contains("show only ") || Contains("show me just ") || Contains("on their own")));
        read = route ?? (!setup && (read || question || verb is "list" or "find" or "inspect" or "check" or "count" or "describe" ||
            Contains("how long") || Contains("how high") || Contains("how far") || Contains("how much")));

        // Editing a view, changing which view is active and asking which
        // view is active use different routes. A question stays read-only.
        if (read && Any("contain", "content") && Has("sheet") && !schedule) return "list_sheets";
        if (verb is "compare" or "contrast" or "diff" || Has("snapshot") || Any("pdf", "dwg", "export")) return null;
        if (Any("intersect", "collide", "collision", "clashing", "colliding") && !Any("tag", "annotation", "viewport", "label")) return "find_intersections";
        if (Any("receipt", "commit", "journal") && !Any("workflow", "preview") && verb != "commit" ||
            Any("reply", "connection") && Any("lost", "interrupt", "missing", "fail") ||
            Any("edit", "change") && Any("caused", "caus", "history", "last", "previous")) return "get_execution_journal";
        if (Has("model") && Has("state") && Any("save", "record", "capture")) return "snapshot_model_state";

        if (!read && verb is "pin" or "unpin") return "set_element_pinned";
        if (!read && verb == "rotate" && !view) return "rotate_elements";

        // A field belongs to a schedule. A schedule can itself be a
        // drawing placed on a sheet. Check that relationship first.
        if (schedule)
        {
            if (Any("split", "break", "segment") && !read) return "split_schedule";
            if (field && (Any("available", "can", "allowed") || Contains("can i")) && read) return "list_schedule_available_fields";
            if (directAdd && (!Head("schedule") || Head("field", "column", "header", "parameter")) && !read && !sheet) return "update_schedule";
            if (newSchedule && !read) return "create_schedule";
            if (!read && Any("sort", "group", "filter", "grand", "header", "format", "count", "column", "field") &&
                (directAdd || verb is "show" or "remove" or "change" or "group" or "sort" or "edit" or "update")) return "update_schedule";
            if (read && Any("row", "cell", "data", "number", "value", "body", "content")) return "get_schedule_rows";
            if (words.SetEquals(["schedule", "project"])) return "list_schedules";
        }
        if (sheet && (view || schedule || Has("legend")))
        {
            if (Any("align", "lineup") || Contains("line up") || Has("same") && Any("spot", "locate", "align")) return "align_viewports";
            if (Head("view", "plan", "legend", "sheet", "schedule", "viewport", "drawing", "placement", "elevation", "section") && (Any("unplace", "remove") || !read && Has("off"))) return "remove_view_from_sheet";
            // Resolve drawing titles and scales by sheet number. A view name
            // search cannot find all the drawings placed on a numbered sheet.
            if (read && Has("viewport") && Any("overlap", "conflict", "margin")) return "get_sheet_layout";
            if (read && Has("sheet") && view && !schedule && !Any("layout", "viewport", "revision", "unplaced", "unplace", "never", "block") &&
                (Any("title", "scale") || Has("drawing") && Contains(" on "))) return "list_sheets";
            if (view && !schedule && !Any("layout", "content", "viewport", "sheeted") &&
                (Any("unplace", "unplaced", "never") || (read && (question || Contains(" on "))))) return "list_views";
            if (!read && (verb is "place" or "drop" or "put" || Contains(" onto "))) return "place_view_on_sheet";
        }

        // An element, its host and its linked project have different reads.
        if (Any("coordinate", "locate") && !view && !Any("project", "site", "sheet", "shared", "survey", "room", "point", "origin", "opening", "link", "host", "align", "family", "tag") &&
            (verb == "locate" || Any("column", "element", "start", "end", "level", "beam", "axis", "wall"))) return "get_element_locations";
        if (Any("writable", "editable", "writ", "written") && !Any("project", "shared")) return "list_element_parameters";
        if (Has("link") && !Any("instance", "transform", "unloaded", "unload", "coordinate", "locate", "end", "port", "load", "pin", "connector", "clash", "tag") &&
            Any("grid", "wall", "room", "door", "beam", "column", "level", "equipment", "floor", "fixture", "pipe", "duct")) return "get_linked_elements";
        if (Any("stored", "save") && Any("set", "collection", "earlier") && !Any("parameter", "refine", "workflow", "create", "snapshot") &&
            (read || Has("earlier"))) return "list_stored_elements";
        if (Has("name") && view && Any("inconsistent", "pattern", "rest", "off") && !Any("suggest", "correct")) return "analyze_view_naming_patterns";
        if (Has("filter") && view && !Any("field", "available", "parameter", "edit") && Any("enable", "applied", "state", "order") && !create) return "list_view_filters";
        if (Head("project") && Has("number") && !Any("set", "edit", "sheet")) return "get_revit_project_info";
        if (Has("family") && Has("load") && verb != "load" && !Any("inspect", "connector", "parameter", "tag", "dimension", "annotation", "label")) return "list_family_types";
        if (Any("paint", "painted") && Has("face") && Has("material") && !Any("remove", "apply") && verb != "paint") return "get_element_materials";
        if (Has("graphic") && Has("override") && !Any("edit", "set") && verb != "override" && Any("element", "category")) return Has("category") ? "get_category_graphics" : "get_element_graphics";

        if (read)
        {
            if (Any("connect", "connector", "joint") && Any("pipe", "duct", "conduit", "fixture", "equipment")) return "inspect_mep_connections";
            if (Any("visibility", "visible", "hidden", "vanish", "disappear", "missing", "showing", "appear") && view &&
                !Any("parameter", "tag", "category", "rating", "comment", "mark", "sheet", "filter")) return "inspect_view_visibility";
            if (Has("tag") && (Contains("don't have") || Contains("not tagged"))) return "filter_elements";
            if (Has("category") && Any("off", "hidden", "visible", "override", "graphic", "halftone")) return "get_category_graphics";
            if (Any("writable", "editable", "writ", "written", "write", "readable") && !Any("project", "shared")) return "list_element_parameters";
            if (Any("compatible", "swap", "replace") && Has("type")) return "list_compatible_types";
            if (Any("pick", "selection", "select") && Any("current", "active", "count", "many", "pick") && !Has("filter")) return "get_active_selection";
            if (Has("stored") && !Any("filter", "parameter", "refine")) return "list_stored_elements";
            if (Has("active") && words.Count <= 4 && Any("project", "document", "view") && !Any("type", "level", "sheet", "template", "name", "element", "scale", "detail")) return "get_revit_project_info";
            if (Any("unused", "health") && !Has("schedule")) return "audit_model_health";
            if (Any("host", "parent") && Any("rating", "parameter", "property")) return "get_related_element_properties";
            if (Has("parameter") && Any("property", "value") && !Has("project")) return "get_element_properties";
            if (Has("check") && Has("out") && (Has("who") || verb == "who")) return "get_element_properties";
            if (Any("category", "level") && Any("call", "name") && Has("project")) return "resolve_revit_targets";
            if (Has("door") && Has("wall") && Any("rating", "parameter", "value") && Any("sit", "host", "in", "parent")) return "get_related_element_properties";
            if (Any("total", "sum", "takeoff") && !schedule && !Any("sheet", "filter")) return "summarize_elements";
            if (Contains("how far") || Any("distance", "clearance", "gap") && !Any("tag", "layout", "sheet")) return "measure_distance";
            if (Any("long", "length", "high", "height", "wide", "width", "area", "volume") && !schedule &&
                !Any("count", "total", "clear", "opening", "type", "filter", "level", "parameter", "material", "sheet") &&
                (Contains("how ") || Has("selection"))) return "get_element_properties";
            if (Has("tag") && (Has("room") && Has("no") || Has("look"))) return "get_view_annotations";
            if (Any("missing", "without", "blank", "empty", "unassign", "absent", "no", "pin", "untag",
                "above", "over", "under", "greater", "less", "wider", "shorter", "longer", "taller") && !Has("count")
                && !Any("stored", "sheet", "schedule", "connector", "end", "port", "visibility", "visible", "warning")) return "filter_elements";
        }
        if (Any("capture", "image", "pixel") && Any("point", "spot", "under", "identify", "pick", "coordinate", "map")) return "map_view_elements";
        if (Has("tag") && Any("leader", "label", "note", "annotation", "look") && read && !Any("overlap", "type", "all")) return "get_view_annotations";
        if (read) return null;
        if (Any("untag", "untagged") && !Any("tag", "create", "all", "place")) return "filter_elements";

        // These changes can affect a view, a single item or a whole type.
        if (verb == "cut" && Head("section")) return "create_view";
        if (verb == "create" && Head("workset")) return "create_workset";
        if (Any("isolate", "isolation") && Any("clear", "remove", "reset", "rid", "exit", "end", "off")) return "clear_temporary_isolate";
        if (Has("isolate") || Contains("on their own") || Contains("show only ") || Contains("show me just ")) return "isolate_elements_in_view";
        if (Any("demolish", "demolition", "demo") && !Any("filter", "plan", "hide", "tag", "delete", "move")) return "set_element_phase";
        if (Any("tag", "label"))
        {
            if (Any("font", "shrink", "size") && Any("label", "text", "font")) return "edit_tag_family";
            if (Head("tag", "label", "leader") && (verb is "pull" or "push" or "move" or "arrange" or "adjust" or "nudge" or "relocate" || Contains("clean up"))) return "update_annotation";
            if (verb == "tag" && !Any("all", "every", "untag", "room") && (Contains("tag this ") || Has("selection") || Contains("tag that "))) return "tag_elements_by_id";
        }
        if (Any("color", "darker", "lighter", "halftone", "transparency", "transparent", "override") && !Any("material", "paint", "pattern", "category", "filter", "template", "subcategory", "line"))
            return "override_element_graphics";
        if ((Any("hide", "unhide", "again") || Has("off") && (verb is "switch" or "turn" || Has("category"))) && !Any("tag", "filter", "crop", "subcategory"))
        {
            if (Any("category", "furniture", "grid", "casework")) return "set_category_graphics";
            if (Any("hidden", "unhide", "selection", "element")) return "set_element_visibility";
        }
        if (Has("scale") && view && !Any("create", "duplicate") && Any("set", "edit", "should", "need") || Has("crop") && Any("boundary", "show", "turn")) return "update_view";
        if (Any("undo", "together") && Any("step", "rename", "retag", "single", "batch")) return "plan_and_execute_workflow";
        if (Has("type") && Head("type") && (Has("duplicate") || Any("base", "existing") && create)) return "duplicate_element_type";
        if (verb == "call" && Has("type")) return "rename_element_type";
        if (Has("paint") && Any("off", "remove", "strip")) return "remove_face_paint";
        if (Any("paint", "finish") && Any("side", "face") && !Any("remove", "list", "material", "layer")) return "paint_faces";
        if (Any("mark", "number", "comment", "rating") && !sheet && !Any("tag", "type", "project", "revision") && (Any("wrong", "should") || verb is "set" or "edit" or "change")) return "update_element_parameters";
        if (verb == "open" && view) return "activate_view";
        if (Any("opening", "cutting") && Has("wall") && Any("fix", "repair")) return "repair_wall_opening";
        if (Has("roof") && Has("wall") && Any("attach", "stop", "extend")) return "set_wall_attachment";
        if (!create && !(Head("dimension") && verb == "dimension")) return null;
        if (verb == "run" && !Has("beam") && !Steel.IsMatch(text)) return null;
        if (verb == "make" && (Any("visible", "invisible", "opaque", "transparent", "size", "unpin", "pin", "taller", "shorter", "wider", "narrower", "longer") ||
            Contains("make sure"))) return null;
        // "Place a wall at grid C" must not suggest adding a grid.
        if (Head("level") && !Head("view", "plan", "filter", "section", "sheet", "family", "column", "beam", "wall", "door", "room")) return "create_level";
        if (Head("note", "text") && !Head("tag", "type", "style", "schedule")) return "create_text_note";
        if (Head("sheet") && !Head("plan", "number", "name", "view", "revision", "schedule", "title")) return "create_sheet";
        if (Head("spot") && Head("elevation", "dimension")) return "create_spot_dimension";
        if (Head("detail") && Head("component", "item")) return "place_detail_components";
        if (Head("dimension") && !Head("spot", "type")) return "create_dimension";
        if (Head("schedule")) return "create_schedule";
        if (Head("template") && Head("view", "plan")) return "create_view_template";
        if (Head("section", "elevation", "plan", "view", "callout") && !Head("filter", "sheet", "scale", "crop", "template", "duplicate", "schedule", "range", "style")) return "create_view";
        if (Head("legend", "template", "schedule", "filter", "rule", "mark", "pattern", "detail", "type", "material", "phase", "workset",
            "sheet", "parameter", "opening", "tag", "note", "line", "level", "grid", "label", "duplicate", "project", "region", "dimension")) return null;
        if (Head("beam", "joist") || Has("column") && Steel.IsMatch(text)) return "create_beams";
        if (Head("column")) return "create_columns";
        if (Head("door", "window", "family", "furniture", "component", "fixture")) return "place_family_instances";
        if (Head("wall") && !Head("curtain", "attach", "paint", "flip")) return "create_walls";
        if (Head("ceiling")) return "create_ceiling";
        if (Head("floor")) return "create_floor";
        if (Head("roof")) return "create_roof";
        if (Head("room") && !Head("tag", "number", "name")) return "create_rooms";
        return null;
    }
}