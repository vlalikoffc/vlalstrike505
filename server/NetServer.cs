using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;

namespace VlalStrike.Server;

public sealed class NetServer
{
    private sealed class Session
    {
        public NetPeer Peer = null!;
        public bool Authed;
        public bool IsBot;
        public int PlayerId;
        public string AccountId = "";
        public string Name = "";
        /// <summary>Clan tag from the account, carried by SHello/SJoinOk/SProfile.</summary>
        public string Clan = "";
        /// <summary>Bot account flag from accounts.is_bot (not the loopback
        /// transport flag, which stays in <see cref="IsBot"/>).</summary>
        public bool IsBotAccount;
        public int Level = 1;
        /// <summary>Chosen character skin, 0..8 (0 = default atlas sprite).</summary>
        public int SkinId;
        public Player? Player;
        public Room? Room;
        public PlayerInputQueue? Input;
        public int LegacyInputCount;
        public float LastInputDropLog;
        public float ConnectedAt;
        public float LastPacketAt;
        public int Packets;
        public float WindowStart;
    }

    private readonly Config _config;
    private readonly Db _db;
    private readonly RoomManager _rooms;
    private readonly EventBasedNetListener _listener;
    private readonly NetManager _net;
    private readonly Dictionary<NetPeer, Session> _sessions = new();
    private readonly List<Session> _idle = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _nextPlayerId = 1;

    public float Now => (float)_clock.Elapsed.TotalSeconds;
    public RoomManager Rooms => _rooms;

    // Diagnostics (single-threaded, so plain counters are enough). CPos was
    // deleted in v8, so only the stale CInput body is still counted.
    public long LegacyInputDrops { get; private set; }

    public NetServer(Config config, Dictionary<string, MapData> maps, Db db, MapRules rules)
    {
        _config = config;
        _db = db;
        _rooms = new RoomManager(maps, config.MaxRooms, rules, db);
        _listener = new EventBasedNetListener();
        _net = new NetManager(_listener)
        {
            UnconnectedMessagesEnabled = true,
            BroadcastReceiveEnabled = true,
            DisconnectTimeout = (int)Math.Clamp(_config.IdleTimeout * 1000f + 5000f, 15000f, 65000f),
            UpdateTime = 15,
            AutoRecycle = true
        };

        _listener.ConnectionRequestEvent += OnConnectionRequest;
        _listener.PeerConnectedEvent += OnPeerConnected;
        _listener.PeerDisconnectedEvent += OnPeerDisconnected;
        _listener.NetworkReceiveEvent += OnNetworkReceive;
        _listener.NetworkReceiveUnconnectedEvent += OnNetworkReceiveUnconnected;
        _listener.NetworkErrorEvent += OnNetworkError;
    }

    public bool Start()
    {
        bool ok = _net.Start(_config.Port);
        if (ok)
            Log($"udp listening on 0.0.0.0:{_config.Port}");
        return ok;
    }

    public void Stop()
    {
        _net.Stop();
    }

    public void Poll()
    {
        _net.PollEvents();
    }

    public void Tick(float now, float dt)
    {
        // One rate window per server tick: a player may commit at most
        // PlayerInputQueue.MaxPerTick inputs between two ticks.
        foreach (Session session in _sessions.Values)
            session.Input?.BeginTick();

        _rooms.Tick(now, dt);
        KickIdle(now);
    }

    /// <summary>
    /// Drops players that stopped sending anything at all. The room is left
    /// through the normal path (stats settled, slot freed, SPlayers sent) and
    /// the peer is disconnected, so the client that comes back simply joins
    /// again. Bots send input 30 times a second and never hit this.
    /// </summary>
    private void KickIdle(float now)
    {
        _idle.Clear();
        foreach (Session session in _sessions.Values)
        {
            if (session.Room == null || session.Player == null) continue;
            if (now - session.LastPacketAt < _config.IdleTimeout) continue;
            _idle.Add(session);
        }

        foreach (Session session in _idle)
        {
            Player? player = session.Player;
            Room? room = session.Room;
            if (room == null || player == null) continue;
            LeaveRoom(session, false);
            Log($"idle {player.Name}#{player.Id} removed from room {room.Id} after " +
                $"{_config.IdleTimeout:F0}s without packets");
            session.Peer.Disconnect();
        }
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        if (_sessions.Count >= 4000)
        {
            request.Reject();
            return;
        }
        request.AcceptIfKey(Protocol.ConnectionKey);
    }

