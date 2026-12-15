# F5.2 — PhotonNetwork facade (шаг 1 из 2)

Ветка: `feat/server-port`. Файл: `client/Assets/Scripts/Assembly-CSharp/PhotonNetwork.cs`, 560 строк.
Мета `PhotonNetwork.cs.meta` (guid `6b56d4f52838a9165b19b98fac57dff8`) осталась на месте, не пересоздавалась.

## Сделано

Данные и настройки, всё поверх `NetClient` (публичные сигнатуры PUN 1.87 сохранены):

- игроки: `player`, `playerList` (по возрастанию `Id`), `otherPlayers`, `playerName`;
- комната: `room` (из `RoomId`/`RoomMap`/`RoomMaxPlayers`/`Players.Count`), `inRoom`;
- связь: `connected`, `connecting`, `connectionStateDetailed` (`NetClient.State` → `ClientState`), `GetPing`, `offlineMode`, `AuthValues`, `time`, `ServerTimestamp`;
- ручки: `sendRate`, `sendRateOnSerialize`, `isMessageQueueRunning`, `automaticallySyncScene`, `autoCleanUpPlayerObjects`, `autoJoinLobby`, `EnableLobbyStatistics`, `logLevel`, `gameVersion`, `precisionFor*`, `UseRpcMonoBehaviourCache`, `StartRpcsAsCoroutine`, `BackgroundTimeout`, `InstantiateInRoomOnly`, `MAX`, `MAX_VIEW_IDS`;
- счётчики view id для шага 2: `lastUsedViewSubId`, `lastUsedViewSubIdStatic`, `manuallyAllocatedViewIds`;
- заглушки без RPC: `SetInterestGroups` (2 перегрузки), `SetSendingEnabled` (4), `SwitchToProtocol`, `masterClient`, `isMasterClient`;
- `OnEventCall`, `networkingPeer`, `photonMono` объявлены с типами PUN 1.87, чтобы остальной код проекта продолжал биндиться. `networkingPeer` поднимается на шаге 2.

`VlalLog.Warn` в проекте нет (только `Info`, `SetDiag`, `SendDeviceInfo`, `Flush`), поэтому
предупреждения идут через `PhotonNetwork.WarnOnce`: `VlalLog.Info` + `Debug.LogWarning`, ровно один
раз на член. `VlalLog.cs` не правил.

## Осталось (шаг 2)

- RPC-диспетчер: `RPC(PhotonView, string, PhotonTargets, ...)`, `RPC(... PhotonPlayer ...)`, `CacheSendMonoMessageTargets`, `SendMonoMessageTargets`, `UseRpcMonoBehaviourCache`, `StartRpcsAsCoroutine`;
- `Instantiate`, `InstantiateSceneObject`, `Destroy(x3)`, `DestroyPlayerObjects(x2)`, `DestroyAll`, `RemoveRPCs(x3)`, `AllocateViewID`, `AllocateSceneViewID`, `UnAllocateViewID`, `SetLevelPrefix`;
- комнаты: `CreateRoom` (4), `JoinRoom` (2), `JoinOrCreateRoom` (2), `JoinRandomRoom` (3), `ReJoinRoom`, `LeaveRoom`, `JoinLobby`/`LeaveLobby`, `GetRoomList`, `GetCustomRoomList` — на `NetClient.CreateRoom/JoinRoom/LeaveRoom/RequestRooms`;
- `LoadLevel(int)`, `LoadLevel(string)`;
- `RaiseEvent` + `OnEventCall` на `NetClient.ModeEvent` (код события 106 `SEvent`);
- `SetPlayerCustomProperties`, `RemovePlayerCustomProperties`, `FetchServerTimestamp`, `SendOutgoingCommands`, `CloseConnection`, `SetMasterClient`, `ConnectUsingSettings`/`ConnectToMaster`/`Reconnect`/`ReconnectAndRejoin`/`Disconnect`/`FindFriends`/`WebRpc`, `isNonMasterClientInRoom`, `FriendsListAge`, счётчики `countOfPlayers*`/`countOfRooms`, statistic-блок;
- serialize views (`PhotonStream`/`IPunObservable` через `NetPlayers`), `SetReceivingEnabled` (2);
- кеширование `playerList`/`room` (сейчас пересобираются на каждый вызов) — нужен признак «ростер изменился» от `NetPlayers`.

## Решения

1. **`PhotonClasses.cs` не создавался.** `PhotonPlayer`, `Room`, `RoomInfo`, `ConnectionState` в
   дереве уже есть в полном виде PUN 1.87 (`PhotonPlayer.cs` 325, `Room.cs` 316, `RoomInfo.cs` 219).
   Второй набор тех же типов = ошибки CS0101. Использую существующие: `new PhotonPlayer(isLocal,
   actorID, name)`, `new Room(name, RoomOptions)` + `InternalCacheProperties` с `GamePropertyKey.PlayerCount (252)`.
   Ключ 248 (`MasterClientId`) не передаю специально: `RoomInfo.InternalCacheProperties` дергает
   `PhotonNetwork.networkingPeer.UpdateMasterClient()` и упал бы на null.
2. **`networkingPeer` остался типа `NetworkingPeer`, а не самодельной заглушки с `OpRaiseEvent`.**
   `PhotonView`, `Room`, `PhotonHandler`, `NetworkingPeer` (3508 строк PUN) обращаются к
   `PhotonNetwork.networkingPeer.OpSetPropertiesOfRoom/OpRaiseEvent/...`; поле с другим типом
   рассыпало бы их сигнатуры. Сейчас поле `null`, `OpRaiseEvent` есть по наследству от
   `LoadBalancingPeer`. Шаг 2 сажает туда мост на `NetClient.Send...`.
3. **`masterClient` = `null`, `isMasterClient` = `false`.** Протокол v8 серверный: раунды решает
   сервер, ведущего клиента нет. Врать «мастер — это я» нельзя: `PushMode.cs` (6 мест) и
   `sTweenTimer.cs` на этом строят свою логику, и это надо переносить на серверные события в F5.3/F5.4,
   а не прятать за `true`.
4. **`ServerTimestamp`/`time` — локальные миллисекунды от старта**, предупреждение один раз. В
   `SPong` сервер присылает только эхо, часов в контракте нет; придумывать смещение не стал.
   Годится для дельт, не для сверки с серверной шкалой.
5. **`room.IsOpen`/`IsVisible` — `true`**, флагов в v8 нет. Имя комнаты — `RoomMap`, при пустом
   `room-<RoomId>`; `MaxPlayers` из `RoomMaxPlayers`, при нуле 12 (дефолт v8).
6. **`playerName` setter** пишет в локальное поле и предупреждает: переименование на сервере —
   `NetClient.SetName`, это сетевой вызов, значит шаг 2.
7. **`VlalLog` не правил** — обошёлся `WarnOnce` в самом фасаде.
8. `NetClient.cs`, `NetPlayers.cs`, сервер, `*.csproj` не тронуты. Компиляция и тесты не запускались —
   по плану это шаг 3 (Unity на сервере не нужен, проверка будет на сборке).
