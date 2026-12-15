# PROGRESS — поток B (F5.4 серверный авторитет)

Ветка `feat/f54-authority`, worktree `/home/vlal/vlalstrike505-auth`.
Продолжение после обрыва: B1–B3 уже были закоммичены и запушены, здесь — фаза 1
(подтверждение тестов + подготовка онлайновой стадии harness).

## Коммиты

| коммит | что |
|---|---|
| `699bc02e` | B-1 `EScoreUpdate` (kind 15) для TDM и Zombie |
| `c1255184` | B-2 Only-комната выдаёт своё оружие, чужое отклоняет (В-08) |
| `225633ff` | B-3 46/46 статов и 46/46 живого урона |
| `b935ab17` | B-3 (провод): scripted-клиент `LiveShot` против живого сервера |
| `c31ae0ff` | B-11: play-mode стадия «онлайн» (`BSOnlineScene`) + режим `online-scene` |

## Что доказано (реальный вывод, не «должно работать»)

`server.tests` (`dotnet run -c Release`), прогон 15 дек 20:43:

- `46/46 weapons match` — таблица `server/Weapons.g.cs` = клиентский asset, все поля
  (урон 4 зон, магазин/запас, тайминги, дистанция, разброс, дробь);
- `46/46 weapon damage` — каждый из 46 id наносит телу ровно своё `DamageBody` × `Bullets`;
- `PASS only v8: the room weapon is issued, foreign ids are refused, ammo is its own`
  (AWP id 8: слот 2 у всех, AK отклонён целиком, магазин/запас AWP);
- `PASS score v8: EScoreUpdate on every kill, EndRound at 100, result is reportable`
  (`score: 100/100 kills broadcast, EndRound fired`, `SMatchResult` — `PASS match v8`);
- итог прогона: `4 failed, 109 passed, 113 total`.

Четыре падения — не B и не регресс, причины в репозитории:

1. `bot career: level 30 ...` и `bot db: ... career seed` — `BotSkins.FindFile()` ищет
   `docs/persona/skins-608.json`; `git log --all -- docs/persona/skins-608.json` пуст,
   файла нет ни в одном коммите этого репозитория, поэтому тест не может пройти нигде.
   Портирован вместе с `server.tests` в `57ee1619`, данные не перенеслись.
2. `geometry: ... Unity collision dumps` ×2 — нужен `server/maps-geom`, он есть только
   в ветке F3 (`71adf315`), в базе `feat/f53-connect` его нет.

B не менял `BotBrain.cs`, `Db.cs`, геометрию: диф B — только `Room.cs`, `server.tests`,
`tools/gen_parity505.py`, `client/Assets/Editor/BSOnlineScene.cs`, `tools/build.sh`.

Живой прогон на своём порту 14895 (своя `/tmp/b14895/test.db`, боты 2–3, 240 с):

- `[live] snapshots=751 myShots=74 myHits=18 ... myDamage=496`;
- клиент: `EDamage mine target=#1 dmg=25 hp=975`, `EShot mine hit=True target=#1 weapon=12`,
  `EScoreUpdate max=20 blue=0 red=3`;
- сервер (--diag): `[Vlad] damage target=1 attacker=4 dmg=25 hp=975`,
  `death Vlad#1 -> f54b-live#4`;
- `[live] PASS server counted this client's shots and hits`.

Мелочь на будущее: `select AK slot=2 applied=False` в этом прогоне — комната была
Zombie-режима, клиент остался с UMP (id 12), урон при этом настоящий. Счётчик
`myKills` в LiveShot остался 0, хотя сервер напечатал смерть нашим id — разбор
`EDeath` в инструменте, не сервер.

## B-11: стадия «онлайн» для harness

`client/Assets/Editor/BSOnlineScene.cs` (отдельный файл, не правка `BSOfflineScene.cs`,
который сейчас принадлежит потоку A) + режим
`BS505_ONLINE_PORT=14895 BS505_ONLINE_SHOTS=10 tools/build.sh online-scene`.

Стадия: PlayerPrefs → `Menu` → готовность `NetClient` → `CRoomList`/`CJoinRoom` →
карта от сервера через `mPhotonSettings.OnNetJoined` → спавн контроллера → N выстрелов
через `InputManager.SetButtonDown("Fire")` → hp цели до/после + счётчики
`EShot`/`EDamage`/`EDeath` из событий `NetClient` → проверки (предикат авторитета
продублирован в файле, чтобы он собирался до мержа A).

Скомпилировано Roslyn против реальных `UnityEditor.dll`/`UnityEngine.CoreModule.dll`
и `Assembly-CSharp.dll` (2021.3.45f2): 0 ошибок. Play-mode прогон ещё не сделан:
Unity занят потоком A в основном worktree, а два Unity одновременно нельзя.

## Дальше (ждёт мержа A)

Фаза 2 клиента: `SendWeapon`, подписки на `EShot`/`EDamage`/`EDeath`, патроны HUD,
локальные HP/счёт — не начинать, пока `feat/f54-offline-damage` не смержен.
`PlayerWeapons.cs` и `NetClient.cs` до мержа не трогать.
