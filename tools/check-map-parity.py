#!/usr/bin/env python3
"""Cross-check the four geometry sources of the 5.0.5 port.

The server only works when the Unity scenes, the exported maps and the mode
lists agree. This script fails (exit 1) on any disagreement instead of letting a
half-exported set reach a build:

  1. scenes      client/Assets/Levels/Maps/**/*.unity minus the 2 tutorials
  2. maps        server/maps/**/*.vlmap + manifest.json
  3. collision   server/maps-geom/**/*.geom + collision.manifest.json (+ rays)
  4. data        server/maps/modes.json (mode ids) + triggers.json (map keys)

It also prints the scenes that no mode lists. Two are expected and known to be
5.0.5 client facts, not export errors:
  * MiniGames/BoxRoad  - owner decision V-10 (exported, not in any mode list)
  * MiniGames/Football/Skyfield - present in the build, absent from SceneManager
The client mode table also names one map that the build does not contain
("Build Battle" in mode 17); that is reported, not hidden.

Usage: python3 tools/check-map-parity.py [--quiet]
"""
import glob
import json
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

MAPS_ROOT = os.path.join(ROOT, "client", "Assets", "Levels", "Maps")
MAPS_DIR = os.path.join(ROOT, "server", "maps")
GEOM_DIR = os.path.join(ROOT, "server", "maps-geom")

TUTORIALS = "Tutorials/"

# Scenes the client ships without a mode entry (see the module docstring).
SCENES_WITHOUT_MODE_OK = {
    "MiniGames/BoxRoad/BoxRoad",
    "MiniGames/Football/Skyfield/Skyfield",
}

# Mode entries whose map is not in the build (5.0.5 SceneManager lists it).
MODE_MAPS_WITHOUT_SCENE_OK = {"Build Battle"}

EXPECTED_SCENES = 67
EXPECTED_MODE_IDS = {"0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10",
                     "11", "12", "14", "15", "16", "17", "18", "19", "20"}


def fail(errors, message):
    # errors may be None when a caller only wants the parsed body back.
    if errors is not None:
        errors.append(message)


def scenes_on_disk():
    found = set()
    for path in glob.glob(os.path.join(MAPS_ROOT, "**", "*.unity"), recursive=True):
        rel = os.path.relpath(path, MAPS_ROOT).replace(os.sep, "/")
        rel = rel[: -len(".unity")]
        if rel.startswith(TUTORIALS):
            continue
        found.add(rel)
    return found


def split_variant(rel, suffix):
    if rel.endswith(".zombie" + suffix):
        return rel[: -len(".zombie" + suffix)], "zombie"
    if rel.endswith(suffix):
        return rel[: -len(suffix)], "default"
    return None, None


def files_with_suffix(root, suffix):
    out = set()
    for path in glob.glob(os.path.join(root, "**", "*" + suffix), recursive=True):
        rel = os.path.relpath(path, root).replace(os.sep, "/")
        base, variant = split_variant(rel, suffix)
        if base is None:
            continue
        out.add((base, variant))
    return out


def load_json(path, errors, what):
    if not os.path.exists(path):
        fail(errors, f"{what} is missing: {os.path.relpath(path, ROOT)}")
        return None
    try:
        with open(path, encoding="utf-8") as handle:
            return json.load(handle)
    except Exception as exc:  # noqa: BLE001 - report the real parse error
        fail(errors, f"{what} is not valid JSON: {exc}")
        return None


def map_key(category, name):
    return f"{category}/{name}" if category else name


