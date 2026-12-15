using System.Text;
using System.Text.Json;

namespace VlalStrike.Server;

/// <summary>
/// Map whitelists per game mode, taken from the client's
/// Resources/others/SceneManager and packed as server/maps/modes.json.
/// 5.0.5 keys modes by id ("0".."12", "14".."20"); the 3.7.0 tdm/zombie keys
/// are still accepted so an old maps folder does not break a host.
/// A room is only allowed on a map the game itself lists for that mode.
/// </summary>
public sealed class MapRules
{
    private readonly Dictionary<byte, List<string>> _order;
    private readonly Dictionary<byte, HashSet<string>> _set;

    private MapRules(Dictionary<byte, List<string>> order)
    {
        _order = order;
        _set = new Dictionary<byte, HashSet<string>>(order.Count);
        foreach (KeyValuePair<byte, List<string>> pair in order)
            _set[pair.Key] = new HashSet<string>(pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>5.0.5 TDM map list (mode 0), kept for callers of the old API.</summary>
    public IReadOnlyList<string> Tdm => For(GameMode.TeamDeathmatch);

    /// <summary>5.0.5 zombie map list (mode 7), kept for callers of the old API.</summary>
    public IReadOnlyList<string> Zombie => For(GameMode.ZombieSurvival);

    /// <summary>Map lists generated from the client scene table (gen_parity505.py).</summary>
    public static MapRules Default => new(FromGameModes());

    public static MapRules Load(string path)
    {
        try
        {
            string? text = null;
            string origin = "";
            if (File.Exists(path))
            {
                text = File.ReadAllText(path);
                origin = path;
            }
            else
            {
                // modes.json is packed into the assembly, so a host without a
                // maps folder still gets the real whitelist, not a guess.
                byte[]? embedded = EmbeddedContent.ReadAllBytes("modes.json");
                if (embedded != null)
                {
                    text = Encoding.UTF8.GetString(embedded);
                    origin = "embedded modes.json";
                }
            }

            if (text == null)
            {
                Console.WriteLine("modes file not found and no embedded modes.json, using the generated mode table: " + path);
                return Default;
            }

            using JsonDocument doc = JsonDocument.Parse(text);
            Dictionary<byte, List<string>> order = new();
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (!byte.TryParse(prop.Name, out byte id)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                List<string> list = ReadArray(prop.Value);
                if (list.Count > 0) order[id] = list;
            }

            if (order.Count == 0)
            {
                // 3.7.0 file: two named lists instead of mode ids.
                List<string> tdm = ReadList(doc.RootElement, "tdm");
                List<string> zombie = ReadList(doc.RootElement, "zombie");
                if (tdm.Count > 0) order[(byte)GameMode.TeamDeathmatch] = tdm;
                if (zombie.Count > 0) order[(byte)GameMode.ZombieSurvival] = zombie;
            }

            // Anything the file does not mention comes from the generated table,
            // so a short modes.json can never silently empty a mode.
            foreach (GameModeInfo info in GameModes.All)
            {
                if (!order.ContainsKey(info.Id)) order[info.Id] = info.Maps.ToList();
            }

            MapRules rules = new(order);
            Console.WriteLine($"map whitelist: {order.Count} modes, {order.Values.Sum(list => list.Count)} entries ({origin})");
            return rules;
        }
        catch (Exception ex)
        {
            Console.WriteLine("modes file error, using the generated mode table: " + ex.Message);
            return Default;
        }
    }

    private static Dictionary<byte, List<string>> FromGameModes()
    {
        Dictionary<byte, List<string>> order = new(GameModes.All.Length);
        foreach (GameModeInfo info in GameModes.All) order[info.Id] = info.Maps.ToList();
        return order;
    }

    private static List<string> ReadArray(JsonElement array)
    {
        List<string> list = new();
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            string? value = item.GetString();
            if (!string.IsNullOrWhiteSpace(value)) list.Add(value.Trim());
        }
        return list;
    }

    private static List<string> ReadList(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Array)
            return ReadArray(element);
        return new List<string>();
    }

    /// <summary>
    /// Keep only whitelist entries whose map actually loaded, so a host with a
    /// partial map set still gets working rooms instead of "no whitelisted map".
    /// </summary>
    public MapRules FilteredTo(Dictionary<string, MapData> maps)
    {
        Dictionary<byte, List<string>> order = new(_order.Count);
        int skipped = 0;
        foreach (KeyValuePair<byte, List<string>> pair in _order)
        {
            bool zombie = pair.Key == (byte)GameMode.ZombieSurvival;
            List<string> kept = new(pair.Value.Count);
            foreach (string name in pair.Value)
            {
                string key = zombie ? name + "#zombie" : name;
                if (maps.TryGetValue(key, out MapData? map) &&
                    (zombie ? map.IsZombie : map.Variant == "default"))
                {
                    kept.Add(name);
                }
                else
                {
                    skipped++;
                }
            }

            // Last resort: a mode whose maps are all missing still needs rooms
            // for bots, so fall back to whatever loaded for that variant.
            if (kept.Count == 0) kept = Available(maps, zombie, pair.Key);
            order[pair.Key] = kept;
        }

        if (skipped > 0)
            Console.WriteLine($"map whitelist: skipped {skipped} entries that are not available in this map set");
        return new MapRules(order);
    }

    private static List<string> Available(Dictionary<string, MapData> maps, bool zombie, byte mode)
    {
        List<string> names = new();
        HashSet<MapData> seen = new();
        foreach (MapData map in maps.Values)
        {
            if (!seen.Add(map)) continue;
            if (map.IsZombie != zombie) continue;
            names.Add(map.Name);
        }
        if (names.Count > 0)
            Console.WriteLine($"map whitelist: mode {mode} has no loaded map, using all {names.Count} available {(zombie ? "zombie" : "default")} maps");
        return names;
    }

    public bool Allows(GameMode mode, string mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName)) return false;
        return _set.TryGetValue((byte)mode, out HashSet<string>? set) && set.Contains(mapName);
    }

    public IReadOnlyList<string> For(GameMode mode)
    {
        return _order.TryGetValue((byte)mode, out List<string>? list) ? list : Array.Empty<string>();
    }
}
