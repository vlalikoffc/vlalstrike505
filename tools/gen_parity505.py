#!/usr/bin/env python3
"""Generate the server-side parity tables for the Block Strike 5.0.5 port (phase F1).

Everything that is client data is decoded from the shipped files, never typed by
hand:

  client/Assets/Resources/others/GameSettings.asset  -> weapons, weapon skins,
      stickers, player skins (Head/Body/Legs), shop tiers
  client/Assets/Resources/others/SceneManager.txt    -> maps per game mode
  client/Assets/Levels/Menu.unity                    -> skin/sticker cases

Only the game-mode *rules* (score limit, kill/headshot XP and money) are code
constants in the client, not asset data, so they are listed in MODES below with
the client file and line they come from; the generator writes them out as data.

Usage (from the repo root):
  python3 tools/decode505.py client build/decoded
  python3 tools/gen_parity505.py --decoded build/decoded \
      --out-server server --out-dump server.tests/parity/client-505.json

The decoder is imported when --decoded is omitted: the asset is read directly.
"""
import argparse
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import decode505  # noqa: E402

CLASS = {1: "Knife", 2: "Pistol", 3: "Rifle"}
CURRENCY = {0: "Money", 1: "Gold"}

# id, client enum name, family, score limit (client UI), kill xp/money,
# headshot xp/money, note, citation.
# 0 means "this mode has no fixed number, see the note".
MODES = [
    (0, "TeamDeathmatch", "Team", 100, 5, 3, 10, 7,
     "team score +1 per kill, first team to MaxScore", "TDMMode.cs:6,96-103"),
    (1, "Classic", "Team", 20, 6, 5, 12, 10,
     "team deathmatch with the 5.0.5 round timer", "ClassicMode.cs:24,164-173"),
    (2, "KnifeMode", "FreeForAll", 80, 3, 3, 6, 6,
     "only knives, first to MaxScore", "KnifeMode.cs:31,97-106"),
    (3, "AWPMode", "FreeForAll", 80, 5, 3, 10, 9,
     "only the AWP, first to MaxScore", "AWPMode.cs:31,100-107"),
    (4, "GunGame", "FreeForAll", 100, 5, 3, 10, 6,
     "every kill upgrades the weapon, first to MaxScore", "GunGame.cs:6,181-188"),
    (5, "DeathRun", "MiniGame", 20, 6, 5, 12, 10,
     "runners reach the end, hunters kill them", "DeathRun.cs:29,220-229"),
    (6, "Hunter", "Team", 20, 6, 5, 12, 10,
     "one hunter against the survivors", "HunterMode.cs:29,235-242"),
    (7, "ZombieSurvival", "Team", 20, 0, 0, 0, 0,
     "team dependent: Red (zombies) 5/4 per kill and 10/5 per headshot, "
     "the other team 5/8 and 15/10", "ZombieMode.cs:41,328-346"),
    (8, "RandomMode", "FreeForAll", 100, 5, 3, 10, 7,
     "the master client picks one of the other modes", "RandomMode.cs:6,125-132"),
    (9, "Deathmatch", "FreeForAll", 50, 5, 3, 10, 6,
     "free for all, first to MaxScore", "Deathmatch.cs:6,89-96"),
    (10, "BunnyHop", "MiniGame", 0, 0, 0, 0, 0,
     "no kills; finishing a map gives xp and +1 to the score", "BunnyHop.cs:28,127"),
    (11, "HungerGames", "FreeForAll", 20, 6, 5, 12, 10,
     "last player standing", "HungerGames.cs:30,176-183"),
    (12, "Only", "FreeForAll", 100, 3, 3, 6, 6,
     "one weapon for the whole room (room property o = weapon id)",
     "OnlyMode.cs:28,42,109-116"),
    (14, "Juggernaut", "Team", 20, 6, 5, 12, 10,
     "one juggernaut against everybody", "JuggernautMode.cs:29,248-255"),
    (15, "Surf", "MiniGame", 0, 0, 0, 0, 0,
     "no kills; finishing a surf map gives xp and +1 to the score", "SurfMode.cs:136"),
    (16, "Bomb", "Objective", 20, 6, 5, 12, 10,
     "plant/defuse, round ends when BlueScore + RedScore = MaxScore / 2",
     "BombMode.cs:26,231-238,248"),
    (17, "BuildBattle", "Sandbox", 20, 0, 0, 0, 0,
     "building round, the client has no kill rewards", "BuildBattleMode.cs:29"),
    (18, "MiniGames", "MiniGame", 0, 0, 0, 0, 0,
     "50Traps/Spleef/Push/Football/BlockParty/Hot Knife: xp = 10 + 2 * players, "
     "money = 4 + players - 1 (Hot Knife: xp = players)",
     "PushMode.cs:176-177, FootballMode.cs:190-191, SpleefMode.cs:157-158, "
     "BlockPartyMode.cs:173-174, HotKnifeMode.cs:235"),
    (19, "Bomb2", "Objective", 20, 6, 5, 12, 10,
     "bomb with the second ruleset, same score rule as Bomb",
     "BombMode2.cs:26,265-272,290"),
    (20, "Meeting", "Social", 0, 0, 0, 0, 0,
     "social map, no score and no kill rewards", "MeetingMode.cs:21,48"),
]

