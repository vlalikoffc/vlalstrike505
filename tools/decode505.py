#!/usr/bin/env python3
"""Decode Block Strike 5.0.5 client asset data (GameSettings.asset, SceneManager.txt, nValue.txt).

No Unity needed. Crypto types are plain XOR (CryptoInt, CryptoBool, CryptoFloat, CryptoString UTF-16LE),
Utils.XOR is RC4 with GameSettings.Keys[0] as key.

Usage:
  python3 decode505.py <client_dir> <out_dir>
"""
import json
import os
import struct
import sys


# ---------- minimal Unity YAML reader ----------

def toks(text):
    out = []
    for raw in text.split("\n"):
        s = raw.strip()
        if not s or s.startswith("%") or s.startswith("---") or s == "MonoBehaviour:":
            continue
        indent = len(raw) - len(raw.lstrip(" "))
        out.append((indent, s))
    return out


def scalar(s):
    if s in ("", "~", "null"):
        return None
    # Unity serializes an empty list/dict inline: "Skins: []", "Upgrades: []".
    # Without this "[]" stayed a 2-char string, so len() of an empty list was 2.
    if s == "[]":
        return []
    if s == "{}":
        return {}
    try:
        return int(s)
    except ValueError:
        return s


def parse_block(t, i, indent):
    if i >= len(t):
        return None, i
    if t[i][1].startswith("- "):
        return parse_list(t, i, indent)
    return parse_map(t, i, indent)


def parse_list(t, i, indent):
    items = []
    while i < len(t) and t[i][0] == indent and t[i][1].startswith("- "):
        body = t[i][1][2:]
        if ":" in body and not body.startswith("{"):
            k, _, v = body.partition(":")
            node = {}
            if v.strip():
                node[k.strip()] = scalar(v.strip())
                i += 1
            else:
                child, i = parse_block(t, i + 1, t[i + 1][0]) if i + 1 < len(t) else (None, i + 1)
                node[k.strip()] = child
            # continuation lines of the same map item sit at indent+2
            while i < len(t) and t[i][0] == indent + 2 and not t[i][1].startswith("- "):
                k2, _, v2 = t[i][1].partition(":")
                k2 = k2.strip()
                if v2.strip():
                    node[k2] = scalar(v2.strip())
                    i += 1
                else:
                    child2, i = parse_block(t, i + 1, t[i + 1][0])
                    node[k2] = child2
            items.append(node)
        else:
            items.append(scalar(body))
            i += 1
    return items, i


def parse_map(t, i, indent):
    node = {}
    while i < len(t) and t[i][0] == indent and not t[i][1].startswith("- "):
        k, _, v = t[i][1].partition(":")
        k = k.strip()
        if v.strip():
            node[k] = scalar(v.strip())
            i += 1
        else:
            if i + 1 < len(t) and (t[i + 1][0] > indent
                                   or (t[i + 1][0] == indent and t[i + 1][1].startswith("- "))):
                child, i = parse_block(t, i + 1, t[i + 1][0])
                node[k] = child
            else:
                node[k] = None
                i += 1
    return node, i


def load_asset(path):
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        text = f.read()
    t = toks(text)
    node, _ = parse_map(t, 0, t[0][0] if t else 0)
    return node


# ---------- crypto decode ----------

def cint(n):
    if not isinstance(n, dict):
        return n
    k = n.get("cryptoKey")
    h = n.get("hiddenValue")
    if not isinstance(k, int) or not isinstance(h, int):
        return n
    v = h ^ k
    if v > 2 ** 31 - 1:
        v -= 2 ** 32
    return v


def cbool(n):
    """CryptoBool stores (value ? 18 : 32) ^ key in a byte pair.

    The client reads it as `(hiddenValue ^ cryptoKey) != 32`, so a plain
    truthiness test on the XOR result reports every field as true.
    """
    if not isinstance(n, dict):
        return bool(n)
    k = n.get("cryptoKey")
    h = n.get("hiddenValue")
    if not isinstance(k, int) or not isinstance(h, int):
        return bool(n)
    return ((h ^ k) & 0xFF) != 32


def cfloat(n):
    if not isinstance(n, dict):
        return n
    hv = n.get("hiddenValue")
    k = n.get("cryptoKey")
    if not isinstance(hv, dict) or not isinstance(k, int):
        return n
    b = hv["b1"] | (hv["b2"] << 8) | (hv["b3"] << 16) | (hv["b4"] << 24)
    v = (b ^ (k & 0xFFFFFFFF)) & 0xFFFFFFFF
    return struct.unpack("<f", struct.pack("<I", v))[0]


def cstr(n):
    if not isinstance(n, dict):
        return n
    key = bytes.fromhex(n.get("cryptoKey") or "")
    hv = bytes.fromhex(n.get("hiddenValue") or "")
    if not key:
        return ""
    raw = bytes(hv[i] ^ key[i % len(key)] for i in range(len(hv)))
    return raw.decode("utf-16-le", "replace").replace("\x00", "")


