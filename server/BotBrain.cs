using System.Numerics;
using System.Text.Json;

namespace VlalStrike.Server;

/// <summary>
/// Deterministic helpers shared by the bot brain. Nothing here touches
/// LiteNetLib or the room, so all of it is unit-testable.
/// </summary>
public static class BotBrain
{
    /// <summary>Stable 31-bit seed from a bot name and its pool index. Unlike
    /// string.GetHashCode it is identical in every process.</summary>
    public static int Seed(string name, int index)
    {
        unchecked
        {
            uint h = 2166136261u;
            for (int i = 0; i < name.Length; i++)
            {
                h ^= name[i];
                h *= 16777619u;
            }
            h ^= (uint)index;
            h *= 16777619u;
            h ^= h >> 13;
            h *= 0x5bd1e995u;
            h ^= h >> 15;
            return (int)(h & 0x7fffffffu);
        }
    }

    /// <summary>Stable 63-bit seed for values that include a token hash.</summary>
    public static long Seed64(string value)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < value.Length; i++)
            {
                h ^= value[i];
                h *= 1099511628211UL;
            }
            h ^= h >> 33;
            h *= 0xff51afd7ed558ccdUL;
            h ^= h >> 33;
            return (long)(h & 0x7fffffffffffffffUL);
        }
    }

    /// <summary>Numeric account key for the SPlayers trailer. The database id
    /// is a GUID string, so send a stable 31-bit hash; collisions are possible
    /// in theory but never used for authority.</summary>
    public static int AccountKey(string accountId)
    {
        if (string.IsNullOrEmpty(accountId)) return 0;
        unchecked
        {
            uint h = 2166136261u;
            for (int i = 0; i < accountId.Length; i++)
            {
                h ^= accountId[i];
                h *= 16777619u;
            }
            return (int)(h & 0x7fffffffu);
        }
    }

    /// <summary>Tiny deterministic PRNG (SplitMix64) so a seed always yields
    /// the same career and the same aim personality.</summary>
    public sealed class DetRandom
    {
        private ulong _state;
        public DetRandom(long seed) { _state = (ulong)seed + 0x9e3779b97f4a7c15UL; }
        public ulong NextULong()
        {
            unchecked
            {
                _state += 0x9e3779b97f4a7c15UL;
                ulong z = _state;
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                return z ^ (z >> 31);
            }
        }
        public double NextDouble() => (NextULong() >> 11) * (1.0 / 9007199254740992.0);
        public int Next(int maxExclusive) => maxExclusive <= 1 ? 0 : (int)(NextULong() % (ulong)maxExclusive);
        public float Signed(float amplitude) => ((float)NextDouble() * 2f - 1f) * amplitude;
    }
}

/// <summary>
/// All combat parameters of a bot, derived from its level. Every field is
/// monotonic in level so a stronger level is never worse at anything.
/// </summary>
public sealed class BotSkillProfile
{
    public int Level;
    public float AimSkill;
    /// <summary>Seconds between the enemy appearing and the first allowed shot.</summary>
    public float ReactionTime;
    /// <summary>Yaw turn rate, degrees per second. Pitch uses 0.78 of it.</summary>
    public float TurnRate;
    /// <summary>Multiplier on the per-frame aim jitter. Low level = larger.</summary>
    public float JitterMul;
    /// <summary>Base fire cone in degrees at 0 m.</summary>
    public float FireCone;
    public float FireConePerM;
    public bool BurstOn;
    public float BurstMin;
    public float BurstMax;
    public float PauseMin;
    public float PauseMax;
    /// <summary>0 = no recoil control, 0.9 = the muzzle is pulled back fast.</summary>
    public float RecoilComp;
    /// <summary>Longest continuous spray without a break, seconds.</summary>
    public float SprayHold;
    /// <summary>Gunshot hearing radius in metres. 0 disables hearing entirely.</summary>
    public float HearRadius;
    /// <summary>True when the bot may pre-aim a navmesh corner next to a sound.</summary>
    public bool HearAim;
    /// <summary>Half of the horizontal field of view, degrees.</summary>
    public float Fov;

