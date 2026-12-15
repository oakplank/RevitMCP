"""Compare build_house readback to drawing geometry. No source plan or Revit needed.

The readback gives slab area and elevations, not slab vertices. Check room
areas, perimeters and seed locations against the finish faces on the drawings.
Fixture extents describe schematic solids.

python native/Tests/verify_readback.py READBACK.json expected/geometry.json [REPORT.json]
Exit 0 requires a strict match. Exit 1 means a mismatch. Exit 2 means bad input.
"""

import argparse
import collections
import json
import math
from pathlib import Path

FT = 304.8
MM, DEG, MM2 = 1.0, 0.25, 1.0
CARDINAL = {"E": (1, 0), "W": (-1, 0), "N": (0, 1), "S": (0, -1)}


def scale(point, factor):
    return tuple(x * factor for x in point)


def diff(a, b):
    return tuple(x - y for x, y in zip(a, b, strict=True))


def dot(a, b):
    return sum(x * y for x, y in zip(a, b, strict=True))


def unit(v):
    return scale(v, 1 / math.hypot(*v))


def left(axis):
    return -axis[1], axis[0]


def angle(a, b):
    # Chord length avoids acos rounding errors near 0 and 180 degrees.
    return math.degrees(2 * math.asin(min(math.dist(unit(a), unit(b)) / 2, 1)))


def wall_axis(w):
    return unit(diff(w["end"], w["start"]))


def area(p):
    return abs(sum(dot(left(a), b) for a, b in zip(p, p[1:] + p[:1]))) / 2


class Check:
    def __init__(self, identifier):
        self.id = identifier
        self.errors = []
        self.world_only = []
        self.delta = {}
        self.observed = {}

    def require(self, ok, message):
        if not ok:
            self.errors.append(message)

    def measure(self, name, error, tolerance=MM, world_only=False):
        if not math.isfinite(error):
            raise ValueError("Nonfinite " + name)
        self.delta[name] = error
        if abs(error) > tolerance:
            (self.world_only if world_only else self.errors).append(f"{name} {error:+.5g}")

    def result(self):
        return dict(source_id=self.id, strict=not (self.errors or self.world_only),
                    projected=not self.errors, failures=self.errors, world_only=self.world_only,
                    deviations=self.delta, observed=self.observed)


def door(c, e, m, opening, axis, mm):
    normal = left(axis)
    hinge = CARDINAL[e["hinge_side"]]
    swing = e["open_direction_xy"]
    c.require(m["hinge"] == ("end" if dot(hinge, axis) > 0 else "start"), "hinge jamb")
    c.require(m["swing"] == ("left" if dot(swing, normal) > 0 else "right"), "swing side")
    for field, flag, direction in [("hand_axis", "hinge_along_hand", hinge),
                                   ("facing_axis", "swing_along_facing", swing)]:
        c.require(isinstance(m[flag], bool), "invalid " + flag)
        target = scale((*direction, 0), 1 if m[flag] else -1)
        c.measure(field + "_deg", angle(opening[field], target), DEG)

    arc = m.get("arc")
    c.observed["evidence"] = m.get("evidence")
    if not arc or m.get("evidence") != "plan_arc_and_axes":
        c.errors.append("missing measured swing arc")
        return
    pivot = scale(arc["pivot_ft"], FT)
    tip = scale(arc["open_ft"], FT)
    c.observed.update(pivot_mm=pivot, open_tip_mm=tip, radius_mm=arc["radius_ft"] * FT,
                      sweep_deg=arc["sweep_degrees"])
    dp = diff(pivot, scale(e["hinge"], mm))
    dt = diff(tip, scale(e["open_tip"], mm))
    setback = dot(dp, normal)  # positive to the left of the directed host
    c.observed["pivot_perpendicular_mm"] = setback
    c.observed["tip_perpendicular_mm"] = dot(dt, normal)
    c.measure("pivot_along_mm", dot(dp, axis))
    c.measure("tip_along_mm", dot(dt, axis))
    c.measure("pivot_world_mm", math.hypot(*dp), world_only=True)
    c.measure("tip_world_mm", math.hypot(*dt), world_only=True)
    # Only the projected result removes the same cross-wall translation from
    # both endpoints. A shifted jamb or short/rotated leaf still fails.
    c.measure("projected_tip_mm", math.dist(dt, scale(normal, setback)))
    leaf = diff(tip, pivot)
    c.measure("swing_direction_deg", angle(leaf, swing), DEG)
    c.measure("radius_mm", arc["radius_ft"] * FT - e["width"] * mm)
    c.measure("leaf_length_mm", math.hypot(*leaf) - e["width"] * mm)
    toward_end = dot(diff(pivot, scale(opening["point_ft"][:2], FT)), axis) > 0
    closed = scale(axis, -1 if toward_end else 1)
    signed = math.copysign(arc["sweep_degrees"], dot(left(closed), leaf))
    c.measure("sweep_deg", arc["sweep_degrees"] - 90, DEG)
    c.measure("signed_sweep_deg", signed - e["swing_degrees"], DEG)
    # Check the measured closed endpoint and independently reconstruct it from
    # the open leaf. The latter detects inconsistent arc data.
    if "closed_ft" in arc:
        measured = diff(scale(arc["closed_ft"], FT), scale(e["closed_tip"], mm))
        c.measure("measured_closed_mm", math.hypot(*measured), world_only=True)
        c.measure("measured_closed_projected_mm", math.dist(measured, scale(normal, setback)))
    else:
        c.errors.append("missing measured closed tip")
    a = math.radians(signed)
    back = diff(scale(leaf, math.cos(a)), scale(left(leaf), math.sin(a)))
    dc = diff(back, diff(scale(e["closed_tip"], mm), pivot))
    c.measure("closed_world_mm", math.hypot(*dc), world_only=True)
    c.measure("projected_closed_mm", math.dist(dc, scale(normal, setback)))


