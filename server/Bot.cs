using System.Diagnostics;
using System.Net;
using System.Numerics;
using LiteNetLib;
using LiteNetLib.Utils;

namespace VlalStrike.Server;

public static class Bot
{
    private const float Rad2Deg = 180f / MathF.PI;
    public static double PathMs;
    public static long PathCalls;
    public static int PathFails;

    // A0: counters for tuning. Off by default, set by --diag or
    // VLAL_BOT_DIAG=1. With Diag off very little is paid in the hot path.
    public static bool Diag;

    /// <summary>Per-client chatter: only with --diag, otherwise 120 bots flood the log.</summary>
    internal static void Trace(string line)
    {
        if (Diag) Console.WriteLine(line);
    }

    private sealed class Shared
    {
        public int RoomId;
        public MapRules? Rules;
        public readonly Dictionary<string, MapData> Maps = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, NavMesh> Navs = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<RoomEntry> Rooms = new();
        public float RoomsAt;
        public int RoomsVersion;
    }

    private readonly record struct RoomEntry(
        int Id, string Name, byte Mode, string Map, int Players, int Max, bool HasPassword, byte State);

    private sealed class BotClient
    {
        public readonly NetManager Net;
        public readonly EventBasedNetListener Listener;
        public NetPeer? Peer;
        public string Name = "";
        public string Token = "";
        public readonly Shared Shared;
        public int JoinedRoomId;
        public ushort MyId;
        public byte MyTeam;
        public bool Zombie;
        public byte Mode;
        public byte RoundPhase;
        public byte JoinedMode;
        public string JoinedMap = "";
        public Vector3 MyPos;
        public bool Joined;
        public uint Seq;
        public float LastInputSentAt;
        public int SnapshotCount;
        public int CreateRoom = -1;
        public int JoinRoom = -1;
        public string RequestedMap = "Office";
        public string CreateRoomName = "";
        public bool Auto;
        public int DesiredRoom = -1;
        public bool AutoCreatedRoom;
        public string Host = "127.0.0.1";
        public int Port = 14883;
        public float NextConnectAt;
        public bool NetStarted;
        public float JoinedAt;
        public float LastRoomListAt;
        public float ClockNow;
        public float LastPingAt;
        public float Yaw;
        public float Pitch;
        public bool CanFire;
        public bool Move;
        public bool Aim;
        public float LastJoinTry;
        public readonly Dictionary<int, (Vector3 Pos, byte Team, bool Alive)> Targets = new();

        // AI state
        public readonly Random Rng;
        public readonly int AccountIndex;
        public BotSkillProfile Skill;
        public BotCareer Career;
        public readonly BotMemory BrainMemory = new();
        public int MyLevel;
        public readonly Dictionary<int, int> PlayerLevels = new();
        public readonly Dictionary<int, int> PlayerAccountKeys = new();
        /// <summary>Character skin per player id from the SPlayers trailer.</summary>
        public readonly Dictionary<int, int> PlayerSkins = new();
        public readonly Dictionary<int, int> PlayerSkinsBody = new();
        public readonly Dictionary<int, int> PlayerSkinsLegs = new();
        /// <summary>Clan tag per player id from the SPlayers trailer.</summary>
        public readonly Dictionary<int, string> PlayerClans = new();
        /// <summary>Three character-skin slots this bot sends with CTeam.</summary>
        public int SkinHead;
        public int SkinBody;
        public int SkinLegs;
        public MapData? Map;
        public NavMesh? Nav;
        public readonly List<Vector3> Path = new();
        public readonly List<bool> PathJumps = new();
        public readonly List<byte> PathKinds = new();
        public bool PathClimbing;
        public Vector3 PathClimbTarget;
        public float PathClimbPitch;
        // Маршрут закончился в ближайшей достижимой к цели точке: сама цель
        // за односторонним дропом/на другом острове. Признак нужен, чтобы не
        // считать такую цель достигнутой и не лезть в стену по прямой.
        public bool PathNearest;
        public float AimSkill;
        public float ReactionTime;
        public float NextScanAt;
        public float ScanYaw;
        public int PathIndex;
        public float PathAt;
        public Vector3 PathGoal;
        public float NextPathAt;
        public readonly List<int> FitCache = new();
        public Vector3 Goal;
        public bool HasGoal;
        public float GoalAt;
        public float NextInputAt;
        public float LastAiAt;
        public float NextThinkAt;
        public bool OutFire;
        public bool OutJump;
        public Vector3 OutWish;
        public double AiMs;
        public int AiCalls;
        public float NextStuckAt;
        public Vector3 StuckPos;
        public int Stuck;
        public float NextJumpAt;
        public bool JumpQueued;
        public bool PathJumpWaiting;
        public bool JumpForPath;
        public bool WasClimbing;
        public float NextClimbLogAt;
        public int TargetId = -1;
        public float LastTargetSeenAt = -100f;
        public float AcquiredAt;
        public bool ShotLogged;
        public double ReactMs;
        public long ReactCount;
        public bool Firing;
        public float FireUntil;
        public float NextBurstAt;

        // A2: the fighting half of the AI runs on the 30 Hz input tick.
        // ReactionAt is the first input frame the enemy was really visible
        // plus ReactionTime, so the delay no longer quantises to the 10 Hz
        // planner tick. The Visible* cache is what the planner reads.
        public float ReactionAt;
        public float LastCombatAt;
        public float LastVisibleAt = -100f;
        public Vector3 VisiblePos;
        public float VisibleDist;
        public float VisibleYaw;
        public float VisiblePitch;
        public bool HasEngaged;
        public bool SuppressHoldActive;
        public double CombatMs;
        public int CombatCalls;

        // A0 diagnostics: fire/silence while a target is visible, idle wish in
        // combat, largest yaw step per 30 Hz tick and raw reaction samples.
        public float DiagAt = -1f;
        public float DiagVisibleTime;
        public float DiagFireTime;
        public float DiagZeroTime;
        public float DiagMaxSilence;
        public float DiagSilenceStart = -1f;
        public float DiagMaxYaw;
        public float DiagPrevYaw;
        public bool DiagHasPrevYaw;
        public readonly List<float> DiagReact = new();
        public float AimJitterYaw;
        public float AimJitterPitch;
        public float NextJitterAt;
        public int StrafeDir = 1;
        public float NextStrafeAt;
        public float NextPushAt;
        public float PushUntil;
        public float NextWeaponAt;
        public int WeaponSlot = 2;
        public int WeaponId = 12;
        public int WeaponSkinId = 0;
        public Vector3 HeldWish;
        public float NextDecisionAt;
        public float NextWalkAt;
        public float WalkUntil;
        public float NextFleeGoalAt;
        public Vector3 LastThreat;
        public float LastThreatAt;
        public bool HasLastThreat;
        public float NextRepathAt;
        public float CampUntil;
        public bool GoalIsClimb;
        public int JumpIndex = -1;
        public bool DefenseGoal;
        public bool CampSet;
        public bool CampReached;
        public int CampRank = -1;
        public int CampNode = -1;
        public Vector3 CampPos;
        public readonly HashSet<int> BadCamps = new();
        public float NextCampTryAt;
        public float NextPeekAt;
        public Vector3 TravelFrom;
        public float TravelAt;
        public float Traveled;
        public int Jumps;
        public int Inputs;
        public int StuckEvents;
        public int StuckStreak;
        public int CircleEvents;

        // Own state from snapshots (health/reload/grounded are already in
        // the packet, bots simply ignored them).
        public float MyHealth = 100f;
        public float MyMaxHealth = 100f;
        public bool MyReloading;
        public bool MyGrounded;
        public bool MyAlive = true;

        // Оружие по CWeaponQuery/SWeaponState (5 Гц). Бот остаётся обычным
        // клиентом: патроны и таймер перезарядки приходят пакетом, а не из
        // объектов Room.
        public int WpnSlot = 2;
        public int WpnMag;
        public int WpnReserve;
        public int WpnMagMax = 1;
        public bool WpnReloading;
        public int WpnReloadEndMs;
        public int WpnWeaponId;
        public bool WpnStateValid;
        public float NextWeaponQueryAt;
        public float LastWeaponSwitchAt = -100f;
        public bool ReloadRequested;
        public float ReloadRequestedAt;
        public float NextReloadAt;
        public bool WantPrimary;
        public int Reloads;
        public int DrySwitches;
        public int CoverReloads;

        // Gunshot hearing. The server already broadcasts EShot to everyone,
        // so no protocol change is needed.
        public bool HasSound;
        public Vector3 SoundPos;
        public Vector3 SoundAim;
        public float SoundAt = -100f;
        public int SoundShooter = -1;
        public bool SoundAimReady;
        public float NextSoundCalcAt;

        // Short-term enemy memory: last seen position and time.
        public readonly Dictionary<int, (Vector3 Pos, float At)> Memory = new();
        public Vector3 InvestigatePos;
        public float InvestigateUntil;
        public int InvestigateId = -1;
        public float NextInvestigateAt;

        // Who killed us and where. Used after respawn to check that angle.
        public int KillerId = -1;
        public Vector3 DeathPos;
        public float KilledAt = -100f;

        // First-shot aim error that decays over ~0.7 s.
        public float AimErrorYaw;
        public float AimErrorPitch;
        public float AimErrorUntil;
        // A4: ramp the first-shot error in over a few frames and give every
        // bot its own breathing sway.
        public float AimErrorStart;
        public float BreathFreq = 1f;
        public float BreathPhase;

        // A1: last aim point where the enemy was really visible. Lets a burst
        // finish when line of sight blinks for a frame or two.
        public float LastAimYaw;
        public float LastAimPitch;
        public bool LastAimValid;

        // Circling / ledge / cover state.
        public float NextPosSampleAt;
        public readonly List<Vector3> RecentPositions = new();
        public float AvoidUntil;
        public int AvoidSide = 1;
        public float NextCoverAt;
        public float CoverUntil;
        public float NextGoalRetryAt;

        // Match-long memory of every enemy: last seen/heard position, their
        // last shots and where they died. It survives our own deaths and
        // round changes; only a new map or a new match clears it.
        public sealed class EnemyRecord
        {
            public Vector3 LastPos;
            public Vector3 Velocity;
            public float LastSeenAt = -100f;
            public float LastHeardAt = -100f;
            public float LastShotAt = -100f;
            public Vector3 LastShotPos;
            public Vector3 LastShotDir;
            public int Shots;
            public bool Dead;
            public float DeadAt = -100f;
            public readonly List<(Vector3 Pos, float At)> Trail = new();
        }

        public readonly Dictionary<int, EnemyRecord> EnemyMemory = new();
        public readonly HashSet<int> VisibleNow = new();
        public bool HasVisibleTarget;
        public int VisibleTargetId = -1;
        public float NextMemoryCheckAt;
        public int LastMemoryLeadId = -1;
        public float LastMemoryLeadAt = -100f;

        // Per-match character. Two bots with the same gun should still play
        // differently: one pushes, one waits, one keeps taking the long way.
        public float Aggression;
        public float Patience;
        public float Curiosity;
        public float FlankBias;
        public float Discipline;
        public byte TacticMode;
        public float TacticUntil;
        public const byte TacticPush = 0;
        public const byte TacticFlank = 1;
        public const byte TacticHold = 2;
        public const byte TacticPatrol = 3;
        public const byte TacticHunt = 4;
        public const byte TacticBait = 5;

        // Novelty: nodes and camps this bot already used recently.
        public readonly Dictionary<int, float> RecentNodes = new();
        public readonly Dictionary<int, float> RecentCamps = new();
        public float DeathGoalAt = -100f;
        public Vector3 DeathGoal;

        // Prefire / corner suppression. The bot stays behind cover while an
        // enemy keeps shooting its exit, then leaves after 300 ms of silence.
        public bool Suppressed;
        public float SuppressedAt = -100f;
        public float SuppressedStartAt = -100f;
        public Vector3 SuppressFrom;
        public float SuppressExitUntil;

        // Micro movement, so bots do not run in perfectly straight lines.
        public float NextMicroAt;
        public float MicroUntil;
        public int MicroSide = 1;
        public float PauseUntil;

        // A target on another floor that we cannot reach for a while.
        public int BadThreatId = -1;
        public float BadThreatUntil;
        public float NextHuntLogAt;

        // A1 tuning. Every number the fire/suppression/cover changes use lives
        // here, so a value can be dialled back without touching the logic.
        private static class BotTune
        {
            public const float FireConeBase = 10f;   // fire cone at 0 m, degrees
            public const float FireConePerM = 0.25f; // widens with distance
            public const float FireConeMax = 20f;    // cap, degrees
            public const float BurstBreakMul = 1.6f; // a burst dies only past cone * this
            public const float BurstMin = 0.45f;
            public const float BurstMax = 0.95f;
            public const float PauseMin = 0.06f;
            public const float PauseMax = 0.20f;
            public const float PauseSkillScale = 0.6f; // pause *= scale + 0.8 * (1 - skill)
            public const float FireMemory = 0.25f;     // fire at the last seen point, seconds
            public const float FireLost = 0.20f;       // drop the burst after this much no-LOS
            public const float SuppressSelf = 1.1f;    // metres from the chest
            public const float SuppressExit = 0.9f;    // metres from the next path point
            public const float SuppressFlankAfter = 1.6f;
            public const float SuppressStep = 0.85f;   // sideways while held
            public const float SuppressBack = 0.25f;
            public const float CoverHpFrac = 0.35f;
            public const float KiteBack = 0.7f;
            public const float KiteSide = 0.55f;

            // A2: reaction and the split between the fighting tick (30 Hz)
            // and the planner tick (10-14 Hz).
            public const float ReactMin = 0.13f;      // 130 ms...
            public const float ReactJitter = 0.05f;   // ...plus up to 50 ms
            public const float PeekReset = 0.16f;     // LOS gap that counts as a new peek
            public const float PeekAimScale = 0.35f;  // re-peek first-shot error share
            public const float PeekErrorDur = 0.25f;  // ...and it settles this fast
            public const float VisibleGrace = 0.10f;  // planner trusts the cache this long
            public const float AimDecay = 0.8f;       // first-shot error decay, seconds

            // A3: movement. Shorter fallback probes, faster strafes and a
            // periodic push so a close fight keeps moving.
            public const float ShortProbeMul = 0.5f;    // fallback probe share
            public const float StrafeMin = 0.45f;
            public const float StrafeJitter = 0.60f;
            public const float StrafeFlip = 0.75f;
            public const float PushEveryMin = 3.5f;
            public const float PushEveryJitter = 3.5f;
            public const float PushMin = 0.8f;
            public const float PushJitter = 0.7f;
            public const float CombatDecide = 0.05f;   // direction refresh in combat

            // A4: aim. Step caps, distance-scaled first-shot error, breathing
            // and movement jitter so bots are human, not turrets.
            public const float MaxYawStep = 20f;      // degrees per 30 Hz frame
            public const float MaxAiStep = 55f;       // degrees per 10 Hz AI tick
            public const float ErrorMin = 1.2f;       // first-shot error, degrees
            public const float ErrorMax = 4.2f;
            public const float ErrorPerM = 0.06f;
            public const float ErrorRamp = 0.06f;     // seconds to full error
            public const float BreathAmp = 0.55f;     // degrees
            public const float JitterMove = 0.6f;     // extra jitter while moving
        }

        public BotClient(string name, Shared shared, int accountIndex = 0)
        {
            Name = name;
            Shared = shared;
            AccountIndex = accountIndex;
            Rng = new Random(name.GetHashCode() ^ Environment.TickCount ^ accountIndex);
            int brainSeed = BotBrain.Seed(name, accountIndex);
            Skill = BotSkillProfile.FromLevel(1, brainSeed);
            Career = BotCareer.FromServer(1, 0, 0, 0, Array.Empty<string>(), brainSeed);
            AimSkill = Skill.AimSkill;
            ReactionTime = Skill.ReactionTime;
            Aggression = 0.25f + (float)Rng.NextDouble() * 0.75f;
            Patience = 0.20f + (float)Rng.NextDouble() * 0.80f;
            Curiosity = 0.20f + (float)Rng.NextDouble() * 0.80f;
            FlankBias = (float)Rng.NextDouble();
            Discipline = 0.30f + (float)Rng.NextDouble() * 0.70f;
            TacticMode = (byte)Rng.Next(6);
            AvoidSide = Rng.Next(2) == 0 ? -1 : 1;
            Token = NameRules.Sha256Hex("vlal-bot-token-" + name + "-" + accountIndex);
            Listener = new EventBasedNetListener();
            Net = new NetManager(Listener) { UnconnectedMessagesEnabled = true, AutoRecycle = true };
            Listener.PeerConnectedEvent += peer =>
            {
                Peer = peer;
                NetDataWriter w = new();
                w.Put(Protocol.CHello);
                w.Put(Protocol.Version);
                w.Put(Token);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                Trace($"[{Name}] connected, hello sent");
            };
            Listener.NetworkReceiveEvent += OnReceive;
            Listener.PeerDisconnectedEvent += (peer, info) =>
            {
                Trace($"[{Name}] disconnected: {info.Reason}");
                Peer = null;
                Joined = false;
                JoinedRoomId = 0;
                DesiredRoom = -1;
                JoinRoom = -1;
                CreateRoom = -1;
                AutoCreatedRoom = false;
                Path.Clear();
                PathJumps.Clear();
                PathKinds.Clear();
                PathIndex = 0;
                HasGoal = false;
                Firing = false;
                NextConnectAt = ClockNow + 2f + (float)Rng.NextDouble() * 3f;
            };
        }

        /// <summary>Level, money and inventory come from the server (SHello on
        /// login, SProfile after a match). Rebuild the brain from them; the
        /// transport stays the same, so the next spawn uses the new loadout.</summary>
        private void ApplyProfile(int level, long currency, long xp, long gold, IReadOnlyList<string> items)
        {
            MyLevel = Math.Clamp(level, 1, BotCareer.MaxLevel);
            int seed = BotBrain.Seed(Name, AccountIndex);
            Skill = BotSkillProfile.FromLevel(MyLevel, seed);
            Career = BotCareer.FromServer(MyLevel, xp, currency, gold, items, seed);
            AimSkill = Skill.AimSkill;
            ReactionTime = Skill.ReactionTime;
            // v8 carries three independent character-skin slots. The bot
            // account still owns one "player_skin:N" item, so it wears that
            // skin in all three slots; per-slot inventory is F7.
            int skin = Career.HasCharacterSkin ? Math.Clamp(Career.PlayerSkin, 0, Room.MaxPlayerSkin) : 0;
            SkinHead = skin;
            SkinBody = skin;
            SkinLegs = skin;
            if (!Zombie)
            {
                WeaponId = Career.PrimaryId;
                WeaponSkinId = Career.PrimarySkin;
            }
            Trace($"[{Name}] brain level={MyLevel} aim={Skill.AimSkill:F2} react={Skill.ReactionTime * 1000f:F0}ms " +
                  $"hear={Skill.HearRadius:F0} loadout={Career.PrimaryId}/{Career.PistolId} skin={Career.PlayerSkin} style={Career.Style} items={Career.Items.Count}");
        }

