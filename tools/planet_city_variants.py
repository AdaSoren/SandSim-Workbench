#!/usr/bin/env python3
"""Generate the larger planet-city variants from scenes/planet-city.json.

    python3 tools/planet_city_variants.py            # writes scenes/planet-city-{atmosphere,dome,underground}.json
    python3 tools/planet_city_variants.py --check    # exit 1 if a committed scene differs from what this would write

All three use the same grid and the same planet: the bedrock / crust / regolith block pattern of planet-city
extended sideways and downwards. The city (the street slab and every op after it in planet-city.json) is copied
unchanged except for a constant (dx, dy) shift. See docs/planet-city-variants.md.

The v2 format has rect, shell, disc and gas ops only; later ops overwrite earlier ones, a solid op of "vacuum"
erases, and a gas op fills only cells that hold no material at that point (it does replace gas already there).
So curved air volumes (inside the dome, the cavern vault) are filled with one gas strip per 0.25 m cell row,
clipped to the shape, and every row gets its hydrostatic pressure p0 * exp(-h / H).
Ellipses (the cavern vault) are drawn the same way, one rect per cell row.
"""
import argparse
import json
import math
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SCENES = os.path.join(ROOT, "scenes")
BASE = os.path.join(SCENES, "planet-city.json")

# ---------------------------------------------------------------- shared layout
W, H = 640.0, 256.0          # grid, metres (2560 x 1024 base cells at 0.25 m)
CELL = 0.25
SURFACE = 132.0              # top of the topsoil: bedrock base 1 m + 10 bedrock courses + 6 crust courses + 1 m topsoil
BEDROCK_COURSES = 10         # 10 m high, 20 m pitch, 0.5 m joints, alternate courses staggered 10 m
CRUST_COURSES = 6            # 5 m pitch, 0.25 m joints, alternate courses staggered 2.5 m
BASE_SURFACE = 32.0          # planet-city's surface (street slab top)
CITY_DX = 260.0              # city x shift: a multiple of both block pitches, so the city sits on the blocks as before
# Air
P0 = 101325.0
T0 = 293.0
R_AIR = 287.05
G = 9.81
SCALE_HEIGHT = R_AIR * T0 / G  # isothermal scale height, ~8.57 km

assert 1 + 10 * BEDROCK_COURSES + 5 * CRUST_COURSES + 1 == SURFACE

# Dome (planet-city-dome): a hollow disc of ceramic centred on the city at street level, cut off by the ground.
DOME_INNER_R = 67.0          # was 52 (centred on the city); widened and shifted left to make room for the lake
DOME_CENTRE_DX = -15.0       # dome centre relative to the city centre: the right wall stays 6 m from the city
DOME_THICKNESS = 1.0
DOME_FOOT_DEPTH = 6.0        # the ring continues this far into the ground (through the topsoil into the crust)
DOME_MATERIAL = "ceramic"

# Lake (planet-city-atmosphere and planet-city-dome): a basin left of the city, cut through the topsoil into the
# crust, lined with a bonded rock bed (so the loose regolith topsoil and joints cannot slump into the water), filled
# with liquid water to LAKE_FREEBOARD below the rim and open to the air above.
LAKE_X0 = 250.0              # rim, left (the city street starts at x = 280)
LAKE_X1 = 272.0              # rim, right: 22 m wide at the rim
LAKE_DEPTH = 3.5             # rim to floor
LAKE_FLOOR_W = 11.0          # flat floor width (sides slope about 1 in 1.6)
LAKE_BED = 0.5               # bonded rock bed under the water
LAKE_FREEBOARD = 0.5         # water surface this far below the rim

# Cavern (planet-city-underground): rect hall plus an elliptical vault, lined with bonded rock.
CAVE_STREET_TOP = 52.0       # street top in the cavern (planet-city: 32)
CAVE_HALF_SPAN = 52.0        # inner half width (street is 92 m wide; 6 m clear each side)
CAVE_WALL_H = 34.0           # vertical walls above the street top (tower B is 30 m, A + tank 26 m)
CAVE_VAULT_RISE = 10.0       # elliptical vault rise above the walls
CAVE_LINER = 2.0             # bonded rock lining: floor, walls and vault (unbonded joint regolith would pour in)


def num(v):
    """Short, stable number text: 20 not 20.0, 2.5, 101012.3."""
    if abs(v - round(v)) < 1e-9:
        return str(int(round(v)))
    s = f"{v:.4f}".rstrip("0").rstrip(".")
    return s


