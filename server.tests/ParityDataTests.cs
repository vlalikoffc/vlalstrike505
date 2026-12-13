using System.Text.Json;
using Microsoft.Data.Sqlite;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// Паритет данных с клиентом 5.0.5 (фаза F1).
///
/// Эталон — server.tests/parity/client-505.json, дамп, сгенерированный
/// tools/gen_parity505.py прямо из client/Assets/Resources/others/GameSettings.asset,
/// SceneManager.txt и Levels/Menu.unity. Руками дамп не правится, поэтому тест
/// падает и на забытом id, и на лишнем id, и на расхождении имени/класса/цены.
///
/// Тесты поведения, а не реализации: игрок увидит в магазине/на табло именно
/// эти имена и цены, а сервер отвергнет всё, чего в клиенте нет.
/// </summary>
internal static class ParityDataTests
{
    private static JsonDocument OpenDump()
    {
        string path = Path.Combine(Program.RepoRoot, "server.tests", "parity", "client-505.json");
        if (!File.Exists(path))
            throw new CheckException("parity dump is missing: " + path +
                                     " (run tools/gen_parity505.py)");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    public static void Register()
    {
        Program.AddTest(("parity: 46 weapons match the client dump (id, name, class)", WeaponsMatch));
        Program.AddTest(("parity: a weapon id still fits the client byte (<= 255)", WeaponIdsFitByte));
        Program.AddTest(("parity: 588 weapon skins match the client dump", SkinsMatch));
        Program.AddTest(("parity: 27 character skins (3 slots x 9) match the client dump", PlayerSkinsMatch));
        Program.AddTest(("parity: 45 stickers match the client dump", StickersMatch));
        Program.AddTest(("parity: 8 cases match the client dump (price, chances, money flag)", CasesMatch));
        Program.AddTest(("parity: 20 modes and 66 maps match the client dump, 13 is rejected", ModesMatch));
        Program.AddTest(("parity: shop tiers stay data, combat plays the base row", TiersAreDataOnly));
        Program.AddTest(("db: clan migrates into an old database and follows the nick rule", ClanColumn));
        Program.AddTest(("db: weapon_stats counts FireStat kills per weapon and skin", WeaponStatsTable));
    }

    // ------------------------------------------------------------- weapons

    private static void WeaponsMatch()
    {
        using JsonDocument dump = OpenDump();
        JsonElement weapons = dump.RootElement.GetProperty("weapons");

        Check.Eq(46, weapons.GetArrayLength(), "the client 5.0.5 table has 46 weapons");
        Check.Eq(46, Weapons.All.Length, "the server table has 46 weapons");

        HashSet<int> expected = new();
        foreach (JsonElement row in weapons.EnumerateArray())
        {
            int id = row.GetProperty("id").GetInt32();
            string name = row.GetProperty("name").GetString()!;
            string cls = row.GetProperty("class").GetString()!;
            expected.Add(id);

            Check.True(Weapons.TryGet(id, out WeaponInfo info), $"weapon id {id} ({name}) exists on the server");
            Check.Eq(name, info.Name, $"weapon {id} name");
            Check.Eq(cls, info.Class.ToString(), $"weapon {id} ({name}) class");
        }

        // No extra id: a server row the client cannot select would be a ghost.
        foreach (WeaponInfo info in Weapons.All)
            Check.True(expected.Contains(info.Id), $"server weapon {info.Id} ({info.Name}) is in the client dump");
        Check.Eq(46, Weapons.All.Select(w => w.Id).Distinct().Count(), "every weapon id is unique");
        Check.Eq(46, Weapons.All.Max(w => w.Id), "ids run 1..46");
        Check.Eq(1, Weapons.All.Min(w => w.Id), "ids start at 1");
    }

    private static void WeaponIdsFitByte()
    {
        // The client sends a weapon id as a byte (PhotonSetWeapon), so a 256th
        // weapon would silently become weapon 0 on the wire.
        foreach (WeaponInfo info in Weapons.All)
        {
            Check.True(info.Id >= 1 && info.Id <= byte.MaxValue,
                $"weapon {info.Id} ({info.Name}) fits the client byte");
        }
    }

    // -------------------------------------------------------------- skins

    private static void SkinsMatch()
    {
        using JsonDocument dump = OpenDump();
        JsonElement skins = dump.RootElement.GetProperty("skins");

        Check.Eq(588, skins.GetArrayLength(), "the client shop lists 588 weapon skins");

        int total = 0;
        foreach (JsonElement row in skins.EnumerateArray())
        {
            int weaponId = row.GetProperty("weaponId").GetInt32();
            int skinId = row.GetProperty("skinId").GetInt32();
            string name = row.GetProperty("name").GetString()!;
            int quality = row.GetProperty("quality").GetInt32();
            int price = row.GetProperty("price").GetInt32();
            total++;

            Check.True(WeaponSkins.TryGet(weaponId, skinId, out WeaponSkin skin),
                $"weapon {weaponId} skin {skinId} ({name}) exists on the server");
            Check.Eq(name, skin.Name, $"weapon {weaponId} skin {skinId} name");
            Check.Eq((SkinQuality)quality, skin.Quality, $"weapon {weaponId} skin {skinId} quality");
            Check.Eq(price, skin.Price, $"weapon {weaponId} skin {skinId} ({name}) price");
        }

        int serverTotal = 0;
        foreach (WeaponInfo info in Weapons.All)
        {
            int count = WeaponSkins.For(info.Id).Count;
            serverTotal += count;
            foreach (WeaponSkin skin in WeaponSkins.For(info.Id))
            {
                Check.True(skins.EnumerateArray().Any(row =>
                        row.GetProperty("weaponId").GetInt32() == info.Id &&
                        row.GetProperty("skinId").GetInt32() == skin.Id),
                    $"server skin {info.Id}/{skin.Id} ({skin.Name}) is in the client dump");
            }
        }
        Check.Eq(588, serverTotal, "the server catalogue has the same 588 skins");
        Check.Eq(0, WeaponSkins.For(17).Count, "Zombie (17) has no skins, as in the client");
        Check.Eq(0, WeaponSkins.For(46).Count, "Box (46) has no skins, as in the client");
        Check.Eq(0, WeaponSkins.For(999).Count, "an unknown weapon has no skins");
    }

    private static void PlayerSkinsMatch()
    {
        using JsonDocument dump = OpenDump();
        JsonElement skins = dump.RootElement.GetProperty("playerSkins");

        Check.Eq(99, skins.GetProperty("zombieId").GetInt32(), "99 is the zombie look");
        Check.Eq(99, (int)PlayerSkins.ZombieSkinId, "the server knows the zombie id");
        Check.Eq(9, PlayerSkins.OptionsPerSlot, "9 options per slot");

        foreach ((string key, PlayerSkinSlot slot) in new[]
                 {
                     ("head", PlayerSkinSlot.Head),
                     ("body", PlayerSkinSlot.Body),
                     ("legs", PlayerSkinSlot.Legs)
                 })
        {
            JsonElement json = skins.GetProperty(key);
            Check.Eq(9, json.GetArrayLength(), key + " lists 9 options");
            Check.Eq(9, PlayerSkins.For(slot).Count, key + " has 9 server options");
            foreach (JsonElement option in json.EnumerateArray())
            {
                int id = option.GetProperty("id").GetInt32();
                int price = option.GetProperty("price").GetInt32();
                string currency = option.GetProperty("currency").GetString()!;
                Check.True(PlayerSkins.TryGet(slot, id, out PlayerSkinOption server),
                    $"{key} option {id} exists on the server");
                Check.Eq(price, server.Price, $"{key} option {id} price");
                Check.Eq(currency, server.Currency.ToString(), $"{key} option {id} currency");
            }
        }
    }

    // ------------------------------------------------------------ stickers

    private static void StickersMatch()
    {
        using JsonDocument dump = OpenDump();
        JsonElement stickers = dump.RootElement.GetProperty("stickers");

        Check.Eq(45, stickers.GetArrayLength(), "the client has 45 stickers");
        Check.Eq(45, Stickers.All.Length, "the server has 45 stickers");

        foreach (JsonElement row in stickers.EnumerateArray())
        {
            int id = row.GetProperty("id").GetInt32();
            string name = row.GetProperty("name").GetString()!;
            int quality = row.GetProperty("quality").GetInt32();
            Check.True(Stickers.TryGet(id, out StickerInfo info), $"sticker {id} ({name}) exists on the server");
            Check.Eq(name, info.Name, $"sticker {id} name");
            Check.Eq(quality, info.Quality, $"sticker {id} ({name}) quality");
        }
        Check.Eq(0, Stickers.All.Min(s => s.Id), "sticker ids start at 0");
        Check.True(!Stickers.TryGet(45, out _), "sticker 45 does not exist");
    }

    // --------------------------------------------------------------- cases

    private static void CasesMatch()
    {
        using JsonDocument dump = OpenDump();
        JsonElement cases = dump.RootElement.GetProperty("cases");

        Check.Eq(8, cases.GetArrayLength(), "the client has 8 cases");
        Check.Eq(8, Cases.All.Length, "the server has 8 cases");
        Check.Eq(5, Cases.All.Count(c => c.Kind == CaseKind.Skin), "5 skin cases");
        Check.Eq(3, Cases.All.Count(c => c.Kind == CaseKind.Sticker), "3 sticker cases");

        foreach (JsonElement row in cases.EnumerateArray())
        {
            int index = row.GetProperty("index").GetInt32();
            string kind = row.GetProperty("kind").GetString()!;
            string name = row.GetProperty("name").GetString()!;
            int price = row.GetProperty("price").GetInt32();
            bool money = row.GetProperty("canGiveMoney").GetBoolean();
            JsonElement chances = row.GetProperty("chances");

            CaseKind caseKind = kind == "Skin" ? CaseKind.Skin : CaseKind.Sticker;
            Check.True(Cases.TryGet(caseKind, index, out CaseInfo info),
                $"{kind}/{name} index {index} exists on the server");
            Check.Eq(name, info.Name, $"{kind}/{name} case name");
            Check.Eq(price, info.Price, $"{kind}/{name} case price in Gold");
            Check.Eq(money, info.CanGiveMoney, $"{kind}/{name} can give Money");
            Check.Eq(chances.GetProperty("normal").GetInt32(), info.Chances.Normal, $"{kind}/{name} Normal");
            Check.Eq(chances.GetProperty("basic").GetInt32(), info.Chances.Basic, $"{kind}/{name} Basic");
            Check.Eq(chances.GetProperty("professional").GetInt32(), info.Chances.Professional,
                $"{kind}/{name} Professional");
            Check.Eq(chances.GetProperty("legendary").GetInt32(), info.Chances.Legendary, $"{kind}/{name} Legendary");
            Check.Eq(chances.GetProperty("fireStat").GetInt32(), info.Chances.FireStat, $"{kind}/{name} FireStat");
            Check.Eq(chances.GetProperty("secretWeapon").GetInt32(), info.Chances.SecretWeapon,
                $"{kind}/{name} SecretWeapon");
            // The shipped numbers are not normalised to 100 (Free 50, Professional
            // 105, Legendary 110, Secret 120), so the sums are pinned as they are
            // instead of pretending they add up: the wheel code does not even read
            // these fields in 5.0.5.
            int[] assetSums = { 50, 100, 105, 110, 120, 100, 100, 100 };
            Check.Eq(assetSums[index - 1], info.Chances.Sum, $"{kind}/{name} chance sum as in the asset");
            Check.True(info.Price >= 0, $"{kind}/{name} price is not negative");
        }

        Check.True(Cases.TryGet(CaseKind.Skin, 5, out CaseInfo secret), "the 5th skin case is Secret");
        Check.Eq(2, secret.Chances.SecretWeapon, "Secret is the only case with secret weapons");
        Check.True(Cases.All.Single(c => c.Name == "Free").CanGiveMoney, "only Free can give Money");
    }

    // --------------------------------------------------------------- modes

    private static void ModesMatch()
    {
        using JsonDocument dump = OpenDump();
        JsonElement modes = dump.RootElement.GetProperty("modes");

        Check.Eq(20, modes.GetArrayLength(), "the client 5.0.5 has 20 game modes");
        Check.Eq(20, GameModes.All.Length, "the server table has 20 game modes");

        foreach (JsonElement row in modes.EnumerateArray())
        {
            int id = row.GetProperty("id").GetInt32();
            string name = row.GetProperty("name").GetString()!;
            Check.True(GameModes.TryGet((byte)id, out GameModeInfo info), $"mode {id} ({name}) exists on the server");
            Check.Eq(name, info.Name, $"mode {id} name");
            Check.Eq((GameMode)id, info.Mode, $"mode {id} enum value");
            Check.Eq(name, info.Mode.ToString(), $"mode {id} is the client enum member");

            JsonElement maps = row.GetProperty("maps");
            Check.Eq(maps.GetArrayLength(), info.Maps.Length, $"{name} map count");
            int i = 0;
            foreach (JsonElement map in maps.EnumerateArray())
            {
                Check.Eq(map.GetString(), info.Maps[i], $"{name} map #{i}");
                i++;
            }
        }

        Check.True(!GameModes.TryGet(13, out _), "mode 13 (the removed Murder) is rejected");
        Check.Eq(13, (int)GameModes.RejectedId, "the rejected slot is 13");
        Check.True(GameModes.IsPlayable(17), "BuildBattle 17 is playable (B-09)");
        Check.True(GameModes.IsPlayable(20), "Meeting 20 is playable (B-09)");
        Check.True(GameModes.IsPlayable(12), "Only is 12, not the 3.7.0 15");
        Check.Eq("Only", ((GameMode)12).ToString(), "id 12 is Only");
        Check.Eq("Surf", ((GameMode)15).ToString(), "id 15 is Surf");
        Check.Eq("Juggernaut", ((GameMode)14).ToString(), "id 14 is Juggernaut");
        Check.True(!GameModes.TryGet(21, out _), "id 21 is not a mode");

        JsonElement mapList = dump.RootElement.GetProperty("maps");
        Check.Eq(66, mapList.GetArrayLength(), "the client lists 66 unique maps");
        Check.Eq(66, GameModes.Maps.Length, "the server lists 66 unique maps");
        Check.Eq(66, GameModes.Maps.Distinct(StringComparer.Ordinal).Count(), "server maps are unique");
        foreach (JsonElement map in mapList.EnumerateArray())
            Check.True(GameModes.Maps.Contains(map.GetString()!), "server map list holds " + map.GetString());
    }

    // --------------------------------------------------------------- tiers

    private static void TiersAreDataOnly()
    {
        // 5.0.5 never reads WeaponStoreData.Upgrades: PlayerWeapons.UpdateWeaponData
        // uses the base WeaponData, so combat must not apply a tier either.
        using Arena a = new();
        Player p = a.P;
        p.WeaponIds[2] = 1; // AK-47

        Check.True(Weapons.TryGet(1, out WeaponInfo ak), "AK-47 is in the table");
        Check.True(ak.HasUpgrades, "AK still carries the client shop tiers as data");
        Check.Eq(3, ak.MaxLevel, "AK has 3 tiers in the asset");

        WeaponInfo combat = Room.WeaponFor(p, 2);
        Check.Eq(30, combat.Mag, "combat uses the base 30-round AK magazine, not the 33-round tier");
        Check.Near(0.095f, combat.Interval, 1e-6f, "combat uses the base AK FireRate");
        Check.Eq(70, combat.DamageFace, "combat uses the base AK face damage, not 72");
        Check.Eq(44, combat.DamageBody, "combat uses the base AK body damage");
        Check.Near(0.022f, combat.Mass, 1e-6f, "combat uses the base AK mass");

        WeaponInfo tier = Weapons.For(1, 1);
        Check.Eq(33, tier.Mag, "the tier row really is different (33 rounds at L1)");
        Check.True(tier.Mag != combat.Mag, "the tier is not what combat plays");

        // Same for every weapon with tiers: TryGet(id) is the combat row, so it
        // must equal the raw table row whatever level the shop would show.
        foreach (WeaponInfo info in Weapons.All)
        {
            Check.True(Weapons.TryGet(info.Id, out WeaponInfo baseRow), $"{info.Name} base row");
            Check.Eq(info.Mag, baseRow.Mag, $"{info.Name} base magazine");
            Check.Near(info.Interval, baseRow.Interval, 1e-9f, $"{info.Name} base FireRate");
        }

        // Spawn loadout comes from the same base row.
        Player fresh = a.AddDummy(7);
        fresh.WeaponIds[2] = 1;
        Room.WeaponState state = a.Room.GetWeaponState(fresh);
        Check.Eq(30, state.MagMax, "the weapon state reports the base magazine");
    }

    // ------------------------------------------------------------------ db

    private static string TempDb(string tag)
    {
        Directory.CreateDirectory(Program.TempRoot);
        return Path.Combine(Program.TempRoot, "parity-" + tag + "-" + Environment.ProcessId + ".db");
    }

    private static void ClanColumn()
    {
        string path = TempDb("clan");
        if (File.Exists(path)) File.Delete(path);

        // A 5.0.4-era database: accounts without clan, one real player inside.
        using (SqliteConnection old = new("Data Source=" + path))
        {
            old.Open();
            using SqliteCommand cmd = old.CreateCommand();
            cmd.CommandText = @"
CREATE TABLE accounts (
    id TEXT PRIMARY KEY, token_hash TEXT, name TEXT NOT NULL DEFAULT '',
    currency INTEGER NOT NULL DEFAULT 0, xp INTEGER NOT NULL DEFAULT 0,
    level INTEGER NOT NULL DEFAULT 1, kills INTEGER NOT NULL DEFAULT 0,
    deaths INTEGER NOT NULL DEFAULT 0, headshots INTEGER NOT NULL DEFAULT 0,
    gold INTEGER NOT NULL DEFAULT 0, created INTEGER NOT NULL, last_seen INTEGER NOT NULL);
INSERT INTO accounts (id, name, currency, created, last_seen)
VALUES ('acc1', 'Vlal', 777, 1, 1);";
            cmd.ExecuteNonQuery();
        }

        Db db = new(path); // migration must run here
        Profile? profile = db.GetById("acc1");
        Check.True(profile != null, "the old account survives the migration");
        Check.Eq("Vlal", profile!.Name, "the migration keeps the nick");
        Check.Eq(777L, profile.Currency, "the migration keeps the currency");
        Check.Eq("", profile.Clan, "a migrated account starts without a clan");

        Check.True(db.SetClan("acc1", "VLAL"), "a short clan is accepted");
        Check.Eq("VLAL", db.GetById("acc1")!.Clan, "the clan is stored");

        Check.True(!db.SetClan("acc1", new string('x', NameRules.MaxLength + 1)),
            "a clan longer than the nick limit is refused");
        Check.Eq("VLAL", db.GetById("acc1")!.Clan, "the refused clan changed nothing");

        Check.True(db.SetClan("acc1", ""), "an empty clan clears the tag");
        Check.Eq("", db.GetById("acc1")!.Clan, "the clan is cleared");

        // Re-opening the same file must not fail (EnsureColumn is idempotent).
        Db again = new(path);
        Check.Eq("", again.GetById("acc1")!.Clan, "a reopened database still has the clan column");
    }

    private static void WeaponStatsTable()
    {
        string path = TempDb("stats");
        if (File.Exists(path)) File.Delete(path);
        Db db = new(path);
        Profile profile = db.GetOrCreateByToken(NameRules.Sha256Hex("parity-stats"));
        string account = profile.AccountId;

        Check.Eq(0L, db.GetWeaponKills(account, 1, 0), "a new account has no FireStat kills");
        db.AddWeaponKills(account, 1, 5);
        db.AddWeaponKills(account, 1, 5);
        Check.Eq(2L, db.GetWeaponKills(account, 1, 5), "kills accumulate for one weapon/skin pair");
        Check.Eq(0L, db.GetWeaponKills(account, 1, 6), "another skin keeps its own counter");
        Check.Eq(0L, db.GetWeaponKills(account, 3, 5), "another weapon keeps its own counter");

        db.AddWeaponKills(account, 1, 5, 40);
        Check.Eq(42L, db.GetWeaponKills(account, 1, 5), "a batch adds up");
        db.AddWeaponKills(account, 1, 5, 0);
        Check.Eq(42L, db.GetWeaponKills(account, 1, 5), "a zero batch changes nothing");

        // The counter is per account, not global.
        Profile other = db.GetOrCreateByToken(NameRules.Sha256Hex("parity-stats-2"));
        Check.Eq(0L, db.GetWeaponKills(other.AccountId, 1, 5), "another account starts at zero");
    }
}
