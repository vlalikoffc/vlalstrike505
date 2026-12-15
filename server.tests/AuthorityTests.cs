using System.Numerics;
using System.Text.Json;
using LiteNetLib.Utils;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// F5.4, поток B: авторитет сервера. Здесь проверяется то, что в онлайне
/// решает только сервер — таблица стволов и живой урон по ней, Only-комната с
/// одним оружием и счёт раунда, который сервер сам считает и рассылает.
///
/// Эталон статов — дамп server.tests/parity/client-505.json, который
/// tools/gen_parity505.py генерирует прямо из
/// client/Assets/Resources/others/GameSettings.asset. Тот же генератор пишет
/// server/Weapons.g.cs, поэтому расхождение ловится на любом поле боя, а не
/// только на имени ствола. Ни одно число здесь не вписано руками.
/// </summary>
internal static class AuthorityTests
{
    public static void Register()
    {
        Program.AddTest(("weapon stats: all 46 rows match the client asset (damage, cone, ammo)", StatsMatchAsset));
        Program.AddTest(("weapon damage: each of the 46 ids hits the body for its own table value", EveryWeaponDamages));
        Program.AddTest(("only v8: the room weapon is issued, foreign ids are refused, ammo is its own", OnlyRoomWeapon));
        Program.AddTest(("score v8: EScoreUpdate on every kill, EndRound at 100, result is reportable", ScoreAndRoundEnd));
    }

    // ---------------------------------------------------------- 46/46 stats

    private static void StatsMatchAsset()
    {
        string path = Path.Combine(Program.RepoRoot, "server.tests", "parity", "client-505.json");
        Check.True(File.Exists(path),
            "the parity dump is missing: run tools/gen_parity505.py");

        using JsonDocument dump = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement weapons = dump.RootElement.GetProperty("weapons");
        Check.Eq(46, weapons.GetArrayLength(), "the client 5.0.5 table has 46 weapons");

        int matched = 0;
        foreach (JsonElement row in weapons.EnumerateArray())
        {
            int id = row.GetProperty("id").GetInt32();
            Check.True(Weapons.TryGet(id, out WeaponInfo w), $"weapon {id} is in the server table");
            string name = row.GetProperty("name").GetString()!;

            Check.Eq(name, w.Name, $"weapon {id} name");
            Check.Eq(row.GetProperty("class").GetString(), w.Class.ToString(), $"weapon {id} {name} class");

            Check.Eq(row.GetProperty("mag").GetInt32(), w.Mag, $"weapon {id} {name} magazine (client Ammo)");
            Check.Eq(row.GetProperty("reserve").GetInt32(), w.Reserve, $"weapon {id} {name} reserve (client MaxAmmo)");
            Check.Near(row.GetProperty("reload").GetSingle(), w.ReloadTime, 1e-6f, $"weapon {id} {name} reload time");
            Check.Near(row.GetProperty("interval").GetSingle(), w.Interval, 1e-6f, $"weapon {id} {name} shot interval (client FireRate)");
            Check.Near(row.GetProperty("distance").GetSingle(), w.Distance, 1e-6f, $"weapon {id} {name} range (client Distance)");

            Check.Eq(row.GetProperty("face").GetInt32(), w.DamageFace, $"weapon {id} {name} face damage");
            Check.Eq(row.GetProperty("body").GetInt32(), w.DamageBody, $"weapon {id} {name} body damage");
            Check.Eq(row.GetProperty("hand").GetInt32(), w.DamageHand, $"weapon {id} {name} hand damage");
            Check.Eq(row.GetProperty("leg").GetInt32(), w.DamageLeg, $"weapon {id} {name} leg damage");

            Check.Near(row.GetProperty("accuracy").GetSingle(), w.Accuracy, 1e-6f, $"weapon {id} {name} base crosshair (client Accuracy)");
            Check.Near(row.GetProperty("fireAccuracy").GetSingle(), w.FireAccuracy, 1e-6f, $"weapon {id} {name} crosshair growth (client FireAccuracy)");
            Check.Eq(row.GetProperty("bullets").GetInt32(), w.Bullets, $"weapon {id} {name} pellets per shot (client FireBullets)");
            Check.Near(row.GetProperty("mass").GetSingle(), w.Mass, 1e-6f, $"weapon {id} {name} movement mass");

            Check.Eq(row.GetProperty("scope").GetBoolean(), w.Scope, $"weapon {id} {name} scope flag");
            Check.Eq(row.GetProperty("scopeSize").GetInt32(), w.ScopeSize, $"weapon {id} {name} scope size");
            Check.Near(row.GetProperty("scopeSensitivity").GetSingle(), w.ScopeSensitivity, 1e-6f,
                $"weapon {id} {name} scope sensitivity");
            Check.Near(row.GetProperty("scopeRecoil").GetSingle(), w.ScopeRecoil, 1e-6f,
                $"weapon {id} {name} scope recoil (the only recoil field the client has)");
            Check.Near(row.GetProperty("scopeAccuracy").GetSingle(), w.ScopeAccuracy, 1e-6f,
                $"weapon {id} {name} scope crosshair");

            matched++;
        }

        Check.Eq(46, matched, "every id in the asset was compared, none skipped");
        Console.WriteLine("46/46 weapons match");
    }

