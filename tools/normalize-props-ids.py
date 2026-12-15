#!/usr/bin/env python3
"""Give every zombie barricade a unique props id and keep the scene id.

The client keys damage by ZombieBlock.ID (PhotonAddDamage walks every block with
that ID), so two barricade pieces may share it on purpose: Playground has two
pieces with ID 5, Office two with ID 10, Sector two with ID 7 (the last pair even
on different buttons). A server that treats props "id" as a primary key would
merge them silently, so the props file keeps the scene value as "source_id" for
grouping and gets a unique 1..N "id" for identification.

Usage: python3 tools/normalize-props-ids.py [root]
"""
import json
import sys
from pathlib import Path

ROOT = Path(sys.argv[1] if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent)
MAPS = ROOT / "server" / "maps"


def main():
    changed = 0
    files = 0
    for path in sorted(MAPS.rglob("*.props.json")):
        data = json.loads(path.read_text(encoding="utf-8"))
        blocks = data.get("blocks") or []
        if not blocks:
            continue
        files += 1
        ordered = sorted(blocks, key=lambda b: b.get("source_index", 0))
        before = [b.get("id") for b in ordered]
        duplicates = len(before) - len(set(before))
        # Every block keeps the scene value separately from the unique key.
        for index, block in enumerate(ordered, start=1):
            if "source_id" not in block:
                block["source_id"] = block["id"]
            block["id"] = index
        data["blocks"] = ordered
        text = json.dumps(data, ensure_ascii=False, indent=2) + "\n"
        if text != path.read_text(encoding="utf-8"):
            path.write_text(text, encoding="utf-8")
            changed += 1
        if duplicates:
            print(f"{path.relative_to(MAPS).as_posix()}: {duplicates} duplicate scene id(s) -> source_id")
    print(f"props files with blocks: {files}, rewritten: {changed}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