def main():
    quiet = "--quiet" in sys.argv[1:]
    errors = []
    notes = []

    scenes = scenes_on_disk()
    if len(scenes) != EXPECTED_SCENES:
        fail(errors, f"scenes: {len(scenes)} on disk, expected {EXPECTED_SCENES} "
                     f"(69 minus the 2 tutorials)")

    manifest = load_json(os.path.join(MAPS_DIR, "manifest.json"), errors, "maps/manifest.json")
    manifest_files = set()
    manifest_keys = set()
    manifest_variants = {}
    if manifest is not None:
        for entry in manifest.get("maps", []):
            rel = entry.get("file", "")
            base, variant = split_variant(rel, ".vlmap")
            if base is None:
                fail(errors, f"manifest entry with no .vlmap file: {entry!r}")
                continue
            manifest_files.add((base, variant))
            key = map_key(entry.get("category", ""), entry.get("name", ""))
            manifest_keys.add(key)
            manifest_variants.setdefault(key, set()).add(entry.get("variant", ""))

    vlmap_files = files_with_suffix(MAPS_DIR, ".vlmap")
    if vlmap_files != manifest_files:
        only_files = sorted(vlmap_files - manifest_files)
        only_manifest = sorted(manifest_files - vlmap_files)
        fail(errors, f"vlmap files and manifest disagree: {len(only_files)} files not in "
                     f"manifest {only_files[:3]}, {len(only_manifest)} manifest entries without "
                     f"file {only_manifest[:3]}")

    expected_files = {(scene, variant) for scene in scenes for variant in ("default", "zombie")}
    if vlmap_files != expected_files:
        missing = sorted(expected_files - vlmap_files)
        extra = sorted(vlmap_files - expected_files)
        fail(errors, f"vlmap set does not match 67 scenes x 2 variants: missing {missing[:5]}, "
                     f"extra {extra[:5]}")
    if manifest_keys != scenes:
        fail(errors, f"manifest map keys differ from scenes: missing {sorted(scenes - manifest_keys)[:5]}, "
                     f"extra {sorted(manifest_keys - scenes)[:5]}")

    geom_files = files_with_suffix(GEOM_DIR, ".geom")
    if geom_files != vlmap_files:
        missing = sorted(vlmap_files - geom_files)
        extra = sorted(geom_files - vlmap_files)
        fail(errors, f"maps-geom does not cover the same maps: missing {missing[:5]}, extra {extra[:5]}")

    collision = load_json(os.path.join(GEOM_DIR, "collision.manifest.json"), errors,
                          "maps-geom/collision.manifest.json")
    collision_keys = set()
    collision_files = set()
    collision_rays = set()
    if collision is not None:
        for entry in collision.get("maps", []):
            rel = entry.get("file", "")
            base, variant = split_variant(rel, ".geom")
            if base is None:
                fail(errors, f"collision entry with no .geom file: {entry!r}")
                continue
            collision_files.add((base, variant))
            collision_keys.add(map_key(entry.get("category", ""), entry.get("name", "")))
            if "rays" in entry:
                rays_rel = entry["rays"]
                if not os.path.exists(os.path.join(GEOM_DIR, rays_rel)):
                    fail(errors, f"collision manifest names a missing ray file: {rays_rel}")
                collision_rays.add(rays_rel)
        if collision_files != geom_files:
            missing = sorted(geom_files - collision_files)
            extra = sorted(collision_files - geom_files)
            fail(errors, f"collision.manifest does not cover the .geom files: missing {missing[:5]}, "
                         f"extra {extra[:5]}")
        if collision_keys != scenes:
            fail(errors, f"collision.manifest keys differ from scenes: "
                         f"missing {sorted(scenes - collision_keys)[:5]}, "
                         f"extra {sorted(collision_keys - scenes)[:5]}")

    triggers = load_json(os.path.join(MAPS_DIR, "triggers.json"), errors, "maps/triggers.json")
    trigger_keys = set()
    trigger_counts = {}
    if triggers is not None:
        if triggers.get("version") != 2:
            fail(errors, f"triggers.json version is {triggers.get('version')}, expected 2")
        trigger_keys = set(triggers.get("maps", {}))
        for key, body in triggers.get("maps", {}).items():
            trigger_counts[key] = (len(body.get("teleports", [])), len(body.get("climbs", [])),
                                   len(body.get("triggers", [])))
        if trigger_keys != scenes:
            fail(errors, f"triggers.json keys differ from scenes: "
                         f"missing {sorted(scenes - trigger_keys)[:5]}, "
                         f"extra {sorted(trigger_keys - scenes)[:5]}")

    modes = load_json(os.path.join(MAPS_DIR, "modes.json"), errors, "maps/modes.json")
    mode_ids = set()
    mode_maps = set()
    if modes is not None:
        mode_ids = set(modes)
        if mode_ids != EXPECTED_MODE_IDS:
            fail(errors, f"modes.json ids differ from 5.0.5: missing "
                         f"{sorted(EXPECTED_MODE_IDS - mode_ids)}, extra {sorted(mode_ids - EXPECTED_MODE_IDS)}")
        for mode_id, maps in modes.items():
            for name in maps:
                mode_maps.add(name)

    scene_names = {scene.split("/")[-1]: scene for scene in scenes}
    mode_maps_missing = sorted(mode_maps - set(scene_names))
    for name in mode_maps_missing:
        if name in MODE_MAPS_WITHOUT_SCENE_OK:
            notes.append(f"mode map without a scene (client data): {name}")
            continue
        fail(errors, f"modes.json lists a map that has no scene: {name}")

    scenes_without_mode = sorted(scene for scene in scenes
                                 if scene.split("/")[-1] not in mode_maps)
    unexpected = [scene for scene in scenes_without_mode if scene not in SCENES_WITHOUT_MODE_OK]
    if unexpected:
        fail(errors, f"scenes without a mode entry: {unexpected}")

    rays = [path for path in glob.glob(os.path.join(GEOM_DIR, "**", "*.rays.json"), recursive=True)]

    # Props sidecar (spec: reports 12-triggers-inventory.md §4). Every scene gets
    # one file, even when it has no interactive objects, so a later phase never
    # has to run Unity again just to discover "nothing here".
    props_totals = {"blocks": 0, "buttons": 0, "traps": 0, "timers": 0, "pickups": 0, "zones": 0}
    props_files = 0
    unregistered_blocks = []
    zombie_buttons = 0
    trap_buttons = 0
    for scene in sorted(scenes):
        props_path = os.path.join(MAPS_DIR, scene + ".props.json")
        body = load_json(props_path, errors, scene + ".props.json")
        if body is None:
            continue
        props_files += 1
        if body.get("version") != 2:
            fail(errors, f"{scene}.props.json version is {body.get('version')}, expected 2")
        for key in ("blocks", "buttons", "traps", "timers", "pickups", "zones"):
            value = body.get(key)
            if not isinstance(value, list):
                fail(errors, f"{scene}.props.json has no {key}[] array")
                continue
            props_totals[key] += len(value)
        for block in body.get("blocks", []):
            if block.get("initial") != "open":
                fail(errors, f"{scene}.props.json block {block.get('id')} initial={block.get('initial')} != open")
            if block.get("hits_per_damage") != 1:
                fail(errors, f"{scene}.props.json block {block.get('id')} hits_per_damage != 1")
            if block.get("team_damage") != 2:
                fail(errors, f"{scene}.props.json block {block.get('id')} team_damage != 2")
            if not block.get("in_registry", True):
                unregistered_blocks.append((scene, block.get("source_index"), block.get("id")))
        for button in body.get("buttons", []):
            if button.get("kind") == "trap":
                trap_buttons += 1
            else:
                zombie_buttons += 1

    # A barricade that has blocks or buttons must have dynamic colliders in the
    # dump, otherwise the server sees "no object there" and props.json points at
    # nothing. Both variants of a map carry the same dynamics.
    dynamic_by_map = {}
    if collision is not None:
        for entry in collision.get("maps", []):
            dynamic_by_map[(entry.get("category"), entry.get("variant"))] = entry.get("dynamic", 0)
    for scene in sorted(scenes):
        props_path = os.path.join(MAPS_DIR, scene + ".props.json")
        body = load_json(props_path, None, scene)
        if not body:
            continue
        # Only barricades and their zombie buttons are dynamic. TrapButton is a
        # static trigger the server reads from the normal dump, so it does not
        # count here.
        interactive = len(body.get("blocks", [])) + sum(
            1 for button in body.get("buttons", []) if button.get("kind") != "trap")
        category = scene.rsplit("/", 1)[0]
        dynamic = dynamic_by_map.get((category, "default"), None)
        if interactive and not dynamic:
            fail(errors, f"{scene} has {interactive} props but {dynamic or 0} dynamic colliders in the dump")

    print(f"scenes:                     {len(scenes)}")
    print(f"maps .vlmap:                {len(vlmap_files)} (manifest {len(manifest_files)})")
    print(f"maps-geom .geom:            {len(geom_files)} (manifest {len(collision_files)})")
    print(f"rays .json:                 {len(rays)} (manifest {len(collision_rays)})")
    print(f"triggers.json maps:         {len(trigger_keys)}")
    print(f"props.json files:           {props_files} ({props_totals['blocks']} blocks, "
          f"{props_totals['buttons']} buttons: {zombie_buttons} zombie + {trap_buttons} trap)")
    print(f"props.json other:           {props_totals['traps']} traps, {props_totals['timers']} timers, "
          f"{props_totals['pickups']} pickups, {props_totals['zones']} zones")
    print(f"modes.json ids:             {len(mode_ids)}")
    print(f"scenes without mode:        {len(scenes_without_mode)} "
          f"({', '.join(scenes_without_mode) if scenes_without_mode else 'none'})")
    if not quiet and trigger_counts:
        teleports = sum(t[0] for t in trigger_counts.values())
        climbs = sum(t[1] for t in trigger_counts.values())
        volumes = sum(t[2] for t in trigger_counts.values())
        print(f"triggers:                   {teleports} teleports, {climbs} climb volumes, "
              f"{volumes} total trigger components")
    for scene, index, block_id in unregistered_blocks:
        notes.append(f"client data bug: {scene} block source_index={index} id={block_id} "
                     f"is not in ZombieMode.Blocks[] and can never be destroyed")
    for note in notes:
        print(f"note: {note}")

    if errors:
        print(f"\nDISCREPANCIES: {len(errors)}")
        for error in errors:
            print(f"  FAIL {error}")
        return 1
    print("\nOK: scenes, .vlmap, .geom, rays, triggers and modes agree")
    return 0


if __name__ == "__main__":
    sys.exit(main())
