using VlalStrike.Server;

namespace VlalStrike.Tests;

internal static class BotCareerTests
{
    public static void Register()
    {
        Program.AddTest(("bot career: the seed is idempotent and never negative", SeedIdempotent));
        Program.AddTest(("bot career: level 13 plays the UMP-45, level 20 does not", LevelGates));
        Program.AddTest(("bot career: level 30 has a character skin and a weapon skin", Skins));
        Program.AddTest(("bot career: level distribution and the 150 cap", DistributionAndCap));
        Program.AddTest(("bot db: is_bot, bot_state and the seeded career are written once", DbSeedOnce));
        Program.AddTest(("bot db: a huge match reward stops at level 150", DbLevelCap));
    }

    private static void SeedIdempotent()
    {
        foreach (long seed in new long[] { 0, 1, 42, 777, 123456789, long.MaxValue / 3 })
        {
            BotCareerSeed a = BotCareer.MakeSeed(seed);
            BotCareerSeed b = BotCareer.MakeSeed(seed);
            Check.Eq(a.Level, b.Level, "level");
            Check.Eq(a.Xp, b.Xp, "xp");
            Check.Eq(a.Currency, b.Currency, "currency");
            Check.Eq(a.Gold, b.Gold, "gold");
            Check.Eq(a.PrimaryId, b.PrimaryId, "primary");
            Check.Eq(a.PrimarySkin, b.PrimarySkin, "primary skin");
            Check.Eq(a.PistolId, b.PistolId, "pistol");
            Check.Eq(a.PistolSkin, b.PistolSkin, "pistol skin");
            Check.Eq(a.PlayerSkin, b.PlayerSkin, "player skin");
            Check.Eq(a.Style, b.Style, "style");
            Check.Eq(a.Items.Length, b.Items.Length, "item count");
            for (int i = 0; i < a.Items.Length; i++) Check.Eq(a.Items[i], b.Items[i], "item " + i);

            Check.True(a.Level >= 1 && a.Level <= 150, "level in 1..150");
            Check.True(a.Xp >= 0, "xp >= 0");
            Check.True(a.Currency >= 0, "currency >= 0");
            Check.True(a.Gold >= 0, "gold >= 0");
        }
    }

    private static void LevelGates()
    {
        BotCareerSeed low = FirstSeed(seed => seed.Level <= 13);
        BotCareer at13 = BotCareer.FromServer(13, low.Xp, low.Currency, low.Gold, low.Items, 13);
        Check.Eq(Room.RifleId, at13.PrimaryId, "level 13 primary is the UMP-45");

        string[] highItems =
        {
            "weapon:17", "weapon:3", "weapon:1", "weapon:5", "weapon:9", "weapon:25",
            "weapon:26", "weapon:8", "weapon:18", "weapon:13", "weapon:21", "weapon:27"
        };
        BotCareer at20 = BotCareer.FromServer(20, 0, 5000, 100, highItems, 20);
        Check.True(at20.PrimaryId != Room.RifleId, "level 20 must not stay on the UMP-45");
        Check.True(at20.PrimaryId == 18 || at20.PrimaryId == 8, $"level 20 primary is P90/AWP, got {at20.PrimaryId}");

        BotCareer high = BotCareer.FromServer(80, 0, 20000, 400, highItems, 80);
        Check.True(high.PrimaryId == 18 || high.PrimaryId == 8, "level 80 primary is P90/AWP");
        Check.True(high.PistolId is 13 or 21 or 27, "level 80 pistol is an owned upgrade");
    }

    private static void Skins()
    {
        BotCareerSeed seed = FirstSeed(s => s.Level >= 30);
        Check.True(seed.PlayerSkin > 0, "level 30+ career buys a character skin");
        Check.True(seed.PrimarySkin > 0, "level 14+ career has a weapon skin");
        Check.True(SeedItems(seed).Exists(i => i.StartsWith("player_skin:", StringComparison.Ordinal)),
                   "character skin is in the inventory");
        Check.True(SeedItems(seed).Exists(i => i.StartsWith("weapon_skin:", StringComparison.Ordinal)),
                   "weapon skin is in the inventory");

        BotCareer career = BotCareer.FromServer(seed.Level, seed.Xp, seed.Currency, seed.Gold, seed.Items, 30);
        Check.True(career.HasCharacterSkin, "loadout exposes the character skin");
        Check.True(career.PlayerSkin > 0, "loadout has a non-zero player skin");
    }

