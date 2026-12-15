# F5.3 — точки подключения, спавн и загрузка карты (шаг 3 порта)

Ветка: `feat/f53-connect` от `acc79a7f` (F5.2 закрыта). Дерево: `/home/vlal/vlalstrike505`.
Образец: `/home/vlal/vlalStrike` (3.7.0), где эти же места переписаны на прямой `NetClient`.

## Шаг 1. Разведка (ничего не менялось)

| файл | строк | что делает | куда ходит сейчас |
| --- | --- | --- | --- |
| `mPhotonSettings.cs` | 306 | хаб: коннект, создание комнаты, вход, чат-комната, offline-комната, `OnJoinedRoom` → загрузка карты | PUN-колбэки (`PunBehaviour`), `PhotonNetwork.ConnectToRegion/CreateRoom/JoinRoom/LoadLevel` |
| `mServerList.cs` | 390 | браузер серверов: список, счётчики игроков/серверов, пинг | `PhotonNetwork.GetRoomList()`, `GetPing()` (без подписки на обновления) |
| `mCreateServer.cs` | 165 | панель создания: имя, карта, режим, слоты; проверка «имя занято» | `PhotonNetwork.GetRoomList()` |
| `mQuickPlay.cs` | 201 | быстрый подбор комнаты по режиму/карте/слотам | `PhotonNetwork.GetRoomList()` |
| `mFriendsManager.cs` | 329 | друзья (PUN-лобби) + комната друга | `PhotonNetwork.Friends`, `GetRoomList()` |
| `Logo.cs` | 259 | офлайн-туториал: `offlineMode`, `CreateRoom`, `OnJoinedRoom` → `MainTutorial` | PUN-колбэк + фасад |
| `UISelectTeam.cs` | 99 | выбор команды в комнате | `PhotonNetwork.otherPlayers`, `room.MaxPlayers` |
| `UIPlayerStatistics.cs` | 401 | таблица игроков (Tab) | `PhotonPlayer` (16 точек) |
| `UIPlayerStatisticsElement.cs` | 104 | строка таблицы | `PhotonPlayer` |
| `UIGameManager.cs` | 324 | HUD комнаты, выход | `PhotonNetwork.LeaveRoom()` |
| `GameManager.cs` | 635 | сцена игры: валидация комнаты, спавн `Player/ControllerManager`, пинг, выход | `PhotonNetwork.*` (47), `PhotonPlayer`, `masterClient` |
| `CheckManager.cs`, `ConsoleCommands.cs`, `MainTutorial.cs`, `OnlyMode.cs`, `PlayerInput.cs`, `mWeaponSkinsShow.cs`, `ControllerManager.cs` | — | только выход/дисконнект | `PhotonNetwork.LeaveRoom/Disconnect` |

### Найденные разрывы (это и есть работа F5.3)

1. **`NetClient` никто не создаёт.** `NetClient.Ensure()` — 0 вызовов в игре (только объявление).
   Клиент не открывает сокет, не ищет сервер и не шлёт `CHello`.
2. **PUN-колбэки мёртвые.** `PhotonClassesManager.SendMessage` вызывается только из
   `NetworkingPeer.cs`, который после В-18 не используется. Поэтому `OnJoinedRoom`,
   `OnConnectedToPhoton`, `OnDisconnectedFromPhoton`, `OnPhotonJoinRoomFailed` и
   `OnPhotonPlayerConnected/Disconnected` (около 50 переопределений в режимах) не приходят
   никогда. Следствие: карта не грузится, спавна нет.
3. **`RequestRooms()` никто не зовёт** — браузер серверов всегда пустой.
4. **`PhotonNetwork.JoinRoom(name)`** ищет id в `RoomIds`, который заполняется только из
   `GetRoomList()`. Прямой вход по имени без свежего списка вернёт `false`.
5. **`GameManager.cs:123`**: `PhotonNetwork.masterClient.GetPlayerID()` — в v8 `masterClient == null`
   (решение F5.2), это `NullReferenceException` при `room.MaxPlayers > nValue.int12`.
