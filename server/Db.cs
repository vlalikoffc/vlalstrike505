using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace VlalStrike.Server;

public sealed class Profile
{
    public string AccountId = "";
    public string Name = "";
    /// <summary>Clan tag from the client profile (SetClan), same length rule as the nick.</summary>
    public string Clan = "";
    public long Currency;
    public long Xp;
    public int Level = 1;
    public int Kills;
    public int Deaths;
    public int Headshots;
    public long Gold;
    public List<string> Items = new();
    public bool IsNew;
    /// <summary>True for the built-in bot accounts (loopback sessions).</summary>
    public bool IsBot;
    /// <summary>Chosen character skin (bot_state.player_skin), 0 = default.
    /// Human accounts have no bot_state row, so they get 0.</summary>
    public int PlayerSkin;
}

public static class NameRules
{
    public const int MinLength = 3;
    public const int MaxLength = 12;

    public static string? Validate(string? raw)
    {
        if (raw == null) return "Empty name";
        string name = raw.Trim();
        if (name.Length < MinLength) return "Name is too short";
        if (name.Length > MaxLength) return "Name is too long";
        for (int i = 0; i < name.Length; i++)
        {
            if (!IsAllowed(name[i]))
                return "Forbidden character";
        }
        return null;
    }

    public static bool IsAllowed(char c)
    {
        if (c >= 'a' && c <= 'z') return true;
        if (c >= 'A' && c <= 'Z') return true;
        if (c >= 'а' && c <= 'я') return true;
        if (c >= 'А' && c <= 'Я') return true;
        if (c == 'ё' || c == 'Ё') return true;
        if (c >= '0' && c <= '9') return true;
        return c is '-' or '_' or '#' or '@' or '$' or '&' or '!' or '?';
    }

    public static string Sha256Hex(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool IsToken(string? token)
    {
        if (token == null || token.Length != 64) return false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }
}

public sealed class Db
{
    private readonly string _path;
    private readonly object _lock = new();

    public Db(string path)
    {
        _path = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        Init();
    }