    // --------------------------------------------------------- 46/46 damage

    private static void EveryWeaponDamages()
    {
        using Arena a = new(GameMode.TeamDeathmatch, MovementTests.Builder.Flat());
        Player p = a.P;
        Player dummy = a.AddDummy(2);
        Check.True(p.Team != dummy.Team, "the target body is an enemy, not a teammate");

        int checkedWeapons = 0;
        foreach (WeaponInfo w in Weapons.All)
        {
            int slot = Room.WeaponSlotOf(w.Id);
            Check.True(slot >= 0, $"weapon {w.Id} {w.Name} belongs to one of the three slots");

            // Spawn with the gun selected: the server then fills every slot
            // from the table, so the shot is fired with the real magazine.
            // The switch cooldown is a live-client rule, not the subject here.
            p.NextSwitch = 0f;
            a.Room.SelectWeapon(p, (byte)slot, w.Id, 0, a.Now);
            a.Room.Respawn(p, a.Now);
            if (slot != p.WeaponSlot)
            {
                p.NextSwitch = 0f;
                a.Room.SelectWeapon(p, (byte)slot, w.Id, 0, a.Now);
            }
            Check.Eq(w.Id, p.WeaponId, $"the player really holds weapon {w.Id} {w.Name}");
            Check.Eq(slot, p.WeaponSlot, $"weapon {w.Id} {w.Name} is held in its own slot");

            DamageOneShot(a, p, dummy, w, slot);
            checkedWeapons++;
        }

        Check.Eq(46, checkedWeapons, "all 46 weapons were fired");
        Console.WriteLine("46/46 weapon damage");
    }

    /// <summary>
    /// One shot from the held slot into the body of a target 0.6 m away. The
    /// cone at that range is centimetres, so a pellet cannot miss the body
    /// zone even on the widest gun: the damage the target loses has to be the
    /// table value times the pellet count, with no rounding and no bonus.
    /// </summary>
    private static void DamageOneShot(Arena a, Player shooter, Player target, WeaponInfo w, int slot)
    {
        // Tight cone: the crosshair at the value the client draws for this gun.
        Room.DecayAccuracy(shooter, 10f, w);
        shooter.Yaw = 0f;
        shooter.Pitch = 35f; // down into the torso, never into the face zone
        // Latency is not the subject here: resolve against the live body.
        shooter.RewindOverrideSeconds = 0f;

        // Place the target after its own respawn: the spawner would move it.
        // The standoff follows the weapon range, otherwise a 1 m shield would
        // simply not reach: at 0.75 of the range the cone is still centimetres
        // wide, so a miss is impossible and the zone stays the torso.
        float standoff = MathF.Min(1.2f, w.Distance * 0.75f);
        a.Room.Respawn(target, a.Now);
        target.SpawnProtect = 0f;
        target.MaxHealth = 1_000_000;
        target.Health = 1_000_000;
        target.Position = shooter.Position + new Vector3(0f, 0f, standoff);

        shooter.NextFire[slot] = 0f;
        shooter.Buttons |= Protocol.BtnFire;
        a.Step(0.02f, 0.02f);
        shooter.Buttons = 0;

        int damage = 1_000_000 - target.Health;
        int expected = w.Bullets * w.DamageBody;
        Check.Eq(expected, damage,
            $"weapon {w.Id} {w.Name}: {w.Bullets} pellet(s) x {w.DamageBody} body damage");
        Check.True(target.Alive, $"weapon {w.Id} {w.Name} left the target alive");
    }

