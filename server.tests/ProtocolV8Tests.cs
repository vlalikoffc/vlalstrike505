using LiteNetLib;
using LiteNetLib.Utils;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// Protocol v8 wire contract: message numbers, body sizes, the version
/// refusal, the SPlayers trailer and the bodies that changed in 5.0.5.
/// Everything here goes through the real server: either the real serializer
/// (SPlayers) or a real LiteNetLib client talking to a real NetServer.
/// </summary>
internal static class ProtocolV8Tests
{
    public static void Register()
    {
        Program.AddTest(("protocol v8: message ids are flat with no holes and the body sizes stay put",
            MessageIdsAndSizes));
        Program.AddTest(("protocol v8: a v7 and a v9 client are refused with SVersionMismatch",
            VersionRefusal));
        Program.AddTest(("players v8: 0, 1 and 12 players with and without a clan",
            PlayersCounts));
        Program.AddTest(("join v8: SJoinDeny carries a stable reason code", JoinDenyCodes));
        Program.AddTest(("join v8: SJoinOk tail and SServerInfo are on the wire", JoinOkTailAndServerInfo));
        Program.AddTest(("team v8: CTeam applies three skin slots and refuses 99 whole", TeamSkins));
        Program.AddTest(("weapon v8: CSelectWeapon stores at most four sticker pairs and refuses the rest whole",
            WeaponStickers));
        Program.AddTest(("room list v8: CRoomList filters by mode and carries the Only weapon",
            RoomListFilter));
        Program.AddTest(("match v8: SMatchResult is sent after leaving and names the mode",
            MatchResultAfterLeave));
        Program.AddTest(("weapons: every id fits a byte, as CSelectWeapon puts it on the wire",
            WeaponIdFitsByte));
    }

    // ------------------------------------------------------------- protocol

    private static void MessageIdsAndSizes()
    {
        byte[] client =
        {
            Protocol.CHello, Protocol.CRoomList, Protocol.CCreateRoom, Protocol.CJoinRoom,
            Protocol.CLeaveRoom, Protocol.CInput, Protocol.CSelectWeapon, Protocol.CTeam,
            Protocol.CChat, Protocol.CPing, Protocol.CProfile, Protocol.CSetName,
            Protocol.CDiag, Protocol.CWeaponQuery
        };
        Check.Eq(14, client.Length, "14 client messages in v8");
        for (int i = 0; i < client.Length; i++)
            Check.Eq(i + 1, (int)client[i], "client id " + (i + 1) + " is flat with no holes");

        byte[] server =
        {
            Protocol.SHello, Protocol.SRoomList, Protocol.SJoinOk, Protocol.SJoinDeny,
            Protocol.SSnapshot, Protocol.SEvent, Protocol.SPong, Protocol.SProfile,
            Protocol.SServerInfo, Protocol.SLeft, Protocol.SNameOk, Protocol.SNameDeny,
            Protocol.SCorrect, Protocol.SPlayers, Protocol.SMapChange, Protocol.SMatchResult,
            Protocol.SWeaponState, Protocol.SVersionMismatch
        };
        Check.Eq(18, server.Length, "18 server messages in v8");
        for (int i = 0; i < server.Length; i++)
            Check.Eq(101 + i, (int)server[i], "server id " + (101 + i) + " is flat with no holes");

        byte[] events =
        {
            Protocol.EShot, Protocol.EDeath, Protocol.ERespawn, Protocol.EChat,
            Protocol.ERound, Protocol.EDamage, Protocol.EWeapon, Protocol.EBombState,
            Protocol.EGoal, Protocol.EJuggernaut, Protocol.EGunGameLevel, Protocol.EMinigame,
            Protocol.EDeathRunTrap, Protocol.EHunterState, Protocol.EScoreUpdate, Protocol.ESpray,
            Protocol.EMusic, Protocol.EVoteStart, Protocol.EVoice, Protocol.EVideo
        };
        Check.Eq(20, events.Length, "20 event kinds in v8");
        for (int i = 0; i < events.Length; i++)
            Check.Eq(i + 1, (int)events[i], "event kind " + (i + 1) + " is flat with no holes");

        // CInput did not grow: a stale client body is still recognisable by size.
        Check.Eq(22, Protocol.InputBodySize, "CInput body stays 22 bytes");
        Check.Eq(21, Protocol.LegacyInputBodySize, "the pre-v7 body stays 21 bytes");
        Check.Eq(4, Protocol.MaxStickers, "four sticker slots");
        Check.Eq(255, (int)Protocol.RoomListAllModes, "255 means every mode");

        // The button bits of the shared input layer. Crouch exists in the
        // 3.7.0 layer the bits come from but 5.0.5 has no crouch, so the bit
        // is reserved: the client never sets it and the server ignores it.
        Check.Eq(1, (int)Protocol.BtnJump, "jump bit");
        Check.Eq(2, (int)Protocol.BtnCrouch, "crouch bit stays reserved at 2");
        Check.Eq(4, (int)Protocol.BtnFire, "fire bit");
        Check.Eq(8, (int)Protocol.BtnReload, "reload bit");
    }