MODE_FAMILY_ENUM = {
    "Team": "Team",
    "FreeForAll": "FreeForAll",
    "Objective": "Objective",
    "MiniGame": "MiniGame",
    "Sandbox": "Sandbox",
    "Social": "Social",
}

SCORE_LIMIT_CITE = {
    0: "TDMMode.cs:6 (MaxScore 100)",
    1: "ClassicMode.cs:24 (UI limit 20)",
    2: "KnifeMode.cs:31 (nValue.int80)",
    3: "AWPMode.cs:31 (nValue.int80)",
    4: "GunGame.cs:6 (MaxScore 100)",
    5: "DeathRun.cs:29 (nValue.int20)",
    6: "HunterMode.cs:29 (nValue.int20)",
    7: "ZombieMode.cs:41 (nValue.int20)",
    8: "RandomMode.cs:6 (MaxScore 100)",
    9: "Deathmatch.cs:6 (MaxScore 50)",
    10: "BunnyHop.cs:28 (score display 0, FinishMap adds +1)",
    11: "HungerGames.cs:30 (nValue.int20)",
    12: "OnlyMode.cs:28,42 (nValue.int100)",
    14: "JuggernautMode.cs:29 (nValue.int20)",
    15: "SurfMode.cs:32 (score display 0, FinishMap adds +1)",
    16: "BombMode.cs:26 (UI limit 20, round ends at MaxScore/2)",
    17: "BuildBattleMode.cs:29 (MaxScore 20)",
    18: "MiniGames sub-modes: PushMode.cs:28, FootballMode.cs:14, SpleefMode.cs:23",
    19: "BombMode2.cs:26 (UI limit 20, round ends at MaxScore/2)",
    20: "MeetingMode.cs:21 (score hidden)",
}

HEADER = """// <auto-generated>
// Generated by tools/gen_parity505.py from the Block Strike 5.0.5 client files.
// Do not edit by hand: change the client file or the generator and re-run
//   python3 tools/gen_parity505.py --out-server server \\
//       --out-dump server.tests/parity/client-505.json
// Source: %s
// </auto-generated>
"""


def lst(v):
    return v if isinstance(v, list) else []


def text(value):
    """Client text that the YAML reader may have turned into a number.

    Names like the skin "1337" are plain scalars in the asset, and the decoder
    keeps them as ints; the client shows a string, so the table must too.
    """
    return value if isinstance(value, str) else str(value)


def cs(value):
    return text(value).replace("\\", "\\\\").replace('"', '\\"')


def cf(value):
    """C# float literal with an f suffix, no exponent."""
    text = "%.6f" % float(value)
    text = text.rstrip("0")
    if text.endswith("."):
        text += "0"
    return text + "f"


def load_asset_tree(client):
    path = os.path.join(client, "Assets/Resources/others/GameSettings.asset")
    return decode505.decode_tree(decode505.load_asset(path))


def load_scenes(client, keys):
    path = os.path.join(client, "Assets/Resources/others/SceneManager.txt")
    with open(path, "r", encoding="utf-8") as handle:
        return json.loads(decode505.unxor_b64(handle.read().strip(), keys[0]))


def cdec(block):
    key = block.get("cryptoKey")
    hidden = block.get("hiddenValue")
    if key is None or hidden is None:
        return None
    value = (key ^ hidden) & 0xFFFFFFFF
    return value - 2**32 if value > 2**31 - 1 else value


def load_cases(client):
    """SkinCases / StickerCases out of Levels/Menu.unity (CryptoInt/CryptoBool)."""
    path = os.path.join(client, "Assets/Levels/Menu.unity")
    lines = open(path, encoding="utf-8", errors="replace").read().split("\n")
    start = next(i for i, line in enumerate(lines) if line.strip() == "SkinCases:")
    cases = {"skin": [], "sticker": []}
    pending, current, kind = None, None, "skin"
    for line in lines[start:start + 4000]:
        if line.strip() == "StickerCases:":
            kind, current = "sticker", None
            continue
        match = re.match(r"^  - Name: (.+)$", line)
        if match:
            current = {"name": match.group(1).strip(), "v": {}}
            cases[kind].append(current)
            pending = None
            continue
        if current is None:
            continue
        match = re.match(r"^    (\w+):$", line)
        if match:
            pending = match.group(1)
            current["v"].setdefault(pending, {})
            continue
        match = re.match(r"^      (cryptoKey|hiddenValue): (-?\d+)$", line)
        if match and pending:
            current["v"][pending][match.group(1)] = int(match.group(2))
    return cases


