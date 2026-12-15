using System.Numerics;

namespace VlalStrike.Server;

/// <summary>
/// Walkable point graph built from the map's solid triangles.
/// Nodes sit on floor-like surfaces; links allow walking, stepping up,
/// dropping down and jumping. A* routes around walls and up ledges.
/// </summary>
public sealed class NavMesh
{
    public sealed class Node
    {
        public Vector3 Pos;
        public readonly List<Link> Links = new();
    }

    public enum LinkKind : byte
    {
        Walk = 0,
        Jump = 1,
        Drop = 2,
        Climb = 3,
        Teleport = 4
    }

    public readonly struct Link
    {
        public readonly int To;
        public readonly LinkKind Kind;
        public readonly float Cost;
        public readonly int Aux;

        public Link(int to, LinkKind kind, float cost, int aux = -1)
        {
            To = to;
            Kind = kind;
            Cost = cost;
            Aux = aux;
        }

        public bool Jump => Kind == LinkKind.Jump;
    }

    /// <summary>
    /// A defensible position mined from the geometry: a corner, a room with a
    /// narrow entrance or a raised platform with cover and a few sight lines.
    /// Zombie-mode survivors hold camps instead of wandering the whole map.
    /// </summary>
    public struct CampSpot
    {
        public int Node;
        public float Score;
        public float Cover;
        public float Open;
        public float Height;
    }

    /// <summary>Какой узел считается пригодной точкой маршрута. Узлы без
    /// линков появляются в узких местах (щель 1 м в Office) и раньше
    /// выигрывали «ближайший», оставляя бота без маршрута вообще.</summary>
    public enum NodeFilter
    {
        Any = 0,
        /// <summary>Есть куда выйти — годится как старт.</summary>
        Outgoing = 1,
        /// <summary>Есть вход или выход — годится как цель.</summary>
        Connected = 2,
    }

    public Node[] Nodes = Array.Empty<Node>();
    public CampSpot[] Camps = Array.Empty<CampSpot>();

    private readonly Dictionary<(int X, int Z), List<int>> _byXZ = new();
    private Dictionary<long, List<int>>? _grid;
    // Входящие линки: узел с 0 исходящих (например площадка телепорта или
    // верх шахты) всё равно достижим, и как цель он годится.
    private int[]? _inDeg;
    private int[]? _comp;
    private const float GridCell = 3.0f;
    private float[] _g = Array.Empty<float>();
    private int[] _came = Array.Empty<int>();
    private LinkKind[] _cameKind = Array.Empty<LinkKind>();
    private int[] _seen = Array.Empty<int>();
    private int[] _closed = Array.Empty<int>();
    private int _query;
    private MapData? _map;

    // Конденсация графа: направленный DAG из SCC. Проверка «один SCC» на
    // двоих ложно отбрасывала маршруты вниз по уровню, потому что drop-линки
    // односторонние (на Skyline 12 237 меж-SCC рёбер). Вместо этого храним
    // достижимость компонент: _reachAll для небольших карт, ленивый кэш для
    // больших (битсет на компонент = компонент/8 байт, память копеечная).
    private int _compCount;
    private int[]? _compStart;
    private int[]? _compAdj;
    private int[][]? _reachAll;
    private Dictionary<int, int[]>? _reachLazy;
    private int[] _reachMark = Array.Empty<int>();
    private int[] _reachStack = Array.Empty<int>();
    private int _reachTick;
    private const int EagerReachComps = 768;
    private const int ReachCacheLimit = 256;

    private const float Step = 0.65f;
    // Капсула игрока — 0.35 м. При 0.42 узкие climb-шахты (0.44 м) не
    // проходили вокселизацию, подъём срывался и бот падал вниз по кругу.
    private const float AgentRadius = 0.36f;
    // Серверная коллизия перекатывает капсулу через ступень до её радиуса
    // (0.36 м). Пандусы Office (у = 1 м на 2 м) дают между узлами 0.33 м —
    // при пороге 0.30 они считались стеной, и весь этаж отрезало.
    private const float MaxStepUp = 0.30f;
    private const float MaxJumpUp = 1.38f;
    private const float MaxJumpDist = 2.7f;
    private const float MaxDrop = 6f;
    // cos(45°): the motor's SlopeLimit. A surface steeper than this can never
    // be walked by the shared MoveSim, so baking nodes there only produced
    // links the body could not follow.
    private const float MinGroundNormalY = 0.70710677f;
    private const int CacheVersion = 17;
    private const string CacheMagic = "VLNAV007";
    // A busy junction on Turbine reaches ~150 links; the old bound of 64 made
    // every big map's cache unreadable, so each restart rebuilt them all.
    private const int MaxLinksPerNode = 1024;