        private void OnReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod delivery)
        {
            try
            {
                byte type = reader.GetByte();
                switch (type)
                {
                    case Protocol.SHello:
                    {
                        ushort id = reader.GetUShort();
                        string serverName = reader.GetString();
                        int version = reader.GetInt();
                        float time = reader.GetFloat();
                        string account = reader.GetString();
                        string name = reader.GetString();
                        string clan = reader.GetString();
                        long currency = reader.GetLong();
                        long xp = reader.GetLong();
                        int level = reader.GetInt();
                        int kills = reader.GetInt();
                        int deaths = reader.GetInt();
                        int headshots = reader.GetInt();
                        long gold = reader.GetLong();
                        int items = reader.GetUShort();
                        List<string> inventory = new(items);
                        for (int i = 0; i < items; i++) inventory.Add(reader.GetString());
                        MyId = id;
                        ApplyProfile(level, currency, xp, gold, inventory);
                        Trace($"[{Name}] hello from {serverName} v{version} id={id} account={account} name=\"{name}\" clan=\"{clan}\" money={currency} xp={xp} level={level} kd={kills}/{deaths} hs={headshots} gold={gold} items={items}");
                        if (string.IsNullOrEmpty(name))
                        {
                            NetDataWriter w = new();
                            w.Put(Protocol.CSetName);
                            w.Put(Name);
                            peer.Send(w, DeliveryMethod.ReliableOrdered);
                            Trace($"[{Name}] name empty, set name sent");
                        }
                        else
                        {
                            CreateOrJoin(peer);
                        }
                        break;
                    }
                    case Protocol.SNameOk:
                    {
                        string name = reader.GetString();
                        Trace($"[{Name}] name accepted: {name}");
                        CreateOrJoin(peer);
                        break;
                    }
                    case Protocol.SNameDeny:
                    {
                        string reason = reader.GetString();
                        Trace($"[{Name}] name denied: {reason}");
                        break;
                    }
                    case Protocol.SJoinOk:
                    {
                        ushort id = reader.GetUShort();
                        int roomId = reader.GetInt();
                        byte mode = reader.GetByte();
                        string map = reader.GetString();
                        string category = reader.GetString();
                        byte team = reader.GetByte();
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        float z = reader.GetFloat();
                        float yaw = reader.GetFloat();
                        byte tick = reader.GetByte();
                        byte state = reader.GetByte();
                        reader.GetByte(); // max players
                        ushort blue = reader.GetUShort();
                        ushort red = reader.GetUShort();
                        float timer = reader.GetFloat();
                        // v8 tail: Only weapon, three skin slots and the clan.
                        int onlyWeapon = reader.GetUShort();
                        reader.GetByte(); // head
                        reader.GetByte(); // body
                        reader.GetByte(); // legs
                        string clan = reader.GetString();
                        bool wasCreate = CreateRoom >= 0;
                        int previousRoom = JoinedRoomId;
                        Joined = true;
                        JoinedRoomId = roomId;
                        JoinedAt = (float)Environment.TickCount64 / 1000f;
                        if (!Auto) Shared.RoomId = roomId;
                        if (Auto && wasCreate) AutoCreatedRoom = true;
                        CreateRoom = -1;
                        JoinRoom = -1;
                        DesiredRoom = roomId;
                        MyTeam = team;
                        Zombie = false;
                        Mode = mode;
                        JoinedMode = mode;
                        JoinedMap = map;
                        RoundPhase = state;
                        MyPos = new Vector3(x, y, z);
                        Yaw = yaw;
                        Pitch = 0f;
                        RequestedMap = map;
                        Map = ResolveMap(map, category);
                        Nav = Map != null ? GetNav(Map) : null;
                        HasGoal = false;
                        GoalAt = 0f;
                        NextWeaponAt = 0f;
                        NextInputAt = 0f;
                        Path.Clear();
                        PathJumps.Clear();
                PathKinds.Clear();
                        PathIndex = 0;
                        PathAt = 0f;
                        JumpIndex = -1;
                        DefenseGoal = false;
                        CampSet = false;
                        CampReached = false;
                        CampRank = -1;
                        CampNode = -1;
                        BadCamps.Clear();
                        TravelFrom = MyPos;
                        TravelAt = ClockNow;
                        Traveled = 0f;
                        Jumps = 0;
                        StuckEvents = 0;
                        ResetMatchMemory(previousRoom != 0 && previousRoom != roomId ? "room change" : "join");
                        Trace($"[{Name}] joined room={roomId} mode={mode} map={category}/{map} team={team} spawn=({x:F1},{y:F1},{z:F1}) yaw={yaw:F1} tick={tick} state={state} score={blue}:{red} timer={timer:F0} only={onlyWeapon} clan=\"{clan}\" navmap={(Map != null ? "yes" : "no")} navnodes={Nav?.Nodes.Length ?? 0}");
                        SendTeam();
                        SendWeapon();
                        break;
                    }
                    case Protocol.SJoinDeny:
                    {
                        byte code = reader.GetByte();
                        string reason = reader.GetString();
                        Trace($"[{Name}] denied code={code}: {reason}");
                        if (Auto)
                        {
                            DesiredRoom = -1;
                            JoinRoom = -1;
                            CreateRoom = -1;
                            LastJoinTry = 0f;
                        }
                        break;
                    }
                    case Protocol.SSnapshot:
                    {
                        uint tick = reader.GetUInt();
                        float time = reader.GetFloat();
                        byte state = reader.GetByte();
                        ushort blue = reader.GetUShort();
                        ushort red = reader.GetUShort();
                        float timer = reader.GetFloat();
                        int count = reader.GetByte();
                        RoundPhase = state;
                        string players = "";
                        for (int i = 0; i < count; i++)
                        {
                            ushort id = reader.GetUShort();
                            byte flags = reader.GetByte();
                            byte team = reader.GetByte();
                            float x = reader.GetFloat();
                            float y = reader.GetFloat();
                            float z = reader.GetFloat();
                            float yaw = reader.GetFloat();
                            float pitch = reader.GetFloat();
                            ushort health = reader.GetUShort();
                            byte slot = reader.GetByte();
                            reader.GetUShort(); // weapon id
                            reader.GetUShort(); // weapon skin
                            ushort kills = reader.GetUShort();
                            ushort deaths = reader.GetUShort();
                            byte head = reader.GetByte();
                            byte body = reader.GetByte();
                            byte legs = reader.GetByte();
                            Vector3 pos = new(x, y, z);
                            if (id == MyId)
                            {
                                MyPos = pos;
                                MyTeam = team;
                                MyHealth = health;
                                MyReloading = (flags & 16) != 0;
                                MyGrounded = (flags & 4) != 0;
                                MyAlive = (flags & 1) != 0;
                            }
                            Targets[id] = (pos, team, (flags & 1) != 0);
                            if (id != MyId)
                            {
                                PlayerSkins[id] = head;
                                PlayerSkinsBody[id] = body;
                                PlayerSkinsLegs[id] = legs;
                            }
                            if (i < 4)
                                players += $" [{id} t{team} h{health} p({x:F1},{y:F1},{z:F1}) f{flags}]";
                        }
                        SnapshotCount++;
                        if (SnapshotCount % 30 == 0)
                            Trace($"[{Name}] snap {SnapshotCount} tick={tick} state={state} score={blue}:{red} timer={timer:F0}{players}");
                        break;
                    }
                    case Protocol.SEvent:
                    {
                        byte kind = reader.GetByte();
                        if (kind == Protocol.EShot)
                        {
                            ushort shooter = reader.GetUShort();
                            byte weapon = reader.GetByte();
                            float x = reader.GetFloat(); float y = reader.GetFloat(); float z = reader.GetFloat();
                            float dx = reader.GetFloat(); float dy = reader.GetFloat(); float dz = reader.GetFloat();
                            float ex = reader.GetFloat(); float ey = reader.GetFloat(); float ez = reader.GetFloat();
                            ushort hitId = reader.GetUShort();
                            byte hit = reader.GetByte();
                            byte head = reader.GetByte();
                            reader.GetUShort(); // weapon id
                            reader.GetUShort(); // weapon skin
                            if (shooter == MyId)
                            {
                                // Recoil: the next burst starts a bit high and
                                // off-centre, then settles. A low-skill bot
                                // takes a bigger kick and cannot pull it back.
                                float kick = Skill.JitterMul;
                                AimJitterPitch += (0.45f + (float)Rng.NextDouble() * 0.75f) * kick;
                                AimJitterYaw += ((float)Rng.NextDouble() - 0.5f) * 0.8f * kick;
                                NextJitterAt = ClockNow + 0.16f;
                            }
                            else if (Targets.TryGetValue(shooter, out var st) &&
                                     st.Team != MyTeam && st.Team != 0)
                            {
                                Vector3 shotFrom = new(x, y, z);
                                Vector3 shotDir = new(dx, dy, dz);
                                Vector3 shotEnd = new(ex, ey, ez);
                                bool hitMe = hit == 1 && hitId == MyId;
                                if (hitMe)
                                {
                                    // Pain is not hearing: even a deaf bot
                                    // knows who shot it and from where.
                                    InvestigatePos = shotFrom;
                                    InvestigateUntil = ClockNow + 6f;
                                    InvestigateId = shooter;
                                }

                                // Hearing is limited by the level profile:
                                // 1-10 hear nothing at all, 20+ hear the shot,
                                // 51+ pre-aim a navmesh corner next to it.
                                float soundDist = HorizontalDist(MyPos, shotFrom);
                                if (Skill.HearRadius > 0f && soundDist <= Skill.HearRadius)
                                {
                                    HasSound = true;
                                    SoundPos = shotFrom;
                                    SoundAt = ClockNow;
                                    SoundShooter = shooter;
                                    if (Skill.HearAim) SoundAimReady = false;
                                    else
                                    {
                                        SoundAim = shotFrom + new Vector3(0f, 1.15f, 0f);
                                        SoundAimReady = true;
                                    }
                                    RememberShot(shooter, shotFrom, shotDir, ClockNow);

                                    // Prefire discipline: a bullet passing close
                                    // to us, or to the corner we want to take,
                                    // means an enemy is holding that line. Stay
                                    // behind cover until 300 ms of silence.
                                    bool canSeeShooter = HasVisibleTarget && VisibleTargetId == shooter;
                                    if (!canSeeShooter)
                                    {
                                        Vector3 chest = MyPos + new Vector3(0f, 1.0f, 0f);
                                        float selfDist = DistancePointSegment(chest, shotFrom, shotEnd);
                                        float exitDist = 999f;
                                        if (Path.Count > PathIndex)
                                        {
                                            Vector3 exit = Path[PathIndex] + new Vector3(0f, 1.0f, 0f);
                                            exitDist = DistancePointSegment(exit, shotFrom, shotEnd);
                                        }
                                        if (selfDist < BotTune.SuppressSelf || exitDist < BotTune.SuppressExit)
                                        {
                                            if (ClockNow - SuppressedAt > 1.2f)
                                                SuppressedStartAt = ClockNow;
                                            SuppressedAt = ClockNow;
                                            SuppressFrom = shotFrom;
                                            if (!Suppressed)
                                            {
                                                Suppressed = true;
                                                Trace($"[suppress] {Name} hold from=({shotFrom.X:F1},{shotFrom.Y:F1},{shotFrom.Z:F1}) self={selfDist:F1} exit={exitDist:F1}");
                                            }
                                        }
                                    }
                                }
                            }
                            if (hit == 1 && hitId == MyId)
                                Trace($"[{Name}] hit by {shooter} head={head}");
                        }
                        else if (kind == Protocol.EDeath)
                        {
                            ushort victim = reader.GetUShort();
                            string victimName = reader.GetString();
                            byte victimTeam = reader.GetByte();
                            ushort killer = reader.GetUShort();
                            string killerName = reader.GetString();
                            byte killerTeam = reader.GetByte();
                            byte slot = reader.GetByte();
                            byte head = reader.GetByte();
                            ushort weaponId = reader.GetUShort();
                            ushort skinId = reader.GetUShort();
                            ushort damage = reader.GetUShort();
                            float px = reader.GetFloat(); float py = reader.GetFloat(); float pz = reader.GetFloat();
                            Trace($"[{Name}] death {killerName}#{killer} -> {victimName}#{victim} weapon={weaponId}/{skinId} slot={slot} head={head} dmg={damage} at=({px:F1},{py:F1},{pz:F1})");
                            Vector3 deathPos = new(px, py, pz);
                            if (victim != MyId && victimTeam != MyTeam && victimTeam != 0)
                            {
                                if (!EnemyMemory.TryGetValue(victim, out EnemyRecord? vrec))
                                {
                                    vrec = new EnemyRecord();
                                    EnemyMemory[victim] = vrec;
                                }
                                vrec.Dead = true;
                                vrec.DeadAt = ClockNow;
                                vrec.LastPos = deathPos;
                                vrec.LastSeenAt = ClockNow;
                                vrec.Velocity = Vector3.Zero;
                                BrainMemory.RecordDeath(victim, deathPos, ClockNow);
                                if (Nav != null && Nav.Nodes.Length > 0)
                                {
                                    int node = Nav.NearestNode(deathPos, 4f, 3f);
                                    if (node >= 0) BrainMemory.RememberHabit(victimName, node, ClockNow);
                                }
                            }
                            if (victim == MyId)
                            {
                                DeathGoal = HasGoal ? Goal : MyPos;
                                DeathGoalAt = ClockNow;
                                HasGoal = false;
                                Firing = false;
                                NextWeaponAt = 0f;
                                CampSet = false;
                                CampRank = -1;
                                MyReloading = false;
                                MyAlive = false;
                                ReloadRequested = false;
                                WpnStateValid = false;
                                KillerId = killer;
                                DeathPos = deathPos;
                                KilledAt = ClockNow;
                            }
                        }
                        else if (kind == Protocol.ERespawn)
                        {
                            ushort id = reader.GetUShort();
                            byte team = reader.GetByte();
                            byte zombie = reader.GetByte();
                            ushort health = reader.GetUShort();
                            ushort maxHealth = reader.GetUShort();
                            byte slot = reader.GetByte();
                            float x = reader.GetFloat(); float y = reader.GetFloat(); float z = reader.GetFloat();
                            float yaw = reader.GetFloat();
                            if (id == MyId)
                            {
                                MyPos = new Vector3(x, y, z);
                                MyTeam = team;
                                Zombie = zombie == 1;
                                MyHealth = health;
                                MyMaxHealth = MathF.Max(1f, maxHealth);
                                MyReloading = false;
                                MyAlive = true;
                                MyGrounded = false;
                                // Респавн выдаёт полный лоадаут и слот 2:
                                // возвращаемся на основное оружие.
                                WeaponSlot = Zombie ? 0 : 2;
                                WeaponId = Zombie ? 17 : Career.PrimaryId;
                                WeaponSkinId = Zombie ? 0 : Career.PrimarySkin;
                                WantPrimary = !Zombie;
                                ReloadRequested = false;
                                WpnStateValid = false;
                                NextWeaponQueryAt = 0f;
                                LastWeaponSwitchAt = -100f;
                                HasSound = false;
                                SoundAimReady = false;
                                AimErrorYaw = 0f;
                                AimErrorPitch = 0f;
                                AimErrorUntil = 0f;
                                // A2: a new life re-learns the fight from
                                // scratch, no stale reaction or cached angle.
                                ReactionAt = 0f;
                                LastVisibleAt = -100f;
                                LastTargetSeenAt = -100f;
                                TargetId = -1;
                                HasEngaged = false;
                                LastAimValid = false;
                                LastCombatAt = 0f;
                                OutFire = false;
                                RecentPositions.Clear();
                                Yaw = yaw;
                                Pitch = 0f;
                                HasGoal = false;
                                Firing = false;
                                Stuck = 0;
                                NextWeaponAt = 0f;
                                Path.Clear();
                                PathJumps.Clear();
                PathKinds.Clear();
                                PathIndex = 0;
                                PathAt = 0f;
                                JumpIndex = -1;
                                DefenseGoal = false;
                                CampSet = false;
                                CampReached = false;
                                CampRank = -1;
                                CampNode = -1;
                                TravelFrom = MyPos;
                                TravelAt = ClockNow;
                                // Revenge memory: go and check the place where
                                // we were killed, but not across the whole map.
                                if (KilledAt > 0f && ClockNow - KilledAt < 20f &&
                                    HorizontalDist(MyPos, DeathPos) < 60f)
                                {
                                    InvestigatePos = DeathPos;
                                    InvestigateUntil = ClockNow + 10f;
                                    InvestigateId = KillerId;
                                    Trace($"[{Name}] memory killer={KillerId} at=({DeathPos.X:F1},{DeathPos.Y:F1},{DeathPos.Z:F1})");
                                }
                                Trace($"[{Name}] respawn me at ({x:F1},{y:F1},{z:F1}) team={team} zombie={zombie} hp={health}/{maxHealth} slot={slot}");
                            }
                            else if (team != MyTeam && team != 0)
                            {
                                if (!EnemyMemory.TryGetValue(id, out EnemyRecord? rrec))
                                {
                                    rrec = new EnemyRecord();
                                    EnemyMemory[id] = rrec;
                                }
                                rrec.Dead = false;
                                rrec.LastPos = new Vector3(x, y, z);
                                rrec.LastSeenAt = ClockNow;
                                rrec.LastHeardAt = ClockNow;
                                rrec.Velocity = Vector3.Zero;
                                rrec.Trail.Clear();
                            }
                        }
                        else if (kind == Protocol.ERound)
                        {
                            byte state = reader.GetByte();
                            ushort blue = reader.GetUShort();
                            ushort red = reader.GetUShort();
                            float timer = reader.GetFloat();
                            string msg = reader.GetString();
                            RoundPhase = state;
                            Trace($"[{Name}] round state={state} score={blue}:{red} timer={timer:F0} msg={msg}");
                        }
                        else if (kind == Protocol.EDamage)
                        {
                            ushort target = reader.GetUShort();
                            ushort attacker = reader.GetUShort();
                            ushort damage = reader.GetUShort();
                            ushort health = reader.GetUShort();
                            float x = reader.GetFloat(); float y = reader.GetFloat(); float z = reader.GetFloat();
                            if (attacker == MyId || target == MyId) Trace($"[{Name}] damage target={target} attacker={attacker} dmg={damage} hp={health}");
                        }
                        else if (kind == Protocol.EWeapon)
                        {
                            reader.GetUShort(); // player id
                            reader.GetByte();   // slot
                            reader.GetUShort(); // weapon id
                            reader.GetUShort(); // skin
                        }
                        else if (kind == Protocol.EChat)
                        {
                            reader.GetUShort();
                            reader.GetString();
                            reader.GetByte();
                            reader.GetString();
                        }
                        break;
                    }
                    case Protocol.SWeaponState:
                    {
                        int slot = reader.GetByte();
                        int mag = reader.GetUShort();
                        int reserve = reader.GetUShort();
                        int magMax = reader.GetUShort();
                        bool reloading = reader.GetByte() != 0;
                        int reloadEndMs = reader.GetUShort();
                        int weaponId = reader.GetUShort();
                        WpnSlot = slot;
                        WpnMag = mag;
                        WpnReserve = reserve;
                        WpnMagMax = Math.Max(1, magMax);
                        WpnReloading = reloading;
                        WpnReloadEndMs = reloadEndMs;
                        WpnWeaponId = weaponId;
                        WpnStateValid = true;
                        // Локальные поля держим в согласии с сервером: смена
                        // могла быть отклонена кулдауном или зомби-режимом.
                        WeaponSlot = slot;
                        if (weaponId > 0) WeaponId = weaponId;
                        break;
                    }
                    case Protocol.SCorrect:
                    {
                        float cx = reader.GetFloat();
                        float cy = reader.GetFloat();
                        float cz = reader.GetFloat();
                        float cyaw = reader.GetFloat();
                        MyPos = new Vector3(cx, cy, cz);
                        Yaw = cyaw;
                        HasGoal = false;
                        break;
                    }
                    case Protocol.SPlayers:
                    {
                        int count = reader.GetByte();
                        for (int i = 0; i < count; i++)
                        {
                            reader.GetUShort();
                            reader.GetString();
                            reader.GetByte();
                            reader.GetByte();
                            reader.GetUShort();
                            reader.GetUShort();
                        }
                        // v8 trailer: an explicit version byte, then a fixed
                        // stride (id, u8 level, i32 account key, three skin
                        // slots, clan string). No guessing by remaining bytes.
                        if (reader.AvailableBytes < 1) break;
                        int trailerVersion = reader.GetByte();
                        if (trailerVersion == 1)
                        {
                            PlayerLevels.Clear();
                            PlayerAccountKeys.Clear();
                            PlayerSkins.Clear();
                            PlayerSkinsBody.Clear();
                            PlayerSkinsLegs.Clear();
                            PlayerClans.Clear();
                            for (int i = 0; i < count; i++)
                            {
                                int id = reader.GetUShort();
                                PlayerLevels[id] = reader.GetByte();
                                PlayerAccountKeys[id] = reader.GetInt();
                                PlayerSkins[id] = reader.GetByte();
                                PlayerSkinsBody[id] = reader.GetByte();
                                PlayerSkinsLegs[id] = reader.GetByte();
                                PlayerClans[id] = reader.GetString();
                            }
                        }
                        break;
                    }
                    case Protocol.SPong:
                        break;
                    case Protocol.SServerInfo:
                    {
                        // v8 "about server" card, pushed after SHello.
                        string server = reader.GetString();
                        int serverVersion = reader.GetInt();
                        int rate = reader.GetUShort();
                        int rooms = reader.GetUShort();
                        int players = reader.GetUShort();
                        int maxRooms = reader.GetUShort();
                        long uptime = reader.GetLong();
                        Trace($"[{Name}] server info name=\"{server}\" v{serverVersion} rate={rate} rooms={rooms} players={players} max={maxRooms} uptime={uptime:F0}s");
                        break;
                    }
                    case Protocol.SRoomList:
                    {
                        int count = reader.GetUShort();
                        Shared.Rooms.Clear();
                        for (int i = 0; i < count; i++)
                        {
                            int id = reader.GetInt();
                            string name = reader.GetString();
                            byte mode = reader.GetByte();
                            string map = reader.GetString();
                            int players = reader.GetByte();
                            int max = reader.GetByte();
                            bool password = reader.GetBool();
                            byte state = reader.GetByte();
                            reader.GetUShort(); // Only weapon, bot loadout is its own
                            Shared.Rooms.Add(new RoomEntry(id, name, mode, map, players, max, password, state));
                        }
                        Shared.RoomsAt = (float)Environment.TickCount64 / 1000f;
                        Shared.RoomsVersion++;
                        break;
                    }
                    case Protocol.SProfile:
                    {
                        string account = reader.GetString();
                        string name = reader.GetString();
                        string clan = reader.GetString();
                        long currency = reader.GetLong();
                        long xp = reader.GetLong();
                        int level = reader.GetInt();
                        int kills = reader.GetInt();
                        int deaths = reader.GetInt();
                        int headshots = reader.GetInt();
                        long gold = reader.GetLong();
                        reader.GetByte(); // head skin
                        reader.GetByte(); // body skin
                        reader.GetByte(); // legs skin
                        int items = reader.GetUShort();
                        List<string> inventory = new(items);
                        for (int i = 0; i < items; i++) inventory.Add(reader.GetString());
                        ApplyProfile(level, currency, xp, gold, inventory);
                        Trace($"[{Name}] profile account={account} name=\"{name}\" clan=\"{clan}\" money={currency} xp={xp} level={level} kd={kills}/{deaths} hs={headshots} gold={gold}");
                        break;
                    }
                    case Protocol.SMatchResult:
                    {
                        int kills = reader.GetInt();
                        int deaths = reader.GetInt();
                        int headshots = reader.GetInt();
                        long money = reader.GetLong();
                        long xp = reader.GetLong();
                        byte mode = reader.GetByte();
                        Trace($"[{Name}] match result mode={mode} kills={kills} deaths={deaths} hs={headshots} money={money} xp={xp}");
                        ResetMatchMemory("match result");
                        break;
                    }
                    case Protocol.SLeft:
                        Trace($"[{Name}] left room");
                        Joined = false;
                        JoinedRoomId = 0;
                        DesiredRoom = -1;
                        JoinRoom = -1;
                        CreateRoom = -1;
                        if (!Auto) Shared.RoomId = 0;
                        break;
                    case Protocol.SMapChange:
                    {
                        string map = reader.GetString();
                        string category = reader.GetString();
                        float x = reader.GetFloat();
                        float y = reader.GetFloat();
                        float z = reader.GetFloat();
                        float yaw = reader.GetFloat();
                        JoinedMap = map;
                        RequestedMap = map;
                        Map = ResolveMap(map, category);
                        Nav = Map != null ? GetNav(Map) : null;
                        MyPos = new Vector3(x, y, z);
                        Yaw = yaw;
                        Pitch = 0f;
                        HasGoal = false;
                        GoalAt = 0f;
                        NextWeaponAt = 0f;
                        NextInputAt = 0f;
                        Path.Clear();
                        PathJumps.Clear();
                        PathKinds.Clear();
                        PathIndex = 0;
                        PathAt = 0f;
                        JumpIndex = -1;
                        DefenseGoal = false;
                        CampSet = false;
                        CampReached = false;
                        CampRank = -1;
                        CampNode = -1;
                        BadCamps.Clear();
                        TravelFrom = MyPos;
                        TravelAt = ClockNow;
                        Traveled = 0f;
                        Jumps = 0;
                        StuckEvents = 0;
                        ResetMatchMemory("map change");
                        Trace($"[{Name}] map change to {category}/{map} spawn=({x:F1},{y:F1},{z:F1}) nav={(Map != null ? "yes" : "no")} nodes={Nav?.Nodes.Length ?? 0}");
                        break;
                    }
                    default:
                        Trace($"[{Name}] packet {type}");
                        break;
                }
            }
            catch (Exception ex)
            {
                Trace($"[{Name}] packet error {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                reader.Recycle();
            }
        }

        private NavMesh? GetNav(MapData map)
        {
            if (Shared.Navs.TryGetValue(map.Key, out NavMesh? nav)) return nav;
            long started = Environment.TickCount64;
            nav = NavMesh.LoadOrBuild(map);
            Shared.Navs[map.Key] = nav;
            Trace($"[{Name}] nav {map.Key}: {nav.Nodes.Length} nodes in {Environment.TickCount64 - started} ms");
            return nav;
        }

        private void ResetMatchMemory(string reason)
        {
            BrainMemory.Reset(reason);
            EnemyMemory.Clear();
            VisibleNow.Clear();
            Memory.Clear();
            RecentNodes.Clear();
            RecentCamps.Clear();
            InvestigateUntil = 0f;
            InvestigateId = -1;
            HasLastThreat = false;
            LastThreatAt = -100f;
            LastMemoryLeadId = -1;
            LastMemoryLeadAt = -100f;
            NextMemoryCheckAt = 0f;
            TacticUntil = 0f;
            Suppressed = false;
            SuppressedAt = -100f;
            SuppressedStartAt = -100f;
            SuppressExitUntil = 0f;
            DeathGoalAt = -100f;
            KilledAt = -100f;
            KillerId = -1;
            BadThreatId = -1;
            BadThreatUntil = 0f;
            BadCamps.Clear();
            Trace($"[{Name}] match memory reset ({reason})");
        }

        private void RememberEnemy(int id, Vector3 pos, float now, bool heard = false)
        {
            if (id == MyId) return;
            if (Targets.TryGetValue(id, out var t) && (t.Team == MyTeam || t.Team == 0)) return;

            if (!EnemyMemory.TryGetValue(id, out EnemyRecord? rec))
            {
                rec = new EnemyRecord();
                EnemyMemory[id] = rec;
            }

            if (rec.LastSeenAt > 0f && !heard)
            {
                float dt = now - rec.LastSeenAt;
                if (dt > 0.05f && dt < 1.0f)
                {
                    Vector3 v = (pos - rec.LastPos) / dt;
                    if (v.LengthSquared() < 400f)
                        rec.Velocity = Vector3.Lerp(rec.Velocity, v, 0.35f);
                }
            }

            rec.LastPos = pos;
            if (heard)
            {
                rec.LastHeardAt = now;
            }
            else
            {
                rec.LastSeenAt = now;
                rec.Dead = false;
            }
            if (rec.Trail.Count == 0 || now - rec.Trail[^1].At > 1.2f)
            {
                rec.Trail.Add((pos, now));
                if (rec.Trail.Count > 6) rec.Trail.RemoveAt(0);
            }

            BrainMemory.Remember(id, pos, now, heard);
            if (EnemyMemory.Count > 40) PruneMemory(now);
        }

        private void RememberShot(int shooter, Vector3 origin, Vector3 dir, float now)
        {
            if (shooter == MyId) return;
            if (!Targets.TryGetValue(shooter, out var st) || st.Team == MyTeam || st.Team == 0) return;

            RememberEnemy(shooter, origin, now, true);
            EnemyRecord rec = EnemyMemory[shooter];
            rec.LastShotAt = now;
            rec.LastShotPos = origin;
            rec.LastShotDir = dir;
            rec.Shots++;
        }

        private void PruneMemory(float now)
        {
            List<int> drop = new();
            foreach (KeyValuePair<int, EnemyRecord> kv in EnemyMemory)
            {
                EnemyRecord r = kv.Value;
                float last = MathF.Max(r.LastSeenAt, r.LastHeardAt);
                if ((r.Dead && now - r.DeadAt > 25f) || now - last > 90f)
                    drop.Add(kv.Key);
            }
            foreach (int id in drop) EnemyMemory.Remove(id);
        }

        /// <summary>Freshest useful memory that is not the mark we just checked.</summary>
        private bool TryGetMemoryLead(float now, float maxAge, out int id, out Vector3 pos, out float age)
        {
            id = -1;
            pos = Vector3.Zero;
            age = float.MaxValue;
            float bestScore = float.MaxValue;

            foreach (KeyValuePair<int, EnemyRecord> kv in EnemyMemory)
            {
                EnemyRecord r = kv.Value;
                if (r.Dead) continue;
                float last = MathF.Max(r.LastSeenAt, r.LastHeardAt);
                float a = now - last;
                if (a < 0f || a > maxAge) continue;
                if (kv.Key == LastMemoryLeadId && now - LastMemoryLeadAt < 8f) continue;
                if (kv.Key == BadThreatId && now < BadThreatUntil) continue;
                float d = HorizontalDist(MyPos, r.LastPos);
                if (d > 85f) continue;
                float score = a + d * 0.04f;
                if (score < bestScore)
                {
                    bestScore = score;
                    id = kv.Key;
                    age = a;
                    pos = r.LastPos;
                }
            }
            if (id < 0) return false;

            EnemyRecord rec = EnemyMemory[id];
            Vector3 predicted = rec.LastPos + rec.Velocity * MathF.Min(age, 2.5f);
            if (Nav != null)
            {
                int node = Nav.NearestNode(predicted, 3.0f, 3.0f);
                predicted = node >= 0 ? Nav.Nodes[node].Pos : rec.LastPos;
            }
            pos = predicted;
            return true;
        }

        /// <summary>Zombies only know what they saw, heard or remember. The
        /// old code fed them every survivor position on the map, which is why
        /// they ran the same straight lines into the same crosshair.</summary>
        private bool TryNearestKnownThreat(float now, out Vector3 position, out float distance, out int id)
        {
            position = Vector3.Zero;
            distance = float.MaxValue;
            id = -1;

            foreach (int vid in VisibleNow)
            {
                if (!Targets.TryGetValue(vid, out var t) || !t.Alive || t.Team == MyTeam) continue;
                float dy = MathF.Abs(t.Pos.Y - MyPos.Y);
                float d = HorizontalDist(MyPos, t.Pos) + MathF.Max(0f, dy - 2.5f) * 5f;
                if (d < distance)
                {
                    distance = d;
                    position = t.Pos;
                    id = vid;
                }
            }
            if (id >= 0)
            {
                distance = HorizontalDist(MyPos, position);
                return true;
            }

            if (HasSound && now - SoundAt < 4.5f)
            {
                position = SoundAimReady ? SoundAim : SoundPos;
                distance = HorizontalDist(MyPos, position);
                id = SoundShooter;
                return true;
            }

            float best = float.MaxValue;
            foreach (KeyValuePair<int, EnemyRecord> kv in EnemyMemory)
            {
                EnemyRecord r = kv.Value;
                if (r.Dead) continue;
                float last = MathF.Max(r.LastSeenAt, r.LastHeardAt);
                float age = now - last;
                if (age < 0f || age > 25f) continue;
                if (kv.Key == BadThreatId && now < BadThreatUntil) continue;
                float d = HorizontalDist(MyPos, r.LastPos);
                if (d > 85f) continue;
                float score = age + d * 0.04f;
                if (score < best)
                {
                    best = score;
                    position = r.LastPos;
                    distance = d;
                    id = kv.Key;
                }
            }
            return id >= 0;
        }

        private void MarkVisited(int node, float now)
        {
            if (node < 0) return;
            RecentNodes[node] = now;
            if (RecentNodes.Count > 100) PruneRecent(now);
        }

        private void PruneRecent(float now)
        {
            List<int> drop = new();
            foreach (KeyValuePair<int, float> kv in RecentNodes)
                if (now - kv.Value > 120f) drop.Add(kv.Key);
            foreach (int id in drop) RecentNodes.Remove(id);
            if (RecentNodes.Count > 140) RecentNodes.Clear();
        }

        private float RecentNovelty(int node, float now, float horizon = 30f)
        {
            if (!RecentNodes.TryGetValue(node, out float at)) return 0f;
            float age = now - at;
            if (age < 0f || age >= horizon) return 0f;
            return -(horizon - age) * 0.25f;
        }

        private float DeathPenalty(Vector3 p, float now)
        {
            float age = now - DeathGoalAt;
            if (age < 0f || age > 25f) return 0f;
            float d = HorizontalDist(p, DeathGoal);
            if (d > 12f) return 0f;
            return -9f * (1f - d / 12f) * (1f - age / 25f);
        }

        private void ChooseTactic(float now, bool survivor, bool zombie, bool tdm)
        {
            TacticUntil = now + 8f + (float)Rng.NextDouble() * 7f;
            if (survivor)
            {
                TacticMode = TacticHold;
                return;
            }

            double roll = Rng.NextDouble();
            if (zombie)
            {
                double push = 0.30 + Aggression * 0.25;
                double flank = 0.30 + FlankBias * 0.25;
                if (roll < push) TacticMode = TacticPush;
                else if (roll < push + flank) TacticMode = TacticFlank;
                else if (roll < push + flank + 0.20) TacticMode = TacticHunt;
                else TacticMode = TacticBait;
            }
            else if (tdm)
            {
                double push = 0.20 + Aggression * 0.25;
                double flank = 0.20 + FlankBias * 0.20;
                double hold = 0.12 + Discipline * 0.25;
                if (roll < push) TacticMode = TacticPush;
                else if (roll < push + flank) TacticMode = TacticFlank;
                else if (roll < push + flank + hold) TacticMode = TacticHold;
                else if (roll < push + flank + hold + 0.15) TacticMode = TacticPatrol;
                else TacticMode = TacticHunt;
            }

            if (Rng.NextDouble() < 0.10)
                Trace($"[tactic] {Name} mode={TacticMode} aggr={Aggression:F2} flank={FlankBias:F2} map={Map?.Key ?? "?"}");
        }

        private static float DistancePointSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float len2 = ab.LengthSquared();
            if (len2 < 0.0001f) return (p - a).Length();
            float t = Vector3.Dot(p - a, ab) / len2;
            t = Math.Clamp(t, 0f, 1f);
            return (p - (a + ab * t)).Length();
        }

