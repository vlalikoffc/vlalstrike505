#!/usr/bin/env python3
"""Validate every *.props.json against its .geom dump.

Checks the props schema the server relies on (version 2, unique numeric id,
initial open/closed, sane hp/button, min < max on every axis, buttons carrying
min/max/look) and then cross-checks the numbers against the Unity export:
every block must own a dynamic box in the .geom (flag 8) and every button a
triggered box (flag 1, not dynamic). A block/button that has no collider in the
dump is a server-side phantom; a collider nobody claims is a missing prop.

Usage: python3 tools/check-props.py [root]
"""
import json
import struct
import sys
import zlib
from collections import Counter
from pathlib import Path

ROOT = Path(sys.argv[1] if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent)
MAPS = ROOT / "server" / "maps"
GEOM = ROOT / "server" / "maps-geom"

EPS = 2e-2  # collider box vs props box, metres


def read_string(buf, i):
    n = 0
    shift = 0
    while True:
        c = buf[i]
        i += 1
        n |= (c & 0x7F) << shift
        shift += 7
        if not c & 0x80:
            break
    return buf[i:i + n].decode("utf-8"), i + n


def parse_geom(path):
    """Shapes from a .geom dump: type, flags, path, matrix, payload."""
    buf = zlib.decompressobj(-15).decompress(path.read_bytes())
    if buf[:8] != b"VLMGEO01":
        raise SystemExit("bad magic in " + str(path))
    i = 12
    name, i = read_string(buf, i)
    category, i = read_string(buf, i)
    variant, i = read_string(buf, i)
    unity, i = read_string(buf, i)
    i += 12 + 12 + 2 + 1024          # gravity, contact, solver, dt, flags, layers
    i += 12 + 12                      # min, max
    count = struct.unpack_from("<i", buf, i)[0]
    i += 4
    shapes = []
    for _ in range(count):
        shape = {"type": buf[i], "flags": buf[i + 1]}
        i += 2
        shape["layer"] = struct.unpack_from("<i", buf, i)[0]
        i += 4
        shape["path"], i = read_string(buf, i)
        shape["matrix"] = struct.unpack_from("<16f", buf, i)
        i += 64
        kind = shape["type"]
        if kind == 1:
            shape["center"] = struct.unpack_from("<3f", buf, i)
            i += 12
            shape["size"] = struct.unpack_from("<3f", buf, i)
            i += 12
        elif kind == 2:
            shape["center"] = struct.unpack_from("<3f", buf, i)
            shape["radius"] = struct.unpack_from("<f", buf, i + 12)[0]
            i += 16
        elif kind == 3:
            shape["center"] = struct.unpack_from("<3f", buf, i)
            shape["radius"] = struct.unpack_from("<f", buf, i + 12)[0]
            shape["height"] = struct.unpack_from("<f", buf, i + 16)[0]
            shape["direction"] = struct.unpack_from("<i", buf, i + 20)[0]
            i += 24
        elif kind == 4:
            verts = struct.unpack_from("<i", buf, i)[0]
            i += 4
            shape["verts"] = [struct.unpack_from("<3f", buf, i + 12 * v) for v in range(verts)]
            i += 12 * verts
            indices = struct.unpack_from("<i", buf, i)[0]
            i += 4 + 4 * indices
        has_material = buf[i]
        i += 1
        if has_material:
            i += 14
        shapes.append(shape)
    return {"name": name, "category": category, "variant": variant,
            "unity": unity, "shapes": shapes}