def snap(v):
    return round(v / CELL) * CELL


def op_line(op):
    parts = []
    for k, v in op.items():
        if isinstance(v, (int, float)) and not isinstance(v, bool):
            parts.append(f'"{k}": {num(float(v))}')
        else:
            parts.append(f'"{k}": {json.dumps(v)}')
    return "{ " + ", ".join(parts) + " }"


def rect(label, comp, x, y, w, h, material="rock", bond="structure"):
    return {"label": label, "component": comp, "xM": x, "yM": y, "wM": w, "hM": h, "material": material, "bond": bond, "op": "rect"}


def vacuum_rect(label, x, y, w, h):
    return {"label": label, "xM": x, "yM": y, "wM": w, "hM": h, "material": "vacuum", "op": "rect"}


def gas(label, x, y, w, h, p):
    return {"label": label, "xM": x, "yM": y, "wM": w, "hM": h, "species": "air", "pressurePa": round(p, 1), "temperatureK": T0, "op": "gas"}


def pressure_at(height_above_ref):
    return P0 * math.exp(-height_above_ref / SCALE_HEIGHT)


# ---------------------------------------------------------------- planet
def course(comp, course_no, y, pitch, joint, height, offset):
    """One course of blocks: blocks pitch - joint wide; offset courses start with a part block; the last block reaches the edge."""
    ops = []
    xs = ([0.0] if offset > 0 else []) + [offset + k * pitch for k in range(int(math.ceil((W - offset) / pitch)))]
    for i, x in enumerate(xs):
        if x >= W:
            continue
        nxt = xs[i + 1] if i + 1 < len(xs) else W
        w = W - x if nxt >= W else nxt - x - joint
        ops.append(rect(f"{comp} c{course_no} x{num(x)}", comp, x, y, w, height))
    return ops


def planet():
    ops = [
        rect("regolith fill (joints and topsoil)", "regolith", 0, 1, W, SURFACE - 1, bond="none"),
        rect("bedrock base", "bedrock", 0, 0, W, 1),
    ]
    y = 1.0
    for c in range(BEDROCK_COURSES):
        ops += course("bedrock", c + 1, y, 20.0, 0.5, 9.5, 10.0 if c % 2 else 0.0)
        y += 10.0
    for c in range(CRUST_COURSES):
        ops += course("crust", c + 1, y, 5.0, 0.25, 4.75, 2.5 if c % 2 else 0.0)
        y += 5.0
    assert y == SURFACE - 1
    return ops


# ---------------------------------------------------------------- lake
def lake_half(y, extra=0.0):
    """Half width of the basin at height y (sloped sides, flat floor), widened by extra; None below the floor."""
    floor = SURFACE - LAKE_DEPTH
    if y < floor - extra:
        return None
    top_half, floor_half = (LAKE_X1 - LAKE_X0) / 2, LAKE_FLOOR_W / 2
    f = min(1.0, max(0.0, (y - floor) / LAKE_DEPTH))
    return floor_half + (top_half - floor_half) * f + extra


def lake():
    """Bed rows (bonded rock), then the basin rows emptied, then water rows and the air rows above the water."""
    cx = (LAKE_X0 + LAKE_X1) / 2
    floor = SURFACE - LAKE_DEPTH
    water_top = SURFACE - LAKE_FREEBOARD
    ops = []
    rows = int(round((LAKE_DEPTH + LAKE_BED) / CELL))
    for r in range(rows):
        y = floor - LAKE_BED + r * CELL
        half = lake_half(y + CELL / 2, LAKE_BED)
        a, b = snap(cx - half), snap(cx + half)
        ops.append(rect(f"lake bed row {r}", "lake_bed", a, y, b - a, CELL))
    basin = []
    for r in range(int(round(LAKE_DEPTH / CELL))):
        y = floor + r * CELL
        half = lake_half(y + CELL / 2)
        a, b = snap(cx - half), snap(cx + half)
        basin.append((y, a, b))
        ops.append(vacuum_rect(f"lake basin row {r}", a, y, b - a, CELL))
    for r, (y, a, b) in enumerate(basin):
        if y + CELL <= water_top + 1e-9:
            ops.append(rect(f"lake water row {r}", "lake", a, y, b - a, CELL, material="water", bond="none"))
        else:
            ops.append(gas(f"lake air row {r}", a, y, b - a, CELL, pressure_at(y + CELL / 2 - SURFACE)))
    return ops


