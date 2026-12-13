using System.Numerics;
using VlalStrike.Server;
using VlalStrike.Shared;

namespace VlalStrike.Tests;

/// <summary>
/// Регистрация попаданий при пинге.
///
/// Клиент рисует чужие тела на 100 мс в прошлом (NetPlayers.RemoteDelay),
/// плюс сетевая задержка в обе стороны. Сервер стрелял по живой позиции,
/// поэтому по бегущему игроку в 100 мс он промахивался на метр — «не регает».
/// Здесь проверяется именно это: выстрел, направленный туда, где цель была на
/// экране стрелка, обязан попасть, а тот же выстрел без отката времени —
/// промахнуться.
/// </summary>
internal static class LagCompTests
{
    public static void Register()
    {
        Program.AddTest(("hitreg: at 100 ms a shot at the body on screen hits, the live body misses", ShotHitsRewoundBody));
        Program.AddTest(("hitreg: history rewinds to the right moment and never past its ends", HistoryWindow));
        Program.AddTest(("hitreg: a respawn or teleport wipes the history, a rewound body cannot be hit at the old spot", HistoryResetsOnTeleport));
        Program.AddTest(("hitreg: the rewind window is the client render delay plus the measured trip", RewindWindow));
    }

    /// <summary>
    /// The player sees a body, aims at it and fires. On the server the body has
    /// already run 1.6 m to the side. With the rewind the shot must land on the
    /// body the client drew; without it the same shot misses.
    /// </summary>
    private static void ShotHitsRewoundBody()
    {
        // 200 ms: a 100 ms round trip plus the client's 100 ms render delay.
        // One body shot of the held gun: the exact per-weapon body damage.
        int expected = BodyDamage();
        Check.Eq(expected, FireAtSeenBody(rewind: 0.2f),
            "hit on the body the client saw (200 ms rewind)");

        int live = FireAtSeenBody(rewind: 0f);
        Check.True(live == 0, $"aiming at the screen position without rewind misses (damage {live})");
    }

    /// <summary>Body damage of the primary the arena loadout gives the shooter.</summary>
    private static int BodyDamage()
    {
        Check.True(Weapons.TryGet(Room.RifleId, out WeaponInfo w), "the default primary is in the weapon table");
        return w.DamageBody;
    }

    /// <summary>
    /// Places two bodies on a flat floor, builds the past the client would have
    /// seen and fires along it. Returns the damage done.
    /// </summary>
    private static int FireAtSeenBody(float rewind)
    {
        using Arena a = new(GameMode.TeamDeathmatch, MovementTests.Builder.Flat());
        Player shooter = a.P;
        Player target = a.AddDummy(2);
        Check.True(shooter.Team != target.Team, "the target is an enemy");

        float now = a.Now;

        // The body the client draws: the target stood still for 300 ms, then
        // ran 1.6 m to the side in the last 200 ms (8 m/s of visible movement).
        Vector3 seen = new(0f, 0.02f, 4f);
        Vector3 live = seen + new Vector3(1.6f, 0f, 0f);
        target.History.Clear();
        for (int step = 6; step >= 1; step--)
            target.History.Record(now - step * 0.05f, seen, true);
        target.Position = live;
        target.Velocity = Vector3.Zero;
        target.Motor = MoveState.Create(live);
        target.Health = 1000;
        target.MaxHealth = 1000;
        target.SpawnProtect = 0f;

        shooter.Position = new Vector3(0f, 0.02f, -2f);
        shooter.Velocity = Vector3.Zero;
        shooter.Motor = MoveState.Create(shooter.Position);
        shooter.RewindOverrideSeconds = rewind;
        shooter.Accuracy = 0f;
        shooter.Buttons = 0;

        Aim(shooter, seen + new Vector3(0f, 1.0f, 0f));

        int before = target.Health;
        shooter.Buttons = Protocol.BtnFire;
        a.Step(0.034f, 0.034f);
        shooter.Buttons = 0;
        return before - target.Health;
    }

    /// <summary>Points the shooter's look angles at a world point.</summary>
    private static void Aim(Player p, Vector3 point)
    {
        Vector3 eye = p.Position + new Vector3(0f, Collision.EyeHeight, 0f);
        Vector3 d = Vector3.Normalize(point - eye);
        p.Yaw = MathF.Atan2(d.X, d.Z) * 180f / MathF.PI;
        p.Pitch = -MathF.Asin(Math.Clamp(d.Y, -1f, 1f)) * 180f / MathF.PI;
    }

    private static void HistoryWindow()
    {
        PositionHistory h = new();
        Vector3 a = new(0f, 0f, 0f);
        Vector3 b = new(1f, 0f, 0f);
        h.Record(100f, a, true);
        h.Record(100.2f, b, true);

        Check.Near(0.5f, h.At(100.1f, a).X, 1e-3f, "halfway between two samples is halfway between positions");
        Check.Near(0f, h.At(99f, b).X, 1e-3f, "older than the window clamps to the oldest sample");
        Check.Near(1f, h.At(200f, a).X, 1e-3f, "newer than the window is the newest sample");
        Check.Near(0f, h.At(100f, b).X, 1e-3f, "an exact sample time returns that sample");
    }

    private static void HistoryResetsOnTeleport()
    {
        PositionHistory h = new();
        h.Record(10f, new Vector3(0f, 0f, 0f), true);
        h.Record(10.1f, new Vector3(0.5f, 0f, 0f), true);
        // A teleport moves the body 40 m at once: the old samples must go, or a
        // rewind would drag the body back through the map.
        h.Record(10.2f, new Vector3(40f, 0f, 0f), true);

        Check.Eq(1, h.Count, "history restarts after a teleport");
        Check.Near(40f, h.At(10.15f, Vector3.Zero).X, 1e-3f, "no sample before the teleport is reachable");

        // Respawn goes through the same guard: a backwards clock also resets.
        h.Record(9f, new Vector3(-5f, 0f, 0f), true);
        Check.Eq(1, h.Count, "history restarts when time jumps backwards");
    }

    private static void RewindWindow()
    {
        using Arena a = new(GameMode.TeamDeathmatch, MovementTests.Builder.Flat());
        Player p = a.P;

        // No measurement yet (ping 0): the client's render delay is the floor.
        p.RewindOverrideSeconds = -1f;
        Check.Near(Room.ClientRenderDelay, a.Room.RewindFor(p), 1e-4f,
            "a fresh client with no ping is rewound by the render delay");

        // The override is clamped so nobody can ask for an absurd rewind.
        p.RewindOverrideSeconds = 5f;
        Check.Near(Room.MaxRewind, a.Room.RewindFor(p), 1e-4f, "the window is capped");

        p.RewindOverrideSeconds = -1f;
        Check.Near(Room.ClientRenderDelay, a.Room.RewindFor(p), 1e-4f, "back to the measured window");
    }
}
