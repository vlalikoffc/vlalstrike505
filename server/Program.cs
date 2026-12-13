using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using VlalStrike.Server;

if (args.Length > 0 && args[0] == "--bot")
    return Bot.Run(args);

if (args.Length > 0 && args[0] == "--navtest")
    return NavTest(args.Length > 1 ? args[1] : "maps");

if (args.Length > 0 && args[0] == "--probe")
    return Probe(args);

Config config = Config.Parse(args);
Room.Verbose = config.Verbose;
Bot.Diag = config.Diag || Environment.GetEnvironmentVariable("VLAL_BOT_DIAG") == "1";
if (Bot.Diag) Console.WriteLine("[diag] enabled counters=1");
Console.WriteLine("VlalStrike.Server protocol=" + Protocol.Version);
Console.WriteLine("maps dir: " + Path.GetFullPath(config.MapsDir));
Console.WriteLine("database: " + Path.GetFullPath(config.DbPath));

Dictionary<string, MapData> maps = MapStore.LoadAll(config.MapsDir, null, out MapLoadStats loadStats);
int uniqueMaps = maps.Values.Distinct().Count();
Console.WriteLine($"maps loaded: {uniqueMaps} (disk {loadStats.Disk}, embedded {loadStats.Embedded})");
if (loadStats.Failed > 0) Console.WriteLine("maps failed: " + loadStats.Failed);
if (uniqueMaps == 0)
{
    Console.WriteLine("no maps found, exit");
    return 1;
}

MapRules rules = MapRules.Load(Path.Combine(config.MapsDir, "modes.json")).FilteredTo(maps);

Db db = new(config.DbPath);
NetServer server = new(config, maps, db, rules);
if (!server.Start())
{
    Console.WriteLine("failed to start udp listener on port " + config.Port);
    return 1;
}

Bot.Host? bots = null;
if (config.BotsEnabled)
{
    bots = new Bot.Host(maps, rules, "127.0.0.1", config.Port,
        config.BotsMin, config.BotsMax, config.BotRooms);
    bots.Start();
}

using ManualResetEventSlim stop = new(false);
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Set();
};
using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
{
    ctx.Cancel = true;
    stop.Set();
});
using PosixSignalRegistration sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
{
    ctx.Cancel = true;
    stop.Set();
});

double step = 1.0 / config.TickRate;
double last = 0;
double accumulator = 0;
double nextStats = 15;

while (!stop.IsSet)
{
    server.Poll();

    double now = server.Now;
    if (config.Seconds > 0f && now >= config.Seconds) stop.Set();
    accumulator += now - last;
    last = now;
    if (accumulator > 0.5) accumulator = 0.5;

    while (accumulator >= step)
    {
        server.Tick((float)now, (float)step);
        accumulator -= step;
    }

    if (now >= nextStats)
    {
        nextStats = now + 60;
        Console.WriteLine($"stats rooms={server.Rooms.Count} players={server.Rooms.PlayerCount} uptime={(int)now}s" +
                          (bots != null ? " bots=" + bots.Status : ""));
        Console.WriteLine("rooms " + server.Rooms.Describe());
        foreach (string line in server.Rooms.Metrics()) Console.WriteLine(line);
    }

    Thread.Sleep(1);
}

bots?.Stop();
server.Stop();
Console.WriteLine("server stopped");
return 0;

// Measures the navmesh without running the game: builds the same grids the
// bots use, asks for long random routes and checks every walked segment with
// an agent-sized capsule. Paths that graze a wall show up as wall>0%.
static int Probe(string[] args)
{
    if (args.Length < 9)
    {
        Console.WriteLine("usage: --probe <mapsdir> <mapkey> x y z tx ty tz");
        return 1;
    }

    static float F(string s) => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    string root = args[1];
    string key = args[2];
    Vector3 from = new(F(args[3]), F(args[4]), F(args[5]));
    Vector3 to = new(F(args[6]), F(args[7]), F(args[8]));

    Dictionary<string, MapData> maps = MapStore.LoadAll(root);
    if (!maps.TryGetValue(key, out MapData? map))
    {
        Console.WriteLine($"map '{key}' not found; have {maps.Count}");
        return 1;
    }

    NavMesh nav = NavMesh.LoadOrBuild(map);
    Console.WriteLine($"map {key} nav={nav.Nodes.Length} tris={map.Solid.Length} min={map.Min} max={map.Max}");
    foreach (ClimbVolume cl in map.Climbs)
    {
        Vector3 cc = new((cl.Box.Min.X + cl.Box.Max.X) * 0.5f,
                         (cl.Box.Min.Y + cl.Box.Max.Y) * 0.5f,
                         (cl.Box.Min.Z + cl.Box.Max.Z) * 0.5f);
        if (MathF.Abs(cc.X - from.X) > 30f || MathF.Abs(cc.Z - from.Z) > 30f) continue;
        Console.WriteLine($"climb min=({cl.Box.Min.X:F1},{cl.Box.Min.Y:F1},{cl.Box.Min.Z:F1}) max=({cl.Box.Max.X:F1},{cl.Box.Max.Y:F1},{cl.Box.Max.Z:F1})");
        foreach (int ci in nav.NearestNodes(cc, 3.5f, 4.0f, 5))
            Console.WriteLine($"   cnode {ci} ({nav.Nodes[ci].Pos.X:F2},{nav.Nodes[ci].Pos.Y:F2},{nav.Nodes[ci].Pos.Z:F2}) links={nav.Nodes[ci].Links.Count}");
    }

    List<int> cache = new();
    Vector3 p = from;
    Console.WriteLine($"fit at from: {Collision.TryFit(map, ref p, cache, 0.42f)} pos=({p.X:F2},{p.Y:F2},{p.Z:F2})");

    List<Vector3> path = new();
    List<bool> jumps = new();
    List<byte> kinds = new();
    bool ok = nav.FindPath(from, to, path, jumps, kinds);
    Console.WriteLine($"path ok={ok} n={path.Count}");
    for (int i = 0; i < Math.Min(path.Count, 40); i++)
        Console.WriteLine($"  {i}: ({path[i].X:F2},{path[i].Y:F2},{path[i].Z:F2}) kind={kinds[i]} jump={jumps[i]}");

    for (int a = 0; a < 16; a++)
    {
        float rad = a * MathF.PI / 8f;
        Vector3 d = new(MathF.Sin(rad), 0f, MathF.Cos(rad));
        bool low = map.Bvh.Raycast(from + new Vector3(0f, 0.38f, 0f), d, 2.2f, out _, out _);
        bool high = map.Bvh.Raycast(from + new Vector3(0f, 1.05f, 0f), d, 2.2f, out _, out _);
        Console.WriteLine($"  dir {a * 22.5f:F0}: lowBlocked={low} highBlocked={high}");
    }

    foreach (int i in nav.NearestNodes(from, 2.0f, 2.0f, 8))
    {
        Vector3 n = nav.Nodes[i].Pos;
        Console.Write($"node {i} ({n.X:F2},{n.Y:F2},{n.Z:F2}) links:");
        foreach (NavMesh.Link link in nav.Nodes[i].Links)
        {
            Vector3 q = nav.Nodes[link.To].Pos;
            Console.Write($" {link.Kind}->{link.To}({q.X:F1},{q.Y:F1},{q.Z:F1})");
        }
        Console.WriteLine();
    }
    return 0;
}