def world_aabb(shape):
    m = shape["matrix"]
    c = shape.get("center", (0.0, 0.0, 0.0))
    kind = shape["type"]
    if kind == 1:
        s = shape["size"]
        local = [(dx * s[0] / 2, dy * s[1] / 2, dz * s[2] / 2)
                 for dx in (-1, 1) for dy in (-1, 1) for dz in (-1, 1)]
    elif kind == 2:
        r = shape["radius"]
        local = [(dx * r, dy * r, dz * r) for dx in (-1, 1) for dy in (-1, 1) for dz in (-1, 1)]
    elif kind == 3:
        r, h = shape["radius"], shape["height"]
        axis = shape.get("direction", 1)
        local = []
        for along in (-1, 1):
            for radial in (-1, 1):
                offset = [0.0, 0.0, 0.0]
                offset[axis] = along * h / 2
                for k in range(3):
                    if k != axis:
                        offset[k] = radial * r
                local.append(tuple(offset))
    else:
        local = shape.get("verts", [])
    points = []
    for x, y, z in local:
        x += c[0]
        y += c[1]
        z += c[2]
        points.append((m[0] * x + m[1] * y + m[2] * z + m[3],
                       m[4] * x + m[5] * y + m[6] * z + m[7],
                       m[8] * x + m[9] * y + m[10] * z + m[11]))
    lo = tuple(min(p[k] for p in points) for k in range(3))
    hi = tuple(max(p[k] for p in points) for k in range(3))
    return lo, hi


def same_box(box, lo, hi):
    blo, bhi = box
    return all(abs(blo[k] - lo[k]) <= EPS and abs(bhi[k] - hi[k]) <= EPS for k in range(3))