    /// <summary>
    /// Navmeshes take seconds to build on the big maps. Keep a cache next to
    /// the .vlmap (keyed by map size and mtime) so a server restart is fast.
    /// Maps embedded in the assembly have no file to sit next to, so their
    /// cache lives in the temp folder and is keyed by the same identity.
    /// </summary>
    public static NavMesh LoadOrBuild(MapData map)
    {
        string? cachePath = null;
        long size = map.SourceSize;
        long ticks = map.SourceTicks;
        try
        {
            if (map.Embedded)
            {
                Directory.CreateDirectory(EmbeddedCacheDir);
                cachePath = Path.Combine(EmbeddedCacheDir, CacheFileName(map) + ".navcache");
            }
            else
            {
                cachePath = map.FilePath + ".navcache";
                if (size == 0 && ticks == 0)
                {
                    FileInfo info = new(map.FilePath);
                    size = info.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
            }

            if (File.Exists(cachePath))
            {
                NavMesh? cached = TryLoadCache(cachePath, map, size, ticks);
                if (cached != null)
                {
                    Console.WriteLine($"nav cache {map.Name}: {cached.Nodes.Length} nodes");
                    return cached;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"nav cache check {map.Name}: {ex.Message}");
        }

        NavMesh nav = Build(map);
        if (cachePath != null)
        {
            try
            {
                SaveCache(cachePath, nav, size, ticks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"nav cache save {map.Name}: {ex.Message}");
            }
        }
        return nav;
    }

    private static readonly string EmbeddedCacheDir =
        Path.Combine(Path.GetTempPath(), "vlalstrike-navcache");

    private static string CacheFileName(MapData map)
    {
        string name = map.Key.Length > 0 ? map.Key : map.Name;
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Replace('/', '_');
    }

    private static NavMesh? TryLoadCache(string path, MapData map, long size, long ticks)
    {
        try
        {
            using BinaryReader br = new(File.OpenRead(path));
            if (System.Text.Encoding.ASCII.GetString(br.ReadBytes(8)) != CacheMagic) return null;
            if (br.ReadInt32() != CacheVersion) return null;
            if (br.ReadInt64() != size || br.ReadInt64() != ticks) return null;
            if (br.ReadInt64() != MapTriggers.Stamp) return null;

            int count = br.ReadInt32();
            if (count < 0 || count > 2_000_000) return null;
            Node[] nodes = new Node[count];
            for (int i = 0; i < count; i++)
            {
                Vector3 pos = new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                Node node = new() { Pos = pos };
                int links = br.ReadInt32();
                if (links < 0 || links > MaxLinksPerNode) return null;
                for (int k = 0; k < links; k++)
                {
                    int to = br.ReadInt32();
                    byte kindRaw = br.ReadByte();
                    float cost = br.ReadSingle();
                    int aux = br.ReadInt32();
                    if (to < 0 || to >= count || kindRaw > (byte)LinkKind.Teleport) return null;
                    node.Links.Add(new Link(to, (LinkKind)kindRaw, cost, aux));
                }
                nodes[i] = node;
            }

            int campCount = br.ReadInt32();
            if (campCount < 0 || campCount > 100_000) return null;
            CampSpot[] camps = new CampSpot[campCount];
            for (int i = 0; i < campCount; i++)
            {
                camps[i] = new CampSpot
                {
                    Node = br.ReadInt32(),
                    Score = br.ReadSingle(),
                    Cover = br.ReadSingle(),
                    Open = br.ReadSingle(),
                    Height = br.ReadSingle()
                };
                if (camps[i].Node < 0 || camps[i].Node >= count) return null;
            }
            return new NavMesh { Nodes = nodes, Camps = camps, _map = map };
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCache(string path, NavMesh nav, long size, long ticks)
    {
        string tmp = path + ".tmp";
        using (BinaryWriter bw = new(File.Create(tmp)))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes(CacheMagic));
            bw.Write(CacheVersion);
            bw.Write(size);
            bw.Write(ticks);
            bw.Write(MapTriggers.Stamp);
            bw.Write(nav.Nodes.Length);
            foreach (Node node in nav.Nodes)
            {
                bw.Write(node.Pos.X);
                bw.Write(node.Pos.Y);
                bw.Write(node.Pos.Z);
                bw.Write(node.Links.Count);
                foreach (Link link in node.Links)
                {
                    bw.Write(link.To);
                    bw.Write((byte)link.Kind);
                    bw.Write(link.Cost);
                    bw.Write(link.Aux);
                }
            }

            bw.Write(nav.Camps.Length);
            foreach (CampSpot camp in nav.Camps)
            {
                bw.Write(camp.Node);
                bw.Write(camp.Score);
                bw.Write(camp.Cover);
                bw.Write(camp.Open);
                bw.Write(camp.Height);
            }
        }
        File.Move(tmp, path, true);
    }

    public static NavMesh Build(MapData map)
    {
        NavMesh nav = new() { _map = map };
        Dictionary<(int X, int Z, int Y), int> index = new();
        List<Node> nodes = new();
        List<int> cache = new();

        foreach (Tri tri in map.NavSolid)
        {
            if (tri.Normal.Y < MinGroundNormalY) continue;

            float minX = MathF.Min(tri.A.X, MathF.Min(tri.B.X, tri.C.X));
            float maxX = MathF.Max(tri.A.X, MathF.Max(tri.B.X, tri.C.X));
            float minZ = MathF.Min(tri.A.Z, MathF.Min(tri.B.Z, tri.C.Z));
            float maxZ = MathF.Max(tri.A.Z, MathF.Max(tri.B.Z, tri.C.Z));

            int ix0 = (int)MathF.Floor(minX / Step);
            int ix1 = (int)MathF.Ceiling(maxX / Step);
            int iz0 = (int)MathF.Floor(minZ / Step);
            int iz1 = (int)MathF.Ceiling(maxZ / Step);

            for (int ix = ix0; ix <= ix1; ix++)
            {
                float x = ix * Step;
                for (int iz = iz0; iz <= iz1; iz++)
                {
                    float z = iz * Step;
                    if (!PointInTriangle(x, z, tri, out float y)) continue;

                    int iy = (int)MathF.Round(y / 0.40f);
                    (int, int, int) key = (ix, iz, iy);
                    if (index.ContainsKey(key)) continue;

                    // TryFit сдвигает капсулу из стены. Раньше координаты
                    // сдвига выбрасывались и узел оставался в 0.1 м от стены:
                    // он проходил проверку пола, но ни с кем не связывался.
                    // В узком коридоре Office (1 м) такие узлы были единственными
                    // ближайшими — бот получал старт без линков. Берём позицию
                    // после сдвига и проверяем пол уже под ней.
                    Vector3 pos = new(x, y + 0.02f, z);
                    if (!Collision.TryFit(map, ref pos, cache, 0.30f, AgentRadius)) continue;
                    if (!map.TryGroundHeight(pos, 0.12f, 0.5f, out float ground)) continue;
                    if (MathF.Abs(ground - y) > 0.26f) continue;

                    int rx = (int)MathF.Round(pos.X / Step);
                    int rz = (int)MathF.Round(pos.Z / Step);
                    int ry = (int)MathF.Round(ground / 0.40f);
                    (int, int, int) rkey = (rx, rz, ry);
                    if (index.ContainsKey(rkey)) continue;

                    index[rkey] = nodes.Count;
                    nodes.Add(new Node { Pos = new Vector3(pos.X, ground + 0.02f, pos.Z) });
                }
            }
        }

        // Small platforms can fall between grid points; add triangle centroids too.
        foreach (Tri tri in map.NavSolid)
        {
            if (tri.Normal.Y < MinGroundNormalY) continue;
            Vector3 center = (tri.A + tri.B + tri.C) / 3f;
            int ix = (int)MathF.Round(center.X / Step);
            int iz = (int)MathF.Round(center.Z / Step);
            int iy = (int)MathF.Round(center.Y / 0.40f);
            (int, int, int) key = (ix, iz, iy);
            if (index.ContainsKey(key)) continue;

            Vector3 pos = new(center.X, center.Y + 0.02f, center.Z);
            if (!Collision.TryFit(map, ref pos, cache, 0.14f)) continue;
            if (!map.TryGroundHeight(pos, 0.12f, 0.5f, out float ground)) continue;
            if (MathF.Abs(ground - center.Y) > 0.26f) continue;

            int rx = (int)MathF.Round(pos.X / Step);
            int rz = (int)MathF.Round(pos.Z / Step);
            int ry = (int)MathF.Round(ground / 0.40f);
            (int, int, int) rkey = (rx, rz, ry);
            if (index.ContainsKey(rkey)) continue;

            index[rkey] = nodes.Count;
            nodes.Add(new Node { Pos = new Vector3(pos.X, ground + 0.02f, pos.Z) });
        }
        nav.Nodes = nodes.ToArray();

        for (int i = 0; i < nav.Nodes.Length; i++)
        {
            Node node = nav.Nodes[i];
            int ix = (int)MathF.Round(node.Pos.X / Step);
            int iz = (int)MathF.Round(node.Pos.Z / Step);
            if (!nav._byXZ.TryGetValue((ix, iz), out List<int>? list))
            {
                list = new List<int>();
                nav._byXZ[(ix, iz)] = list;
            }
            list.Add(i);
        }

        for (int i = 0; i < nav.Nodes.Length; i++)
        {
            Node a = nav.Nodes[i];
            int ix = (int)MathF.Round(a.Pos.X / Step);
            int iz = (int)MathF.Round(a.Pos.Z / Step);

            for (int dx = -3; dx <= 3; dx++)
            {
                for (int dz = -3; dz <= 3; dz++)
                {
                    if (!nav._byXZ.TryGetValue((ix + dx, iz + dz), out List<int>? list)) continue;
                    foreach (int j in list)
                    {
                        if (j <= i) continue;
                        Node b = nav.Nodes[j];
                        float ddx = b.Pos.X - a.Pos.X;
                        float ddz = b.Pos.Z - a.Pos.Z;
                        float hd2 = ddx * ddx + ddz * ddz;
                        if (hd2 > MaxJumpDist * MaxJumpDist || hd2 < 0.05f) continue;

                        float hd = MathF.Sqrt(hd2);
                        float dy = b.Pos.Y - a.Pos.Y;
                        if (dy < -MaxDrop) continue;

                        if (dy > MaxJumpUp)
                        {
                            // b выше, чем можно запрыгнуть. Раньше пара просто
                            // отбрасывалась, но спуск сверху вниз должен
                            // работать: из-за порядка треугольников нижний
                            // узел часто получал меньший индекс, и drop-линк
                            // в бассейн Pool не создавался вообще.
                            if (-dy <= MaxDrop && DropClear(map, b.Pos, a.Pos, hd))
                            {
                                float dropCost = hd + MathF.Abs(dy) * 0.40f + 0.5f;
                                b.Links.Add(new Link(i, LinkKind.Drop, dropCost));
                            }
                            continue;
                        }

                        bool ground = GroundContinuous(map, a.Pos, b.Pos, cache);
                        bool walk = ground && dy <= MaxStepUp && dy >= -0.55f;
                        bool gapJump = !ground && dy >= -0.35f && dy <= MaxJumpUp && hd <= 2.45f;
                        bool upJump = dy > MaxStepUp && dy <= MaxJumpUp && hd <= MaxJumpDist;
                        bool drop = dy < -0.55f;

                        bool jump = false;
                        if (walk)
                        {
                            // plain walk / stairs
                        }
                        else if (gapJump || upJump)
                        {
                            if (!JumpClear(map, a.Pos, b.Pos, cache)) continue;
                            jump = true;
                        }
                        else if (drop)
                        {
                            // Walking off a ledge. A railing or a wall at the
                            // edge makes this drop impossible, yet the old
                            // builder happily linked straight through it and
                            // bots spent whole rounds grinding the railing.
                            if (!DropClear(map, a.Pos, b.Pos, hd)) continue;
                        }
                        else
                        {
                            continue;
                        }

                        float cost = hd + MathF.Abs(dy) * 0.40f + (jump ? 1.4f : 0f) + (drop ? 0.5f : 0f);
                        LinkKind kind = jump ? LinkKind.Jump : drop ? LinkKind.Drop : LinkKind.Walk;
                        a.Links.Add(new Link(j, kind, cost));

                        if (jump)
                        {
                            bool reverseJump = !walk && dy >= -0.35f && dy <= 0.35f;
                            b.Links.Add(new Link(i, reverseJump ? LinkKind.Jump : LinkKind.Walk, cost));
                        }
                        else if (drop)
                        {
                            // There is no walking back up a ledge. Only a
                            // genuine jump can return, and only if it fits.
                            if (-dy <= MaxJumpUp && hd <= MaxJumpDist &&
                                JumpClear(map, b.Pos, a.Pos, cache))
                                b.Links.Add(new Link(i, LinkKind.Jump, cost));
                        }
                        else
                        {
                            b.Links.Add(new Link(i, LinkKind.Walk, cost));
                        }
                    }
                }
            }
        }

        AddSpecialLinks(map, nav);
        // Достижимость компонент нужна и кемпам (запрет недостижимых от
        // спавна), и FindPath. Строится один раз при сборке навмеша.
        nav.EnsureReachability();
        nav.Camps = MineCamps(map, nav);
        int teleportLinks = 0, climbLinks = 0;
        foreach (Node node in nav.Nodes)
        {
            foreach (Link link in node.Links)
            {
                if (link.Kind == LinkKind.Teleport) teleportLinks++;
                else if (link.Kind == LinkKind.Climb) climbLinks++;
            }
        }
        Console.WriteLine($"nav build {map.Name}: {nav.Nodes.Length} nodes, {teleportLinks} teleport links, {climbLinks} climb links, {nav.Camps.Length} camps, {nav._compCount} comps");
        if (nav.Camps.Length > 0)
        {
            NavMesh.CampSpot top = nav.Camps[0];
            Vector3 p = nav.Nodes[top.Node].Pos;
            Console.WriteLine($"camp {map.Key}: ({p.X:F1},{p.Y:F1},{p.Z:F1}) score={top.Score:F1} " +
                              $"cover={top.Cover:F2} open={top.Open:F2} height={top.Height:F1}");
        }
        return nav;
    }

    /// <summary>
    /// Scores every few metres of the navmesh for how good a hold spot it is:
    /// some cover on the sides, a few open sight lines, a raised floor and a
    /// small number of entrances (so a corner beats the middle of a hall).
    /// The best spots, kept apart from each other, become survivor camps.
    /// </summary>
    private static CampSpot[] MineCamps(MapData map, NavMesh nav)
    {
        Node[] nodes = nav.Nodes;
        if (nodes.Length == 0) return Array.Empty<CampSpot>();

        // A camp must sit on the real navmesh, not on a decorative sliver:
        // the old code picked tiny isolated roof fragments and every survivor
        // pathed to the floor underneath them.
        int[] parent = new int[nodes.Length];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b) parent[b] = a;
        }
        for (int i = 0; i < nodes.Length; i++)
            foreach (Link link in nodes[i].Links) Union(i, link.To);
        int[] compSize = new int[nodes.Length];
        for (int i = 0; i < nodes.Length; i++) compSize[Find(i)]++;
        int mainSize = 0;
        for (int i = 0; i < nodes.Length; i++) if (compSize[i] > mainSize) mainSize = compSize[i];
        // Кемп обязан стоять на главной навмеш-сети. На Skyline изолированный
        // «остров» из 366 узлов (x≈−47) проходил старый порог 200, и вся
        // пачка спавнилась на гребне, куда нет маршрута. Теперь порог — не
        // меньше половины главного компонента.
        int minComp = Math.Max(200, mainSize / 2);
        // Кемп, до которого нельзя дойти от спавна, бесполезен: бот упрётся
        // в стену у основания. Достижимость считается по направленным линкам.
        int[]? spawnReach = BuildSpawnReach(map, nav);

        int stride = nodes.Length > 9000 ? 3 : nodes.Length > 5000 ? 2 : 1;
        int cellRadius = (int)MathF.Ceiling(9f / Step);
        List<CampSpot> candidates = new(nodes.Length / stride + 8);

        // Строгие фильтры (главный компонент + достижимость от спавна) на
        // фрагментированной карте могут выкосить всё: Office/Pool оставались
        // без кемпов вовсе. Поэтому три прохода: строгий, без достижимости,
        // затем с ослабленным порогом компонента — но только если строгий
        // не дал достаточного выбора.
        for (int pass = 0; ; pass++)
        {
            for (int i = 0; i < nodes.Length; i += stride)
            {
                if (compSize[Find(i)] < minComp) continue;
                if (spawnReach != null && !BitHas(spawnReach, nav.ComponentOf(i))) continue;
                Vector3 pos = nodes[i].Pos;
                int degree = 0;
                foreach (Link link in nodes[i].Links)
                    if (link.Kind == LinkKind.Walk) degree++;
                if (degree < 2 || degree > 11) continue;

                Vector3 eye = pos + new Vector3(0f, 1.15f, 0f);
                int cover = 0, open = 0;
                for (int d = 0; d < 12; d++)
                {
                    float a = d * (MathF.PI / 6f);
                    Vector3 dir = new(MathF.Sin(a), 0f, MathF.Cos(a));
                    if (map.Bvh.Raycast(eye, dir, 16f, out float hit, out _))
                    {
                        if (hit < 4.5f) cover++;
                    }
                    else open++;
                }

                int cx = (int)MathF.Round(pos.X / Step);
                int cz = (int)MathF.Round(pos.Z / Step);
                float sumY = 0f;
                int nearby = 0, space = 0;
                for (int dx = -cellRadius; dx <= cellRadius; dx++)
                {
                    for (int dz = -cellRadius; dz <= cellRadius; dz++)
                    {
                        if (!nav._byXZ.TryGetValue((cx + dx, cz + dz), out List<int>? list)) continue;
                        foreach (int j in list)
                        {
                            if (j == i) continue;
                            Vector3 q = nodes[j].Pos;
                            float ddx = q.X - pos.X, ddz = q.Z - pos.Z;
                            float hd2 = ddx * ddx + ddz * ddz;
                            if (hd2 > 81f) continue;
                            sumY += q.Y;
                            nearby++;
                            if (hd2 <= 6.25f && MathF.Abs(q.Y - pos.Y) < 1.2f) space++;
                        }
                    }
                }

                float height = nearby > 0 ? pos.Y - sumY / nearby : 0f;
                float coverFrac = cover / 12f;
                float openFrac = open / 12f;

                float coverScore = 4.5f * MathF.Exp(-MathF.Pow((coverFrac - 0.30f) / 0.18f, 2f));
                float openScore = 3.0f * Math.Clamp((openFrac - 0.22f) / 0.55f, 0f, 1f);
                float heightScore = Math.Clamp(height, -3f, 10f) * 1.1f;
                float chokeScore = degree <= 2 ? 2.5f : degree <= 4 ? 1.2f : degree <= 6 ? 0f : -2f;
                float spaceScore = space >= 2 ? (space <= 14 ? 1.5f : 0.4f) : -1.2f;
                float shapePenalty = coverFrac > 0.75f ? -2.5f : 0f;
                float exposedPenalty = coverFrac < 0.12f ? -2.0f : 0f;
                float score = coverScore + openScore + heightScore + chokeScore + spaceScore + shapePenalty + exposedPenalty;

                candidates.Add(new CampSpot { Node = i, Score = score, Cover = coverFrac, Open = openFrac, Height = height });
            }

            if (candidates.Count >= 24 || pass >= 2) break;
            if (spawnReach != null) spawnReach = null;
            else minComp = Math.Min(minComp, 200);
            candidates.Clear();
        }

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        List<CampSpot> picked = new(64);
        foreach (CampSpot c in candidates)
        {
            if (c.Score < 2.4f) break;
            Vector3 p = nodes[c.Node].Pos;
            bool tooClose = false;
            foreach (CampSpot q in picked)
            {
                Vector3 o = nodes[q.Node].Pos;
                float dx = p.X - o.X, dz = p.Z - o.Z;
                if (dx * dx + dz * dz < 64f && MathF.Abs(p.Y - o.Y) < 4f)
                {
                    tooClose = true;
                    break;
                }
            }
            if (tooClose) continue;
            picked.Add(c);
            if (picked.Count >= 64) break;
        }
        return picked.ToArray();
    }

