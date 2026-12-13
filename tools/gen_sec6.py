#!/usr/bin/env python3
# Генератор §6 отчёта 02-client-505 (инвентарь паритета). Читает декод клиента 5.0.5.
# Запуск: python3 gen_sec6.py <client_dir> <out_json_dir> <sec6.md>
import json
import re
import sys

client, decoded, outp = sys.argv[1], sys.argv[2], sys.argv[3]

gs = json.load(open(decoded + "/gamesettings.json"))
scenes = json.load(open(decoded + "/scenes.json"))

weapons = {w["ID"]: w for w in gs["weapons"]}
store = gs["weapons_store"]
CUR = {0: "Money", 1: "Gold"}
CLS = {1: "Knife", 2: "Pistol", 3: "Rifle"}


def lst(v):
    return v if isinstance(v, list) else []


# ---- кейсы из сцены Menu.unity (CryptoInt/CryptoBool) ----
lines = open(client + "/Assets/Levels/Menu.unity", encoding="utf-8", errors="replace").read().split("\n")
start = next(i for i, l in enumerate(lines) if l.strip() == "SkinCases:")
cases, pending, cur = {"skin": [], "sticker": []}, None, None
kind = "skin"
for l in lines[start:start + 3000]:
    if l.strip() == "StickerCases:":
        kind, cur = "sticker", None
        continue
    m = re.match(r"^  - Name: (.+)$", l)
    if m:
        cur = {"name": m.group(1).strip(), "v": {}}
        cases[kind].append(cur)
        pending = None
        continue
    if cur is None:
        continue
    m = re.match(r"^    (\w+):$", l)
    if m:
        pending = m.group(1)
        cur["v"].setdefault(pending, {})
        continue
    m = re.match(r"^      (cryptoKey|hiddenValue): (-?\d+)$", l)
    if m and pending:
        cur["v"][pending][m.group(1)] = int(m.group(2))


def dec(blk):
    k, h = blk.get("cryptoKey"), blk.get("hiddenValue")
    if k is None or h is None:
        return None
    v = (k ^ h) & 0xFFFFFFFF
    return v - 2**32 if v > 2**31 - 1 else v


out = []
A = out.append

A("")
A("## 6. Инвентарь паритета — полные списки ID")
A("")
A("Источник данных: `GameSettings.asset` (`Weapons`, `WeaponsStore`, `PlayerStoreHead/Body/Legs`,")
A("`Stickers`), `Resources/Others/SceneManager` (карты по режимам, XOR-json), `Levels/Menu.unity`")
A("(`SkinCases`/`StickerCases`), код `GameMode.cs` / `GameModeManager.cs` / `mCaseManager.cs`.")
A("Декодер — `tools/decode505.py` (+ `tools/gen_sec6.py` для этого раздела).")
A("")
A("**Правка декодера:** старый `data/gamesettings.json` врал по всем `CryptoBool` (`cbool` считал")
A("`bool(hidden^key)`, а не `== 18`), поэтому `Lock`/`CanFire`/`Secret`/`Scope` там все `true`.")
A("Исправленный дамп — `data/gamesettings.fixed.json`. Числа (CryptoInt/CryptoFloat) в старом дампе верные.")
A("")
A("### 6.1 Оружие — 46 записей, id = `WeaponData.ID`, 1..46")
A("")
A("| id | имя | класс | цена магазина | флаги |")
A("|---|---|---|---|---|")
for wid in sorted(weapons):
    w = weapons[wid]
    st = store[wid - 1] if wid - 1 < len(store) else {}
    price = int(st.get("Price") or 0) if isinstance(st, dict) else 0
    cur = CUR.get(st.get("Currency", 0)) if isinstance(st, dict) else "?"
    pr = "не продаётся (0)" if price == 0 else f"{price} {cur}"
    flags = []
    if w["Secret"]:
        flags.append("secret (только из кейсов)")
    if w["Lock"]:
        flags.append("locked")
    if not w["CanFire"]:
        flags.append("не стреляет")
    if w["Scope"]:
        flags.append(f"scope {w['ScopeSize']}")
    if w["Scope2"]:
        flags.append("scope2")
    A(f"| {wid} | {w['Name']} | {CLS.get(w['Type'], w['Type'])} | {pr} | {', '.join(flags) or '—'} |")
A("")
A("Категории: ножей (`Knife`=1) — 16, пистолетов (`Pistol`=2) — 8, винтовок (`Rifle`=3) — 22.")
A("`Animation` совпадает с `Type` у всех, кроме ножей с другой анимацией (используется `PlayerSkin`).")
A("")