    // ------------------------------------------------------------ Only room

    private static void OnlyRoomWeapon()
    {
        const int awp = 8;
        Check.True(Weapons.TryGet(awp, out WeaponInfo sniper), "AWP id 8 is in the client table");

        // The room weapon goes into its own class slot, not into a guessed one.
        Check.Eq(2, Room.WeaponSlotOf(awp), "a rifle id belongs to the primary slot");
        Check.Eq(0, Room.WeaponSlotOf(Room.KnifeId), "the knife id belongs to the knife slot");
        Check.Eq(1, Room.WeaponSlotOf(Room.PistolId), "the pistol id belongs to the pistol slot");
        Check.Eq(-1, Room.WeaponSlotOf(999), "an id outside the table has no slot at all");

        using Arena a = new(GameMode.Only, MovementTests.Builder.Flat(), awp);
        Player p = a.P;

        Check.Eq(awp, a.Room.OnlyWeaponId, "the room remembers its weapon");
        Check.Eq(2, p.WeaponSlot, "the player holds the room weapon, in its own slot");
        Check.Eq(awp, p.WeaponId, "the player spawns with the room weapon");
        Check.Eq(awp, p.WeaponIds[2], "the room weapon fills the primary slot");
        Check.Eq(sniper.Mag, p.Mag[2], "the magazine is the AWP one, not the default rifle one");
        Check.Eq(sniper.Reserve, p.Reserve[2], "the spare pool is the AWP one");

        // A foreign gun in the only legal slot is refused whole.
        a.Now += Room.SwitchCooldown + 0.05f;
        int mag = p.Mag[2];
        int reserve = p.Reserve[2];
        a.Room.SelectWeapon(p, 2, 1, 0, a.Now); // AK-47
        Check.Eq(awp, p.WeaponId, "another rifle is refused: the held weapon stays");
        Check.Eq(mag, p.Mag[2], "a refused switch does not touch the magazine");
        Check.Eq(reserve, p.Reserve[2], "a refused switch does not touch the reserve");

        // The room weapon cannot be smuggled into another slot either.
        a.Now += Room.SwitchCooldown + 0.05f;
        a.Room.SelectWeapon(p, 1, awp, 0, a.Now);
        Check.Eq(2, p.WeaponSlot, "the AWP is not accepted in the pistol slot");
        Check.Eq(Room.PistolId, p.WeaponIds[1], "the pistol slot keeps its default");

        // An empty id means "the room weapon", not "the slot default".
        a.Now += Room.SwitchCooldown + 0.05f;
        a.Room.SelectWeapon(p, 2, 0, 0, a.Now);
        Check.Eq(awp, p.WeaponIds[2], "a missing id is read as the room weapon");

        // Everyone in the room gets the same gun, including a late joiner.
        Player q = a.AddDummy(2);
        Check.Eq(awp, q.WeaponIds[2], "a second player also spawns with the room weapon");
        Check.Eq(awp, q.WeaponId, "and holds it");
        Check.Eq(sniper.Mag, q.Mag[2], "with the AWP magazine");
    }

    // ---------------------------------------------------------- score/round

