using System.Numerics;
using System.Globalization;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using VlalStrike.Shared;

namespace VlalStrike.Server;

public enum RoundState : byte
{
    Waiting = 0,
    StartRound = 1,
    PlayRound = 2,
    EndRound = 3
}

public readonly record struct MatchSummary(int Kills, int Deaths, int Headshots, long Money, long Xp)
{
    public bool HasResult => Kills > 0 || Deaths > 0 || Headshots > 0 || Money > 0 || Xp > 0;
}

public sealed class Player
{
    public int Id;
    public NetPeer Peer = null!;
    public string AccountId = "";
    public string Name = "";
    /// <summary>Loopback transport (built-in bot process). Corrections and the
    /// auto-manager use it; it is not the account flag.</summary>
    public bool IsBot;
    /// <summary>accounts.is_bot: the account itself belongs to a bot.</summary>
    public bool IsBotAccount;
    /// <summary>Account level, copied from the profile on join.</summary>
    public int Level = 1;
    /// <summary>Stable numeric key of AccountId for the SPlayers trailer.</summary>
    public int AccountKey;
    /// <summary>Chosen character skin, 0..8 (0 = default). 99 is a client-only
    /// zombie look and is never sent in the players trailer. Kept for the bot
    /// account row; the wire carries the three slots below.</summary>
    public int SkinId;
    /// <summary>Character skin slots (CTeam): head, body and legs are three
    /// independent 0..8 ids from PlayerSkins. 99 is the client-only zombie
    /// look and is never serialized.</summary>
    public int Head;
    public int Body;
    public int Legs;
    /// <summary>Clan tag from the account (SetClan), copied on join. Shown in
    /// the 5.0.5 scoreboard; empty for players without a clan.</summary>
    public string Clan = "";
    /// <summary>Sticker pairs (slot 1..4, sticker id 0..44) chosen with
    /// CSelectWeapon. Stored for the server-side sticker ownership of F7;
    /// v8 does not broadcast them yet.</summary>
    public int StickerCount;
    public readonly byte[] StickerPairs = new byte[Protocol.MaxStickers * 2];
    public int Team;
    public bool Zombie;
    public Vector3 Position;
    public Vector3 Velocity;
    /// <summary>
    /// The shared motor state (shared/MoveSim.cs): throttle, fall speed and the
    /// jump latch live here the way they live in vp_FPController on the client.
    /// </summary>
    public MoveState Motor;
    /// <summary>Leftover time that has not been simulated at the 20 ms client step yet.</summary>
    public float MoveAcc;
    public float Yaw;
    public float Pitch;
    public bool Grounded;
    /// <summary>
    /// Where this body stood on the last few ticks, used to rewind shots to
    /// what the shooter actually saw (server/PositionHistory.cs).
    /// </summary>
    public readonly PositionHistory History = new();
    /// <summary>
    /// Forces the lag-compensation window for this body, in seconds. Negative
    /// means "use the measured ping"; tests and admin tools set it explicitly.
    /// </summary>
    public float RewindOverrideSeconds = -1f;
    public bool Alive;
    public int Health;
    public int MaxHealth = 100;
    /// <summary>Tick on which the magazine finished reloading (trigger is dead that tick).</summary>
    public uint ReloadDoneTick = uint.MaxValue;
    public int WeaponSlot = 2;
    public int WeaponId;
    public int WeaponSkinId;
    public readonly int[] WeaponIds = new int[3];
    public readonly int[] WeaponSkinIds = new int[3];
    // Ammo is tracked per weapon slot (0 knife, 1 pistol, 2 primary). The
    // server is the only source of truth: switching slots never refills.
    public readonly int[] Mag = new int[3];
    public readonly int[] Reserve = new int[3];
    public readonly float[] NextFire = new float[3];
    public readonly float[] ReloadEnd = new float[3];
    public float NextSwitch;
    // Crosshair state, mirrors UICrosshair.Accuracy on the client: it grows
    // per shot, decays to 5 over a second and starts at Accuracy * 1.5 when a
    // gun is drawn. Lives on the server so cheating the client crosshair
    // cannot tighten the real spread.
    public float Accuracy = Room.AccuracyFloor;
    /// <summary>Accuracy value the current decay tween starts from (the value
    /// at the last shot), so the slide stays linear like the client DOTween.</summary>
    public float AccuracyFrom = Room.AccuracyFloor;
    // Окно запросов CWeaponQuery: не чаще 10 раз в секунду с игрока.
    public float WeaponQueryWindow;
    public int WeaponQueryCount;
    public float NextTeamAt;
    public int Kills;
    public int Deaths;
    public int Headshots;
    public long PendingMoney;
    public long PendingXp;
    public int SessionKills;
    public int SessionDeaths;
    public int SessionHeadshots;
    public long SessionMoney;
    public long SessionXp;
    public float RespawnAt;
    public float SpawnProtect;
    public uint LastInputSeq;
    public float LastInputTime;
    public float MoveX;
    public float MoveZ;
    public byte Buttons;
    public bool Crouch;
    public readonly List<int> Cache = new();
    public float JoinedAt;
    public float LastChatAt;
    public bool Ready;
    public float LastPosTime;
    public bool PosDriven;
    public int Rejects;
    public float LastPosLog;
    public float LastCorrectAt;
    public float NextTeleportAt;
    public Vector3 LastStuckPos;
    public float LastStuckCheck;
    public int StuckChecks;

    // Honest reconciliation. LastInputSeq is the newest frame the server
    // accepted (controls source), AckSeq is the newest frame whose whole
    // client time has been simulated. They differ when a burst is longer than
    // one tick's step budget.
    public uint AckSeq;
    public double ClientTime;
    public double SimTime;
    public readonly Queue<(uint Seq, double End)> PendingAcks = new();
    /// <summary>A jump tap seen in a frame shorter than one motor step is kept
    /// until the next simulated step, otherwise two frames in one tick lose it.</summary>
    public bool PendingJump;
    public uint CorrectionNumber;
    public Vector3 LastCorrectionPos;
    public float LastCorrectionYaw;
    public bool CorrectionSent;

    public bool IsZombieNow => Zombie;
}

public sealed class Room
{
    public const int TdmMaxScore = 100;
    public const int ZombieMaxScore = 20;
    public const float TdmRoundTime = 900f;
    public const float ZombieRoundTime = 300f;
    /// <summary>Motor steps a single server tick may simulate (5 x 20 ms).</summary>
    private const int MaxStepsPerTick = 5;
    /// <summary>Reconciliation pulse: 2 Hz instead of the old 10 Hz.</summary>
    private const float CorrectionInterval = 0.5f;
    /// <summary>Dead zone against the last sent correction, not against every tick.</summary>
    private const float CorrectionDeadZone = 0.02f;
    private const float CorrectionYawDeadZone = 0.5f;
    public const float InfestationDelay = 20f;
    public const float MatchEndDelay = 5f;
    public const float MapChangeDelay = 5f;
    public const float RoundEndDelay = 8f;
    public const float SwitchCooldown = 0.35f;
    public const float TeamSwitchCooldown = 1f;
    public const float RespawnDelay = 3f;

    // A client that stops sending positions for this long has its body taken
    // over by the server, so a frozen app cannot hover in the air.
    public const float InputLostAfter = 2f;

    // Preferred distance from a living enemy when the server picks a spawn.
    public const float SpawnMinEnemyDistance = 8f;

    public static bool Verbose;

    // ---------------------------------------------------------------- weapons
    //
    // The three slots are fixed (0 knife, 1 pistol, 2 primary); the weapon
    // inside a slot is the player's choice and comes from the client table in
    // server/Weapons.g.cs, which tools/decode_weapons.py generates from
    // GameSettings.asset. No hand-copied numbers live here any more.

    /// <summary>Knife slot id, already used by zombies and bots.</summary>
    public const int KnifeId = 17;
    /// <summary>Starter pistol (Glock). Id 1 is the AK-47, a rifle, and is
    /// therefore not a legal pistol any more.</summary>
    public const int PistolId = 3;
    /// <summary>Starter primary (UMP-45), kept from the previous build.</summary>
    public const int RifleId = 12;
    /// <summary>Highest character skin the atlas has (1-0..1-8 / 2-0..2-8).
    /// 99 is the zombie sprite and stays a client-side look.</summary>
    public const int MaxPlayerSkin = 8;

    /// <summary>Per-slot weapon id used when the player has not chosen one.</summary>
    public static readonly int[] SlotDefaults = { KnifeId, PistolId, RifleId };

    // UICrosshair in every map scene: MaxAccuracy 90, Accuracy 10, Duration 1.
    public const float MaxAccuracy = 90f;
    public const float AccuracyFloor = 5f;
    public const float AccuracyDecaySeconds = 1f;
    /// <summary>
    /// NetPlayers.RemoteDelay: the client renders remote bodies 100 ms behind
    /// its own clock. Shots are rewound by this plus the network trip.
    /// </summary>
    public const float ClientRenderDelay = 0.1f;
    /// <summary>Hard cap on lag compensation: nobody gets more than 350 ms.</summary>
    public const float MaxRewind = 0.35f;
    /// <summary>Client SetAccuracy/Fire multiply the table value by 1.5.</summary>
    public const float AccuracyScale = 1.5f;

    // UICrosshair.Fire returns the crosshair offset in viewport units:
    // x = Accuracy/1600, y = Accuracy/960. PlayerCamera.fieldOfView is 60 and
    // the game runs 16:9, so a viewport offset becomes an angle through
    // tan(a) = 2 * offset * tan(30) (times the aspect for the horizontal axis).
    public const float VerticalFovDegrees = 60f;
    public const float ViewportAspect = 16f / 9f;
    private const float HorizontalPerViewport = 2f * ViewportAspect * 0.57735027f; // 2*tan(30)
    private const float VerticalPerViewport = 2f * 0.57735027f;

    private static readonly WeaponInfo FallbackWeapon = new(
        KnifeId, "Knife", WeaponClass.Knife, 0, 0, 1f, 0.4f, 1.5f, 100, 60, 40, 30,
        5f, 0f, 1, 0.001f, false, 10, 0.1f, 0f, 0f, false, 0, 0f);

    private readonly Random _rng;
    private readonly Db _db;
    private readonly IReadOnlyList<MapData> _rotation;
    private bool _matchOver;
    private float _rotationUntil;

    public int Id { get; }
    public string Name { get; }
    public string Password { get; }
    public GameMode Mode { get; }
    public MapData Map { get; private set; }
    /// <summary>Only mode (12): the weapon every player is forced to use,
    /// chosen when the room is created (0 = none). Sent in SRoomList/SJoinOk;
    /// the issuance itself belongs to the mode layer (F6).</summary>
    public int OnlyWeaponId { get; }
    /// <summary>Collision world over the Unity-exported geometry of <see cref="Map"/>.</summary>
    private ServerCollisionWorld _world;
    public int MaxPlayers { get; }
    public Dictionary<int, Player> Players { get; } = new();
    public RoundState State { get; private set; }
    public int ScoreBlue { get; private set; }
    public int ScoreRed { get; private set; }
    public float RoundTimer { get; private set; }
    public float StateUntil { get; private set; }
    public uint TickCount { get; private set; }
    public float CreatedAt { get; }
    public float LastActivity { get; private set; }
    public string LastMessage { get; private set; } = "";
    private float _nextPlayersAt;
    // Per-tick buffer for the v7 input frames (at most 8 per player per tick).
    private readonly InputFrame[] _inputFrames = new InputFrame[PlayerInputQueue.MaxPerTick];
    // Shots are resolved after every body has moved and been recorded, so the
    // rewind sees this tick's positions and not half of them.
    private readonly List<Player> _pendingFire = new(64);