    /// <summary>Компоненты, достижимые от любого спавна карты (битсет).
    /// Спавн может стоять в комнате без узлов (лифт), поэтому берём
    /// ближайший узел с запасом. null — проверить нельзя, фильтр не режем.</summary>
    private static int[]? BuildSpawnReach(MapData map, NavMesh nav)
    {
        if (map.Spawns.Length == 0) return null;
        List<int> seeds = new();
        foreach (SpawnPoint sp in map.Spawns)
        {
            // Сначала близко — так узел точно в той же комнате; если навмеша
            // рядом нет (лифт/триггер), берём с запасом.
            int node = nav.NearestNode(sp.Position, 6f, 4f, NodeFilter.Outgoing);
            if (node < 0) node = nav.NearestNode(sp.Position, 12f, 8f, NodeFilter.Outgoing);
            if (node < 0) node = nav.NearestNode(sp.Position, 6f, 4f);
            if (node >= 0) seeds.Add(node);
        }
        if (seeds.Count == 0) return null;
        nav.EnsureReachability();
        if (nav._compCount <= 0) return null;
        int[] union = new int[(nav._compCount + 31) >> 5];
        foreach (int seed in seeds)
        {
            int[] bits = nav.ReachBits(nav._comp![seed]);
            for (int w = 0; w < union.Length; w++) union[w] |= bits[w];
        }
        return union;
    }