    private static readonly int[] Levels = { 1, 10, 15, 20, 50, 100, 150 };

    private static readonly float[] Aim = { 0.30f, 0.42f, 0.55f, 0.60f, 0.74f, 0.90f, 0.96f };
    private static readonly float[] ReactMs = { 400f, 300f, 240f, 220f, 180f, 150f, 130f };
    private static readonly float[] Turn = { 200f, 260f, 340f, 380f, 470f, 540f, 600f };
    private static readonly float[] Jitter = { 1.60f, 1.60f, 1.40f, 1.15f, 1.15f, 1.00f, 0.85f };
    private static readonly float[] Cone = { 16f, 14f, 12f, 10f, 9f, 8f, 7f };
    private static readonly float[] ConePerM = { 0.30f, 0.28f, 0.22f, 0.20f, 0.16f, 0.12f, 0.10f };
    private static readonly float[] Spray = { 2.4f, 2.2f, 1.8f, 1.4f, 1.0f, 0.8f, 0.7f };
    private static readonly float[] BurstMinGrid = { 0.35f, 0.35f, 0.35f, 0.45f, 0.45f, 0.55f, 0.60f };
    private static readonly float[] BurstMaxGrid = { 0.60f, 0.60f, 0.60f, 0.80f, 0.80f, 0.95f, 1.00f };
    private static readonly float[] PauseMinGrid = { 0.05f, 0.05f, 0.08f, 0.10f, 0.12f, 0.15f, 0.18f };
    private static readonly float[] PauseMaxGrid = { 0.12f, 0.12f, 0.18f, 0.22f, 0.26f, 0.30f, 0.34f };
    private static readonly float[] Recoil = { 0f, 0f, 0.15f, 0.30f, 0.50f, 0.70f, 0.90f };
    private static readonly float[] Hear = { 0f, 0f, 20f, 45f, 45f, 60f, 200f };
    private static readonly float[] FovHalf = { 85f, 88f, 92f, 96f, 99f, 102f, 108f };

    /// <summary>Level 1..150 plus a seed that shifts the whole personality
    /// inside its tier band. The shift is constant across levels, so the
    /// result stays monotonic for one seed.</summary>
    public static BotSkillProfile FromLevel(int level, int seed)
    {
        level = Math.Clamp(level, 1, 150);
        BotBrain.DetRandom rng = new(seed ^ 0x51ed2701);

        float aim = Math.Clamp(Interp(level, Aim) + rng.Signed(0.010f), BandMin(level, 0.30f, 0.45f, 0.55f, 0.60f, 0.76f, 0.90f), BandMax(level, 0.42f, 0.55f, 0.60f, 0.74f, 0.88f, 0.96f));
        float react = Math.Clamp(Interp(level, ReactMs) / 1000f + rng.Signed(0.006f), BandMin(level, 0.300f, 0.240f, 0.220f, 0.180f, 0.150f, 0.130f), BandMax(level, 0.400f, 0.300f, 0.240f, 0.220f, 0.180f, 0.150f));
        float turn = Math.Clamp(Interp(level, Turn) + rng.Signed(4f), BandMin(level, 200f, 280f, 340f, 380f, 470f, 550f), BandMax(level, 260f, 340f, 370f, 470f, 540f, 600f));
        float jitter = Math.Clamp(Interp(level, Jitter) + rng.Signed(0.03f), BandMin(level, 1.55f, 1.35f, 1.20f, 1.10f, 0.95f, 0.80f), BandMax(level, 1.65f, 1.45f, 1.30f, 1.20f, 1.05f, 0.90f));
        // Always draw the offset: a conditional draw would shift every later
        // field for levels <= 10 and break monotonicity.
        float hearOffset = rng.Signed(2.5f);
        float hear = level > 10 ? Interp(level, Hear) + hearOffset : 0f;
        hear = Math.Clamp(hear, 0f, 250f);

        return new BotSkillProfile
        {
            Level = level,
            AimSkill = aim,
            ReactionTime = react,
            TurnRate = turn,
            JitterMul = jitter,
            FireCone = Math.Clamp(Interp(level, Cone) + rng.Signed(0.25f), Cone[^1] - 1f, Cone[0] + 1f),
            FireConePerM = Math.Clamp(Interp(level, ConePerM) + rng.Signed(0.008f), 0.08f, 0.32f),
            BurstOn = level >= 11,
            BurstMin = Math.Clamp(Interp(level, BurstMinGrid) + rng.Signed(0.02f), 0.20f, 0.80f),
            BurstMax = Math.Clamp(Interp(level, BurstMaxGrid) + rng.Signed(0.02f), 0.30f, 1.20f),
            PauseMin = Math.Clamp(Interp(level, PauseMinGrid) + rng.Signed(0.01f), 0.03f, 0.25f),
            PauseMax = Math.Clamp(Interp(level, PauseMaxGrid) + rng.Signed(0.01f), 0.06f, 0.45f),
            RecoilComp = Math.Clamp(Interp(level, Recoil) + rng.Signed(0.02f), 0f, 0.90f),
            SprayHold = Math.Clamp(Interp(level, Spray) + rng.Signed(0.05f), 0.5f, 3.0f),
            HearRadius = hear,
            HearAim = level >= 51,
            Fov = Math.Clamp(Interp(level, FovHalf) + rng.Signed(1f), 80f, 110f)
        };
    }

