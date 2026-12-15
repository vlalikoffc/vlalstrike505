# F5.2 — фасад PhotonNetwork + RPC-диспетчер (шаг 2)

Ветка: `feat/server-port`. Основа: `client/Assets/Scripts/Assembly-CSharp/PhotonNetwork.cs` (фасад, шаг 1).

## PUN-файлы: ничего не удалено

Попытка убрать транспорт (`NetworkingPeer.cs`, `LoadBalancingPeer.cs`) откачена: владелец решает,
переписывать игру целиком или оставлять фасад.

- коммит `F5.2: restore PUN files pending owner decision` — `NetworkingPeer.cs` (104 КБ),
  `LoadBalancingPeer.cs` (15 КБ), `PhotonHandler.cs`, `PhotonLagSimulationGui.cs` возвращены из `6d1cddfd`;
- `PunShims.cs` (временные заглушки `NetworkingPeer`) удалён — с восстановленным настоящим
  `NetworkingPeer` он давал дубль типа;
- `PhotonNetwork.networkingPeer` снова `internal static NetworkingPeer` без инициализации (шаг 3 посадит мост).

Проверено grep-ом, что игра реально берёт из транспорта: `networkingPeer.mActors` (3),
`OpSetPropertiesOfRoom` (7), `AvailableRegions` (9), `SendOutgoingCommands` (2),
`RegisterPhotonView`/`FetchInstantiationData` (по 2), `LocalCleanPhotonView`, `RequestOwnership`,
`TransferOwnership`, `GetPlayerWithId`, `GetPhotonView`, `mMasterClientId`, `currentLevelPrefix`,
`UpdateMasterClient`, `SetLevelInPropsIfSynced`; статика — `NetworkingPeer.SendMonoMessage`,
`NetworkingPeer.GetMethod`, `PhotonHandler.AppQuits/PingImplementation/BestRegionCodeInPreferences`.
Готового моста под это нет: он в шаге 3, если владелец оставит фасад.

## Сделано в шаге 2

### `PhotonRpc.cs` (264 строки) — RPC-диспетчер

- таблица **38** уникальных `[PunRPC]`-имён режимов (125 вхождений атрибута на 38 имён) → маршрут
  v8: `Route { Message, Kind, ServerOwned, Note }`;
- `TryResolve`, `Names()`, `NamesFor(message, kind)`, `Dispatch(target, message, kind, content)`;
- `Send(name, parameters)`: в v8 нет свободного RPC. Имя из таблицы с `ServerOwned` (сервер решает:
  `SEvent` 106 + kind 1..15, `SMapChange` 115, `SPlayers` 114) — лог один раз на имя и отказ;
  неизвестное имя — `Debug.LogError` + `VlalLog.Info` и отказ, без догадок;
- точные форварды в `NetClient`: `PhotonSetName` → `SetName`, `PhotonSetTeam` → `SendTeam`;
  состояние игрока (`PhotonSetPosition/Rotation/Fire/ReloadWeapon`, `PhotonSetWeapon`) идёт
  не RPC-ом, а `CInput`/`CSelectWeapon` — маршрут это фиксирует, вызов отклоняется;
- приём: `Dispatch` находит методы по имени и арности (кеш `MethodInfo` по тип|имя|арность),
  исключения ловятся и логируются, возвращает число вызванных.

### `PhotonNetwork.cs` — добавлено под вызовы игры

- `GetRoomList()` → `RoomInfo[]` из `NetClient.Rooms` (ключи 255/252, open/visible = true);
- `LeaveRoom()` → `NetClient.LeaveRoom()`; `Disconnect()` → `LeaveRoom` + `GoOffline()`
  (`AutoConnect` возвращает связь);
- `ConnectToRegion`/`ConnectToBestCloudServer` → `NetClient.AutoConnect()` + одно предупреждение
  (облачных регионов в v8 нет);