        private bool TrySetSuppressFlank(float now)
        {
            if (Nav == null) return false;
            Vector3 away = MyPos - SuppressFrom;
            away.Y = 0f;
            if (away.LengthSquared() < 0.01f) away = new Vector3(1f, 0f, 0f);
            away = Vector3.Normalize(away);
            Vector3 side = new Vector3(-away.Z, 0f, away.X) * (Rng.Next(2) == 0 ? -1 : 1);

            for (int attempt = 0; attempt < 10; attempt++)
            {
                float dist = 8f + (float)Rng.NextDouble() * 9f;
                Vector3 p = MyPos + side * dist - away * (2f + (float)Rng.NextDouble() * 3f);
                int node = Nav.NearestNode(p, 4.0f, 3.0f);
                if (node < 0)
                {
                    side = -side;
                    continue;
                }
                Vector3 goal = Nav.Nodes[node].Pos;
                if (HorizontalDist(goal, SuppressFrom) < 6f || HorizontalDist(goal, MyPos) < 5f)
                {
                    side = -side;
                    continue;
                }
                if (!SetPath(goal, now, true))
                {
                    side = -side;
                    continue;
                }
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                DefenseGoal = false;
                GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                Trace($"[suppress] {Name} flank after {BotTune.SuppressFlankAfter:F1}s from=({SuppressFrom.X:F1},{SuppressFrom.Y:F1},{SuppressFrom.Z:F1}) to=({goal.X:F1},{goal.Y:F1},{goal.Z:F1})");
                return true;
            }
            return TrySetRoamPath(now, 8f);
        }

        private bool SetPath(Vector3 goal, float now, bool force = false)
        {
            long pathStart = Stopwatch.GetTimestamp();
            bool ok = false;
            try
            {
                if (Nav == null) return false;
                if (!force && Path.Count > 0 && now - PathAt < 0.6f && HorizontalDist(goal, PathGoal) < 3f)
                {
                    ok = true;
                    return true;
                }

                Path.Clear();
                PathJumps.Clear();
                PathKinds.Clear();
                PathGoal = goal;
                PathAt = now;
                PathIndex = 0;
                JumpIndex = -1;
                // nearest=true: навмеш вернул путь до ближайшей достижимой
                // точки, потому что сама цель за односторонним дропом.
                PathNearest = false;
                if (!Nav.FindPath(MyPos, goal, Path, PathJumps, PathKinds, out bool nearest) || Path.Count == 0)
                    return false;
                PathNearest = nearest;
                ok = true;
                return true;
            }
            finally
            {
                PathMs += (Stopwatch.GetTimestamp() - pathStart) * 1000.0 / Stopwatch.Frequency;
                PathCalls++;
                if (!ok)
                {
                    PathFails++;
                    if (PathFails % 200 == 1)
                        Trace($"[path] fail {Name} map={Map?.Key ?? "?"} from=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1}) to=({goal.X:F1},{goal.Y:F1},{goal.Z:F1})");
                }
                else if (PathNearest && PathCalls % 400 == 1)
                {
                    // Цель недостижима направленно: маршрут идёт к ближайшей
                    // достижимой точке. Пишем редко — только для диагностики.
                    Trace($"[path] nearest {Name} map={Map?.Key ?? "?"} to=({goal.X:F1},{goal.Y:F1},{goal.Z:F1}) end=({Path[^1].X:F1},{Path[^1].Y:F1},{Path[^1].Z:F1})");
                }
            }
        }

        private byte PathKindAt(int index)
        {
            if (PathKinds.Count == 0) return (byte)NavMesh.LinkKind.Walk;
            if (index < 0 || index >= PathKinds.Count) return (byte)NavMesh.LinkKind.Walk;
            return PathKinds[index];
        }

        private bool InsideClimbVolume(Vector3 pos)
        {
            if (Map == null) return false;
            foreach (ClimbVolume cl in Map.Climbs)
            {
                if (pos.X < cl.Box.Min.X - 0.35f || pos.X > cl.Box.Max.X + 0.35f) continue;
                if (pos.Z < cl.Box.Min.Z - 0.35f || pos.Z > cl.Box.Max.Z + 0.35f) continue;
                if (pos.Y < cl.Box.Min.Y - 0.35f || pos.Y > cl.Box.Max.Y + 0.35f) continue;
                return true;
            }
            return false;
        }

        private bool FollowPath(float now, out Vector3 wish, out bool jump)
        {
            wish = Vector3.Zero;
            jump = false;
            PathClimbing = false;
            if (Path.Count == 0 || PathIndex >= Path.Count) return false;
            // A climb link is slow on purpose: walking to a shaft, jumping
            // into it and riding it up can easily exceed the normal route
            // timeout. Timing out mid-shaft dropped the bot back into the pit.
            bool onClimb = PathKindAt(PathIndex) == (byte)NavMesh.LinkKind.Climb;
            bool nextIsClimb = PathIndex + 1 < Path.Count &&
                               PathKindAt(PathIndex + 1) == (byte)NavMesh.LinkKind.Climb;
            if (now - PathAt > (onClimb || nextIsClimb ? 45f : 12f)) return false;

            // A jump/climb/teleport link is stored on its landing waypoint.
            // Walk to the takeoff node first, otherwise bots jump two metres
            // early and smash into the wall they wanted to climb.
            for (int guard = 0; guard < 6 && PathIndex < Path.Count; guard++)
            {
                Vector3 wp = Path[PathIndex];
                byte kind = PathKindAt(PathIndex);
                bool climbing = kind == (byte)NavMesh.LinkKind.Climb;
                float dist = (MyPos - wp).Length();
                bool nextJump = PathJumps.Count > PathIndex + 1 && PathJumps[PathIndex + 1];

                if (nextJump && JumpIndex != PathIndex + 1)
                {
                    if (dist > 0.85f) break;
                    if (now >= NextJumpAt)
                    {
                        jump = true;
                        JumpForPath = true;
                        JumpIndex = PathIndex + 1;
                        PathIndex++;
                    }
                    else
                    {
                        PathJumpWaiting = true;
                    }
                    break;
                }

                // A climb landing sits directly above the shaft. Plain
                // distance says "arrived" almost a metre early, the bot
                // stops climbing and falls back into the pit. Only count
                // the landing once we are actually level with it.
                if (climbing && MyPos.Y < wp.Y - 0.15f) break;
                float reach = climbing ? 1.15f : 1.0f;
                if (dist > reach) break;
                PathIndex++;
            }
            if (PathIndex >= Path.Count) return false;

            Vector3 target = Path[PathIndex];
            byte segKind = PathKindAt(PathIndex);
            bool jumpSegment = PathJumps.Count > PathIndex && PathJumps[PathIndex];
            bool approachJump = PathJumps.Count > PathIndex + 1 && PathJumps[PathIndex + 1] &&
                                JumpIndex != PathIndex + 1;
            bool teleportSegment = segKind == (byte)NavMesh.LinkKind.Teleport;
            bool climbSegment = segKind == (byte)NavMesh.LinkKind.Climb;

            // The server teleports whoever walks into the trigger, so the next
            // node is the destination. Steer to the node inside the trigger
            // and wait there for the teleport to happen.
            if (teleportSegment && PathIndex > 0)
                target = Path[PathIndex - 1];

            if (climbSegment)
            {
                PathClimbing = true;
                PathClimbTarget = Path[PathIndex];
                if (now >= NextClimbLogAt)
                {
                    NextClimbLogAt = now + 1.5f;
                    Trace($"[climb] {Name} start from=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1}) top=({PathClimbTarget.X:F1},{PathClimbTarget.Y:F1},{PathClimbTarget.Z:F1}) idx={PathIndex}/{Path.Count} in={InsideClimbVolume(MyPos)}");
                }
                float cdy = PathClimbTarget.Y - MyPos.Y;
                float chd = HorizontalDist(MyPos, PathClimbTarget);
                PathClimbPitch = MathF.Min(
                    -MathF.Atan2(cdy, MathF.Max(0.05f, chd)) * Rad2Deg, -86f);

                // The climb volume starts at the takeoff node. Steering at
                // the landing node while still metres below it just pushes
                // into the wall under the camp.
                if (PathIndex > 0)
                {
                    Vector3 takeoff = Path[PathIndex - 1];
                    if (HorizontalDist(MyPos, takeoff) > 0.9f ||
                        MathF.Abs(MyPos.Y - takeoff.Y) > 1.0f)
                        target = takeoff;
                }

                // Some shafts (the Playground zombie spawn) begin a metre
                // above the floor. Walking into them does nothing: jump into
                // the volume first, the free-fly block lifts us from there.
                if (MyPos.Y < PathClimbTarget.Y - 0.4f &&
                    HorizontalDist(MyPos, PathClimbTarget) < 1.6f)
                {
                    if (now >= NextJumpAt)
                    {
                        jump = true;
                        JumpForPath = true;
                    }
                    else
                    {
                        PathJumpWaiting = true;
                    }
                }

                if (InsideClimbVolume(MyPos))
                {
                    // Inside the free-fly shaft the camera must point
                    // straight up and the horizontal stick must be neutral,
                    // otherwise the bot drifts out of the 0.5 m column and
                    // falls all the way back down.
                    PathAt = now;
                    PathClimbPitch = -89.5f;
                    float yr = Yaw * MathF.PI / 180f;
                    wish = new Vector3(MathF.Sin(yr), 0f, MathF.Cos(yr));
                    return true;
                }
            }

            Vector3 to = target - MyPos;
            to.Y = 0f;
            if (to.LengthSquared() < 0.0001f)
            {
                if (teleportSegment) return true;
                if (climbSegment)
                {
                    // The ladder volume may start above the floor; a jump
                    // carries the bot into it, then the free-fly block takes
                    // over. Inside the volume the jump is simply ignored.
                    if (MyPos.Y < PathClimbTarget.Y - 0.4f)
                    {
                        if (now >= NextJumpAt)
                        {
                            jump = true;
                            JumpForPath = true;
                        }
                        else
                        {
                            PathJumpWaiting = true;
                        }
                    }
                    float yawRad = Yaw * MathF.PI / 180f;
                    wish = new Vector3(MathF.Sin(yawRad), 0f, MathF.Cos(yawRad));
                    return true;
                }
                return false;
            }
            wish = Vector3.Normalize(to);

            // If we are already on the landing waypoint without having jumped,
            // step back to the takeoff edge instead of walking into the gap.
            if (jumpSegment && JumpIndex != PathIndex)
            {
                Vector3 takeoff = PathIndex > 0 ? Path[PathIndex - 1] : MyPos;
                if (HorizontalDist(MyPos, takeoff) > 0.85f)
                {
                    Vector3 back = takeoff - MyPos;
                    back.Y = 0f;
                    if (back.LengthSquared() > 0.0001f) wish = Vector3.Normalize(back);
                }
                else if (now >= NextJumpAt)
                {
                    jump = true;
                    JumpForPath = true;
                    JumpIndex = PathIndex;
                }
                else
                {
                    PathJumpWaiting = true;
                }
            }

            // Do not steer around the wall when the next move is a scripted
            // jump or when we are lining up the takeoff.
            if (!jumpSegment && !approachJump && !teleportSegment && !climbSegment)
                wish = ChooseDirection(wish, 1.15f);

            return true;
        }

