"""Read-only live check. Use an empty English Imperial Multi-discipline project."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import subprocess


@contextmanager
def connect(exe, pid, compact):
    flags = ["--stdio", "--read-only", "--pid", str(pid)]
    if compact:
        flags.append("--compact")
    with subprocess.Popen([exe, *flags], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as server:
        sequence = 0

        def rpc(method, **params):
            nonlocal sequence
            sequence += 1
            data = dict(jsonrpc="2.0", method=method, id=sequence, params=params)
            print(json.dumps(data), file=server.stdin, flush=True)
            line = server.stdout.readline()
            if not line:
                raise RuntimeError("MCP disconnected")
            reply = json.loads(line)
            if reply["id"] != sequence or "error" in reply:
                raise RuntimeError(reply)
            return reply["result"]

        try:
            rpc("initialize", protocolVersion="2025-11-25", capabilities={},
                clientInfo={"name": "BIM check", "version": "1.0"})
            print('{"jsonrpc":"2.0","method":"notifications/initialized"}', file=server.stdin, flush=True)
            tools = {t["name"] for t in rpc("tools/list")["tools"]}
            assert not {"execute_revit_code", "build_house"}.intersection(tools)
            assert ("bim_schedules" in tools) == compact
            yield rpc
        finally:
            server.stdin.close()


def verify(direct, compact, pid):
    count = 0

    def compare(topic, operation, *, invalid=False, **inputs):
        nonlocal count
        a = direct("tools/call", name=operation, arguments=inputs)
        args = dict(operation=operation, input=inputs) if topic else inputs
        b = compact("tools/call", name=topic or operation, arguments=args)
        assert a["isError"] == b["isError"] == invalid, (operation, b["content"][0]["text"][:200])
        assert a["structuredContent"] == b["structuredContent"], operation
        count += 1
        return b["structuredContent"]

    project = compare(None, "get_revit_project_info")
    assert project["document_id"].startswith(f"{pid}-") and not project["file_path"]
    levels = compare(None, "list_levels")["levels"]
    assert [level["name"] for level in levels] == ["L1", "L2"]

    schedules = "bim_schedules"
    elements = "bim_elements"

    def schedule(name):
        result = compare(schedules, "list_schedules", schedule_name=name, exact_match=True)
        assert result["total"] == 1, name
        return result["schedules"][0]["id"]

    door, window = schedule("Door Schedule"), schedule("Window Schedule")
    info = compare(schedules, "get_schedule_info", schedule_id=door)["schedule"]
    fields = compare(schedules, "list_schedule_available_fields", schedule_id=door, name_contains="Width")
    assert any(f["name"] == "Width" and f["in_use"] for f in fields["fields"])
    assert info["field_count"] == len(info["fields"]) and "filters" in info and "sort_groups" in info
    assert compare(schedules, "compare_schedule_fields", schedule_id=door, other_schedule_id=door)["total"] == 0
    assert compare(schedules, "compare_schedule_fields", schedule_id=door, other_schedule_id=window)["total"] > 0
    rows = compare(schedules, "get_schedule_rows", schedule_id=door)
    empty = compare(elements, "summarize_elements", category_name="OST_Doors", view_id=door)
    assert empty["instance_count"] == 0 and empty["groups"] == [] and rows["total"] > 0
    print(f"Door Schedule has {rows['total']} display rows and zero doors.")

    level_id = schedule("Level Schedule")
    full = compare(schedules, "get_schedule_rows", schedule_id=level_id)
    indices = [c["column_index"] for c in full["columns"]]
    selected = compare(schedules, "get_schedule_rows", schedule_id=level_id,
                       column_indices=[indices[2], indices[0]], max_rows=2, offset=2)
    assert [r["cells"] for r in selected["rows"]] == [[r["cells"][2], r["cells"][0]] for r in full["rows"][2:4]]
    assert [r["cells"][1] for r in selected["rows"]] == [level["name"] for level in levels]
    compare(schedules, "get_schedule_rows", invalid=True, schedule_id=level_id, column_indices=[indices[0]] * 2)
    compare(schedules, "get_schedule_info", invalid=True, schedule_name="Schedule")
    missing = compare(elements, "summarize_elements", category_name="OST_Levels",
                      group_by="parameter", parameter_name="RevitMCP absent parameter")
    for name, state, value, expected in [
        ("RevitMCP absent parameter", "missing", None, [v["id"] for v in levels]),
        ("RevitMCP absent parameter", "blank", None, []),
        ("DATUM_TEXT", "value", levels[0]["name"], [levels[0]["id"]]),
        ("DATUM_TEXT", "value", "Unknown level", []),
    ]:
        where = dict(parameter_name=name, state=state)
        if value is not None:
            where["value"] = value
        found = compare(elements, "filter_elements", category_name="OST_Levels", where=where)
        assert [item["element_id"] for item in found["elements"]] == sorted(expected)
    for bad_where in [dict(parameter_name="DATUM_TEXT", state="value"),
                      dict(parameter_name="DATUM_TEXT", state="blank", value="L1")]:
        compare(elements, "filter_elements", invalid=True, category_name="OST_Levels", where=bad_where)
    assert missing["total"] == 1 and missing["groups"][0]["state"] == "missing"
    assert missing["groups"][0]["count"] == len(levels)

    sheets = compare("bim_views", "list_sheets", include_contents=True, limit=100)
    assert 0 < sheets["total"] == len(sheets["sheets"])
    sheet_numbers = {s["sheet_number"] for s in sheets["sheets"]}
    def sheet_groups(parameter, offset=0):
        return compare(elements, "summarize_elements", category_name="OST_Sheets",
                       group_by="parameter", parameter_name=parameter, limit=12, offset=offset)

    # Two Revit parameters share this caption in the 2027 test template.
    # Check against all matches on a real sheet before trusting a name.
    named = sheet_groups("Sheet Number")
    first = sheets["sheets"][0]
    example = compare(elements, "get_element_properties", element_ids=[first["id"]],
                      parameter_names=["Sheet Number", "SHEET_NUMBER"])["elements"][0]["typed_properties"]
    assert example["SHEET_NUMBER"]["value"] == first["sheet_number"]
    if example["Sheet Number"].get("ambiguous"):
        assert len(example["Sheet Number"]["matches"]) > 1
        assert named["total"] == 1 and named["groups"][0]["state"] == "ambiguous"
        assert named["groups"][0]["count"] == sheets["total"]
    else:
        assert named["total"] == len(sheet_numbers)

    by_number = sheet_groups("SHEET_NUMBER")
    groups = list(by_number["groups"])
    while by_number["has_more"]:
        assert by_number["count"] > 0 and len(groups) == by_number["next_offset"] < len(sheet_numbers)
        by_number = sheet_groups("SHEET_NUMBER", len(groups))
        groups.extend(by_number["groups"])
    assert {g["value"] for g in groups} == sheet_numbers
    assert sum(g["count"] for g in groups) == by_number["instance_count"] == sheets["total"]
    placed = {i["placement_id"] for s in sheets["sheets"] for i in s["schedules"] if i["schedule_id"] == door}
    assert placed and placed == {p["instance_id"] for p in info["placements"]}
    compare(elements, "list_model_warnings", limit=5)
    assert compare(None, "get_revit_project_info") == project
    print(f"Matched {count} direct and compact results. Checked {len(sheet_numbers)} sheet numbers and door schedule placement.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--year", choices=["2025", "2027"], default="2027")
    options = parser.parse_args()
    exe = Path(os.environ["LOCALAPPDATA"]) / "RevitMCP" / options.year / "RevitMCP.exe"
    with connect(exe, options.pid, False) as direct, connect(exe, options.pid, True) as compact:
        verify(direct, compact, options.pid)