    private static void VersionRefusal()
    {
        (NetServer server, int port) = Program.StartBareServer("v8ver");
        try
        {
            Refuse(server, port, 7);
            Refuse(server, port, 9);
            Check.Eq(0, server.Rooms.PlayerCount, "a refused client never reaches a room");
        }
        finally
        {
            server.Stop();
        }
    }

    private static void Refuse(NetServer server, int port, int clientVersion)
    {
        EventBasedNetListener listener = new();
        NetPeer? peer = null;
        int? serverVersion = null;
        string? text = null;
        bool denied = false;
        listener.PeerConnectedEvent += p => peer = p;
        listener.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            NetDataReader r = new(reader.GetRemainingBytes());
            if (r.AvailableBytes < 1) return;
            byte type = r.GetByte();
            if (type == Protocol.SVersionMismatch)
            {
                serverVersion = r.GetInt();
                text = r.GetString();
            }
            else if (type == Protocol.SJoinDeny)
            {
                denied = true;
            }
        };

        NetManager net = new(listener) { UpdateTime = 15, AutoRecycle = true };
        try
        {
            net.Start();
            net.Connect("127.0.0.1", port, Protocol.ConnectionKey);
            float start = server.Now;
            while (peer == null && server.Now - start < 5f)
            {
                server.Poll();
                net.PollEvents();
                Thread.Sleep(5);
            }
            Check.True(peer != null, "a v" + clientVersion + " client reaches the transport");

            NetDataWriter w = new();
            w.Put(Protocol.CHello);
            w.Put(clientVersion);
            w.Put("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
            peer!.Send(w, DeliveryMethod.ReliableOrdered);

            start = server.Now;
            while (serverVersion == null && !denied && server.Now - start < 5f)
            {
                server.Poll();
                net.PollEvents();
                Thread.Sleep(5);
            }
            Check.True(serverVersion != null, "v" + clientVersion + " hello gets SVersionMismatch");
            Check.Eq(Protocol.Version, serverVersion!.Value, "the server version is on the wire");
            Check.True(text!.Contains("Обнови клиент", StringComparison.OrdinalIgnoreCase),
                "the text asks to update the client");
            Check.True(!denied, "a version mismatch is not a join deny");
        }
        finally
        {
            net.Stop();
        }
    }

    // --------------------------------------------------------------- players