def weapon_rows(gs):
    weapons = gs["weapons"]
    store = gs["weapons_store"]
    rows = []
    for weapon in weapons:
        wid = weapon["ID"]
        shop = store[wid - 1] if wid - 1 < len(store) else {}
        tiers = []
        for upgrade in lst(shop.get("Upgrades")):
            tiers.append({
                "mag": upgrade["Ammo"],
                "reserve": upgrade["MaxAmmo"],
                "interval": upgrade["FireRate"],
                "accuracy": upgrade["Accuracy"],
                "fireAccuracy": upgrade["FireAccuracy"],
                "mass": upgrade["Mass"],
                "face": upgrade["FaceDamage"],
                "body": upgrade["BodyDamage"],
                "hand": upgrade["HandDamage"],
                "leg": upgrade["LegDamage"],
            })
        rows.append({
            "id": wid,
            "name": text(weapon["Name"]),
            "class": CLASS[weapon["Type"]],
            "mag": weapon["Ammo"],
            "reserve": weapon["MaxAmmo"],
            "reload": weapon["ReloadTime"],
            "interval": weapon["FireRate"],
            "distance": weapon["Distance"],
            "face": weapon["FaceDamage"],
            "body": weapon["BodyDamage"],
            "hand": weapon["HandDamage"],
            "leg": weapon["LegDamage"],
            "accuracy": weapon["Accuracy"],
            "fireAccuracy": weapon["FireAccuracy"],
            "bullets": weapon["FireBullets"],
            "mass": weapon["Mass"],
            "scope": weapon["Scope"],
            "scopeSize": weapon["ScopeSize"],
            "scopeSensitivity": weapon["ScopeSensitivity"],
            "scopeRecoil": weapon["ScopeRecoil"],
            "scopeAccuracy": weapon["ScopeAccuracy"],
            "scope2": weapon.get("Scope2", False),
            "scope2Size": weapon.get("Scope2Size", 0),
            "scope2Sensitivity": weapon.get("Scope2Sensitivity", 0.0),
            "tiers": tiers,
            "shopPrice": int(shop.get("Price") or 0),
            "shopCurrency": CURRENCY.get(shop.get("Currency", 0), "?"),
        })
    return rows


def skin_rows(gs):
    store = gs["weapons_store"]
    rows = []
    for wid, shop in enumerate(store, 1):
        for skin in lst(shop.get("Skins")):
            rows.append({
                "weaponId": wid,
                "skinId": skin["ID"],
                "name": text(skin["Name"]),
                "quality": skin["Quality"],
                "price": int(skin["Price"]),
            })
    return rows


def player_skin_rows(gs):
    out = {}
    for key in ("skins_head", "skins_body", "skins_legs"):
        out[key] = [{
            "id": row["ID"],
            "price": int(row["Price"]),
            "currency": CURRENCY.get(row["Currency"], "?"),
        } for row in gs[key]]
    return out


def case_rows(cases):
    rows = []
    ordered = cases["skin"] + cases["sticker"]
    for index, case in enumerate(ordered, 1):
        kind = "Skin" if index <= len(cases["skin"]) else "Sticker"
        values = case["v"]
        chances = {
            "normal": cdec(values.get("Normal", {})),
            "basic": cdec(values.get("Base", {})),
            "professional": cdec(values.get("Professional", {})),
            "legendary": cdec(values.get("Legendary", {})),
            "fireStat": cdec(values.get("FireStat", {})),
            "secretWeapon": cdec(values.get("SecretWeapon", {})),
        }
        if any(value is None for value in chances.values()):
            raise SystemExit("case %s: a chance field did not decode" % case["name"])
        money = values.get("Money") or {}
        can_give_money = ((money.get("cryptoKey", 0) ^ money.get("hiddenValue", 0)) & 0xFF) != 32
        rows.append({
            "index": index,
            "kind": kind,
            "name": case["name"],
            "price": cdec(values.get("Price", {})),
            "canGiveMoney": can_give_money,
            "chances": chances,
        })
    return rows


def mode_rows(scenes):
    by_name = {entry["GameMode"]: entry["Scenes"] for entry in scenes}
    rows = []
    for (mid, name, family, limit, kill_xp, kill_money, hs_xp, hs_money,
         note, cite) in MODES:
        if name not in by_name:
            raise SystemExit("SceneManager has no map list for " + name)
        rows.append({
            "id": mid,
            "name": name,
            "family": family,
            "scoreLimit": limit,
            "killXp": kill_xp,
            "killMoney": kill_money,
            "headshotXp": hs_xp,
            "headshotMoney": hs_money,
            "note": note,
            "source": cite,
            "scoreSource": SCORE_LIMIT_CITE[mid],
            "maps": list(by_name[name]),
        })
    if set(by_name) - {row["name"] for row in rows}:
        raise SystemExit("SceneManager lists a mode the table does not know: " +
                         ", ".join(sorted(set(by_name) - {row["name"] for row in rows})))
    return rows