def lake_text():
    return (f" Lake: a {num(LAKE_X1 - LAKE_X0)} m wide, {num(LAKE_DEPTH)} m deep basin at x = {num(LAKE_X0)}-{num(LAKE_X1)} m "
            f"(left of the city) with sloped sides and a {num(LAKE_BED)} m bonded rock bed, liquid water at 293 K up to "
            f"{num(LAKE_FREEBOARD)} m below the rim, air above.")


# ---------------------------------------------------------------- city
def city(base, dx, dy):
    """The street slab and every op after it in planet-city.json, shifted by (dx, dy)."""
    ops = base["ops"]
    start = next(i for i, o in enumerate(ops) if o.get("component") == "street")
    out = []
    for o in ops[start:]:
        o = dict(o)
        o["xM"] = o["xM"] + dx
        o["yM"] = o["yM"] + dy
        out.append(o)
    return out


def city_span(base):
    ops = [o for o in base["ops"] if o.get("component") == "street"]
    s = ops[0]
    return s["xM"], s["xM"] + s["wM"]


# ---------------------------------------------------------------- variants
def header(base, sid, description, components, boundary=None):
    h = {
        "id": sid,
        "description": description,
        "widthM": W,
        "heightM": H,
        "cellSizeM": CELL,
        "originXM": 0,
        "originYM": 0,
        "gravity": base["gravity"],
        "exterior": "vacuum",
    }
    if boundary is not None:
        h["boundary"] = boundary  # optional v2 field: "ambient" = ambient air beyond the grid edges
    h["defaultTemperatureK"] = base["defaultTemperatureK"]
    h["components"] = [{"tag": t} for t in components]
    return h


BASE_TAGS = ["regolith", "bedrock", "crust", "street", "tower_a", "tower_a_tank", "tower_b", "block_c", "block_d", "kiosks"]


def atmosphere(base):
    dy = SURFACE - BASE_SURFACE
    ops = planet() + lake()
    # Air above the ground, one strip per cell row: hydrostatic, isothermal. Written before the city so the city's
    # own walls and building air (101325 Pa, unchanged ops) overwrite it.
    rows = int(round((H - SURFACE) / CELL))
    for r in range(rows):
        y = SURFACE + r * CELL
        ops.append(gas(f"atmosphere row {r}", 0, y, W, CELL, pressure_at(y + CELL / 2 - SURFACE)))
    ops += city(base, CITY_DX, dy)
    desc = (f"Multi-scale test (workbench scene in the official v2 format, not an official v2 scene): planet-city's city on a "
            f"much larger planet, {num(W)} x {num(H)} m at 0.25 m base cells, uniform 9.81 m/s^2 gravity, with an outdoor "
            f"atmosphere: air at 293 K above the ground, hydrostatic (p = 101325 Pa x exp(-h / 8.57 km), one gas strip per "
            f"cell row, 101325 Pa at the ground, {num(round(pressure_at(H - SURFACE)))} Pa at the top). Ambient-air boundary "
            f"(boundary: ambient): beyond the grid edges the air continues at each edge cell's load state, so at rest "
            f"it neither drains nor moves, while blasts, gas, debris and projectiles still leave through the edges; below "
            f"the ground the edges are closed to gas (the ground continues). Models without the ambient boundary load it "
            f"with vacuum edges and the air drains out; see docs/planet-city-variants.md. Planet: bedrock in 20 m blocks "
            f"(10 courses), crust in 5 m blocks (6 courses), regolith joints and topsoil; surface at y = {num(SURFACE)} m. "
            f"City shifted by ({num(CITY_DX)}, {num(dy)}) m." + lake_text())
    s = header(base, "planet-city-atmosphere", desc, BASE_TAGS + ["lake_bed", "lake"], boundary="ambient")
    s["ops"] = ops
    return s