    /// <summary>
    /// Adds links the geometry alone cannot express: teleport triggers and
    /// free-fly climb volumes. A teleport link starts on a node inside the
    /// trigger and lands on the closest node to its destination. Climb links
    /// join different levels of the same volume, so A* can route up ladders
    /// and shafts instead of declaring the high ground unreachable.
    /// </summary>
    private static void AddSpecialLinks(MapData map, NavMesh nav)
    {
        if (nav.Nodes.Length == 0) return;

        for (int t = 0; t < map.Teleports.Length; t++)
        {
            TeleportTrigger tp = map.Teleports[t];
            int dest = FindNodeNear(nav, tp.To, 6.0f, 3.5f, tp.Box);
            if (dest < 0) continue;

            int sources = 0;
            for (int i = 0; i < nav.Nodes.Length; i++)
            {
                if (i == dest) continue;
                if (!tp.Box.Contains(nav.Nodes[i].Pos, 0.35f)) continue;
                AddLink(nav.Nodes[i], dest, LinkKind.Teleport, 1.2f, t);
                sources++;
            }
            if (sources == 0)
            {
                int src = NearestNodeToBox(nav, tp.Box, 2.0f);
                if (src >= 0 && src != dest)
                    AddLink(nav.Nodes[src], dest, LinkKind.Teleport, 1.2f, t);
            }
        }

        for (int c = 0; c < map.Climbs.Length; c++)
        {
            ClimbVolume cl = map.Climbs[c];
            List<int> inside = new();
            for (int i = 0; i < nav.Nodes.Length; i++)
            {
                if (cl.Box.Contains(nav.Nodes[i].Pos, 0.25f)) inside.Add(i);
            }
            if (inside.Count == 0) continue;

            for (int a = 0; a < inside.Count; a++)
            {
                Node na = nav.Nodes[inside[a]];
                for (int b = a + 1; b < inside.Count; b++)
                {
                    Node nb = nav.Nodes[inside[b]];
                    float dy = nb.Pos.Y - na.Pos.Y;
                    if (MathF.Abs(dy) < 0.85f) continue;
                    float dx = nb.Pos.X - na.Pos.X;
                    float dz = nb.Pos.Z - na.Pos.Z;
                    float hd = MathF.Sqrt(dx * dx + dz * dz);
                    if (hd > 3.0f) continue;
                    // Climb — это free-fly объём: линк намеренно не ограничен
                    // MaxJumpUp/MaxJumpDist, иначе высокие шахты недостижимы.
                    float cost = MathF.Abs(dy) * 1.8f + hd + 0.8f;
                    AddLink(na, inside[b], LinkKind.Climb, cost, c);
                    AddLink(nb, inside[a], LinkKind.Climb, cost, c);
                }
            }

            // Landing may sit just above the trigger box (player leaves the
            // volume at the top). Tall shafts (the Playground zombie spawn)
            // have no node inside near the top, so the old short-volume-only
            // fallback left them disconnected: zombies circled in the pit
            // forever. Always look for a walkable landing just above the box.
            float minY = float.MaxValue;
            int low = -1;
            foreach (int i in inside)
            {
                float y = nav.Nodes[i].Pos.Y;
                if (y < minY) { minY = y; low = i; }
            }
            Vector3 center = new(
                (cl.Box.Min.X + cl.Box.Max.X) * 0.5f,
                cl.Box.Max.Y,
                (cl.Box.Min.Z + cl.Box.Max.Z) * 0.5f);
            // A ladder often starts a metre above the floor: the volume
            // itself has no node at the bottom, so the nearest walkable node
            // below it must become the takeoff.
            int takeoff = low;
            // The margin used by Contains can pull surface nodes into the
            // box; if the lowest "inside" node is already near the top, the
            // shaft has no bottom node and we need the floor underneath it.
            // Сравнивать надо с верхом объёма: у высоких шахт Playground
            // (box -3.5..3.5) узел на полу y=0 — это низ, а старый порог
            // Min.Y+1 считал его верхом и искал пол ниже дна шахты.
            if (takeoff < 0 || nav.Nodes[takeoff].Pos.Y > cl.Box.Max.Y - 1.0f)
                takeoff = FindNodeBelow(nav, center, cl.Box, 3.0f, 2.5f);
            if (takeoff >= 0)
            {
                int top = FindLandingAbove(nav, center, cl.Box, 4.0f, 3.5f);
                if (top >= 0 && nav.Nodes[top].Pos.Y > nav.Nodes[takeoff].Pos.Y + 0.8f)
                {
                    float cost = (nav.Nodes[top].Pos.Y - nav.Nodes[takeoff].Pos.Y) * 1.8f + 1f;
                    AddLink(nav.Nodes[takeoff], top, LinkKind.Climb, cost, c);
                    AddLink(nav.Nodes[top], takeoff, LinkKind.Climb, cost, c);
                }
            }
        }
    }

    private static void AddLink(Node from, int to, LinkKind kind, float cost, int aux)
    {
        foreach (Link link in from.Links)
        {
            if (link.To == to && link.Kind == kind) return;
        }
        from.Links.Add(new Link(to, kind, cost, aux));
    }