    private SqliteConnection Open()
    {
        SqliteConnection connection = new("Data Source=" + _path + ";Pooling=True");
        connection.Open();
        using SqliteCommand pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=3000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void Init()
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using (SqliteCommand cmd = c.CreateCommand())
            {
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS accounts (
    id TEXT PRIMARY KEY,
    token_hash TEXT,
    name TEXT NOT NULL DEFAULT '',
    currency INTEGER NOT NULL DEFAULT 0,
    xp INTEGER NOT NULL DEFAULT 0,
    level INTEGER NOT NULL DEFAULT 1,
    kills INTEGER NOT NULL DEFAULT 0,
    deaths INTEGER NOT NULL DEFAULT 0,
    headshots INTEGER NOT NULL DEFAULT 0,
    gold INTEGER NOT NULL DEFAULT 0,
    created INTEGER NOT NULL,
    last_seen INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS inventory (
    account_id TEXT NOT NULL,
    item_id TEXT NOT NULL,
    kind TEXT NOT NULL DEFAULT '',
    acquired INTEGER NOT NULL,
    PRIMARY KEY (account_id, item_id)
);
CREATE INDEX IF NOT EXISTS inventory_account ON inventory(account_id);
CREATE TABLE IF NOT EXISTS weapon_stats (
    account_id TEXT NOT NULL,
    weapon_id INTEGER NOT NULL,
    skin_id INTEGER NOT NULL,
    kills INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (account_id, weapon_id, skin_id)
);
CREATE TABLE IF NOT EXISTS bot_state (
    account_id TEXT PRIMARY KEY,
    primary_id INTEGER NOT NULL DEFAULT 12,
    primary_skin INTEGER NOT NULL DEFAULT 0,
    pistol_id INTEGER NOT NULL DEFAULT 3,
    pistol_skin INTEGER NOT NULL DEFAULT 0,
    player_skin INTEGER NOT NULL DEFAULT 0,
    style INTEGER NOT NULL DEFAULT 0,
    updated INTEGER NOT NULL
);
";
                cmd.ExecuteNonQuery();
            }

            if (!HasColumn(c, "accounts", "token_hash"))
            {
                using SqliteCommand alter = c.CreateCommand();
                alter.CommandText = "ALTER TABLE accounts ADD COLUMN token_hash TEXT";
                alter.ExecuteNonQuery();
                Console.WriteLine("db: added accounts.token_hash");
            }

            EnsureColumn(c, "level", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumn(c, "headshots", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(c, "gold", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(c, "is_bot", "INTEGER NOT NULL DEFAULT 0");
            // 5.0.5 profile: clan shown on the scoreboard. Length rule is the
            // nick rule (NameRules.MaxLength), so a TEXT column is enough.
            EnsureColumn(c, "clan", "TEXT NOT NULL DEFAULT ''");

            using (SqliteCommand idx = c.CreateCommand())
            {
                idx.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS accounts_token ON accounts(token_hash) WHERE token_hash IS NOT NULL";
                idx.ExecuteNonQuery();
            }
        }
    }

    private static bool HasColumn(SqliteConnection c, string table, string column)
    {
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA table_info(" + table + ")";
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureColumn(SqliteConnection c, string column, string ddl)
    {
        if (HasColumn(c, "accounts", column)) return;
        using SqliteCommand alter = c.CreateCommand();
        alter.CommandText = "ALTER TABLE accounts ADD COLUMN " + column + " " + ddl;
        alter.ExecuteNonQuery();
        Console.WriteLine("db: added accounts." + column);
    }

    public Profile GetOrCreateByToken(string tokenHash)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            using SqliteConnection c = Open();

            string? accountId = null;
            using (SqliteCommand find = c.CreateCommand())
            {
                find.CommandText = "SELECT id FROM accounts WHERE token_hash = $hash LIMIT 1";
                find.Parameters.AddWithValue("$hash", tokenHash);
                accountId = find.ExecuteScalar() as string;
            }

            bool created = false;
            if (accountId == null)
            {
                accountId = Guid.NewGuid().ToString("N");
                using SqliteCommand insert = c.CreateCommand();
                insert.CommandText = @"INSERT INTO accounts (id, token_hash, name, created, last_seen)
VALUES ($id, $hash, '', $now, $now)";
                insert.Parameters.AddWithValue("$id", accountId);
                insert.Parameters.AddWithValue("$hash", tokenHash);
                insert.Parameters.AddWithValue("$now", now);
                insert.ExecuteNonQuery();
                created = true;
            }
            else
            {
                using SqliteCommand touch = c.CreateCommand();
                touch.CommandText = "UPDATE accounts SET last_seen = $now WHERE id = $id";
                touch.Parameters.AddWithValue("$now", now);
                touch.Parameters.AddWithValue("$id", accountId);
                touch.ExecuteNonQuery();
            }

            return Load(c, accountId, created);
        }
    }

    public Profile? GetById(string accountId)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand check = c.CreateCommand();
            check.CommandText = "SELECT 1 FROM accounts WHERE id = $id LIMIT 1";
            check.Parameters.AddWithValue("$id", accountId);
            if (check.ExecuteScalar() == null) return null;
            return Load(c, accountId, false);
        }
    }

    private static Profile Load(SqliteConnection c, string accountId, bool created)
    {
        Profile profile = new() { AccountId = accountId, IsNew = created };
        using (SqliteCommand cmd = c.CreateCommand())
        {
            cmd.CommandText = @"SELECT a.name, a.currency, a.xp, a.level, a.kills, a.deaths, a.headshots, a.gold, a.is_bot,
a.clan, COALESCE(b.player_skin, 0)
FROM accounts a LEFT JOIN bot_state b ON b.account_id = a.id WHERE a.id = $id";
            cmd.Parameters.AddWithValue("$id", accountId);
            using SqliteDataReader r = cmd.ExecuteReader();
            if (r.Read())
            {
                profile.Name = r.GetString(0);
                profile.Currency = r.GetInt64(1);
                profile.Xp = r.GetInt64(2);
                profile.Level = r.GetInt32(3);
                profile.Kills = r.GetInt32(4);
                profile.Deaths = r.GetInt32(5);
                profile.Headshots = r.GetInt32(6);
                profile.Gold = r.GetInt64(7);
                profile.IsBot = r.GetInt32(8) != 0;
                profile.Clan = r.GetString(9);
                profile.PlayerSkin = r.GetInt32(10);
            }
        }
        using (SqliteCommand cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT item_id FROM inventory WHERE account_id = $id";
            cmd.Parameters.AddWithValue("$id", accountId);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read()) profile.Items.Add(r.GetString(0));
        }
        return profile;
    }