def dome(base):
    dy = SURFACE - BASE_SURFACE
    x0, x1 = city_span(base)
    cx = (x0 + x1) / 2 + CITY_DX + DOME_CENTRE_DX
    r_in, r_out = DOME_INNER_R, DOME_INNER_R + DOME_THICKNESS
    # Ring first (outer disc of ceramic, inner disc of vacuum), then the planet overwrites its lower half, then
    # footings take the ring down into the ground, then the air, then the city.
    ops = [
        {"label": "dome shell (outer disc)", "component": "dome", "xM": cx, "yM": SURFACE, "radiusM": r_out, "material": DOME_MATERIAL, "bond": "structure", "op": "disc"},
        {"label": "dome hollow (inner disc)", "xM": cx, "yM": SURFACE, "radiusM": r_in, "material": "vacuum", "op": "disc"},
    ]
    ops += planet()
    for side, fx in (("left", cx - r_out), ("right", cx + r_in)):
        ops.append(rect(f"dome footing {side}", "dome", fx, SURFACE - DOME_FOOT_DEPTH, DOME_THICKNESS, DOME_FOOT_DEPTH, material=DOME_MATERIAL))
    assert cx - r_in + 4 <= LAKE_X0 - LAKE_BED, "lake too close to the dome wall"
    ops += lake()
    rows = int(round(r_in / CELL))
    for r in range(rows):
        y = SURFACE + r * CELL
        yc = y + CELL / 2
        half = math.sqrt(max(0.0, r_in * r_in - (yc - SURFACE) ** 2))
        a, b = snap(cx - half), snap(cx + half)  # cells partly outside the hollow are ceramic, and gas skips them
        if b - a < CELL:
            continue
        ops.append(gas(f"dome air row {r}", a, y, b - a, CELL, pressure_at(yc - SURFACE)))
    ops += city(base, CITY_DX, dy)
    desc = (f"Multi-scale test (workbench scene in the official v2 format, not an official v2 scene): planet-city's city "
            f"under a dome on a much larger airless planet, {num(W)} x {num(H)} m at 0.25 m base cells, uniform 9.81 m/s^2 "
            f"gravity. Dome: a {num(DOME_THICKNESS)} m {DOME_MATERIAL} half-ring, inner radius {num(r_in)} m (span "
            f"{num(2 * r_in)} m, {num(r_in)} m high) at street level, centred {num(-DOME_CENTRE_DX)} m left of the city centre, its feet taken {num(DOME_FOOT_DEPTH)} m "
            f"into the ground. Air at 293 K inside, hydrostatic from 101325 Pa at the ground; vacuum outside. Planet: bedrock "
            f"in 20 m blocks (10 courses), crust in 5 m blocks (6 courses), regolith joints and topsoil; surface at "
            f"y = {num(SURFACE)} m. City shifted by ({num(CITY_DX)}, {num(dy)}) m." + lake_text())
    s = header(base, "planet-city-dome", desc, BASE_TAGS + ["dome", "lake_bed", "lake"])
    s["ops"] = ops
    return s


def ellipse_rows(cx, base_y, a, b):
    """Cell rows of the upper half of an ellipse centred at (cx, base_y): (y, x0, x1) snapped to cells."""
    out = []
    rows = int(math.ceil(b / CELL))
    for r in range(rows):
        y = base_y + r * CELL
        yc = y + CELL / 2
        if yc - base_y > b:
            break
        half = a * math.sqrt(max(0.0, 1 - ((yc - base_y) / b) ** 2))
        x0, x1 = snap(cx - half), snap(cx + half)
        if x1 - x0 >= CELL:
            out.append((y, x0, x1))
    return out