    public Room(int id, string name, string password, GameMode mode, MapData map, int maxPlayers,
        float now, Db db, IReadOnlyList<MapData> rotation, int onlyWeaponId = 0)
    {
        OnlyWeaponId = Weapons.TryGet(onlyWeaponId, out _) ? onlyWeaponId : 0;
        Id = id;
        Name = name;
        Password = password;
        Mode = mode;
        Map = map;
        _world = new ServerCollisionWorld(Map);
        MaxPlayers = Math.Clamp(maxPlayers, 2, 32);
        CreatedAt = now;
        LastActivity = now;
        _rng = new Random(id * 7919 + Environment.TickCount);
        State = RoundState.Waiting;
        _db = db;
        _rotation = rotation;
    }

    public int PlayerCount => Players.Count;

    public bool CheckPassword(string password) => string.IsNullOrEmpty(Password) || Password == password;

    public void AddPlayer(Player player, float now)
    {
        player.JoinedAt = now;
        player.LastInputTime = now;
        player.LastPosTime = now;
        player.LastInputSeq = 0;
        player.AckSeq = 0;
        player.ClientTime = 0;
        player.SimTime = 0;
        player.PendingAcks.Clear();
        player.PendingJump = false;
        player.CorrectionNumber = 0;
        player.CorrectionSent = true;
        player.LastCorrectAt = 0f;
        player.Kills = 0;
        player.Deaths = 0;
        player.Headshots = 0;
        player.PendingMoney = 0;
        player.PendingXp = 0;
        player.SessionKills = 0;
        player.SessionDeaths = 0;
        player.SessionHeadshots = 0;
        player.SessionMoney = 0;
        player.SessionXp = 0;
        player.Velocity = Vector3.Zero;
        player.Grounded = false;

        if (Mode == GameMode.TeamDeathmatch)
        {
            int blue = 0, red = 0;
            foreach (Player p in Players.Values)
            {
                if (p.Team == 1) blue++;
                else if (p.Team == 2) red++;
            }
            player.Team = blue <= red ? 1 : 2;
            player.Zombie = false;
        }
        else
        {
            player.Team = 1;
            player.Zombie = false;
        }

        Players[player.Id] = player;
        Respawn(player, now);

        if (now >= _rotationUntil)
        {
            if (Mode == GameMode.TeamDeathmatch && State == RoundState.Waiting)
                BeginRound(now);
            else if (Mode == GameMode.ZombieSurvival && State == RoundState.Waiting && Players.Count >= 2)
                BeginRound(now);
        }

        LastActivity = now;
        BroadcastScore();
        SendPlayers();
    }

    public MatchSummary? RemovePlayer(int playerId, float now)
    {
        if (!Players.Remove(playerId, out Player? player)) return null;
        MatchSummary summary = Settle(player);
        LastActivity = now;
        if (Mode == GameMode.ZombieSurvival && State == RoundState.PlayRound && Players.Count > 0)
        {
            if (HumansAlive() == 0) EndRound(2, now, "Zombies win");
        }
        if (Players.Count == 0)
        {
            State = RoundState.Waiting;
            ScoreBlue = 0;
            ScoreRed = 0;
            _matchOver = false;
            _rotationUntil = 0f;
        }
        if (Players.Count > 0) SendPlayers();
        return summary.HasResult ? summary : null;
    }

    private MatchSummary Settle(Player p)
    {
        if (p.Kills > 0 || p.Deaths > 0 || p.Headshots > 0 || p.PendingMoney > 0 || p.PendingXp > 0)
        {
            // Bot accounts earn xp and money exactly like humans: they now have
            // a real accounts row with is_bot=1. The transport flag p.IsBot is
            // still used for corrections and the auto-manager, not for payouts.
            if (!string.IsNullOrEmpty(p.AccountId))
                _db.AddMatch(p.AccountId, p.Kills, p.Deaths, p.Headshots, p.PendingMoney, p.PendingXp);
            p.SessionKills += p.Kills;
            p.SessionDeaths += p.Deaths;
            p.SessionHeadshots += p.Headshots;
            p.SessionMoney += p.PendingMoney;
            p.SessionXp += p.PendingXp;
            p.Kills = 0;
            p.Deaths = 0;
            p.Headshots = 0;
            p.PendingMoney = 0;
            p.PendingXp = 0;
        }
        return new MatchSummary(p.SessionKills, p.SessionDeaths, p.SessionHeadshots, p.SessionMoney, p.SessionXp);
    }

    private void SettleMatch()
    {
        foreach (Player p in Players.Values) Settle(p);
    }

    public void Tick(float now, float dt)
    {
        TickCount++;

        switch (State)
        {
            case RoundState.Waiting:
                if (now >= _rotationUntil)
                {
                    if (Mode == GameMode.TeamDeathmatch && Players.Count >= 1) BeginRound(now);
                    else if (Mode == GameMode.ZombieSurvival && Players.Count >= 2) BeginRound(now);
                }
                break;
            case RoundState.StartRound:
                if (now >= StateUntil) StartPlay(now);
                break;
            case RoundState.PlayRound:
                RoundTimer -= dt;
                if (RoundTimer <= 0f)
                {
                    if (Mode == GameMode.TeamDeathmatch)
                        EndRound(ScoreBlue == ScoreRed ? 0 : (ScoreBlue > ScoreRed ? 1 : 2), now, "Time", true);
                    else
                        EndRound(1, now, "Survivors win");
                }
                break;
            case RoundState.EndRound:
                if (now >= StateUntil)
                {
                    if (_matchOver)
                    {
                        SettleMatch();
                        RotateMap(now);
                    }
                    else
                    {
                        BeginRound(now);
                    }
                }
                break;
        }

        if (State == RoundState.PlayRound || State == RoundState.StartRound)
        {
            foreach (Player p in Players.Values)
            {
                if (!p.Alive)
                {
                    if (now >= p.RespawnAt) Respawn(p, now);
                    continue;
                }

                // No AFK kill: standing still or losing input must never
                // count as a death. Bots and players stay alive until an
                // actual enemy, the void or the round timer kills them.
                if (Guard(p, now)) continue;


                // A frozen or minimised client sends no input: instead of
                // letting the body run on the last controls forever, the
                // server stops the movement. Gravity, falling, death and
                // respawn keep running on server time, so freezing the app is
                // never a way to become untouchable.
                PlayerInputQueue? input = PlayerInputs.Find(p.Id);
                if (input != null)
                {
                    if (now - p.LastInputTime > InputLostAfter)
                    {
                        p.MoveX = 0f;
                        p.MoveZ = 0f;
                        p.Buttons = 0;
                    }
                }
                else if (p.PosDriven && now - p.LastPosTime > InputLostAfter)
                {
                    p.PosDriven = false;
                    p.MoveX = 0f;
                    p.MoveZ = 0f;
                    p.Buttons = 0;
                }

                if (input != null)
                {
                    // v7: the client only sends controls. Every accepted frame
                    // is simulated here with the client dt, so position, speed
                    // and gravity stay server-owned. No frames this tick means
                    // "keep the last controls" (packet jitter), never a reset.
                    p.PosDriven = false;
                    input.BeginTick();
                    int steps = 0;
                    int consumed = 0;

                    // Consume a frame only while its client time can still be
                    // simulated this tick. A burst therefore stays queued in
                    // order instead of having its newest controls applied to
                    // time that belonged to older frames.
                    while (consumed < PlayerInputQueue.MaxPerTick && steps < MaxStepsPerTick &&
                           input.TryDequeue(out InputFrame frame))
                    {
                        consumed++;
                        p.MoveX = frame.MoveX;
                        p.MoveZ = frame.MoveZ;
                        p.Yaw = frame.Yaw;
                        p.Pitch = frame.Pitch;
                        p.Buttons = frame.Buttons;
                        // 5.0.5 has no crouch: BtnCrouch (2) is reserved and
                        // never set by the client, so the flag stays false even
                        // if a modified client sends the bit.
                        p.Crouch = false;
                        p.LastInputSeq = frame.Seq;
                        p.LastInputTime = now;

                        // A tap shorter than one 20 ms motor step must survive
                        // the next frame in the same tick.
                        if ((frame.Buttons & Protocol.BtnJump) != 0) p.PendingJump = true;

                        p.ClientTime += frame.Dt;
                        p.PendingAcks.Enqueue((frame.Seq, p.ClientTime));
                        p.MoveAcc += frame.Dt;
                        steps = SimulateSteps(p, now, steps);
                    }

                    // Time accepted in an earlier burst still has to be
                    // simulated, even when this tick carried no packet.
                    steps = SimulateSteps(p, now, steps);
                    if (p.MoveAcc > 0.5f) p.MoveAcc = 0.5f;

                    // The ack is the newest frame whose whole client time is
                    // now simulated. Acking the newest *accepted* frame was the
                    // systematic rollback on the run: the body was still a
                    // frame behind the number the client rewound to.
                    while (p.PendingAcks.Count > 0 && p.PendingAcks.Peek().End <= p.SimTime + 1e-4)
                        p.AckSeq = p.PendingAcks.Dequeue().Seq;
                }
                else if (!p.PosDriven)
                {
                    // Tests and legacy sessions without a queue keep the old
                    // server-driven path.
                    ApplyMovement(p, now, dt);
                }

                // Where this body is right now: lag compensation rewinds shots
                // to the sample that matches what the shooter's screen showed.
                p.History.Record(now, p.Position, p.Grounded);

                int slot = SlotOf(p);
                // Crosshair cools down on server time, so a client that never
                // draws or never fires cannot keep a laser-accurate spread.
                DecayAccuracy(p, dt, WeaponFor(p, slot));
                if ((p.Buttons & Protocol.BtnFire) != 0) _pendingFire.Add(p);
                if ((p.Buttons & Protocol.BtnReload) != 0) StartReload(p, now);

                // Only the slot the player is holding can finish a reload:
                // a holstered reload is dropped in SelectWeapon and death
                // clears every timer, so a dead or switched player can never
                // get a free magazine from a stale ReloadEnd.
                if (p.ReloadEnd[slot] > 0f && now >= p.ReloadEnd[slot]) FinishReload(p, slot);

                // v7 reconciliation: 2 Hz server position at the last input the
                // server really simulated, and only when the body actually
                // moved past the dead zone. Bots need no reconciliation.
                if (!p.IsBot && now - p.LastCorrectAt >= CorrectionInterval)
                {
                    p.LastCorrectAt = now;
                    float moved = (p.Position - p.LastCorrectionPos).Length();
                    float yawMoved = MathF.Abs(AngleDelta(p.LastCorrectionYaw, p.Yaw));
                    if (!p.CorrectionSent) p.CorrectionSent = true;
                    else if (moved >= CorrectionDeadZone || yawMoved >= CorrectionYawDeadZone)
                        SendCorrection(p, DeliveryMethod.Unreliable);
                }
            }
        }

        if (_pendingFire.Count > 0)
        {
            // Every body is at its tick position and in the history now, so a
            // shot is resolved against one consistent world.
            foreach (Player shooter in _pendingFire)
            {
                // A trigger held through a reload does not spend the round the
                // reload just put in: the client fires on its next frame.
                if (shooter.ReloadDoneTick == TickCount) continue;
                TryFire(shooter, now);
            }
            _pendingFire.Clear();
        }

        if (now >= _nextPlayersAt)
        {
            _nextPlayersAt = now + 1f;
            SendPlayers();
        }

        SendSnapshot(now);
    }