def emit_weapons(path, rows, source):
    out = [HEADER % source]
    out.append("""
#nullable enable

namespace VlalStrike.Server;

public enum WeaponClass : byte
{
    Knife = 1,
    Pistol = 2,
    Rifle = 3
}

/// <summary>One client shop tier (WeaponStoreData.Upgrades).</summary>
/// <remarks>
/// Data only: in 5.0.5 the client never reads Upgrades (PlayerWeapons.UpdateWeaponData
/// takes the base WeaponData), so combat must use the base row. Kept here so the
/// table stays a 1:1 copy of the asset and the shop can show prices later.
/// </remarks>
public readonly struct WeaponUpgrade
{
    public readonly int Mag;
    public readonly int Reserve;
    /// <summary>Seconds between shots (client FireRate).</summary>
    public readonly float Interval;
    public readonly float Accuracy;
    public readonly float FireAccuracy;
    public readonly float Mass;
    public readonly int DamageFace;
    public readonly int DamageBody;
    public readonly int DamageHand;
    public readonly int DamageLeg;

    public WeaponUpgrade(int mag, int reserve, float interval, float accuracy,
        float fireAccuracy, float mass, int face, int body, int hand, int leg)
    {
        Mag = mag; Reserve = reserve; Interval = interval;
        Accuracy = accuracy; FireAccuracy = fireAccuracy; Mass = mass;
        DamageFace = face; DamageBody = body; DamageHand = hand; DamageLeg = leg;
    }
}

/// <summary>One row of the client weapon table, decoded 1:1.</summary>
public readonly struct WeaponInfo
{
    public readonly int Id;
    public readonly string Name;
    public readonly WeaponClass Class;
    /// <summary>Magazine size (client Ammo). 0 for weapons without ammo.</summary>
    public readonly int Mag;
    /// <summary>Client MaxAmmo: spare rounds besides the magazine (-1 = none).</summary>
    public readonly int Reserve;
    public readonly float ReloadTime;
    /// <summary>Seconds between shots (client FireRate).</summary>
    public readonly float Interval;
    public readonly float Distance;
    public readonly int DamageFace;
    public readonly int DamageBody;
    public readonly int DamageHand;
    public readonly int DamageLeg;
    /// <summary>Client Accuracy: base crosshair state when the gun is drawn.</summary>
    public readonly float Accuracy;
    /// <summary>Client FireAccuracy: crosshair growth per shot.</summary>
    public readonly float FireAccuracy;
    /// <summary>Client FireBullets: pellets per trigger pull (shotguns).</summary>
    public readonly int Bullets;
    /// <summary>Client Mass: movement speed modifier.</summary>
    public readonly float Mass;
    public readonly bool Scope;
    public readonly int ScopeSize;
    public readonly float ScopeSensitivity;
    public readonly float ScopeRecoil;
    public readonly float ScopeAccuracy;
    /// <summary>Second scope stage (5.0.5 AUG only).</summary>
    public readonly bool Scope2;
    public readonly int Scope2Size;
    public readonly float Scope2Sensitivity;
    /// <summary>Client shop tiers. Empty for weapons serialized as "Upgrades: []".</summary>
    public readonly WeaponUpgrade[] Upgrades;

    /// <summary>True for firearms; knives never spend ammo.</summary>
    public bool UsesAmmo => Class != WeaponClass.Knife && Mag > 0;

    public int MaxLevel => Upgrades?.Length ?? 0;

    public bool HasUpgrades => MaxLevel > 0;

    public WeaponInfo(int id, string name, WeaponClass cls, int mag, int reserve,
        float reloadTime, float interval, float distance, int face, int body, int hand, int leg,
        float accuracy, float fireAccuracy, int bullets, float mass,
        bool scope, int scopeSize, float scopeSensitivity, float scopeRecoil, float scopeAccuracy,
        bool scope2, int scope2Size, float scope2Sensitivity,
        WeaponUpgrade[]? upgrades = null)
    {
        Id = id; Name = name; Class = cls; Mag = mag; Reserve = reserve;
        ReloadTime = reloadTime; Interval = interval; Distance = distance;
        DamageFace = face; DamageBody = body; DamageHand = hand; DamageLeg = leg;
        Accuracy = accuracy; FireAccuracy = fireAccuracy; Bullets = bullets; Mass = mass;
        Scope = scope; ScopeSize = scopeSize; ScopeSensitivity = scopeSensitivity;
        ScopeRecoil = scopeRecoil; ScopeAccuracy = scopeAccuracy;
        Scope2 = scope2; Scope2Size = scope2Size; Scope2Sensitivity = scope2Sensitivity;
        Upgrades = upgrades ?? System.Array.Empty<WeaponUpgrade>();
    }

    /// <summary>Same row with the client shop tiers attached (table builder).</summary>
    public WeaponInfo WithUpgrades(WeaponUpgrade[] upgrades) =>
        new(Id, Name, Class, Mag, Reserve, ReloadTime, Interval, Distance,
            DamageFace, DamageBody, DamageHand, DamageLeg, Accuracy, FireAccuracy,
            Bullets, Mass, Scope, ScopeSize, ScopeSensitivity, ScopeRecoil, ScopeAccuracy,
            Scope2, Scope2Size, Scope2Sensitivity, upgrades);

    /// <summary>One tier applied on top of this row (data inspection only).</summary>
    public WeaponInfo WithUpgrade(WeaponUpgrade u) =>
        new(Id, Name, Class, u.Mag, u.Reserve, ReloadTime, u.Interval, Distance,
            u.DamageFace, u.DamageBody, u.DamageHand, u.DamageLeg, u.Accuracy,
            u.FireAccuracy, Bullets, u.Mass, Scope, ScopeSize, ScopeSensitivity,
            ScopeRecoil, ScopeAccuracy, Scope2, Scope2Size, Scope2Sensitivity, Upgrades);

    /// <summary>A tier row for shop previews. Combat never calls this: the 5.0.5
    /// client always plays the base row, so Room uses the base struct.</summary>
    public WeaponInfo AtLevel(int level)
    {
        if (level <= 0 || MaxLevel == 0) return this;
        int index = level > MaxLevel ? MaxLevel - 1 : level - 1;
        return WithUpgrade(Upgrades[index]);
    }
}

public static class Weapons
{
    private static readonly WeaponUpgrade[][] Tiers =
    {""")
    for row in rows:
        tiers = row["tiers"]
        if not tiers:
            out.append('        System.Array.Empty<WeaponUpgrade>(),   // %d %s: client "Upgrades: []"'
                       % (row["id"], cs(row["name"])))
            continue
        out.append("        new WeaponUpgrade[]   // %d %s" % (row["id"], cs(row["name"])))
        out.append("        {")
        for tier in tiers:
            out.append("            new(%d, %d, %s, %s, %s, %s, %d, %d, %d, %d)," % (
                tier["mag"], tier["reserve"], cf(tier["interval"]), cf(tier["accuracy"]),
                cf(tier["fireAccuracy"]), cf(tier["mass"]), tier["face"], tier["body"],
                tier["hand"], tier["leg"]))
        out.append("        },")
    out.append("""    };

    /// <summary>%d weapons, ids 1..%d, exactly the client 5.0.5 table.</summary>
    public static readonly WeaponInfo[] All =
    {""" % (len(rows), len(rows)))
    for row in rows:
        out.append("        new(%d, \"%s\", WeaponClass.%s, %d, %d, %s, %s, %s, %d, %d, %d, %d, %s, %s, %d, %s, %s, %d, %s, %s, %s, %s, %d, %s)," % (
            row["id"], cs(row["name"]), row["class"], row["mag"], row["reserve"],
            cf(row["reload"]), cf(row["interval"]), cf(row["distance"]),
            row["face"], row["body"], row["hand"], row["leg"],
            cf(row["accuracy"]), cf(row["fireAccuracy"]), row["bullets"], cf(row["mass"]),
            "true" if row["scope"] else "false", row["scopeSize"],
            cf(row["scopeSensitivity"]), cf(row["scopeRecoil"]), cf(row["scopeAccuracy"]),
            "true" if row["scope2"] else "false", row["scope2Size"], cf(row["scope2Sensitivity"])))
    out.append("""    };

    private static readonly WeaponInfo[] ById;

    static Weapons()
    {
        for (int i = 0; i < All.Length; i++)
            All[i] = All[i].WithUpgrades(Tiers[i]);
        ById = BuildIndex();
    }

    private static WeaponInfo[] BuildIndex()
    {
        WeaponInfo[] index = new WeaponInfo[256];
        foreach (WeaponInfo w in All)
            if (w.Id > 0 && w.Id < index.Length) index[w.Id] = w;
        return index;
    }

    /// <summary>Base row for a weapon id: the numbers the 5.0.5 client plays with.</summary>
    public static bool TryGet(int weaponId, out WeaponInfo info)
    {
        if (weaponId > 0 && weaponId < ById.Length && ById[weaponId].Id == weaponId)
        {
            info = ById[weaponId];
            return true;
        }
        info = default;
        return false;
    }

    /// <summary>Base row (or a shop tier for previews); combat never passes level.</summary>
    public static bool TryGet(int weaponId, int level, out WeaponInfo info)
    {
        if (!TryGet(weaponId, out info)) return false;
        info = info.AtLevel(level);
        return true;
    }

    public static WeaponInfo For(int weaponId, int level)
    {
        if (!TryGet(weaponId, out WeaponInfo info))
            throw new System.ArgumentOutOfRangeException(nameof(weaponId), weaponId,
                "weapon id is not in the client table");
        return info.AtLevel(level);
    }

    /// <summary>True when the id exists and belongs to the given slot's class.</summary>
    public static bool FitsSlot(int weaponId, int slot, out WeaponInfo info)
    {
        if (!TryGet(weaponId, out info)) return false;
        WeaponClass expected = slot switch
        {
            0 => WeaponClass.Knife,
            1 => WeaponClass.Pistol,
            2 => WeaponClass.Rifle,
            _ => (WeaponClass)0
        };
        return expected != 0 && info.Class == expected;
    }
}
""")
    open(path, "w", encoding="utf-8").write("\n".join(out))
    return len(rows)


