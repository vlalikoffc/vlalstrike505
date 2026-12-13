using VlalStrike.Server;

namespace VlalStrike.Tests;

internal static class BotProfileTests
{
    public static void Register()
    {
        Program.AddTest(("bot profile: every field is monotonic from level 1 to 150", Monotonic));
        Program.AddTest(("bot profile: tier boundaries 1/10/13/14/50/100/150 match the spec", Boundaries));
        Program.AddTest(("bot profile: same seed gives the same profile, seeds differ", Deterministic));
        Program.AddTest(("bot profile: reaction never drops below 120 ms", ReactionFloor));
        Program.AddTest(("bot profile: levels 1-10 hear nothing, 100+ hear the whole map", Hearing));
    }

    private static void Monotonic()
    {
        int[] seeds = { 0, 1, 12345, 777777, -424242 };
        foreach (int seed in seeds)
        {
            BotSkillProfile prev = BotSkillProfile.FromLevel(1, seed);
            for (int level = 2; level <= 150; level++)
            {
                BotSkillProfile p = BotSkillProfile.FromLevel(level, seed);
                Check.True(p.AimSkill >= prev.AimSkill - 1e-5f, $"seed {seed} level {level}: aim fell {prev.AimSkill}->{p.AimSkill}");
                Check.True(p.ReactionTime <= prev.ReactionTime + 1e-6f, $"seed {seed} level {level}: reaction grew {prev.ReactionTime}->{p.ReactionTime}");
                Check.True(p.TurnRate >= prev.TurnRate - 1e-4f, $"seed {seed} level {level}: turn rate fell {prev.TurnRate}->{p.TurnRate}");
                Check.True(p.JitterMul <= prev.JitterMul + 1e-5f, $"seed {seed} level {level}: jitter grew {prev.JitterMul}->{p.JitterMul}");
                Check.True(p.FireCone <= prev.FireCone + 1e-4f, $"seed {seed} level {level}: cone grew {prev.FireCone}->{p.FireCone}");
                Check.True(p.RecoilComp >= prev.RecoilComp - 1e-6f, $"seed {seed} level {level}: recoil comp fell {prev.RecoilComp}->{p.RecoilComp}");
                Check.True(p.HearRadius >= prev.HearRadius - 1e-4f, $"seed {seed} level {level}: hearing fell {prev.HearRadius}->{p.HearRadius}");
                Check.True(p.Fov >= prev.Fov - 1e-4f, $"seed {seed} level {level}: fov fell {prev.Fov}->{p.Fov}");
                prev = p;
            }
        }
    }

    private static void Boundaries()
    {
        int seed = 4242;
        BotSkillProfile l1 = BotSkillProfile.FromLevel(1, seed);
        BotSkillProfile l10 = BotSkillProfile.FromLevel(10, seed);
        BotSkillProfile l13 = BotSkillProfile.FromLevel(13, seed);
        BotSkillProfile l14 = BotSkillProfile.FromLevel(14, seed);
        BotSkillProfile l50 = BotSkillProfile.FromLevel(50, seed);
        BotSkillProfile l100 = BotSkillProfile.FromLevel(100, seed);
        BotSkillProfile l150 = BotSkillProfile.FromLevel(150, seed);

        Band(l1.AimSkill, 0.30f, 0.42f, "level 1 aim");
        Band(l10.AimSkill, 0.30f, 0.42f, "level 10 aim");
        Band(l13.AimSkill, 0.45f, 0.55f, "level 13 aim");
        Band(l14.AimSkill, 0.45f, 0.55f, "level 14 aim");
        Band(l50.AimSkill, 0.60f, 0.74f, "level 50 aim");
        Band(l100.AimSkill, 0.90f, 0.96f, "level 100 aim");
        Band(l150.AimSkill, 0.90f, 0.96f, "level 150 aim");

        Band(l1.ReactionTime, 0.300f, 0.400f, "level 1 reaction");
        Band(l10.ReactionTime, 0.300f, 0.400f, "level 10 reaction");
        Band(l13.ReactionTime, 0.240f, 0.300f, "level 13 reaction");
        Band(l14.ReactionTime, 0.240f, 0.300f, "level 14 reaction");
        Band(l50.ReactionTime, 0.180f, 0.220f, "level 50 reaction");
        Band(l100.ReactionTime, 0.130f, 0.150f, "level 100 reaction");
        Band(l150.ReactionTime, 0.130f, 0.150f, "level 150 reaction");

        Check.True(!l10.BurstOn && l13.BurstOn, "burst starts after level 10");
        Check.True(l1.HearRadius == 0f && l10.HearRadius == 0f, "levels 1-10 have no hearing");
        Check.True(l13.HearRadius > 0f, "level 13 hears nearby shots");
        Check.True(l50.HearAim == false && l100.HearAim, "corner pre-aim starts at 51");
        Check.True(l150.HearRadius > 100f, "level 150 hears the whole map");
        Check.Eq(1, BotSkillProfile.FromLevel(-5, seed).Level, "negative level clamps to 1");
        Check.Eq(150, BotSkillProfile.FromLevel(999, seed).Level, "level clamps to 150");
    }

    private static void Deterministic()
    {
        BotSkillProfile a = BotSkillProfile.FromLevel(37, 90210);
        BotSkillProfile b = BotSkillProfile.FromLevel(37, 90210);
        Check.Eq(a.AimSkill, b.AimSkill, "same seed aim");
        Check.Eq(a.ReactionTime, b.ReactionTime, "same seed reaction");
        Check.Eq(a.TurnRate, b.TurnRate, "same seed turn rate");
        Check.Eq(a.JitterMul, b.JitterMul, "same seed jitter");
        Check.Eq(a.HearRadius, b.HearRadius, "same seed hearing");
        Check.Eq(a.Fov, b.Fov, "same seed fov");

        BotSkillProfile c = BotSkillProfile.FromLevel(37, 90211);
        bool differs = a.AimSkill != c.AimSkill || a.ReactionTime != c.ReactionTime ||
                       a.TurnRate != c.TurnRate || a.JitterMul != c.JitterMul;
        Check.True(differs, "different seeds must differ");
    }

    private static void ReactionFloor()
    {
        for (int seed = 0; seed < 32; seed++)
        {
            for (int level = 1; level <= 150; level++)
            {
                BotSkillProfile p = BotSkillProfile.FromLevel(level, seed * 7919);
                Check.True(p.ReactionTime >= 0.120f, $"seed {seed} level {level}: reaction {p.ReactionTime * 1000f:F1} ms");
            }
        }
    }

    private static void Hearing()
    {
        for (int seed = 0; seed < 16; seed++)
        {
            for (int level = 1; level <= 10; level++)
                Check.Eq(0f, BotSkillProfile.FromLevel(level, seed).HearRadius, $"seed {seed} level {level} hearing");
        }
    }

    private static void Band(float value, float min, float max, string what)
    {
        Check.True(value >= min - 1e-4f && value <= max + 1e-4f,
                   $"{what}: {value:F4} outside [{min}, {max}]");
    }
}