    private static float Interp(int level, float[] values)
    {
        if (level <= Levels[0]) return values[0];
        for (int i = 1; i < Levels.Length; i++)
        {
            if (level > Levels[i]) continue;
            float t = (level - Levels[i - 1]) / (float)(Levels[i] - Levels[i - 1]);
            return values[i - 1] + (values[i] - values[i - 1]) * t;
        }
        return values[^1];
    }

    // Tier bands from the spec. The values are ascending for increasing
    // fields and descending for decreasing ones; the band index is shared.
    private static int Tier(int level) =>
        level <= 10 ? 0 : level <= 15 ? 1 : level <= 19 ? 2 : level <= 50 ? 3 : level <= 99 ? 4 : 5;

    private static float BandMin(int level, float t0, float t1, float t2, float t3, float t4, float t5)
    {
        int t = Tier(level);
        return t switch { 0 => t0, 1 => t1, 2 => t2, 3 => t3, 4 => t4, _ => t5 };
    }

    private static float BandMax(int level, float t0, float t1, float t2, float t3, float t4, float t5)
    {
        int t = Tier(level);
        return t switch { 0 => t0, 1 => t1, 2 => t2, 3 => t3, 4 => t4, _ => t5 };
    }
}

/// <summary>Everything the server needs to create a believable "old" career
/// for a bot account, before the first spawn.</summary>
public sealed class BotCareerSeed
{
    public int Level;
    public long Xp;
    public long Currency;
    public long Gold;
    public int PrimaryId;
    public int PrimarySkin;
    public int PistolId;
    public int PistolSkin;
    public int PlayerSkin;
    public int Style;
    public string[] Items = Array.Empty<string>();
}

/// <summary>Level, money, inventory and the weapon loadout of one bot. Pure
/// data: the DB writer and the bot client both consume it.</summary>
public sealed class BotCareer
{
    public const int MaxLevel = 150;
    public const int XpPerLevel = 150;

    public int Level = 1;
    public long Xp;
    public long Currency;
    public long Gold;
    public int PrimaryId = Room.RifleId;
    public int PrimarySkin;
    public int PistolId = Room.PistolId;
    public int PistolSkin;
    public int PlayerSkin;
    /// <summary>0 aggressive, 1 balanced, 2 sniper.</summary>
    public int Style;
    public List<string> Items = new();
    public bool HasCharacterSkin => PlayerSkin > 0;

    public static long NeedForLevel(int level) => XpPerLevel + (long)XpPerLevel * Math.Clamp(level, 1, MaxLevel);