def fixture(c, e, m, mm):
    c.observed["evidence"] = m.get("evidence")
    c.require(m.get("representation") == "geometry" and m.get("schematic") is True
              and m.get("anchor") == "back_center" and m.get("evidence") == "direct_shape_solid_extents",
              "missing measured schematic fixture extents")
    back = scale(m["back_center_ft"], FT)
    c.measure("back_center_mm", math.dist(back, scale((*e["back_center"], e["base_z"]), mm)))
    for field in ("width", "depth", "height"):
        c.measure(field + "_mm", m[field + "_ft"] * FT - e[field] * mm)
    c.measure("top_mm", back[2] + m["height_ft"] * FT - e["top_z"] * mm)
    a = math.radians(m["angle_degrees"])
    front = math.cos(a), math.sin(a)
    c.measure("front_deg", angle(front, e["front_xy"]), DEG)
    center = diff(back[:2], scale(front, -m["depth_ft"] * FT / 2))
    c.measure("center_mm", math.dist(center, scale(e["center"], mm)))
    for key, sign in (("min_xy", -1), ("max_xy", 1)):
        extent = [x + sign * FT * (abs(u) * m["depth_ft"] + abs(v) * m["width_ft"]) / 2
                  for x, u, v in zip(center, front, left(front))]
        c.measure(key + "_mm", math.dist(extent, scale(e[key], mm)))


