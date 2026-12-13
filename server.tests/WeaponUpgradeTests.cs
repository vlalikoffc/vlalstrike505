using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// Апгрейды оружия из клиентского магазина (WeaponShopData.WeaponUpgrade).
///
/// Числа — из client/Assets/Resources/others/GameSettings.asset, блок
/// WeaponsShop[].Upgrades (декодер tools/decode_weapons.py, Obscured XOR),
/// плюс независимая проверка владельца в игре: AK-47 L3 = 40 патронов,
/// 0.097 с между выстрелами, Accuracy 2.2. Уровень 0 — база (Weapons[]).
/// Тесты гоняют то, что увидит сервер: Weapons.All / Weapons.For(id, level).
/// </summary>
internal static class WeaponUpgradeTests
{
    public static void Register()
    {
        Program.AddTest(("upgrades: 35 weapons have 3 shop tiers, 11 are \"Upgrades: []\"", Shape));
        Program.AddTest(("upgrades: AK-47 L1..L3 are the asset numbers (L3 = 40 rounds, 0.091 s, 2.2)", Ak47));
        Program.AddTest(("upgrades: AWP L1..L3 and the knife tiers match the asset", AwpAndKnife));
        Program.AddTest(("upgrades: level 0 is the base row, empty tiers stay base, levels clamp", LevelsAndClamp));
        Program.AddTest(("upgrades: every tier improves, except the three asset quirks", TiersOnlyImprove));
        Program.AddTest(("upgrades: a tier never touches reload, distance, pellets or scope", TierKeepsTheRest));
    }

    /// <summary>Полная таблица для сверки глазами: `dotnet run -c Release -- --dump-weapons`.</summary>
    public static void Dump()
    {
        Console.WriteLine("Weapon table: base (L0) vs client shop tiers, source GameSettings.asset");
        Console.WriteLine("  columns: rounds mag+reserve, seconds between shots, accuracy, fire accuracy,");
        Console.WriteLine("           damage face/body/hand/leg, mass");
        foreach (WeaponInfo w in Weapons.All)
        {
            Console.WriteLine($"#{w.Id} {w.Name} [{w.Class}]");
            if (!w.HasUpgrades)
            {
                Console.WriteLine("  L0  " + Line(w) + "   (client \"Upgrades: []\" - no tiers)");
                continue;
            }
            for (int level = 0; level <= w.MaxLevel; level++)
                Console.WriteLine($"  L{level}  " + Line(w.AtLevel(level)));
        }

        static string Line(WeaponInfo x) =>
            $"{x.Mag,3}/{x.Reserve,-4} {x.Interval:0.000}s  acc {x.Accuracy,5:0.00}  " +
            $"fa {x.FireAccuracy,5:0.0}  dmg {x.DamageFace}/{x.DamageBody}/{x.DamageHand}/{x.DamageLeg}  " +
            $"mass {x.Mass:0.000}";
    }

    private static WeaponInfo Row(int id) =>
        Weapons.TryGet(id, out WeaponInfo w) ? w : throw new CheckException($"weapon {id} is missing");

    private static WeaponUpgrade Tier(WeaponInfo w, int level) => w.Upgrades[level - 1];

    private static void Shape()
    {
        Check.Eq(46, Weapons.All.Length, "46 client weapons decoded");

        List<string> withoutTiers = new();
        foreach (WeaponInfo w in Weapons.All)
        {
            if (w.HasUpgrades)
            {
                Check.Eq(3, w.MaxLevel, $"{w.Name}: client shop holds exactly 3 tiers");
                Check.Eq(3, w.Upgrades.Length, $"{w.Name}: tiers exposed to the server");
            }
            else
            {
                withoutTiers.Add(w.Name);
            }
        }

        Check.Eq(35, Weapons.All.Count(w => w.HasUpgrades), "35 weapons are upgradeable");
        // These eleven shop entries are serialized as "Upgrades: []" in the 5.0.5
        // asset (3.7.0 had 7), so the client never offers them an upgrade.
        Check.Eq("Zombie,Shield,Karambit,Hunting knife,Bayonet,Combat knife,Falchion,Gut knife,Bowie,Daggers,Box",
            string.Join(",", withoutTiers), "the 11 weapons without tiers");
    }