    /// <summary>Cumulative xp needed to stand at the start of a level.</summary>
    public static long XpForLevel(int level)
    {
        long total = 0;
        for (int l = 1; l < Math.Clamp(level, 1, MaxLevel); l++) total += NeedForLevel(l);
        return total;
    }

    /// <summary>Deterministic career seed from a stable identity. The server
    /// passes the bot token hash (which already contains name + pool index),
    /// so a restart or a reconnect never rerolls a bot.</summary>
    public static BotCareerSeed MakeSeed(long seed)
    {
        BotBrain.DetRandom rng = new(seed ^ 0x2c1b3c6d57e0a1f3L);
        double bucket = rng.NextDouble();
        int level;
        if (bucket < 0.15) level = 1 + rng.Next(13);          // 15%: 1-13
        else if (bucket < 0.40) level = 14 + rng.Next(12);    // 25%: 14-25
        else if (bucket < 0.70) level = 26 + rng.Next(35);    // 30%: 26-60
        else if (bucket < 0.90) level = 61 + rng.Next(40);    // 20%: 61-100
        else level = 101 + rng.Next(50);                      // 10%: 101-150
        level = Math.Clamp(level, 1, MaxLevel);

        long xp = XpForLevel(level) + (long)(rng.NextDouble() * NeedForLevel(level));
        long currency = XpPerLevel * (long)(level - 1)
                        + (long)(rng.NextDouble() * Math.Max(1L, 60L * (level - 1)));
        long gold = 5L * (level - 1);
        int style = rng.Next(3);

        HashSet<string> items = new(StringComparer.Ordinal);
        items.Add("weapon:" + Room.KnifeId);
        items.Add("weapon:" + Room.PistolId);

        int primary;
        if (level <= 13)
        {
            primary = Room.RifleId; // UMP-45
            items.Add("weapon:" + primary);
        }
        else if (level <= 19)
        {
            items.Add("weapon:1");   // AK-47
            items.Add("weapon:5");   // M4A1
            items.Add("weapon:9");   // Nova
            items.Add("weapon:25");  // SPAS-12
            items.Add("weapon:26");  // AA-12
            primary = style == 2 ? Pick(rng, 9, 25, 26) : style == 1 ? 5 : 1;
        }
        else
        {
            items.Add("weapon:1");
            items.Add("weapon:5");
            items.Add("weapon:9");
            items.Add("weapon:25");
            items.Add("weapon:26");
            items.Add("weapon:8");   // AWP
            items.Add("weapon:18");  // P90
            items.Add("weapon:13");  // USP-S
            items.Add("weapon:21");  // TEC-9
            items.Add("weapon:27");  // Five-seveN
            primary = style == 2 ? 8 : 18;
        }

        int pistol = level < 20 ? Room.PistolId : (style == 2 ? 13 : style == 1 ? 21 : 27);
        string? primarySkinItem = BotSkins.BuyWeaponSkin(primary, ref currency, rng);
        if (primarySkinItem != null) items.Add(primarySkinItem);
        string? pistolSkinItem = BotSkins.BuyWeaponSkin(pistol, ref currency, rng);
        if (pistolSkinItem != null) items.Add(pistolSkinItem);

        int playerSkin = 0;
        if (level >= 30)
        {
            (int id, bool goldPrice, int price) = BotSkins.BuyPlayerSkin(ref currency, ref gold, rng);
            if (id > 0)
            {
                playerSkin = id;
                items.Add("player_skin:" + id);
            }
        }

        return new BotCareerSeed
        {
            Level = level,
            Xp = Math.Max(0, xp),
            Currency = Math.Max(0, currency),
            Gold = Math.Max(0, gold),
            PrimaryId = primary,
            PrimarySkin = BotSkins.SkinFromItem(primarySkinItem),
            PistolId = pistol,
            PistolSkin = BotSkins.SkinFromItem(pistolSkinItem),
            PlayerSkin = playerSkin,
            Style = style,
            Items = items.OrderBy(s => s, StringComparer.Ordinal).ToArray()
        };
    }

