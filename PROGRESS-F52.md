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
# F5.2 шаг 3 — мост `networkingPeer`, комнаты, события, view-id

Ветка `feat/server-port`. Коммиты шага:

- `7ebd4ad7` F5.2: peer bridge and mode events
- `d93908d4` F5.2: rooms and room list over NetClient
- `d1f26f0b` F5.2: view ids, instantiate and the server clock
- (последний коммит) docs: PROGRESS + отчёт

## Мост `networkingPeer`

`PhotonNetwork.networkingPeer` теперь `NetPeerBridge` (`NetPeerBridge.cs`, 490 строк), а не
PUN-овский `NetworkingPeer`. Файл `NetworkingPeer.cs` (3508 строк) остаётся в дереве и **не
тронут** (В-18): он больше не используется, но и не удалён. `LoadBalancingPeer.cs` не менялся.

Реально используемых точек 47 (10 файлов): `Room` 7, `PhotonHandler` 22, `PhotonView` 10,
`PhotonPlayer` 4, `CustomTypes` 2, `PhotonPingManager` 1, `mRegionManager` 2, `RoomInfo` 1,
`GameManager` 1, `PhotonLagSimulationGui` 1 (последняя переведена на `Peer = null`: `PhotonPeer`
в v8 нет).

| член PUN | как поддержан | сообщение v8 |
| --- | --- | --- |
| `mActors` | словарь из `NetClient.Players`; пересборка по дешёвой подписи (кол-во, id, длина имени, команда) | `SPlayers` 114 |
| `GetPlayerWithId` | поиск в том же словаре | `SPlayers` 114 |
| `OpSetPropertiesOfRoom` (1/2/3 арг) | отказ, лог один раз. Свойств комнаты в v8 нет | `SMapChange` 115, `SEvent` 5 (круг), 15 (счёт) |
| `OpSetPropertiesOfActor` | имя → `CSetName`, команда ("t") → `CTeam`, остальное отказ | `CSetName` 12, `CTeam` 8 |
| `AvailableRegions` | пустой список, не null: сервер ищется широковещательно | — |
| `SendOutgoingCommands` | возвращает `false`: очередь LiteNetLib сбрасывается в `NetClient.Update` | — |
| `DispatchIncomingCommands` | `false`: сокет уже опрошен в `Update` | — |
| `SendAcksOnly` | пусто | — |
| `RunViewUpdate` | `PhotonViewFeed.RunViewUpdate` (драйвер 30 Гц, `PhotonViewFeedDriver`) | `SSnapshot` 105 / `SPlayers` 114 |
| `NewSceneLoaded` | чистка реестра мёртвых view | — |
| `SetLevelInPropsIfSynced` / `LoadLevelIfSynced` | отказ/пусто: карта приходит событием | `SMapChange` 115 |
| `UpdateMasterClient`, `mMasterClientId` | `-1`: серверный v8, мастера нет | — |
| `ConnectionTime`, `LastSendOutgoingTime` | миллисекунды от `Time.unscaledTime` | — |
| `ConnectToRegionMaster(CloudRegionCode)` | `NetClient.AutoConnect()`, регион логируется и игнорируется | `CHello` 1 |
| `RegisterPhotonView` / `GetPhotonView` / `LocalCleanPhotonView` | локальный реестр viewID → `PhotonView` | — |
| `FetchInstantiationData` | `null`: буферов инстанцирования в v8 нет | — |
| `RequestOwnership` / `TransferOwnership` | отказ: владельца задаёт сервер | — |
| `currentLevelPrefix` / `SetLevelPrefix` | 0 / сохраняется: id несут актора, не уровень | — |
| `State` / `PeerState` | `ClientState`, снятый с `NetClient.CurrentState` | — |
| `OpRaiseEvent` | `PhotonEvents.Raise` | `CChat` 9 или отказ |

## Правило view-id