- `LoadLevel(string)` / `LoadLevel(int)` → `SceneManager.LoadScene` (реально грузит);
- `RPC(... PhotonTargets ...)` и `RPC(... PhotonPlayer ...)` → `PhotonRpc.Send` (цель в v8 не нужна,
  `PhotonView.RPC` уже идёт через эти две точки);
- объявлены отказные точки для того, что ещё не перенесено: `CreateRoom` (2), `JoinRoom`,
  `JoinOrCreateRoom`, `RaiseEvent`, `Instantiate`, `RemoveRPCs`, `DestroyPlayerObjects`,
  `CloseConnection`, `SetMasterClient` — один лог на имя + задокументированный возврат;
- из `PhotonNetwork.cs` убран `using System.Collections` (давал CS0104 на `Hashtable`).

### Прочее

- `PhotonStatsGui.cs`: окно (shift+tab) больше не читает `PhotonPeer.TrafficStats` (тип закрыт в
  `Photon3Unity3D.dll`, у него internal ctor) — показывает реальные `CurrentState`, `PingMs`,
  `RoomId`/`RoomMap`, число игроков, `TickRate`. Поля `statsOn/trafficStatsOn/buttonsOn` и `WindowId`
  сохранены, чтобы не рвать сериализацию в сценах.
- `PhotonLagSimulationGui.cs` возвращён как был: `Peer` не получает наш шим, окно честно пишет
  «No peer to communicate with».

## Осталось (шаг 3+, при любом варианте)

1. Компиляция: `bash tools/build.sh check` (в этом шаге не запускалась по указанию владельца).
   Ожидаемо красное, пока решается судьба PUN: настоящий `NetworkingPeer.cs` обращается к членам
   старого `PhotonNetwork` (`SendMonoMessageTargets`, `OpRaiseEvent`, `LoadLevelIfSynced`, ...).
2. Мост `networkingPeer` на `NetClient` (если остаётся фасад): `mActors` из `NetClient.Players`,
   `RegisterPhotonView/GetPhotonView`, `OpSetPropertiesOfRoom/Actor` (в v8 таких оп нет),
   `SendOutgoingCommands`, `AvailableRegions` (пусто), статистика, `currentLevelPrefix`.
3. `RaiseEvent` + `OnEventCall` на `NetClient.ModeEvent` (106 `SEvent`), рассылка событий по режимам
   через `PhotonRpc.Dispatch`.
4. `Instantiate`/`Destroy`/`DestroyPlayerObjects`/`RemoveRPCs` на `NetPlayers` + view id.
5. Комнаты: `CreateRoom/JoinRoom/JoinRandomRoom/ReJoinRoom/JoinOrCreateRoom`, лобби —
   на `NetClient.CreateRoom/JoinRoom/RequestRooms`; пароль, режим, карта, слоты.
6. `LoadLevel` с автоматической синхронизацией сцены, serialize views (`PhotonStream`/`IPunObservable`
   через `NetPlayers`), connect-обвязка (`ConnectUsingSettings/ConnectToMaster/Reconnect`).
7. Кеш `playerList`/`room` — считать один раз на изменение ростера.

## Решения

1. **RPC не переизобретён.** В v8 нет ни имени метода, ни `object[]` на проводе; таблица
   «имя → маршрут» нужна, чтобы 38 вызовов режимов не превратились в молчание: каждый либо
   отклонён с точным маршрутом (сервер владеет), либо отдан в реальный пакет (`CSetName`, `CTeam`).
2. **Ничего не выдумано в заглушках:** все возвраты — `false`/`null`/`0` с логом один раз на имя.
3. **`masterClient`/`isMasterClient` = null/false**, `ServerTimestamp` = локальные мс: обоснование
   из шага 1 в силе (v8 серверный, часов в контракте нет).
4. `NetClient.cs`/`NetPlayers.cs` не правил, сервер/`shared`/`*.csproj`/карты не тронуты.