    /// <summary>The walkable floor node under a climb volume, used as the
    /// takeoff when the volume starts above the floor and contains no node
    /// at its bottom.</summary>
    private static int FindNodeBelow(NavMesh nav, Vector3 center, TriggerBox box, float maxDistance, float maxDepth)
    {
        int best = -1;
        float bestScore = float.MaxValue;
        for (int i = 0; i < nav.Nodes.Length; i++)
        {
            Vector3 p = nav.Nodes[i].Pos;
            if (p.Y > box.Min.Y + 0.3f) continue;
            if (p.Y < box.Min.Y - maxDepth) continue;
            float dx = p.X - center.X;
            float dz = p.Z - center.Z;
            float hd = MathF.Sqrt(dx * dx + dz * dz);
            if (hd > maxDistance) continue;
            float score = hd + (box.Min.Y - p.Y) * 1.2f;
            // Узкое горло шахты (0.44 м) часто оставляет нижний узел без
            // обычных линков: его соединит сам climb-линк. Такой узел не
            // отбрасываем, а штрафуем — иначе подъём вообще не начинается.
            if (nav.Nodes[i].Links.Count == 0) score += 2.0f;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    /// <summary>A walkable node just above a climb volume's top. The regular
    /// FindNodeNear excludes everything inside the box (with a 0.35 margin),
    /// which also throws away the surface node sitting right on the hatch.</summary>
    private static int FindLandingAbove(NavMesh nav, Vector3 center, TriggerBox box, float maxDistance, float maxHeight)
    {
        int best = -1;
        float bestScore = float.MaxValue;
        for (int i = 0; i < nav.Nodes.Length; i++)
        {
            Vector3 p = nav.Nodes[i].Pos;
            if (p.Y < box.Max.Y - 0.25f) continue;
            if (p.Y > box.Max.Y + maxHeight) continue;
            float dx = p.X - center.X;
            float dz = p.Z - center.Z;
            float hd = MathF.Sqrt(dx * dx + dz * dz);
            if (hd > maxDistance) continue;
            if (nav.Nodes[i].Links.Count == 0) continue;
            float score = hd + MathF.Abs(p.Y - box.Max.Y) * 1.5f;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    private static int FindNodeNear(NavMesh nav, Vector3 pos, float maxDistance, float maxHeight, TriggerBox exclude)
    {
        // A trigger often points at a decorative sliver with no walkable
        // neighbours. Landing there would strand the bot, so prefer a
        // connected node, widening the search before giving up: телепорт
        // Turbine целился в узел без линков, и бот застревал на выходе.
        int bestAny = -1;
        float bestAnyScore = float.MaxValue;
        for (int pass = 0; pass < 3; pass++)
        {
            float reach = pass switch { 0 => 1.0f, 1 => 1.8f, _ => 2.8f };
            float maxDist = maxDistance * reach;
            float maxH = maxHeight * reach;
            int best = -1;
            float bestScore = float.MaxValue;
            for (int i = 0; i < nav.Nodes.Length; i++)
            {
                Vector3 p = nav.Nodes[i].Pos;
                if (exclude.Contains(p, 0.35f)) continue;
                float dy = MathF.Abs(p.Y - pos.Y);
                if (dy > maxH) continue;
                float dx = p.X - pos.X;
                float dz = p.Z - pos.Z;
                float hd = MathF.Sqrt(dx * dx + dz * dz);
                if (hd > maxDist) continue;
                float score = hd + dy * 2.0f;
                if (bestAny < 0 && score < bestAnyScore)
                {
                    bestAnyScore = score;
                    bestAny = i;
                }
                if (nav.Nodes[i].Links.Count > 0 && score < bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            if (best >= 0) return best;
        }
        return bestAny;
    }

    private static int NearestNodeToBox(NavMesh nav, TriggerBox box, float maxDistance)
    {
        int best = -1;
        float bestScore = float.MaxValue;
        for (int i = 0; i < nav.Nodes.Length; i++)
        {
            Vector3 p = nav.Nodes[i].Pos;
            float ox = MathF.Max(0f, MathF.Max(box.Min.X - p.X, p.X - box.Max.X));
            float oz = MathF.Max(0f, MathF.Max(box.Min.Z - p.Z, p.Z - box.Max.Z));
            float oy = MathF.Max(0f, MathF.Max(box.Min.Y - p.Y, p.Y - box.Max.Y));
            float score = MathF.Sqrt(ox * ox + oz * oz) + oy * 2.0f;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return bestScore <= maxDistance ? best : -1;
    }

    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> path, List<bool> jumps, List<byte>? kinds = null)
        => FindPath(from, to, path, jumps, kinds, out _);

    /// <summary>
    /// Finds a route to a point. Start and goal nodes are chosen with a height
    /// penalty so a player standing on a platform is not replaced by the floor
    /// directly underneath it.
    /// <para>nearest = маршрут закончился в ближайшей достижимой к цели точке,
    /// потому что сама цель недостижима (односторонний дроп, другой остров).</para>
    /// </summary>
    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> path, List<bool> jumps, List<byte>? kinds, out bool nearest)
    {
        path.Clear();
        jumps.Clear();
        kinds?.Clear();
        nearest = false;
        if (Nodes.Length == 0) return false;

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // Старт и цель ищем среди связанных узлов. В узких проходах
        // вокселизация оставляет узлы без линков (щель 1 м у ящика Office):
        // они ближе всех, но за них нельзя даже шагнуть, и старый выбор
        // заканчивал маршрут сразу. Изолированный узел — последний вариант.
        List<int> starts = NearestNodes(from, 4.5f, 2.8f, 4, NodeFilter.Outgoing);
        if (starts.Count == 0) starts = NearestNodes(from, 7.0f, 5.0f, 4, NodeFilter.Outgoing);
        if (starts.Count == 0) starts = NearestNodes(from, 4.5f, 2.8f, 2);
        if (starts.Count == 0) starts = NearestNodes(from, 7.0f, 5.0f, 2);
        if (starts.Count == 0)
        {
            FailStart++;
            return false;
        }

        List<int> goals = NearestNodes(to, 6.0f, 3.2f, 8, NodeFilter.Connected);
        if (goals.Count == 0) goals = NearestNodes(to, 8.0f, 5.5f, 8, NodeFilter.Connected);
        if (goals.Count == 0) goals = NearestNodes(to, 6.0f, 3.2f, 8);
        if (goals.Count == 0) goals = NearestNodes(to, 8.0f, 5.5f, 8);
        if (goals.Count == 0)
        {
            FailGoal++;
            return false;
        }
        DiagNearMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        EnsureComponents();

        bool compFail = false;
        if (Search(starts, goals, ref compFail)) return true;

        if (compFail)
        {
            // The closest nodes can be on the wrong side of a wall or on a
            // different floor. Widen the goal search before giving up.
            List<int> wide = NearestNodes(to, 14f, 6f, 16);
            if (wide.Count > 0 && Search(starts, wide, ref compFail)) return true;
            FailComp++;
            // Цель недостижима направленно (drop-линки односторонние).
            // Ведём бота к ближайшей реально достижимой точке, а не в стену.
            if (SearchNearest(starts, to, path, jumps, kinds))
            {
                nearest = true;
                return true;
            }
        }
        return false;

        bool Search(List<int> startList, List<int> goalList, ref bool anyCompFail)
        {
            int[] comp = _comp!;
            foreach (int start in startList)
            {
                int sc = comp[start];
                // Битсет достижимости берём один на старт, а не на каждую пару.
                int[] reach = ReachBits(sc);
                foreach (int goal in goalList)
                {
                    // Раньше требовался общий SCC у старта и цели. Но drop-линки
                    // односторонние: маршрут «вниз/вверх по уровню» ложно
                    // считался невозможным. Теперь достаточно достижимости.
                    // A* по-прежнему не запускаем в заведомо мёртвую сторону.
                    if (comp[goal] != sc && !BitHas(reach, comp[goal]))
                    {
                        anyCompFail = true;
                        continue;
                    }

                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    _capHit = false;
                    bool ok = TryAStar(start, goal, out List<int> seq, out List<LinkKind> seqKind);
                    DiagAstarMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (ok)
                    {
                        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                        BuildSmoothedPath(seq, seqKind, path, jumps, kinds);
                        DiagSmoothMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t2) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        return path.Count > 0;
                    }
                    if (!_capHit) FailAstar++;
                }
            }
            return false;
        }
    }

    /// <summary>Цель недостижима: ищем ближайший к ней узел, до которого
    /// старт реально дойдёт, и строим маршрут туда. Бот идёт к разумной
    /// промежуточной точке вместо того, чтобы упираться в геометрию.</summary>
    private bool SearchNearest(List<int> starts, Vector3 to, List<Vector3> path, List<bool> jumps, List<byte>? kinds)
    {
        // Два прохода: сначала 64 ближайших узла, потом заметно шире.
        // В Turbine цель стоит на ящике 3x3 м, и в первые 64 попадали
        // только узлы его крышки, до которых не дойти никогда. Без второго
        // прохода функция возвращала «пути нет» вместо точки у подножия.
        if (TryNearestPool(starts, to, NearestNodes(to, 22f, 9f, 64, NodeFilter.Outgoing), path, jumps, kinds)) return true;
        return TryNearestPool(starts, to, NearestNodes(to, 45f, 24f, 256, NodeFilter.Outgoing), path, jumps, kinds);
    }

    private bool TryNearestPool(List<int> starts, Vector3 to, List<int> pool,
        List<Vector3> path, List<bool> jumps, List<byte>? kinds)
    {
        if (pool.Count == 0) return false;
        int bestStart = -1, bestGoal = -1;
        float bestScore = float.MaxValue;
        float startScore = float.MaxValue;
        int[] comp = _comp!;
        foreach (int start in starts)
        {
            Vector3 sp = Nodes[start].Pos;
            // Та же метрика, что у NearestNodes: горизонталь + высота.
            float mine = Horizontal(sp, to) + MathF.Abs(sp.Y - to.Y) * 2.4f;
            if (mine < startScore) startScore = mine;
            int sc = comp[start];
            int[] reach = ReachBits(sc);
            foreach (int goal in pool)
            {
                if (goal == start) continue;
                if (comp[goal] != sc && !BitHas(reach, comp[goal])) continue;
                Vector3 gp = Nodes[goal].Pos;
                float score = Horizontal(gp, to) + MathF.Abs(gp.Y - to.Y) * 2.4f;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestGoal = goal;
                    bestStart = start;
                }
            }
        }
        // Достижимая точка должна быть заметно ближе к цели, чем старт,
        // иначе это топтание на месте: пусть бот возьмёт роум/патруль.
        if (bestGoal < 0 || bestScore > startScore - 1.0f) return false;
        if (!TryAStar(bestStart, bestGoal, out List<int> seq, out List<LinkKind> seqKind)) return false;
        BuildSmoothedPath(seq, seqKind, path, jumps, kinds);
        return path.Count > 1;
    }

    private static float Horizontal(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    public static double DiagNearMs, DiagAstarMs, DiagSmoothMs;
    public static long FailStart, FailGoal, FailAstar, FailCap, FailComp;
    private static bool _capHit;

    /// <summary>Strongly connected components (Kosaraju) over the nav links.
    /// Different SCCs no longer mean "no path" (drops are one-way), so the
    /// result feeds the condensation DAG used for reachability checks.</summary>
    private void EnsureComponents()
    {
        if (_comp != null && _comp.Length == Nodes.Length) return;
        int n = Nodes.Length;
        int[] comp = new int[n];
        if (n == 0) { _comp = comp; _compCount = 0; _compStart = null; _reachAll = null; _reachLazy = null; return; }

        int[] start = new int[n + 1];
        for (int i = 0; i < n; i++) start[i + 1] = start[i] + Nodes[i].Links.Count;
        int m = start[n];
        int[] adj = new int[m];
        int[] rstart = new int[n + 1];
        for (int i = 0; i < n; i++)
            foreach (Link l in Nodes[i].Links) rstart[l.To + 1]++;
        for (int i = 0; i < n; i++) rstart[i + 1] += rstart[i];
        int[] radj = new int[m];
        int[] fill = new int[n];
        int[] rfill = new int[n];
        for (int i = 0; i < n; i++)
        {
            foreach (Link l in Nodes[i].Links)
            {
                adj[start[i] + fill[i]++] = l.To;
                radj[rstart[l.To] + rfill[l.To]++] = i;
            }
        }

        int[] order = new int[n];
        bool[] seen = new bool[n];
        int[] stack = new int[n];
        int[] edge = new int[n];
        int oc = 0;
        for (int s = 0; s < n; s++)
        {
            if (seen[s]) continue;
            int top = 0;
            stack[top] = s;
            edge[top] = start[s];
            top++;
            seen[s] = true;
            while (top > 0)
            {
                int cur = stack[top - 1];
                int e = edge[top - 1];
                if (e < start[cur + 1])
                {
                    edge[top - 1] = e + 1;
                    int to = adj[e];
                    if (!seen[to])
                    {
                        seen[to] = true;
                        stack[top] = to;
                        edge[top] = start[to];
                        top++;
                    }
                }
                else
                {
                    order[oc++] = cur;
                    top--;
                }
            }
        }

        for (int i = 0; i < n; i++) comp[i] = -1;
        int cid = 0;
        for (int k = n - 1; k >= 0; k--)
        {
            int s = order[k];
            if (comp[s] >= 0) continue;
            int top = 0;
            stack[top++] = s;
            comp[s] = cid;
            while (top > 0)
            {
                int cur = stack[--top];
                for (int e = rstart[cur]; e < rstart[cur + 1]; e++)
                {
                    int to = radj[e];
                    if (comp[to] >= 0) continue;
                    comp[to] = cid;
                    stack[top++] = to;
                }
            }
            cid++;
        }
        _comp = comp;
        _compCount = cid;
        _compStart = null;
        _reachAll = null;
        _reachLazy = null;
    }

    /// <summary>DAG компонент (конденсация) для проверки достижимости.
    /// Дубли рёбер не убираем: их немного (единицы тысяч), а visited-метка
    /// в обходе и так отсекает повторные заходы.</summary>
    private void EnsureCondensation()
    {
        EnsureComponents();
        if (_compStart != null) return;
        int c = _compCount;
        if (c <= 0)
        {
            _compStart = Array.Empty<int>();
            _compAdj = Array.Empty<int>();
            return;
        }
        int[] start = new int[c + 1];
        int[] comp = _comp!;
        for (int i = 0; i < Nodes.Length; i++)
            foreach (Link link in Nodes[i].Links)
                if (comp[i] != comp[link.To]) start[comp[i] + 1]++;
        for (int i = 0; i < c; i++) start[i + 1] += start[i];
        int[] adj = new int[start[c]];
        int[] fill = new int[c];
        for (int i = 0; i < Nodes.Length; i++)
        {
            int a = comp[i];
            foreach (Link link in Nodes[i].Links)
            {
                int b = comp[link.To];
                if (a == b) continue;
                adj[start[a] + fill[a]++] = b;
            }
        }
        _compStart = start;
        _compAdj = adj;
        if (_reachMark.Length < c) _reachMark = new int[c];
        if (_reachStack.Length < c) _reachStack = new int[c];
    }

    /// <summary>Готовит конденсацию и (на небольших картах) битсеты
    /// достижимости сразу для всех компонент. Не сериализуется в кэш:
    /// из линков пересчитывается за миллисекунды.</summary>
    public void EnsureReachability()
    {
        EnsureCondensation();
        if (_compCount <= 0 || _compCount > EagerReachComps || _reachAll != null) return;
        int[][] all = new int[_compCount][];
        for (int c = 0; c < _compCount; c++) all[c] = ComputeReach(c);
        _reachAll = all;
    }

    /// <summary>Битсет компонент, достижимых из comp по направленным линкам.
    /// Для больших карт считается обходом конденсации по требованию и
    /// кэшируется: один битсет — компонент/8 байт, кэш ограничен.</summary>
    private int[] ReachBits(int comp)
    {
        EnsureCondensation();
        if (_compCount <= 0 || comp < 0 || comp >= _compCount) return Array.Empty<int>();
        // Кэш после LoadCache: на небольшой карте достраиваем сразу все
        // битсеты (это доли миллисекунды), большая идёт ленивым путём.
        if (_reachAll == null && _compCount <= EagerReachComps) EnsureReachability();
        if (_reachAll != null) return _reachAll[comp];
        _reachLazy ??= new Dictionary<int, int[]>();
        if (_reachLazy.TryGetValue(comp, out int[]? cached)) return cached;
        int[] bits = ComputeReach(comp);
        if (_reachLazy.Count >= ReachCacheLimit) _reachLazy.Clear();
        _reachLazy[comp] = bits;
        return bits;
    }

    /// <summary>Обход конденсации от одной компоненты; visited-маска —
    /// общая на весь навмеш, чтобы не выделять bool[] на каждый запрос.</summary>
    private int[] ComputeReach(int comp)
    {
        EnsureCondensation();
        int c = _compCount;
        int[] bits = new int[(c + 31) >> 5];
        if (comp < 0 || comp >= c) return bits;
        int tick = ++_reachTick;
        int top = 0;
        int[] cstart = _compStart!;
        int[] cadj = _compAdj!;
        int[] stack = _reachStack;
        int[] mark = _reachMark;
        stack[top++] = comp;
        mark[comp] = tick;
        bits[comp >> 5] |= 1 << (comp & 31);
        while (top > 0)
        {
            int cur = stack[--top];
            for (int e = cstart[cur]; e < cstart[cur + 1]; e++)
            {
                int to = cadj[e];
                if (mark[to] == tick) continue;
                mark[to] = tick;
                bits[to >> 5] |= 1 << (to & 31);
                stack[top++] = to;
            }
        }
        return bits;
    }

    private static bool BitHas(int[] bits, int index)
    {
        if (index < 0 || (index >> 5) >= bits.Length) return false;
        return (bits[index >> 5] & (1 << (index & 31))) != 0;
    }

    private bool TryAStar(int start, int goal, out List<int> seq, out List<LinkKind> seqKind)
    {
        seq = new List<int>();
        seqKind = new List<LinkKind>();
        EnsureArrays();
        _query++;
        PriorityQueue<int, float> open = new();
        _seen[start] = _query;
        _closed[start] = 0;
        _g[start] = 0f;
        _came[start] = -1;
        _cameKind[start] = LinkKind.Walk;
        open.Enqueue(start, Heuristic(start, goal));

        int expanded = 0;
        while (open.TryDequeue(out int current, out _))
        {
            if (_closed[current] == _query) continue;
            _closed[current] = _query;
            if (current == goal) break;
            if (++expanded > Nodes.Length + 64)
            {
                FailCap++;
                _capHit = true;
                return false;
            }

            foreach (Link link in Nodes[current].Links)
            {
                if (_closed[link.To] == _query) continue;
                float next = _g[current] + link.Cost;
                if (_seen[link.To] == _query && next >= _g[link.To]) continue;
                _seen[link.To] = _query;
                _g[link.To] = next;
                _came[link.To] = current;
                _cameKind[link.To] = link.Kind;
                open.Enqueue(link.To, next + Heuristic(link.To, goal));
            }
        }

        if (_closed[goal] != _query) return false;

        List<int> reversed = new();
        for (int node = goal; node != -1; node = _came[node])
        {
            reversed.Add(node);
            if (reversed.Count > 20000) break;
        }
        reversed.Reverse();
        seq.AddRange(reversed);
        seqKind.Add(LinkKind.Walk);
        for (int i = 1; i < reversed.Count; i++) seqKind.Add(_cameKind[reversed[i]]);
        return true;
    }

    private void BuildSmoothedPath(List<int> seq, List<LinkKind> seqKind, List<Vector3> path, List<bool> jumps, List<byte>? kinds)
    {
        if (seq.Count == 0) return;
        path.Add(Nodes[seq[0]].Pos);
        jumps.Add(false);
        kinds?.Add((byte)LinkKind.Walk);
        if (seq.Count == 1) return;

        int cur = 0;
        while (cur < seq.Count - 1)
        {
            int best = cur + 1;
            for (int k = cur + 2; k < seq.Count && k <= cur + 5; k++)
            {
                bool hasSpecial = false;
                for (int m = cur + 1; m <= k; m++)
                {
                    if (seqKind[m] == LinkKind.Jump || seqKind[m] == LinkKind.Climb ||
                        seqKind[m] == LinkKind.Teleport) { hasSpecial = true; break; }
                }
                if (hasSpecial) break;
                if (!WalkLine(Nodes[seq[cur]].Pos, Nodes[seq[k]].Pos)) break;
                best = k;
            }
            path.Add(Nodes[seq[best]].Pos);
            jumps.Add(seqKind[best] == LinkKind.Jump);
            kinds?.Add((byte)seqKind[best]);
            cur = best;
        }
    }

    private bool WalkLine(Vector3 a, Vector3 b)
    {
        if (_map == null) return true;
        List<int> cache = new();
        if (!GroundContinuous(_map, a, b, cache)) return false;

        // GroundContinuous samples only a few points. Check the whole segment
        // with an agent-sized capsule so path smoothing cannot cut a corner
        // through a thin wall or a door frame.
        float dist = (b - a).Length();
        int steps = Math.Max(2, (int)MathF.Ceiling(dist / 0.25f));
        for (int i = 1; i < steps; i++)
        {
            Vector3 p = Vector3.Lerp(a, b, i / (float)steps);
            if (!Collision.PointFree(_map, p, AgentRadius, cache)) return false;
        }
        return true;
    }

    /// <summary>Nearest node with a vertical penalty; best matches the caller's level.</summary>
    public int ComponentAt(Vector3 pos)
    {
        int node = NearestNode(pos, 6.0f, 4.0f);
        return node >= 0 ? ComponentOf(node) : -1;
    }

    public int ComponentOf(int node)
    {
        EnsureComponents();
        return _comp != null && node >= 0 && node < _comp.Length ? _comp[node] : -1;
    }

    /// <summary>Достижим ли узел node из компоненты fromComp по направленным
    /// линкам (drop-линки односторонние, поэтому «один SCC» — не ответ).
    /// Используется кемпами и выбором целей, чтобы не платить за мёртвый A*.</summary>
    public bool CanReachComp(int fromComp, int node)
    {
        EnsureReachability();
        if (fromComp < 0 || fromComp >= _compCount || node < 0 || node >= Nodes.Length) return false;
        int b = _comp![node];
        if (b == fromComp) return true;
        return BitHas(ReachBits(fromComp), b);
    }

    public int NearestNode(Vector3 position, float maxDistance, float maxHeight, NodeFilter filter = NodeFilter.Any)
    {
        List<int> list = NearestNodes(position, maxDistance, maxHeight, 1, filter);
        return list.Count > 0 ? list[0] : -1;
    }

    /// <summary>Nearest nodes, accelerated by a coarse 3D grid. The old scan
    /// walked all 10-35k nodes on every path query, which is what starved the
    /// bot thread once 100+ bots were online.</summary>
    public List<int> NearestNodes(Vector3 position, float maxDistance, float maxHeight, int count, NodeFilter filter = NodeFilter.Any)
    {
        List<(int Index, float Score)> best = new(count + 1);
        EnsureGrid();
        if (filter == NodeFilter.Connected) EnsureInDegrees();

        int cx = (int)MathF.Floor(position.X / GridCell);
        int cy = (int)MathF.Floor(position.Y / GridCell);
        int cz = (int)MathF.Floor(position.Z / GridCell);
        int rx = (int)MathF.Ceiling(maxDistance / GridCell);
        int ry = (int)MathF.Ceiling(maxHeight / GridCell);

        for (int ix = cx - rx; ix <= cx + rx; ix++)
        {
            for (int iy = cy - ry; iy <= cy + ry; iy++)
            {
                for (int iz = cz - rx; iz <= cz + rx; iz++)
                {
                    long key = GridKey(ix, iy, iz);
                    if (_grid == null || !_grid.TryGetValue(key, out List<int>? list)) continue;
                    foreach (int i in list)
                    {
                        if (filter != NodeFilter.Any && !IsGraphNode(i, filter)) continue;
                        Vector3 node = Nodes[i].Pos;
                        float dy = MathF.Abs(node.Y - position.Y);
                        if (dy > maxHeight) continue;
                        float dx = node.X - position.X;
                        float dz = node.Z - position.Z;
                        float hd = MathF.Sqrt(dx * dx + dz * dz);
                        if (hd > maxDistance) continue;
                        float score = hd + dy * 2.4f;
                        if (best.Count == count && score >= best[^1].Score) continue;
                        int at = best.Count;
                        while (at > 0 && best[at - 1].Score > score) at--;
                        best.Insert(at, (i, score));
                        if (best.Count > count) best.RemoveAt(best.Count - 1);
                    }
                }
            }
        }

        List<int> result = new(best.Count);
        foreach ((int index, _) in best) result.Add(index);
        return result;
    }

    private void EnsureGrid()
    {
        if (_grid != null || Nodes.Length == 0) return;
        _grid = new Dictionary<long, List<int>>(Nodes.Length);
        for (int i = 0; i < Nodes.Length; i++)
        {
            Vector3 p = Nodes[i].Pos;
            long key = GridKey(
                (int)MathF.Floor(p.X / GridCell),
                (int)MathF.Floor(p.Y / GridCell),
                (int)MathF.Floor(p.Z / GridCell));
            if (!_grid.TryGetValue(key, out List<int>? list))
            {
                list = new List<int>();
                _grid[key] = list;
            }
            list.Add(i);
        }
    }

    private bool IsGraphNode(int i, NodeFilter filter)
    {
        if (Nodes[i].Links.Count > 0) return true;
        if (filter == NodeFilter.Outgoing) return false;
        return _inDeg != null && _inDeg[i] > 0;
    }

    /// <summary>Входящие линки нужны только фильтру Connected: верх шахты
    /// или площадка телепорта может не иметь исходящих, но быть достижимой.
    /// Считается один раз, линки после сборки не меняются.</summary>
    private void EnsureInDegrees()
    {
        if (_inDeg != null && _inDeg.Length == Nodes.Length) return;
        _inDeg = new int[Nodes.Length];
        foreach (Node node in Nodes)
            foreach (Link link in node.Links)
                if (link.To >= 0 && link.To < _inDeg.Length) _inDeg[link.To]++;
    }

    private static long GridKey(int x, int y, int z)
    {
        // Maps are far smaller than +/-4096 cells and the cell is 3 m.
        return ((long)(x + 4096) << 26) | ((long)(y + 4096) << 13) | (long)(z + 4096);
    }

    public int RandomNode(Random rng) => Nodes.Length == 0 ? -1 : rng.Next(Nodes.Length);

    /// <summary>Random node at least minY high, for high-ground roaming goals.</summary>
    public int RandomNodeAbove(Random rng, float minY)
    {
        if (Nodes.Length == 0) return -1;
        int count = 0;
        for (int i = 0; i < Nodes.Length; i++)
            if (Nodes[i].Pos.Y >= minY) count++;
        if (count == 0) return rng.Next(Nodes.Length);
        int pick = rng.Next(count);
        for (int i = 0; i < Nodes.Length; i++)
        {
            if (Nodes[i].Pos.Y < minY) continue;
            if (pick-- == 0) return i;
        }
        return rng.Next(Nodes.Length);
    }

    /// <summary>Random node close to a point of interest (teleport, climb, cover).</summary>
    public int RandomNodeNear(Random rng, Vector3 pos, float radius)
    {
        if (Nodes.Length == 0) return -1;
        List<int> hits = new();
        float r2 = radius * radius;
        for (int i = 0; i < Nodes.Length; i++)
        {
            Vector3 p = Nodes[i].Pos;
            if (MathF.Abs(p.Y - pos.Y) > 6f) continue;
            float dx = p.X - pos.X;
            float dz = p.Z - pos.Z;
            if (dx * dx + dz * dz <= r2) hits.Add(i);
        }
        return hits.Count > 0 ? hits[rng.Next(hits.Count)] : -1;
    }

    /// <summary>Random node inside a trigger volume, or -1 when it has none.</summary>
    public int RandomNodeInBox(Random rng, TriggerBox box, float pad = 0.3f)
    {
        if (Nodes.Length == 0) return -1;
        List<int> hits = new();
        for (int i = 0; i < Nodes.Length; i++)
            if (box.Contains(Nodes[i].Pos, pad)) hits.Add(i);
        return hits.Count > 0 ? hits[rng.Next(hits.Count)] : -1;
    }

    /// <summary>Random dead-end node: fewer links usually means cover or a corner.</summary>
    public int RandomNodeHide(Random rng)
    {
        if (Nodes.Length == 0) return -1;
        List<int> hits = new();
        for (int i = 0; i < Nodes.Length; i++)
            if (Nodes[i].Links.Count <= 2) hits.Add(i);
        return hits.Count > 0 ? hits[rng.Next(hits.Count)] : rng.Next(Nodes.Length);
    }

    private void EnsureArrays()
    {
        if (_g.Length == Nodes.Length) return;
        _g = new float[Nodes.Length];
        _came = new int[Nodes.Length];
        _cameKind = new LinkKind[Nodes.Length];
        _seen = new int[Nodes.Length];
        _closed = new int[Nodes.Length];
        _query = 0;
    }

    private float Heuristic(int from, int to)
    {
        Vector3 a = Nodes[from].Pos;
        Vector3 b = Nodes[to].Pos;
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz) + MathF.Abs(a.Y - b.Y) * 0.55f;
    }

    /// <summary>True when the floor is continuous enough to walk between the points.</summary>
    private static bool GroundContinuous(MapData map, Vector3 a, Vector3 b, List<int> cache)
    {
        float top = MathF.Max(a.Y, b.Y);
        for (int k = 1; k <= 4; k++)
        {
            float t = k / 5f;
            Vector3 p = Vector3.Lerp(a, b, t);
            float expected = a.Y + (b.Y - a.Y) * t;

            Vector3 origin = new(p.X, expected + 0.55f, p.Z);
            if (!map.Bvh.Raycast(origin, -Vector3.UnitY, 1.15f, out float hit, out _)) return false;
            float ground = origin.Y - hit;
            if (MathF.Abs(ground - expected) > 0.42f) return false;

            Vector3 probe = new(p.X, ground + 0.06f, p.Z);
            if (!Collision.PointFree(map, probe, AgentRadius, cache)) return false;
            if (map.Bvh.Raycast(probe + new Vector3(0f, 0.2f, 0f), Vector3.UnitY,
                    Collision.CapsuleHeight - 0.25f, out _, out _)) return false;

            // Make sure we did not just hit the top of a wall/roof far above the lower point.
            if (ground > top + 0.25f) return false;
        }
        return true;
    }

    private static bool DropClear(MapData map, Vector3 a, Vector3 b, float horizontal)
    {
        Vector3 d = b - a;
        d.Y = 0f;
        float len = d.Length();
        if (len < 0.05f) return false;
        d /= len;
        float reach = MathF.Min(horizontal, len) - 0.12f;
        if (reach <= 0f) return true;

        // Check the capsule at knee and head height: railings, glass and
        // low walls must block a drop, not just the floor.
        if (map.Bvh.Raycast(a + new Vector3(0f, 0.45f, 0f), d, reach, out _, out _)) return false;
        if (map.Bvh.Raycast(a + new Vector3(0f, 1.35f, 0f), d, reach, out _, out _)) return false;
        return true;
    }

    private static bool JumpClear(MapData map, Vector3 a, Vector3 b, List<int> cache)
    {
        float top = MathF.Max(a.Y, b.Y);
        for (int k = 1; k <= 5; k++)
        {
            Vector3 p = Vector3.Lerp(a, b, k / 6f);
            Vector3 probe = new(p.X, top + 0.12f, p.Z);
            if (!Collision.PointFree(map, probe, AgentRadius, cache)) return false;
        }

        if (!map.TryGroundHeight(b, 0.20f, 0.55f, out float land)) return false;
        if (MathF.Abs(land - b.Y) > 0.30f) return false;

        if (map.Bvh.Raycast(b + new Vector3(0f, 0.2f, 0f), Vector3.UnitY,
                Collision.CapsuleHeight - 0.25f, out _, out _)) return false;
        if (map.Bvh.Raycast(a + new Vector3(0f, 0.2f, 0f), Vector3.UnitY,
                Collision.CapsuleHeight - 0.25f, out _, out _)) return false;
        return true;
    }

    private static bool PointInTriangle(float px, float pz, in Tri t, out float y)
    {
        float ax = t.A.X, az = t.A.Z;
        float bx = t.B.X, bz = t.B.Z;
        float cx = t.C.X, cz = t.C.Z;

        float det = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
        if (MathF.Abs(det) < 1e-7f)
        {
            y = 0f;
            return false;
        }

        float l1 = ((bz - cz) * (px - cx) + (cx - bx) * (pz - cz)) / det;
        float l2 = ((cz - az) * (px - cx) + (ax - cx) * (pz - cz)) / det;
        float l3 = 1f - l1 - l2;
        if (l1 < -0.03f || l2 < -0.03f || l3 < -0.03f)
        {
            y = 0f;
            return false;
        }

        y = l1 * t.A.Y + l2 * t.B.Y + l3 * t.C.Y;
        return true;
    }
}