    /// <summary>Build the loadout the bot actually plays with from what the
    /// server said it owns. Never returns a weapon outside the inventory.</summary>
    public static BotCareer FromServer(int level, long xp, long currency, long gold,
                                       IEnumerable<string> items, long seed)
    {
        level = Math.Clamp(level, 1, MaxLevel);
        BotCareer career = new()
        {
            Level = level,
            Xp = Math.Max(0, xp),
            Currency = Math.Max(0, currency),
            Gold = Math.Max(0, gold)
        };
        HashSet<string> owned = new(items, StringComparer.Ordinal);
        career.Items = owned.OrderBy(s => s, StringComparer.Ordinal).ToList();

        BotBrain.DetRandom rng = new(seed ^ 0x77aa11bb33cc55ddL);
        career.Style = rng.Next(3);

        int[] preferred = PreferredPrimaries(level, career.Style);
        career.PrimaryId = FirstOwned(owned, preferred, 2, Room.RifleId);
        career.PistolId = FirstOwned(owned, PreferredPistols(level, career.Style), 1, Room.PistolId);
        career.PrimarySkin = PickOwnedSkin(owned, career.PrimaryId, rng);
        career.PistolSkin = PickOwnedSkin(owned, career.PistolId, rng);
        career.PlayerSkin = level >= 30 ? PickOwnedPlayerSkin(owned, rng) : 0;
        return career;
    }

    private static int Pick(BotBrain.DetRandom rng, params int[] values) =>
        values[rng.Next(values.Length)];

    private static int[] PreferredPrimaries(int level, int style)
    {
        if (level <= 13) return new[] { Room.RifleId };
        if (level <= 19)
            return style == 2 ? new[] { 9, 25, 26, 1, 5 } : style == 1 ? new[] { 5, 1, 26 } : new[] { 1, 5, 26 };
        return style == 2 ? new[] { 8, 18, 1 } : new[] { 18, 8, 1 };
    }

    private static int[] PreferredPistols(int level, int style)
    {
        if (level < 20) return new[] { Room.PistolId };
        return style == 2 ? new[] { 13, 21, 27, Room.PistolId }
             : style == 1 ? new[] { 21, 13, 27, Room.PistolId }
             : new[] { 27, 21, 13, Room.PistolId };
    }

    private static int FirstOwned(HashSet<string> owned, int[] preferred, int slot, int fallback)
    {
        foreach (int id in preferred)
        {
            if (owned.Contains("weapon:" + id) && Weapons.FitsSlot(id, slot, out _)) return id;
        }
        foreach (string item in owned)
        {
            if (!item.StartsWith("weapon:", StringComparison.Ordinal)) continue;
            if (!int.TryParse(item.AsSpan("weapon:".Length), out int id)) continue;
            if (id == Room.KnifeId) continue;
            if (Weapons.FitsSlot(id, slot, out _)) return id;
        }
        return fallback;
    }

    private static int PickOwnedSkin(HashSet<string> owned, int weaponId, BotBrain.DetRandom rng)
    {
        List<int> skins = new();
        string prefix = "weapon_skin:" + weaponId + ":";
        foreach (string item in owned)
        {
            if (!item.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (int.TryParse(item.AsSpan(prefix.Length), out int skin) && BotSkins.IsValid(weaponId, skin))
                skins.Add(skin);
        }
        if (skins.Count == 0) return 0;
        skins.Sort();
        return skins[rng.Next(skins.Count)];
    }

    private static int PickOwnedPlayerSkin(HashSet<string> owned, BotBrain.DetRandom rng)
    {
        List<int> skins = new();
        foreach (string item in owned)
        {
            if (!item.StartsWith("player_skin:", StringComparison.Ordinal)) continue;
            if (int.TryParse(item.AsSpan("player_skin:".Length), out int id) && id > 0) skins.Add(id);
        }
        if (skins.Count == 0) return 0;
        skins.Sort();
        return skins[rng.Next(skins.Count)];
    }
}

/// <summary>Match-scoped bot memory. The full habit implementation lands in
/// the next stage; the structure and the reset rules live here already.</summary>
public sealed class BotMemory
{
    public sealed class Enemy
    {
        public Vector3 LastPos;
        public float LastSeenAt = -100f;
        public float LastHeardAt = -100f;
        public float LastDeathAt = -100f;
        public int Seen;
        public int Heard;
        public int Deaths;
    }