def emit_skins(path, rows, source):
    out = [HEADER % source]
    out.append("""
#nullable enable

namespace VlalStrike.Server;

/// <summary>Price currency of a shop entry (client Currency field).</summary>
public enum PriceCurrency : byte
{
    Money = 0,
    Gold = 1
}

/// <summary>SkinQuality from the client (WeaponSkinData.Quality / StickerData.Quality).</summary>
public enum SkinQuality : byte
{
    Default = 0,
    Normal = 1,
    Basic = 2,
    Professional = 3,
    Legendary = 4
}

/// <summary>One weapon skin. Skin ids are per weapon: (weaponId, skinId) is the key.</summary>
public readonly record struct WeaponSkin(int Id, string Name, SkinQuality Quality, int Price);

/// <summary>Weapon skin catalogue: %d skins, the client shop list as is.</summary>
public static class WeaponSkins
{
    public const int Total = %d;

    private static readonly WeaponSkin[][] Table =
    {""" % (len(rows), len(rows)))
    by_weapon = {}
    for row in rows:
        by_weapon.setdefault(row["weaponId"], []).append(row)
    weapons_with_skins = 0
    for weapon_id in range(1, max(by_weapon) + 1):
        skins = by_weapon.get(weapon_id, [])
        if skins:
            weapons_with_skins += 1
        if not skins:
            out.append("        System.Array.Empty<WeaponSkin>(),   // weapon %d" % weapon_id)
            continue
        out.append("        new WeaponSkin[]   // weapon %d, %d skins" % (weapon_id, len(skins)))
        out.append("        {")
        for skin in skins:
            out.append("            new(%d, \"%s\", SkinQuality.%s, %d)," % (
                skin["skinId"], cs(skin["name"]),
                ["Default", "Normal", "Basic", "Professional", "Legendary"][min(skin["quality"], 4)],
                skin["price"]))
        out.append("        },")
    out.append("""    };

    /// <summary>Skins of one weapon; empty for an unknown id.</summary>
    public static System.Collections.Generic.IReadOnlyList<WeaponSkin> For(int weaponId) =>
        weaponId >= 1 && weaponId <= Table.Length
            ? Table[weaponId - 1]
            : System.Array.Empty<WeaponSkin>();

    /// <summary>True when the skin exists in that weapon's own skin space.</summary>
    public static bool TryGet(int weaponId, int skinId, out WeaponSkin skin)
    {
        foreach (WeaponSkin candidate in For(weaponId))
        {
            if (candidate.Id != skinId) continue;
            skin = candidate;
            return true;
        }
        skin = default;
        return false;
    }
}
""")
    open(path, "w", encoding="utf-8").write("\n".join(out))
    return len(rows)


