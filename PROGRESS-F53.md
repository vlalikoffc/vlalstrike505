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

## Шаг 2. План правок (точечно)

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

## Шаг 3. Спавн и карта

вход → `SJoinOk` (`NetClient.Joined`) → `LevelManager.LoadLevel(RoomMap)` →
`GameManager.Start` → `PhotonNetwork.Instantiate("Player/ControllerManager")` (фасад F5.2,
локальный префаб + view-id) → `PlayerInput.instance` → `NetPlayers.EnsureLocal` подхватывает
контроллер и шлёт `CInput`. Камера/управление — существующие `PlayerInput`/`FPCamera`.

## Статус

- [x] шаг 1 — разведка (этот файл)
- [ ] шаг 2 — переписать точки подключения
- [ ] шаг 3 — спавн/карта
- [ ] шаг 4 — компиляция