    public sealed class Habit
    {
        public string Name = "";
        public float LastSeenAt = -100f;
        public int Visits;
        /// <summary>Navmesh node id -> weight.</summary>
        public readonly Dictionary<int, float> Nodes = new();
    }

    public readonly Dictionary<int, Enemy> Enemies = new();
    public readonly Dictionary<string, Habit> Habits = new(StringComparer.OrdinalIgnoreCase);
    public string LastReset = "";
    public int ResetCount;

    public Enemy Remember(int id, Vector3 pos, float now, bool heard = false)
    {
        if (!Enemies.TryGetValue(id, out Enemy? enemy))
        {
            enemy = new Enemy();
            Enemies[id] = enemy;
        }
        enemy.LastPos = pos;
        if (heard) { enemy.LastHeardAt = now; enemy.Heard++; }
        else { enemy.LastSeenAt = now; enemy.Seen++; }
        return enemy;
    }

    public void RecordDeath(int id, Vector3 pos, float now)
    {
        Enemy enemy = Remember(id, pos, now);
        enemy.LastDeathAt = now;
        enemy.Deaths++;
    }

    public Habit? RememberHabit(string name, int node, float now)
    {
        if (string.IsNullOrEmpty(name) || node < 0) return null;
        if (!Habits.TryGetValue(name, out Habit? habit))
        {
            habit = new Habit { Name = name };
            Habits[name] = habit;
        }
        habit.LastSeenAt = now;
        habit.Visits++;
        habit.Nodes.TryGetValue(node, out float weight);
        habit.Nodes[node] = weight + 1f;
        return habit;
    }

    public float HabitWeight(string name, int node)
    {
        if (!Habits.TryGetValue(name, out Habit? habit)) return 0f;
        return habit.Nodes.TryGetValue(node, out float weight) ? weight : 0f;
    }

    public void Reset(string reason)
    {
        Enemies.Clear();
        Habits.Clear();
        LastReset = reason;
        ResetCount++;
    }
}

/// <summary>Optional skin catalogue, loaded from docs/persona/skins-608.json.
/// Missing file is handled by allowing only the Standard skin (0); the bot
/// never sends a skin id the client does not know.</summary>
public static class BotSkins
{
    public sealed record WeaponSkin(int SkinId, string Name, int Price);
    public sealed record PlayerSkin(int Id, string Name, bool GoldPrice, int Price);

    private static readonly object Sync = new();
    private static bool _loaded;
    private static readonly Dictionary<int, List<WeaponSkin>> WeaponSkins = new();
    private static readonly List<PlayerSkin> PlayerSkins = new();

    public static string? PathOverride;

    public static bool IsValid(int weaponId, int skinId)
    {
        if (skinId == 0) return true;
        EnsureLoaded();
        if (WeaponSkins.Count == 0) return false;
        return WeaponSkins.TryGetValue(weaponId, out List<WeaponSkin>? list) &&
               list.Exists(s => s.SkinId == skinId);
    }

    public static IReadOnlyList<WeaponSkin> ForWeapon(int weaponId)
    {
        EnsureLoaded();
        return WeaponSkins.TryGetValue(weaponId, out List<WeaponSkin>? list)
            ? list
            : Array.Empty<WeaponSkin>();
    }

    public static int SkinFromItem(string? item)
    {
        if (item == null) return 0;
        int last = item.LastIndexOf(':');
        return last >= 0 && int.TryParse(item.AsSpan(last + 1), out int skin) ? skin : 0;
    }