def decode_tree(node):
    if isinstance(node, list):
        return [decode_tree(x) for x in node]
    if isinstance(node, dict):
        if "cryptoKey" in node and "hiddenValue" in node:
            hv = node["hiddenValue"]
            if isinstance(hv, dict):
                return round(cfloat(node), 4)
            if isinstance(hv, str):
                return cstr(node)
            if "fakeValueChanged" in node:
                return cbool(node)
            return cint(node)
        return {k: decode_tree(v) for k, v in node.items()}
    return node


# ---------- RC4 (Utils.XOR) ----------

def rc4(data, key):
    S = list(range(256))
    j = 0
    out = bytearray()
    for i in range(256):
        j = (j + S[i] + key[i % len(key)]) & 0xFF
        S[i], S[j] = S[j], S[i]
    i = j = 0
    for ch in data:
        i = (i + 1) & 0xFF
        j = (j + S[i]) & 0xFF
        S[i], S[j] = S[j], S[i]
        out.append(ch ^ S[(S[i] + S[j]) & 0xFF])
    return bytes(out)


def unxor_b64(text, key):
    import base64
    raw = rc4(base64.b64decode(text), key.encode("utf-8"))
    return raw.decode("utf-8", "replace")


# ---------- weapon row ----------
WEAPON_FIELDS = [
    ("ID", cint), ("Lock", cbool), ("CanFire", cbool), ("Secret", cbool),
    ("Type", None), ("Animation", None), ("Name", cstr),
    ("FaceDamage", cint), ("BodyDamage", cint), ("HandDamage", cint), ("LegDamage", cint),
    ("FireRate", cfloat), ("Accuracy", cfloat), ("FireAccuracy", cfloat),
    ("FireBullets", cint), ("ReloadTime", cfloat), ("Ammo", cint), ("MaxAmmo", cint),
    ("Distance", cfloat), ("Mass", cfloat),
    ("Scope", cbool), ("ScopeSize", cint), ("ScopeSensitivity", cfloat),
    ("ScopeRecoil", cfloat), ("ScopeAccuracy", cfloat),
    ("Scope2", cbool), ("Scope2Size", cint), ("Scope2Sensitivity", cfloat),
]


def weapon_row(w):
    row = {}
    for name, fn in WEAPON_FIELDS:
        v = w.get(name)
        row[name] = fn(v) if fn else v
    return row


def main():
    client = sys.argv[1]
    out = sys.argv[2]
    os.makedirs(out, exist_ok=True)
    gs_path = os.path.join(client, "Assets/Resources/others/GameSettings.asset")
    gs_raw = load_asset(gs_path)
    gs = decode_tree(gs_raw)

    keys = gs.get("Keys") or []
    result = {"keys": keys}

    weapons = gs.get("Weapons") or []
    result["weapons"] = weapons
    result["weapons_store"] = gs.get("WeaponsStore") or []
    result["skins_head"] = gs.get("PlayerStoreHead") or []
    result["skins_body"] = gs.get("PlayerStoreBody") or []
    result["skins_legs"] = gs.get("PlayerStoreLegs") or []
    result["stickers"] = gs.get("Stickers") or []
    result["cases"] = gs.get("WeaponsCaseSize")
    result["ambients"] = gs.get("Ambients") or []

    with open(os.path.join(out, "gamesettings.json"), "w", encoding="utf-8") as f:
        json.dump(result, f, ensure_ascii=False, indent=1)

    # scene/mode map
    sm_path = os.path.join(client, "Assets/Resources/others/SceneManager.txt")
    scene_json = None
    try:
        with open(sm_path, "r", encoding="utf-8") as f:
            scene_json = unxor_b64(f.read().strip(), keys[0])
        with open(os.path.join(out, "scenes.json"), "w", encoding="utf-8") as f:
            f.write(scene_json)
    except Exception as e:  # noqa
        scene_json = "ERROR %s" % e

    # runtime constants
    nv_path = os.path.join(client, "Assets/Resources/others/nValue.txt")
    nv_json = None
    try:
        with open(nv_path, "r", encoding="utf-8") as f:
            nv_json = unxor_b64(f.read().strip(), keys[0])
        with open(os.path.join(out, "nvalue.json"), "w", encoding="utf-8") as f:
            f.write(nv_json)
    except Exception as e:  # noqa
        nv_json = "ERROR %s" % e

    print("weapons:", len(weapons))
    print("store rows:", len(result["weapons_store"]))
    print("skins:", len(result["skins_head"]), len(result["skins_body"]), len(result["skins_legs"]))
    print("stickers:", len(result["stickers"]))
    print("scenes json bytes:", len(scene_json))
    print("nvalue json bytes:", len(nv_json))


if __name__ == "__main__":
    main()