# ---- 6.2 скины оружия ----
A("### 6.2 Скины оружия — 588 шт, id **в пространстве имён своего оружия** (0 = Standard)")
A("")
A("Цена скина (`WeaponSkinData.Price`) — в Gold, `Quality`: 0 Default, 1 Normal, 2 Basic,")
A("3 Professional, 4 Legendary. Скины без записи в магазине (`WeaponsStore[i].Skins`) не выдаются.")
A("Формат: `id Имя`.")
A("")
for wid in sorted(weapons):
    st = store[wid - 1] if wid - 1 < len(store) else {}
    sk = lst(st.get("Skins", [])) if isinstance(st, dict) else []
    if not sk:
        A(f"**{wid} {weapons[wid]['Name']}** — 0 скинов (в магазине `Skins: []`)")
        continue
    body = ", ".join(f"{s['ID']} {s['Name']}" for s in sk)
    A(f"**{wid} {weapons[wid]['Name']}** ({len(sk)}): {body}")
A("")

# ---- 6.3 скины персонажа ----
A("### 6.3 Скины персонажа — 9 вариантов на слот (0..8), 3 слота: Head / Body / Legs")
A("")
for name, key in (("Head", "skins_head"), ("Body", "skins_body"), ("Legs", "skins_legs")):
    rows = gs[key]
    txt = ", ".join(f"{r['ID']}={('free' if r['Price'] == 0 else str(r['Price']) + ' ' + CUR.get(r['Currency'], '?'))}" for r in rows)
    A(f"- **{name}**: {txt}")
A("")
A("Скина «целиком» нет: игрок собирает образ из трёх int (Head/Body/Legs), хранится в")
A("`AccountData.PlayerSkin.Select[0..2]`. `99` — служебный вид зомби, в сеть не уходит.")
A("")

# ---- 6.4 карты ----
A("### 6.4 Карты — 66 уникальных имён, id = **имя сцены (строка)**, числа нет")
A("")
A("Список по режимам (`Resources/Others/SceneManager`, XOR-json; `LevelManager.LoadFile` :9-27):")
A("")
for e in scenes:
    A(f"- **{e['GameMode']}** ({len(e['Scenes'])}): " + ", ".join(e["Scenes"]))
A("")
union = sorted({s for e in scenes for s in e["Scenes"]})
A(f"Объединение — {len(union)} имён:")
A("")
A(", ".join(union))
A("")

# ---- 6.5 режимы ----
A("### 6.5 Режимы — enum `GameMode`, 20 значений, играбельных 18")
A("")
A("`GameMode.cs:1-23` (id → имя):")
A("")
enum_txt = ", ".join(f"{n}={v}" for n, v in [
    ("TeamDeathmatch", 0), ("Classic", 1), ("KnifeMode", 2), ("AWPMode", 3), ("GunGame", 4),
    ("DeathRun", 5), ("Hunter", 6), ("ZombieSurvival", 7), ("RandomMode", 8), ("Deathmatch", 9),
    ("BunnyHop", 10), ("HungerGames", 11), ("Only", 12), ("Juggernaut", 14), ("Surf", 15),
    ("Bomb", 16), ("BuildBattle", 17), ("MiniGames", 18), ("Bomb2", 19), ("Meeting", 20)])
A(enum_txt)
A("")
A("- **13 в enum отсутствует** (дыра после `Only`=12) — раньше там был Murder, класс `MurderMode`")
A("  остался пустым (`MurderMode.cs` — тело класса пустое).")
A("- `GameModeManager.GetGameModeList()` (:6-34) — **18 играбельных**: 0,1,16,19,7,2,3,4,5,6,8,9,10,11,12,14,15,18.")
A("- В список НЕ входят `BuildBattle`=17 и `Meeting`=20, хотя сцены для них есть (`Build Battle`, `Meeting`).")
A("- Идентификатор в сети — **byte** (`PhotonCustomValue.SetGameMode` :219-224: `hashtable[\"g\"] = (byte)mode`),")
A("  т.е. для сервера режим = 0..20, а не «номер по порядку»: путать местами нельзя.")
A("")

# ---- 6.6 кейсы/прогрессия ----
A("### 6.6 Кейсы, магазин, прогрессия")
A("")
A("Кейсы (`Menu.unity`, `mCaseManager.Case` :12-36): цена в **Gold** (кроме Free), шансы в %,")
A("`Money` = кейс может выдать BS Coins вместо скина.")
A("")
A("| кейс | цена | coins | Normal | Basic | Professional | Legendary | FireStat | SecretWeapon |")
A("|---|---|---|---|---|---|---|---|---|")
for c in cases["skin"]:
    v = c["v"]
    money = dec(v.get("Money", {})) == 18
    cells = []
    for f in ("Normal", "Base", "Professional", "Legendary", "FireStat", "SecretWeapon"):
        val = dec(v.get(f, {}))
        cells.append(str(val if val is not None else "—"))
    A(f"| Skin/{c['name']} | {dec(v.get('Price', {}))} Gold | {'да 50%' if money else '—'} | " + " | ".join(cells) + " |")