    private static void Ak47()
    {
        WeaponInfo ak = Row(1);
        Check.Near(0.095f, ak.Interval, 1e-6f, "AK base FireRate (5.0.5)");
        Check.Eq(30, ak.Mag, "AK base magazine");
        Check.Near(2.5f, ak.Accuracy, 1e-6f, "AK base Accuracy");

        WeaponUpgrade l1 = Tier(ak, 1);
        Check.Eq(33, l1.Mag, "AK L1 Ammo");
        Check.Eq(100, l1.Reserve, "AK L1 MaxAmmo");
        Check.Near(0.095f, l1.Interval, 1e-6f, "AK L1 FireRate");
        Check.Near(2.4f, l1.Accuracy, 1e-6f, "AK L1 Accuracy");
        Check.Near(12f, l1.FireAccuracy, 1e-6f, "AK L1 FireAccuracy");
        Check.Near(0.021f, l1.Mass, 1e-6f, "AK L1 Mass");
        Check.Eq(72, l1.DamageFace, "AK L1 face");
        Check.Eq(45, l1.DamageBody, "AK L1 body");
        Check.Eq(30, l1.DamageHand, "AK L1 hand");
        Check.Eq(27, l1.DamageLeg, "AK L1 leg");

        WeaponUpgrade l2 = Tier(ak, 2);
        Check.Eq(37, l2.Mag, "AK L2 Ammo");
        Check.Eq(110, l2.Reserve, "AK L2 MaxAmmo");
        Check.Near(0.093f, l2.Interval, 1e-6f, "AK L2 FireRate");
        Check.Near(2.4f, l2.Accuracy, 1e-6f, "AK L2 Accuracy");
        Check.Near(11f, l2.FireAccuracy, 1e-6f, "AK L2 FireAccuracy");
        Check.Eq(73, l2.DamageFace, "AK L2 face");
        Check.Eq(32, l2.DamageHand, "AK L2 hand");

        WeaponUpgrade l3 = Tier(ak, 3);
        Check.Eq(40, l3.Mag, "AK L3 Ammo: the 40-round magazine the owner reported");
        Check.Eq(120, l3.Reserve, "AK L3 MaxAmmo");
        Check.Near(0.091f, l3.Interval, 1e-6f, "AK L3 FireRate");
        Check.Near(2.2f, l3.Accuracy, 1e-6f, "AK L3 Accuracy");
        Check.Near(10f, l3.FireAccuracy, 1e-6f, "AK L3 FireAccuracy");
        Check.Near(0.02f, l3.Mass, 1e-6f, "AK L3 Mass");
        Check.Eq(75, l3.DamageFace, "AK L3 face");
        Check.Eq(47, l3.DamageBody, "AK L3 body");
        Check.Eq(32, l3.DamageHand, "AK L3 hand");
        Check.Eq(29, l3.DamageLeg, "AK L3 leg");

        // The bug this table exists for: before the tiers the server kept Mag 30
        // for every AK and silently dropped the 31st..40th round of the magazine.
        WeaponInfo played = Weapons.For(1, 3);
        Check.Eq(40, played.Mag, "server sees a 40-round AK at L3");
        Check.Eq(120, played.Reserve, "server sees the L3 spare pool");
        Check.Eq(1, played.Id, "For() keeps the weapon id");
        Check.Eq("AK-47", played.Name, "For() keeps the weapon name");
        Check.Near(80f, played.Distance, 1e-6f, "For() keeps the base range");
    }

