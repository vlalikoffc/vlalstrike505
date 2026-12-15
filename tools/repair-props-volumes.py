#!/usr/bin/env python3
"""Repair props volumes that came out as placeholders.

The first export measured barricades with Collider.bounds while the collision
pass had already disabled them, so WorldBounds fell back to transform.position
with a 1x1x1 box (Dust/Office blocks) and ButtonVolume collapsed to a single
point (Dust/Office/Sector buttons). The .geom dump still holds the real shape,
so the volume is restored from there: same object path, and for buttons the
dynamic trigger box that contains the recorded point.

Usage: python3 tools/repair-props-volumes.py [--write] [root]
"""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
MAPS = ROOT / "server" / "maps"
GEOM = ROOT / "server" / "maps-geom"

sys.path.insert(0, str(Path(__file__).resolve().parent))
from importlib.util import module_from_spec, spec_from_file_location

spec = spec_from_file_location("check_props", Path(__file__).resolve().parent / "check-props.py")
check = module_from_spec(spec)
spec.loader.exec_module(check)


def contains(aabb, point, pad=1e-3):
    lo, hi = aabb
    return all(lo[k] - pad <= point[k] <= hi[k] + pad for k in range(3))


def center(entry):
    return tuple((entry["min"][k] + entry["max"][k]) / 2 for k in range(3))


def matches(entry, aabb):
    return check.same_box((tuple(entry["min"]), tuple(entry["max"])), aabb[0], aabb[1])


def placeholder(entry):
    """True when the volume is the exporter fallback, not a measured collider."""
    lo, hi = entry["min"], entry["max"]
    if any(lo[k] >= hi[k] for k in range(3)):
        return True
    return all(abs(hi[k] - lo[k] - 1.0) < 1e-4 for k in range(3))


def repair(entries, boxes, label, report, info, rel, use_center):
    """Give every placeholder entry the dump box that belongs to it."""
    free = list(range(len(boxes)))
    restored = []
    # Only entries whose volume matches no collider at all are placeholders;
    # a genuine 1x1x1 barricade still matches its own dumped box.
    pending = [e for e in entries if not any(matches(e, boxes[k]) for k in free)]
    for entry in pending:
        point = center(entry) if use_center else tuple(entry["min"])
        # A barricade keeps its scene path, so a unique path is the strongest
        # evidence; buttons share one path and fall back to distance.
        same_path = [k for k in free if boxes[k][2] == entry.get("path")]
        near = [k for k in free
                if max(abs(center(entry)[i] - (boxes[k][0][i] + boxes[k][1][i]) / 2) for i in range(3)) < 2.0]
        if len(same_path) == 1:
            candidates = same_path
        else:
            candidates = same_path or near
        if not candidates:
            info.append(f"{rel}: {label} {entry.get('id', entry.get('button'))} has no "
                        f"collider within 2 m, volume left as exported")
            continue
        best = min(candidates, key=lambda k: max(
            abs(center(entry)[i] - (boxes[k][0][i] + boxes[k][1][i]) / 2) for i in range(3)))
        lo, hi = boxes[best][:2]
        entry["min"] = [round(v, 3) for v in lo]
        entry["max"] = [round(v, 3) for v in hi]
        free.remove(best)
        restored.append(f"{rel}: {label} {entry.get('id', entry.get('button'))} volume "
                        f"restored from the dump")
    report.extend(restored)
    return len(restored)


def main():
    args = [a for a in sys.argv[1:] if a != "--write"]
    write = "--write" in sys.argv
    root = Path(args[0]) if args else ROOT
    maps = root / "server" / "maps"
    geom = root / "server" / "maps-geom"

    report = []
    info = []
    touched = 0
    for path in sorted(maps.rglob("*.props.json")):
        data = json.loads(path.read_text(encoding="utf-8"))
        rel = path.relative_to(maps).as_posix()
        geom_path = geom / rel.replace(".props.json", ".geom")
        if not geom_path.exists():
            report.append(f"{rel}: no dump, skipped")
            continue
        dump = check.parse_geom(geom_path)
        blocks = [s for s in dump["shapes"] if s["flags"] & 8 and not s["flags"] & 1]
        buttons = [s for s in dump["shapes"] if s["flags"] & 8 and s["flags"] & 1]
        block_boxes = [check.world_aabb(s) + (s["path"],) for s in blocks]
        button_boxes = [check.world_aabb(s) + (s["path"],) for s in buttons]

        fixed = repair(data.get("blocks") or [], block_boxes, "block", report, info, rel, use_center=True)
        fixed += repair(data.get("buttons") or [], button_boxes, "button", report, info, rel, use_center=False)
        if fixed:
            touched += 1
            if write:
                path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    for line in report:
        print(line)
    if info:
        print("\nnot repaired (no matching collider in the dump):")
        for line in info:
            print("  " + line)
    print(f"\nprops files needing a volume repair: {touched}")
    if not write:
        print("dry run, pass --write to apply")
    return 0


if __name__ == "__main__":
    sys.exit(main())