def compare(c, group, e, row, walls, by_mark, mm, level):
    m = row["measurements"]
    kind = {"walls": "wall", "doors": "door", "windows": "window"}.get(group, e.get("kind", ""))
    if kind == "flat roof":
        kind = "roof"
    c.require(row["kind"].casefold() == kind.casefold(), f"unexpected kind {row['kind']}")
    c.observed["element_id"] = row["element_id"]
    if group == "walls":
        for end in ("start", "end"):
            wanted = scale((*e[end], e["base_z"]), mm)
            c.measure(end + "_mm", math.dist(scale(m[end + "_ft"], FT), wanted))
        c.measure("height_mm", m["height_ft"] * FT - (e["top_z"] - e["base_z"]) * mm)
        c.measure("thickness_mm", m["thickness_ft"] * FT - e["thickness"] * mm)
        if e["outward"]:
            normal = CARDINAL[e["outward"]]
            c.measure("exterior_deg", angle(m["exterior_axis"], (*normal, 0)), DEG)
            c.require(m["exterior"] == ("left" if dot(normal, left(wall_axis(e))) > 0 else "right"),
                      "reported exterior side")
    elif group in ("doors", "windows"):
        w = walls[e["host"]]
        axis = wall_axis(w)
        o = m["opening"]
        hosts = by_mark[e["host"]]
        c.require(len(hosts) == 1 and hosts[0]["kind"] == "wall" and o["host_id"] == hosts[0]["element_id"],
                  "wrong or missing host " + e["host"])
        z = e["threshold_z" if group == "doors" else "sill_z"]
        c.measure("center_mm", math.dist(scale(o["point_ft"], FT), scale((*e["center"], z), mm)))
        c.measure("at_mm", o["at_ft"] * FT - dot(diff(e["center"], w["start"]), axis) * mm)
        c.measure("sill_mm", o["sill_ft"] * FT + level - z * mm)
        for field in ("width", "height"):
            c.measure(field + "_mm", o["nominal_" + field + "_ft"] * FT - e[field] * mm)
        c.measure("head_mm", (o["point_ft"][2] + o["nominal_height_ft"]) * FT - e["head_z"] * mm)
        if group == "doors":
            door(c, e, m, o, axis, mm)
        else:
            c.measure("facing_deg", angle(o["facing_axis"], (*e["outward_xy"], 0)), DEG)
            c.require(m["facing"] == ("left" if dot(e["outward_xy"], left(axis)) > 0 else "right"),
                      "reported window facing")
    elif group == "fixtures":
        fixture(c, e, m, mm)
        c.measure("elevation_mm", level + m["elevation_ft"] * FT - e["base_z"] * mm)
        # Schematic fixtures have no native host. Check the measured wall face.
        hosts = by_mark[e["wall"]]
        if len(hosts) != 1 or hosts[0]["kind"] != "wall":
            c.errors.append("missing backing wall " + e["wall"])
            return
        w = hosts[0]["measurements"]
        start = w["start_ft"][:2]
        normal = left(unit(diff(w["end_ft"][:2], start)))
        if dot(normal, e["front_xy"]) < 0:
            normal = scale(normal, -1)
        offset = dot(diff(m["back_center_ft"][:2], start), normal)
        c.measure("wall_face_gap_mm", (offset - w["thickness_ft"] / 2) * FT)
    elif group == "slabs":
        for actual, wanted in (("top", "top_z"), ("underside", "base_z"), ("thickness", "thickness")):
            c.measure(actual + "_mm", m[actual + "_ft"] * FT - e[wanted] * mm)
        c.observed["area_m2"] = m["area_sq_ft"] * FT**2 / 1e6
        c.measure("area_mm2", m["area_sq_ft"] * FT**2 - area(e["outline"]) * mm**2, MM2)


def contains(polygon, point):
    x, y = point
    inside = False
    for (u, v), (s, t) in zip(polygon, polygon[1:] + polygon[:1]):
        if (v > y) != (t > y) and x < u + (y - v) * (s - u) / (t - v):
            inside = not inside
    return inside


def rooms(rows, key, unique, level, mm, errors):
    def labels(name):
        return tuple(sorted(s.strip() for s in name.split("/")))

    # Open-plan rooms have multiple labels. The drawing determines which share
    # a boundary. Do not infer the grouping from a list of common room names.
    expected = key["room_finish_faces"]
    if not expected or sorted(s for name in expected for s in labels(name)) != sorted(key["zones"]):
        raise ValueError("missing or extra reference room labels")
    seeds, groups = collections.Counter(), collections.defaultdict(list)
    for row in rows:
        m = row["measurements"]
        groups[labels(m["name"])].append(row)
        seeds[tuple(m["seed_ft"])] += 1
    results = []
    for name, polygon in expected.items():
        c = Check(name)
        matches = groups.pop(labels(name), [])
        c.require(len(matches) == 1, f"expected one room, found {len(matches)}")
        if len(matches) == 1:
            row = matches[0]
            m = row["measurements"]
            c.require(unique(row), "invalid or duplicate room ID")
            c.require(seeds[tuple(m["seed_ft"])] == 1, "duplicate room seed")
            c.observed.update(element_id=row["element_id"], area_m2=m["area_sq_ft"] * FT**2 / 1e6,
                              perimeter_m=m["perimeter_ft"] * FT / 1000)
            c.require(m["area_sq_ft"] > 0 and m["perimeter_ft"] > 0, "room is not enclosed")
            c.measure("seed_z_mm", m["seed_ft"][2] * FT - level)
            c.require(contains(polygon, scale(m["seed_ft"][:2], FT / mm)), "room in wrong location")
            perimeter = sum(math.dist(a, b) for a, b in zip(polygon, polygon[1:] + polygon[:1]))
            c.measure("area_mm2", m["area_sq_ft"] * FT**2 - area(polygon) * mm**2, MM2)
            c.measure("perimeter_mm", m["perimeter_ft"] * FT - perimeter * mm)
        results.append(c.result())
    errors.extend("Unexpected room " + " / ".join(names) for names in groups)
    return results