    public bool SetName(string accountId, string name)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE accounts SET name = $name WHERE id = $id";
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$id", accountId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Sets the clan tag. Empty clears it; the client uses the same
    /// length rule as the nick (NameRules), so anything longer is refused.</summary>
    public bool SetClan(string accountId, string clan)
    {
        clan = (clan ?? "").Trim();
        if (clan.Length > NameRules.MaxLength) return false;
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE accounts SET clan = $clan WHERE id = $id";
            cmd.Parameters.AddWithValue("$clan", clan);
            cmd.Parameters.AddWithValue("$id", accountId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Adds kills to the per-weapon/skin FireStat counter (6 digits on the gun).</summary>
    public void AddWeaponKills(string accountId, int weaponId, int skinId, int kills = 1)
    {
        if (kills <= 0) return;
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO weapon_stats (account_id, weapon_id, skin_id, kills)
VALUES ($id, $weapon, $skin, $kills)
ON CONFLICT(account_id, weapon_id, skin_id) DO UPDATE SET kills = kills + excluded.kills";
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.Parameters.AddWithValue("$weapon", weaponId);
            cmd.Parameters.AddWithValue("$skin", skinId);
            cmd.Parameters.AddWithValue("$kills", kills);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Kills counted for one weapon/skin pair of the account.</summary>
    public long GetWeaponKills(string accountId, int weaponId, int skinId)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "SELECT kills FROM weapon_stats WHERE account_id = $id AND weapon_id = $weapon AND skin_id = $skin";
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.Parameters.AddWithValue("$weapon", weaponId);
            cmd.Parameters.AddWithValue("$skin", skinId);
            object? value = cmd.ExecuteScalar();
            return value == null ? 0 : Convert.ToInt64(value);
        }
    }

    public bool Owns(string accountId, string itemId)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM inventory WHERE account_id = $id AND item_id = $item LIMIT 1";
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.Parameters.AddWithValue("$item", itemId);
            return cmd.ExecuteScalar() != null;
        }
    }

    public void Grant(string accountId, string itemId, string kind)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO inventory (account_id, item_id, kind, acquired) VALUES ($id, $item, $kind, $now)";
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.Parameters.AddWithValue("$item", itemId);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
    }

    public long AddCurrency(string accountId, long delta)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE accounts SET currency = MAX(0, currency + $delta) WHERE id = $id; SELECT currency FROM accounts WHERE id = $id;";
            cmd.Parameters.AddWithValue("$delta", delta);
            cmd.Parameters.AddWithValue("$id", accountId);
            object? value = cmd.ExecuteScalar();
            return value == null ? 0 : Convert.ToInt64(value);
        }
    }

    /// <summary>Marks a loopback account as a built-in bot. Idempotent.</summary>
    public void MarkBot(string accountId)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE accounts SET is_bot = 1 WHERE id = $id AND is_bot = 0";
            cmd.Parameters.AddWithValue("$id", accountId);
            cmd.ExecuteNonQuery();
        }
    }

    public bool HasBotState(string accountId)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM bot_state WHERE account_id = $id LIMIT 1";
            cmd.Parameters.AddWithValue("$id", accountId);
            return cmd.ExecuteScalar() != null;
        }
    }

    /// <summary>Writes the deterministic "old career" of a bot exactly once.
    /// A second call for the same account does nothing, so progress earned in
    /// matches is never overwritten by a restart.</summary>
    public void ApplyBotSeed(string accountId, BotCareerSeed seed)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteTransaction tx = c.BeginTransaction();

            using (SqliteCommand check = c.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT 1 FROM bot_state WHERE account_id = $id LIMIT 1";
                check.Parameters.AddWithValue("$id", accountId);
                if (check.ExecuteScalar() != null)
                {
                    tx.Rollback();
                    return;
                }
            }

            using (SqliteCommand update = c.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = @"UPDATE accounts SET level = $level, xp = $xp, currency = $currency,
gold = $gold WHERE id = $id";
                update.Parameters.AddWithValue("$level", Math.Clamp(seed.Level, 1, BotCareer.MaxLevel));
                update.Parameters.AddWithValue("$xp", Math.Max(0, seed.Xp));
                update.Parameters.AddWithValue("$currency", Math.Max(0, seed.Currency));
                update.Parameters.AddWithValue("$gold", Math.Max(0, seed.Gold));
                update.Parameters.AddWithValue("$id", accountId);
                update.ExecuteNonQuery();
            }

            foreach (string item in seed.Items)
            {
                int colon = item.IndexOf(':');
                string kind = colon > 0 ? item[..colon] : "item";
                using SqliteCommand grant = c.CreateCommand();
                grant.Transaction = tx;
                grant.CommandText = @"INSERT OR IGNORE INTO inventory (account_id, item_id, kind, acquired)
VALUES ($id, $item, $kind, $now)";
                grant.Parameters.AddWithValue("$id", accountId);
                grant.Parameters.AddWithValue("$item", item);
                grant.Parameters.AddWithValue("$kind", kind);
                grant.Parameters.AddWithValue("$now", now);
                grant.ExecuteNonQuery();
            }

            using (SqliteCommand state = c.CreateCommand())
            {
                state.Transaction = tx;
                state.CommandText = @"INSERT INTO bot_state
(account_id, primary_id, primary_skin, pistol_id, pistol_skin, player_skin, style, updated)
VALUES ($id, $primary, $primarySkin, $pistol, $pistolSkin, $playerSkin, $style, $now)";
                state.Parameters.AddWithValue("$id", accountId);
                state.Parameters.AddWithValue("$primary", seed.PrimaryId);
                state.Parameters.AddWithValue("$primarySkin", seed.PrimarySkin);
                state.Parameters.AddWithValue("$pistol", seed.PistolId);
                state.Parameters.AddWithValue("$pistolSkin", seed.PistolSkin);
                state.Parameters.AddWithValue("$playerSkin", seed.PlayerSkin);
                state.Parameters.AddWithValue("$style", seed.Style);
                state.Parameters.AddWithValue("$now", now);
                state.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void AddMatch(string accountId, int kills, int deaths, int headshots, long money, long xp)
    {
        lock (_lock)
        {
            using SqliteConnection c = Open();
            using SqliteTransaction tx = c.BeginTransaction();

            int level = 1;
            long currentXp = 0;
            long currency = 0;
            long gold = 0;
            bool found = false;
            using (SqliteCommand read = c.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT level, xp, currency, gold FROM accounts WHERE id = $id";
                read.Parameters.AddWithValue("$id", accountId);
                using SqliteDataReader r = read.ExecuteReader();
                if (r.Read())
                {
                    found = true;
                    level = Math.Clamp(r.GetInt32(0), 1, BotCareer.MaxLevel);
                    currentXp = Math.Max(0, r.GetInt64(1));
                    currency = r.GetInt64(2);
                    gold = r.GetInt64(3);
                }
            }
            if (!found)
            {
                tx.Rollback();
                return;
            }

            currentXp += Math.Max(0, xp);
            currency += Math.Max(0, money);
            while (level < BotCareer.MaxLevel)
            {
                long need = BotCareer.NeedForLevel(level);
                if (currentXp < need) break;
                currentXp -= need;
                level++;
                currency += 150;
                gold += 5;
            }
            if (level >= BotCareer.MaxLevel)
            {
                long cap = BotCareer.NeedForLevel(BotCareer.MaxLevel);
                if (currentXp > cap) currentXp = cap;
            }

            using (SqliteCommand cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"UPDATE accounts SET kills = kills + $k, deaths = deaths + $d,
headshots = headshots + $h, currency = $money, xp = $xp, level = $level, gold = $gold WHERE id = $id";
                cmd.Parameters.AddWithValue("$k", Math.Max(0, kills));
                cmd.Parameters.AddWithValue("$d", Math.Max(0, deaths));
                cmd.Parameters.AddWithValue("$h", Math.Max(0, headshots));
                cmd.Parameters.AddWithValue("$money", Math.Max(0, currency));
                cmd.Parameters.AddWithValue("$xp", currentXp);
                cmd.Parameters.AddWithValue("$level", level);
                cmd.Parameters.AddWithValue("$gold", Math.Max(0, gold));
                cmd.Parameters.AddWithValue("$id", accountId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
}