    private static void AwpAndKnife()
    {
        WeaponInfo awp = Row(8);
        Check.True(awp.Scope, "AWP is scoped");
        Check.Eq(10, awp.Mag, "AWP base magazine");
        Check.Near(1.2f, awp.Interval, 1e-6f, "AWP base FireRate");

        WeaponUpgrade a1 = Tier(awp, 1);
        Check.Eq(12, a1.Mag, "AWP L1 Ammo");
        Check.Eq(35, a1.Reserve, "AWP L1 MaxAmmo");
        Check.Near(1.2f, a1.Interval, 1e-6f, "AWP L1 FireRate");
        Check.Near(40f, a1.Accuracy, 1e-6f, "AWP L1 Accuracy");
        Check.Near(18f, a1.FireAccuracy, 1e-6f, "AWP L1 FireAccuracy");
        Check.Eq(80, a1.DamageBody, "AWP L1 body");

        WeaponUpgrade a2 = Tier(awp, 2);
        Check.Eq(15, a2.Mag, "AWP L2 Ammo");
        Check.Eq(40, a2.Reserve, "AWP L2 MaxAmmo");
        Check.Near(1.1f, a2.Interval, 1e-6f, "AWP L2 FireRate");
        Check.Near(38f, a2.Accuracy, 1e-6f, "AWP L2 Accuracy");
        Check.Near(19f, a2.FireAccuracy, 1e-6f, "AWP L2 FireAccuracy: worse than L1, as in the asset");
        Check.Eq(85, a2.DamageBody, "AWP L2 body");

        WeaponUpgrade a3 = Tier(awp, 3);
        Check.Eq(20, a3.Mag, "AWP L3 Ammo");
        Check.Eq(50, a3.Reserve, "AWP L3 MaxAmmo");
        Check.Near(1.1f, a3.Interval, 1e-6f, "AWP L3 FireRate");
        Check.Near(37f, a3.Accuracy, 1e-6f, "AWP L3 Accuracy");
        Check.Eq(57, a3.DamageHand, "AWP L3 hand");
        Check.Eq(50, a3.DamageLeg, "AWP L3 leg");

        WeaponInfo knife = Row(4);
        Check.Eq(WeaponClass.Knife, knife.Class, "id 4 is the knife");
        Check.True(!knife.UsesAmmo, "knife never spends ammo, even with Ammo 20");
        Check.Eq(20, knife.Mag, "knife base Ammo field");
        Check.Eq(-1, knife.Reserve, "knife base MaxAmmo is -1 (no reserve)");

        WeaponUpgrade k1 = Tier(knife, 1);
        Check.Eq(20, k1.Mag, "knife L1 Ammo: unchanged in the asset");
        Check.Eq(-1, k1.Reserve, "knife L1 MaxAmmo: unchanged");
        Check.Eq(62, k1.DamageBody, "knife L1 body");
        Check.Eq(40, k1.DamageHand, "knife L1 hand");
        Check.Eq(31, k1.DamageLeg, "knife L1 leg");

        WeaponUpgrade k3 = Tier(knife, 3);
        Check.Eq(63, k3.DamageBody, "knife L3 body");
        Check.Eq(42, k3.DamageHand, "knife L3 hand");
        Check.Eq(32, k3.DamageLeg, "knife L3 leg");
        Check.Near(0f, k3.Mass, 1e-6f, "knife L3 Mass is 0 in the asset");
    }

    private static void LevelsAndClamp()
    {
        WeaponInfo baseAk = Row(1);
        WeaponInfo level0 = Weapons.For(1, 0);
        Check.Eq(baseAk.Mag, level0.Mag, "level 0 keeps the base magazine");
        Check.Near(baseAk.Interval, level0.Interval, 1e-9f, "level 0 keeps the base FireRate");
        Check.Near(baseAk.Accuracy, level0.Accuracy, 1e-9f, "level 0 keeps the base Accuracy");
        Check.Eq(baseAk.MaxLevel, level0.MaxLevel, "level 0 still exposes the tiers");

        WeaponInfo negative = Weapons.For(1, -5);
        Check.Eq(baseAk.Mag, negative.Mag, "a negative level plays as the base row");

        // Level above the data: the client UI stops at 3, so the server must not
        // invent a tier 4 either; it stays on the last tier the asset has.
        WeaponInfo high = Weapons.For(1, 99);
        Check.Eq(40, high.Mag, "level 99 clamps to AK L3 magazine");
        Check.Near(0.091f, high.Interval, 1e-6f, "level 99 clamps to AK L3 FireRate");

        // Zombie knife (17) has no shop tiers: every level is the base row.
        WeaponInfo zombie = Row(17);
        Check.True(!zombie.HasUpgrades, "Zombie knife has no tiers");
        for (int level = 0; level <= 4; level++)
        {
            WeaponInfo at = Weapons.For(17, level);
            Check.Eq(zombie.Mag, at.Mag, $"Zombie L{level} keeps Ammo 20");
            Check.Eq(zombie.DamageBody, at.DamageBody, $"Zombie L{level} keeps body damage");
        }

        Check.True(Weapons.TryGet(1, 2, out _), "TryGet(id, level) finds AK L2");
        Check.True(!Weapons.TryGet(99, 1, out _), "TryGet(id, level) refuses an unknown id");
        Check.True(!Weapons.TryGet(1, 1, out WeaponInfo wrongId) || wrongId.Id == 1,
            "TryGet(id, level) returns the requested weapon");
    }