**`viewID = actorId * 1000 + index`**, `index` 1..999, 0 = «view нет».

- шаг задан `NetPeerBridge.ViewIdStride = 1000`, предел индекса `MaxViewIndex = 999`;
- владелец выводится из id: `ownerId = viewID / ViewIdStride` (`PhotonView.viewID` setter и
  `CreatorActorNr`). PUN-овский `MAX_VIEW_IDS = 100` в `PhotonView` больше не используется:
  при stride 1000 одному актёру доступно 999 view, что покрывает и игрока, и его объекты;
- `PhotonNetwork.AllocateViewID(actorId)` берёт первый свободный индекс в локальном реестре,
  исчерпание диапазона — `LogError`, а не молчаливый 0;
- серверных view-id в v8 нет: id выделяет клиент по этому правилу, любой пир выводит владельца
  тем же делением, поэтому нумерация детерминирована и не требует сообщения;
- `int` держит `60000 * 1000 = 60 000 000` (id сервера доходят до 60000, `NetServer.NextPlayerId`).

## Комнаты

| PUN | как | сообщение |
| --- | --- | --- |
| `GetRoomList()` | `RoomInfo[]` из `NetClient.Rooms` + ключи `255/252/253/254`, `s/g/o/p`; имя → id в `RoomIds` | `SRoomList` 102 |
| `CreateRoom(name)` | обёртка над полной формой (TDM, текущая сцена, 12 слотов) | `CCreateRoom` 3 |
| `CreateRoom(name, RoomOptions, TypedLobby)` | пароль/режим/карта/слоты/only-weapon из `CustomRoomProperties`; в offline — локальная сессия | `CCreateRoom` 3 |
| `JoinRoom(name)` | имя → id из последнего `SRoomList`; нет строки — лог и `false` | `CJoinRoom` 4 |
| `JoinOrCreateRoom` | есть в списке → вход, иначе создание | 3 / 4 |
| `JoinLobby(TypedLobby)` | `RequestRooms()`; лобби в v8 нет | `CRoomList` 2 |
| `LeaveRoom()` | `NetClient.LeaveRoom`, имя комнаты сбрасывается | `CLeaveRoom` 5 |
| `CloseConnection(PhotonPlayer)` | `false` + лог: кик — админское действие сервера, у клиента такой оп нет | — |
| `room` | собирается из `NetClient` (id, карта, режим, only, состояние круга), имя — из `Create/JoinRoom` | `SJoinOk` 103, `SSnapshot` 105 |

Пароль: в UI 5.0.5 поля нет, поэтому `CJoinRoom` уходит с пустым паролем, а защищённая комната
отвечает `SJoinDeny` (код 3) и своим текстом. Хранить «угаданный» пароль было бы хуже ответа сервера.

## События (`PhotonEvents.cs`)

`SEvent` kinds 1..20 — единственный канал событий в v8:

| kind | имя | маршрут |
| --- | --- | --- |
| 1..3 | `EShot`, `EDeath`, `ERespawn` | состояние игрока → `NetPlayers` (F5.4) |
| 4 | `EChat` | `OnEventCall(ChatNewLine)` — **единственный тег, который сегодня доходит до игры** |
| 5..7 | `ERound`, `EDamage`, `EWeapon` | состояние → `NetPlayers`/раунд (F5.4) |
| 8..14 | `EBombState`…`EHunterState` | тело режима определяет F6; лог один раз, без выдуманных параметров |
| 15 | `EScoreUpdate` | счёт есть, максимального счёта в v8 нет → отказ с логом |
| 16..20 | `ESpray`, `EMusic`, `EVoteStart`, `EVoice`, `EVideo` | админ-ретрансляция, тело F6 → отказ с логом |