    private static void PlayersCounts()
    {
        Check.Eq(0, ParseTrailer(Serialize(Array.Empty<Player>())).Count, "zero players write zero rows");

        Player solo = new() { Id = 7, Name = "solo", Level = 3, AccountKey = 77 };
        List<PlayerRow> one = ParseTrailer(Serialize(new[] { solo }));
        Check.Eq(1, one.Count, "one player, one row");
        Check.Eq(3, one[0].Level, "solo level");
        Check.Eq(77, one[0].Key, "solo account key");
        Check.Eq("", one[0].Clan, "solo has no clan");

        List<Player> twelve = new();
        for (int i = 1; i <= 12; i++)
        {
            twelve.Add(new Player
            {
                Id = i,
                Name = "p" + i,
                Level = i,
                AccountKey = 1000 + i,
                Head = i % 9,
                Body = (i + 1) % 9,
                Legs = (i + 2) % 9,
                Clan = i % 2 == 0 ? "C" + i : ""
            });
        }
        List<PlayerRow> rows = ParseTrailer(Serialize(twelve));
        Check.Eq(12, rows.Count, "twelve rows");
        for (int i = 0; i < 12; i++)
        {
            Check.Eq(i + 1, rows[i].Id, "row id order");
            Check.Eq(i + 1, rows[i].Level, "row level");
            Check.Eq(1001 + i, rows[i].Key, "row account key");
            Check.Eq((i + 1) % 9, rows[i].Head, "row head slot");
            Check.Eq((i + 2) % 9, rows[i].Body, "row body slot");
            Check.Eq((i + 3) % 9, rows[i].Legs, "row legs slot");
            Check.Eq((i + 1) % 2 == 0 ? "C" + (i + 1) : "", rows[i].Clan, "row clan");
        }
    }

    private readonly record struct PlayerRow(int Id, int Level, int Key, int Head, int Body, int Legs, string Clan);

    private static byte[] Serialize(ICollection<Player> players)
    {
        NetDataWriter w = new();
        Room.WritePlayers(w, players);
        return w.CopyData();
    }

    /// <summary>Reads a whole SPlayers packet and fails if anything is left over.</summary>
    private static List<PlayerRow> ParseTrailer(byte[] packet)
    {
        NetDataReader r = new(packet);
        Check.Eq((int)Protocol.SPlayers, (int)r.GetByte(), "message type");
        int count = r.GetByte();
        for (int i = 0; i < count; i++)
        {
            r.GetUShort();
            r.GetString();
            r.GetByte();
            r.GetByte();
            r.GetUShort();
            r.GetUShort();
        }
        Check.Eq(1, (int)r.GetByte(), "trailer version 1");
        List<PlayerRow> rows = new(count);
        for (int i = 0; i < count; i++)
        {
            int id = r.GetUShort();
            int level = r.GetByte();
            int key = r.GetInt();
            int head = r.GetByte();
            int body = r.GetByte();
            int legs = r.GetByte();
            string clan = r.GetString();
            rows.Add(new PlayerRow(id, level, key, head, body, legs, clan));
        }
        Check.Eq(0, r.AvailableBytes, "the whole packet is consumed");
        return rows;
    }

    // ------------------------------------------------------------------ join

    private static void JoinDenyCodes()
    {
        (NetServer server, int port) = Program.StartBareServer("v8deny");
        try
        {
            using TestClient owner = Joined(port, server, "v8deny-owner");
            owner.SendCreateRoom("DenyArena", "pw", GameMode.TeamDeathmatch, "Dust", 2, 0);
            (int roomId, _) = ReadJoinOk(owner, "owner joins its own room");

            using TestClient guest = Helloed(port, server, "v8deny-guest");
            guest.SendJoin(roomId, "wrong");
            Check.Eq((int)Protocol.DenyPassword, DenyCode(guest, "wrong password"), "wrong password code");
            guest.SendJoin(roomId, "pw");
            ReadJoinOk(guest, "guest joins with the right password");

            using TestClient third = Helloed(port, server, "v8deny-third");
            third.SendJoin(roomId, "pw");
            Check.Eq((int)Protocol.DenyRoomFull, DenyCode(third, "full room"), "room full code");

            using TestClient noName = new(port, server, "v8deny-noname");
            noName.WaitConnected();
            noName.Hello();
            noName.SendJoin(roomId, "pw");
            Check.Eq((int)Protocol.DenyNameRequired, DenyCode(noName, "no name"), "name required code");

            using TestClient nowhere = Helloed(port, server, "v8deny-nowhere");
            nowhere.SendJoin(987654, "");
            Check.Eq((int)Protocol.DenyOther, DenyCode(nowhere, "unknown room"), "generic code for an unknown room");
        }
        finally
        {
            server.Stop();
        }
    }