6. **`mFriendsManager`**: `PhotonNetwork.Friends` — лобби PUN, в v8 сообщения о друзьях нет.
   Оставляю как есть (пустой список): это социальный слой, не транспорт.

### Что есть в v8 для этих точек

`CHello` 1 (версия провода = 8), `CRoomList` 2 / `SRoomList` 102, `CCreateRoom` 3,
`CJoinRoom` 4 / `SJoinOk` 103 / `SJoinDeny` 108, `CLeaveRoom` 5, `CPing` 10 / `SPong` 107,
`SPlayers` 114, `SSnapshot` 105, `SMapChange` 115, `CSetName` 12, `CTeam` 8, `CChat` 9.
События `NetClient`: `Ready`, `RoomsUpdated`, `Joined`, `Left`, `Disconnected`, `Denied`,
`NameRequired/NameAccepted/NameDenied`, `MapChanged`, `VersionMismatch`, `MatchEnded`.

Новых серверных сообщений шагу 3 не требуется: карта приходит в `SJoinOk`
(`RoomMap`/`RoomCategory`) и в `SMapChange`, спавн-точка — в `SJoinOk` (`Spawn`, `SpawnYaw`).

## План правок (черновик, часть пунктов уточнена по ходу)

1. `NetPunBridge.cs` (новый): подписка на события `NetClient` → `PhotonClassesManager.SendMessage`
   (`OnConnectedToPhoton`, `OnJoinedRoom`, `OnLeftRoom`, `OnDisconnectedFromPhoton`,
   `OnPhotonJoinRoomFailed`, `OnPhotonPlayerConnected/Disconnected`, `OnReceivedRoomListUpdate`,
   `OnPhotonCustomRoomPropertiesChanged` для `SMapChange`). Оживляет ~50 готовых колбэков.
2. `mPhotonSettings.cs`: коннект/создание/вход/офлайн — напрямую в `NetClient` (рецепт 3.7.0).
3. `mServerList.cs`: `RoomsUpdated` + `RequestRooms` + `NetClient.Rooms` + `PingMs`.
4. `mCreateServer.cs`, `mQuickPlay.cs`, `mFriendsManager.cs`: список из `NetClient.Rooms`.
5. `UISelectTeam.cs`, `UIPlayerStatistics*.cs`: `NetClient.PlayerInfo` вместо `PhotonPlayer`.
6. `UIGameManager.cs`, `Logo.cs`: выход/офлайн через `NetClient`.
7. `GameManager.cs`: null-guard `masterClient`, валидация комнаты через `NetClient`.

## Спавн и карта (как задумано)

вход → `SJoinOk` (`NetClient.Joined`) → `LevelManager.LoadLevel(RoomMap)` →
`GameManager.Start` → `PhotonNetwork.Instantiate("Player/ControllerManager")` (фасад F5.2,
локальный префаб + view-id) → `PlayerInput.instance` → `NetPlayers.EnsureLocal` подхватывает
контроллер и шлёт `CInput`. Камера/управление — существующие `PlayerInput`/`FPCamera`.

## Шаг 2. Что переписано (сделано)

Прежний план по NetPunBridge уточнён: логичнее не переписывать все ~50 колбэков,
а один раз оживить их из событий NetClient. Итог по файлам:

| файл | что стало |
| --- | --- |
| NetPunBridge.cs (новый) | единственное место, где события NetClient превращаются в PhotonClassesManager.SendMessage: OnConnectedToPhoton, OnJoinedRoom, OnLeftRoom, OnDisconnectedFromPhoton, OnPhotonJoinRoomFailed, OnPhotonPlayerConnected/Disconnected (диф ростера по Update), OnReceivedRoomListUpdate, OnPhotonCustomRoomPropertiesChanged для SMapChange. Ensure() создаётся из mPhotonSettings.Start и GameManager.Awake, живёт через DontDestroyOnLoad |
| NetRoomRows.cs (новый) | единый билдер RoomInfo из NetClient.Rooms: ключи 255/252/253/254, sceneName, gameMode, onlyWeapon, password, плюс roomId — вход по id, а не по имени |
| mPhotonSettings.cs | хаб: NetClient.Ensure() + AutoConnect() на старте, коннект/создание/вход/офлайн через NetClient; OnNetJoined грузит карту из SJoinOk (RoomMap), один раз на комнату; SJoinDeny показывает причину из LastDenyCode/Denied |
| mServerList.cs | RoomsUpdated + RequestRooms() на OnEnable, строки из NetRoomRows.BuildFrom, пинг из NetClient.PingMs (не PhotonNetwork.GetPing()) |
| mCreateServer.cs, mQuickPlay.cs | проверка занятости имени и подбор комнаты по NetClient.Rooms |
| mFriendsManager.cs | Init() пустой: список друзей в v8 не приходит (PUN-лобби), ничего не выдумывается |
| UISelectTeam.cs | счётчики и списки из NetClient.Players (PlayerInfo.Team), CTeam на сервер, слоты из RoomMaxPlayers |
| PhotonNetwork.cs | строки playerList/player с настоящими свойствами (NetRowProperties), GetRoomList через NetRoomRows, gameVersion = версия провода |
| PhotonCustomValue.cs | NetRowProperties(... int ping): пинг только у своего ряда (v8 меряет лишь свой линк) |
| PhotonPlayer.cs | Find(int) ищет в PhotonNetwork.playerList, а не в networkingPeer |
| Logo.cs | офлайн-туториал через BeginLocalSession() |
| GameManager.cs | без masterClient (в v8 сервер владеет комнатой), NetPunBridge.Ensure(), NameAccepted() вместо PhotonPlayer.NickName, спавн с null-guard |
| UIGameManager.cs | OnExitServer через NetClient.LeaveRoom() + EndLocalSession() |
| NetPlayers.cs | ApplyServerSpawn() — позиция из SJoinOk (Spawn/SpawnYaw) применяется один раз на комнату |

## Шаг 3. Спавн и карта (сделано)

вход → CJoinRoom(id) → SJoinOk (NetClient.Joined) → mPhotonSettings.OnNetJoined →
LevelManager.LoadLevel(RoomMap) → GameManager.Awake/Start (NetPunBridge.Ensure()) →
PhotonNetwork.Instantiate(Player/ControllerManager) (фасад F5.2: локальный префаб + view-id) →
PlayerInput → NetPlayers.EnsureLocal подхватывает контроллер, ApplyServerSpawn() ставит на
точку из SJoinOk, дальше идёт обычный CInput/SSnapshot.

## Шаг 4. Компиляция

Unity 2021.3.45f2, batchmode, через flock -w 3600 /tmp/unity.lock:

- первый прогон после правок — 148 ошибок в mPhotonSettings.cs (кавычки heredoc съелись при
  записи файлов), файлы перезаписаны через /tmp/f53/q.py с " → chr(34);
- build-check-20261215-142348.log — error CS = 0, scenes=72, unity exit=0;
- build-check-20261215-142557.log — сломанный NetPlayers.ApplyServerSpawn (потерянная
  сигнатура, CS0106), исправлено;
- build-check-20261215-142632.log, -142858.log, -143037.log, -143202.log — error CS = 0,
  scenes=72, unity exit=0.

## Статус

- [x] шаг 1 — разведка
- [x] шаг 2 — точки подключения переписаны на NetClient
- [x] шаг 3 — спавн и загрузка карты по v8
- [x] шаг 4 — компиляция чистая (error CS = 0)

## Что не проверено (честно)

- Рантайм: реальный вход на сервер, загрузка карты, спавн на точке, движение — не проверялись.
  Проверка требует APK и живого сервера; в этой сессии игра не запускалась, error CS = 0 —
  это только компиляция, не игра.