    public static string? BuyWeaponSkin(int weaponId, ref long currency, BotBrain.DetRandom rng)
    {
        EnsureLoaded();
        if (!WeaponSkins.TryGetValue(weaponId, out List<WeaponSkin>? list) || list.Count == 0) return null;
        long budget = currency;
        List<WeaponSkin> affordable = list.FindAll(s => s.SkinId > 0 && s.Price <= budget);
        if (affordable.Count == 0)
        {
            WeaponSkin free = list.Find(s => s.SkinId > 0 && s.Price == 0);
            if (free == null) return null;
            affordable.Add(free);
        }
        WeaponSkin pick = affordable[rng.Next(affordable.Count)];
        currency = Math.Max(0, currency - pick.Price);
        return "weapon_skin:" + weaponId + ":" + pick.SkinId;
    }

    public static (int Id, bool GoldPrice, int Price) BuyPlayerSkin(ref long currency, ref long gold, BotBrain.DetRandom rng)
    {
        EnsureLoaded();
        long ccy = currency;
        long gl = gold;
        List<PlayerSkin> affordable = PlayerSkins.FindAll(s =>
            s.Id > 0 && (s.GoldPrice ? s.Price <= gl : s.Price <= ccy));
        if (affordable.Count == 0) return (0, false, 0);
        PlayerSkin pick = affordable[rng.Next(affordable.Count)];
        if (pick.GoldPrice) gold = Math.Max(0, gold - pick.Price);
        else currency = Math.Max(0, currency - pick.Price);
        return (pick.Id, pick.GoldPrice, pick.Price);
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Sync)
        {
            if (_loaded) return;
            _loaded = true;
            string? path = FindFile();
            if (path == null) return;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("weapon_skins", out JsonElement weapons))
                {
                    foreach (JsonProperty weapon in weapons.EnumerateObject())
                    {
                        if (!int.TryParse(weapon.Name, out int weaponId)) continue;
                        List<WeaponSkin> list = new();
                        foreach (JsonElement skin in weapon.Value.EnumerateArray())
                        {
                            int id = skin.TryGetProperty("SkinID", out JsonElement sid) ? sid.GetInt32() : 0;
                            string name = skin.TryGetProperty("SkinName", out JsonElement sn) ? sn.GetString() ?? "" : "";
                            int price = skin.TryGetProperty("Price", out JsonElement pr) ? pr.GetInt32() : 0;
                            list.Add(new WeaponSkin(id, name, price));
                        }
                        WeaponSkins[weaponId] = list;
                    }
                }
                if (root.TryGetProperty("player_skins", out JsonElement players))
                {
                    foreach (JsonElement skin in players.EnumerateArray())
                    {
                        int id = skin.TryGetProperty("ID", out JsonElement sid) ? sid.GetInt32() : 0;
                        string name = skin.TryGetProperty("Name", out JsonElement sn) ? sn.GetString() ?? "" : "";
                        bool gold = (skin.TryGetProperty("PriceType", out JsonElement pt) ? pt.GetInt32() : 0) == 1;
                        int price = skin.TryGetProperty("Price", out JsonElement pr) ? pr.GetInt32() : 0;
                        PlayerSkins.Add(new PlayerSkin(id, name, gold, price));
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("bot skins: failed to read " + path + ": " + ex.Message);
                WeaponSkins.Clear();
                PlayerSkins.Clear();
            }
        }
    }

    private static string? FindFile()
    {
        if (!string.IsNullOrEmpty(PathOverride) && File.Exists(PathOverride)) return PathOverride;
        string[] candidates =
        {
            Path.Combine(Directory.GetCurrentDirectory(), "docs", "persona", "skins-608.json"),
            Path.Combine(AppContext.BaseDirectory, "docs", "persona", "skins-608.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "docs", "persona", "skins-608.json"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "docs", "persona", "skins-608.json")
        };
        foreach (string path in candidates)
            if (File.Exists(path)) return Path.GetFullPath(path);
        return null;
    }
}