    private void BeginRound(float now)
    {
        LastMessage = "";
        if (Mode == GameMode.TeamDeathmatch)
        {
            State = RoundState.PlayRound;
            RoundTimer = TdmRoundTime;
            foreach (Player p in Players.Values)
            {
                p.Zombie = false;
                p.Team = p.Team == 0 ? 1 : p.Team;
                Respawn(p, now);
            }
            BroadcastRound("Round started");
        }
        else
        {
            State = RoundState.StartRound;
            RoundTimer = ZombieRoundTime;
            StateUntil = now + InfestationDelay;
            foreach (Player p in Players.Values)
            {
                p.Zombie = false;
                p.Team = 1;
                Respawn(p, now);
            }
            BroadcastRound("Infestation will start in 20 seconds");
        }
        BroadcastScore();
        SendPlayers();
    }

    private void StartPlay(float now)
    {
        if (Mode == GameMode.ZombieSurvival)
        {
            int count = Players.Count >= 8 ? 2 : 1;
            List<Player> list = Players.Values.ToList();
            for (int i = 0; i < count && list.Count > 0; i++)
            {
                int index = _rng.Next(list.Count);
                Player p = list[index];
                list.RemoveAt(index);
                p.Zombie = true;
                p.Team = 2;
                p.MaxHealth = 1000;
                p.WeaponSlot = 0;
                Respawn(p, now);
            }
        }

        State = RoundState.PlayRound;
        RoundTimer = Mode == GameMode.ZombieSurvival ? ZombieRoundTime : TdmRoundTime;
        BroadcastRound(Mode == GameMode.ZombieSurvival ? "Infestation started" : "Round started");
        SendPlayers();
    }

    private void EndRound(int winner, float now, string message, bool matchOver = false)
    {
        if (State == RoundState.EndRound) return;
        State = RoundState.EndRound;

        // TDM scores are kill counts, so the round winner does not add a point.
        // Zombie scores are round wins, so the winning team gets one.
        if (Mode == GameMode.ZombieSurvival)
        {
            if (winner == 1) ScoreBlue++;
            else if (winner == 2) ScoreRed++;
        }

        bool over = matchOver ||
                    (Mode == GameMode.ZombieSurvival && (ScoreBlue >= ZombieMaxScore || ScoreRed >= ZombieMaxScore));
        _matchOver = over;
        StateUntil = now + (over ? MatchEndDelay : RoundEndDelay);

        if (over)
        {
            if (Mode == GameMode.TeamDeathmatch)
                message = winner == 1 ? "Blue wins the match" : winner == 2 ? "Red wins the match" : "Match draw";
            else
                message = ScoreBlue >= ZombieMaxScore ? "Survivors win the match" : "Zombies win the match";
        }

        LastMessage = message;
        BroadcastRound(message);
        BroadcastScore();
        SendPlayers();
    }

    private void RotateMap(float now)
    {
        ScoreBlue = 0;
        ScoreRed = 0;
        _matchOver = false;
        BroadcastScore();

        MapData next = PickNextMap();
        if (!ReferenceEquals(next, Map))
        {
            Map = next;
            _world = new ServerCollisionWorld(Map);
            Console.WriteLine($"[room {Id}] map changed to {Map.Category}/{Map.Name}");
        }

        foreach (Player p in Players.Values) Respawn(p, now);

        State = RoundState.Waiting;
        _rotationUntil = now + MapChangeDelay;
        LastMessage = "Next map: " + Map.Name;
        BroadcastRound(LastMessage);
        BroadcastMapChange();
        SendPlayers();
    }

    private MapData PickNextMap()
    {
        if (_rotation.Count <= 1) return Map;
        int candidates = 0;
        foreach (MapData map in _rotation)
            if (!ReferenceEquals(map, Map)) candidates++;
        if (candidates == 0) return Map;

        int pick = _rng.Next(candidates);
        foreach (MapData map in _rotation)
        {
            if (ReferenceEquals(map, Map)) continue;
            if (pick-- == 0) return map;
        }
        return Map;
    }

    private void BroadcastMapChange()
    {
        foreach (Player p in Players.Values)
        {
            NetDataWriter w = new();
            w.Put(Protocol.SMapChange);
            w.Put(Map.Name);
            w.Put(Map.Category);
            w.Put(p.Position.X);
            w.Put(p.Position.Y);
            w.Put(p.Position.Z);
            w.Put(p.Yaw);
            p.Peer.Send(w, DeliveryMethod.ReliableOrdered);
        }
    }

    /// <summary>
    /// Weapon the server uses for this player's slot. The slot always keeps
    /// its class: a stale, unknown or wrong-class id falls back to the slot
    /// default instead of borrowing another class's numbers.
    /// </summary>
    public static WeaponInfo WeaponFor(Player p, int slot)
    {
        slot = Math.Clamp(slot, 0, 2);
        if (p.Zombie) slot = 0;
        int id = slot < p.WeaponIds.Length ? p.WeaponIds[slot] : 0;
        if (!Weapons.FitsSlot(id, slot, out WeaponInfo info))
        {
            if (!Weapons.FitsSlot(SlotDefaults[slot], slot, out info)) info = FallbackWeapon;
        }
        return info;
    }

    /// <summary>
    /// Slot a weapon id belongs to (0 knife, 1 pistol, 2 primary), or -1 when
    /// the id is not in the client table. Only (12) uses it to put the room
    /// weapon in its own slot instead of guessing.
    /// </summary>
    public static int WeaponSlotOf(int weaponId)
    {
        for (int slot = 0; slot < 3; slot++)
            if (Weapons.FitsSlot(weaponId, slot, out _)) return slot;
        return -1;
    }

    /// <summary>
    /// Rounds in the gun at spawn and in the spare pool. The client model is
    /// Ammo (loaded magazine) + MaxAmmo (spare pool): AK 30 + 90 = four
    /// magazines, Glock 20 + 100. Knives never spend ammo, so the slot keeps
    /// the -1 sentinel the reload code understands.
    /// </summary>
    private static void GiveLoadout(Player p, float now)
    {
        for (int slot = 0; slot < 3; slot++)
        {
            WeaponInfo weapon = WeaponFor(p, slot);
            bool usesAmmo = weapon.UsesAmmo;
            p.Mag[slot] = usesAmmo ? weapon.Mag : -1;
            p.Reserve[slot] = usesAmmo ? Math.Max(0, weapon.Reserve) : 0;
            p.ReloadEnd[slot] = 0f;
            p.NextFire[slot] = now;
        }
        p.NextSwitch = now;
    }

    private static void CancelReload(Player p)
    {
        for (int slot = 0; slot < p.ReloadEnd.Length; slot++) p.ReloadEnd[slot] = 0f;
    }

