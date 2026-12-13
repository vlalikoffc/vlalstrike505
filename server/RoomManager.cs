using System.Text;

namespace VlalStrike.Server;

public readonly record struct RoomInfo(int Id, string Name, GameMode Mode, string Map, int Players, int Max, bool HasPassword, RoundState State, int OnlyWeaponId);

public sealed class RoomManager
{
    private readonly Dictionary<string, MapData> _maps;
    private readonly Dictionary<int, Room> _rooms = new();
    private readonly MapRules _rules;
    private readonly Db _db;
    private readonly int _maxRooms;
    private int _nextId = 1;

    public RoomManager(Dictionary<string, MapData> maps, int maxRooms, MapRules rules, Db db)
    {
        _maps = maps;
        _maxRooms = maxRooms;
        _rules = rules;
        _db = db;
    }

    public int Count => _rooms.Count;

    public int PlayerCount
    {
        get
        {
            int total = 0;
            foreach (Room room in _rooms.Values) total += room.Players.Count;
            return total;
        }
    }

    public Room? Get(int id) => _rooms.TryGetValue(id, out Room? room) ? room : null;

    public List<RoomInfo> Snapshot()
    {
        List<RoomInfo> list = new(_rooms.Count);
        foreach (Room room in _rooms.Values)
        {
            list.Add(new RoomInfo(room.Id, room.Name, room.Mode, room.Map.Name,
                room.Players.Count, room.MaxPlayers, !string.IsNullOrEmpty(room.Password), room.State,
                room.OnlyWeaponId));
        }
        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        return list;
    }

    public string Describe()
    {
        StringBuilder sb = new();
        foreach (RoomInfo room in Snapshot())
        {
            if (sb.Length > 0) sb.Append("; ");
            sb.Append(room.Id).Append(':').Append(room.Mode == GameMode.ZombieSurvival ? "Z" : "T")
              .Append('/').Append(room.Map).Append('(').Append(room.Players).Append('/').Append(room.Max).Append(')');
        }
        return sb.ToString();
    }

    /// <summary>One R0 metrics line per body in every room (stats, once a
    /// minute). Written without --verbose so a live run is measurable.</summary>
    public IEnumerable<string> Metrics()
    {
        foreach (Room room in _rooms.Values)
            foreach (Player p in room.Players.Values)
                yield return room.Metrics(p);
    }

    public Room? Create(string name, string password, GameMode mode, string mapKey, int maxPlayers, float now,
        int onlyWeaponId = 0)
    {
        if (_rooms.Count >= _maxRooms) return null;
        MapData? map = FindMap(mapKey, mode);
        if (map == null) return null;
        if (!_rules.Allows(mode, map.Name))
        {
            Console.WriteLine($"room denied: {mode} is not adapted to {map.Category}/{map.Name}");
            return null;
        }

        int id = _nextId++;
        if (_nextId > 1_000_000) _nextId = 1;
        if (string.IsNullOrWhiteSpace(name)) name = "Room #" + id;
        name = name.Trim();
        if (name.Length > 32) name = name[..32];

        Room room = new(id, name, password ?? "", mode, map, maxPlayers, now, _db, Rotation(mode), onlyWeaponId);
        _rooms[id] = room;
        Console.WriteLine($"room {id} created \"{name}\" mode={mode} map={map.Category}/{map.Name} max={room.MaxPlayers}");
        return room;
    }

    public void Tick(float now, float dt)
    {
        List<int>? remove = null;
        foreach (Room room in _rooms.Values)
        {
            room.Tick(now, dt);
            if (room.Players.Count == 0 && now - room.LastActivity > 60f)
            {
                remove ??= new List<int>();
                remove.Add(room.Id);
            }
        }
        if (remove != null)
        {
            foreach (int id in remove)
            {
                _rooms.Remove(id);
                Console.WriteLine($"room {id} closed (empty)");
            }
        }
    }

    private IReadOnlyList<MapData> Rotation(GameMode mode)
    {
        bool zombie = mode == GameMode.ZombieSurvival;
        List<MapData> list = new();
        HashSet<MapData> seen = new();
        foreach (MapData map in _maps.Values)
        {
            if (!seen.Add(map)) continue;
            if (map.IsZombie != zombie) continue;
            if (!_rules.Allows(mode, map.Name)) continue;
            list.Add(map);
        }
        return list;
    }

    private MapData? FindMap(string key, GameMode mode)
    {
        bool zombie = mode == GameMode.ZombieSurvival;
        if (!string.IsNullOrWhiteSpace(key))
        {
            MapData? exact = MapLookup.Find(_maps, key, "", zombie);
            if (exact == null)
            {
                foreach (KeyValuePair<string, MapData> kv in _maps)
                {
                    MapData map = kv.Value;
                    if (map.IsZombie != zombie) continue;
                    if (kv.Key.EndsWith("/" + key, StringComparison.OrdinalIgnoreCase) ||
                        map.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                    {
                        exact = map;
                        break;
                    }
                }
            }

            // A named map is only accepted when the mode whitelist allows it.
            if (exact != null && _rules.Allows(mode, exact.Name)) return exact;
            if (exact != null)
            {
                Console.WriteLine($"map {exact.Name} is not adapted to {mode}, picking a whitelisted map");
                return null;
            }
        }

        List<MapData> candidates = new();
        HashSet<MapData> seen = new();
        foreach (MapData map in _maps.Values)
        {
            if (!seen.Add(map)) continue;
            if (map.IsZombie != zombie) continue;
            if (_rules.Allows(mode, map.Name)) candidates.Add(map);
        }
        if (candidates.Count == 0) return null;
        return candidates[Random.Shared.Next(candidates.Count)];
    }
}