- Пинг в таблице игроков: v8 меряет только свой линк (CPing/SPong), у остальных 0.
- PhotonNetwork.Friends пуст: в v8 нет сообщений о друзьях, соцслой вне F5.3.
- Ротация карт внутри комнаты (SMapChange) доводится как OnPhotonCustomRoomPropertiesChanged;
  логика режимов, которая должна на него реагировать, в бою не проверялась.

## F5.3-fix: оффлайн-режим (туториал и стрельбище)

Причина NRE из лога (`ControllerManager.Awake` из `PhotonNetwork.Instantiate`): в оффлайне
серверного ростера нет, `PhotonNetwork.playerList` отдавал пустой массив, `PhotonPlayer.Find(ownerId)`
возвращал null, строка `ControllerManager.cs:25` (`base.photonView.owner.NickName`) падала.
Второй слой: `Instantiate` писал `ownerId = 1`, а `PhotonNetwork.player.ID` был 0
(`net.PlayerId`), поэтому `isMine` был false и префаб игрока уходил в ветку чужого игрока
(`GameSettings.PlayerSkin`/`PlayerRagdoll`).

| файл | что стало |
| --- | --- |
| `PhotonNetwork.cs` | `EffectivePlayerId()`: id из ростера в комнате, оффлайн-актор 1 в локальной сессии, 0 без сессии; `player`, `playerList` (один локальный ряд при пустом росторе, живой ростор — ровно как у сервера), `Row` (`isLocal`), `AllocateViewID`, `Instantiate` — один и тот же номер; `LocalName` в локальной сессии берёт имя оффлайн-профиля; `LeaveRoom` гасит `offlineMode` уже после PUN-колбэков |
| `NetClient.cs` | `LeaveRoom`: локальная сессия → `ApplyLeft()`, а `ApplyLeft` гасит `LocalSession` и шлёт `Left` |
| `PhotonView.cs` | `isMine`: `PhotonNetwork.player` читается один раз и null-safe |
| `UIGameManager.cs` | `OnExitServer` — один путь через `PhotonNetwork.LeaveRoom()` |
| `Assets/Editor/BSOfflineFacade.cs` (новый, только редактор) | 31 проверка фасада в play-mode редактора, код возврата 0/1 |
| `tools/build.sh` | режим `offline-check` (тот же Unity-прогон, метод `BSOfflineFacade.Run`) |

Стрельбище: кнопка в `Menu.unity` → `mPhotonSettings.OnCreateServerOffline("Shooting Range")`
→ `BeginLocalSession` → сцена `Assets/Levels/Maps/Tutorials/ShootingRange/Shooting Range.unity`
(`GameManager` + `ShootingRangeManager`), путь тот же, что у туториала `MainTutorial`:
`GameManager.Start` → `PhotonNetwork.Instantiate("Player/ControllerManager")` → `ControllerManager.Awake`
с `owner` = локальный игрок.

Проверки (реальные прогоны на сервере):

- `docs/logs/build-check-20261215-160308.log` — error CS = 0, scenes=72, unity exit=0;
- `docs/logs/offline-facade-20261215-160957.log` — `passed=31 failed=0`, unity exit=0
  (повтор через `tools/build.sh offline-check`: `offline-check-20261215-161147.log`, `OFFLINE_EXIT=0`);
- `docs/logs/build-android-20261215-161209.log` — unity exit=0 за 614 с, `error CS` = 0,
  APK 80 090 697 байт, sha256 `80ad3001a0145a26500dfec304898e6e00b6c84d53afdcf7ce5d36b1fbf10fb7`,
  apksigner: v1+v2 true, сертификат `b04ca572…c2d` совпадает с `docs/build.md`;
  `errors=2` в отчёте сборки — это две строки лицензии Unity (`ULF license found`), не код.

Что не проверено: запуск на телефоне (нужен живой девайс), вход на сервер и бой онлайн —
на этой ветке не запускались; проверка `isMine`/`owner`/выхода — в редакторе, без сети.