    private static void ScoreAndRoundEnd()
    {
        using Arena a = new(GameMode.TeamDeathmatch, MovementTests.Builder.Flat());
        Player p = a.P;
        Player dummy = a.AddDummy(2);
        Check.True(p.Team != dummy.Team, "the target is an enemy");

        // A join is a score sync too: the board must not wait for a kill.
        List<(int Max, int Blue, int Red)> scores = DrainScores(a, 0.3f);
        Check.True(scores.Count > 0, "a join sends the current score");
        Check.Eq(Room.TdmMaxScore, scores[^1].Max, "the event carries the round maximum");
        Check.Eq(0, scores[^1].Blue, "blue starts at zero");
        Check.Eq(0, scores[^1].Red, "red starts at zero");

        // AK-47 (44 to the body) with the target on 1 hp: one shot, one kill.
        a.Room.SelectWeapon(p, 2, 1, 0, a.Now);
        a.Room.Respawn(p, a.Now);
        // One kill per tick and a short real-time drain after each: LiteNetLib
        // has a send window, and 100 shots fired in a tight loop would fill it
        // before any packet left the process.
        for (int i = 0; i < Room.TdmMaxScore; i++)
        {
            KillOnce(a, p, dummy);
            scores.AddRange(DrainScores(a, 0.02f));
        }
        scores.AddRange(DrainScores(a, 0.5f));

        for (int want = 1; want <= Room.TdmMaxScore; want++)
        {
            int value = want;
            Check.True(scores.Exists(s => s.Blue == value && s.Max == Room.TdmMaxScore),
                $"the score change to {value} was broadcast, not only the final one");
        }

        Check.Eq(Room.TdmMaxScore, a.Room.ScoreBlue, "the server counted every kill");
        Check.Eq(0, a.Room.ScoreRed, "the losing team stays at zero");
        Check.Eq(RoundState.EndRound, a.Room.State, "the round ends when the score reaches the cap");
        Check.True(a.Room.LastMessage.Contains("Blue wins the match"),
            "the round message names the winner");

        // NetServer sends SMatchResult exactly when the summary has something to
        // report (NetServer.SendMatchResult); that guard is what we check here.
        MatchSummary? summary = a.Room.RemovePlayer(dummy.Id, a.Now);
        Check.True(summary.HasValue && summary.Value.HasResult,
            "the result screen has something to report after the match");

        Console.WriteLine($"score: {Room.TdmMaxScore}/{Room.TdmMaxScore} kills broadcast, EndRound fired");
    }

    /// <summary>One kill: revive the target, put it in front, fire once.</summary>
    private static void KillOnce(Arena a, Player shooter, Player target)
    {
        int slot = Math.Clamp(shooter.WeaponSlot, 0, 2);
        // A fresh magazine: 100 kills would run the AK dry after 30 rounds and
        // a reload, and this test is about the score, not about ammo.
        a.Room.Respawn(shooter, a.Now);
        a.Room.Respawn(target, a.Now);
        target.SpawnProtect = 0f;
        target.MaxHealth = 100;
        target.Health = 1;
        target.Position = shooter.Position + new Vector3(0f, 0f, 1.2f);
        shooter.RewindOverrideSeconds = 0f;
        shooter.Yaw = 0f;
        shooter.Pitch = 35f;
        shooter.NextFire[slot] = 0f;

        shooter.Buttons |= Protocol.BtnFire;
        a.Step(0.02f, 0.02f);
        shooter.Buttons = 0;

        Check.True(!target.Alive, "one body shot on 1 hp kills");
    }

    /// <summary>
    /// Packets the loopback client saw, filtered to EScoreUpdate. The wait is
    /// real time: LiteNetLib flushes its reliable channel on its own update
    /// timer, so a synthetic clock alone would leave the queue empty.
    /// </summary>
    private static List<(int Max, int Blue, int Red)> DrainScores(Arena a, float seconds)
    {
        List<(int Max, int Blue, int Red)> found = new();
        long until = Environment.TickCount64 + (long)(seconds * 1000f);
        while (Environment.TickCount64 < until)
        {
            a.Net.Pump();
            while (a.Net.Received.Count > 0)
            {
                byte[] data = a.Net.Received.Dequeue();
                if (TryScoreEvent(data, out int max, out int blue, out int red)) found.Add((max, blue, red));
            }
            Thread.Sleep(2);
        }
        return found;
    }

    private static bool TryScoreEvent(byte[] data, out int max, out int blue, out int red)
    {
        max = 0;
        blue = 0;
        red = 0;
        NetDataReader r = new(data);
        if (r.AvailableBytes < 2) return false;
        if (r.GetByte() != Protocol.SEvent) return false;
        if (r.GetByte() != Protocol.EScoreUpdate) return false;
        if (r.AvailableBytes < 3) return false;
        max = r.GetByte();
        blue = r.GetByte();
        red = r.GetByte();
        return true;
    }
}