def score(data, key):
    mm = {"mm": 1, "in": 25.4}[key["units"]]
    groups = ("walls", "doors", "windows", "fixtures", "slabs")
    expected = {e["id"]: (g, e) for g in groups for e in key[g]}
    if not expected or len(expected) != sum(len(key[g]) for g in groups):
        raise ValueError("empty or duplicate drawing marks")
    walls = {w["id"]: w for w in key["walls"]}
    result = data.get("result") or {}
    rows = result.get("elements", [])
    ids = collections.Counter(row.get("element_id") for row in rows)
    by_mark = collections.defaultdict(list)
    errors = []
    for row in rows:
        by_mark[row["source_id"]].append(row)
        if row["kind"] != "room" and row["source_id"] not in expected:
            errors.append("Unexpected mark " + row["source_id"])

    def unique(row):
        i = row.get("element_id")
        return type(i) is int and i > 0 and ids[i] == len(by_mark[row["source_id"]]) == 1

    mode, transaction = data.get("mode"), data.get("transaction")
    if data.get("status") != "success" or (mode, transaction) not in (
            ("preview", "RolledBack"), ("commit", "Committed")):
        errors.append("No successful preview or commit")
    level = result.get("level_elevation_ft", 0) * FT
    level_error = level - key["level"]["elevation"] * mm
    if "level_elevation_ft" not in result or abs(level_error) > MM:
        errors.append("Missing or incorrect level elevation")
    marks = []
    for mark, (group, e) in expected.items():
        c = Check(mark)
        matches = by_mark[mark]
        if not matches:
            c.errors.append("missing mark")
        elif not unique(matches[0]):
            c.errors.append("invalid or duplicate element ID or mark")
        else:
            try:
                compare(c, group, e, matches[0], walls, by_mark, mm, level)
            except (LookupError, TypeError, ValueError, ZeroDivisionError, AttributeError) as ex:
                c.errors.append(f"missing or invalid measurement {ex}")
        marks.append(c.result())
    room_rows = rooms([row for row in rows if row["kind"] == "room"], key, unique, level, mm, errors)
    return dict(project=key["project"], mode=mode, transaction=transaction,
                tolerance=dict(mm=MM, degrees=DEG, mm2=MM2),
                level_error_mm=level_error if "level_elevation_ft" in result else None,
                errors=errors, expected=len(marks), strict=sum(m["strict"] for m in marks),
                projected=sum(m["projected"] for m in marks), marks=marks,
                rooms_passed=sum(m["strict"] for m in room_rows), rooms=room_rows)


def display(report):
    r = report
    print(f"{r['project']}  {r['mode']}  {r['transaction']}")
    print(f"Strict world {r['strict']}/{r['expected']}   Axis-projected {r['projected']}/{r['expected']}"
          f"   Enclosed rooms {r['rooms_passed']}/{len(r['rooms'])}")
    print(f"Limits {MM:g} mm, {DEG:g} degrees, {MM2:g} mm2. Positive offsets follow the wall or go left.")
    missing = []
    for m in r["marks"] + r["rooms"]:
        name, o, d = m["source_id"], m["observed"], m["deviations"]
        if "projected_tip_mm" in d:
            print(f"{name}  pivot along/left {d['pivot_along_mm']:+.3f}/{o['pivot_perpendicular_mm']:+.3f} mm"
                  f"  tip along/left {d['tip_along_mm']:+.3f}/{o['tip_perpendicular_mm']:+.3f} mm"
                  f"  radius {o['radius_mm']:.3f} mm  sweep {o['sweep_deg']:.3f} deg")
        if "area_m2" in o:
            print(f"{name}  {o['area_m2']:.4f} m2")
        if m["failures"] == ["missing mark"]:
            missing.append(name)
        elif m["failures"]:
            print(name, "FAIL", ", ".join(m["failures"]))
        if m["world_only"]:
            print(name, "world", ", ".join(m["world_only"]))
    if missing:
        print("Missing marks", ", ".join(missing))
    for error in r["errors"]:
        print("FAIL", error)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("readback", type=Path)
    parser.add_argument("key", type=Path)
    parser.add_argument("report", type=Path, nargs="?")
    args = parser.parse_args()
    try:
        report = score(*(json.loads(p.read_text(encoding="utf-8-sig")) for p in (args.readback, args.key)))
        if args.report:
            if args.report.resolve() in (args.readback.resolve(), args.key.resolve()):
                parser.error("choose a separate report path")
            args.report.write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
        display(report)
        return int(bool(report["errors"]) or report["strict"] != report["expected"]
                   or report["rooms_passed"] != len(report["rooms"]))
    except (OSError, LookupError, TypeError, ValueError, AttributeError) as ex:
        parser.error(f"invalid input or report path {ex}")


if __name__ == "__main__":
    raise SystemExit(main())