    private static void DistributionAndCap()
    {
        int b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0;
        const int samples = 4000;
        int maxLevel = 0;
        for (int i = 0; i < samples; i++)
        {
            BotCareerSeed seed = BotCareer.MakeSeed(i * 104729L + 17);
            int level = seed.Level;
            maxLevel = Math.Max(maxLevel, level);
            if (level <= 13) b1++;
            else if (level <= 25) b2++;
            else if (level <= 60) b3++;
            else if (level <= 100) b4++;
            else b5++;
        }
        Check.True(maxLevel <= 150, "seed never exceeds 150");
        Percent(b1, samples, 15, "1-13");
        Percent(b2, samples, 25, "14-25");
        Percent(b3, samples, 30, "26-60");
        Percent(b4, samples, 20, "61-100");
        Percent(b5, samples, 10, "101-150");

        BotCareer capped = BotCareer.FromServer(999, 0, 0, 0, Array.Empty<string>(), 1);
        Check.Eq(150, capped.Level, "FromServer clamps to 150");
    }

    private static void DbSeedOnce()
    {
        string path = Path.Combine(Program.TempRoot, "bot-seed-" + Guid.NewGuid().ToString("N") + ".db");
        Db db = new(path);
        Profile account = db.GetOrCreateByToken(NameRules.Sha256Hex("bot-seed-once"));
        Check.Eq(0, account.PlayerSkin, "an account without bot_state has no character skin");
        db.MarkBot(account.AccountId);
        Check.True(db.GetById(account.AccountId)!.IsBot, "MarkBot sets accounts.is_bot");
        Check.True(!db.HasBotState(account.AccountId), "a new bot has no state yet");

        BotCareerSeed first = FirstSeed(seed => seed.PlayerSkin > 0);
        db.ApplyBotSeed(account.AccountId, first);
        Check.True(db.HasBotState(account.AccountId), "bot_state row appears");
        Profile stored = db.GetById(account.AccountId)!;
        Check.Eq(first.Level, stored.Level, "seeded level");
        Check.Eq(first.Xp, stored.Xp, "seeded xp");
        Check.Eq(first.Currency, stored.Currency, "seeded currency");
        Check.Eq(first.PlayerSkin, stored.PlayerSkin, "seeded character skin");
        Check.True(stored.PlayerSkin > 0, "a high-level bot really has a character skin in the profile");
        Check.True(stored.Items.Exists(i => i.StartsWith("weapon:", StringComparison.Ordinal)), "seeded inventory");

        BotCareerSeed second = BotCareer.MakeSeed(7);
        db.ApplyBotSeed(account.AccountId, second);
        Profile again = db.GetById(account.AccountId)!;
        Check.Eq(first.Level, again.Level, "second seed must not reroll the level");
        Check.Eq(first.Xp, again.Xp, "second seed must not rewrite xp");
    }

    private static void DbLevelCap()
    {
        string path = Path.Combine(Program.TempRoot, "bot-cap-" + Guid.NewGuid().ToString("N") + ".db");
        Db db = new(path);
        Profile account = db.GetOrCreateByToken(NameRules.Sha256Hex("bot-level-cap"));
        db.AddMatch(account.AccountId, 0, 0, 0, 0, long.MaxValue / 4);
        Profile stored = db.GetById(account.AccountId)!;
        Check.Eq(150, stored.Level, "AddMatch stops at level 150");
        Check.True(stored.Xp >= 0, "capped xp stays non-negative");
    }

    private static BotCareerSeed FirstSeed(Func<BotCareerSeed, bool> predicate)
    {
        for (int i = 0; i < 4000; i++)
        {
            BotCareerSeed seed = BotCareer.MakeSeed(i * 7919L + 3);
            if (predicate(seed)) return seed;
        }
        throw new CheckException("no matching career seed found");
    }

    private static List<string> SeedItems(BotCareerSeed seed) => seed.Items.ToList();

    private static void Percent(int count, int total, int expected, string what)
    {
        float pct = 100f * count / total;
        Check.True(MathF.Abs(pct - expected) <= 6f,
                   $"{what} share {pct:F1}% is not near {expected}%");
    }
}