def emit_stickers(path, rows, source):
    out = [HEADER % source]
    out.append("""
#nullable enable

namespace VlalStrike.Server;

/// <summary>One sticker (GameSettings.Stickers). Quality is the client 0/1/2.</summary>
public readonly record struct StickerInfo(int Id, string Name, int Quality);

/// <summary>Sticker catalogue: %d stickers, ids 0..%d.</summary>
public static class Stickers
{
    public const int Total = %d;

    public static readonly StickerInfo[] All =
    {""" % (len(rows), len(rows) - 1, len(rows)))
    for row in rows:
        out.append("        new(%d, \"%s\", %d),   // quality %d" % (
            row["id"], cs(row["name"]), row["quality"], row["quality"]))
    out.append("""    };

    public static bool TryGet(int id, out StickerInfo sticker)
    {
        if (id >= 0 && id < All.Length && All[id].Id == id)
        {
            sticker = All[id];
            return true;
        }
        sticker = default;
        return false;
    }
}
""")
    open(path, "w", encoding="utf-8").write("\n".join(out))
    return len(rows)


def emit_cases(path, rows, source):
    out = [HEADER % source]
    out.append("""
#nullable enable

namespace VlalStrike.Server;

public enum CaseKind : byte
{
    Skin = 0,
    Sticker = 1
}

/// <summary>Drop chances in percent (client case fields; they sum to 100).</summary>
public readonly record struct CaseChances(
    int Normal, int Basic, int Professional, int Legendary, int FireStat, int SecretWeapon)
{
    public int Sum => Normal + Basic + Professional + Legendary + FireStat + SecretWeapon;
}

/// <summary>
/// One case. The protocol identifies a case by its position in the client array
/// plus one (AccountManager.OpenSkinCase(GetCaseIndex(name) + 1, ...)), so Index
/// is 1..5 for skin cases and 1..3 for sticker cases.
/// </summary>
public readonly record struct CaseInfo(
    int Index, CaseKind Kind, string Name, int Price, CaseChances Chances, bool CanGiveMoney);

/// <summary>Case catalogue: 5 skin cases + 3 sticker cases, prices in Gold.</summary>
public static class Cases
{
    public static readonly CaseInfo[] All =
    {""")
    for row in rows:
        ch = row["chances"]
        out.append('        new(%d, CaseKind.%s, "%s", %d, new CaseChances(%d, %d, %d, %d, %d, %d), %s),   // %s' % (
            row["index"], row["kind"], cs(row["name"]), row["price"] or 0,
            ch["normal"] or 0, ch["basic"] or 0, ch["professional"] or 0,
            ch["legendary"] or 0, ch["fireStat"] or 0, ch["secretWeapon"] or 0,
            "true" if row["canGiveMoney"] else "false", row["kind"]))
    out.append("""    };

    /// <summary>Case by its protocol index; kind picks the skin or sticker list.</summary>
    public static bool TryGet(CaseKind kind, int index, out CaseInfo info)
    {
        foreach (CaseInfo candidate in All)
        {
            if (candidate.Kind != kind || candidate.Index != index) continue;
            info = candidate;
            return true;
        }
        info = default;
        return false;
    }
}
""")
    open(path, "w", encoding="utf-8").write("\n".join(out))
    return len(rows)