    private void OnPeerConnected(NetPeer peer)
    {
        Session session = new()
        {
            Peer = peer,
            ConnectedAt = Now,
            LastPacketAt = Now,
            WindowStart = Now,
            // Built-in bots connect from loopback. They must not write their
            // simulated stats into real accounts.
            IsBot = peer.Address.Equals(IPAddress.Loopback)
        };
        _sessions[peer] = session;
        Log($"peer connected {peer.Address}:{peer.Port} id={peer.Id}");
    }

    private void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        if (_sessions.Remove(peer, out Session? session))
        {
            if (session.Room != null) LeaveRoom(session, false);
            Log($"peer disconnected {peer.Address}:{peer.Port} ({disconnectInfo.Reason})");
        }
    }

    private void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
    {
        Log($"network error {endPoint}: {socketError}");
    }

    private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
        try
        {
            if (!_sessions.TryGetValue(peer, out Session? session)) return;

            float now = Now;
            session.LastPacketAt = now;
            if (now - session.WindowStart >= 1f)
            {
                session.WindowStart = now;
                session.Packets = 0;
            }
            session.Packets++;
            if (session.Packets > 500) return;

            byte type = reader.GetByte();
            switch (type)
            {
                case Protocol.CHello:
                    HandleHello(session, reader);
                    break;
                case Protocol.CRoomList:
                    SendRoomList(session, reader.GetByte());
                    break;
                case Protocol.CCreateRoom:
                    HandleCreateRoom(session, reader);
                    break;
                case Protocol.CJoinRoom:
                    HandleJoinRoom(session, reader);
                    break;
                case Protocol.CLeaveRoom:
                    LeaveRoom(session, true);
                    break;
                case Protocol.CInput:
                    HandleInput(session, reader, now);
                    break;
                case Protocol.CSelectWeapon:
                    if (session.Room != null && session.Player != null)
                    {
                        byte weaponSlot = reader.GetByte();
                        int weaponId = reader.GetUShort();
                        int weaponSkinId = reader.GetUShort();
                        int stickerCount = reader.GetByte();
                        // A truncated or oversized sticker list is refused
                        // whole, so a modified client cannot smuggle four of
                        // five pairs in and get a half-applied weapon.
                        if (stickerCount > Protocol.MaxStickers ||
                            reader.AvailableBytes < stickerCount * 2)
                            break;
                        byte[] stickers = new byte[stickerCount * 2];
                        for (int i = 0; i < stickers.Length; i++) stickers[i] = reader.GetByte();
                        session.Room.SelectWeapon(session.Player, weaponSlot, weaponId, weaponSkinId,
                            stickerCount, stickers, now);
                    }
                    break;
                case Protocol.CTeam:
                    if (session.Room != null && session.Player != null)
                        session.Room.SetTeam(session.Player, reader.GetByte(), reader.GetByte(),
                            reader.GetByte(), reader.GetByte(), now);
                    break;
                case Protocol.CChat:
                    if (session.Room != null && session.Player != null)
                        session.Room.SendChat(session.Player, reader.GetString(), now);
                    break;
                case Protocol.CPing:
                    HandlePing(session, reader);
                    break;
                case Protocol.CProfile:
                    if (session.Authed) SendProfile(session);
                    break;
                case Protocol.CSetName:
                    HandleSetName(session, reader);
                    break;
                case Protocol.CWeaponQuery:
                    HandleWeaponQuery(session, now);
                    break;
                case Protocol.CDiag:
                    HandleDiag(session, reader);
                    break;
                default:
                    if (_config.Verbose) Log($"unknown packet {type} from {peer.Address}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"packet error from {peer.Address}: {ex.Message}");
        }
        finally
        {
            reader.Recycle();
        }
    }

    private void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
    {
        try
        {
            if (reader.GetString() != Protocol.DiscoveryRequest) return;

            NetDataWriter w = new();
            w.Put(Protocol.DiscoveryReply);
            w.Put(_config.Name);
            w.Put(_config.Port);
            w.Put((ushort)Math.Min(_rooms.Count, 65535));
            w.Put((ushort)Math.Min(_rooms.PlayerCount, 65535));
            w.Put(Protocol.Version);
            _net.SendUnconnectedMessage(w, remoteEndPoint);
            if (_config.Verbose)
                Log($"discovery reply to {remoteEndPoint}");
        }
        catch
        {
            // ignore malformed discovery packets
        }
        finally
        {
            reader.Recycle();
        }
    }

    private void HandleHello(Session session, NetPacketReader reader)
    {
        int version = reader.GetInt();
        string token = reader.GetString();

        if (version != Protocol.Version)
        {
            // v8: a version mismatch is a separate message with the server
            // version on the wire, so a client (old or too new) can show what
            // to update instead of parsing a generic join refusal as "room
            // not found" or as a password error.
            SendVersionMismatch(session, version);
            return;
        }
        if (session.Authed) return;

        if (!NameRules.IsToken(token))
        {
            Reject(session, Protocol.DenyOther, "Bad token");
            return;
        }

        string tokenHash = NameRules.Sha256Hex(token);
        Profile profile = _db.GetOrCreateByToken(tokenHash);

        // Built-in bots reconnect with the same token, so their account is a
        // normal saved account. The loopback transport flag marks the account
        // once; after that the DB flag decides, even if the bot comes back.
        if (session.IsBot)
        {
            if (!profile.IsBot)
            {
                _db.MarkBot(profile.AccountId);
                profile.IsBot = true;
            }
            if (!_db.HasBotState(profile.AccountId))
            {
                // The token hash already contains the bot name and pool index,
                // so this seed survives restarts and reconnects unchanged.
                long seed = BotBrain.Seed64(profile.Name + "|" + tokenHash);
                _db.ApplyBotSeed(profile.AccountId, BotCareer.MakeSeed(seed));
                profile = _db.GetById(profile.AccountId) ?? profile;
            }
        }

        session.AccountId = profile.AccountId;
        session.Name = profile.Name;
        session.Clan = profile.Clan;
        session.Level = profile.Level;
        session.SkinId = Math.Clamp(profile.PlayerSkin, 0, Room.MaxPlayerSkin);
        session.IsBotAccount = profile.IsBot;
        session.PlayerId = NextPlayerId();
        session.Authed = true;

        NetDataWriter w = new();
        w.Put(Protocol.SHello);
        w.Put((ushort)session.PlayerId);
        w.Put(_config.Name);
        w.Put(Protocol.Version);
        w.Put(Now);
        w.Put(profile.AccountId);
        w.Put(profile.Name);
        w.Put(profile.Clan);
        w.Put(profile.Currency);
        w.Put(profile.Xp);
        w.Put(profile.Level);
        w.Put(profile.Kills);
        w.Put(profile.Deaths);
        w.Put(profile.Headshots);
        w.Put(profile.Gold);
        w.Put((ushort)Math.Min(profile.Items.Count, 65535));
        foreach (string item in profile.Items) w.Put(item);
        Send(session, w, DeliveryMethod.ReliableOrdered);
        // SServerInfo (109) has never been sent before; the "about server"
        // screen in 5.0.5 needs a source, and the handshake is the one place
        // every client passes through.
        SendServerInfo(session);

        Log($"hello account={profile.AccountId} name=\"{profile.Name}\" new={profile.IsNew} ip={session.Peer.Address}");
    }

    private void HandleSetName(Session session, NetPacketReader reader)
    {
        if (!session.Authed) return;

        string name = reader.GetString();
        string? error = NameRules.Validate(name);
        if (error != null)
        {
            NetDataWriter deny = new();
            deny.Put(Protocol.SNameDeny);
            deny.Put(error);
            Send(session, deny, DeliveryMethod.ReliableOrdered);
            return;
        }

        name = name.Trim();
        if (!_db.SetName(session.AccountId, name))
        {
            NetDataWriter deny = new();
            deny.Put(Protocol.SNameDeny);
            deny.Put("Account not found");
            Send(session, deny, DeliveryMethod.ReliableOrdered);
            return;
        }

        session.Name = name;

        NetDataWriter w = new();
        w.Put(Protocol.SNameOk);
        w.Put(name);
        Send(session, w, DeliveryMethod.ReliableOrdered);
        Log($"name set account={session.AccountId} name=\"{name}\"");
    }

    private void HandleCreateRoom(Session session, NetPacketReader reader)
    {
        if (!session.Authed) return;
        if (string.IsNullOrEmpty(session.Name))
        {
            Reject(session, Protocol.DenyNameRequired, "Set name first");
            return;
        }

        string name = reader.GetString();
        string password = reader.GetString();
        byte mode = reader.GetByte();
        string mapKey = reader.GetString();
        byte maxPlayers = reader.GetByte();
        // v8: Only (12) rooms carry the one weapon the server hands out.
        int onlyWeaponId = reader.GetUShort();

        if (mode != (byte)GameMode.TeamDeathmatch && mode != (byte)GameMode.ZombieSurvival)
        {
            Reject(session, Protocol.DenyOther, "Unknown mode");
            return;
        }
        // Only the Only mode uses the field; every other mode ignores it, so
        // a client cannot smuggle a per-room weapon into TDM.
        if (mode != (byte)GameMode.Only || !Weapons.TryGet(onlyWeaponId, out _)) onlyWeaponId = 0;
        if (session.Room != null) LeaveRoom(session, false);

        Room? room = _rooms.Create(name, password, (GameMode)mode, mapKey, maxPlayers, Now, onlyWeaponId);
        if (room == null)
        {
            Reject(session, Protocol.DenyOther, "Map not found or room limit reached");
            return;
        }
        JoinRoom(session, room);
    }

    private void HandleJoinRoom(Session session, NetPacketReader reader)
    {
        if (!session.Authed) return;
        if (string.IsNullOrEmpty(session.Name))
        {
            Reject(session, Protocol.DenyNameRequired, "Set name first");
            return;
        }

        int roomId = reader.GetInt();
        string password = reader.GetString();

        Room? room = _rooms.Get(roomId);
        if (room == null)
        {
            Reject(session, Protocol.DenyOther, "Room not found");
            return;
        }
        if (!room.CheckPassword(password))
        {
            Reject(session, Protocol.DenyPassword, "Wrong password");
            return;
        }
        if (room.Players.Count >= room.MaxPlayers)
        {
            Reject(session, Protocol.DenyRoomFull, "Room is full");
            return;
        }
        if (session.Room != null) LeaveRoom(session, false);
        JoinRoom(session, room);
    }

    private void JoinRoom(Session session, Room room)
    {
        Player player = new()
        {
            Id = session.PlayerId,
            Peer = session.Peer,
            AccountId = session.AccountId,
            Name = session.Name,
            IsBot = session.IsBot,
            IsBotAccount = session.IsBotAccount,
            Level = session.Level,
            AccountKey = BotBrain.AccountKey(session.AccountId),
            SkinId = Math.Clamp(session.SkinId, 0, Room.MaxPlayerSkin),
            Head = Math.Clamp(session.SkinId, 0, Room.MaxPlayerSkin),
            Body = Math.Clamp(session.SkinId, 0, Room.MaxPlayerSkin),
            Legs = Math.Clamp(session.SkinId, 0, Room.MaxPlayerSkin),
            Clan = session.Clan
        };

        room.AddPlayer(player, Now);
        session.Room = room;
        session.Player = player;
        // Fresh queue per join: a recycled player id must not inherit the
        // previous session's sequence numbers or pending frames.
        PlayerInputQueue queue = PlayerInputs.GetOrCreate(player.Id);
        queue.Reset();
        session.Input = queue;

        NetDataWriter w = new();
        w.Put(Protocol.SJoinOk);
        w.Put((ushort)player.Id);
        w.Put(room.Id);
        w.Put((byte)room.Mode);
        w.Put(room.Map.Name);
        w.Put(room.Map.Category);
        w.Put((byte)player.Team);
        w.Put(player.Position.X);
        w.Put(player.Position.Y);
        w.Put(player.Position.Z);
        w.Put(player.Yaw);
        w.Put((byte)_config.TickRate);
        w.Put((byte)room.State);
        w.Put((byte)room.MaxPlayers);
        w.Put((ushort)room.ScoreBlue);
        w.Put((ushort)room.ScoreRed);
        w.Put(room.RoundTimer);
        // v8 tail: the Only weapon (room card) and the joining player name body:
        // three skin slots and the clan tag, so the first frame is already right.
        w.Put((ushort)Math.Clamp(room.OnlyWeaponId, 0, 65535));
        w.Put((byte)player.Head);
        w.Put((byte)player.Body);
        w.Put((byte)player.Legs);
        w.Put(player.Clan ?? "");
        Send(session, w, DeliveryMethod.ReliableOrdered);
        room.SendPlayers();

        Log($"{player.Name} joined room {room.Id} \"{room.Name}\" mode={room.Mode} map={room.Map.Name} team={player.Team}");
    }

    private void LeaveRoom(Session session, bool notify)
    {
        if (session.Room != null && session.Player != null)
        {
            Player player = session.Player;
            Room room = session.Room;
            MatchSummary? summary = room.RemovePlayer(player.Id, Now);
            PlayerInputs.Remove(player.Id);
            session.Input = null;
            Log($"{player.Name} left room {room.Id} kills={summary?.Kills ?? 0} deaths={summary?.Deaths ?? 0} " +
                $"headshots={summary?.Headshots ?? 0} money={summary?.Money ?? 0} xp={summary?.Xp ?? 0}");
            if (notify && session.Authed)
            {
                SendProfile(session);
                if (summary.HasValue) SendMatchResult(session, summary.Value, (byte)room.Mode);
            }
        }
        session.Room = null;
        session.Player = null;
        session.Input = null;

        if (notify)
        {
            NetDataWriter w = new();
            w.Put(Protocol.SLeft);
            Send(session, w, DeliveryMethod.ReliableOrdered);
        }
    }

    /// <summary>
    /// CInput v7: seq, dt ticks (1/60 s), move, angles and buttons. The packet
    /// is parsed strictly by size: a v6 body (no dt) is dropped whole instead
    /// of being misread, so a stale bot/client cannot inject garbage controls.
    /// </summary>
    private void HandleInput(Session session, NetPacketReader reader, float now)
    {
        if (session.Room == null || session.Player == null || session.Input == null) return;

        if (reader.AvailableBytes != Protocol.InputBodySize)
        {
            LegacyInputDrops++;
            session.LegacyInputCount++;
            if (session.LegacyInputCount <= 5)
                Log($"legacy CInput ({reader.AvailableBytes + 1} B) from {session.Player.Name}#{session.Player.Id} dropped, " +
                    $"v{Protocol.Version} expects {Protocol.InputBodySize + 1} B");
            return;
        }

        uint seq = reader.GetUInt();
        byte dtTicks = reader.GetByte();
        float moveX = reader.GetFloat();
        float moveZ = reader.GetFloat();
        float yaw = reader.GetFloat();
        float pitch = reader.GetFloat();
        byte buttons = reader.GetByte();

        InputAccept result = session.Input.Enqueue(seq, dtTicks, moveX, moveZ, yaw, pitch, buttons);
        if (result == InputAccept.Accepted) return;

        if (_config.Verbose && now - session.LastInputDropLog >= 1f)
        {
            session.LastInputDropLog = now;
            Log($"[input] drop {session.Player.Name}#{session.Player.Id} {result} seq={seq} " +
                $"pending={session.Input.Pending} stale={session.Input.DroppedStale} " +
                $"rate={session.Input.DroppedOverRate} full={session.Input.DroppedFull} " +
                $"invalid={session.Input.DroppedInvalid}");
        }
    }

    /// <summary>
    /// CWeaponQuery -> SWeaponState, only to the requester. A bot asks for its
    /// own ammo instead of reading server objects; the rate limit lives in
    /// Room.TryWeaponQuery and extra requests are ignored without a reply.
    /// </summary>
    private void HandleWeaponQuery(Session session, float now)
    {
        if (session.Room == null || session.Player == null) return;
        if (!session.Room.TryWeaponQuery(session.Player, now, out Room.WeaponState state)) return;

        bool reloading = state.ReloadEnd > now;
        int reloadEndMs = reloading
            ? (int)Math.Clamp((state.ReloadEnd - now) * 1000f, 0f, 65535f)
            : 0;

        NetDataWriter w = new();
        w.Put(Protocol.SWeaponState);
        w.Put((byte)Math.Clamp(state.Slot, 0, 2));
        w.Put((ushort)Math.Clamp(state.Mag, 0, 65535));
        w.Put((ushort)Math.Clamp(state.Reserve, 0, 65535));
        w.Put((ushort)Math.Clamp(state.MagMax, 0, 65535));
        w.Put((byte)(reloading ? 1 : 0));
        w.Put((ushort)reloadEndMs);
        w.Put((ushort)Math.Clamp(state.WeaponId, 0, 65535));
        Send(session, w, DeliveryMethod.ReliableOrdered);
    }

    private void HandleDiag(Session session, NetPacketReader reader)
    {
        string text = reader.GetString();
        // Diagnostics are only logged: never let a client write pages into the
        // console or forge extra log lines.
        if (text.Length > 200) text = text[..200];
        text = text.Replace('\n', ' ').Replace('\r', ' ');
        // The answer carries the body's R0 counters, so a single client CDiag
        // produces the same numbers as the minute stats line.
        string metrics = session.Room != null && session.Player != null
            ? session.Room.Metrics(session.Player)
            : "";
        Console.WriteLine($"[diag] {session.AccountId} {text}{(metrics.Length > 0 ? " | " + metrics : "")}");
    }

    private void HandlePing(Session session, NetPacketReader reader)
    {
        float clientTime = reader.GetFloat();
        NetDataWriter w = new();
        w.Put(Protocol.SPong);
        w.Put(clientTime);
        w.Put(Now);
        Send(session, w, DeliveryMethod.Unreliable);
    }

    /// <summary>
    /// CRoomList v8 -> SRoomList. The request carries a mode filter (255 =
    /// every mode), because the 5.0.5 server browser has a mode dropdown and
    /// used to filter a full list on the client. The room card also carries
    /// the Only weapon now.
    /// </summary>
    private void SendRoomList(Session session, byte modeFilter)
    {
        List<RoomInfo> list = _rooms.Snapshot();
        int count = 0;
        foreach (RoomInfo info in list)
            if (modeFilter == Protocol.RoomListAllModes || (byte)info.Mode == modeFilter) count++;

        NetDataWriter w = new();
        w.Put(Protocol.SRoomList);
        w.Put((ushort)Math.Min(count, 65535));
        foreach (RoomInfo info in list)
        {
            if (modeFilter != Protocol.RoomListAllModes && (byte)info.Mode != modeFilter) continue;
            w.Put(info.Id);
            w.Put(info.Name);
            w.Put((byte)info.Mode);
            w.Put(info.Map);
            w.Put((byte)Math.Min(info.Players, 255));
            w.Put((byte)Math.Min(info.Max, 255));
            w.Put(info.HasPassword);
            w.Put((byte)info.State);
            w.Put((ushort)Math.Clamp(info.OnlyWeaponId, 0, 65535));
        }
        Send(session, w, DeliveryMethod.ReliableOrdered);
    }

    private void SendProfile(Session session)
    {
        Profile? profile = _db.GetById(session.AccountId);
        if (profile == null) return;
        NetDataWriter w = new();
        w.Put(Protocol.SProfile);
        w.Put(profile.AccountId);
        w.Put(profile.Name);
        w.Put(profile.Clan);
        w.Put(profile.Currency);
        w.Put(profile.Xp);
        w.Put(profile.Level);
        w.Put(profile.Kills);
        w.Put(profile.Deaths);
        w.Put(profile.Headshots);
        w.Put(profile.Gold);
        // The profile carries the character appearance and the clan so the
        // 5.0.5 profile screen does not have to guess from the last snapshot.
        int skin = Math.Clamp(profile.PlayerSkin, 0, Room.MaxPlayerSkin);
        w.Put((byte)skin);
        w.Put((byte)skin);
        w.Put((byte)skin);
        w.Put((ushort)Math.Min(profile.Items.Count, 65535));
        foreach (string item in profile.Items) w.Put(item);
        Send(session, w, DeliveryMethod.ReliableOrdered);
    }

    private void SendMatchResult(Session session, MatchSummary summary, byte mode)
    {
        NetDataWriter w = new();
        w.Put(Protocol.SMatchResult);
        w.Put(summary.Kills);
        w.Put(summary.Deaths);
        w.Put(summary.Headshots);
        w.Put(summary.Money);
        w.Put(summary.Xp);
        // v8: the result screen knows which mode paid out, so the rewards can
        // be labelled by mode without a second packet.
        w.Put(mode);
        Send(session, w, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// SVersionMismatch (118): a client that speaks another protocol gets the
    /// server version and a readable reason. This is deliberately not
    /// SJoinDeny: "room not found" was the misleading answer a 3.7.0 client
    /// used to get for a wire it cannot parse.
    /// </summary>
    private void SendVersionMismatch(Session session, int clientVersion)
    {
        NetDataWriter w = new();
        w.Put(Protocol.SVersionMismatch);
        w.Put(Protocol.Version);
        w.Put($"Обнови клиент: сервер работает по протоколу v{Protocol.Version}, " +
              $"у клиента v{clientVersion}");
        Send(session, w, DeliveryMethod.ReliableOrdered);
        Log($"version mismatch {session.Peer.Address}: client v{clientVersion}, server v{Protocol.Version}");
    }

    /// <summary>
    /// SServerInfo (109, decision В-11): the "about server" card. Sent right
    /// after SHello; counters are read from the live room manager.
    /// </summary>
    private void SendServerInfo(Session session)
    {
        NetDataWriter w = new();
        w.Put(Protocol.SServerInfo);
        w.Put(_config.Name);
        w.Put(Protocol.Version);
        w.Put((ushort)Math.Clamp(_config.TickRate, 0, 65535));
        w.Put((ushort)Math.Min(_rooms.Count, 65535));
        w.Put((ushort)Math.Min(_rooms.PlayerCount, 65535));
        w.Put((ushort)Math.Min(_config.MaxRooms, 65535));
        w.Put((long)Now);
        Send(session, w, DeliveryMethod.ReliableOrdered);
    }

    private void Reject(Session session, byte reasonCode, string reason)
    {
        NetDataWriter w = new();
        w.Put(Protocol.SJoinDeny);
        w.Put(reasonCode);
        w.Put(reason);
        Send(session, w, DeliveryMethod.ReliableOrdered);
        Log($"deny {session.Peer.Address} code={reasonCode}: {reason}");
    }

    private static void Send(Session session, NetDataWriter writer, DeliveryMethod delivery)
    {
        session.Peer.Send(writer, delivery);
    }

    private int NextPlayerId()
    {
        int id = _nextPlayerId++;
        if (_nextPlayerId > 60000) _nextPlayerId = 1;
        return id;
    }

    private void Log(string message)
    {
        Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + message);
    }
}
