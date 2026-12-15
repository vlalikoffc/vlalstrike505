using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// F5.4 B-3: scripted client against a real running server, not an in-process
/// one. It speaks the v8 wire (CHello -> CRoomList/CJoinRoom -> CInput), holds
/// the trigger and aims at the closest living enemy from SSnapshot, then prints
/// what came back (EShot/EDamage/EDeath/EScoreUpdate/SWeaponState).
///
/// The server log is the other half of the proof: with --diag every bot traces
/// "damage target=.. attacker=.." and "death .. -> ..", so an authoritative
/// hit is visible there with this client's player id as the attacker.
/// </summary>
internal static class LiveShot
{
    private sealed class Body
    {
        public int Id;
        public int Team;
        public bool Alive;
        public Vector3 Feet;
        public int Health;
    }

    public static int Run(string[] args)
    {
        string host = "127.0.0.1";
        int port = 14895;
        float seconds = 20f;
        string name = "f54b-live";
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--host" when i + 1 < args.Length: host = args[++i]; break;
                case "--port" when i + 1 < args.Length: port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--seconds" when i + 1 < args.Length:
                    seconds = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--name" when i + 1 < args.Length: name = args[++i]; break;
            }
        }

        string token = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes("vlalstrike-test:" + name))).ToLowerInvariant();

        EventBasedNetListener listener = new();
        List<byte[]> inbox = new();
        NetPeer? peer = null;
        listener.PeerConnectedEvent += p => peer = p;
        listener.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            byte[] data = reader.GetRemainingBytes();
            if (data.Length > 0) lock (inbox) inbox.Add(data);
        };

        NetManager net = new(listener) { UpdateTime = 15, AutoRecycle = true, ReconnectDelay = 500 };
        net.Start();
        net.Connect(host, port, Protocol.ConnectionKey);

        long deadline = Environment.TickCount64 + 5000;
        while (peer == null && Environment.TickCount64 < deadline)
        {
            net.PollEvents();
            Thread.Sleep(10);
        }
        if (peer == null)
        {
            Console.WriteLine($"[live] FAIL cannot connect to {host}:{port}");
            net.Stop();
            return 1;
        }

        void Send(NetDataWriter w) => peer.Send(w, DeliveryMethod.ReliableOrdered);

        // ---- handshake -----------------------------------------------------
        NetDataWriter hello = new();
        hello.Put(Protocol.CHello);
        hello.Put(Protocol.Version);
        hello.Put(token);
        Send(hello);
        Pump(net, 250);

        NetDataWriter setName = new();
        setName.Put(Protocol.CSetName);
        setName.Put(name);
        Send(setName);

        // ---- room list: pick a room that already has bodies in it ----------
        NetDataWriter list = new();
        list.Put(Protocol.CRoomList);
        list.Put(Protocol.RoomListAllModes);
        Send(list);

        int roomId = -1;
        int fallbackRoom = -1;
        long listUntil = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < listUntil && roomId < 0)
        {
            Pump(net, 20);
            foreach (byte[] data in TakeAll(inbox))
            {
                NetDataReader r = new(data);
                if (r.AvailableBytes < 1 || r.GetByte() != Protocol.SRoomList) continue;
                int count = r.GetUShort();
                for (int i = 0; i < count; i++)
                {
                    int id = r.GetInt();
                    r.GetString(); // name
                    int mode = r.GetByte();
                    r.GetString(); // map
                    int players = r.GetByte();
                    r.GetByte();   // max
                    bool password = r.GetBool();
                    r.GetByte();   // state
                    r.GetUShort(); // only weapon
                    if (password) continue;
                    if (fallbackRoom < 0) fallbackRoom = id;
                    if (mode == (int)GameMode.TeamDeathmatch && players > 0) roomId = id;
                }
            }
        }
        if (roomId < 0) roomId = fallbackRoom;
        if (roomId < 0)
        {
            Console.WriteLine("[live] FAIL no room to join");
            net.Stop();
            return 1;
        }

        NetDataWriter join = new();
        join.Put(Protocol.CJoinRoom);
        join.Put(roomId);
        join.Put("");
        Send(join);

        int self = -1;
        long joinUntil = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < joinUntil && self < 0)
        {
            Pump(net, 20);
            foreach (byte[] data in TakeAll(inbox))
            {
                NetDataReader r = new(data);
                if (r.AvailableBytes < 1) continue;
                byte type = r.GetByte();
                if (type == Protocol.SJoinDeny)
                {
                    Console.WriteLine($"[live] FAIL join denied code={r.GetByte()} {r.GetString()}");
                    net.Stop();
                    return 1;
                }
                if (type != Protocol.SJoinOk) continue;
                self = r.GetUShort();
            }
        }
        if (self < 0)
        {
            Console.WriteLine("[live] FAIL no SJoinOk");
            net.Stop();
            return 1;
        }

        // ---- wait for the first spawn: SelectWeapon refuses a dead player ----
        long spawnUntil = Environment.TickCount64 + 4000;
        while (Environment.TickCount64 < spawnUntil)
        {
            Pump(net, 20);
            bool spawned = false;
            foreach (byte[] data in TakeAll(inbox))
            {
                NetDataReader r = new(data);
                if (r.AvailableBytes < 1) continue;
                byte type = r.GetByte();
                if (type == Protocol.SWeaponState) spawned = true;
                else if (type == Protocol.SEvent && r.AvailableBytes >= 1 &&
                         r.GetByte() == Protocol.EWeapon) spawned = true;
            }
            if (spawned) break;
        }

        // ---- one weapon, chosen through the real CSelectWeapon -------------
        NetDataWriter select = new();
        select.Put(Protocol.CSelectWeapon);
        select.Put((byte)2);
        select.Put((ushort)1); // AK-47
        select.Put((ushort)0);
        select.Put((byte)0);
        Send(select);

        // The server answers an accepted select with EWeapon; without this
        // line a refused select would silently fall back to the spawn gun.
        bool applied = false;
        long selUntil = Environment.TickCount64 + 2000;
        while (!applied && Environment.TickCount64 < selUntil)
        {
            Pump(net, 20);
            foreach (byte[] data in TakeAll(inbox))
            {
                NetDataReader r = new(data);
                if (r.AvailableBytes < 1) continue;
                byte type = r.GetByte();
                if (type != Protocol.SEvent || r.AvailableBytes < 1) continue;
                if (r.GetByte() != Protocol.EWeapon) continue;
                int slot = r.GetByte();
                int id = r.GetUShort();
                if (slot == 2 && id == 1) applied = true;
            }
        }
        Console.WriteLine($"[live] select AK slot=2 applied={applied}");

        Console.WriteLine($"[live] connected {host}:{port} name={name} player=#{self} room={roomId} seconds={seconds}");

        // ---- hold the trigger and read what the server says ----------------
        Dictionary<int, Body> bodies = new();
        int snapshots = 0, myShots = 0, myHits = 0, myKills = 0, scoreEvents = 0, weaponStates = 0;
        long totalDamage = 0;
        ulong seq = 1;
        float yaw = 0f, pitch = 0f;

        long start = Environment.TickCount64;
        long nextInput = start;
        long nextQuery = start + 500;
        long until = start + (long)(seconds * 1000f);

        while (Environment.TickCount64 < until)
        {
            net.PollEvents();
            long nowMs = Environment.TickCount64;

            foreach (byte[] data in TakeAll(inbox))
            {
                NetDataReader r = new(data);
                if (r.AvailableBytes < 1) continue;
                byte type = r.GetByte();
                if (type == Protocol.SSnapshot)
                {
                    ReadSnapshot(r, bodies);
                    snapshots++;
                    if (snapshots == 60 && bodies.TryGetValue(self, out Body? mine))
                    {
                        int enemies = 0;
                        foreach (Body b in bodies.Values)
                            if (b.Id != self && b.Alive && b.Team != mine.Team) enemies++;
                        Console.WriteLine($"[live] me team={mine.Team} alive={mine.Alive} " +
                                          $"hp={mine.Health} bodies={bodies.Count} enemies={enemies}");
                    }
                    continue;
                }
                if (type == Protocol.SWeaponState)
                {
                    weaponStates++;
                    if (weaponStates == 1)
                        Console.WriteLine($"[live] SWeaponState slot={r.GetByte()} mag={r.GetUShort()} " +
                                          $"reserve={r.GetUShort()}");
                    continue;
                }
                if (type != Protocol.SEvent || r.AvailableBytes < 1) continue;
                byte kind = r.GetByte();
                if (kind == Protocol.EShot)
                {
                    int shooter = r.GetUShort();
                    r.GetByte();
                    for (int i = 0; i < 9; i++) r.GetFloat();
                    int hitId = r.GetUShort();
                    bool hit = r.GetByte() != 0;
                    r.GetByte();
                    int shotWeapon = r.GetUShort();
                    if (shooter == self)
                    {
                        myShots++;
                        if (myShots <= 3)
                            Console.WriteLine($"[live] EShot mine hit={hit} target=#{hitId} weapon={shotWeapon}");
                    }
                    continue;
                }
                if (kind == Protocol.EDamage)
                {
                    int target = r.GetUShort();
                    int attacker = r.GetUShort();
                    int amount = r.GetUShort();
                    int hp = r.GetUShort();
                    if (attacker == self)
                    {
                        myHits++;
                        totalDamage += amount;
                        if (myHits <= 5)
                            Console.WriteLine($"[live] EDamage mine target=#{target} dmg={amount} hp={hp}");
                    }
                    continue;
                }
                if (kind == Protocol.EDeath)
                {
                    int victim = r.GetUShort();
                    r.GetString();
                    r.GetByte();
                    int killer = r.GetUShort();
                    if (killer == self)
                    {
                        myKills++;
                        Console.WriteLine($"[live] EDeath killed=#{victim} by=#{killer}");
                    }
                    continue;
                }
                if (kind == Protocol.EWeapon)
                {
                    int who = r.GetUShort();
                    int wslot = r.GetByte();
                    int wid = r.GetUShort();
                    if (who == self)
                        Console.WriteLine($"[live] EWeapon mine slot={wslot} id={wid}");
                    continue;
                }
                if (kind == Protocol.EScoreUpdate)
                {
                    int max = r.GetByte();
                    int blue = r.GetByte();
                    int red = r.GetByte();
                    scoreEvents++;
                    if (scoreEvents <= 3)
                        Console.WriteLine($"[live] EScoreUpdate max={max} blue={blue} red={red}");
                }
            }

            if (nowMs >= nextInput)
            {
                nextInput = nowMs + 33;
                if (bodies.TryGetValue(self, out Body? me) && me.Alive)
                {
                    if (TryAim(bodies, me, out float wantYaw, out float wantPitch))
                    {
                        yaw = wantYaw;
                        pitch = wantPitch;
                    }
                    NetDataWriter input = new();
                    input.Put(Protocol.CInput);
                    input.Put((uint)seq++);
                    input.Put((byte)2); // 2 ticks of 1/60 s, like the real client
                    input.Put(0f);
                    input.Put(0f);
                    input.Put(yaw);
                    input.Put(pitch);
                    input.Put(Protocol.BtnFire);
                    Send(input);
                }
                else
                {
                    NetDataWriter idle = new();
                    idle.Put(Protocol.CInput);
                    idle.Put((uint)seq++);
                    idle.Put((byte)2);
                    idle.Put(0f);
                    idle.Put(0f);
                    idle.Put(yaw);
                    idle.Put(pitch);
                    idle.Put((byte)0);
                    Send(idle);
                }
            }

            if (nowMs >= nextQuery)
            {
                nextQuery = nowMs + 500;
                NetDataWriter q = new();
                q.Put(Protocol.CWeaponQuery);
                Send(q);
            }

            Thread.Sleep(1);
        }

        Pump(net, 200);
        Console.WriteLine($"[live] snapshots={snapshots} myShots={myShots} myHits={myHits} " +
                          $"myKills={myKills} myDamage={totalDamage} scoreEvents={scoreEvents} " +
                          $"weaponStates={weaponStates}");
        net.Stop();

        bool ok = snapshots > 0 && myShots > 0 && myHits > 0;
        Console.WriteLine(ok ? "[live] PASS server counted this client's shots and hits"
                             : "[live] FAIL no authoritative shot came back");
        return ok ? 0 : 1;
    }

    private static void Pump(NetManager net, int milliseconds)
    {
        long until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            net.PollEvents();
            Thread.Sleep(1);
        }
    }

    private static List<byte[]> TakeAll(List<byte[]> inbox)
    {
        lock (inbox)
        {
            List<byte[]> copy = new(inbox);
            inbox.Clear();
            return copy;
        }
    }

    private static void ReadSnapshot(NetDataReader r, Dictionary<int, Body> bodies)
    {
        if (r.AvailableBytes < 4 + 4 + 1 + 2 + 2 + 4 + 1) return;
        r.GetInt();    // server tick
        r.GetFloat();  // server time
        r.GetByte();   // round state
        r.GetUShort(); // score blue
        r.GetUShort(); // score red
        r.GetFloat();  // round timer
        int count = r.GetByte();
        for (int i = 0; i < count; i++)
        {
            if (r.AvailableBytes < 2 + 1 + 1 + 12 + 8 + 2 + 1 + 2 + 2 + 2 + 2 + 3) return;
            int id = r.GetUShort();
            byte flags = r.GetByte();
            int team = r.GetByte();
            float x = r.GetFloat();
            float y = r.GetFloat();
            float z = r.GetFloat();
            r.GetFloat(); // yaw
            r.GetFloat(); // pitch
            int health = r.GetUShort();
            r.GetByte();   // slot
            r.GetUShort(); // weapon id
            r.GetUShort(); // weapon skin
            r.GetUShort(); // kills
            r.GetUShort(); // deaths
            r.GetByte();   // head skin
            r.GetByte();   // body skin
            r.GetByte();   // legs skin
            bodies[id] = new Body
            {
                Id = id,
                Team = team,
                Alive = (flags & 1) != 0,
                Feet = new Vector3(x, y, z),
                Health = health,
            };
        }
    }

    /// <summary>Aim at the chest of the closest living enemy, in the server's
    /// angle convention: yaw around +Z, positive pitch looks down.</summary>
    private static bool TryAim(Dictionary<int, Body> bodies, Body me, out float yaw, out float pitch)
    {
        yaw = 0f;
        pitch = 0f;
        Body? best = null;
        float bestDistance = float.MaxValue;
        foreach (Body other in bodies.Values)
        {
            if (other.Id == me.Id || !other.Alive || other.Health <= 0) continue;
            if (other.Team == me.Team) continue;
            float distance = Vector3.Distance(other.Feet, me.Feet);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = other;
        }
        if (best == null) return false;

        Vector3 eye = me.Feet + new Vector3(0f, 1.62f, 0f);
        Vector3 chest = best.Feet + new Vector3(0f, 1.1f, 0f);
        Vector3 delta = chest - eye;
        float horizontal = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
        yaw = MathF.Atan2(delta.X, delta.Z) * 180f / MathF.PI;
        pitch = MathF.Atan2(-delta.Y, horizontal) * 180f / MathF.PI;
        return true;
    }
}