static int NavTest(string root)
{
    Dictionary<string, MapData> maps = MapStore.LoadAll(root);
    MapRules rules = MapRules.Load(Path.Combine(root, "modes.json")).FilteredTo(maps);
    List<(MapData Map, string Key)> targets = new();
    foreach (string name in rules.Tdm)
    {
        if (maps.TryGetValue(name, out MapData? map) && map.Variant == "default") targets.Add((map, name));
    }
    foreach (string name in rules.Zombie)
    {
        if (maps.TryGetValue(name + "#zombie", out MapData? map)) targets.Add((map, name + "#zombie"));
    }

    int totalPaths = 0, totalFailed = 0, totalSamples = 0, totalBlocked = 0;
    foreach ((MapData map, string key) in targets)
    {
        NavMesh nav = NavMesh.LoadOrBuild(map);
        if (nav.Nodes.Length < 10)
        {
            Console.WriteLine($"NAVTEST {key,-42} no nav nodes");
            continue;
        }

        Random rng = new(key.GetHashCode() ^ 0x5f3759df);
        int failed = 0, samples = 0, blocked = 0, chest = 0;
        List<Vector3> path = new();
        List<bool> jumps = new();
        List<byte> kinds = new();
        List<int> cache = new();

        for (int t = 0; t < 300; t++)
        {
            int start = rng.Next(nav.Nodes.Length);
            int goal = -1;
            for (int tries = 0; tries < 40; tries++)
            {
                int cand = rng.Next(nav.Nodes.Length);
                Vector3 a = nav.Nodes[start].Pos, b = nav.Nodes[cand].Pos;
                float dx = a.X - b.X, dz = a.Z - b.Z;
                if (dx * dx + dz * dz > 400f) { goal = cand; break; }
            }
            if (goal < 0) continue;

            if (!nav.FindPath(nav.Nodes[start].Pos, nav.Nodes[goal].Pos, path, jumps, kinds))
            {
                failed++;
                continue;
            }

            for (int i = 0; i + 1 < path.Count; i++)
            {
                // Jumps, drops, climbs and teleports leave the floor on purpose.
                byte kind = kinds.Count > i + 1 ? kinds[i + 1] : (byte)0;
                if (kind != 0) continue;

                Vector3 a = path[i], b = path[i + 1];
                float dist = Vector3.Distance(a, b);
                Vector3 flat = b - a;
                flat.Y = 0f;
                if (flat.LengthSquared() > 0.0001f) flat = Vector3.Normalize(flat);
                int steps = Math.Max(1, (int)MathF.Ceiling(dist / 0.30f));
                for (int k = 0; k <= steps; k++)
                {
                    Vector3 p = Vector3.Lerp(a, b, k / (float)steps) + new Vector3(0f, 0.06f, 0f);
                    samples++;
                    if (!Collision.PointFree(map, p, 0.30f, cache)) blocked++;

                    // Chest-height ray along the walk direction: a real wall
                    // in the route, unlike a stair tread under the capsule.
                    if (map.Bvh.Raycast(p + new Vector3(0f, 0.95f, 0f), flat, 0.55f, out _, out _)) chest++;
                }
            }
        }

        totalPaths += 300;
        totalFailed += failed;
        totalSamples += samples;
        totalBlocked += blocked;
        Console.WriteLine($"NAVTEST {key,-42} nodes={nav.Nodes.Length,6} camps={nav.Camps.Length,3} " +
                          $"pathFail={failed,3} wall={(samples > 0 ? 100f * blocked / samples : 0f),6:F2}% " +
                          $"chest={(samples > 0 ? 100f * chest / samples : 0f),6:F2}%");
    }

    Console.WriteLine($"NAVTEST TOTAL pathFail={totalFailed}/{totalPaths} " +
                      $"wall={(totalSamples > 0 ? 100f * totalBlocked / totalSamples : 0f):F2}% samples={totalSamples}");
    return 0;
}