    private static void TiersOnlyImprove()
    {
        // The client shows nicer numbers for a bigger tier and the asset agrees:
        // magazine/reserve/damage grow, interval/accuracy/fire accuracy/mass shrink.
        // Three shipped rows break that promise, so they are pinned by name
        // instead of dropping the assertions for everything else:
        //   Glock L1 face damage 51 < base 52 (5.0.5),
        //   AWP L2 FireAccuracy 18 -> 19 (3.7.0 as well),
        //   AUG L1 Accuracy 5.7 > base 4 and FireAccuracy 17 > base 13 (5.0.5).
        HashSet<(int Id, int Level, string Field)> quirks = new()
        {
            (3, 1, nameof(WeaponUpgrade.DamageFace)),
            (8, 2, nameof(WeaponUpgrade.FireAccuracy)),
            (15, 1, nameof(WeaponUpgrade.Accuracy)),
            (15, 1, nameof(WeaponUpgrade.FireAccuracy)),
        };

        foreach (WeaponInfo w in Weapons.All)
        {
            if (!w.HasUpgrades) continue;
            WeaponInfo prev = w;
            for (int level = 1; level <= w.MaxLevel; level++)
            {
                WeaponInfo cur = w.AtLevel(level);
                string at = $"{w.Name} L{level}";
                Check.True(cur.Mag >= prev.Mag, $"{at}: magazine never shrinks");
                Check.True(cur.Reserve >= prev.Reserve, $"{at}: reserve never shrinks");
                Check.True(cur.DamageHand >= prev.DamageHand, $"{at}: hand damage never shrinks");
                Check.True(cur.DamageLeg >= prev.DamageLeg, $"{at}: leg damage never shrinks");
                Check.True(cur.Interval <= prev.Interval, $"{at}: never slower");
                Check.True(cur.Mass <= prev.Mass, $"{at}: never heavier");

                if (!quirks.Contains((w.Id, level, nameof(WeaponUpgrade.DamageFace))))
                    Check.True(cur.DamageFace >= prev.DamageFace, $"{at}: face damage never shrinks");
                if (!quirks.Contains((w.Id, level, nameof(WeaponUpgrade.DamageBody))))
                    Check.True(cur.DamageBody >= prev.DamageBody, $"{at}: body damage never shrinks");
                if (!quirks.Contains((w.Id, level, nameof(WeaponUpgrade.Accuracy))))
                    Check.True(cur.Accuracy <= prev.Accuracy, $"{at}: crosshair never wider");
                if (!quirks.Contains((w.Id, level, nameof(WeaponUpgrade.FireAccuracy))))
                    Check.True(cur.FireAccuracy <= prev.FireAccuracy,
                        $"{at}: fire accuracy growth never worse");
                prev = cur;
            }
        }

        WeaponInfo glock = Row(3);
        Check.Eq(52, glock.DamageFace, "Glock base face damage in 5.0.5");
        Check.Eq(51, glock.AtLevel(1).DamageFace, "Glock L1 face damage is below the base (asset quirk)");

        WeaponInfo awp = Row(8);
        Check.Near(18f, awp.AtLevel(1).FireAccuracy, 1e-6f, "AWP L1 FireAccuracy");
        Check.Near(19f, awp.AtLevel(2).FireAccuracy, 1e-6f, "AWP L2 FireAccuracy (asset quirk)");
        Check.Near(19f, awp.AtLevel(3).FireAccuracy, 1e-6f, "AWP L3 FireAccuracy");

        WeaponInfo aug = Row(15);
        Check.Near(4f, aug.Accuracy, 1e-6f, "AUG base Accuracy in 5.0.5");
        Check.Near(5.7f, aug.AtLevel(1).Accuracy, 1e-6f, "AUG L1 Accuracy is wider than the base");
        Check.Near(13f, aug.FireAccuracy, 1e-6f, "AUG base FireAccuracy in 5.0.5");
        Check.Near(17f, aug.AtLevel(1).FireAccuracy, 1e-6f, "AUG L1 FireAccuracy is worse than the base");
    }

    private static void TierKeepsTheRest()
    {
        // WeaponUpgrade has no ReloadTime/Distance/FireBullets/scope fields, so the
        // client keeps the base values; the server row must do the same.
        foreach (WeaponInfo w in Weapons.All)
        {
            for (int level = 1; level <= w.MaxLevel; level++)
            {
                WeaponInfo cur = w.AtLevel(level);
                string at = $"{w.Name} L{level}";
                Check.Near(w.ReloadTime, cur.ReloadTime, 1e-9f, $"{at}: reload time");
                Check.Near(w.Distance, cur.Distance, 1e-9f, $"{at}: distance");
                Check.Eq(w.Bullets, cur.Bullets, $"{at}: pellets per shot");
                Check.Eq(w.Scope, cur.Scope, $"{at}: scope");
                Check.Eq(w.ScopeSize, cur.ScopeSize, $"{at}: scope size");
                Check.Eq(w.Class, cur.Class, $"{at}: class");
                Check.Eq(w.Id, cur.Id, $"{at}: id");
                Check.Eq(w.Name, cur.Name, $"{at}: name");
                Check.Eq(w.MaxLevel, cur.MaxLevel, $"{at}: tier list survives the copy");
            }
        }
    }
}