def emit_player_skins(path, rows, source):
    head = rows["skins_head"]
    body = rows["skins_body"]
    legs = rows["skins_legs"]
    out = [HEADER % source]
    out.append("""
#nullable enable

namespace VlalStrike.Server;

public enum PlayerSkinSlot : byte
{
    Head = 0,
    Body = 1,
    Legs = 2
}

/// <summary>One character skin option of a slot (PlayerStoreHead/Body/Legs).</summary>
public readonly record struct PlayerSkinOption(int Id, int Price, PriceCurrency Currency);

/// <summary>
/// Character skins: three independent slots (Head/Body/Legs), 9 options each.
/// 99 is the zombie look, not a purchasable item.
/// </summary>
public static class PlayerSkins
{
    public const byte ZombieSkinId = 99;
    public const int OptionsPerSlot = %d;

    private static readonly PlayerSkinOption[][] Table =
    {""" % max(len(head), len(body), len(legs)))
    for name, rows_in_slot in (("Head", head), ("Body", body), ("Legs", legs)):
        out.append("        new PlayerSkinOption[]   // %s, %d options" % (name, len(rows_in_slot)))
        out.append("        {")
        for row in rows_in_slot:
            out.append('            new(%d, %d, PriceCurrency.%s),' % (
                row["id"], row["price"], row["currency"]))
        out.append("        },")
    out.append("""    };

    public static System.Collections.Generic.IReadOnlyList<PlayerSkinOption> For(PlayerSkinSlot slot) =>
        Table[(int)slot];

    public static bool TryGet(PlayerSkinSlot slot, int id, out PlayerSkinOption option)
    {
        foreach (PlayerSkinOption candidate in For(slot))
        {
            if (candidate.Id != id) continue;
            option = candidate;
            return true;
        }
        option = default;
        return false;
    }
}
""")
    open(path, "w", encoding="utf-8").write("\n".join(out))
    return len(head) + len(body) + len(legs)