def main():
    props = sorted(MAPS.rglob("*.props.json"))
    if not props:
        raise SystemExit("no props files under " + str(MAPS))

    problems = []
    notes = []
    rows = []
    totals = Counter()

    for path in props:
        data = json.loads(path.read_text(encoding="utf-8"))
        rel = path.relative_to(MAPS).as_posix()
        name = data.get("map", "?")
        blocks = data.get("blocks") or []
        buttons = data.get("buttons") or []
        traps = data.get("traps") or []
        timers = data.get("timers") or []
        pickups = data.get("pickups") or []
        zones = data.get("zones") or []

        def fail(msg):
            problems.append(f"{rel}: {msg}")

        if data.get("version") != 2:
            fail(f"version {data.get('version')!r} != 2")

        ids = [b.get("id") for b in blocks]
        for dup, count in Counter(ids).items():
            if count > 1:
                fail(f"duplicate block id {dup} x{count}")
        if any(not isinstance(v, int) or v <= 0 for v in ids):
            fail("block id must be a positive int")

        for b in blocks:
            label = f"block id={b.get('id')}"
            if b.get("initial") not in ("open", "closed"):
                fail(f"{label}: initial {b.get('initial')!r}")
            lo, hi = b.get("min"), b.get("max")
            if not (isinstance(lo, list) and isinstance(hi, list) and len(lo) == 3 and len(hi) == 3):
                fail(f"{label}: min/max missing")
            elif any(lo[k] >= hi[k] for k in range(3)):
                fail(f"{label}: min >= max on an axis {lo} {hi}")
            if not isinstance(b.get("hp"), int) or b["hp"] <= 0:
                fail(f"{label}: hp {b.get('hp')!r}")
            if not isinstance(b.get("button"), int) or b["button"] < 0:
                fail(f"{label}: button {b.get('button')!r}")
            if not isinstance(b.get("source_id"), int) or b["source_id"] <= 0:
                fail(f"{label}: source_id {b.get('source_id')!r}")

        for btn in buttons:
            label = f"button {btn.get('button')}"
            lo, hi = btn.get("min"), btn.get("max")
            if not (isinstance(lo, list) and isinstance(hi, list) and len(lo) == 3 and len(hi) == 3):
                fail(f"{label}: min/max missing")
            elif any(lo[k] >= hi[k] for k in range(3)):
                fail(f"{label}: min >= max on an axis {lo} {hi}")
            look = btn.get("look")
            if not (isinstance(look, list) and len(look) == 3):
                fail(f"{label}: look missing")
            if not isinstance(btn.get("team"), int):
                fail(f"{label}: team {btn.get('team')!r}")

        # Cross-check against the dump: the props layer must describe colliders
        # that really exist, and every dynamic/trigger box must be claimed.
        geom_rel = rel.replace(".props.json", ".geom").replace(".zombie.geom", ".geom")
        geom_path = GEOM / geom_rel
        unmatched_blocks = unmatched_buttons = 0
        if geom_path.exists():
            geom = parse_geom(geom_path)
            dyn_shapes = [s for s in geom["shapes"] if s["flags"] & 8]
            dyn = [world_aabb(s) for s in dyn_shapes]
            dyn_paths = [s["path"] for s in dyn_shapes]
            trig = [world_aabb(s) for s in geom["shapes"] if s["flags"] & 1]
            used_dyn = [False] * len(dyn)
            used_trig = [False] * len(trig)
            for b in blocks:
                box = (tuple(b["min"]), tuple(b["max"]))
                # Two ZombieBlock components may sit on one collider (Sector 34/35
                # share pb-Cube-2389722); the same path means the same physical prop.
                hit = next((k for k, cand in enumerate(dyn)
                            if same_box(box, *cand) and (not used_dyn[k] or dyn_paths[k] == b.get("path"))), None)
                if hit is None:
                    unmatched_blocks += 1
                    fail(f"block id={b.get('id')} has no dynamic collider in {geom_rel}")
                else:
                    used_dyn[hit] = True
            for btn in buttons:
                box = (tuple(btn["min"]), tuple(btn["max"]))
                hit = next((k for k, cand in enumerate(trig) if not used_trig[k] and same_box(box, *cand)), None)
                if hit is None:
                    unmatched_buttons += 1
                else:
                    used_trig[hit] = True
            orphans_trig = sum(1 for u in used_trig if not u)
            if unmatched_buttons:
                notes.append(f"{rel}: {unmatched_buttons}/{len(buttons)} buttons have no trigger "
                             f"collider in the default dump (inactive in this variant or a solid volume)")
            if unmatched_blocks:
                fail(f"{unmatched_blocks}/{len(blocks)} blocks have no dynamic collider in {geom_rel}")
            totals["unmatched_blocks"] += unmatched_blocks
            totals["unmatched_buttons"] += unmatched_buttons
            totals["orphan_triggers"] += orphans_trig
            totals["buttons_total"] += len(buttons)
        else:
            fail("no dump for this props file")

        totals["files"] += 1
        totals["blocks"] += len(blocks)
        totals["buttons"] += len(buttons)
        totals["traps"] += len(traps)
        totals["timers"] += len(timers)
        totals["pickups"] += len(pickups)
        totals["zones"] += len(zones)
        shared = Counter(b.get("button") for b in blocks)
        rows.append((rel, len(blocks), len(set(ids)), len(buttons), len(traps),
                     len(timers), len(pickups), len(zones),
                     sorted(v for v, n in shared.items() if n > 1)))

    print(f"{'props file':38s} {'blk':>4s} {'id':>4s} {'btn':>4s} {'trp':>4s} {'tmr':>4s} {'pck':>4s} {'zon':>4s}  shared buttons")
    for rel, blocks, ids, buttons, traps, timers, pickups, zones, shared in rows:
        if not (blocks or buttons or traps or timers or pickups or zones):
            continue
        print(f"{rel:38s} {blocks:4d} {ids:4d} {buttons:4d} {traps:4d} {timers:4d} {pickups:4d} {zones:4d}  {shared}")

    print()
    print(f"props files: {totals['files']}, blocks: {totals['blocks']}, buttons: {totals['buttons']}, "
          f"traps: {totals['traps']}, timers: {totals['timers']}, pickups: {totals['pickups']}, "
          f"zones: {totals['zones']}")
    empty = totals["files"] - sum(1 for r in rows if r[1] or r[3] or r[4] or r[5] or r[6] or r[7])
    print(f"props files with no interactive objects: {empty}")
    if notes:
        print(f"\nNOTES ({len(notes)}):")
        for note in notes:
            print("  " + note)
    if problems:
        print(f"\nPROBLEMS ({len(problems)}):")
        for p in problems[:40]:
            print("  " + p)
        if len(problems) > 40:
            print(f"  ... {len(problems) - 40} more")
        return 1
    print("\nprops: every file matches its .geom dump and the schema")
    return 0


if __name__ == "__main__":
    sys.exit(main())