    public void Respawn(Player p, float now)
    {
        // Кадры, накопленные до смерти, не должны проигрываться после спавна.
        PlayerInputs.Find(p.Id)?.Clear();
        p.Alive = true;
        p.Velocity = Vector3.Zero;
        p.SpawnProtect = now + 2f;
        // A fresh spawn gives the client a full grace window to send input.
        // Without this, a player whose timer already expired is killed on the
        // next tick and loops respawn -> dead -> respawn.
        p.LastInputTime = now;
        p.Buttons = 0;
        p.Crouch = false;
        p.Grounded = false;
        p.MoveX = 0f;
        p.MoveZ = 0f;
        p.PosDriven = false;
        p.Motor = MoveState.Create(p.Position);
        p.MoveAcc = 0f;

        if (Mode == GameMode.ZombieSurvival && p.Zombie)
        {
            p.Team = 2;
            p.MaxHealth = 1000;
            p.Health = 1000;
            p.WeaponSlot = 0;
            p.WeaponIds[0] = KnifeId;
            p.WeaponSkinIds[0] = 0;
            p.WeaponId = KnifeId;
            p.WeaponSkinId = 0;
        }
        else
        {
            p.MaxHealth = 100;
            p.Health = 100;
            p.WeaponSlot = 2;
            if (p.WeaponIds[2] <= 0) p.WeaponIds[2] = RifleId;
            if (p.WeaponIds[1] <= 0) p.WeaponIds[1] = PistolId;
            if (p.WeaponIds[0] <= 0) p.WeaponIds[0] = KnifeId;
            p.WeaponId = p.WeaponIds[2];
            p.WeaponSkinId = p.WeaponSkinIds[2];

            // Only mode (12, В-08): the room owns one weapon and every player
            // spawns holding it, in the weapon's own slot. SelectWeapon refuses
            // every other id, so the loadout cannot grow past the room weapon.
            if (Mode == GameMode.Only && OnlyWeaponId != 0)
            {
                int onlySlot = WeaponSlotOf(OnlyWeaponId);
                if (onlySlot >= 0)
                {
                    p.WeaponIds[onlySlot] = OnlyWeaponId;
                    p.WeaponSkinIds[onlySlot] = 0;
                    p.WeaponSlot = onlySlot;
                    p.WeaponId = OnlyWeaponId;
                    p.WeaponSkinId = 0;
                }
            }
        }

        // A new life always starts with a fresh crosshair, exactly like the
        // client does when the gun is drawn.
        p.Accuracy = MathF.Min(MaxAccuracy, WeaponFor(p, SlotOf(p)).Accuracy * AccuracyScale);
        p.AccuracyFrom = p.Accuracy;

        // Full loadout comes after the slot ids above: the zombie override has
        // to be in place before magazines are computed for slot 0.
        GiveLoadout(p, now);

        SpawnPoint spawn = Map.GetSpawn(p.Team, _rng);
        Vector3 pos;
        float spawnYaw;
        if (!TryFindSpawn(p.Team, p.Cache, out pos, out spawnYaw, p))
        {
            pos = spawn.Position;
            spawnYaw = spawn.Euler.Y;
            Vector3 fallbackVelocity = Vector3.Zero;
            Collision.Resolve(Map, ref pos, ref fallbackVelocity, p.Cache);
            if (Map.TryGroundHeight(pos, 0.4f, 8f, out float fallbackGround) && pos.Y - fallbackGround < 8f)
                pos.Y = fallbackGround + 0.02f;
            if (Verbose)
                Console.WriteLine($"[spawn] fallback {p.Name}#{p.Id} at ({pos.X:F1},{pos.Y:F1},{pos.Z:F1})");
        }
        p.Position = pos;
        p.Motor = MoveState.Create(pos);
        p.MoveAcc = 0f;
        p.Yaw = spawnYaw;
        p.Pitch = 0f;
        p.LastPosTime = now;
        p.LastStuckPos = pos;
        p.LastStuckCheck = now;
        p.StuckChecks = 0;
        ResetReconciliation(p);

        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.ERespawn);
        w.Put((ushort)p.Id);
        w.Put((byte)p.Team);
        w.Put((byte)(p.Zombie ? 1 : 0));
        w.Put((ushort)Math.Clamp(p.Health, 0, 65535));
        w.Put((ushort)Math.Clamp(p.MaxHealth, 0, 65535));
        w.Put((byte)Math.Clamp(p.WeaponSlot, 0, 2));
        w.Put(p.Position.X);
        w.Put(p.Position.Y);
        w.Put(p.Position.Z);
        w.Put(p.Yaw);
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
        BroadcastWeapon(p);
    }

    private bool TryFindSpawn(int team, List<int> cache, out Vector3 position, out float yaw, Player? self = null)
    {
        position = Vector3.Zero;
        yaw = 0f;
        int[] order = Map.SpawnOrder(team);
        if (order.Length == 0) return false;

        // The server owns spawn choice. Pass 0 uses only the player's own team
        // spawns (or shared ones) and prefers a spot that is not right next to
        // a living enemy; pass 1 falls back to any authored spawn on the map.
        // A player is therefore never left dead or spawned inside geometry.
        Vector3 bestPos = Vector3.Zero;
        float bestYaw = 0f;
        float bestEnemyDist = -1f;
        bool hasBest = false;

        for (int pass = 0; pass < 2; pass++)
        {
            hasBest = false;
            bestEnemyDist = -1f;
            for (int attempt = 0; attempt < 160; attempt++)
            {
                int index = order[attempt % order.Length];
                SpawnPoint spawn = Map.GetSpawnByIndex(index, _rng);
                if (pass == 0 && spawn.Team != 0 && spawn.Team != team) continue;
                Vector3 raw = spawn.Position;

                Vector3 probe = raw;
                Vector3 zero = Vector3.Zero;
                Collision.Resolve(Map, ref probe, ref zero, cache);
                if ((probe - raw).LengthSquared() > 1.0f) continue;

                // The authored spawn height is usually 1-1.5 m above the floor
                // (capsule centre). Never search far below it: that is how bots
                // ended up on top of roofs and inside ceilings.
                if (!Map.TryGroundHeight(probe, 0.45f, 3.0f, out float ground)) continue;
                float drop = probe.Y - ground;
                if (drop < -0.12f || drop > 2.5f) continue;

                probe.Y = ground + 0.02f;
                if (!Collision.TryFit(Map, ref probe, cache, 0.30f)) continue;
                if (!Collision.CheckGround(Map, probe)) continue;

                Vector3 head = probe + new Vector3(0f, 0.12f, 0f);
                if (Map.Bvh.Raycast(head, Vector3.UnitY, 2.1f, out _, out _)) continue;

                float enemyDist = self != null ? NearestEnemyDistance(self, probe) : float.MaxValue;
                if (enemyDist >= SpawnMinEnemyDistance)
                {
                    position = probe;
                    yaw = spawn.Euler.Y;
                    return true;
                }
                if (enemyDist > bestEnemyDist)
                {
                    bestEnemyDist = enemyDist;
                    bestPos = probe;
                    bestYaw = spawn.Euler.Y;
                    hasBest = true;
                }
            }

            if (hasBest)
            {
                position = bestPos;
                yaw = bestYaw;
                return true;
            }
        }

        // Last resort: a valid authored spawn with the floor resolved below it.
        foreach (int index in order)
        {
            SpawnPoint spawn = Map.GetSpawnByIndex(index, _rng);
            Vector3 probe = spawn.Position;
            if (!Map.TryGroundHeight(probe, 0.5f, 4f, out float ground)) continue;
            if (probe.Y - ground < -0.2f || probe.Y - ground > 3.5f) continue;
            probe.Y = ground + 0.02f;
            Vector3 zero = Vector3.Zero;
            Collision.Resolve(Map, ref probe, ref zero, cache);
            if (!Collision.TryFit(Map, ref probe, cache, 0.6f)) continue;
            if (!Collision.CheckGround(Map, probe)) continue;
            position = probe;
            yaw = spawn.Euler.Y;
            return true;
        }
        return false;
    }

    /// <summary>Simulates at most <see cref="MaxStepsPerTick"/> whole 20 ms
    /// client steps from the accumulated client time.</summary>
    private int SimulateSteps(Player p, float now, int steps)
    {
        while (p.MoveAcc >= MoveConfig.FixedStep && steps < MaxStepsPerTick)
        {
            ApplyMovement(p, now, MoveConfig.FixedStep);
            p.MoveAcc -= MoveConfig.FixedStep;
            p.SimTime += MoveConfig.FixedStep;
            p.PendingJump = false;
            steps++;
        }
        return steps;
    }

    /// <summary>New life / teleport: forget the old client timeline and make
    /// the next correction measure movement from the new position.</summary>
    private static void ResetReconciliation(Player p)
    {
        p.AckSeq = 0;
        p.ClientTime = 0;
        p.SimTime = 0;
        p.PendingAcks.Clear();
        p.PendingJump = false;
        p.CorrectionSent = true;
        p.LastCorrectionPos = p.Position;
        p.LastCorrectionYaw = p.Yaw;
    }

    private static float AngleDelta(float from, float to)
    {
        float delta = (to - from) % 360f;
        if (delta > 180f) delta -= 360f;
        if (delta < -180f) delta += 360f;
        return delta;
    }

    private void ApplyMovement(Player p, float now, float dt)
    {
        MoveInput input = new()
        {
            MoveX = p.MoveX,
            MoveZ = p.MoveZ,
            Buttons = MoveButtonsOf((byte)(p.PendingJump ? (p.Buttons | Protocol.BtnJump) : p.Buttons)),
            Yaw = p.Yaw,
            Pitch = p.Pitch,
            Dt = dt,
        };

        // The client runs this exact motor in FixedUpdate (shared/MoveSim.cs).
        // Zombies use PlayerSpeed 0.2 and carry no weapon mass (NetClient.cs:1032).
        MoveConfig cfg = MoveConfig.CreateDefault();
        if (p.Zombie) cfg.PlayerSpeed = 0.2f;
        float mass = p.Zombie ? 0f : WeaponFor(p, SlotOf(p)).Mass;

        p.Motor.Position = p.Position;
        MoveSim.Step(ref p.Motor, in input, in cfg, mass, IsClimbVolume(p.Position), _world);
        p.Position = p.Motor.Position;
        p.Grounded = p.Motor.Grounded;

        // Throttle is in Delta units (60 Hz), so multiplying by FPS gives the
        // speed the client shows. Snapshots and the anti-cheat ceiling use it.
        p.Velocity = (p.Motor.Throttle + new Vector3(0f, p.Motor.FallSpeed, 0f)) * MoveConfig.Fps;

        // The motor's own terminal speed is ~7.1 m/s (zombie). Anything above
        // that can only come from a forged wish vector, so it is clamped here
        // instead of being trusted downstream.
        const float MaxHorizontal = 9f;
        float horizontal = MathF.Sqrt(p.Velocity.X * p.Velocity.X + p.Velocity.Z * p.Velocity.Z);
        if (horizontal > MaxHorizontal)
        {
            float scale = MaxHorizontal / horizontal;
            p.Velocity.X *= scale;
            p.Velocity.Z *= scale;
            p.Motor.Throttle.X *= scale;
            p.Motor.Throttle.Z *= scale;
        }

        // The body safety checks live in Guard and run once per tick even when
        // the client sends no frames: a frozen app must still fall, die and
        // respawn on server time.
    }

    /// <summary>
    /// Per-tick body guard: depenetration, NaN recovery, the void, the stuck
    /// counter and map triggers. Runs even when no input frame was simulated,
    /// so a client that stops sending cannot park a body inside geometry or
    /// float over the void.
    /// </summary>
    private bool Guard(Player p, float now)
    {
        MoveConfig cfg = MoveConfig.CreateDefault();

        // A bad spawn or a hole in the map can leave the capsule inside geometry,
        // and a controller cannot walk out of a wall on its own. Only a real
        // penetration past the contact tolerance is touched, and the push is
        // capped at 5 cm per tick so the fix is a slide, not a second teleport.
        Vector3 fixedPos = p.Position;
        Vector3 fixedVelocity = Vector3.Zero;
        Collision.Resolve(Map, ref fixedPos, ref fixedVelocity, p.Cache, cfg.Radius, cfg.Height,
            0.05f, cfg.SlopeLimit);
        float push = (fixedPos - p.Position).Length();
        if (push > 0.005f)
        {
            p.Position = fixedPos;
            p.Motor.Position = fixedPos;
            if (Verbose && now - p.LastPosLog > 0.5f)
            {
                p.LastPosLog = now;
                Console.WriteLine($"[pos] depenetrate {p.Name}#{p.Id} push={push:F3} -> ({fixedPos.X:F2},{fixedPos.Y:F2},{fixedPos.Z:F2})");
            }
        }

        if (!float.IsFinite(p.Position.X) || !float.IsFinite(p.Position.Y) || !float.IsFinite(p.Position.Z) ||
            !float.IsFinite(p.Velocity.X) || !float.IsFinite(p.Velocity.Y) || !float.IsFinite(p.Velocity.Z))
        {
            Vector3 safe;
            float safeYaw;
            if (TryFindSpawn(p.Team, p.Cache, out safe, out safeYaw, p)) p.Position = safe;
            else p.Position = new Vector3(0f, Map.Max.Y, 0f);
            p.Motor = MoveState.Create(p.Position);
            p.Velocity = Vector3.Zero;
            p.Grounded = false;
            if (Verbose) Console.WriteLine($"[pos] nan reset {p.Name}#{p.Id}");
        }

        if (p.Position.Y < Map.Min.Y - 60f || p.Position.Y > Map.Max.Y + 200f)
        {
            p.Health = 0;
            Kill(p, null, false, 0, 0, 0, 0, p.Position, now);
            return true;
        }

        if (now >= p.LastStuckCheck + 1f)
        {
            bool wantsMove = p.MoveX * p.MoveX + p.MoveZ * p.MoveZ > 0.04f;
            float moved = (p.Position - p.LastStuckPos).Length();
            if (wantsMove && moved < 0.3f) p.StuckChecks++;
            else p.StuckChecks = 0;
            p.LastStuckPos = p.Position;
            p.LastStuckCheck = now;
            if (p.StuckChecks >= 3)
            {
                p.StuckChecks = 0;
                // Pressing against a wall, railing or prop is normal movement,
                // not a death sentence. Only a capsule that is actually embedded
                // in geometry needs help: push it to the nearest free spot.
                Vector3 probe = p.Position;
                Vector3 probeVelocity = Vector3.Zero;
                Collision.Resolve(Map, ref probe, ref probeVelocity, p.Cache, cfg.Radius, cfg.Height);
                if ((probe - p.Position).LengthSquared() > 0.0025f)
                {
                    p.Position = probe;
                    p.Motor = MoveState.Create(probe);
                    p.Velocity = probeVelocity;
                    p.Grounded = false;
                    if (Verbose)
                        Console.WriteLine($"[pos] unstuck move {p.Name}#{p.Id} -> ({probe.X:F2},{probe.Y:F2},{probe.Z:F2})");
                }
            }
        }

        if (now >= p.NextTeleportAt) TryTriggerTeleport(p, now);
        return !p.Alive;
    }

    /// <summary>The wire bits (Protocol) mapped to the shared motor's buttons.</summary>
    private static MoveButtons MoveButtonsOf(byte buttons)
    {
        MoveButtons result = MoveButtons.None;
        if ((buttons & Protocol.BtnJump) != 0) result |= MoveButtons.Jump;
        if ((buttons & Protocol.BtnFire) != 0) result |= MoveButtons.Fire;
        if ((buttons & Protocol.BtnReload) != 0) result |= MoveButtons.Reload;
        return result;
    }
    private bool IsClimbVolume(Vector3 position)
    {
        foreach (ClimbVolume volume in Map.Climbs)
        {
            if (volume.Box.Contains(position, 0.15f)) return true;
        }
        return false;
    }

    /// <summary>Server-driven players (bots) walk into triggers, not teleport packets.</summary>
    private void TryTriggerTeleport(Player p, float now)
    {
        foreach (TeleportTrigger trigger in Map.Teleports)
        {
            // A destination inside its own volume would bounce forever.
            if (trigger.Box.Contains(trigger.To, 0.8f)) continue;
            if (!trigger.Box.Contains(p.Position, 0.35f)) continue;
            ApplyTeleport(p, trigger, now);
            return;
        }
    }

    /// <summary>Accepts a client teleport only from the matching trigger volume.</summary>
    private bool TryAcceptTeleport(Player p, Vector3 target, float now)
    {
        foreach (TeleportTrigger trigger in Map.Teleports)
        {
            if (trigger.Box.Contains(trigger.To, 0.8f)) continue;
            if (!trigger.Box.Contains(p.Position, 0.6f)) continue;
            float dx = target.X - trigger.To.X;
            float dz = target.Z - trigger.To.Z;
            if (dx * dx + dz * dz > 9f) continue;
            if (MathF.Abs(target.Y - trigger.To.Y) > 3f) continue;
            ApplyTeleport(p, trigger, now);
            return true;
        }
        return false;
    }

    private void ApplyTeleport(Player p, TeleportTrigger trigger, float now)
    {
        // Кадры, накопленные до телепорта, относятся к старой точке.
        PlayerInputs.Find(p.Id)?.Clear();
        p.Position = trigger.To;
        p.Velocity = Vector3.Zero;
        p.Grounded = false;
        p.Motor = MoveState.Create(trigger.To);
        p.MoveAcc = 0f;
        if (MathF.Abs(trigger.Yaw) > 0.01f) p.Yaw = trigger.Yaw;
        p.LastPosTime = now;
        p.NextTeleportAt = now + 1.5f;
        p.PosDriven = false;
        // Old client time belonged to the old spot: drop the queue and start
        // measuring corrections from the trigger exit.
        ResetReconciliation(p);
        SendCorrection(p);
        if (Verbose)
            Console.WriteLine($"[pos] teleport {p.Name}#{p.Id} trigger=\"{trigger.Name}\" to=({trigger.To.X:F2},{trigger.To.Y:F2},{trigger.To.Z:F2})");
    }

    // ---------------------------------------------------------------- shooting

    /// <summary>
    /// Crosshair offset in viewport units, exactly the pair UICrosshair.Fire
    /// hands to PlayerCamera.ViewportPointToRay. Horizontal spread is half the
    /// vertical one (Accuracy/1600 vs Accuracy/960).
    /// </summary>
    public static Vector2 CrosshairSpread(float accuracy)
    {
        float half = MathF.Max(0f, accuracy);
        return new Vector2(half / 1600f, half / 960f);
    }

    /// <summary>
    /// Largest angle a resting shot of this weapon can leave the crosshair
    /// centre by, in degrees. This is the cone the player actually sees
    /// (UICrosshair offsets 1600x960 over a 60 degree 16:9 camera), so it is
    /// also the cone bots must obey and the bound a shot is validated against.
    /// </summary>
    public static float MaxSpreadDegrees(WeaponInfo weapon)
    {
        Vector2 spread = CrosshairSpread(RestAccuracy(weapon));
        float horizontal = MathF.Atan(spread.X * HorizontalPerViewport) * (180f / MathF.PI);
        float vertical = MathF.Atan(spread.Y * VerticalPerViewport) * (180f / MathF.PI);
        return MathF.Max(horizontal, vertical);
    }

    /// <summary>One random pellet offset applied to yaw/pitch, in degrees.</summary>
    private (float Yaw, float Pitch) RollSpread(float accuracy)
    {
        Vector2 spread = CrosshairSpread(accuracy);
        // Utils.RandomAccuracy: uniform inside [-x, x] and [-y, y].
        float x = ((float)_rng.NextDouble() * 2f - 1f) * spread.X;
        float y = ((float)_rng.NextDouble() * 2f - 1f) * spread.Y;
        float yaw = MathF.Atan(x * HorizontalPerViewport) * (180f / MathF.PI);
        float pitch = MathF.Atan(y * VerticalPerViewport) * (180f / MathF.PI);
        return (yaw, pitch);
    }

    /// <summary>
    /// Client crosshair growth: Accuracy += FireAccuracy * 1.5 per shot,
    /// capped at the scene value 90 (UICrosshair.Fire + MaxAccuracy). Called
    /// once per pellet, because the client calls UICrosshair.Fire per pellet.
    /// </summary>
    public static void GrowAccuracy(Player p, WeaponInfo weapon)
    {
        if (weapon.FireAccuracy == 0f) return;
        p.Accuracy = MathF.Min(MaxAccuracy, p.Accuracy + weapon.FireAccuracy * AccuracyScale);
        // The decay tween is re-created from the value at the last shot.
        p.AccuracyFrom = p.Accuracy;
    }

    /// <summary>
    /// Client crosshair decay: the DOTween in UICrosshair.Start pulls Accuracy
    /// to 5 over Duration = 1 s. Approximated as a linear slide over a second;
    /// it never goes below 5, matching the client tween end value.
    /// </summary>
    public static void DecayAccuracy(Player p, float dt, WeaponInfo weapon)
    {
        if (dt <= 0f) return;
        float rest = RestAccuracy(weapon);
        if (p.Accuracy <= rest)
        {
            p.Accuracy = rest;
            return;
        }
        // Linear, not exponential: the client tween slides from the value at
        // the last shot down to the drawn weapon's own resting value.
        float step = (p.AccuracyFrom - rest) * (dt / AccuracyDecaySeconds);
        p.Accuracy = MathF.Max(rest, p.Accuracy - step);
    }

    /// <summary>
    /// Where the crosshair comes to rest for this weapon. The client's
    /// UICrosshair.Start tweens to a fixed 5, but SetAccuracy (called when the
    /// gun is drawn) retargets that tween to Accuracy * 1.5, so a resting AWP
    /// sits at 60 and a resting AK at 5. Using one flat floor for every weapon
    /// made the server fire far tighter than the crosshair the player sees.
    /// </summary>
    public static float RestAccuracy(WeaponInfo weapon)
    {
        return MathF.Max(AccuracyFloor, weapon.Accuracy * AccuracyScale);
    }

    /// <summary>
    /// Damage zone from the hit point, mirroring PlayerSkinMember. The server
    /// has one capsule (6 spheres on the axis, see Collision.RayPlayers), so
    /// heights are used: top 0.35 m of a 1.8 m body is the face, below 0.55 m
    /// the legs, everything in between the body. Hands cannot be separated
    /// cheaply — every upper-body contact point sits on the capsule surface,
    /// at the same horizontal distance from the centre — so hands are folded
    /// into the body and use BodyDamage instead of HandDamage.
    /// </summary>
    public const int ZoneFace = 0;
    public const int ZoneBody = 1;
    public const int ZoneLeg = 2;

    public static int ZoneOf(Vector3 hitPoint, Vector3 feet)
    {
        float above = hitPoint.Y - feet.Y;
        if (above >= Collision.Height - 0.35f) return ZoneFace;
        if (above < 0.55f) return ZoneLeg;
        return ZoneBody;
    }

    public static int ZoneDamage(WeaponInfo weapon, int zone)
    {
        int damage = zone switch
        {
            ZoneFace => weapon.DamageFace,
            ZoneLeg => weapon.DamageLeg,
            _ => weapon.DamageBody
        };
        // The client rolls the table value with Random.Range(-5,5)/(-4,4)/(-3,3);
        // the server keeps the table value itself so damage stays deterministic.
        return Math.Max(1, damage);
    }

    private void TryFire(Player p, float now)
    {
        // Strict order: nothing below may spend ammo or broadcast a shot
        // before every gate has passed. No ammo, no EShot.
        if (!p.Alive) return;

        int slot = SlotOf(p);
        WeaponInfo weapon = WeaponFor(p, slot);

        // (b) mid-reload: the trigger does nothing at all.
        if (p.ReloadEnd[slot] > 0f) return;

        // (c/d) empty magazine: start a reload instead of firing, and never
        // send a shot event for it.
        if (weapon.UsesAmmo && p.Mag[slot] <= 0)
        {
            StartReload(p, now);
            return;
        }

        // (e) the previous shot's cooldown has not expired.
        if (now < p.NextFire[slot]) return;

        // (f) spend the round, only for weapons that use ammo left after (c).
        if (weapon.UsesAmmo) p.Mag[slot]--;

        // (g) from here on the shot is committed.
        p.NextFire[slot] = now + weapon.Interval;

        Vector3 eye = p.Position + new Vector3(0f, Collision.EyeHeight, 0f);

        // The client draws other players a render delay plus one network
        // trip behind this tick, so the body under the crosshair is the body
        // from that moment, not the live one. Rewinding the targets to it is
        // what makes a shot at a running enemy connect.
        float shotTime = now - RewindSeconds(p);

        List<(int Id, Vector3 Feet, float Radius, float Height)> candidates = new();
        foreach (Player other in Players.Values)
        {
            if (other.Id == p.Id || !other.Alive) continue;
            if (IsFriendly(p, other)) continue;
            candidates.Add((other.Id, other.History.At(shotTime, other.Position), Collision.Radius, Collision.Height));
        }

        // FireBullets > 1 are the shotguns: every pellet is its own ray, its
        // own crosshair growth and its own damage, exactly like
        // PlayerWeapons.FireData looping UICrosshair.Fire + Physics.Raycast.
        int pellets = Math.Max(1, weapon.Bullets);
        Vector3 firstDir = Collision.DirectionFromAngles(p.Yaw, p.Pitch);
        Vector3 end = eye + firstDir * weapon.Distance;
        int lastHitId = 0;
        bool anyHit = false;
        bool anyHead = false;

        for (int pellet = 0; pellet < pellets; pellet++)
        {
            (float yawOffset, float pitchOffset) = RollSpread(p.Accuracy);
            Vector3 dir = Collision.DirectionFromAngles(p.Yaw + yawOffset, p.Pitch + pitchOffset);
            if (pellet == 0) firstDir = dir;

            float maxDist = weapon.Distance;
            if (Map.Bvh.Raycast(eye, dir, maxDist, out float worldDist, out _)) maxDist = worldDist;

            bool playerHit = Collision.RayPlayers(eye, dir, maxDist, candidates,
                out int hitId, out _, out Vector3 hitPoint);
            Vector3 pelletEnd = playerHit ? hitPoint : eye + dir * maxDist;
            if (pellet == 0) end = pelletEnd;

            if (playerHit && Players.TryGetValue(hitId, out Player? target))
            {
                // Zone comes from the rewound feet: the body that was hit is
                // the one on the shooter's screen, not where it is now.
                Vector3 targetFeet = target.History.At(shotTime, target.Position);
                int zone = ZoneOf(hitPoint, targetFeet);
                int damage = ZoneDamage(weapon, zone);
                Damage(target, p, damage, zone == ZoneFace, hitPoint, now);
                anyHit = true;
                anyHead |= zone == ZoneFace;
                lastHitId = hitId;
                if (pellets == 1) end = pelletEnd;
            }

            // Spread grows after the pellet leaves, and only when the weapon
            // has FireAccuracy (knives keep the crosshair still).
            GrowAccuracy(p, weapon);
        }

        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.EShot);
        w.Put((ushort)p.Id);
        w.Put((byte)slot);
        w.Put(eye.X); w.Put(eye.Y); w.Put(eye.Z);
        w.Put(firstDir.X); w.Put(firstDir.Y); w.Put(firstDir.Z);
        w.Put(end.X); w.Put(end.Y); w.Put(end.Z);
        w.Put((ushort)(anyHit ? lastHitId : 0));
        w.Put((byte)(anyHit ? 1 : 0));
        w.Put((byte)(anyHead ? 1 : 0));
        w.Put((ushort)Math.Clamp(p.WeaponId, 0, 65535));
        w.Put((ushort)Math.Clamp(p.WeaponSkinId, 0, 65535));
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// How far back a shot is resolved for this player: the client's render
    /// delay for remote bodies plus one network trip (the fire button travels
    /// up, the target's position travelled down). Bots read the live state,
    /// so they rewind nothing.
    /// </summary>
    public float RewindFor(Player p) => RewindSeconds(p);

    private float RewindSeconds(Player p)
    {
        if (p.RewindOverrideSeconds >= 0f) return Math.Clamp(p.RewindOverrideSeconds, 0f, MaxRewind);
        if (p.IsBot || p.Peer == null) return 0f;
        int ping = p.Peer.Ping;
        float trip = ping > 0 ? ping / 1000f : 0f;
        return Math.Clamp(trip + ClientRenderDelay, 0f, MaxRewind);
    }

    private bool IsFriendly(Player a, Player b)
    {
        if (Mode == GameMode.TeamDeathmatch) return a.Team == b.Team;
        return a.Zombie == b.Zombie;
    }

    /// <summary>Squared-free distance to the closest living enemy, for spawn choice.</summary>
    private float NearestEnemyDistance(Player self, Vector3 point)
    {
        float best = float.MaxValue;
        foreach (Player other in Players.Values)
        {
            if (other.Id == self.Id || !other.Alive) continue;
            if (IsFriendly(self, other)) continue;
            float dist = (other.Position - point).Length();
            if (dist < best) best = dist;
        }
        return best;
    }

    private void Damage(Player target, Player? attacker, int amount, bool headshot, Vector3 point, float now)
    {
        if (!target.Alive) return;
        if (target.SpawnProtect > now) return;

        target.Health -= amount;

        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.EDamage);
        w.Put((ushort)target.Id);
        w.Put((ushort)(attacker != null ? attacker.Id : 0));
        w.Put((ushort)Math.Max(0, amount));
        w.Put((ushort)Math.Max(0, target.Health));
        w.Put(point.X); w.Put(point.Y); w.Put(point.Z);
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);

        if (target.Health <= 0)
            Kill(target, attacker, headshot, attacker != null ? attacker.WeaponSlot : 0,
                attacker != null ? attacker.WeaponId : 0, attacker != null ? attacker.WeaponSkinId : 0, amount, point, now);
    }

    private void Kill(Player victim, Player? killer, bool headshot, int weaponSlot, int weaponId, int weaponSkinId, int damage, Vector3 point, float now)
    {
        if (!victim.Alive) return;
        victim.Alive = false;
        victim.Health = 0;
        victim.Deaths++;
        victim.RespawnAt = now + RespawnDelay;
        victim.Buttons = 0;
        CancelReload(victim);

        if (killer != null && killer.Id != victim.Id)
        {
            killer.Kills++;
            if (headshot) killer.Headshots++;
            (long money, long xp) = KillReward(killer.Zombie, headshot);
            killer.PendingMoney += money;
            killer.PendingXp += xp;
            if (Mode == GameMode.TeamDeathmatch)
            {
                if (killer.Team == 1) ScoreBlue++;
                else if (killer.Team == 2) ScoreRed++;
                BroadcastScore();
            }
        }

        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.EDeath);
        w.Put((ushort)victim.Id);
        w.Put(victim.Name ?? "");
        w.Put((byte)victim.Team);
        w.Put((ushort)(killer != null ? killer.Id : 0));
        w.Put(killer != null ? (killer.Name ?? "") : "");
        w.Put((byte)(killer != null ? killer.Team : 0));
        w.Put((byte)weaponSlot);
        w.Put((byte)(headshot ? 1 : 0));
        w.Put((ushort)Math.Clamp(weaponId, 0, 65535));
        w.Put((ushort)Math.Clamp(weaponSkinId, 0, 65535));
        w.Put((ushort)Math.Clamp(damage, 0, 65535));
        w.Put(point.X); w.Put(point.Y); w.Put(point.Z);
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);

        if (Mode == GameMode.ZombieSurvival && victim.Team == 1)
        {
            victim.Zombie = true;
            victim.Team = 2;
            if (HumansAlive() == 0) EndRound(2, now, "Zombies win");
        }
        else if (Mode == GameMode.TeamDeathmatch)
        {
            if (ScoreBlue >= TdmMaxScore) EndRound(1, now, "Blue win", true);
            else if (ScoreRed >= TdmMaxScore) EndRound(2, now, "Red win", true);
        }
        SendPlayers();
    }

    private (long money, long xp) KillReward(bool killerZombie, bool headshot)
    {
        if (Mode == GameMode.TeamDeathmatch)
            return headshot ? (7, 10) : (3, 5);

        // Zombie survival, same values the client used locally:
        // human -> zombie 5 XP / 4 money, headshot 10 / 5;
        // zombie -> human 10 XP / 8 money, headshot 15 / 10.
        if (killerZombie)
            return headshot ? (10, 15) : (8, 10);
        return headshot ? (5, 10) : (4, 5);
    }

    private int HumansAlive()
    {
        int count = 0;
        foreach (Player p in Players.Values)
            if (p.Team == 1 && p.Alive) count++;
        return count;
    }

    /// <summary>Slot and class the server actually uses for this player.</summary>
    private static int SlotOf(Player p)
    {
        if (p.Zombie) return 0;
        return Math.Clamp(p.WeaponSlot, 0, 2);
    }

    private static bool CanReload(Player p, int slot)
    {
        WeaponInfo weapon = WeaponFor(p, slot);
        if (!weapon.UsesAmmo) return false;
        if (p.Mag[slot] >= weapon.Mag) return false;
        return p.Reserve[slot] > 0;
    }

    /// <summary>
    /// Starts a reload for the held slot. Idempotent: pressing the reload
    /// button (or firing with an empty magazine) while a reload is already
    /// running does not restart or shorten the timer. The timer is the
    /// client's per-weapon ReloadTime, so a Glock (1.0 s) is not held to the
    /// old 1.6 s pistol archetype.
    /// </summary>
    private void StartReload(Player p, float now)
    {
        if (!p.Alive) return;
        int slot = SlotOf(p);
        if (p.ReloadEnd[slot] > 0f) return;
        if (!CanReload(p, slot)) return;
        WeaponInfo weapon = WeaponFor(p, slot);
        p.ReloadEnd[slot] = now + MathF.Max(0.05f, weapon.ReloadTime);
        p.Buttons = 0;
    }

    private void FinishReload(Player p, int slot)
    {
        p.ReloadEnd[slot] = 0f;
        p.ReloadDoneTick = TickCount;
        WeaponInfo weapon = WeaponFor(p, slot);
        if (!weapon.UsesAmmo) return;
        int need = weapon.Mag - p.Mag[slot];
        if (need <= 0) return;
        int take = Math.Min(need, p.Reserve[slot]);
        if (take <= 0) return;
        p.Mag[slot] += take;
        p.Reserve[slot] -= take;
    }

    public void SetInput(Player p, uint seq, float moveX, float moveZ, float yaw, float pitch, byte buttons, float now)
    {
        if (!p.Alive) return;
        if (seq != 0 && seq <= p.LastInputSeq) return;
        p.LastInputSeq = seq;
        p.LastInputTime = now;
        p.MoveX = Math.Clamp(moveX, -1f, 1f);
        p.MoveZ = Math.Clamp(moveZ, -1f, 1f);
        if (float.IsFinite(yaw)) p.Yaw = yaw % 360f;
        if (float.IsFinite(pitch)) p.Pitch = Math.Clamp(pitch, -89f, 89f);
        p.Buttons = buttons;
        // Reserved bit: 5.0.5 has no crouch, see the input drain above.
        p.Crouch = false;
    }

    public void SetPosition(Player p, float x, float y, float z, float yaw, float pitch, float now)
    {
        if (!p.Alive) return;
        // v7: CPos is legacy. A session with an input queue is simulated from
        // CInput only, so a late CPos can never become the source of truth.
        if (PlayerInputs.Find(p.Id) != null) return;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return;

        Vector3 pos = new(x, y, z);
        if (pos.Y < Map.Min.Y - 60f || pos.Y > Map.Max.Y + 200f) return;

        // The client teleports locally when it crosses a TriggerTeleport. The
        // old code saw a 14 m jump, rejected it and corrected the player back,
        // which produced hundreds of rejects in a row. Accept it only when the
        // previous position is inside the matching trigger volume.
        if (now >= p.NextTeleportAt && TryAcceptTeleport(p, pos, now)) return;

        float dt = Math.Clamp(now - p.LastPosTime, 0.001f, 0.5f);

        float speed = p.Zombie ? 6.2f : 5.6f;
        float maxHorizontal = speed * 1.4f * dt + 0.4f;
        Vector3 delta = pos - p.Position;
        float horizontal = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
        float up = delta.Y;

        bool reject = false;
        if (horizontal > maxHorizontal) reject = true;
        else if (up > 9.5f * dt + 0.6f) reject = true;
        else if (-up > 58f * dt + 0.8f) reject = true;
        else if (!Collision.TryFit(Map, ref pos, p.Cache, 0.45f)) reject = true;

        if (reject)
        {
            p.Rejects++;
            if (now - p.LastCorrectAt > 0.2f)
            {
                p.LastCorrectAt = now;
                SendCorrection(p);
            }
            if (Verbose && now - p.LastPosLog > 0.2f)
            {
                p.LastPosLog = now;
                Console.WriteLine($"[pos] reject {p.Name}#{p.Id} server=({p.Position.X:F2},{p.Position.Y:F2},{p.Position.Z:F2}) client=({x:F2},{y:F2},{z:F2}) h={horizontal:F2} v={up:F2} dt={dt:F3} rejects={p.Rejects}");
            }
            return;
        }

        Vector3 old = p.Position;
        p.Position = pos;
        p.Velocity = delta / dt;
        p.Grounded = Collision.CheckGround(Map, pos);
        p.PosDriven = true;
        p.LastPosTime = now;
        if (float.IsFinite(yaw)) p.Yaw = yaw % 360f;
        if (float.IsFinite(pitch)) p.Pitch = Math.Clamp(pitch, -89f, 89f);

        float moved = (pos - old).Length();
        if (Verbose && now - p.LastPosLog > 0.2f && moved > 0.15f)
        {
            p.LastPosLog = now;
            Console.WriteLine($"[pos] move {p.Name}#{p.Id} server=({old.X:F2},{old.Y:F2},{old.Z:F2}) client=({x:F2},{y:F2},{z:F2}) d={moved:F2} h={horizontal:F2} v={up:F2} dt={dt:F3} rejects={p.Rejects}");
        }
    }

    private void SendCorrection(Player p, DeliveryMethod delivery = DeliveryMethod.ReliableOrdered)
    {
        // A session with an input queue has an honest ack; the legacy
        // position-driven path keeps its last sequence number.
        uint ack = PlayerInputs.Find(p.Id) != null ? p.AckSeq : p.LastInputSeq;
        p.CorrectionNumber++;
        NetDataWriter w = new();
        w.Put(Protocol.SCorrect);
        w.Put(p.Position.X);
        w.Put(p.Position.Y);
        w.Put(p.Position.Z);
        w.Put(p.Yaw);
        w.Put(p.Pitch);
        w.Put(ack);
        // v7 trailer, appended so old clients ignore it: the correction can be
        // smoothed on Y, grounded stops a correction from lifting the body off
        // a ledge, and the number lets the client drop an older correction.
        w.Put((byte)(p.Grounded ? 1 : 0));
        w.Put(p.Velocity.Y);
        w.Put(p.CorrectionNumber);
        SendTo(p, w.CopyData(), delivery);
        p.CorrectionSent = true;
        p.LastCorrectionPos = p.Position;
        p.LastCorrectionYaw = p.Yaw;
        if (Verbose)
            Console.WriteLine($"[pos] correct {p.Name}#{p.Id} to=({p.Position.X:F2},{p.Position.Y:F2},{p.Position.Z:F2}) ack={ack} n={p.CorrectionNumber}");
    }

    /// <summary>Weapon select without stickers (bots, direct room calls).</summary>
    public void SelectWeapon(Player p, byte slot, int weaponId, int weaponSkinId, float now)
        => SelectWeapon(p, slot, weaponId, weaponSkinId, 0, ReadOnlySpan<byte>.Empty, now);

    public void SelectWeapon(Player p, byte slot, int weaponId, int weaponSkinId,
        int stickerCount, ReadOnlySpan<byte> stickerPairs, float now)
    {
        if (!p.Alive) return;

        // (0) the stickers travel in the same request as the weapon. A
        // malformed set refuses the whole packet: the held weapon, its ammo
        // and the previously chosen stickers stay exactly as they were.
        if (!StickersValid(stickerCount, stickerPairs)) return;

        // (1) slot validation: this is the only thing that decides damage,
        // ammo and the weapon table row.
        if (slot > 2) return;
        if (Mode == GameMode.ZombieSurvival && p.Zombie)
        {
            slot = 0;
            weaponId = KnifeId;
            weaponSkinId = 0;
        }

        // (1b) Only (12, В-08): the room owns exactly one weapon. A missing id
        // means "the room weapon"; any other id is refused whole and the held
        // weapon stays as it was. The id still has to fit the slot in (2), so
        // the AWP cannot be asked for in the pistol slot either.
        if (Mode == GameMode.Only && OnlyWeaponId != 0)
        {
            if (weaponId <= 0) weaponId = OnlyWeaponId;
            if (weaponId != OnlyWeaponId) return;
        }

        // (2) the weapon id must exist in the client table and belong to the
        // slot's class. Anything else — unknown id, rifle id in the pistol
        // slot, knife id in the primary slot — is refused whole: the held
        // weapon, its ammo and its timers stay exactly as they were.
        weaponSkinId = Math.Clamp(weaponSkinId, 0, 65535);
        if (weaponId <= 0) weaponId = SlotDefaults[slot];
        if (!Weapons.FitsSlot(weaponId, slot, out WeaponInfo picked)) return;

        // A skin id the client has no material for must never leave the
        // server. Skin 0 (Standard) always exists.
        if (weaponSkinId > 0 && !BotSkins.IsValid(weaponId, weaponSkinId)) weaponSkinId = 0;

        // Bot accounts have a real inventory. Humans stay unrestricted until
        // there is a shop and a client-side way to buy a weapon.
        if (p.IsBotAccount)
        {
            if (!_db.Owns(p.AccountId, "weapon:" + weaponId)) return;
            if (weaponSkinId > 0 &&
                !_db.Owns(p.AccountId, "weapon_skin:" + weaponId + ":" + weaponSkinId))
                weaponSkinId = 0;
        }

        // The stickers belong to the weapon that was accepted, so they are
        // stored only after every weapon check above has passed.
        StoreStickers(p, stickerCount, stickerPairs);

        if (p.WeaponSlot == slot)
        {
            // Same slot (bots re-send it every 30 s): refresh the model only,
            // never touch ammo or timers. A different id inside the same class
            // converts the slot's ammo instead of refilling it (see below).
            if (p.WeaponIds[slot] != weaponId) ConvertSlotAmmo(p, slot, picked);
            p.WeaponId = weaponId;
            p.WeaponSkinId = weaponSkinId;
            p.WeaponIds[slot] = weaponId;
            p.WeaponSkinIds[slot] = weaponSkinId;
            p.Accuracy = MathF.Min(MaxAccuracy, picked.Accuracy * AccuracyScale);
            BroadcastWeapon(p);
            return;
        }

        // (3) rate limit. 2 -> 1 -> 2 used to hand out a full magazine on
        // every tap; now a switch that comes too early is simply refused.
        if (now < p.NextSwitch) return;

        int oldSlot = Math.Clamp(p.WeaponSlot, 0, 2);
        // A holstered reload is cancelled, and nothing is refunded: the
        // magazine keeps what it had and the reserve stays untouched, so a
        // switch can never create ammo.
        p.ReloadEnd[oldSlot] = 0f;

        if (p.WeaponIds[slot] != weaponId) ConvertSlotAmmo(p, slot, picked);

        p.WeaponSlot = slot;
        p.WeaponId = weaponId;
        p.WeaponSkinId = weaponSkinId;
        p.WeaponIds[slot] = weaponId;
        p.WeaponSkinIds[slot] = weaponSkinId;
        p.NextSwitch = now + SwitchCooldown;
        // Drawing a gun resets the crosshair to its own base value, like
        // PlayerWeapons calling UICrosshair.SetAccuracy on every select.
        p.Accuracy = MathF.Min(MaxAccuracy, picked.Accuracy * AccuracyScale);
        BroadcastWeapon(p);
    }

    /// <summary>
    /// Ammo when a player swaps to another weapon of the same class in the
    /// same slot. It is never a free refill: the new gun gets the smaller of
    /// (what the slot already had, the new gun's full loadout). Choosing an AK
    /// after spawning with the UMP-45 therefore carries 25/90 over, not 30/90,
    /// and switching back and forth cannot grow the total.
    /// </summary>
    private static void ConvertSlotAmmo(Player p, int slot, WeaponInfo next)
    {
        if (!next.UsesAmmo)
        {
            p.Mag[slot] = -1;
            p.Reserve[slot] = 0;
            p.ReloadEnd[slot] = 0f;
            return;
        }
        int reserve = Math.Max(0, next.Reserve);
        int mag = p.Mag[slot] < 0 ? 0 : p.Mag[slot];
        p.Mag[slot] = Math.Min(mag, next.Mag);
        p.Reserve[slot] = Math.Min(Math.Max(0, p.Reserve[slot]), reserve);
        p.ReloadEnd[slot] = 0f;
    }

    private void BroadcastWeapon(Player p)
    {
        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.EWeapon);
        w.Put((ushort)p.Id);
        w.Put((byte)Math.Clamp(p.WeaponSlot, 0, 2));
        w.Put((ushort)Math.Clamp(p.WeaponId, 0, 65535));
        w.Put((ushort)Math.Clamp(p.WeaponSkinId, 0, 65535));
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// CTeam v8: the team plus the three character-skin slots in one packet,
    /// exactly like ControllerManager.SetTeam in 5.0.5. The skins are applied
    /// whatever the mode and whatever happens to the team, because the client
    /// re-sends its appearance with every SetTeam call.
    /// </summary>
    /// <summary>
    /// Validates and stores the three character-skin slots. 99 (the zombie
    /// look) and anything outside 0..8 is refused whole: a modified client
    /// must not paint itself with an id the atlas does not have.
    /// </summary>
    private static bool ApplySkin(Player p, int head, int body, int legs)
    {
        if (head < 0 || head > MaxPlayerSkin || body < 0 || body > MaxPlayerSkin ||
            legs < 0 || legs > MaxPlayerSkin)
            return false;
        if (p.Head == head && p.Body == body && p.Legs == legs) return false;
        p.Head = head;
        p.Body = body;
        p.Legs = legs;
        return true;
    }

    /// <summary>
    /// Validates the sticker pairs of CSelectWeapon. The client sends at most
    /// four (slot 1..4, sticker id 0..44) pairs; a count above four, a
    /// repeated slot or a sticker the catalogue does not have refuses the
    /// whole request. Ownership is checked by the shop in F7.
    /// </summary>
    private static bool StickersValid(int count, ReadOnlySpan<byte> pairs)
    {
        if (count < 0 || count > Protocol.MaxStickers) return false;
        if (pairs.Length < count * 2) return false;
        Span<byte> seen = stackalloc byte[Protocol.MaxStickers + 1];
        for (int i = 0; i < count; i++)
        {
            int slot = pairs[i * 2];
            int sticker = pairs[i * 2 + 1];
            if (slot < 1 || slot > Protocol.MaxStickers) return false;
            if (seen[slot] != 0) return false;
            seen[slot] = 1;
            if (!Stickers.TryGet(sticker, out _)) return false;
        }
        return true;
    }

    private static void StoreStickers(Player p, int count, ReadOnlySpan<byte> pairs)
    {
        p.StickerCount = count;
        for (int i = 0; i < count * 2; i++) p.StickerPairs[i] = pairs[i];
    }

    public void SetTeam(Player p, int team, int head, int body, int legs, float now)
    {
        bool skinsChanged = ApplySkin(p, head, body, legs);
        if (Mode != GameMode.TeamDeathmatch)
        {
            if (skinsChanged) SendPlayers();
            return;
        }
        if (team != 1 && team != 2)
        {
            if (skinsChanged) SendPlayers();
            return;
        }

        // Picking the team you already have used to force a respawn: that was
        // a free heal, full ammo and a teleport, spammable from the team menu.
        if (p.Team == team)
        {
            if (skinsChanged) SendPlayers();
            return;
        }
        if (now < p.NextTeamAt)
        {
            if (skinsChanged) SendPlayers();
            return;
        }

        int maxPerTeam = Math.Max(1, MaxPlayers / 2);
        int blue = TeamCount(1);
        int red = TeamCount(2);
        if (team == 1 && (blue >= maxPerTeam || blue > red)) return;
        if (team == 2 && (red >= maxPerTeam || red > blue)) return;

        // A team change never respawns, heals or moves a living player; a
        // dead one stays on the server timer and gets the new team's spawn
        // when the server raises him.
        p.Team = team;
        p.Zombie = false;
        p.NextTeamAt = now + TeamSwitchCooldown;
        SendPlayers();
    }

    private int TeamCount(int team)
    {
        int count = 0;
        foreach (Player p in Players.Values)
            if (p.Team == team) count++;
        return count;
    }

    public void SendChat(Player p, string text, float now)
    {
        if (now - p.LastChatAt < 0.7f) return;
        text = text.Trim();
        if (text.Length == 0) return;
        if (text.Length > 160) text = text[..160];
        p.LastChatAt = now;

        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.EChat);
        w.Put((ushort)p.Id);
        w.Put(p.Name ?? "");
        w.Put((byte)p.Team);
        w.Put(text);
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
    }

    private void BroadcastRound(string message)
    {
        LastMessage = message;
        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.ERound);
        w.Put((byte)State);
        w.Put((ushort)ScoreBlue);
        w.Put((ushort)ScoreRed);
        w.Put(MathF.Max(0f, RoundTimer));
        w.Put(message);
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// SEvent/EScoreUpdate (kind 15): the round score in the exact shape the
    /// 5.0.5 client already decodes in GameManager.PhotonUpdateScore —
    /// u8 maxScore, u8 blue, u8 red. Only the two modes whose score the
    /// server owns (TDM 0 and Zombie 7) get the event; the other 19 modes
    /// have no server score yet (F6), so they get nothing instead of a lie.
    /// </summary>
    private void BroadcastScore()
    {
        if (Mode != GameMode.TeamDeathmatch && Mode != GameMode.ZombieSurvival) return;
        int max = Mode == GameMode.TeamDeathmatch ? TdmMaxScore : ZombieMaxScore;

        NetDataWriter w = new();
        w.Put(Protocol.SEvent);
        w.Put(Protocol.EScoreUpdate);
        w.Put((byte)Math.Clamp(max, 0, 255));
        w.Put((byte)Math.Clamp(ScoreBlue, 0, 255));
        w.Put((byte)Math.Clamp(ScoreRed, 0, 255));
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
    }

    public void SendPlayers()
    {
        NetDataWriter w = new();
        WritePlayers(w, Players.Values);
        Broadcast(w.CopyData(), DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// Serializes SPlayers v8: message type, u8 row count, the rows, then an
    /// explicit <c>u8 trailerVersion</c> and a fixed stride per player. There
    /// is no guessing by the remaining bytes (the v7 parser had to infer the
    /// stride from the packet length): the version byte says what follows.
    /// </summary>
    public static void WritePlayers(NetDataWriter w, ICollection<Player> players)
    {
        w.Put(Protocol.SPlayers);
        w.Put((byte)Math.Min(players.Count, 255));
        foreach (Player p in players)
        {
            byte flags = 0;
            if (p.Alive) flags |= 1;
            if (p.Zombie) flags |= 2;

            w.Put((ushort)p.Id);
            w.Put(p.Name ?? "");
            w.Put((byte)p.Team);
            w.Put(flags);
            w.Put((ushort)Math.Min(p.Kills, 65535));
            w.Put((ushort)Math.Min(p.Deaths, 65535));
        }
        // Trailer v1: fixed stride (u16 id, u8 level, i32 account key, u8
        // head, u8 body, u8 legs, string clan). A client reads the version
        // first, so a later version can grow the stride without a new message
        // number, and a v8 client never misreads the tail.
        w.Put((byte)1);
        foreach (Player p in players)
        {
            w.Put((ushort)p.Id);
            w.Put((byte)Math.Clamp(p.Level, 0, 255));
            w.Put(p.AccountKey);
            // 0..8 are real atlas sprites; a stray 99 must never reach a live
            // player and paint the zombie look on him.
            w.Put((byte)Math.Clamp(p.Head, 0, MaxPlayerSkin));
            w.Put((byte)Math.Clamp(p.Body, 0, MaxPlayerSkin));
            w.Put((byte)Math.Clamp(p.Legs, 0, MaxPlayerSkin));
            w.Put(p.Clan ?? "");
        }
    }

    private void SendSnapshot(float now)
    {
        NetDataWriter w = new();
        w.Put(Protocol.SSnapshot);
        w.Put(TickCount);
        w.Put(now);
        w.Put((byte)State);
        w.Put((ushort)ScoreBlue);
        w.Put((ushort)ScoreRed);
        w.Put(MathF.Max(0f, RoundTimer));
        w.Put((byte)Players.Count);

        foreach (Player p in Players.Values)
        {
            byte flags = 0;
            if (p.Alive) flags |= 1;
            if (p.Zombie) flags |= 2;
            if (p.Grounded) flags |= 4;
            if (p.Crouch) flags |= 8;
            if (p.ReloadEnd[SlotOf(p)] > now) flags |= 16;

            w.Put((ushort)p.Id);
            w.Put(flags);
            w.Put((byte)p.Team);
            w.Put(p.Position.X);
            w.Put(p.Position.Y);
            w.Put(p.Position.Z);
            w.Put(p.Yaw);
            w.Put(p.Pitch);
            w.Put((ushort)Math.Clamp(p.Health, 0, 65535));
            w.Put((byte)Math.Clamp(p.WeaponSlot, 0, 2));
            w.Put((ushort)Math.Clamp(p.WeaponId, 0, 65535));
            w.Put((ushort)Math.Clamp(p.WeaponSkinId, 0, 65535));
            w.Put((ushort)Math.Min(p.Kills, 65535));
            w.Put((ushort)Math.Min(p.Deaths, 65535));
            // v8: the three character-skin slots travel with the body, so a
            // remote player is painted from the same server state as the
            // scoreboard (never from a client-side guess).
            w.Put((byte)Math.Clamp(p.Head, 0, MaxPlayerSkin));
            w.Put((byte)Math.Clamp(p.Body, 0, MaxPlayerSkin));
            w.Put((byte)Math.Clamp(p.Legs, 0, MaxPlayerSkin));
        }

        Broadcast(w.CopyData(), DeliveryMethod.Unreliable);
    }

    /// <summary>Server-side view of a weapon, for in-process bots and for
    /// the SWeaponState reply. ReloadEnd is the absolute server time.</summary>
    public readonly record struct WeaponState(int Slot, int Mag, int Reserve, int MagMax,
        bool Reloading, float ReloadEnd, int WeaponId);

    public WeaponState GetWeaponState(Player p)
    {
        int slot = SlotOf(p);
        WeaponInfo weapon = WeaponFor(p, slot);
        int magMax = weapon.UsesAmmo ? Math.Max(0, weapon.Mag) : 0;
        return new WeaponState(slot, Math.Max(0, p.Mag[slot]), Math.Max(0, p.Reserve[slot]), magMax,
            p.ReloadEnd[slot] > 0f, p.ReloadEnd[slot], p.WeaponId);
    }

    /// <summary>
    /// CWeaponQuery gate: at most 10 answers per second per player, the
    /// rest are dropped silently so a broken client cannot turn a cheap
    /// query into a packet flood.
    /// </summary>
    public bool TryWeaponQuery(Player p, float now, out WeaponState state)
    {
        if (now - p.WeaponQueryWindow >= 1f)
        {
            p.WeaponQueryWindow = now;
            p.WeaponQueryCount = 0;
        }
        if (p.WeaponQueryCount >= 10)
        {
            state = default;
            return false;
        }
        p.WeaponQueryCount++;
        state = GetWeaponState(p);
        return true;
    }

    public bool TryGetWeaponState(int playerId, out WeaponState state)
    {
        if (!Players.TryGetValue(playerId, out Player? p))
        {
            state = default;
            return false;
        }
        state = GetWeaponState(p);
        return true;
    }

    /// <summary>
    /// R0: one parseable key=value line with the network and reconciliation
    /// counters the tick loop already keeps for this body. The minute stats
    /// loop prints one line per body and the CDiag reply appends the same
    /// line, so a single client request and a live run report the same
    /// numbers. Reads only existing state: no DB, no allocation-heavy work,
    /// no locking (LiteNetLib is polled and rooms tick on one thread).
    /// <c>name=</c> is last because a player name may contain spaces.
    /// </summary>
    public string Metrics(Player p)
    {
        PlayerInputQueue? input = PlayerInputs.Find(p.Id);
        StringBuilder sb = new(256);
        sb.Append("R0 room=").Append(Id)
          .Append(" mode=").Append(Mode == GameMode.ZombieSurvival ? 'Z' : 'T')
          .Append(" tick=").Append(TickCount)
          .Append(" id=").Append(p.Id)
          .Append(" bot=").Append(p.IsBot ? '1' : '0')
          // A bot and a session without a peer have no measured trip: -1, the
          // same "nothing to rewind by" case RewindSeconds handles.
          .Append(" ping=").Append(p.IsBot || p.Peer == null ? -1 : p.Peer.Ping)
          .Append(" seq=").Append(p.LastInputSeq)
          .Append(" ack=").Append(p.AckSeq)
          .Append(" back=").Append(p.PendingAcks.Count)
          .Append(" sim=").AppendFormat(CultureInfo.InvariantCulture, "{0:F3}", p.SimTime)
          .Append(" cli=").AppendFormat(CultureInfo.InvariantCulture, "{0:F3}", p.ClientTime)
          .Append(" pend=").Append(input?.Pending ?? 0)
          .Append(" in=").Append(input?.AcceptedFrames ?? 0)
          .Append(" drop=").Append(input?.DroppedTotal ?? 0)
          .Append(" dStale=").Append(input?.DroppedStale ?? 0)
          .Append(" dRate=").Append(input?.DroppedOverRate ?? 0)
          .Append(" dFull=").Append(input?.DroppedFull ?? 0)
          .Append(" dBad=").Append(input?.DroppedInvalid ?? 0)
          .Append(" corr=").Append(p.CorrectionNumber)
          .Append(" rej=").Append(p.Rejects)
          .Append(" st=").Append(p.StuckChecks)
          .AppendFormat(CultureInfo.InvariantCulture, " pos={0:F2},{1:F2},{2:F2}",
              p.Position.X, p.Position.Y, p.Position.Z)
          .Append(" alive=").Append(p.Alive ? '1' : '0')
          .Append(" hp=").Append(p.Health).Append('/').Append(p.MaxHealth)
          .Append(" w=").Append(p.WeaponId)
          .Append(" slot=").Append(p.WeaponSlot)
          .Append(" z=").Append(p.Zombie ? '1' : '0')
          .Append(" name=").Append(p.Name);
        return sb.ToString();
    }

    private void Broadcast(byte[] data, DeliveryMethod delivery)
    {
        foreach (Player p in Players.Values)
            p.Peer.Send(data, delivery);
    }

    public void SendTo(Player p, byte[] data, DeliveryMethod delivery)
    {
        p.Peer.Send(data, delivery);
    }
}