for c in cases["sticker"]:
    v = c["v"]
    money = dec(v.get("Money", {})) == 18
    cells = []
    for f in ("Normal", "Base", "Professional", "Legendary", "FireStat", "SecretWeapon"):
        val = dec(v.get(f, {}))
        cells.append(str(val if val is not None else "—"))
    A(f"| Sticker/{c['name']} | {dec(v.get('Price', {}))} Gold | {'да 50%' if money else '—'} | " + " | ".join(cells) + " |")
A("")
A("Индекс кейса в протоколе — **позиция в массиве + 1** (`AccountManager.OpenSkinCase(GetCaseIndex(name)+1, ...)`")
A("`mCaseManager.cs:370`), отдельного id у кейса нет.")
A("")
A("Магазин: 46 записей `WeaponsStore` (по индексу = `WeaponData.ID - 1`), в каждой 3 апгрейда")
A("(`WeaponUpgradeData`: цена в Gold + новый стат-лист) и список скинов. Апгрейдов нет у 11 оружий:")
A("17, 20, 31, 32, 33, 34, 35, 40, 44, 45, 46 (`Upgrades: []`).")
A("")
A("Прогрессия: `Level` 1..250, `GetMaxXP() = 150 + 150 * Level` (`AccountManager.cs:831`).")
A("Награды за раунд — считает **клиент**, константы `nValue.*`:")
A("- килл: 5 XP / 3 Money, в голову: 10 XP / 7 Money (`TDMMode.cs:95-103`, `Deathmatch.cs:89-96`);")
A("- победа/поражение команды: 10/7 и 5/3 (`TDMMode.cs:96-103`), Bomb/Zombie/Hunter/Juggernaut 12/10 и 6/5;")
A("- Push/Football: XP = 10 + 2 * кол-во игроков, Money = 4 + игроки - 1 (`PushMode.cs:176`, `FootballMode.cs:190`);")
A("- Hot Knife: XP = число игроков (`HotKnifeMode.cs:235`), BunnyHop — своя формула (`BunnyHop.cs:127`).")
A("Итог уходит на HTTP-сервер одним пакетом `AccountManager.UpdateRound` (`PlayerRoundManager:200`,")
A("ключ `\"x\"`), т.е. подтверждения от сервера нет.")
A("")

# ---- 6.7 прочее ----
A("### 6.7 Прочее")
A("")
A("- **Стикеры** — 45 (`GameSettings.Stickers`, `StickerData.Quality` 0/1/2):")
A("")
A(", ".join(f"{s['ID']} {s['Name']}(q{s['Quality']})" for s in gs["stickers"]))
A("")
A("- **Команды**: `Team.cs` None=0, Blue=1, Red=2 (в сети byte).")
A("- **Состояние раунда**: `RoundState.cs` WaitPlayer=0, StartRound=1, PlayRound=2, EndRound=3.")
A("- **Only-режим**: id оружия кладётся в свойство комнаты как **byte** (`PhotonCustomValue.SetOnlyWeapon` :233).")
A("- **Достижения**: только Google Play Games (`AchievementsManager`, id `CgkIm8KC0IsDEAIQ…`), своего лидерборда нет.")
A("")
A("### 6.8 Расхождение с сервером 3.7.0 (проверено по `server/Weapons.g.cs`)")
A("")
A("- id 1..38 **совпадают** с сервера 1:1 по номерам и именам — таблицу можно не перенумеровывать.")
A("- в 5.0.5 добавлены 39..46: `39 MP5K (Rifle)`, `40 Gut knife`, `41 FD-338 (Rifle, scope)`, `42 CZ-75 (Pistol, scope 1)`,")
A("  `43 Hammer (Knife, 125 Gold)`, `44 Bowie`, `45 Daggers`, `46 Box (Knife, locked, не продаётся)`.")
A("- цифры статов поменялись у 17 полей (серверная таблица = 3.7.0): `AK-47 FireRate 0.1→0.095`,")
A("  `Glock FaceDamage 50→52`, `UZI Accuracy 2.5→2.0 / FireAccuracy 13→9`, `Springfield 5→2 / 25→5`,")
A("  `AUG 6→4 / 18→13` (+ появился `Scope2`), `TEC-9 Ammo 24→18, MaxAmmo 120→90, урон 52/36/21/13 → 55/38/25/14`,")
A("  `Katana Distance 2.5→2.0`, `Five-seveN Mass 0.018→0.016`. Классы и все прочие поля совпали.")
A("- `Secret`-ножей на сервере нет вообще — признак только клиентский (что падает из кейсов).")
A("")

text = "\n".join(out) + "\n"
open(outp, "w", encoding="utf-8").write(text)
print("sec6 bytes:", len(text.encode()), "weapons:", len(weapons), "skins:", sum(len(lst(s.get("Skins", []))) for s in store))