    private static int DenyCode(TestClient client, string what)
    {
        NetDataReader? deny = client.WaitFor(Protocol.SJoinDeny);
        Check.True(deny != null, what + ": no SJoinDeny");
        int code = deny!.GetByte();
        string text = deny.GetString();
        Check.True(text.Length > 0, what + ": the deny carries a readable text");
        Check.Eq(0, deny.AvailableBytes, what + ": the deny body is fully consumed");
        return code;
    }

    private static void JoinOkTailAndServerInfo()
    {
        (NetServer server, int port) = Program.StartBareServer("v8tail");
        try
        {
            using TestClient client = new(port, server, "v8tail");
            client.WaitConnected();
            client.Hello();

            NetDataReader? info = client.WaitFor(Protocol.SServerInfo);
            Check.True(info != null, "SServerInfo follows SHello");
            string name = info!.GetString();
            Check.True(name.Length > 0, "the server has a name");
            Check.Eq(Protocol.Version, info.GetInt(), "server info carries the protocol version");
            Check.Eq(30, (int)info.GetUShort(), "server info carries the tick rate");
            info.GetUShort(); // rooms
            info.GetUShort(); // players
            Check.True(info.GetUShort() >= 1, "server info carries the room limit");
            Check.True(info.GetLong() >= 0, "server info carries the uptime");
            Check.Eq(0, info.AvailableBytes, "SServerInfo body is fully consumed");

            client.SetName();
            client.SendCreateRoom("TailArena", "", GameMode.TeamDeathmatch, "Dust", 8, 0);
            (int roomId, int playerId) = ReadJoinOk(client, "join with a tail");
            Check.True(roomId > 0, "room id");
            Check.True(playerId > 0, "player id");
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>Reads one SJoinOk, checks the v8 tail and returns ids.</summary>
    private static (int RoomId, int PlayerId) ReadJoinOk(TestClient client, string what)
    {
        NetDataReader? ok = client.WaitFor(Protocol.SJoinOk);
        Check.True(ok != null, what + ": no SJoinOk");
        int playerId = ok!.GetUShort();
        int roomId = ok.GetInt();
        ok.GetByte();                     // mode
        string map = ok.GetString();
        Check.True(map.Length > 0, what + ": map name");
        Check.True(ok.GetString().Length > 0, what + ": map category");
        ok.GetByte();                     // team
        ok.GetFloat(); ok.GetFloat(); ok.GetFloat(); ok.GetFloat(); // spawn + yaw
        ok.GetByte();                     // tick rate
        ok.GetByte();                     // round state
        ok.GetByte();                     // max players
        ok.GetUShort(); ok.GetUShort();   // score
        ok.GetFloat();                    // round timer
        int onlyWeapon = ok.GetUShort();
        int head = ok.GetByte();
        int body = ok.GetByte();
        int legs = ok.GetByte();
        string clan = ok.GetString();
        Check.Eq(0, onlyWeapon, what + ": a TDM room has no Only weapon");
        Check.Eq(0, head, what + ": default head skin");
        Check.Eq(0, body, what + ": default body skin");
        Check.Eq(0, legs, what + ": default legs skin");
        Check.Eq("", clan, what + ": no clan on a fresh account");
        Check.Eq(0, ok.AvailableBytes, what + ": the SJoinOk body is fully consumed");
        return (roomId, playerId);
    }

    // ------------------------------------------------------------------ team

    private static void TeamSkins()
    {
        (NetServer server, int port) = Program.StartBareServer("v8team");
        try
        {
            using TestClient client = Joined(port, server, "v8team");
            client.SendCreateRoom("TeamArena", "", GameMode.TeamDeathmatch, "Dust", 8, 0);
            (int roomId, int playerId) = ReadJoinOk(client, "team join");
            // Drop the SPlayers that came with the join: the test wants the
            // packet the CTeam produces, not the pre-team one.
            client.Drain();

            client.SendTeam(2, 1, 2, 3);
            Player p = server.Rooms.Get(roomId)!.Players[playerId];
            WaitUntil(client, () => p.Head == 1 && p.Body == 2 && p.Legs == 3, 3f,
                "the three skin slots are applied");
            List<PlayerRow> rows = ParsePlayers(client, playerId);
            Check.Eq(1, rows[0].Head, "head slot on the wire");
            Check.Eq(2, rows[0].Body, "body slot on the wire");
            Check.Eq(3, rows[0].Legs, "legs slot on the wire");

            // 99 is the client-only zombie look: a modified client must not
            // paint a live body with a sprite the atlas does not have.
            client.SendTeam(2, 99, 2, 3);
            client.PumpFor(0.3f);
            Check.Eq(1, p.Head, "an invalid head refuses the whole CTeam");
            Check.Eq(2, p.Body, "body stays as it was");
            Check.Eq(3, p.Legs, "legs stay as it was");

            client.SendTeam(2, 1, 2, 12);
            client.PumpFor(0.3f);
            Check.Eq(3, p.Legs, "an out-of-range legs slot refuses the whole CTeam");
        }
        finally
        {
            server.Stop();
        }
    }

    // --------------------------------------------------------------- stickers

    private static void WeaponStickers()
    {
        (NetServer server, int port) = Program.StartBareServer("v8stick");
        try
        {
            using TestClient client = Joined(port, server, "v8stick");
            client.SendCreateRoom("StickArena", "", GameMode.TeamDeathmatch, "Dust", 8, 0);
            (int roomId, int playerId) = ReadJoinOk(client, "sticker join");
            Player p = server.Rooms.Get(roomId)!.Players[playerId];
            Check.True(p.Alive, "a TDM player is alive and may pick a weapon");

            client.SendSelectWeapon(1, (ushort)Room.PistolId, 0, (1, 0), (2, 44));
            WaitUntil(client, () => p.StickerCount == 2, 3f, "two sticker pairs are stored");
            Check.Eq(1, (int)p.StickerPairs[0], "slot 1");
            Check.Eq(0, (int)p.StickerPairs[1], "sticker 0");
            Check.Eq(2, (int)p.StickerPairs[2], "slot 2");
            Check.Eq(44, (int)p.StickerPairs[3], "sticker 44");

            // The same slot twice is not a sticker set the client can build.
            client.SendSelectWeapon(1, (ushort)Room.PistolId, 0, (1, 5), (1, 6));
            client.PumpFor(0.3f);
            Check.Eq(2, p.StickerCount, "a repeated slot refuses the whole set");

            // Five pairs is one more than the four popup slots the client has,
            // and it must not be trimmed to four.
            int rifleSlot = 2;
            int before = p.WeaponIds[rifleSlot];
            client.SendSelectWeapon((byte)rifleSlot, (ushort)Room.RifleId, 0,
                (1, 0), (2, 1), (3, 2), (4, 3), (1, 4));
            client.PumpFor(0.3f);
            Check.Eq(2, p.StickerCount, "five pairs are refused, not trimmed");
            Check.Eq(before, p.WeaponIds[rifleSlot], "and the weapon in the same request stays as it was");

            // A sticker id the catalogue does not have.
            client.SendSelectWeapon(1, (ushort)Room.PistolId, 0, (1, 250));
            client.PumpFor(0.3f);
            Check.Eq(2, p.StickerCount, "an unknown sticker refuses the whole set");
        }
        finally
        {
            server.Stop();
        }
    }

    // ------------------------------------------------------------- room list

    private static void RoomListFilter()
    {
        (NetServer server, int port) = Program.StartBareServer("v8list");
        try
        {
            using TestClient tdm = Joined(port, server, "v8list-tdm");
            tdm.SendCreateRoom("TdmRoom", "", GameMode.TeamDeathmatch, "Dust", 8, 5);
            (int tdmRoom, _) = ReadJoinOk(tdm, "tdm room");

            // v8 rooms are TDM/Zombie on the wire; the test map is a TDM map,
            // so the second mode comes through the same RoomManager API that
            // the server itself uses.
            Room? classicRoom = server.Rooms.Create("ClassicRoom", "", GameMode.Classic, "Dust", 8, server.Now);
            Check.True(classicRoom != null, "a Classic room on a whitelisted map is created");

            List<(int Id, int Mode, int OnlyWeapon)> all = ReadRoomList(tdm, Protocol.RoomListAllModes, 2);
            Check.True(all.Exists(r => r.Id == tdmRoom), "all-modes list has the TDM room");
            Check.True(all.Exists(r => r.Id == classicRoom!.Id), "all-modes list has the Classic room");
            Check.Eq(0, all.Find(r => r.Id == tdmRoom).OnlyWeapon,
                "a weapon sent for a TDM room is dropped: only Only mode uses it");

            List<(int Id, int Mode, int OnlyWeapon)> onlyTdm =
                ReadRoomList(tdm, (byte)GameMode.TeamDeathmatch, 1);
            Check.Eq(tdmRoom, onlyTdm[0].Id, "the TDM filter returns the TDM room");
            Check.Eq((int)GameMode.TeamDeathmatch, onlyTdm[0].Mode, "and nothing else");

            List<(int Id, int Mode, int OnlyWeapon)> onlyClassic =
                ReadRoomList(tdm, (byte)GameMode.Classic, 1);
            Check.Eq(classicRoom!.Id, onlyClassic[0].Id, "the Classic filter returns the Classic room");
            Check.Eq((int)GameMode.Classic, onlyClassic[0].Mode, "and nothing else");

            List<(int Id, int Mode, int OnlyWeapon)> noZombie =
                ReadRoomList(tdm, (byte)GameMode.ZombieSurvival, 0);
            Check.Eq(0, noZombie.Count, "a mode with no rooms returns an empty list");
        }
        finally
        {
            server.Stop();
        }
    }

    private static List<(int Id, int Mode, int OnlyWeapon)> ReadRoomList(TestClient client, byte filter, int expected)
    {
        client.SendRoomList(filter);
        NetDataReader? list = client.WaitFor(Protocol.SRoomList);
        Check.True(list != null, "SRoomList for filter " + filter);
        int count = list!.GetUShort();
        Check.Eq(expected, count, "room count for filter " + filter);
        List<(int Id, int Mode, int OnlyWeapon)> rooms = new(count);
        for (int i = 0; i < count; i++)
        {
            int id = list.GetInt();
            list.GetString();  // name
            int mode = list.GetByte();
            list.GetString();  // map
            list.GetByte();    // players
            list.GetByte();    // max
            list.GetBool();    // password
            list.GetByte();    // state
            int onlyWeapon = list.GetUShort();
            rooms.Add((id, mode, onlyWeapon));
        }
        Check.Eq(0, list.AvailableBytes, "SRoomList body is fully consumed");
        return rooms;
    }

    // ----------------------------------------------------------- match result

    private static void MatchResultAfterLeave()
    {
        (NetServer server, int port) = Program.StartBareServer("v8match");
        try
        {
            using TestClient client = Joined(port, server, "v8match");
            client.SendCreateRoom("MatchArena", "", GameMode.TeamDeathmatch, "Dust", 8, 0);
            (int roomId, int playerId) = ReadJoinOk(client, "match join");
            server.Rooms.Get(roomId)!.Players[playerId].Kills = 3;

            client.Leave();
            NetDataReader? result = client.WaitFor(Protocol.SMatchResult);
            Check.True(result != null, "SMatchResult after a leave with something to report");
            Check.Eq(3, result!.GetInt(), "kills on the result screen");
            result.GetInt(); // deaths
            result.GetInt(); // headshots
            result.GetLong(); // money
            result.GetLong(); // xp
            Check.Eq((int)GameMode.TeamDeathmatch, (int)result.GetByte(), "the result names the mode");
            Check.Eq(0, result.AvailableBytes, "SMatchResult body is fully consumed");
        }
        finally
        {
            server.Stop();
        }
    }

    // --------------------------------------------------------------- weapons

    private static void WeaponIdFitsByte()
    {
        Check.True(Weapons.All.Length > 0, "the weapon table is not empty");
        foreach (WeaponInfo weapon in Weapons.All)
        {
            Check.True(weapon.Id > 0, "weapon id " + weapon.Id + " is positive");
            Check.True(weapon.Id <= byte.MaxValue,
                "weapon id " + weapon.Id + " fits the byte the client puts on the wire");
            int slot = weapon.Class switch
            {
                WeaponClass.Knife => 0,
                WeaponClass.Pistol => 1,
                _ => 2
            };
            Check.True(Weapons.FitsSlot(weapon.Id, slot, out _),
                "weapon " + weapon.Id + " fits its own slot " + slot);
        }
        for (int slot = 0; slot < 3; slot++)
        {
            Check.True(Weapons.FitsSlot(Room.SlotDefaults[slot], slot, out _),
                "slot default " + Room.SlotDefaults[slot] + " is a real weapon");
        }
    }

    // --------------------------------------------------------------- helpers

    private static TestClient Helloed(int port, NetServer server, string tag)
    {
        TestClient client = new(port, server, tag);
        client.WaitConnected();
        client.Hello();
        client.SetName();
        return client;
    }

    private static TestClient Joined(int port, NetServer server, string tag) => Helloed(port, server, tag);

    private static void WaitUntil(TestClient client, Func<bool> condition, float seconds, string what)
    {
        long until = Environment.TickCount64 + (long)(seconds * 1000);
        while (Environment.TickCount64 < until)
        {
            client.Pump();
            if (condition()) return;
            Thread.Sleep(10);
        }
        Check.True(condition(), what);
    }

    /// <summary>The next SPlayers packet, parsed, with the row of one player checked to exist.</summary>
    private static List<PlayerRow> ParsePlayers(TestClient client, int playerId)
    {
        NetDataReader? players = client.WaitFor(Protocol.SPlayers);
        Check.True(players != null, "SPlayers after CTeam");
        int rowsCount = players!.GetByte();
        for (int i = 0; i < rowsCount; i++)
        {
            players.GetUShort();
            players.GetString();
            players.GetByte();
            players.GetByte();
            players.GetUShort();
            players.GetUShort();
        }
        Check.Eq(1, (int)players.GetByte(), "trailer version 1");
        List<PlayerRow> rows = new(rowsCount);
        for (int i = 0; i < rowsCount; i++)
        {
            int id = players.GetUShort();
            int level = players.GetByte();
            int key = players.GetInt();
            int headSkin = players.GetByte();
            int body = players.GetByte();
            int legs = players.GetByte();
            string clan = players.GetString();
            rows.Add(new PlayerRow(id, level, key, headSkin, body, legs, clan));
        }
        Check.Eq(0, players.AvailableBytes, "SPlayers body is fully consumed");
        Check.True(rows.Exists(r => r.Id == playerId), "the player row is present");
        return rows;
    }
}