Обратное направление: 17 непустых `PhotonEventTag` (+`None`). Работает `ChatNewLine` → `CChat`;
всё остальное отклонено поимённо, с причиной: UI-релеи (3, 5, 6, 14) — нет сообщения; серверные
(7, 8, 12, 13) — решает сервер; админ-ретрансляции (1, 2, 9, 16) — у клиента нет оп; свойства
игрока (10, 11) — `CSetName`/`CTeam`/`SProfile`; время (15) — часов в контракте нет, кроме
`SServerInfo.Now`. Получатели не теряются: `TargetActors`/`MasterClient` для чата отклоняются,
а не превращаются в широковещание. Неизвестный тег/код — `LogWarning` + `false`.

## Serialize views

Реализаций `OnPhotonSerializeView` в дереве 12 (`ControllerManager`, `PlayerAI`, `RigidbodyObject`,
`PhotonTransformView*`, `PhotonRigidbody*`, `PhotonAnimatorView`, `NetworkCullingHandler`,
`IPunObservable`). PUN-овские view-компоненты в игре не висят: позиция игрока уже идёт в `CInput`,
а чужие позы — в `SSnapshot`.

`PhotonViewFeed` (183 строки) гоняет проход по реестру view на 30 Гц:

- полезная нагрузка — **фиксированный stride 5**: `[0] Vector3 position, [1] float yaw,
  [2] float pitch, [3] bool alive, [4] byte team`; длина не выводится из размера пакета никогда;
- данные берутся из `NetPlayers.TryGetRemote(ownerId)` (интерполяция из `SSnapshot`);
- view локального игрока пропускается (поза уходит в `CInput`, дублировать нельзя) — лог один раз;
- исключение в `OnPhotonSerializeView` ловится по view и логируется, проход не рвётся.

## Connect-обвязка

| член | как | сообщение |
| --- | --- | --- |
| `ConnectToRegion` / `ConnectToBestCloudServer` | `AutoConnect()` + предупреждение: облака/регионов в v8 нет | `CHello` 1 |
| `AuthValues` | хранится; аутентификация — токен аккаунта | `CHello` 1 |
| `gameVersion` | отдаёт версию провода, если никто не задал: `NetProtocol.Version` = 8 | `CHello` 1 |
| `Server` | в комнате `GameServer`, иначе `MasterServer`: сокет один | `SJoinOk` 103 |
| `GetPing` | `NetClient.PingMs` | `CPing` 10 / `SPong` 107 |
| `ServerTimestamp` / `time` | секунды `SServerInfo.Now` + локальный ход времени → мс; без хендшейка — локальные мс + лог | `SServerInfo` 109 |
| `playerName` (set) | `NetClient.SetName`; не готово — локально + лог | `CSetName` 12 |
| порт/версия | `NetProtocol.Port = 14883`, `Version = 8` (прод 14883/14884 не тронут) | — |

## Компиляция

```
$ bash tools/build.sh check
== unity exit=0 elapsed=27s log=docs/logs/build-check-20261215-130003.log
BSCHECK android=True win64=True linux64=True backend_standalone=IL2CPP version=0.0.1 scenes=72
error CS: 0
```

## Что осталось (честно)

1. Тела 13 режимных/админских событий (8..20) определяет F6 — сейчас они логируются и не
   вызывают обработчики, чтобы не подсовывать чужую форму параметров.
2. Кик (`CloseConnection`) и `RemoveRPCs` не имеют v8-сообщений: лог, возврат `false`.
3. Пароль комнаты: в UI 5.0.5 нет поля ввода, вход в защищённую комнату упирается в `SJoinDeny(3)`.
4. `NetworkingPeer.cs` не используется и не удалён (В-18); `LoadBalancingPeer.cs` не тронут.
5. `NetClient`/`NetPlayers` не правил (багов не найдено), сервер/`shared`/`*.csproj`/карты не тронуты.

## Правка решения из шага 1

`ServerTimestamp` больше не «локальные мс»: `SServerInfo.Now` даёт секундный якорь сервера,
`time` на нём и построен. Остальное из решений шага 1/2 в силе.