        private bool TrySetRoamPath(float now, float minDist = 5f)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                int index = ChooseRoamNode(attempt, now);
                if (index < 0) continue;
                Vector3 goal = Nav.Nodes[index].Pos;
                if (HorizontalDist(goal, MyPos) < minDist) continue;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                MarkVisited(index, now);
                return true;
            }
            return false;
        }

        // Bots should not wander like headless chickens: mix in high ground,
        // teleport destinations, climb volumes and dead-end cover.
        private int ChooseRoamNode(int attempt, float now)
        {
            if (Nav == null) return -1;
            int samples = attempt >= 6 ? 10 : 8;
            int best = -1;
            float bestScore = float.MinValue;

            for (int s = 0; s < samples; s++)
            {
                int index = PickRawRoamNode(attempt);
                if (index < 0) continue;
                Vector3 p = Nav.Nodes[index].Pos;
                float d = HorizontalDist(p, MyPos);
                if (d < 3.5f) continue;

                float score = (float)Rng.NextDouble() * (1.6f + Curiosity * 1.8f);
                score += RecentNovelty(index, now);
                score += DeathPenalty(p, now);
                if (p.Y > MyPos.Y + 1.2f) score += Aggression * 1.4f;
                if (p.Y < MyPos.Y - 3.0f) score -= 1.5f;
                if (d > 35f) score -= (d - 35f) * 0.06f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = index;
                }
            }
            return best;
        }

        private int PickRawRoamNode(int attempt)
        {
            if (Nav == null) return -1;
            if (attempt >= 7) return Nav.RandomNode(Rng);

            double roll = Rng.NextDouble();
            if (roll < 0.28)
                return Nav.RandomNodeAbove(Rng, MyPos.Y + 2.5f);

            if (roll < 0.48 && Map != null && Map.Teleports.Length > 0)
            {
                TeleportTrigger tp = Map.Teleports[Rng.Next(Map.Teleports.Length)];
                // Half of the trips aim for the entrance so bots actually
                // cross the trigger. When its room has no navmesh nodes
                // (single rooms served by a lift), head for the landing.
                if (Rng.Next(2) == 0)
                {
                    int inside = Nav.RandomNodeInBox(Rng, tp.Box);
                    if (inside >= 0) return inside;
                }
                return Nav.RandomNodeNear(Rng, tp.To, 7f);
            }

            if (roll < 0.64 && Map != null && Map.Climbs.Length > 0)
            {
                ClimbVolume cl = Map.Climbs[Rng.Next(Map.Climbs.Length)];
                Vector3 top = new(
                    (cl.Box.Min.X + cl.Box.Max.X) * 0.5f,
                    cl.Box.Max.Y,
                    (cl.Box.Min.Z + cl.Box.Max.Z) * 0.5f);
                return Nav.RandomNodeNear(Rng, top, 7f);
            }

            if (roll < 0.80) return Nav.RandomNodeHide(Rng);
            return Nav.RandomNode(Rng);
        }

        private bool TrySetFleePath(float now, Vector3 threat)
        {
            HasGoal = false;
            if (Nav == null || Nav.Nodes.Length == 0) return false;

            float current = HorizontalDist(MyPos, threat);
            List<(int Index, float Score)> candidates = new();

            for (int i = 0; i < Nav.Nodes.Length; i++)
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float dThreat = HorizontalDist(p, threat);
                if (dThreat < current + 2.5f || dThreat < 12f) continue;

                float height = p.Y - MyPos.Y;
                if (height < -0.8f) continue;

                float dMe = HorizontalDist(p, MyPos);
                if (dMe < 5f || dMe > 45f) continue;

                float score = dThreat * 0.9f + MathF.Max(0f, height) * 12f -
                              MathF.Abs(dMe - 16f) * 0.5f;
                if (height > 0.35f) score += 5f;
                if (p.Y > MyPos.Y + 2.5f) score += 4f;
                candidates.Add((i, score));
            }

            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            int tries = Math.Min(6, candidates.Count);
            for (int k = 0; k < tries; k++)
            {
                Vector3 goal = Nav.Nodes[candidates[k].Index].Pos;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                return true;
            }

            for (int attempt = 0; attempt < 24; attempt++)
            {
                int index = Nav.RandomNode(Rng);
                Vector3 goal = Nav.Nodes[index].Pos;
                if (HorizontalDist(goal, threat) < current + 2f) continue;
                if (HorizontalDist(goal, MyPos) < 4f) continue;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                return true;
            }
            return false;
        }

        /// <summary>Camp spots ordered for this room: good cover plus a mild
        /// preference for spots on the survivors' half of the map.</summary>
        private List<(int Node, Vector3 Pos, float Score)> CampCandidates()
        {
            List<(int Node, Vector3 Pos, float Score)> list = new();
            if (Nav == null || Nav.Camps.Length == 0) return list;

            Vector3 anchor = MyPos;
            if (Map != null && Map.BlueIndex >= 0 && Map.BlueIndex < Map.Spawns.Length)
                anchor = Map.Spawns[Map.BlueIndex].Position;

            foreach (NavMesh.CampSpot camp in Nav.Camps)
            {
                Vector3 p = Nav.Nodes[camp.Node].Pos;
                float dist = HorizontalDist(p, anchor);
                float score = camp.Score - dist * 0.035f;
                if (dist < 7f) score -= 3f;
                if (dist > 70f) score -= 2f;
                list.Add((camp.Node, p, score));
            }
            list.Sort((a, b) => b.Score.CompareTo(a.Score));
            return list;
        }

        private int CampSeed(int count)
        {
            int hash = 17;
            hash = hash * 31 + JoinedRoomId;
            string key = Map?.Key ?? "";
            for (int i = 0; i < key.Length; i++) hash = hash * 31 + key[i];
            hash &= 0x7fffffff;
            return hash % Math.Min(3, count);
        }

        private Vector3 GuardOffset()
        {
            float a = (MyId * 2.399963f + (float)Rng.NextDouble() * 0.5f) % (MathF.PI * 2f);
            float r = 0.8f + (MyId % 3) * 0.55f;
            return new Vector3(MathF.Sin(a) * r, 0f, MathF.Cos(a) * r);
        }

        /// <summary>Full 3D distance to the hold spot. Horizontal-only distance
        /// made bots "arrive" at the floor underneath a raised camp.</summary>
        private float CampDist()
        {
            Vector3 d = MyPos - CampPos;
            return MathF.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
        }

        /// <summary>Paths to one of the mined hold spots. Every survivor in a
        /// room picks the same camp; small per-bot offsets keep them from
        /// stacking on a single nav node.</summary>
        private bool TrySetCampPath(float now, int alternate, bool force)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;
            List<(int Node, Vector3 Pos, float Score)> camps = CampCandidates();
            if (camps.Count == 0) return false;

            if (CampRank < 0 || CampRank >= camps.Count) CampRank = CampSeed(camps.Count);
            if (alternate > 0) CampRank = (CampRank + alternate) % camps.Count;
            if (force && CampRank < 0) CampRank = 0;

            int limit = Math.Min(camps.Count, 5);
            int myComp = Nav.ComponentAt(MyPos);
            for (int attempt = 0; attempt < limit; attempt++)
            {
                int rank = (CampRank + attempt) % limit;
                (int node, Vector3 basePos, float score) = camps[rank];
                if (BadCamps.Contains(node)) continue;
                // Раньше требовался общий SCC со стартом. Drop-линки
                // односторонние, поэтому кемп ниже по уровню ложно
                // отбрасывался. Теперь — проверка достижимости по DAG.
                if (myComp >= 0 && !Nav.CanReachComp(myComp, node)) continue;

                int guard = Nav.NearestNode(basePos + GuardOffset(), 3.0f, 1.8f);
                Vector3 goal = guard >= 0 ? Nav.Nodes[guard].Pos : basePos;
                if (MathF.Abs(goal.Y - basePos.Y) > 1.4f) goal = basePos;
                if (!SetPath(goal, now, true)) continue;

                // The route must actually end on the camp level. A path that
                // stops at the floor under the spot used to leave survivors
                // piled against the wall while the game thought they arrived.
                if (Path.Count == 0 ||
                    MathF.Abs(Path[^1].Y - goal.Y) > 0.6f ||
                    HorizontalDist(Path[^1], goal) > 1.0f)
                    continue;

                if (!CampSet)
                    Trace($"[{Name}] camp rank={rank} ({basePos.X:F1},{basePos.Y:F1},{basePos.Z:F1}) score={score:F1}");
                CampRank = rank;
                CampNode = node;
                CampPos = basePos;
                CampSet = true;
                CampReached = false;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                DefenseGoal = true;
                GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                return true;
            }

            CampSet = false;
            return false;
        }

        /// <summary>When a zombie has no human in sight it sweeps the likely
        /// survivor camps instead of picking a random nav node.</summary>
        private bool TrySetCampHuntPath(float now)
        {
            if (Nav == null) return false;
            List<(int Node, Vector3 Pos, float Score)> camps = CampCandidates();
            int limit = Math.Min(camps.Count, 8);
            List<(int Node, Vector3 Pos, float Score)> picks = new();

            for (int i = 0; i < limit; i++)
            {
                (int node, Vector3 basePos, float baseScore) = camps[i];
                if (BadCamps.Contains(node)) continue;
                if (RecentCamps.TryGetValue(node, out float at) && now - at < 45f)
                    baseScore -= (45f - (now - at)) * 0.25f;
                baseScore += (float)Rng.NextDouble() * 4f;

                if (TacticMode == TacticFlank)
                {
                    Vector3 to = basePos - MyPos;
                    to.Y = 0f;
                    float len = to.Length();
                    if (len > 0.1f)
                    {
                        Vector3 side = new Vector3(-to.Z, 0f, to.X) / len;
                        baseScore += MathF.Abs(Vector3.Dot(basePos - MyPos, side)) * 0.08f;
                    }
                }
                picks.Add((node, basePos, baseScore));
            }

            picks.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (now >= NextHuntLogAt)
            {
                NextHuntLogAt = now + 8f;
                string top = picks.Count > 0 ? $"({picks[0].Pos.X:F1},{picks[0].Pos.Y:F1},{picks[0].Pos.Z:F1})" : "-";
                Trace($"[hunt] {Name} at=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1}) camps={camps.Count} picks={picks.Count} top={top} bad={BadCamps.Count}");
            }
            int tries = Math.Min(5, picks.Count);
            for (int k = 0; k < tries; k++)
            {
                int node = picks[k].Node;
                Vector3 goal = picks[k].Pos;
                if (TacticMode == TacticBait)
                {
                    // Watch the camp from a nearby angle instead of walking
                    // straight into the middle of it.
                    int offset = Nav.NearestNode(goal + GuardOffset() * 2.5f, 3.0f, 2.0f);
                    if (offset >= 0) goal = Nav.Nodes[offset].Pos;
                }

                if (SetPath(goal, now, true))
                {
                    Goal = goal;
                    GoalAt = now;
                    HasGoal = true;
                    DefenseGoal = false;
                    GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                }
                else if (TrySetClimbPath(now, goal))
                {
                    GoalAt = now;
                }
                else
                {
                    continue;
                }

                RecentCamps[node] = now;
                MarkVisited(node, now);
                return true;
            }
            return false;
        }

        private MapData? ResolveMap(string map, string category)
        {
            return MapLookup.Find(Shared.Maps, map, category, Mode == (byte)GameMode.ZombieSurvival);
        }

        private void CreateOrJoin(NetPeer peer)
        {
            if (CreateRoom >= 0)
            {
                NetDataWriter w = new();
                w.Put(Protocol.CCreateRoom);
                w.Put(string.IsNullOrEmpty(CreateRoomName) ? Name + " room" : CreateRoomName);
                w.Put("");
                w.Put((byte)CreateRoom);
                w.Put(RequestedMap);
                w.Put((byte)12);
                // Only (12) rooms carry the one weapon; 0 for every other mode.
                ushort onlyWeapon = CreateRoom == (byte)GameMode.Only &&
                                    Weapons.TryGet(Career.PrimaryId, out _)
                    ? (ushort)Career.PrimaryId
                    : (ushort)0;
                w.Put(onlyWeapon);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                LastJoinTry = ClockNow;
                Trace($"[{Name}] create room map={RequestedMap} mode={CreateRoom}");
            }
            else if (JoinRoom >= 0)
            {
                NetDataWriter w = new();
                w.Put(Protocol.CJoinRoom);
                w.Put(JoinRoom);
                w.Put("");
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                LastJoinTry = ClockNow;
            }
        }

        public void RequestRoomList()
        {
            if (Peer == null) return;
            NetDataWriter w = new();
            w.Put(Protocol.CRoomList);
            w.Put(Protocol.RoomListAllModes);
            Peer.Send(w, DeliveryMethod.ReliableOrdered);
        }

        public void LeaveRoom()
        {
            if (Peer != null)
            {
                NetDataWriter w = new();
                w.Put(Protocol.CLeaveRoom);
                Peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            Joined = false;
            JoinedRoomId = 0;
            DesiredRoom = -1;
            JoinRoom = -1;
            CreateRoom = -1;
            AutoCreatedRoom = false;
            Path.Clear();
            PathJumps.Clear();
                PathKinds.Clear();
            PathIndex = 0;
        }

        public void Start(string host, int port)
        {
            Host = host;
            Port = port;
            NextConnectAt = 0f;
            Connect();
        }

        public void Connect()
        {
            if (Peer != null) return;
            if (!NetStarted)
            {
                if (!Net.Start()) return;
                NetStarted = true;
            }
            Net.Connect(Host, Port, Protocol.ConnectionKey);
            NextConnectAt = ClockNow + 4f;
        }

        public void Poll(float dt, float now)
        {
            ClockNow = now;
            if (NetStarted) Net.PollEvents();
            if (Peer == null)
            {
                if (now >= NextConnectAt) Connect();
                return;
            }

            if (!Joined)
            {
                if (!Auto && JoinRoom < 0 && CreateRoom < 0 && Shared.RoomId > 0)
                    JoinRoom = Shared.RoomId;

                if (now - LastPingAt > 2f)
                {
                    LastPingAt = now;
                    NetDataWriter ping = new();
                    ping.Put(Protocol.CPing);
                    ping.Put(now);
                    Peer.Send(ping, DeliveryMethod.Unreliable);
                }

                if (now - LastJoinTry > 0.8f)
                {
                    if (CreateRoom >= 0)
                    {
                        LastJoinTry = now;
                        NetDataWriter w = new();
                        w.Put(Protocol.CCreateRoom);
                        w.Put(string.IsNullOrEmpty(CreateRoomName) ? Name + " room" : CreateRoomName);
                        w.Put("");
                        w.Put((byte)CreateRoom);
                        w.Put(RequestedMap);
                        w.Put((byte)12);
                        // Only (12) rooms carry the one weapon; 0 for every other mode.
                        ushort onlyWeapon = CreateRoom == (byte)GameMode.Only &&
                                            Weapons.TryGet(Career.PrimaryId, out _)
                            ? (ushort)Career.PrimaryId
                            : (ushort)0;
                        w.Put(onlyWeapon);
                        Peer.Send(w, DeliveryMethod.ReliableOrdered);
                    }
                    else if (JoinRoom >= 0)
                    {
                        LastJoinTry = now;
                        NetDataWriter j = new();
                        j.Put(Protocol.CJoinRoom);
                        j.Put(JoinRoom);
                        j.Put("");
                        Peer.Send(j, DeliveryMethod.ReliableOrdered);
                    }
                }
                return;
            }

            if (now < NextInputAt) return;
            NextInputAt = now + 1f / 30f;

            if (now >= NextWeaponAt)
            {
                SendWeapon();
                NextWeaponAt = now + 30f;
            }

            // A2: scanning for enemies, tracking them and pulling the trigger
            // runs on every 30 Hz input tick. Only the planner below (paths,
            // navmesh, cover, tactics, hearing) stays at 10-14 Hz: that is
            // what made the old 30 Hz AI too expensive for 120 bots.
            long combatStart = Stopwatch.GetTimestamp();
            UpdateCombat(now);
            CombatMs += (Stopwatch.GetTimestamp() - combatStart) * 1000.0 / Stopwatch.Frequency;
            CombatCalls++;

            // The input heartbeat runs every tick; the expensive AI runs at
            // 10 Hz. With 120 bots on one thread the old 30 Hz AI starved the
            // input, the server dropped everyone as AFK and they entered a
            // respawn/death loop.
            if (now >= NextThinkAt)
            {
                NextThinkAt = now + 0.05f + (float)Rng.NextDouble() * 0.03f;
                float aiDt = MathF.Max(0.01f, now - LastAiAt);
                LastAiAt = now;
                long aiStart = Stopwatch.GetTimestamp();
                UpdateAi(now, MathF.Min(aiDt, 0.35f));
                AiMs += (Stopwatch.GetTimestamp() - aiStart) * 1000.0 / Stopwatch.Frequency;
                AiCalls++;
            }

            // Оружие: опрос состояния, проактивная перезарядка и переход на
            // пистолет/нож. Кнопка Reload попадает в тот же CInput ниже.
            UpdateWeapon(now);

            SendInput(now);
        }

        /// <summary>
        /// Честный сетевой цикл оружия: раз в 0.2 с (5 Гц) спрашиваем сервер
        /// CWeaponQuery, по SWeaponState кэшируем mag/reserve/таймер. Сами
        /// решаем только когда перезарядиться и на какой слот перейти; все
        /// лимиты (кулдаун смены, скорость перезарядки) остаются на сервере.
        /// </summary>
        private void UpdateWeapon(float now)
        {
            if (Peer == null || !Joined) return;

            if (now >= NextWeaponQueryAt)
            {
                NextWeaponQueryAt = now + 0.2f;
                NetDataWriter q = new();
                q.Put(Protocol.CWeaponQuery);
                Peer.Send(q, DeliveryMethod.Unreliable);
            }

            if (!WpnStateValid || !MyAlive || Zombie)
            {
                ReloadRequested = false;
                return;
            }

            bool reloading = WpnReloading || MyReloading;
            if (reloading)
            {
                // Перезарядку не прерываем: смена слота на сервере её
                // отменяет, и прогресс теряется.
                ReloadRequested = false;
                return;
            }
            if (ReloadRequested && now - ReloadRequestedAt > 0.6f)
                ReloadRequested = false;

            bool dry = WpnMag <= 0 && WpnReserve <= 0;

            // Патронов нет ни в магазине, ни в запасе: пистолет, потом нож.
            if (dry && now - LastWeaponSwitchAt >= 0.45f)
            {
                int want = WpnSlot == 2 ? 1 : WpnSlot == 1 ? 0 : -1;
                if (want >= 0)
                {
                    WantPrimary = false;
                    SwitchWeapon(want, now);
                    DrySwitches++;
                    return;
                }
            }

            // Основное снова доступно (респавн): возвращаемся на слот 2.
            if (WantPrimary && WpnSlot != 2 && now - LastWeaponSwitchAt >= 0.45f)
            {
                SwitchWeapon(2, now);
                return;
            }

            // Проактивная перезарядка: не стреляем и магазин ниже 35%.
            int magMax = Math.Max(1, WpnMagMax);
            if (!OutFire && !Firing && WpnReserve > 0 &&
                WpnMag * 100 < magMax * 35 &&
                !ReloadRequested && now >= NextReloadAt)
            {
                ReloadRequested = true;
                ReloadRequestedAt = now;
                NextReloadAt = now + 0.8f;
                Reloads++;
            }
        }

        /// <summary>Смена слота тем же CSelectWeapon, что и раньше.</summary>
        private void SwitchWeapon(int slot, float now)
        {
            if (Peer == null || !Joined || Zombie) return;
            int id = slot == 0 ? 17 : slot == 1 ? Career.PistolId : Career.PrimaryId;
            int skin = slot == 0 ? 0 : slot == 1 ? Career.PistolSkin : Career.PrimarySkin;
            // Only the 46 ids of the 5.0.5 table exist. A bad career id is
            // replaced by the slot default, never sent as a bogus weapon.
            if (!Weapons.FitsSlot(id, slot, out _)) id = Room.SlotDefaults[slot];
            if (skin > 0 && !BotSkins.IsValid(id, skin)) skin = 0;
            WeaponSlot = slot;
            WeaponId = id;
            WeaponSkinId = skin;
            LastWeaponSwitchAt = now;
            WpnStateValid = false;
            NextWeaponQueryAt = 0f; // сразу уточняем патроны нового слота
            ReloadRequested = false;
            NetDataWriter w = new();
            w.Put(Protocol.CSelectWeapon);
            w.Put((byte)slot);
            w.Put((ushort)id);
            w.Put((ushort)skin);
            w.Put((byte)0); // stickers: the bot owns none yet (F7)
            Peer.Send(w, DeliveryMethod.ReliableOrdered);
            Trace($"[{Name}] weapon slot={slot} id={id} dry={DrySwitches}");
        }

        /// <summary>
        /// CTeam v8: the bot team and its three character-skin slots. Sent
        /// once after SJoinOk, where the 5.0.5 client sends it on spawn. The
        /// server applies the skins even when the team is already our team.
        /// </summary>
        private void SendTeam()
        {
            if (Peer == null || !Joined) return;
            NetDataWriter w = new();
            w.Put(Protocol.CTeam);
            w.Put((byte)MyTeam);
            w.Put((byte)SkinHead);
            w.Put((byte)SkinBody);
            w.Put((byte)SkinLegs);
            Peer.Send(w, DeliveryMethod.ReliableOrdered);
            Trace($"[{Name}] team={MyTeam} skins={SkinHead}/{SkinBody}/{SkinLegs}");
        }

        private void SendWeapon()
        {
            if (Peer == null) return;
            int slot = Zombie ? 0 : WeaponSlot;
            int id = Zombie ? 17 : WeaponId;
            int skin = Zombie ? 0 : WeaponSkinId;
            if (!Weapons.FitsSlot(id, slot, out _)) id = Room.SlotDefaults[slot];
            if (skin > 0 && !BotSkins.IsValid(id, skin)) skin = 0;
            NetDataWriter w = new();
            w.Put(Protocol.CSelectWeapon);
            w.Put((byte)slot);
            w.Put((ushort)id);
            w.Put((ushort)skin);
            w.Put((byte)0); // stickers: the bot owns none yet (F7)
            Peer.Send(w, DeliveryMethod.ReliableOrdered);
            Trace($"[{Name}] select weapon slot={slot} id={id}");
        }

        private void UpdateAi(float now, float dt)
        {
            bool zombieMode = Mode == 7;
            bool survivor = zombieMode && !Zombie;
            bool zombie = zombieMode && Zombie;
            bool tdm = !survivor && !zombie;
            PathJumpWaiting = false;
            if (now >= TacticUntil) ChooseTactic(now, survivor, zombie, tdm);

            if (now >= TravelAt)
            {
                Traveled += HorizontalDist(MyPos, TravelFrom);
                TravelFrom = MyPos;
                TravelAt = now + 1f;
            }

            bool hasVisible;
            int visibleId;
            float visibleDist;
            if (zombieMode)
            {
                // Zombie and survivor perception stays on the slow tick: both
                // keep their own aim and fire code further down.
                hasVisible = ScanTargets(now, out visibleId, out visibleDist);
            }
            else
            {
                // A2: the 30 Hz combat tick already scanned and acquired.
                hasVisible = now - LastVisibleAt < BotTune.VisibleGrace;
                visibleId = VisibleTargetId;
                visibleDist = VisibleDist;
            }
            foreach (int vid in VisibleNow)
            {
                if (Targets.TryGetValue(vid, out var vt))
                    RememberEnemy(vid, vt.Pos, now);
            }
            Vector3 visiblePos = hasVisible ? VisiblePos : Vector3.Zero;
            float visibleYaw = VisibleYaw;
            float visiblePitch = VisiblePitch;

            if (!hasVisible)
            {
                // Keep TargetId as short-term memory: reacquiring the same
                // enemy shortly after should not look like a brand-new target.
                // If the enemy just stepped behind cover, go and check that
                // corner once, then forget it.
                if (TargetId >= 0 && now - LastTargetSeenAt < 0.45f &&
                    Memory.TryGetValue(TargetId, out var lastSeen) &&
                    now - lastSeen.At < 1.2f && now >= NextInvestigateAt &&
                    HorizontalDist(MyPos, lastSeen.Pos) < 28f)
                {
                    NextInvestigateAt = now + 4.5f;
                    InvestigatePos = lastSeen.Pos;
                    InvestigateUntil = now + 4f;
                    InvestigateId = TargetId;
                }
            }

            if (hasVisible)
            {
                Memory[visibleId] = (visiblePos, now);
                if (visibleId == InvestigateId) InvestigateUntil = 0f;
            }

            UpdateSoundAim(now);
            bool soundAiming = !hasVisible && HasSound && now - SoundAt < 4.5f && SoundAimReady;
            bool investigating = !hasVisible && now < InvestigateUntil;
            if (investigating && HorizontalDist(MyPos, InvestigatePos) < 3f)
            {
                InvestigateUntil = 0f;
                investigating = false;
            }

            Vector3 threat = Vector3.Zero;
            float threatDist = 0f;
            int threatId = -1;
            bool hasThreat = false;
            if (survivor) hasThreat = TryNearestThreat(2, 48f, out threat, out threatDist, out threatId);
            else if (zombie) hasThreat = TryNearestKnownThreat(now, out threat, out threatDist, out threatId);

            if (hasThreat)
            {
                LastThreat = threat;
                LastThreatAt = now;
                HasLastThreat = true;
            }

            Vector3 wish = Vector3.Zero;
            bool fireNow = false;
            bool sprint = false;
            bool jumpNow = false;

            bool covering = now < CoverUntil;
            bool lowHp = MyHealth < MyMaxHealth * BotTune.CoverHpFrac;
            bool reloadGate = MyReloading || WpnReloading;
            // Cover only while nobody is in sight or while reloading: running
            // behind a wall with a visible enemy just made the bots silent.
            // Перезарядка — повод реально уйти за стену, а не стоять с пустым
            // магазином на линии огня.
            if (!PathClimbing && !covering && now >= NextCoverAt &&
                (reloadGate || (lowHp && !hasVisible)) &&
                (hasVisible || (HasSound && now - SoundAt < 4f)))
            {
                Vector3 threatPos = hasVisible ? visiblePos : SoundPos;
                if (TrySetCoverPath(now, threatPos))
                {
                    NextCoverAt = now + 2.5f;
                    // Держим укрытие до конца перезарядки, затем возвращаемся.
                    float coverFor = reloadGate
                        ? MathF.Max(2.4f, WpnReloadEndMs / 1000f + 0.4f)
                        : 2.4f;
                    CoverUntil = now + coverFor;
                    covering = true;
                    if (reloadGate) CoverReloads++;
                    Trace($"[{Name}] cover reload={reloadGate} hp={MyHealth:F0}");
                }
                else
                {
                    // Укрытие не нашлось с первого раза: иначе кулдаун 2.5 с
                    // съедал всю перезарядку и бот стоял на линии огня.
                    NextCoverAt = now + 0.9f;
                }
            }

            bool suppressHold = false;
            if (Suppressed)
            {
                float quiet = now - SuppressedAt;
                if (quiet > 1.5f)
                {
                    Suppressed = false;
                    SuppressedStartAt = -100f;
                }
                else if (now - SuppressedStartAt > BotTune.SuppressFlankAfter && !PathClimbing)
                {
                    // The enemy has held this line for a moment: stop waiting
                    // and take another angle instead of standing behind the
                    // same wall for the whole round.
                    Suppressed = false;
                    SuppressedStartAt = -100f;
                    SuppressExitUntil = now + 1.0f;
                    if (TrySetSuppressFlank(now))
                    {
                        CoverUntil = now + 1.6f;
                        covering = true;
                    }
                }
                else if (quiet < 0.30f && !PathClimbing)
                {
                    suppressHold = true;
                }
            }

            if (suppressHold)
            {
                // No longer a statue: slide sideways off the line the bullets
                // came from while still facing the threat.
                Vector3 away = SuppressFrom - MyPos;
                away.Y = 0f;
                if (away.LengthSquared() > 0.01f)
                {
                    away = Vector3.Normalize(away);
                    Vector3 side = new Vector3(-away.Z, 0f, away.X) * AvoidSide;
                    wish = ChooseDirection(side * BotTune.SuppressStep - away * BotTune.SuppressBack, 1.6f);
                    if (wish.LengthSquared() < 0.0001f) wish = side * 0.8f;
                }
                jumpNow = false;
                sprint = false;
            }
            else if (PathClimbing)
            {
                // Finish the ladder before doing anything else. Seeing a
                // survivor from halfway up the shaft used to switch the bot
                // to chase mode, and it dropped straight back into the pit.
                if (FollowPath(now, out wish, out bool climbJump))
                {
                    if (climbJump) jumpNow = true;
                }
                else
                {
                    wish = Vector3.Zero;
                }
            }
            else if (covering)
            {
                if (FollowPath(now, out wish, out bool coverJump))
                {
                    if (coverJump) jumpNow = true;
                }
                else
                {
                    // The cover route vanished. Do not freeze: slide away from
                    // the threat and keep the fight.
                    Vector3 from = hasVisible ? visiblePos : SuppressFrom;
                    Vector3 away = MyPos - from;
                    away.Y = 0f;
                    CoverUntil = 0f;
                    if (away.LengthSquared() > 0.01f)
                        wish = ChooseDirection(Vector3.Normalize(away), 1.8f);
                }
            }
            else if (survivor)
            {
                // Survivors hold a mined camp spot instead of drifting around
                // the map. Only a zombie that actually climbs into the spot
                // forces them to relocate.
                bool breached = hasThreat && threatDist < 4.2f && threat.Y > MyPos.Y - 1.2f;

                if (breached)
                {
                    if (now >= NextRepathAt && !PathClimbing && (!CampSet || now - GoalAt > 6f))
                    {
                        NextRepathAt = now + 0.9f + (float)Rng.NextDouble() * 0.5f;
                        CampSet = false;
                        if (!TrySetCampPath(now, 1, true))
                        {
                            if (!TrySetFleePath(now, threat)) HasGoal = false;
                        }
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else if (HasGoal)
                    {
                        // Маршрута нет: вплотную и по видимости — прямо,
                        // иначе шаг к узлу навмеша. В стену не идём.
                        wish = NoPathStep(Goal, 2.2f);
                        if (wish.LengthSquared() < 0.0001f) jumpNow = true;
                    }
                    sprint = true;
                }
                else
                {
                    bool noPath = Path.Count == 0 || PathIndex >= Path.Count;
                    bool needCamp = !CampSet || !HasGoal || noPath ||
                                    (!PathClimbing && now - GoalAt > 10f && CampDist() > 5f);
                    if (needCamp && now >= NextCampTryAt)
                    {
                        // A missing route is retried soon; a failed camp is
                        // blacklisted by the stuck handler, not by waiting.
                        NextCampTryAt = now + (noPath ? 1.2f : 3.5f);
                        if (!TrySetCampPath(now, 0, false))
                        {
                            if (!TrySetDefensePath(now)) TrySetPatrolPath(now);
                        }
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else if (CampSet && !CampReached)
                    {
                        // Маршрут пропал. Прямо к точке сбора — только
                        // вплотную и по видимости, иначе обход по навмешу;
                        // застрявший кемп снимет обработчик stuck.
                        wish = NoPathStep(CampPos, 2.2f);
                    }
                    else if (HasGoal && !CampSet)
                    {
                        wish = NoPathStep(Goal, 2.2f);
                        if (wish.LengthSquared() < 0.0001f) jumpNow = true;
                    }

                    float campDist = CampSet ? CampDist() : 999f;
                    float campDy = CampSet ? MathF.Abs(MyPos.Y - CampPos.Y) : 0f;
                    bool atPost = CampSet && HasGoal
                        ? HorizontalDist(MyPos, Goal) < 1.5f && MathF.Abs(MyPos.Y - Goal.Y) < 1.2f
                        : campDist < 3.2f && campDy < 1.2f;
                    if (atPost)
                    {
                        if (CampSet && !CampReached)
                        {
                            CampReached = true;
                            Trace($"[{Name}] camp reached ({CampPos.X:F1},{CampPos.Y:F1},{CampPos.Z:F1}) at y={MyPos.Y:F1}");
                        }
                        // On the spot: stop pacing, watch the approach.
                        wish = Vector3.Zero;
                        GoalAt = now;
                        if (hasThreat)
                        {
                            float ty = MathF.Atan2(threat.X - MyPos.X, threat.Z - MyPos.Z) * Rad2Deg;
                            if (!hasVisible) Yaw = MoveAngle(Yaw, ty, AiStep(150f, dt));
                        }
                        else if (now >= NextScanAt)
                        {
                            NextScanAt = now + 2.4f + (float)Rng.NextDouble() * 2.8f;
                            ScanYaw = Yaw + ((float)Rng.NextDouble() - 0.5f) * 110f;
                        }
                        if (!hasVisible && !hasThreat) Yaw = MoveAngle(Yaw, ScanYaw, AiStep(55f, dt));

                        // Shift to another point inside the spot now and then
                        // instead of standing frozen for the whole round.
                        if (now >= NextPeekAt && !hasVisible)
                        {
                            NextPeekAt = now + 3.2f + (float)Rng.NextDouble() * 4f;
                            if (Nav != null)
                            {
                                Vector3 jitter = new(
                                    ((float)Rng.NextDouble() - 0.5f) * 3.2f, 0f,
                                    ((float)Rng.NextDouble() - 0.5f) * 3.2f);
                                int guard = Nav.NearestNode(CampPos + jitter, 2.6f, 1.6f);
                                if (guard >= 0)
                                {
                                    Vector3 gp = Nav.Nodes[guard].Pos;
                                    if (SetPath(gp, now, true))
                                    {
                                        Goal = gp;
                                        GoalAt = now;
                                        HasGoal = true;
                                        DefenseGoal = true;
                                    }
                                }
                            }
                        }
                    }
                    else if (CampSet && !CampReached && !PathClimbing &&
                             campDist < 4.5f && campDy > 1.6f)
                    {
                        // Standing on the floor under the hold spot and the
                        // route ends there: this camp cannot be entered from
                        // this side. Drop it instead of staring at the wall.
                        BadCamps.Add(CampNode);
                        Trace($"[{Name}] camp unreachable below node={CampNode} dy={campDy:F1}");
                        CampSet = false;
                        CampRank = -1;
                        CampNode = -1;
                        CampReached = false;
                        NextCampTryAt = 0f;
                        HasGoal = false;
                        DefenseGoal = false;
                    }
                }
            }
            else if (zombie)
            {
                if (hasThreat)
                {
                    float dy = threat.Y - MyPos.Y;
                    bool tooHigh = dy > 2.5f && !PathClimbing;

                    if (!PathClimbing && (now >= NextRepathAt || !HasGoal ||
                        now - GoalAt > 2.5f || HorizontalDist(threat, PathGoal) > 2.6f))
                    {
                        NextRepathAt = now + 0.50f + (float)Rng.NextDouble() * 0.35f;
                        if (!TrySetChasePath(now, threat))
                        {
                            HasGoal = false;
                            if (tooHigh)
                            {
                                // Do not stand under a survivor on another
                                // floor and stare at the ceiling. Remember
                                // that this one is not reachable for now.
                                if (threatId >= 0)
                                {
                                    BadThreatId = threatId;
                                    BadThreatUntil = now + 5f;
                                }
                                Trace($"[vertical] {Name} drop threat={threatId} dy={dy:F1} map={Map?.Key ?? "?"}");
                            }
                        }
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else if (HasGoal)
                    {
                        // Путь пропал: прямо к цели — только вплотную и по
                        // видимости, иначе обход по узлам навмеша (не в стену).
                        wish = NoPathStep(Goal, 2.0f);
                    }
                    else if (!tooHigh)
                    {
                        // Прямой заход только вплотную и по видимости: зомби
                        // за углом обходит по навмешу, а не стирает стену.
                        wish = NoPathStep(threat, 2.0f);
                    }

                    float hd = HorizontalDist(MyPos, threat);
                    if (!tooHigh && threat.Y > MyPos.Y + 0.45f && hd < 3.4f)
                    {
                        Vector3 up = threat - MyPos;
                        up.Y = 0f;
                        if (up.LengthSquared() > 0.01f)
                            wish = ChooseDirection(Vector3.Normalize(up), 2.0f);
                        if (wish.LengthSquared() < 0.0001f || hd < 2.3f) jumpNow = true;
                    }
                    sprint = !tooHigh;
                }
                else if (HasLastThreat && now - LastThreatAt < 12f &&
                         LastThreat.Y - MyPos.Y <= 2.5f)
                {
                    if (now >= NextRepathAt || !HasGoal ||
                        HorizontalDist(LastThreat, PathGoal) > 3f)
                    {
                        NextRepathAt = now + 0.8f;
                        if (!TrySetChasePath(now, LastThreat)) HasGoal = false;
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else if (HasGoal)
                    {
                        // Путь пропал: прямо к цели — только вплотную и по
                        // видимости, иначе обход по узлам навмеша (не в стену).
                        wish = NoPathStep(Goal, 2.0f);
                    }
                    sprint = true;
                }
                else if (TryGetMemoryLead(now, 45f, out int memId, out Vector3 memPos, out float memAge))
                {
                    // The survivor is not visible and has not shot for a
                    // while, but we remember where they were. Check that
                    // area instead of running the same camp route again.
                    LastMemoryLeadId = memId;
                    LastMemoryLeadAt = now;
                    if (now >= NextMemoryCheckAt)
                    {
                        NextMemoryCheckAt = now + 8f + (float)Rng.NextDouble() * 5f;
                        InvestigatePos = memPos;
                        InvestigateUntil = now + 9f;
                        InvestigateId = memId;
                    }
                    if (now >= NextRepathAt || !HasGoal ||
                        HorizontalDist(memPos, PathGoal) > 3f)
                    {
                        NextRepathAt = now + 0.8f;
                        if (!TrySetChasePath(now, memPos)) HasGoal = false;
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else if (HasGoal)
                    {
                        // Путь пропал: прямо к цели — только вплотную и по
                        // видимости, иначе обход по узлам навмеша (не в стену).
                        wish = NoPathStep(Goal, 2.0f);
                    }
                    sprint = memAge < 10f;
                }
                else if (Move)
                {
                    if (!PathClimbing &&
                        (!HasGoal || now - GoalAt > 12f || HorizontalDist(MyPos, Goal) < 2.0f))
                    {
                        if (!TrySetCampHuntPath(now) && !TrySetRoamPath(now)) TryPickGoal(now);
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else if (HasGoal)
                    {
                        // Путь пропал: прямо к цели — только вплотную и по
                        // видимости, иначе обход по узлам навмеша (не в стену).
                        wish = NoPathStep(Goal, 2.0f);
                    }
                }
            }
            else if (hasVisible)
            {
                if (visibleDist > 26f)
                {
                    if (now >= NextRepathAt || !HasGoal ||
                        HorizontalDist(visiblePos, PathGoal) > 3f)
                    {
                        NextRepathAt = now + 0.6f;
                        if (!TrySetChasePath(now, visiblePos)) HasGoal = false;
                    }

                    if (FollowPath(now, out wish, out bool pathJump))
                    {
                        if (pathJump) jumpNow = true;
                    }
                    else
                    {
                        // Виден, но маршрута нет: подходим по узлам навмеша,
                        // прямое движение — только вплотную и по видимости.
                        wish = NoPathStep(visiblePos, 2.2f);
                    }
                    sprint = true;
                }
                else
                {
                    if (now >= NextStrafeAt)
                    {
                        NextStrafeAt = now + BotTune.StrafeMin + (float)Rng.NextDouble() * BotTune.StrafeJitter;
                        if (Rng.NextDouble() < BotTune.StrafeFlip) StrafeDir = -StrafeDir;
                    }

                    // A3: humans do not only shuffle sideways. Every few
                    // seconds the bot commits to a short push in, so the fight
                    // moves instead of two bots orbiting one spot.
                    if (now >= NextPushAt)
                    {
                        NextPushAt = now + BotTune.PushEveryMin + (float)Rng.NextDouble() * BotTune.PushEveryJitter;
                        PushUntil = now + BotTune.PushMin + (float)Rng.NextDouble() * BotTune.PushJitter;
                    }

                    Vector3 to = visiblePos - MyPos;
                    to.Y = 0f;
                    to = to.LengthSquared() > 0.0001f ? Vector3.Normalize(to) : new Vector3(0f, 0f, 1f);
                    Vector3 side = new Vector3(-to.Z, 0f, to.X) * StrafeDir;
                    if (visibleDist < 7f) wish = -to * 0.6f + side * 0.8f;
                    else if (lowHp) wish = -to * BotTune.KiteBack + side * BotTune.KiteSide;
                    else if (now < PushUntil && visibleDist > 4.5f) wish = to * 0.75f + side * 0.45f;
                    else wish = side * 0.8f + to * 0.2f;
                    wish = ChooseDirection(wish, 2.2f);
                    sprint = true;
                }
            }
            else if (tdm)
            {
                // No wallhack. The bot goes to the last seen enemy, to the
                // corner of the latest gunshot, or patrols toward the middle
                // of the map and lets the fight come to it.
                Vector3 lead = Vector3.Zero;
                bool hasLead = false;
                if (investigating)
                {
                    lead = InvestigatePos;
                    hasLead = true;
                }
                else if (HasSound && now - SoundAt < 6f)
                {
                    lead = SoundAimReady ? SoundAim : SoundPos;
                    hasLead = true;
                }
                else if (TryGetMemoryLead(now, 40f, out int memId, out Vector3 memPos, out float memAge))
                {
                    // Last known position, not a random patrol point. If
                    // the enemy is gone, the bot still checks the area.
                    lead = memPos;
                    hasLead = true;
                    if (now >= NextMemoryCheckAt)
                    {
                        NextMemoryCheckAt = now + 7f + (float)Rng.NextDouble() * 6f;
                        InvestigatePos = memPos;
                        InvestigateUntil = now + 8f;
                        InvestigateId = memId;
                    }
                }

                if (hasLead)
                {
                    if (!PathClimbing && (now >= NextRepathAt || !HasGoal ||
                        HorizontalDist(Goal, lead) > 5f || now - GoalAt > 5f))
                    {
                        NextRepathAt = now + 1.4f + (float)Rng.NextDouble() * 0.9f;
                        if (!TrySetChasePath(now, lead))
                        {
                            if (!TrySetAdvancePath(now, lead)) HasGoal = false;
                        }
                    }
                }
                else if (!PathClimbing && (!HasGoal || now - GoalAt > 12f ||
                          HorizontalDist(MyPos, Goal) < 2f) &&
                         now >= NextGoalRetryAt)
                {
                    if (!TrySetTdmPath(now))
                    {
                        // Every candidate was unreachable (different navmesh
                        // component). Retrying 24 goals every tick was the
                        // source of tens of thousands of failed paths.
                        NextGoalRetryAt = now + 1.5f;
                        TryPickGoal(now);
                    }
                    else NextGoalRetryAt = 0f;
                }

                if (FollowPath(now, out wish, out bool pathJump))
                {
                    if (pathJump) jumpNow = true;
                }
                else if (HasGoal)
                {
                    // Без маршрута — обход по навмешу, а не сквозь геометрию.
                    wish = NoPathStep(Goal, 2.2f);
                }

                sprint = hasLead && HorizontalDist(MyPos, lead) > 10f;
            }
            else if (Move)
            {
                if (!PathClimbing && (!HasGoal || now - GoalAt > 20f ||
                     HorizontalDist(MyPos, Goal) < 1.6f) &&
                    now >= NextGoalRetryAt)
                {
                    if (!TrySetRoamPath(now))
                    {
                        NextGoalRetryAt = now + 1.5f;
                        if (Nav == null) TryPickGoal(now);
                    }
                    else NextGoalRetryAt = 0f;
                }

                if (FollowPath(now, out wish, out bool pathJump))
                {
                    if (pathJump) jumpNow = true;
                }
                else if (HasGoal)
                {
                    // Без маршрута — обход по навмешу, а не сквозь геометрию.
                    wish = NoPathStep(Goal, 2.2f);
                }
            }

            // Face the direction of travel. Running backwards in this game is
            // slow, so a fleeing player naturally looks where they run, except
            // a survivor with a visible zombie: that one kites and shoots.
            // TDM bots used to skip this branch entirely and stared at the
            // horizon while strafing sideways.
            if ((survivor || zombie || tdm) && wish.LengthSquared() > 0.01f)
            {
                bool faceTarget = (zombie && hasVisible && threatDist < 3.6f) ||
                                  (survivor && hasVisible) ||
                                  (tdm && hasVisible);
                // A burst that is finishing on the last seen point owns the
                // aim; do not let the walk direction pull it away.
                bool finishing = tdm && !hasVisible && LastAimValid &&
                                 now < FireUntil &&
                                 now - LastTargetSeenAt < BotTune.FireMemory;
                if (!faceTarget && !soundAiming && !finishing)
                {
                    float moveYaw = MathF.Atan2(wish.X, wish.Z) * Rad2Deg;
                    float turn = zombie ? 300f : tdm ? 250f : 240f;
                    Yaw = MoveAngle(Yaw, moveYaw, AiStep(turn, dt));
                }
            }

            // Hearing: turn toward the corner the shot came from, even if it
            // is behind us. Vision still has to confirm before firing.
            if (soundAiming)
            {
                float ty = MathF.Atan2(SoundAim.X - MyPos.X, SoundAim.Z - MyPos.Z) * Rad2Deg;
                float tp = -MathF.Atan2(SoundAim.Y - (MyPos.Y + 1.62f),
                                        MathF.Max(0.05f, HorizontalDist(SoundAim, MyPos))) * Rad2Deg;
                Yaw = MoveAngle(Yaw, ty, AiStep(300f, dt));
                Pitch = MoveValue(Pitch, tp, 220f * dt);
            }

            if (survivor)
            {
                if (hasVisible)
                {
                    float targetYaw = MathF.Atan2(visiblePos.X - MyPos.X, visiblePos.Z - MyPos.Z) * Rad2Deg;
                    Yaw = MoveAngle(Yaw, targetYaw, AiStep(420f, dt));
                    Pitch = MoveValue(Pitch, visiblePitch, 340f * dt);
                    float err = MathF.Abs(AngleDelta(Yaw, targetYaw)) + MathF.Abs(Pitch - visiblePitch);
                    fireNow = UpdateBurst(now, err, 9f + (1f - AimSkill) * 6f, 0.1f);
                }
                else if (!hasThreat)
                {
                    Pitch = MoveValue(Pitch, 0f, 120f * dt);
                }
            }
            else if (zombie)
            {
                if (hasVisible)
                {
                    float targetYaw = MathF.Atan2(visiblePos.X - MyPos.X, visiblePos.Z - MyPos.Z) * Rad2Deg;
                    if (threatDist < 4.2f)
                    {
                        Yaw = MoveAngle(Yaw, targetYaw, AiStep(460f, dt));
                        Pitch = MoveValue(Pitch, visiblePitch, 380f * dt);
                    }
                    float angle = MathF.Abs(AngleDelta(Yaw, targetYaw));
                    float vdiff = MathF.Abs(visiblePos.Y + 1.0f - MyPos.Y);
                    fireNow = CanFire && visibleDist < 2.5f && vdiff < 1.9f && angle < 40f;
                }
                else
                {
                    fireNow = false;
                }
            }
            else if (tdm)
            {
                // A2: TDM aiming and the trigger live in UpdateCombat and run
                // on every 30 Hz input tick. The planner only keeps the idle
                // scan and lets the pitch settle.
                if (!hasVisible && wish.LengthSquared() < 0.01f)
                {
                    if (now >= NextScanAt)
                    {
                        NextScanAt = now + 2.2f + (float)Rng.NextDouble() * 3.2f;
                        ScanYaw = Yaw + ((float)Rng.NextDouble() - 0.5f) * 130f;
                    }
                    Yaw = MoveAngle(Yaw, ScanYaw, AiStep(45f, dt));
                }
                if (!hasVisible) Pitch = MoveValue(Pitch, 0f, 55f * dt);
            }

            // Reloading is the only hard gate now. Cover and suppression no
            // longer silence a bot that can see its target (the server rejects
            // shots during reload anyway).
            if (reloadGate || (covering && !hasVisible) || (suppressHold && !hasVisible)) fireNow = false;

            // Perceived reaction: time from the first frame the enemy was
            // visible to the first shot. For TDM this is logged inside the
            // 30 Hz combat tick; survivor keeps its slow tick.
            if (Mode == 7)
                LogReaction(now, hasVisible, fireNow, visibleYaw, visibleDist);

            // Climb links: pitch at the landing node and let the free-fly
            // volume carry us. Shooting while flying is not human-like, so
            // suspend it for the climb.
            if (PathClimbing && Path.Count > PathIndex)
            {
                Vector3 cto = PathClimbTarget - MyPos;
                float chd = MathF.Sqrt(cto.X * cto.X + cto.Z * cto.Z);
                float cyaw = chd > 0.08f ? MathF.Atan2(cto.X, cto.Z) * Rad2Deg : Yaw;
                Yaw = MoveAngle(Yaw, cyaw, AiStep(240f, dt));
                Pitch = MoveValue(Pitch, PathClimbPitch, 170f * dt);
                fireNow = false;
            }

            // Humans do not change movement direction every server tick.
            // A3: but while shooting the direction has to follow the enemy,
            // otherwise a strafe holds a stale vector for 0.19 s and the bot
            // walks into the wall it was avoiding.
            if (now >= NextDecisionAt)
            {
                NextDecisionAt = now + (hasVisible
                    ? BotTune.CombatDecide
                    : 0.09f + (float)Rng.NextDouble() * 0.10f);
                HeldWish = wish;
            }
            wish = HeldWish;

            if (suppressHold)
            {
                jumpNow = false;
                sprint = false;
            }
            else if (wish.LengthSquared() > 0.01f && !PathClimbing && !covering && !jumpNow &&
                     !(hasVisible && visibleDist < 10f) && now - SuppressedAt > 0.9f)
            {
                // Small pauses and side steps. Bots that only ever run in a
                // straight line are easy to pre-aim.
                if (now >= NextMicroAt)
                {
                    NextMicroAt = now + 1.1f + (float)Rng.NextDouble() * 2.2f;
                    double roll = Rng.NextDouble();
                    if (roll < 0.22 && !hasVisible)
                    {
                        PauseUntil = now + 0.12f + (float)Rng.NextDouble() * 0.35f;
                    }
                    else if (roll < 0.62)
                    {
                        MicroUntil = now + 0.28f + (float)Rng.NextDouble() * 0.55f;
                        MicroSide = Rng.Next(2) == 0 ? -1 : 1;
                    }
                }
                if (now < PauseUntil)
                {
                    wish = Vector3.Zero;
                }
                else if (now < MicroUntil)
                {
                    Vector3 side = new Vector3(-wish.Z, 0f, wish.X) * MicroSide;
                    Vector3 mixed = wish * (0.72f + (float)Rng.NextDouble() * 0.12f) + side * 0.48f;
                    if (mixed.LengthSquared() > 0.0001f)
                    {
                        Vector3 steer = ChooseDirection(Vector3.Normalize(mixed), 1.15f);
                        if (steer.LengthSquared() > 0.0001f) wish = steer;
                    }
                }
            }

            if (!sprint && now >= NextWalkAt)
            {
                NextWalkAt = now + 7f + (float)Rng.NextDouble() * 9f;
                if (Rng.NextDouble() < 0.3) WalkUntil = now + 1f + (float)Rng.NextDouble() * 2f;
            }
            if (!sprint && now < WalkUntil) wish *= 0.55f;

            // Circling detection: the bot is moving, but its position stays
            // inside a 1.3 m box. Clear the route and commit to one side.
            if (now >= NextPosSampleAt)
            {
                NextPosSampleAt = now + 0.3f;
                RecentPositions.Add(MyPos);
                if (RecentPositions.Count > 10) RecentPositions.RemoveAt(0);
            }
            if (Move && wish.LengthSquared() > 0.01f && !CampReached && !PathClimbing &&
                !PathJumpWaiting && RecentPositions.Count >= 8 && now - GoalAt > 2.5f)
            {
                Vector3 min = RecentPositions[0];
                Vector3 max = RecentPositions[0];
                for (int i = 1; i < RecentPositions.Count; i++)
                {
                    min = Vector3.Min(min, RecentPositions[i]);
                    max = Vector3.Max(max, RecentPositions[i]);
                }
                if (HorizontalDist(min, max) < 1.3f)
                {
                    CircleEvents++;
                    RecentPositions.Clear();
                    Path.Clear();
                    PathJumps.Clear();
                    PathKinds.Clear();
                    PathIndex = 0;
                    JumpIndex = -1;
                    HasGoal = false;
                    DefenseGoal = false;
                    // A camp the bot cannot physically enter used to be
                    // re-picked immediately, so the whole squad circled at
                    // its base forever. Blacklist it on the spot.
                    if (CampSet && CampNode >= 0)
                    {
                        BadCamps.Add(CampNode);
                        if (CircleEvents % 20 == 1)
                            Trace($"[circle] {Name} drop camp node={CampNode} map={Map?.Key ?? "?"} at=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1})");
                        CampSet = false;
                        CampRank = -1;
                        CampNode = -1;
                        CampReached = false;
                        NextCampTryAt = 0f;
                    }
                    else if (CircleEvents % 20 == 1)
                    {
                        Trace($"[circle] {Name} map={Map?.Key ?? "?"} at=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1})");
                    }
                    AvoidSide = -AvoidSide;
                    AvoidUntil = now + 1.8f;
                    NextGoalRetryAt = now + 0.8f;
                    if (tdm) TrySetTdmPath(now);
                    else TrySetRoamPath(now, 8f);
                }
            }

            // Stuck detection: re-route, and try a jump only when the route is blocked.
            if (now >= NextStuckAt)
            {
                NextStuckAt = now + 0.7f;
                float moved = PathClimbing ? (MyPos - StuckPos).Length() : HorizontalDist(MyPos, StuckPos);
                if (Move && wish.LengthSquared() > 0.01f && moved < 0.18f &&
                    !PathJumpWaiting && !PathClimbing)
                {
                    Stuck++;
                    StuckStreak++;
                }
                else
                {
                    Stuck = 0;
                    StuckStreak = 0;
                }
                // A climb or a scripted jump is slow on purpose; never let
                // strikes collected before it fire in the middle of it.
                if (PathClimbing || PathJumpWaiting) Stuck = 0;
                StuckPos = MyPos;
                if (Stuck >= 2 && !PathClimbing && !PathJumpWaiting)
                {
                    Stuck = 0;
                    StuckEvents++;
                    if (StuckEvents % 50 == 1)
                        Trace($"[stuck] {Name} map={Map?.Key ?? "?"} at=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1}) goal=({Goal.X:F1},{Goal.Y:F1},{Goal.Z:F1}) path={Path.Count - PathIndex} camp={CampSet} def={DefenseGoal}");
                    StrafeDir = -StrafeDir;
                    AvoidSide = -AvoidSide;
                    AvoidUntil = now + 1.2f;
                    Path.Clear();
                    PathJumps.Clear();
                PathKinds.Clear();
                    PathIndex = 0;
                    JumpIndex = -1;
                    PathNearest = false;
                    NextRepathAt = 0f;

                    // Stuck on the way into the hold spot: this camp is not
                    // reachable for this bot. Blacklist it for the map and
                    // move to the next candidate instead of grinding the wall.
                    float stuckCampDist = CampSet ? CampDist() : 999f;
                    if (DefenseGoal && CampSet && CampNode >= 0 &&
                        stuckCampDist > 0.5f && stuckCampDist < 6f)
                    {
                        BadCamps.Add(CampNode);
                        Trace($"[{Name}] camp unreachable node={CampNode} dist={stuckCampDist:F1}");
                        CampSet = false;
                        CampRank = -1;
                        CampNode = -1;
                        CampReached = false;
                        NextCampTryAt = 0f;
                        HasGoal = false;
                        DefenseGoal = false;
                    }
                    else if (!CampSet && HasGoal &&
                             HorizontalDist(MyPos, Goal) < 2.5f &&
                             MathF.Abs(MyPos.Y - Goal.Y) < 1.0f)
                    {
                        // The last couple of metres are blocked by a prop or
                        // railing. Treat the point as reached and pick a new
                        // objective instead of headbutting it.
                        HasGoal = false;
                        GoalAt = 0f;
                    }

                    // Keep the current objective: a chase or a flee goal is
                    // still valid, the route to it was not.
                    if (StuckStreak <= 2 && HasGoal)
                    {
                        if (!SetPath(Goal, now, true)) HasGoal = false;
                    }
                    else
                    {
                        // Repeatedly failing to make progress toward a hold
                        // spot means it cannot be entered from this side.
                        if (DefenseGoal && CampSet && CampNode >= 0)
                        {
                            BadCamps.Add(CampNode);
                            Trace($"[{Name}] stuck drop camp node={CampNode} dist={stuckCampDist:F1}");
                            CampSet = false;
                            CampRank = -1;
                            CampNode = -1;
                            CampReached = false;
                            NextCampTryAt = 0f;
                        }
                        HasGoal = false;
                        DefenseGoal = false;
                        StuckStreak = 0;
                        NextGoalRetryAt = now + 0.8f;
                        if (Nav != null) TrySetRoamPath(now);
                        else if (Map != null) TryPickGoal(now);
                    }
                }
            }

            if (WasClimbing && !PathClimbing)
                Trace($"[climb] {Name} exit at=({MyPos.X:F1},{MyPos.Y:F1},{MyPos.Z:F1}) goal=({Goal.X:F1},{Goal.Y:F1},{Goal.Z:F1})");
            WasClimbing = PathClimbing;

            OutWish = wish;
            SuppressHoldActive = suppressHold;
            // A2: in TDM the trigger belongs to the 30 Hz combat tick.
            if (Mode == 7) OutFire = fireNow;
            if (jumpNow || JumpQueued)
            {
                OutJump = true;
                JumpQueued = false;
            }
        }

        /// <summary>Sends the cached control state at 30 Hz. Pathfinding and
        /// target scanning run on a slower clock, so a heavy AI tick cannot
        /// starve the server's AFK check.</summary>
        /// <summary>A0: samples the cached control state at the 30 Hz input
        /// rate. Never changes behaviour, only counts.</summary>
        private void DiagTick(float now)
        {
            if (DiagAt < 0f)
            {
                DiagAt = now;
                DiagPrevYaw = Yaw;
                DiagHasPrevYaw = true;
                return;
            }

            float d = now - DiagAt;
            DiagAt = now;
            // A reconnect or a stalled thread is not a measurement.
            if (d <= 0f || d > 0.5f)
            {
                DiagPrevYaw = Yaw;
                DiagHasPrevYaw = true;
                DiagSilenceStart = -1f;
                return;
            }

            if (DiagHasPrevYaw)
            {
                float step = MathF.Abs(AngleDelta(DiagPrevYaw, Yaw));
                if (step > DiagMaxYaw) DiagMaxYaw = step;
            }
            DiagPrevYaw = Yaw;
            DiagHasPrevYaw = true;

            if (!HasVisibleTarget)
            {
                DiagSilenceStart = -1f;
                return;
            }

            DiagVisibleTime += d;
            if (OutWish.LengthSquared() < 0.0025f) DiagZeroTime += d;
            if (OutFire)
            {
                DiagFireTime += d;
                if (DiagSilenceStart >= 0f)
                {
                    float silence = now - DiagSilenceStart;
                    if (silence > DiagMaxSilence) DiagMaxSilence = silence;
                    DiagSilenceStart = -1f;
                }
            }
            else if (DiagSilenceStart < 0f)
            {
                DiagSilenceStart = now;
            }
        }

        private void SendInput(float now)
        {
            if (Peer == null || !Joined) return;
            if (Diag) DiagTick(now);

            bool jump = OutJump;
            OutJump = false;
            if (jump)
            {
                Jumps++;
                // Path jumps (vaults, ledges, ladder takes) chain quickly;
                // combat hops keep the long human-like cooldown.
                NextJumpAt = JumpForPath
                    ? now + 0.55f + (float)Rng.NextDouble() * 0.7f
                    : now + 2.5f + (float)Rng.NextDouble() * 3f;
                JumpForPath = false;
            }

            float yawRad = Yaw * MathF.PI / 180f;
            Vector3 forward = new(MathF.Sin(yawRad), 0f, MathF.Cos(yawRad));
            Vector3 right = new(MathF.Cos(yawRad), 0f, -MathF.Sin(yawRad));
            float mx = Vector3.Dot(OutWish, right);
            float mz = Vector3.Dot(OutWish, forward);

            byte buttons = 0;
            bool reloading = MyReloading || (WpnStateValid && WpnReloading);
            if (OutFire && !ReloadRequested && !reloading) buttons |= Protocol.BtnFire;
            if (ReloadRequested) buttons |= Protocol.BtnReload;
            if (jump) buttons |= Protocol.BtnJump;

            Seq++;
            Inputs++;
            // v7 CInput: client frame time in 1/60 s. The bot sends at 30 Hz,
            // so a normal frame is 2 ticks; jitter is clamped to 1..4.
            float elapsed = LastInputSentAt > 0f ? now - LastInputSentAt : 1f / 30f;
            LastInputSentAt = now;
            byte dtTicks = (byte)Math.Clamp((int)MathF.Round(elapsed * 60f), 1, 4);
            NetDataWriter w = new();
            w.Put(Protocol.CInput);
            w.Put(Seq);
            w.Put(dtTicks);
            w.Put(mx);
            w.Put(mz);
            w.Put(Yaw);
            w.Put(Pitch);
            w.Put(buttons);
            Peer.Send(w, DeliveryMethod.Unreliable);
        }

        private bool UpdateBurst(float now, float err, float cone, float extraReaction = 0f)
        {
            // A burst already in progress breaks only when the aim leaves a
            // much wider cone: jitter and the decaying first-shot error used
            // to cut the trigger every 0.3 s.
            float limit = Firing ? cone * BotTune.BurstBreakMul : cone;
            // A2: ReactionAt is stamped on the first frame the enemy was
            // visible, not on the 10 Hz planner tick. Survivor keeps its own
            // extra delay.
            bool ready = CanFire && now >= ReactionAt + extraReaction && err < limit;
            if (ready)
            {
                if (!Firing && now >= NextBurstAt)
                {
                    Firing = true;
                    // 1-10 have no burst discipline: they hold the trigger
                    // until the spray is over, so the recoil walks off target.
                    float duration = Skill.BurstOn
                        ? Skill.BurstMin + (float)Rng.NextDouble() * (Skill.BurstMax - Skill.BurstMin)
                        : Skill.SprayHold;
                    FireUntil = now + duration;
                    float pause = Skill.PauseMin +
                                  (float)Rng.NextDouble() * (Skill.PauseMax - Skill.PauseMin);
                    NextBurstAt = FireUntil + pause;
                }
            }
            else
            {
                Firing = false;
            }
            if (Firing && now > FireUntil) Firing = false;
            return Firing;
        }

        /// <summary>A2: target scan and acquisition. Called from the 30 Hz
        /// combat tick for TDM and from the 10 Hz AI tick for zombie mode.
        /// Fills the Visible* cache that the planner reads.</summary>
        private bool ScanTargets(float now, out int visibleId, out float visibleDist)
        {
            visibleId = -1;
            visibleDist = 0f;
            VisibleNow.Clear();
            bool hasVisible = Aim && TryFindTarget(out visibleId, out visibleDist);
            HasVisibleTarget = hasVisible;
            VisibleTargetId = hasVisible ? visibleId : -1;

            if (!hasVisible)
            {
                VisibleDist = 0f;
                return false;
            }

            Vector3 pos = Targets[visibleId].Pos;
            Vector3 eye = MyPos + new Vector3(0f, 1.62f, 0f);
            Vector3 delta = pos + new Vector3(0f, 1.15f, 0f) - eye;
            float horiz = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
            VisiblePos = pos;
            VisibleDist = visibleDist;
            VisibleYaw = MathF.Atan2(delta.X, delta.Z) * Rad2Deg;
            VisiblePitch = -MathF.Atan2(delta.Y, MathF.Max(0.01f, horiz)) * Rad2Deg;

            // A gap longer than a couple of raycasting frames means the enemy
            // really went behind cover and came back. The reaction timer and
            // the first-shot error start over, otherwise stepping out of a
            // corner ends in an instant headshot. The error is only a third
            // of a fresh one and settles faster: the angle was already known.
            float gap = now - LastTargetSeenAt;
            if (gap > BotTune.PeekReset)
            {
                bool rePeek = HasEngaged;
                HasEngaged = true;
                TargetId = visibleId;
                ReactionAt = now + ReactionTime;
                AcquiredAt = now;
                ShotLogged = false;
                float scale = rePeek ? BotTune.PeekAimScale : 1f;
                // A4: first-shot error scales with distance instead of a flat
                // +-4.5 deg. Up close the bot is nearly on target, far away it
                // has to correct like a human.
                float errAmp = MathF.Min(BotTune.ErrorMax,
                                         (BotTune.ErrorMin + visibleDist * BotTune.ErrorPerM) * Skill.JitterMul);
                AimErrorYaw = ((float)Rng.NextDouble() - 0.5f) * 2f * errAmp * scale;
                AimErrorPitch = ((float)Rng.NextDouble() - 0.5f) * 1.34f * errAmp * scale;
                AimErrorStart = now;
                AimErrorUntil = now + (rePeek
                    ? BotTune.PeekErrorDur
                    : 0.55f + (float)Rng.NextDouble() * 0.55f);
                // A4: a slow breathing sway, unique per bot.
                BreathFreq = 0.7f + (float)Rng.NextDouble() * 0.6f;
                BreathPhase = (float)Rng.NextDouble() * 10f;
            }
            else if (visibleId != TargetId)
            {
                // Switched to another enemy that is already in view: no new
                // reaction delay, as before.
                TargetId = visibleId;
            }

            LastTargetSeenAt = now;
            LastVisibleAt = now;

            if (now >= NextJitterAt)
            {
                NextJitterAt = now + 0.35f + (float)Rng.NextDouble() * 0.4f;
                float spread = 1.2f + MathF.Min(3.5f, visibleDist * 0.07f);
                spread *= Skill.JitterMul;
                AimJitterYaw = ((float)Rng.NextDouble() - 0.5f) * spread;
                AimJitterPitch = ((float)Rng.NextDouble() - 0.5f) * spread * 0.7f;
            }
            return true;
        }

        /// <summary>Logs one reaction sample: first visible frame to first
        /// shot, which is what a player actually feels.</summary>
        private void LogReaction(float now, bool hasVisible, bool fireNow,
                                 float visibleYaw, float visibleDist)
        {
            if (!hasVisible || !fireNow || ShotLogged || now < AcquiredAt) return;
            ShotLogged = true;
            double ms = (now - AcquiredAt) * 1000.0;
            // ang0: how far off the true target angle the bot still was on
            // its first shot. Separates "already looking at it" from a
            // 90 degree turn-and-shoot.
            float ang0 = MathF.Abs(AngleDelta(Yaw, visibleYaw));
            ReactMs += ms;
            ReactCount++;
            if (Diag)
            {
                DiagReact.Add((float)ms);
                Trace($"[react] {Name} {ms:F0}ms dist={visibleDist:F1} skill={AimSkill:F2} ang0={ang0:F1}");
            }
            else if (ReactCount % 50 == 1)
            {
                Trace($"[react] {Name} {ms:F0}ms dist={visibleDist:F1} skill={AimSkill:F2} ang0={ang0:F1}");
            }
        }

        /// <summary>A2: the fighting half of the AI, on every 30 Hz input
        /// tick: scan, aim tracking and the trigger. Planning (paths,
        /// navmesh, cover, suppression, hearing) stays in UpdateAi at
        /// 10-14 Hz, which is what used to be too expensive.</summary>
        private void UpdateCombat(float now)
        {
            // Zombie and survivor keep their own aim/fire code in UpdateAi.
            if (Mode == 7) return;

            float dt = LastCombatAt > 0f ? now - LastCombatAt : 1f / 30f;
            LastCombatAt = now;
            if (dt <= 0f || dt > 0.2f) dt = 1f / 30f;

            bool hasVisible = ScanTargets(now, out _, out _);

            // Recoil compensation: high-level bots pull the muzzle back to
            // zero within ~0.15-0.25 s, low-level bots do not pull at all.
            if (Skill.RecoilComp > 0f)
            {
                float recovery = 4f + Skill.RecoilComp * 12f;
                AimJitterPitch = MoveValue(AimJitterPitch, 0f, recovery * dt);
                AimJitterYaw = MoveValue(AimJitterYaw, 0f, recovery * dt);
            }

            if (hasVisible)
            {
                // Human-like tracking: a normal turn speed, a first-shot
                // error that decays, and a cone that tightens with skill.
                // A4: breathing sway plus jitter that grows while moving. A
                // still bot is accurate, a running one is not, like a player.
                float moveFrac = MathF.Min(1f, OutWish.Length());
                float breath = MathF.Sin((now - BreathPhase) * 6.2831853f * BreathFreq) * BotTune.BreathAmp;
                float jitterGain = 1f + BotTune.JitterMove * moveFrac;
                float decay = 0f;
                if (now < AimErrorUntil)
                {
                    decay = MathF.Min(1f, (AimErrorUntil - now) / BotTune.AimDecay);
                    decay *= MathF.Min(1f, (now - AimErrorStart) / BotTune.ErrorRamp);
                }
                float aimYaw = VisibleYaw + AimJitterYaw * jitterGain + AimErrorYaw * decay + breath * 0.6f;
                float aimPitch = VisiblePitch + AimJitterPitch * jitterGain + AimErrorPitch * decay + breath;
                LastAimYaw = aimYaw;
                LastAimPitch = aimPitch;
                LastAimValid = true;

                if (!PathClimbing)
                {
                    // A4: fast but never a snap. Both the rate and the step
                    // are capped, so a late frame cannot swing the muzzle.
                    float turnRate = Skill.TurnRate;
                    Yaw = MoveAngle(Yaw, aimYaw,
                                    MathF.Min(turnRate * dt, BotTune.MaxYawStep));
                    Pitch = MoveValue(Pitch, aimPitch,
                                      MathF.Min(turnRate * 0.78f * dt, BotTune.MaxYawStep * 0.6f));
                }

                float err = MathF.Abs(AngleDelta(Yaw, aimYaw)) + MathF.Abs(Pitch - aimPitch);
                float cone = MathF.Min(BotTune.FireConeMax,
                                       Skill.FireCone + VisibleDist * Skill.FireConePerM);
                bool fire = UpdateBurst(now, err, cone);
                if (MyReloading || WpnReloading || PathClimbing) fire = false;
                OutFire = fire;
                LogReaction(now, true, fire, VisibleYaw, VisibleDist);
            }
            else
            {
                // One missing frame must not shred the burst: keep pressing
                // the trigger on the last visible point for FireMemory. The
                // burst state itself is dropped after FireLost.
                if (now - LastTargetSeenAt > BotTune.FireLost) Firing = false;
                bool finishing = LastAimValid && now < FireUntil &&
                                 now - LastTargetSeenAt < BotTune.FireMemory &&
                                 !MyReloading && !WpnReloading && !PathClimbing &&
                                 now >= CoverUntil && !SuppressHoldActive;
                if (finishing)
                {
                    Yaw = MoveAngle(Yaw, LastAimYaw, Skill.TurnRate * dt);
                    Pitch = MoveValue(Pitch, LastAimPitch, Skill.TurnRate * 0.78f * dt);
                }
                OutFire = finishing;
            }
        }

        private bool IsHighGround()
        {
            if (Map == null) return false;
            float range = Map.Max.Y - Map.Min.Y;
            return MyPos.Y > Map.Min.Y + range * 0.34f;
        }

        private bool TrySetPatrolPath(float now)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;
            bool high = IsHighGround();

            for (int attempt = 0; attempt < 24; attempt++)
            {
                int index = ChooseRoamNode(attempt, now);
                if (index < 0) continue;
                Vector3 goal = Nav.Nodes[index].Pos;
                float dist = HorizontalDist(goal, MyPos);
                if (dist < 6f) continue;
                if (high && goal.Y > MyPos.Y + 0.8f) continue;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
                MarkVisited(index, now);
                return true;
            }
            return false;
        }

        private bool TrySetDefensePath(float now)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;

            // First choice: a raised spot close to the spawn, so survivors have
            // height and a wall behind them when the infestation starts.
            List<(int Index, float Score)> high = new();
            for (int i = 0; i < Nav.Nodes.Length; i++)
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float dMe = HorizontalDist(p, MyPos);
                if (dMe < 2.5f || dMe > 22f) continue;
                float height = p.Y - MyPos.Y;
                if (height < 0.30f || height > 8f) continue;
                float score = height * 9f - dMe * 0.45f;
                high.Add((i, score));
            }
            high.Sort((a, b) => b.Score.CompareTo(a.Score));
            int tries = Math.Min(10, high.Count);
            for (int k = 0; k < tries; k++)
            {
                Vector3 goal = Nav.Nodes[high[k].Index].Pos;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                DefenseGoal = true;
                GoalIsClimb = true;
                return true;
            }

            // No ledge nearby: take any reachable position a few metres from
            // the spawn instead of running randomly across the whole map.
            List<(int Index, float Score)> flat = new();
            for (int i = 0; i < Nav.Nodes.Length; i++)
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float dMe = HorizontalDist(p, MyPos);
                if (dMe < 4f || dMe > 16f) continue;
                float height = p.Y - MyPos.Y;
                if (height < -1.5f || height > 3f) continue;
                flat.Add((i, -MathF.Abs(dMe - 8f) + height * 2f));
            }
            flat.Sort((a, b) => b.Score.CompareTo(a.Score));
            tries = Math.Min(8, flat.Count);
            for (int k = 0; k < tries; k++)
            {
                Vector3 goal = Nav.Nodes[flat[k].Index].Pos;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                DefenseGoal = true;
                GoalIsClimb = goal.Y > MyPos.Y + 0.3f;
                return true;
            }

            return false;
        }

        private bool TrySetChasePath(float now, Vector3 target)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;

            if (SetPath(target, now, true))
            {
                if (Path.Count > 0)
                {
                    Vector3 end = Path[^1];
                    if (end.Y < target.Y - 1.0f && HorizontalDist(end, target) < 4.5f)
                    {
                        if (TrySetClimbPath(now, target)) return true;
                    }
                }
                Goal = target;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = false;
                return true;
            }

            return TrySetClimbPath(now, target);
        }

        /// <summary>Greedy step along the navmesh toward a target when the
        /// full route is unavailable. Keeps bots advancing cover to cover
        /// instead of standing at the base and pushing into a wall.</summary>
        private bool TrySetAdvancePath(float now, Vector3 target)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;
            float current = HorizontalDist(MyPos, target);
            int best = -1;
            float bestDist = current;
            foreach (int i in Nav.NearestNodes(MyPos, 16f, 4f, 32))
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float d = HorizontalDist(p, target);
                if (d < bestDist - 1.5f)
                {
                    bestDist = d;
                    best = i;
                }
            }
            if (best < 0) return false;

            Vector3 goal = Nav.Nodes[best].Pos;
            if (!SetPath(goal, now, true)) return false;
            Goal = goal;
            GoalAt = now;
            HasGoal = true;
            DefenseGoal = false;
            GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
            return true;
        }

        private bool TrySetClimbPath(float now, Vector3 target)
        {
            if (Nav == null || Nav.Nodes.Length == 0) return false;

            List<(int Index, float Score)> candidates = new();
            foreach (int i in Nav.NearestNodes(target, 5.5f, 4.0f, 32))
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float hd = HorizontalDist(p, target);
                if (hd > 5.5f) continue;
                if (p.Y < MyPos.Y + 0.35f) continue;
                if (p.Y > target.Y + 1.2f) continue;
                float score = MathF.Abs(p.Y - target.Y) * 2.2f + hd * 0.5f;
                candidates.Add((i, score));
            }

            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
            int tries = Math.Min(6, candidates.Count);
            for (int k = 0; k < tries; k++)
            {
                Vector3 goal = Nav.Nodes[candidates[k].Index].Pos;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = true;
                return true;
            }

            // No route to the target's level: at least get onto a nearby higher ledge.
            List<(int Index, float Score)> higher = new();
            foreach (int i in Nav.NearestNodes(MyPos, 7f, 6f, 24))
            {
                Vector3 p = Nav.Nodes[i].Pos;
                if (p.Y < MyPos.Y + 0.5f) continue;
                float hd = HorizontalDist(p, MyPos);
                if (hd > 7f) continue;
                higher.Add((i, p.Y * 2f - hd));
            }
            higher.Sort((a, b) => b.Score.CompareTo(a.Score));
            tries = Math.Min(4, higher.Count);
            for (int k = 0; k < tries; k++)
            {
                Vector3 goal = Nav.Nodes[higher[k].Index].Pos;
                if (!SetPath(goal, now, true)) continue;
                Goal = goal;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = true;
                return true;
            }

            return false;
        }

        private bool TryNearestThreat(byte team, float maxDist, out Vector3 position, out float distance, out int id)
        {
            position = Vector3.Zero;
            distance = float.MaxValue;
            id = -1;
            float bestScore = float.MaxValue;

            foreach (KeyValuePair<int, (Vector3 Pos, byte Team, bool Alive)> kv in Targets)
            {
                if (kv.Key == MyId || !kv.Value.Alive || kv.Value.Team != team) continue;
                if (kv.Key == BadThreatId && ClockNow < BadThreatUntil) continue;
                float d = HorizontalDist(MyPos, kv.Value.Pos);
                if (d > maxDist) continue;
                // Do not prefer an enemy on another floor: running to the
                // wall underneath them is what made bots stand still.
                float dy = MathF.Abs(kv.Value.Pos.Y - MyPos.Y);
                float score = d + MathF.Max(0f, dy - 2.5f) * 5f;
                if (score >= bestScore) continue;
                bestScore = score;
                distance = d;
                position = kv.Value.Pos;
                id = kv.Key;
            }
            return id >= 0;
        }

        /// <summary>Nearest alive player on the other team, seen or not.</summary>
        private bool TryNearestOpponent(float maxDist, out Vector3 position, out float distance)
        {
            position = Vector3.Zero;
            distance = float.MaxValue;
            foreach (KeyValuePair<int, (Vector3 Pos, byte Team, bool Alive)> kv in Targets)
            {
                if (kv.Key == MyId || !kv.Value.Alive) continue;
                if (kv.Value.Team == MyTeam || kv.Value.Team == 0) continue;
                float d = HorizontalDist(MyPos, kv.Value.Pos);
                if (d > maxDist || d >= distance) continue;
                distance = d;
                position = kv.Value.Pos;
            }
            return distance < float.MaxValue;
        }

        private bool TryPickFleeGoal(float now, Vector3 threat)
        {
            HasGoal = false;
            if (Map == null) return false;

            Vector3 away = MyPos - threat;
            away.Y = 0f;
            if (away.LengthSquared() < 0.0001f) away = new Vector3(1f, 0f, 0f);
            away = Vector3.Normalize(away);
            float baseAngle = MathF.Atan2(away.X, away.Z) * Rad2Deg;
            float currentDist = HorizontalDist(MyPos, threat);

            Vector3 best = Vector3.Zero;
            float bestScore = float.MinValue;
            for (int attempt = 0; attempt < 56; attempt++)
            {
                float angle = baseAngle + ((float)Rng.NextDouble() - 0.5f) * 150f;
                float dist = 8f + (float)Rng.NextDouble() * 18f;
                float rad = angle * MathF.PI / 180f;
                float x = MyPos.X + MathF.Sin(rad) * dist;
                float z = MyPos.Z + MathF.Cos(rad) * dist;
                if (x < Map.Min.X + 1f || x > Map.Max.X - 1f) continue;
                if (z < Map.Min.Z + 1f || z > Map.Max.Z - 1f) continue;

                Vector3 start = new(x, MyPos.Y + 3.5f, z);
                if (!Map.Bvh.Raycast(start, -Vector3.UnitY, 12f, out float t, out _)) continue;
                float ground = start.Y - t;
                if (ground < MyPos.Y - 2.5f) continue;
                if (ground > MyPos.Y + 4.5f) continue;

                Vector3 feet = new(x, ground + 0.08f, z);
                Vector3 probe = feet;
                if (!Collision.TryFit(Map, ref probe, FitCache, 0.6f)) continue;

                float newDist = HorizontalDist(feet, threat);
                if (newDist < currentDist + 2.5f) continue;

                float score = (ground - MyPos.Y) * 2.2f + newDist;
                if (score <= bestScore) continue;
                bestScore = score;
                best = feet;
            }

            if (bestScore == float.MinValue) return TryPickGoal(now);
            Goal = best;
            GoalAt = now;
            HasGoal = true;
            return true;
        }

        private bool TryFindTarget(out int bestId, out float bestDist)
        {
            bestId = -1;
            bestDist = float.MaxValue;
            VisibleNow.Clear();
            Vector3 eye = MyPos + new Vector3(0f, 1.62f, 0f);

            // Human vision cone widens with the level profile (170-216
            // degrees horizontal). Zombies keep their narrower sense.
            float halfFov = (Mode == 7 && Zombie) ? 70f : Skill.Fov;

            foreach (KeyValuePair<int, (Vector3 Pos, byte Team, bool Alive)> kv in Targets)
            {
                if (kv.Key == MyId || !kv.Value.Alive || kv.Value.Team == MyTeam) continue;
                Vector3 target = kv.Value.Pos;
                float d2 = (target - MyPos).LengthSquared();
                if (d2 > 95f * 95f) continue;

                Vector3 aim = target + new Vector3(0f, 1.15f, 0f);
                Vector3 delta = aim - eye;
                float len = delta.Length();
                if (len < 0.6f) continue;

                // Very close enemies are noticed even at the edge of vision.
                if (d2 > 2.5f * 2.5f)
                {
                    float targetYaw = MathF.Atan2(delta.X, delta.Z) * Rad2Deg;
                    if (MathF.Abs(AngleDelta(Yaw, targetYaw)) > halfFov) continue;
                    float horiz = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
                    float targetPitch = -MathF.Atan2(delta.Y, MathF.Max(0.01f, horiz)) * Rad2Deg;
                    if (MathF.Abs(targetPitch) > 65f) continue;
                }

                if (Map != null && Map.Bvh.Raycast(eye, delta / len, len - 0.35f, out _, out _)) continue;

                VisibleNow.Add(kv.Key);
                if (d2 < bestDist)
                {
                    bestDist = d2;
                    bestId = kv.Key;
                }
            }

            bestDist = MathF.Sqrt(bestDist);
            return bestId >= 0;
        }

        /// <summary>Turns a gunshot into a visible corner near the sound.
        /// The bot pre-aims there instead of staring at the wall the bullet
        /// came through.</summary>
        private void UpdateSoundAim(float now)
        {
            if (!HasSound) return;
            if (now - SoundAt > 6f)
            {
                HasSound = false;
                return;
            }
            if (SoundAimReady || now < NextSoundCalcAt) return;
            NextSoundCalcAt = now + 0.25f;

            SoundAim = SoundPos + new Vector3(0f, 1.15f, 0f);
            if (Nav != null && Map != null)
            {
                Vector3 eye = MyPos + new Vector3(0f, 1.62f, 0f);
                int best = -1;
                float bestScore = float.MaxValue;
                foreach (int i in Nav.NearestNodes(SoundPos, 7f, 2.5f, 24))
                {
                    Vector3 p = Nav.Nodes[i].Pos;
                    float dSound = HorizontalDist(p, SoundPos);
                    if (dSound < 0.8f || dSound > 6f) continue;
                    float dMe = HorizontalDist(p, MyPos);
                    if (dMe < 1.5f || dMe > 50f) continue;
                    Vector3 chest = p + new Vector3(0f, 1.15f, 0f);
                    Vector3 d = chest - eye;
                    float len = d.Length();
                    if (len < 1f) continue;
                    if (Map.Bvh.Raycast(eye, d / len, len - 0.35f, out _, out _)) continue;
                    float score = MathF.Abs(dSound - 2.0f) + MathF.Abs(p.Y - SoundPos.Y) * 0.7f;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = i;
                    }
                }
                if (best >= 0)
                    SoundAim = Nav.Nodes[best].Pos + new Vector3(0f, 1.15f, 0f);
            }
            SoundAimReady = true;
        }

        /// <summary>Closest navmesh point that is hidden from the threat.</summary>
        private bool TrySetCoverPath(float now, Vector3 threat)
        {
            if (Nav == null || Map == null) return false;
            Vector3 eye = threat + new Vector3(0f, 1.62f, 0f);
            int best = -1;
            float bestScore = float.MinValue;
            foreach (int i in Nav.NearestNodes(MyPos, 15f, 3f, 64))
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float dMe = HorizontalDist(p, MyPos);
                if (dMe < 2f || dMe > 15f) continue;
                float dThreat = HorizontalDist(p, threat);
                if (dThreat < 5f) continue;
                Vector3 chest = p + new Vector3(0f, 1.15f, 0f);
                Vector3 d = chest - eye;
                float len = d.Length();
                if (len < 0.5f) continue;
                // Keep only points where the threat's line of sight is blocked.
                if (!Map.Bvh.Raycast(eye, d / len, len - 0.3f, out _, out _)) continue;
                float score = dThreat * 0.7f - MathF.Abs(dMe - 5.5f) * 1.1f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            if (best < 0) return false;
            Vector3 goal = Nav.Nodes[best].Pos;
            if (!SetPath(goal, now, true)) return false;
            Goal = goal;
            GoalAt = now;
            HasGoal = true;
            DefenseGoal = false;
            GoalIsClimb = goal.Y > MyPos.Y + 0.4f;
            return true;
        }

        /// <summary>TDM has no omniscient enemy tracking. Bots patrol toward
        /// the middle of the map and let gunshots pull them into fights.</summary>
        private bool TrySetTdmPath(float now)
        {
            if (Nav == null || Map == null) return TrySetRoamPath(now, 12f);
            int myComp = Nav.ComponentAt(MyPos);
            Vector3 center = (Map.Min + Map.Max) * 0.5f;
            Vector3 lead = Vector3.Zero;
            bool hasLead = false;
            if (TryGetMemoryLead(now, 35f, out _, out Vector3 memPos, out _))
            {
                lead = memPos;
                hasLead = true;
            }
            else if (HasLastThreat && now - LastThreatAt < 20f)
            {
                lead = LastThreat;
                hasLead = true;
            }

            List<(int Index, float Score)> picks = new();
            for (int attempt = 0; attempt < 22; attempt++)
            {
                // Half the tries go toward the middle of the map, half stay
                // local. Without the component filter a bot trapped on a
                // separate navmesh island burned 22 doomed A* queries a tick.
                int index = attempt < 14
                    ? Nav.RandomNodeNear(Rng, center, 38f)
                    : Nav.RandomNodeNear(Rng, MyPos, 30f);
                if (index < 0) continue;
                // Как и с кемпами: не общий SCC, а достижимость по
                // направленным линкам (дропы наверх не ходят, вниз — да).
                if (myComp >= 0 && !Nav.CanReachComp(myComp, index)) continue;
                Vector3 p = Nav.Nodes[index].Pos;
                float dMe = HorizontalDist(p, MyPos);
                if (dMe < 8f || dMe > 55f) continue;

                float score = (float)Rng.NextDouble() * 3f +
                              RecentNovelty(index, now) + DeathPenalty(p, now);
                switch (TacticMode)
                {
                    case TacticPush:
                        score -= HorizontalDist(p, center) * 0.04f;
                        if (hasLead) score -= HorizontalDist(p, lead) * 0.03f;
                        break;
                    case TacticFlank:
                        if (hasLead)
                        {
                            Vector3 toLead = lead - MyPos;
                            toLead.Y = 0f;
                            float leadDist = toLead.Length();
                            if (leadDist > 0.1f)
                            {
                                Vector3 side = new Vector3(-toLead.Z, 0f, toLead.X) / leadDist;
                                score += MathF.Abs(Vector3.Dot(p - MyPos, side)) * 0.12f;
                                score -= MathF.Abs(HorizontalDist(p, lead) - 16f) * 0.05f;
                            }
                        }
                        else
                        {
                            score += MathF.Abs(p.X - center.X) * 0.03f +
                                     MathF.Abs(p.Z - center.Z) * 0.02f;
                        }
                        break;
                    case TacticHold:
                        if (p.Y > MyPos.Y + 1.0f) score += 2.5f;
                        score -= MathF.Abs(dMe - 12f) * 0.05f;
                        break;
                    case TacticHunt:
                        if (hasLead) score -= HorizontalDist(p, lead) * 0.06f;
                        break;
                    case TacticPatrol:
                        score -= MathF.Abs(dMe - 20f) * 0.04f;
                        break;
                    case TacticBait:
                        if (hasLead) score -= MathF.Abs(HorizontalDist(p, lead) - 10f) * 0.06f;
                        break;
                }
                picks.Add((index, score));
            }

            picks.Sort((a, b) => b.Score.CompareTo(a.Score));
            int tries = Math.Min(6, picks.Count);
            for (int k = 0; k < tries; k++)
            {
                Vector3 p = Nav.Nodes[picks[k].Index].Pos;
                if (!SetPath(p, now, true)) continue;
                Goal = p;
                GoalAt = now;
                HasGoal = true;
                GoalIsClimb = p.Y > MyPos.Y + 0.4f;
                MarkVisited(picks[k].Index, now);
                return true;
            }
            return TrySetRoamPath(now, 12f);
        }

        private bool IsMateBlocking(Vector3 dir, float probe)
        {
            foreach (KeyValuePair<int, (Vector3 Pos, byte Team, bool Alive)> kv in Targets)
            {
                if (kv.Key == MyId || !kv.Value.Alive || kv.Value.Team != MyTeam) continue;
                Vector3 to = kv.Value.Pos - MyPos;
                to.Y = 0f;
                float d = to.Length();
                // Only step aside for a mate who is practically overlapping.
                // The old 3 m radius made a squad in a doorway refuse every
                // forward direction at once and stand still in a pile.
                if (d < 0.05f || d > 0.95f) continue;
                to /= d;
                if (Vector3.Dot(to, dir) > 0.75f) return true;
            }
            return false;
        }

        private bool TryPickGoal(float now)
        {
            HasGoal = false;
            if (Map == null) return false;

            for (int attempt = 0; attempt < 32; attempt++)
            {
                float angle = (float)Rng.NextDouble() * MathF.PI * 2f;
                float dist = 7f + (float)Rng.NextDouble() * 25f;
                float x = MyPos.X + MathF.Cos(angle) * dist;
                float z = MyPos.Z + MathF.Sin(angle) * dist;
                if (x < Map.Min.X + 1f || x > Map.Max.X - 1f) continue;
                if (z < Map.Min.Z + 1f || z > Map.Max.Z - 1f) continue;

                Vector3 start = new(x, MyPos.Y + 1.0f, z);
                if (!Map.Bvh.Raycast(start, -Vector3.UnitY, 25f, out float t, out _)) continue;
                float ground = start.Y - t;
                if (MathF.Abs(ground - MyPos.Y) > 3.5f) continue;

                Vector3 feet = new(x, ground + 0.08f, z);
                Vector3 probe = feet;
                if (!Collision.TryFit(Map, ref probe, FitCache, 0.5f)) continue;

                Goal = feet;
                GoalAt = now;
                HasGoal = true;
                return true;
            }

            return false;
        }

        /// <summary>Прямое движение к цели допустимо только вплотную (≤2 м)
        /// и при прямой видимости. Иначе бот гарантированно упирается в стену:
        /// stuck каждые 0.7 с, репат, переворот AvoidSide — те самые круги.</summary>
        private bool CanStepDirect(Vector3 target)
        {
            float hd = HorizontalDist(MyPos, target);
            if (hd > 2.0f) return false;
            if (MathF.Abs(target.Y - MyPos.Y) > 1.4f) return false;
            if (Map == null || hd < 0.35f) return true;
            Vector3 eye = MyPos + new Vector3(0f, 1.0f, 0f);
            Vector3 aim = new(target.X, target.Y + 1.0f, target.Z);
            Vector3 delta = aim - eye;
            float len = delta.Length();
            if (len < 0.3f) return true;
            return !Map.Bvh.Raycast(eye, delta / len, len - 0.25f, out _, out _);
        }

        /// <summary>Маршрута нет. Порядок: прямо (вплотную + видимость) →
        /// шаг к ближайшему узлу навмеша, который приближает к цели → цель
        /// сбрасывается, и следующий тик возьмёт роум/патруль. Идти в
        /// геометрию «по прямой» запрещено — это и был стир в стену.</summary>
        private Vector3 NoPathStep(Vector3 target, float probe)
        {
            if (CanStepDirect(target))
            {
                Vector3 to = target - MyPos;
                to.Y = 0f;
                if (to.LengthSquared() > 0.01f)
                {
                    Vector3 dir = ChooseDirection(Vector3.Normalize(to), probe);
                    if (dir.LengthSquared() > 0.0001f) return dir;
                }
            }
            if (SteerByNavNodes(target, out Vector3 wish)) return wish;
            // Ни видимости, ни узлов рядом: цель недостижима отсюда. Бросаем
            // её и разрешаем выбор новой цели в этом же тике (роум/патруль).
            HasGoal = false;
            NextGoalRetryAt = 0f;
            return Vector3.Zero;
        }

        /// <summary>Шаг по узлу навмеша в радиусе 3 м, который приближает к
        /// цели: обход препятствия по графу, а не по прямой через стену.</summary>
        private bool SteerByNavNodes(Vector3 target, out Vector3 wish)
        {
            wish = Vector3.Zero;
            if (Nav == null) return false;
            float current = HorizontalDist(MyPos, target);
            int best = -1;
            float bestScore = float.MaxValue;
            foreach (int i in Nav.NearestNodes(MyPos, 3.0f, 2.2f, 32))
            {
                Vector3 p = Nav.Nodes[i].Pos;
                float d = HorizontalDist(p, target);
                if (d > current - 0.6f) continue;
                Vector3 step = p - MyPos;
                step.Y = 0f;
                if (step.LengthSquared() < 0.09f) continue;
                float score = d + MathF.Abs(p.Y - MyPos.Y) * 1.5f;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            if (best < 0) return false;
            Vector3 node = Nav.Nodes[best].Pos;
            Vector3 dir = node - MyPos;
            dir.Y = 0f;
            wish = ChooseDirection(Vector3.Normalize(dir), 1.2f);
            return wish.LengthSquared() > 0.0001f;
        }

        private Vector3 ChooseDirection(Vector3 desired, float probe)
        {
            if (desired.LengthSquared() < 0.0001f) return Vector3.Zero;
            desired = Vector3.Normalize(desired);
            if (Map == null) return desired;

            float[] angles = { 0f, 25f, -25f, 50f, -50f, 75f, -75f, 100f, -100f, 135f, -135f, 180f };
            for (int i = 0; i < angles.Length; i++)
            {
                // Keep the same side while sliding along a wall. Without this
                // hysteresis a bot in a corner flips left/right every tick and
                // runs in circles.
                Vector3 dir = RotateY(desired, angles[i] * AvoidSide);
                if (!PathClear(dir, probe)) continue;
                if (IsMateBlocking(dir, probe)) continue;
                return dir;
            }

            // A3: every probe blocked means the bot used to stand still and
            // stare. Try shorter probes first: a 0.6 m step out of a corner is
            // usually free even when 1.2 m ahead is a wall.
            float shortProbe = probe * BotTune.ShortProbeMul;
            for (int i = 0; i < angles.Length; i++)
            {
                Vector3 dir = RotateY(desired, angles[i] * AvoidSide);
                if (!PathClear(dir, shortProbe)) continue;
                return dir;
            }

            // Still nothing: slide sideways, that at least separates the bot
            // from the wall it is hugging instead of freezing in place.
            return RotateY(desired, 90f * AvoidSide);
        }

        private bool PathClear(Vector3 dir, float probe)
        {
            if (Map == null) return true;
            // Check knees and chest, not just the middle of the capsule.
            Vector3 low = MyPos + new Vector3(0f, 0.38f, 0f);
            if (Map.Bvh.Raycast(low, dir, probe, out _, out _)) return false;
            Vector3 high = MyPos + new Vector3(0f, 1.05f, 0f);
            if (Map.Bvh.Raycast(high, dir, probe, out _, out _)) return false;

            // Do not walk off a ledge. Big drops are handled by jump/climb
            // links; a normal step must have ground underneath it.
            if (MyGrounded)
            {
                Vector3 ahead = MyPos + dir * probe;
                Vector3 start = ahead + new Vector3(0f, 1.0f, 0f);
                if (!Map.Bvh.Raycast(start, -Vector3.UnitY, 3.2f, out float t, out _)) return false;
                float ground = start.Y - t;
                if (ground < MyPos.Y - 2.4f) return false;
            }
            return true;
        }

        private static Vector3 RotateY(Vector3 dir, float degrees)
        {
            float rad = degrees * MathF.PI / 180f;
            float c = MathF.Cos(rad);
            float s = MathF.Sin(rad);
            return new Vector3(dir.X * c - dir.Z * s, 0f, dir.X * s + dir.Z * c);
        }

        private static float HorizontalDist(Vector3 a, Vector3 b)
        {
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        private static float AngleDelta(float from, float to)
        {
            float d = (to - from) % 360f;
            if (d > 180f) d -= 360f;
            if (d < -180f) d += 360f;
            return d;
        }

        // A4: the AI tick runs at 10-14 Hz and its dt can reach 0.35 s, which
        // used to give a 100 deg jump in one step. Cap every slow tick turn.
        private static float AiStep(float rate, float dt)
        {
            return MathF.Min(rate * dt, BotTune.MaxAiStep);
        }

        private static float MoveAngle(float from, float to, float maxStep)
        {
            float d = AngleDelta(from, to);
            if (MathF.Abs(d) <= maxStep) return to;
            return from + MathF.Sign(d) * maxStep;
        }

        private static float MoveValue(float from, float to, float maxStep)
        {
            float d = to - from;
            if (MathF.Abs(d) <= maxStep) return to;
            return from + MathF.Sign(d) * maxStep;
        }
    }

    private sealed class AutoManager
    {
        private readonly Shared _shared;
        private readonly List<BotClient> _clients;
        private readonly Random _rng = new();
        private readonly Dictionary<int, float> _firstSeen = new();
        private readonly Dictionary<int, float> _lastSeen = new();
        private readonly HashSet<int> _botRooms = new();
        private readonly Dictionary<int, string> _botRoomMaps = new();
        private readonly Dictionary<int, byte> _botRoomModes = new();
        private readonly Queue<string> _tdmQueue = new();
        private readonly Queue<string> _zombieQueue = new();
        private readonly int _minTarget;
        private readonly int _maxTarget;
        private readonly int _targetRooms;
        private readonly int _tdmRooms;
        private readonly int _zombieRooms;
        private float _nextTargetAt = 600f;
        private float _nextRoomsAt = 2f;
        private float _nextTickAt;
        private float _nextListAt;
        private float _lastListNow = -100f;
        private int _lastListVersion = -1;
        private int _listIndex;
        private int _target;
        private string _lastPickedMap = "";
        public volatile int AssignedNow;
        public volatile int TargetNow;
        public int BotRoomCount => _botRooms.Count;

        public AutoManager(Shared shared, List<BotClient> clients, int minTarget, int maxTarget, int rooms)
        {
            _shared = shared;
            _clients = clients;
            _minTarget = Math.Max(1, minTarget);
            _maxTarget = Math.Max(_minTarget, Math.Min(maxTarget, Math.Max(1, clients.Count)));
            _targetRooms = Math.Clamp(rooms, 1, 64);
            IReadOnlyList<string> tdmMaps = ModeMaps(GameMode.TeamDeathmatch);
            IReadOnlyList<string> zombieMaps = ModeMaps(GameMode.ZombieSurvival);
            _zombieRooms = Math.Clamp((int)MathF.Round(_targetRooms * 0.4f), 1, _targetRooms);
            // A map set without zombie variants must not waste every room
            // attempt on a mode that cannot open; shift those rooms to tdm.
            if (zombieMaps.Count == 0) _zombieRooms = 0;
            else if (tdmMaps.Count == 0) _zombieRooms = _targetRooms;
            _tdmRooms = _targetRooms - _zombieRooms;
            _target = _minTarget + _rng.Next(_maxTarget - _minTarget + 1);
            TargetNow = _target;
            RefillQueue(_tdmQueue, tdmMaps);
            RefillQueue(_zombieQueue, zombieMaps);
            Trace($"[auto] target {_target} bots, {_targetRooms} rooms ({_tdmRooms} tdm + {_zombieRooms} zombie), {_maxTarget} clients");
        }

        private IReadOnlyList<string> ModeMaps(GameMode mode)
        {
            return _shared.Rules?.For(mode) ??
                   (mode == GameMode.ZombieSurvival ? MapRules.Default.Zombie : MapRules.Default.Tdm);
        }

        public void Tick(float now)
        {
            if (now < _nextTickAt) return;
            _nextTickAt = now + 0.40f;

            if (now >= _nextListAt)
            {
                _nextListAt = now + 1.5f;
                RequestRoomList();
            }

            int listVersion = _shared.RoomsVersion;
            if (listVersion != _lastListVersion)
            {
                _lastListVersion = listVersion;
                _lastListNow = now;
            }
            bool freshList = _lastListVersion >= 0 && now - _lastListNow <= 8f;

            HashSet<int> live = new();
            foreach (RoomEntry room in _shared.Rooms)
            {
                live.Add(room.Id);
                _lastSeen[room.Id] = now;
            }

            foreach (BotClient bot in _clients)
            {
                if (!bot.AutoCreatedRoom) continue;
                bot.AutoCreatedRoom = false;
                if (bot.JoinedRoomId <= 0) continue;
                _botRooms.Add(bot.JoinedRoomId);
                _lastSeen[bot.JoinedRoomId] = now;
                _firstSeen.TryAdd(bot.JoinedRoomId, now);
                if (!string.IsNullOrEmpty(bot.JoinedMap)) _botRoomMaps[bot.JoinedRoomId] = bot.JoinedMap;
                _botRoomModes[bot.JoinedRoomId] = bot.JoinedMode;
                Trace($"[auto] bot room {bot.JoinedRoomId} {bot.JoinedMap} mode={bot.JoinedMode}");
            }

            if (freshList && live.Count > 0)
            {
                foreach (int id in new List<int>(_firstSeen.Keys))
                    if (!live.Contains(id) && now - SeenAt(id) > 12f) _firstSeen.Remove(id);
                foreach (int id in new List<int>(_botRooms))
                {
                    if (!live.Contains(id) && now - SeenAt(id) > 12f)
                    {
                        _botRooms.Remove(id);
                        _botRoomMaps.Remove(id);
                        _botRoomModes.Remove(id);
                    }
                }
                foreach (int id in new List<int>(_lastSeen.Keys))
                    if (now - _lastSeen[id] > 120f) _lastSeen.Remove(id);
            }

            // A room disappeared: drop its assignment so the bot can reconnect.
            foreach (BotClient bot in _clients)
            {
                if (bot.DesiredRoom > 0 && freshList && !live.Contains(bot.DesiredRoom) &&
                    now - SeenAt(bot.DesiredRoom) > 12f)
                {
                    bot.DesiredRoom = -1;
                    bot.JoinRoom = -1;
                    bot.CreateRoom = -1;
                }
                if (bot.Joined && bot.JoinedRoomId > 0 && freshList && !live.Contains(bot.JoinedRoomId) &&
                    now - SeenAt(bot.JoinedRoomId) > 12f)
                {
                    bot.LeaveRoom();
                }
            }

            if (now >= _nextTargetAt)
            {
                _nextTargetAt = now + 600f;
                _target = _minTarget + _rng.Next(_maxTarget - _minTarget + 1);
                TargetNow = _target;
                Trace($"[auto] target bots now {_target}");
            }

            int pendingTdm = 0, pendingZombie = 0, pendingCreates = 0;
            foreach (BotClient bot in _clients)
            {
                if (bot.CreateRoom < 0) continue;
                pendingCreates++;
                if (bot.CreateRoom == (int)GameMode.ZombieSurvival) pendingZombie++;
                else pendingTdm++;
            }

            int liveTdm = 0, liveZombie = 0;
            foreach (RoomEntry room in _shared.Rooms)
            {
                if (room.Mode == (byte)GameMode.ZombieSurvival) liveZombie++;
                else liveTdm++;
            }
            int botTdm = 0, botZombie = 0;
            foreach (int id in _botRooms)
            {
                if (_botRoomModes.TryGetValue(id, out byte m) && m == (byte)GameMode.ZombieSurvival) botZombie++;
                else botTdm++;
            }

            int tdmCount = Math.Max(liveTdm, botTdm) + pendingTdm;
            int zombieCount = Math.Max(liveZombie, botZombie) + pendingZombie;
            int knownRooms = Math.Max(_shared.Rooms.Count, _botRooms.Count) + pendingCreates;

            bool needTdm = tdmCount < _tdmRooms;
            bool needZombie = zombieCount < _zombieRooms;
            bool needTotal = knownRooms < _targetRooms;

            if ((needTdm || needZombie || needTotal) && now >= _nextRoomsAt)
            {
                bool makeZombie;
                if (needZombie && needTdm)
                {
                    float zDef = (_zombieRooms - zombieCount) / (float)_zombieRooms;
                    float tDef = (_tdmRooms - tdmCount) / (float)_tdmRooms;
                    makeZombie = zDef >= tDef;
                }
                else if (needZombie) makeZombie = true;
                else if (needTdm) makeZombie = false;
                else makeZombie = _zombieRooms > 0 && _rng.NextDouble() < 0.4;

                BotClient? creator = FindFreeClient();
                if (creator != null)
                {
                    if (CreateBotRoom(creator, makeZombie ? (byte)GameMode.ZombieSurvival : (byte)GameMode.TeamDeathmatch, now))
                        _nextRoomsAt = now + (knownRooms < _targetRooms ? 1.0f : 6f) + (float)_rng.NextDouble();
                    else
                        _nextRoomsAt = now + 3f;
                }
            }

            Dictionary<int, int> assigned = new();
            int assignedTotal = 0;
            foreach (BotClient bot in _clients)
            {
                if (bot.DesiredRoom <= 0) continue;
                assigned.TryGetValue(bot.DesiredRoom, out int count);
                assigned[bot.DesiredRoom] = count + 1;
                assignedTotal++;
            }

            List<RoomEntry> rooms = new(_shared.Rooms);
            rooms.Sort((a, b) =>
            {
                int ha = _botRooms.Contains(a.Id) ? 0 : 1;
                int hb = _botRooms.Contains(b.Id) ? 0 : 1;
                if (ha != hb) return ha.CompareTo(hb);
                return a.Id.CompareTo(b.Id);
            });

            foreach (RoomEntry room in rooms)
            {
                if (room.Max <= 0) continue;

                int ourJoined = 0;
                foreach (BotClient bot in _clients)
                    if (bot.Joined && bot.JoinedRoomId == room.Id) ourJoined++;

                int humans = Math.Max(0, room.Players - ourJoined);
                int desired = DesiredBots(room, humans);
                desired = Math.Min(desired, Math.Max(0, room.Max - humans));

                assigned.TryGetValue(room.Id, out int current);
                if (current < desired && assignedTotal < _target)
                {
                    int need = desired - current;
                    foreach (BotClient bot in _clients)
                    {
                        if (need <= 0 || assignedTotal >= _target) break;
                        if (!CanAssign(bot)) continue;
                        Assign(bot, room.Id);
                        need--;
                        assignedTotal++;
                    }
                }
            }

            AssignedNow = assignedTotal;
        }

        private float SeenAt(int roomId)
        {
            return _lastSeen.TryGetValue(roomId, out float t) ? t : 0f;
        }

        private int DesiredBots(RoomEntry room, int humans)
        {
            // Humans do not push bots out of a room. Kicking a joined bot made
            // it vanish and respawn at the spawn point, which looked like a
            // teleport bug. A room simply keeps its 6-8 bots.
            int perRoom = Math.Clamp(_target / Math.Max(1, _targetRooms), 6, 8);
            int extra = Math.Max(0, _target - perRoom * _targetRooms);
            int jitter = room.Id % Math.Max(1, _targetRooms);
            int want = perRoom + (jitter < extra ? 1 : 0);
            return Math.Clamp(want, 0, Math.Min(8, room.Max));
        }

        private bool CanAssign(BotClient bot)
        {
            if (bot.Joined) return false;
            return bot.Peer != null && bot.DesiredRoom <= 0 && bot.CreateRoom < 0 && bot.JoinRoom < 0;
        }

        private void Assign(BotClient bot, int roomId)
        {
            if (bot.Joined && bot.JoinedRoomId == roomId)
            {
                bot.DesiredRoom = roomId;
                return;
            }
            if (bot.Joined) bot.LeaveRoom();
            bot.DesiredRoom = roomId;
            bot.JoinRoom = roomId;
            bot.CreateRoom = -1;
            bot.CreateRoomName = "";
            bot.LastJoinTry = 0f;
        }

        private void Unassign(BotClient bot)
        {
            if (bot.Joined) bot.LeaveRoom();
            else
            {
                bot.DesiredRoom = -1;
                bot.JoinRoom = -1;
                bot.CreateRoom = -1;
                bot.CreateRoomName = "";
            }
        }

        private BotClient? FindFreeClient()
        {
            foreach (BotClient bot in _clients)
            {
                if (bot.Peer == null || bot.Joined || bot.DesiredRoom > 0) continue;
                if (bot.CreateRoom >= 0 || bot.JoinRoom >= 0) continue;
                return bot;
            }
            return null;
        }

        private bool CreateBotRoom(BotClient creator, byte mode, float now)
        {
            MapData? map = PickMap(mode);
            if (map == null)
            {
                Trace($"[auto] no whitelisted map for mode {mode}");
                return false;
            }

            creator.CreateRoom = mode;
            creator.CreateRoomName = "Auto " + (mode == (byte)GameMode.ZombieSurvival ? "Zombie " : "TDM ") + map.Name;
            creator.RequestedMap = map.Name;
            creator.DesiredRoom = 0;
            creator.LastJoinTry = 0f;
            creator.AutoCreatedRoom = false;
            Trace($"[auto] {creator.Name} creates {(mode == (byte)GameMode.ZombieSurvival ? "zombie" : "tdm")} room on {map.Name}");
            return true;
        }

        private MapData? PickMap(byte mode)
        {
            Queue<string> queue = mode == (byte)GameMode.ZombieSurvival ? _zombieQueue : _tdmQueue;
            IReadOnlyList<string> names = ModeMaps(mode == (byte)GameMode.ZombieSurvival ? GameMode.ZombieSurvival : GameMode.TeamDeathmatch);

            HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
            foreach (RoomEntry room in _shared.Rooms) used.Add(room.Map);
            foreach (string usedMap in _botRoomMaps.Values) used.Add(usedMap);
            foreach (BotClient bot in _clients)
                if (bot.CreateRoom >= 0 && !string.IsNullOrEmpty(bot.RequestedMap)) used.Add(bot.RequestedMap);

            for (int attempt = 0; attempt < names.Count * 2; attempt++)
            {
                if (queue.Count == 0) RefillQueue(queue, names);
                if (queue.Count == 0) break;
                string name = queue.Dequeue();
                if (used.Contains(name)) continue;
                string key = mode == (byte)GameMode.ZombieSurvival ? name + "#zombie" : name;
                if (!_shared.Maps.TryGetValue(key, out MapData? map)) continue;
                _lastPickedMap = name;
                return map;
            }

            // All whitelisted maps are already in use: recycle, but avoid the
            // map we picked last time so the same room is not recreated twice.
            List<string> fallback = new();
            foreach (string name in names)
            {
                string key = mode == (byte)GameMode.ZombieSurvival ? name + "#zombie" : name;
                if (!name.Equals(_lastPickedMap, StringComparison.OrdinalIgnoreCase) &&
                    _shared.Maps.ContainsKey(key))
                    fallback.Add(name);
            }
            if (fallback.Count == 0) fallback.AddRange(names);
            if (fallback.Count == 0) return null;

            string pick = fallback[_rng.Next(fallback.Count)];
            _lastPickedMap = pick;
            string pickKey = mode == (byte)GameMode.ZombieSurvival ? pick + "#zombie" : pick;
            return _shared.Maps.TryGetValue(pickKey, out MapData? chosen) ? chosen : null;
        }

        private void RefillQueue(Queue<string> queue, IReadOnlyList<string> names)
        {
            HashSet<string> zombieMaps = new(ModeMaps(GameMode.ZombieSurvival), StringComparer.OrdinalIgnoreCase);
            List<string> preferred = new();
            List<string> reserved = new();

            bool zombieQueue = queue == _zombieQueue;
            foreach (string name in names)
            {
                string key = zombieQueue ? name + "#zombie" : name;
                if (!_shared.Maps.ContainsKey(key)) continue;
                if (preferred.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                    reserved.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (queue == _tdmQueue && zombieMaps.Contains(name)) reserved.Add(name);
                else preferred.Add(name);
            }

            Shuffle(preferred);
            Shuffle(reserved);
            preferred.AddRange(reserved);

            if (preferred.Count > 1 && preferred[0].Equals(_lastPickedMap, StringComparison.OrdinalIgnoreCase))
                (preferred[0], preferred[^1]) = (preferred[^1], preferred[0]);

            foreach (string name in preferred) queue.Enqueue(name);
        }

        private void Shuffle(List<string> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }

        private void RequestRoomList()
        {
            for (int k = 0; k < _clients.Count; k++)
            {
                BotClient bot = _clients[(_listIndex + k) % _clients.Count];
                if (bot.Peer == null) continue;
                _listIndex = (_listIndex + k + 1) % _clients.Count;
                bot.RequestRoomList();
                return;
            }
        }
    }

    /// <summary>
    /// Owns the bot clients inside the server process. No --bot process and no
    /// external supervisor: a server restart brings all rooms back by itself.
    /// </summary>
    public sealed class Host
    {
        private readonly Shared _shared;
        private readonly List<BotClient> _clients;
        private readonly AutoManager _manager;
        private readonly string _host;
        private readonly int _port;
        private Thread? _thread;
        private volatile bool _stop;
        private volatile int _connected;
        private volatile int _joined;

        public string Status =>
            $"connected={_connected} joined={_joined} assigned={_manager.AssignedNow} target={_manager.TargetNow} botrooms={_manager.BotRoomCount}";

        public Host(Dictionary<string, MapData> maps, MapRules rules, string host, int port, int min, int max, int rooms)
        {
            _shared = new Shared { Rules = rules };
            foreach (KeyValuePair<string, MapData> kv in maps) _shared.Maps[kv.Key] = kv.Value;
            _host = host;
            _port = port;
            _clients = new List<BotClient>(Math.Max(1, max));

            for (int i = 0; i < Math.Max(1, max); i++)
            {
                BotClient bot = new(AutoName(i), _shared, i)
                {
                    Auto = true,
                    Move = true,
                    CanFire = true,
                    Aim = true,
                    Host = host,
                    Port = port,
                    NextConnectAt = i * 0.08f
                };
                _clients.Add(bot);
            }

            _manager = new AutoManager(_shared, _clients, min, max, rooms);
        }

        public void Start()
        {
            WarmNavs();
            _thread = new Thread(Loop) { IsBackground = true, Name = "VlalBots" };
            _thread.Start();
            Trace($"[bots] in-process host: {_clients.Count} clients -> {_host}:{_port}");
        }

        private void WarmNavs()
        {
            MapRules rules = _shared.Rules ?? MapRules.Default;
            List<string> keys = new();
            foreach (string name in rules.Tdm) keys.Add(name);
            foreach (string name in rules.Zombie) keys.Add(name + "#zombie");

            List<MapData> maps = new();
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (string key in keys)
            {
                if (!_shared.Maps.TryGetValue(key, out MapData? map)) continue;
                if (seen.Add(map.Key)) maps.Add(map);
            }

            Trace($"[bots] warming {maps.Count} navmeshes");
            long started = Environment.TickCount64;
            Parallel.ForEach(maps, map =>
            {
                NavMesh nav = NavMesh.LoadOrBuild(map);
                lock (_shared.Navs) _shared.Navs[map.Key] = nav;
            });
            Trace($"[bots] navmeshes ready in {Environment.TickCount64 - started} ms");
        }

        private void Loop()
        {
            Stopwatch sw = Stopwatch.StartNew();
            float last = 0f;
            float nextStatus = 0f;

            while (!_stop)
            {
                float now = (float)sw.Elapsed.TotalSeconds;
                float dt = now - last;
                last = now;

                foreach (BotClient bot in _clients) bot.Poll(dt, now);
                _manager.Tick(now);

                if (now >= nextStatus)
                {
                    nextStatus = now + 5f;
                    int connected = 0, joined = 0;
                    int moved = 0, jumps = 0, stuck = 0, inputs = 0, aiCalls = 0, combatCalls = 0;
                    int reloads = 0, drySwitches = 0, coverReloads = 0;
                    double aiMs = 0, reactMs = 0, combatMs = 0;
                    long reactCount = 0;
                    float travel = 0f;
                    foreach (BotClient bot in _clients)
                    {
                        if (bot.Peer != null) connected++;
                        if (!bot.Joined) continue;
                        joined++;
                        if (bot.Traveled > 3f) moved++;
                        travel += bot.Traveled;
                        jumps += bot.Jumps;
                        stuck += bot.StuckEvents;
                        inputs += bot.Inputs;
                        aiMs += bot.AiMs;
                        aiCalls += bot.AiCalls;
                        combatMs += bot.CombatMs;
                        combatCalls += bot.CombatCalls;
                        reloads += bot.Reloads;
                        drySwitches += bot.DrySwitches;
                        coverReloads += bot.CoverReloads;
                        reactMs += bot.ReactMs;
                        reactCount += bot.ReactCount;
                    }
                    _connected = connected;
                    _joined = joined;
                    Console.WriteLine($"[bots] connected={connected}/{_clients.Count} joined={joined} assigned={_manager.AssignedNow} target={_manager.TargetNow} botrooms={_manager.BotRoomCount} moved={moved} travel={(joined > 0 ? travel / joined : 0f):F0}m jumps={jumps} stuck={stuck} ai={(aiCalls > 0 ? aiMs / aiCalls : 0):F2}ms in={(joined > 0 && now > 1f ? inputs / (joined * now) : 0f):F0}/s path={(PathCalls > 0 ? PathMs / PathCalls : 0):F1}ms/{PathCalls}/{PathFails} nav={NavMesh.DiagNearMs:F0}/{NavMesh.DiagAstarMs:F0}/{NavMesh.DiagSmoothMs:F0} pf={NavMesh.FailStart}/{NavMesh.FailGoal}/{NavMesh.FailAstar}/{NavMesh.FailCap}/{NavMesh.FailComp} react={(reactCount > 0 ? reactMs / reactCount : 0):F0}ms/{reactCount} reloads={reloads} drySwitches={drySwitches} coverReloads={coverReloads} combat={(combatCalls > 0 ? combatMs / combatCalls : 0):F2}ms");
                }

                Thread.Sleep(10);
            }

            foreach (BotClient bot in _clients)
            {
                try
                {
                    bot.Net.DisconnectAll();
                    bot.Net.Stop();
                }
                catch
                {
                    // shutdown
                }
            }
        }

        public void Stop()
        {
            _stop = true;
            _thread?.Join(5000);
            PrintDiag(_clients);
        }
    }

    /// <summary>A0: one parseable key=value summary per run. Silent when
    /// Diag is off.</summary>
    private static void PrintDiag(IEnumerable<BotClient> clients)
    {
        if (!Diag) return;
        int bots = 0;
        float visible = 0f, fire = 0f, zero = 0f, maxSilence = 0f, maxYaw = 0f;
        int reloads = 0, drySwitches = 0, coverReloads = 0;
        List<float> react = new();
        foreach (BotClient bot in clients)
        {
            bots++;
            visible += bot.DiagVisibleTime;
            fire += bot.DiagFireTime;
            zero += bot.DiagZeroTime;
            maxSilence = MathF.Max(maxSilence, bot.DiagMaxSilence);
            maxYaw = MathF.Max(maxYaw, bot.DiagMaxYaw);
            reloads += bot.Reloads;
            drySwitches += bot.DrySwitches;
            coverReloads += bot.CoverReloads;
            react.AddRange(bot.DiagReact);
        }
        react.Sort();
        float Pick(float q) => react.Count == 0
            ? 0f
            : react[Math.Clamp((int)(q * (react.Count - 1) + 0.5f), 0, react.Count - 1)];
        Trace($"[diag] bots={bots} visible={visible:F1} fire={fire:F1} " +
                          $"duty={(visible > 0f ? 100f * fire / visible : 0f):F1} " +
                          $"zero={zero:F1} zeroPct={(visible > 0f ? 100f * zero / visible : 0f):F1} " +
                          $"maxSilence={maxSilence:F2} maxYaw={maxYaw:F1} " +
                          $"reactN={react.Count} p50={Pick(0.5f):F0} p95={Pick(0.95f):F0} " +
                          $"reloads={reloads} drySwitches={drySwitches} coverReloads={coverReloads}");
    }

    public static int Run(string[] args)
    {
        string host = "127.0.0.1";
        int port = 14883;
        int bots = 1;
        bool botsSet = false;
        int createMode = 0;
        int joinRoom = -1;
        string map = "Office";
        string mapsDir = "maps";
        float seconds = 10f;
        bool secondsSet = false;
        float leaveAfter = 0f;
        bool move = true;
        bool fire = false;
        bool aim = false;
        bool auto = false;
        int minTarget = 90;
        int maxTarget = 120;
        int autoRooms = 15;
        string prefix = "Bot";

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--host": host = args[++i]; break;
                case "--port": port = int.Parse(args[++i]); break;
                case "--bots": bots = int.Parse(args[++i]); botsSet = true; break;
                case "--mode": createMode = int.Parse(args[++i]); break;
                case "--join": joinRoom = int.Parse(args[++i]); break;
                case "--map": map = args[++i]; break;
                case "--maps": mapsDir = args[++i]; break;
                case "--seconds": seconds = float.Parse(args[++i]); secondsSet = true; break;
                case "--leave-after": leaveAfter = float.Parse(args[++i]); break;
                case "--move": move = bool.Parse(args[++i]); break;
                case "--fire": fire = bool.Parse(args[++i]); break;
                case "--aim": aim = bool.Parse(args[++i]); break;
                case "--auto": auto = true; break;
                case "--min": minTarget = int.Parse(args[++i]); break;
                case "--max": maxTarget = int.Parse(args[++i]); break;
                case "--rooms": autoRooms = int.Parse(args[++i]); break;
                case "--prefix": prefix = args[++i]; break;
                case "--diag": Diag = true; break;
            }
        }

        if (auto)
        {
            if (!botsSet) bots = maxTarget;
            if (bots < minTarget) bots = minTarget;
            if (!secondsSet) seconds = 86400f;
            move = true;
            fire = true;
            aim = true;
        }

        Shared shared = new();
        try
        {
            shared.Rules = MapRules.Load(Path.Combine(mapsDir, "modes.json"));
            Dictionary<string, MapData> loaded = MapStore.LoadAll(mapsDir);
            foreach (KeyValuePair<string, MapData> kv in loaded)
                shared.Maps[kv.Key] = kv.Value;
            Trace($"bot maps loaded: {loaded.Values.Distinct().Count()}");
        }
        catch (Exception ex)
        {
            Trace("bot maps not loaded: " + ex.Message);
        }

        List<BotClient> clients = new();
        for (int i = 0; i < bots; i++)
        {
            string name = auto ? AutoName(i) : prefix + i;
            BotClient bot = new(name, shared, i)
            {
                CreateRoom = !auto && i == 0 && joinRoom < 0 ? createMode : -1,
                JoinRoom = auto ? -1 : joinRoom,
                RequestedMap = map,
                Move = move,
                CanFire = fire,
                Aim = aim,
                Auto = auto,
                Host = host,
                Port = port,
                NextConnectAt = auto ? i * 0.08f : 0f
            };
            clients.Add(bot);
            if (!auto)
            {
                bot.Start(host, port);
                Thread.Sleep(150);
            }
        }

        AutoManager? manager = auto ? new AutoManager(shared, clients, minTarget, maxTarget, autoRooms) : null;

        Stopwatch sw = Stopwatch.StartNew();
        float last = 0;
        bool left = false;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            float now = (float)sw.Elapsed.TotalSeconds;
            float dt = now - last;
            last = now;
            foreach (BotClient bot in clients) bot.Poll(dt, now);
            manager?.Tick(now);
            if (!left && leaveAfter > 0f && now >= leaveAfter)
            {
                left = true;
                Trace("leave requested");
                foreach (BotClient bot in clients)
                {
                    if (bot.Joined) bot.LeaveRoom();
                }
            }
            Thread.Sleep(10);
        }

        foreach (BotClient bot in clients)
        {
            bot.Net.DisconnectAll();
            bot.Net.Stop();
        }
        PrintDiag(clients);
        Trace("bot done");
        return 0;
    }

    private static string AutoName(int index)
    {
        string[] pool =
        {
            "Vlad", "Sniper", "Kaban", "Misha", "Ghost", "Rex", "Tosha", "Lexa",
            "Frost", "Bandit", "Krot", "Shaman", "Ded", "Pchel", "Volk", "Zheka",
            "Timokha", "Sanya", "Kostya", "Dima", "Artem", "Max", "Ilya", "Nikita",
            "Egor", "Vova", "Slava", "Roma", "Pasha", "Gena", "Boris", "Kirill",
            "Oleg", "Yura", "Grisha", "Stepan", "Fedor", "Matvey", "Denis", "Anton",
            "Semen", "Taras", "Naik", "Pro", "Skill", "Noob", "Kek", "Zevs",
            "Loki", "Tank", "Dron", "Kot", "Lis", "Mrak", "Nord", "Voron"
        };
        string name = pool[index % pool.Length];
        int round = index / pool.Length;
        if (round > 0) name += (round + 1).ToString();
        return name;
    }
}