def emit_modes(path, rows, source):
    out = [HEADER % source]
    out.append("""
#nullable enable

namespace VlalStrike.Server;

/// <summary>
/// Game mode ids of the 5.0.5 client (GameMode.cs). Not the 3.7.0 numbering:
/// only 0..11 match, Only/Juggernaut/Surf moved to 12/14/15 and 13 is a hole
/// (the removed Murder mode). BuildBattle (17) and Meeting (20) exist but are
/// not in the client UI list, the owner asked to implement them anyway (B-09).
/// </summary>
public enum GameMode : byte
{
    TeamDeathmatch = 0,
    Classic = 1,
    KnifeMode = 2,
    AWPMode = 3,
    GunGame = 4,
    DeathRun = 5,
    Hunter = 6,
    ZombieSurvival = 7,
    RandomMode = 8,
    Deathmatch = 9,
    BunnyHop = 10,
    HungerGames = 11,
    Only = 12,
    // 13 is the hole left by the removed Murder mode: never accept it.
    Juggernaut = 14,
    Surf = 15,
    Bomb = 16,
    BuildBattle = 17,
    MiniGames = 18,
    Bomb2 = 19,
    Meeting = 20
}
""")
    out.append("""
public enum GameModeFamily : byte
{
    Team = 0,
    FreeForAll = 1,
    Objective = 2,
    MiniGame = 3,
    Sandbox = 4,
    Social = 5
}

/// <summary>
/// Round rewards the client pays out itself (PlayerRoundManager). 0 means the
/// mode has no fixed number, the Note says what it does instead.
/// </summary>
public readonly record struct GameModeScoring(
    int KillXp, int KillMoney, int HeadshotXp, int HeadshotMoney, string Note);

/// <summary>One row of the 5.0.5 mode table: id, maps and scoring rules.</summary>
public readonly record struct GameModeInfo(
    byte Id, GameMode Mode, string Name, GameModeFamily Family, int ScoreLimit,
    string[] Maps, GameModeScoring Scoring);

/// <summary>20 playable modes of the 5.0.5 client, id 0..12 and 14..20.</summary>
public static class GameModes
{
    /// <summary>The removed Murder slot: a room must refuse it.</summary>
    public const byte RejectedId = 13;

    public static readonly GameModeInfo[] All =
    {""")
    all_maps = []
    for row in rows:
        for name in row["maps"]:
            if name not in all_maps:
                all_maps.append(name)
        out.append('        new(%d, GameMode.%s, "%s", GameModeFamily.%s, %d, new[]' % (
            row["id"], row["name"], row["name"], MODE_FAMILY_ENUM[row["family"]], row["scoreLimit"]))
        if row["maps"]:
            out.append("        {")
            inner = ", ".join('"%s"' % cs(name) for name in row["maps"])
            out.append("            " + inner)
            out.append("        }, new GameModeScoring(%d, %d, %d, %d, \"%s\"))," % (
                row["killXp"], row["killMoney"], row["headshotXp"], row["headshotMoney"],
                cs(row["note"])))
        else:
            out.append("        { }, new GameModeScoring(%d, %d, %d, %d, \"%s\"))," % (
                row["killXp"], row["killMoney"], row["headshotXp"], row["headshotMoney"],
                cs(row["note"])))
    out.append("""    };

    /// <summary>Every map name the client lists, 66 unique scenes.</summary>
    public static readonly string[] Maps =
    {""")
    chunks = []
    for name in all_maps:
        chunks.append('"%s"' % cs(name))
    line = "        "
    for chunk in chunks:
        if len(line) + len(chunk) + 2 > 100:
            out.append(line.rstrip())
            line = "        "
        line += chunk + ", "
    out.append(line.rstrip().rstrip(","))
    out.append("""    };

    private static readonly GameModeInfo?[] ById;

    static GameModes()
    {
        ById = new GameModeInfo?[256];
        foreach (GameModeInfo mode in All)
            ById[mode.Id] = mode;
    }

    /// <summary>Mode row, false for the hole 13 and for anything unknown.</summary>
    public static bool TryGet(byte id, out GameModeInfo info)
    {
        if (id != RejectedId && id < ById.Length && ById[id].HasValue)
        {
            info = ById[id]!.Value;
            return true;
        }
        info = default;
        return false;
    }

    public static bool IsPlayable(byte id) => TryGet(id, out _);

    /// <summary>Scene list of a mode, empty for an unknown id.</summary>
    public static string[] MapsOf(byte id) => TryGet(id, out GameModeInfo info) ? info.Maps : System.Array.Empty<string>();
}
""")
    open(path, "w", encoding="utf-8").write("\n".join(out))
    return len(rows), len(all_maps)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--client", default="client")
    parser.add_argument("--decoded", default="")
    parser.add_argument("--out-server", default="server")
    parser.add_argument("--out-dump", default="server.tests/parity/client-505.json")
    args = parser.parse_args()

    if args.decoded:
        gs = json.load(open(os.path.join(args.decoded, "gamesettings.json"), encoding="utf-8"))
        scenes = json.load(open(os.path.join(args.decoded, "scenes.json"), encoding="utf-8"))
    else:
        gs = load_asset_tree(args.client)
        scenes = load_scenes(args.client, gs.get("Keys") or [])

    weapons = weapon_rows(gs)
    skins = skin_rows(gs)
    player_skins = player_skin_rows(gs)
    stickers = [{"id": s["ID"], "name": text(s["Name"]), "quality": s["Quality"]}
                for s in gs["stickers"]]
    cases = case_rows(load_cases(args.client))
    modes = mode_rows(scenes)

    source = ("client/Assets/Resources/others/GameSettings.asset, "
              "client/Assets/Resources/others/SceneManager.txt, "
              "client/Assets/Levels/Menu.unity (Block Strike 5.0.5)")

    os.makedirs(args.out_server, exist_ok=True)
    os.makedirs(os.path.dirname(args.out_dump), exist_ok=True)

    count_weapons = emit_weapons(os.path.join(args.out_server, "Weapons.g.cs"), weapons, source)
    count_skins = emit_skins(os.path.join(args.out_server, "WeaponSkins.g.cs"), skins, source)
    count_stickers = emit_stickers(os.path.join(args.out_server, "Stickers.g.cs"), stickers, source)
    count_cases = emit_cases(os.path.join(args.out_server, "Cases.g.cs"), cases, source)
    count_player_skins = emit_player_skins(os.path.join(args.out_server, "PlayerSkins.g.cs"),
                                           player_skins, source)
    count_modes, count_maps = emit_modes(os.path.join(args.out_server, "GameModes.cs"), modes, source)

    dump = {
        "clientVersion": "5.0.5",
        "generator": "tools/gen_parity505.py",
        "source": source,
        # Combat stats travel with the dump so server.tests can prove, per id,
        # that the server table equals the asset (F5.4 B-3). The dump is still
        # generated from GameSettings.asset, never typed by hand.
        "weapons": [{"id": w["id"], "name": w["name"], "class": w["class"],
                     "mag": w["mag"], "reserve": w["reserve"], "reload": w["reload"],
                     "interval": w["interval"], "distance": w["distance"],
                     "face": w["face"], "body": w["body"], "hand": w["hand"],
                     "leg": w["leg"], "accuracy": w["accuracy"],
                     "fireAccuracy": w["fireAccuracy"], "bullets": w["bullets"],
                     "mass": w["mass"], "scope": w["scope"],
                     "scopeSize": w["scopeSize"], "scopeSensitivity": w["scopeSensitivity"],
                     "scopeRecoil": w["scopeRecoil"], "scopeAccuracy": w["scopeAccuracy"]}
                    for w in weapons],
        "skins": [{"weaponId": s["weaponId"], "skinId": s["skinId"], "name": s["name"],
                   "quality": s["quality"], "price": s["price"]} for s in skins],
        "playerSkins": {
            "head": player_skins["skins_head"],
            "body": player_skins["skins_body"],
            "legs": player_skins["skins_legs"],
            "zombieId": 99,
        },
        "stickers": stickers,
        "cases": cases,
        "modes": modes,
    }
    unique_maps = sorted({name for mode in modes for name in mode["maps"]})
    dump["maps"] = unique_maps

    with open(args.out_dump, "w", encoding="utf-8") as handle:
        json.dump(dump, handle, ensure_ascii=False, indent=1)
        handle.write("\n")

    print("weapons:", count_weapons)
    print("skins:", count_skins)
    print("player skins:", count_player_skins)
    print("stickers:", count_stickers)
    print("cases:", count_cases)
    print("modes:", count_modes, "maps:", count_maps, "unique:", len(unique_maps))


if __name__ == "__main__":
    main()