def underground(base):
    dy = CAVE_STREET_TOP - BASE_SURFACE
    x0, x1 = city_span(base)
    cx = (x0 + x1) / 2 + CITY_DX
    floor = CAVE_STREET_TOP - CELL           # cavern floor = street slab bottom
    wall_top = CAVE_STREET_TOP + CAVE_WALL_H
    a, t = CAVE_HALF_SPAN, CAVE_LINER
    ops = planet()
    # Lining: a bonded rock block the size of the cavern plus the liner, with an elliptical top.
    ops.append(rect("cavern liner (floor and walls)", "cavern_liner", cx - a - t, floor - t, 2 * (a + t), wall_top - floor + t))
    for r, (y, lx0, lx1) in enumerate(ellipse_rows(cx, wall_top, a + t, CAVE_VAULT_RISE + t)):
        ops.append(rect(f"cavern liner vault row {r}", "cavern_liner", lx0, y, lx1 - lx0, CELL))
    # Hollow: the hall and its vault.
    ops.append(vacuum_rect("cavern hall", cx - a, floor, 2 * a, wall_top - floor))
    vault = ellipse_rows(cx, wall_top, a, CAVE_VAULT_RISE)
    for r, (y, vx0, vx1) in enumerate(vault):
        ops.append(vacuum_rect(f"cavern vault row {r}", vx0, y, vx1 - vx0, CELL))
    # Air, before the city (the city's walls and building air overwrite it).
    rows = int(round((wall_top - CAVE_STREET_TOP) / CELL))
    for r in range(rows):
        y = CAVE_STREET_TOP + r * CELL
        ops.append(gas(f"cavern air row {r}", cx - a, y, 2 * a, CELL, pressure_at(y + CELL / 2 - CAVE_STREET_TOP)))
    for r, (y, vx0, vx1) in enumerate(vault):
        ops.append(gas(f"cavern vault air row {r}", vx0, y, vx1 - vx0, CELL, pressure_at(y + CELL / 2 - CAVE_STREET_TOP)))
    # Floor strips beside the street (the street is the floor under the city; the liner floor is 0.25 m lower).
    ops.append(gas("cavern air beside street left", cx - a, floor, x0 + CITY_DX - (cx - a), CELL, pressure_at(-CELL / 2)))
    ops.append(gas("cavern air beside street right", x1 + CITY_DX, floor, cx + a - (x1 + CITY_DX), CELL, pressure_at(-CELL / 2)))
    ops += city(base, CITY_DX, dy)
    roof_top = wall_top + CAVE_VAULT_RISE + t
    desc = (f"Multi-scale test (workbench scene in the official v2 format, not an official v2 scene): planet-city's city in a "
            f"cavern under the surface of a much larger airless planet, {num(W)} x {num(H)} m at 0.25 m base cells, uniform "
            f"9.81 m/s^2 gravity. Cavern: {num(2 * a)} m wide, walls {num(CAVE_WALL_H)} m above the street with a "
            f"{num(CAVE_VAULT_RISE)} m elliptical vault, lined with {num(t)} m of bonded rock; {num(SURFACE - roof_top)} m of "
            f"rock, crust and regolith above the lining. Air at 293 K inside, hydrostatic from 101325 Pa at the street; "
            f"vacuum above the surface. Planet: bedrock in 20 m blocks (10 courses), crust in 5 m blocks (6 courses), "
            f"regolith joints and topsoil; surface at y = {num(SURFACE)} m. City shifted by ({num(CITY_DX)}, {num(dy)}) m.")
    s = header(base, "planet-city-underground", desc, BASE_TAGS + ["cavern_liner"])
    s["ops"] = ops
    return s


def render(scene):
    head = {k: v for k, v in scene.items() if k not in ("components", "ops")}
    lines = ["{"]
    for k, v in head.items():
        if isinstance(v, (int, float)) and not isinstance(v, bool):
            lines.append(f'  "{k}": {num(float(v))},')
        elif isinstance(v, dict):
            inner = ", ".join(f'"{a}": {num(float(b)) if isinstance(b, (int, float)) else json.dumps(b)}' for a, b in v.items())
            lines.append(f'  "{k}": {{ {inner} }},')
        else:
            lines.append(f'  "{k}": {json.dumps(v)},')
    lines.append('  "components": [')
    lines.append(",\n".join(f'    {{ "tag": {json.dumps(c["tag"])} }}' for c in scene["components"]))
    lines.append("  ],")
    lines.append('  "ops": [')
    lines.append(",\n".join("    " + op_line(o) for o in scene["ops"]))
    lines.append("  ]")
    lines.append("}")
    return "\n".join(lines) + "\n"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--check", action="store_true", help="compare with the committed files instead of writing")
    args = ap.parse_args()
    with open(BASE, encoding="utf-8") as f:
        base = json.load(f)
    bad = 0
    for scene in (atmosphere(base), dome(base), underground(base)):
        text = render(scene)
        json.loads(text)  # well formed
        path = os.path.join(SCENES, scene["id"] + ".json")
        if args.check:
            old = open(path, encoding="utf-8").read() if os.path.exists(path) else ""
            if old != text:
                print(f"{path}: differs from the generator output")
                bad += 1
        else:
            with open(path, "w", encoding="utf-8", newline="\n") as f:
                f.write(text)
            print(f"wrote {os.path.relpath(path, ROOT)}: {len(scene['ops'])} ops, {len(text) // 1024} KB")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
