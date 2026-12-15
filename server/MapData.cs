using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Linq;
using System.Text.Json;

namespace VlalStrike.Server;

public struct SpawnPoint
{
    public Vector3 Position;
    public Vector3 Euler;
    public Vector3 Size;
    public byte Team;
    public byte Flags;
}

public struct Tri
{
    public Vector3 A, B, C;
    public Vector3 Normal;
    public Vector3 Min, Max;
}

public struct BlockDef
{
    /// <summary>Unique key inside one map; props "id".</summary>
    public int Id;
    /// <summary>The scene ZombieBlock.ID; props "source_id". The client groups
    /// damage by it (PhotonAddDamage walks every block with that ID), so several
    /// barricade pieces share one value on purpose.</summary>
    public int SourceId;
    public int Button;
    public int Hp;
    public string Name;
    public Vector3 Min;
    public Vector3 Max;

    public TriggerBox Box => new() { Min = Min, Max = Max };
}

public struct ButtonDef
{
    public int Button;
    public byte Team;
    public string Name;
    public Vector3 Min;
    public Vector3 Max;

    public TriggerBox Box => new() { Min = Min, Max = Max };
}

public sealed class MapData
{
    public string Name = "";
    public string Category = "";
    public string FilePath = "";
    /// <summary>True when the bytes came from the archive built into the assembly.</summary>
    public bool Embedded;
    /// <summary>Source identity for the nav cache: byte length and write ticks.</summary>
    public long SourceSize;
    public long SourceTicks;
    public string Variant = "default";
    public string Key = "";
    public Vector3 Min;
    public Vector3 Max;
    public SpawnPoint[] Spawns = Array.Empty<SpawnPoint>();
    public int BlueIndex = -1;
    public int RedIndex = -1;
    public int[] RandomIndices = Array.Empty<int>();
    public int[] ValidSpawns = Array.Empty<int>();
    public Tri[] Solid = Array.Empty<Tri>();
    public Tri[] Triggers = Array.Empty<Tri>();
    /// <summary>Triangles for navmesh baking: mesh triangles plus box faces.</summary>
    public Tri[] NavSolid = Array.Empty<Tri>();
    /// <summary>Primitive colliders (oriented boxes, spheres, capsules) from the Unity dump.</summary>
    public Shape[] Shapes = Array.Empty<Shape>();
    /// <summary>For every triangle in Solid, the index of the collider it came from.</summary>
    public int[] TriangleShape = Array.Empty<int>();

    /// <summary>Per Solid triangle: belongs to a solid body, back-face cull skipped.</summary>
    public bool[] TwoSided = Array.Empty<bool>();
    /// <summary>"legacy" or the Unity version the geometry was exported from.</summary>
    public string GeometrySource = "legacy";
    public MapGeometry? Geometry;
    public TeleportTrigger[] Teleports = Array.Empty<TeleportTrigger>();
    public ClimbVolume[] Climbs = Array.Empty<ClimbVolume>();
    public BlockDef[] Blocks = Array.Empty<BlockDef>();
    public ButtonDef[] Buttons = Array.Empty<ButtonDef>();
    public Bvh Bvh = null!;

    public bool IsZombie => Variant == "zombie";

    public static MapData Load(string path)
    {
        using FileStream stream = File.OpenRead(path);
        MapData map = Load(stream, path);
        map.SourceSize = stream.Length;
        map.SourceTicks = File.GetLastWriteTimeUtc(path).Ticks;
        return map;
    }

    /// <summary>
    /// Parse a map from any stream. <paramref name="sourcePath"/> is only an
    /// identity used in logs and for the nav cache; it need not exist on disk.
    /// </summary>
    public static MapData Load(Stream stream, string sourcePath)
    {
        using BinaryReader br = new(stream, Encoding.UTF8, leaveOpen: true);
        string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
        if (magic != "VLMAP001")
            throw new InvalidDataException("bad map magic in " + sourcePath);
        uint version = br.ReadUInt32();
        if (version != 1 && version != 2)
            throw new InvalidDataException("unsupported map version " + version);

        MapData map = new()
        {
            Name = br.ReadString(),
            Category = br.ReadString(),
            FilePath = sourcePath,
            Variant = version >= 2 ? br.ReadString() : "default"
        };
        map.Min = ReadVec3(br);
        map.Max = ReadVec3(br);

        int spawnCount = checked((int)br.ReadUInt32());
        map.Spawns = new SpawnPoint[spawnCount];
        for (int i = 0; i < spawnCount; i++)
        {
            map.Spawns[i] = new SpawnPoint
            {
                Position = ReadVec3(br),
                Euler = ReadVec3(br),
                Size = ReadVec3(br),
                Team = br.ReadByte(),
                Flags = br.ReadByte()
            };
        }

        map.BlueIndex = br.ReadInt32();
        map.RedIndex = br.ReadInt32();
        int randomCount = checked((int)br.ReadUInt32());
        map.RandomIndices = new int[randomCount];
        for (int i = 0; i < randomCount; i++) map.RandomIndices[i] = br.ReadInt32();

        int solidCount = checked((int)br.ReadUInt32());
        map.Solid = new Tri[solidCount];
        for (int i = 0; i < solidCount; i++)
        {
            Vector3 a = ReadVec3(br);
            Vector3 b = ReadVec3(br);
            Vector3 c = ReadVec3(br);
            map.Solid[i] = MakeTri(a, b, c);
        }

        int triggerCount = checked((int)br.ReadUInt32());
        map.Triggers = new Tri[triggerCount];
        for (int i = 0; i < triggerCount; i++)
        {
            Vector3 a = ReadVec3(br);
            Vector3 b = ReadVec3(br);
            Vector3 c = ReadVec3(br);
            map.Triggers[i] = MakeTri(a, b, c);
        }

        map.Bvh = new Bvh(map.Solid);
        map.NavSolid = map.Solid;

        // Some exported maps contain placeholder spawns at (0,0,0) and list
        // them in RandomIndices. Using those puts players inside the floor or
        // on top of the ceiling, so keep only spawns that lie inside the map.
        List<int> valid = new();
        for (int i = 0; i < map.Spawns.Length; i++)
        {
            Vector3 p = map.Spawns[i].Position;
            if (p.X < map.Min.X - 1f || p.X > map.Max.X + 1f) continue;
            if (p.Y < map.Min.Y - 2f || p.Y > map.Max.Y + 2f) continue;
            if (p.Z < map.Min.Z - 1f || p.Z > map.Max.Z + 1f) continue;
            if (p.LengthSquared() < 0.25f && map.Spawns.Length > 1) continue;
            valid.Add(i);
        }
        if (valid.Count == 0)
            for (int i = 0; i < map.Spawns.Length; i++) valid.Add(i);
        map.ValidSpawns = valid.ToArray();

        return map;
    }

    /// <summary>
    /// Replace the guess-geometry from the legacy .vlmap with the exact shapes
    /// PhysX uses, as exported from the Unity scene.
    /// </summary>
    public void ApplyGeometry(MapGeometry geometry)
    {
        Geometry = geometry;
        GeometrySource = "unity:" + geometry.UnityVersion;

        // Trigger meshes are in the dump (so props can still be inspected) but
        // they never block a ray or a player: PhysX ignores triggers and the
        // client raycasts with QueryTriggerInteraction.Ignore. Keeping them in
        // Solid would put invisible walls in front of every trigger volume.
        Tri[] dumped = geometry.Triangles;
        int[] owners = geometry.TriangleShape;

        // PhysX cooks MeshCollider.convex into the hull of its vertices, not
        // into the triangle soup, so a football's panels would otherwise give
        // hits a few millimetres too late. Rebuild the hull here and mark its
        // triangles as two-sided: a solid convex body is always entered through
        // its outer surface, no matter which way the dump wound the facets.
        Dictionary<int, List<Tri>> convexHulls = new();
        for (int s = 0; s < geometry.Shapes.Length; s++)
        {
            Shape convex = geometry.Shapes[s];
            if (!convex.Valid) continue;
            if (!convex.Convex || convex.Type != ShapeType.Mesh || convex.IsTrigger || convex.IsDynamic) continue;
            int from = convex.TriStart;
            int to = Math.Min(dumped.Length, from + convex.TriCount);
            if (to <= from) continue;
            List<Vector3> points = new((to - from) * 3);
            for (int i = from; i < to; i++)
            {
                points.Add(dumped[i].A);
                points.Add(dumped[i].B);
                points.Add(dumped[i].C);
            }
            if (ConvexHull.TryBuild(points, out List<Tri> hull))
            {
                // Contact resolution trusts the stored normal, so a facet whose
                // normal points into the body would push the player back out of
                // the room instead of along the surface. Face every hull facet
                // away from the shape's centre before it reaches the BVH.
                Vector3 centre = Vector3.Zero;
                foreach (Tri tri in hull) centre += (tri.A + tri.B + tri.C) / 3f;
                centre /= hull.Count;
                int flipped = 0;
                for (int i = 0; i < hull.Count; i++)
                {
                    Tri tri = hull[i];
                    Vector3 middle = (tri.A + tri.B + tri.C) / 3f;
                    if (Vector3.Dot(tri.Normal, middle - centre) < 0f)
                    {
                        hull[i] = MakeTri(tri.A, tri.C, tri.B);
                        flipped++;
                    }
                }
                if (flipped > 0) Console.WriteLine("geometry: convex hull of " + convex.Path + " flipped " + flipped + "/" + hull.Count + " facets");
                convexHulls[s] = hull;
            }
            else Console.WriteLine("geometry: convex hull failed for " + convex.Path + ", keeping raw triangles");
        }

        List<Tri> solid = new(dumped.Length);
        List<int> solidOwners = new(dumped.Length);
        List<bool> solidTwoSided = new(dumped.Length);
        for (int i = 0; i < dumped.Length; i++)
        {
            int owner = i < owners.Length ? owners[i] : -1;
            if (owner >= 0 && owner < geometry.Shapes.Length && geometry.Shapes[owner].IsTrigger) continue;
            // Dynamic props (zombie barricades) are owned by the props layer, not
            // by the static BVH: a closed barrier must not turn into a permanent
            // wall the moment the map loads.
            if (owner >= 0 && owner < geometry.Shapes.Length && geometry.Shapes[owner].IsDynamic) continue;
            if (owner >= 0 && convexHulls.ContainsKey(owner)) continue; // replaced below
            solid.Add(dumped[i]);
            solidOwners.Add(owner);
            solidTwoSided.Add(owner >= 0 && owner < geometry.Shapes.Length && geometry.Shapes[owner].Convex);
        }
        foreach (KeyValuePair<int, List<Tri>> entry in convexHulls)
        {
            foreach (Tri tri in entry.Value)
            {
                solid.Add(tri);
                solidOwners.Add(entry.Key);
                solidTwoSided.Add(true);
            }
        }

        Solid = solid.ToArray();
        TriangleShape = solidOwners.ToArray();
        TwoSided = solidTwoSided.ToArray();

        List<Shape> primitives = new();
        List<Tri> nav = new(Solid.Length + 256);
        nav.AddRange(Solid);
        foreach (Shape shape in geometry.Shapes)
        {
            if (!shape.Valid) continue;
            if (shape.IsTrigger) continue;
            if (shape.IsDynamic) continue;
            if (shape.Type == ShapeType.Box)
            {
                primitives.Add(shape);
                AddBoxTriangles(nav, shape);
            }
            else if (shape.Type == ShapeType.Sphere || shape.Type == ShapeType.Capsule)
            {
                primitives.Add(shape);
            }
        }

        Shapes = primitives.ToArray();
        NavSolid = nav.ToArray();
        Bvh = new Bvh(Solid, Shapes, TwoSided) { CullBackfaces = !geometry.QueriesHitBackfaces };
    }

    /// <summary>Twelve outward-wound triangles for an oriented box, for navmesh baking only.</summary>
    private static void AddBoxTriangles(List<Tri> tris, in Shape box)
    {
        Vector3 half = Vector3.Abs(box.Size) * 0.5f;
        Vector3[] p = new Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            Vector3 corner = box.Center + new Vector3(
                (i & 1) == 0 ? -half.X : half.X,
                (i & 2) == 0 ? -half.Y : half.Y,
                (i & 4) == 0 ? -half.Z : half.Z);
            p[i] = Vector3.Transform(corner, box.Matrix);
        }
        AddQuad(tris, p[0], p[2], p[3], p[1]);
        AddQuad(tris, p[4], p[5], p[7], p[6]);
        AddQuad(tris, p[0], p[1], p[5], p[4]);
        AddQuad(tris, p[2], p[6], p[7], p[3]);
        AddQuad(tris, p[0], p[4], p[6], p[2]);
        AddQuad(tris, p[1], p[3], p[7], p[5]);
    }

    private static void AddQuad(List<Tri> tris, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        tris.Add(MakeTri(a, b, c));
        tris.Add(MakeTri(a, c, d));
    }

    public int[] SpawnOrder(int team)
    {
        List<int> order = new();
        int first = team == 1 ? BlueIndex : team == 2 ? RedIndex : -1;
        if (first >= 0 && Array.IndexOf(ValidSpawns, first) >= 0) order.Add(first);
        if (team == 0)
        {
            foreach (int i in RandomIndices)
                if (Array.IndexOf(ValidSpawns, i) >= 0 && !order.Contains(i)) order.Add(i);
        }
        foreach (int i in ValidSpawns)
            if (!order.Contains(i)) order.Add(i);
        if (order.Count == 0)
            for (int i = 0; i < Spawns.Length; i++) order.Add(i);
        return order.ToArray();
    }

    public SpawnPoint GetSpawnByIndex(int index, Random rng)
    {
        if (index < 0 || index >= Spawns.Length)
            return new SpawnPoint { Position = new Vector3(0, 1, 0), Euler = Vector3.Zero };

        SpawnPoint s = Spawns[index];
        Vector3 p = s.Position;
        if (s.Size.X > 0.01f) p.X += ((float)rng.NextDouble() - 0.5f) * s.Size.X;
        if (s.Size.Z > 0.01f) p.Z += ((float)rng.NextDouble() - 0.5f) * s.Size.Z;
        return new SpawnPoint { Position = p, Euler = s.Euler, Size = s.Size, Team = s.Team };
    }

    public SpawnPoint GetSpawn(int team, Random rng)
    {
        int[] order = SpawnOrder(team);
        int idx = order.Length > 0 ? order[rng.Next(order.Length)] : -1;

        if (idx < 0 || idx >= Spawns.Length)
            return new SpawnPoint { Position = new Vector3(0, 1, 0), Euler = Vector3.Zero };

        return GetSpawnByIndex(idx, rng);
    }

    public float GroundHeight(Vector3 position, float fromHeight, float downDistance)
    {
        Vector3 origin = position + new Vector3(0, fromHeight, 0);
        if (Bvh.RaycastGround(origin, -Vector3.UnitY, downDistance, out float t, out _))
            return origin.Y - t;
        return position.Y;
    }

    public bool TryGroundHeight(Vector3 position, float fromHeight, float downDistance, out float height)
    {
        Vector3 origin = position + new Vector3(0, fromHeight, 0);
        if (Bvh.RaycastGround(origin, -Vector3.UnitY, downDistance, out float t, out _))
        {
            height = origin.Y - t;
            return true;
        }
        height = position.Y;
        return false;
    }

    public static Tri MakeTri(Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 n = Vector3.Cross(b - a, c - a);
        if (n.LengthSquared() > 1e-12f) n = Vector3.Normalize(n);
        return new Tri
        {
            A = a,
            B = b,
            C = c,
            Normal = n,
            Min = Vector3.Min(a, Vector3.Min(b, c)),
            Max = Vector3.Max(a, Vector3.Max(b, c))
        };
    }

    private static Vector3 ReadVec3(BinaryReader br)
    {
        return new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
    }
}

public readonly record struct MapLoadStats(int Disk, int Embedded, int Failed);

public static class MapStore
{
    public static Dictionary<string, MapData> LoadAll(string root)
    {
        return LoadAll(root, null);
    }

    public static Dictionary<string, MapData> LoadAll(string root, string? geometryRoot)
    {
        return LoadAll(root, geometryRoot, out _);
    }

    /// <summary>
    /// Load every .vlmap plus, when available, the exact Unity collision dump
    /// from <paramref name="geometryRoot"/>. Files under <paramref name="root"/>
    /// win; anything missing there is read from the archive embedded in the
    /// assembly, so a host without a maps folder still gets a full map set.
    /// </summary>
    public static Dictionary<string, MapData> LoadAll(string root, string? geometryRoot, out MapLoadStats stats)
    {
        Dictionary<string, MapData> maps = new(StringComparer.OrdinalIgnoreCase);

        string geometryDir = geometryRoot ?? DefaultGeometryDir(root);
        bool haveGeometry = Directory.Exists(geometryDir);
        int fromUnity = 0;
        int legacy = 0;
        if (!haveGeometry)
            Console.WriteLine("geometry: no Unity dump at " + geometryDir + ", server keeps legacy vlmap triangles");

        List<MapSource> sources = new();
        HashSet<string> diskNames = new(StringComparer.OrdinalIgnoreCase);
        int diskLoaded = 0, embeddedLoaded = 0, failed = 0;

        if (Directory.Exists(root))
        {
            foreach (string path in Directory.EnumerateFiles(root, "*.vlmap", SearchOption.AllDirectories))
            {
                string relative = EmbeddedContent.Normalize(Path.GetRelativePath(root, path));
                diskNames.Add(relative);
                sources.Add(MapSource.FromDisk(path, relative));
            }
        }
        else
        {
            Console.WriteLine("maps dir not found, using embedded maps only: " + root);
        }

        if (EmbeddedContent.Available)
        {
            foreach (ZipArchiveEntry entry in EmbeddedContent.Entries())
            {
                if (!entry.FullName.EndsWith(".vlmap", StringComparison.OrdinalIgnoreCase)) continue;
                string relative = EmbeddedContent.Normalize(entry.FullName);
                if (diskNames.Contains(relative)) continue; // a disk file overrides the embedded copy
                sources.Add(MapSource.FromEmbedded(entry, relative));
            }
        }
        else if (diskNames.Count == 0)
        {
            Console.WriteLine("embedded maps: no archive in the assembly");
        }

        foreach (MapSource candidate in sources)
        {
            MapSource source = candidate;
            MapData? map = TryLoad(source, out string error);
            if (map == null && !source.Embedded)
            {
                // A broken file on disk must not hide the map that is already
                // inside the assembly; fall back to the embedded copy.
                Console.WriteLine("map load failed " + source.DisplayPath + ": " + error);
                ZipArchiveEntry? fallback = EmbeddedContent.Find(source.Relative);
                if (fallback != null)
                {
                    source = MapSource.FromEmbedded(fallback, source.Relative);
                    map = TryLoad(source, out error);
                    if (map != null) Console.WriteLine("maps: using embedded copy of " + source.Relative);
                    else Console.WriteLine("map load failed embedded " + source.Relative + ": " + error);
                }
            }

            if (map == null)
            {
                if (source.Embedded) Console.WriteLine("map load failed " + source.DisplayPath + ": " + error);
                failed++;
                continue;
            }

            if (TryApplyGeometry(map, geometryDir)) fromUnity++;
            else legacy++;
            maps[map.Key] = map;
            if (!map.IsZombie)
            {
                maps[map.Name] = map;
                if (map.Category.Length > 0) maps[map.Category + "/" + map.Name] = map;
            }
            else
            {
                maps[map.Name + "#zombie"] = map;
                if (map.Category.Length > 0) maps[map.Category + "/" + map.Name + "#zombie"] = map;
            }
            if (source.Embedded) embeddedLoaded++;
            else diskLoaded++;
        }

        MapTriggers.Load(root, maps);
        Console.WriteLine($"geometry: {fromUnity} maps from Unity dump, {legacy} legacy");
        stats = new MapLoadStats(diskLoaded, embeddedLoaded, failed);
        return maps;
    }

    private static MapData? TryLoad(MapSource source, out string error)
    {
        error = "";
        try
        {
            MapData map;
            if (source.Entry != null)
            {
                using Stream stream = source.Entry.Open();
                map = MapData.Load(stream, source.DisplayPath);
                map.Embedded = true;
                map.SourceSize = source.Entry.Length;
                map.SourceTicks = source.Entry.LastWriteTime.UtcDateTime.Ticks;
            }
            else
            {
                map = MapData.Load(source.Path!);
                map.Embedded = false;
            }

            bool zombie = source.Relative.EndsWith(".zombie.vlmap", StringComparison.OrdinalIgnoreCase);
            map.Variant = zombie ? "zombie" : "default";
            map.Key = Key(map.Category, map.Name, zombie);
            LoadProps(map, source);
            return map;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public static string DefaultGeometryDir(string mapsRoot)
    {
        string full = Path.GetFullPath(mapsRoot);
        string? parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar));
        if (parent == null) return Path.Combine(full, "maps-geom");
        return Path.Combine(parent, "maps-geom");
    }

    private static bool TryApplyGeometry(MapData map, string geometryDir)
    {
        if (!Directory.Exists(geometryDir)) return false;
        string path = Path.Combine(geometryDir, MapGeometry.FileName(map.Category, map.Name, map.Variant));
        MapGeometry? geometry = null;
        try
        {
            geometry = MapGeometry.TryLoad(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine("geometry: " + map.Key + " dump is broken (" + ex.Message + "), legacy geometry");
            return false;
        }

        if (geometry == null && map.Variant != "default")
        {
            string fallback = Path.Combine(geometryDir, MapGeometry.FileName(map.Category, map.Name, "default"));
            try
            {
                geometry = MapGeometry.TryLoad(fallback);
                if (geometry != null)
                    Console.WriteLine("geometry: " + map.Key + " has no '" + map.Variant + "' dump, using the default dump");
            }
            catch
            {
                geometry = null;
            }
        }

        if (geometry == null)
        {
            Console.WriteLine("geometry: " + map.Key + " has no Unity dump, legacy geometry");
            return false;
        }

        if (!geometry.Name.Equals(map.Name, StringComparison.OrdinalIgnoreCase) ||
            !geometry.Category.Equals(map.Category, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("geometry: " + map.Key + " dump belongs to " +
                              geometry.Category + "/" + geometry.Name + ", ignored");
            return false;
        }

        map.ApplyGeometry(geometry);
        return true;
    }

    public static string Key(string category, string name, bool zombie)
    {
        string key = category.Length > 0 ? category + "/" + name : name;
        return zombie ? key + "#zombie" : key;
    }

    private static void LoadProps(MapData map, MapSource source)
    {
        string relative = PropsRelative(source.Relative);
        string? text = null;
        string origin = "";
        if (source.Path != null)
        {
            string dir = Path.GetDirectoryName(source.Path) ?? "";
            string propsPath = Path.Combine(dir, Path.GetFileName(relative));
            if (File.Exists(propsPath))
            {
                text = File.ReadAllText(propsPath);
                origin = propsPath;
            }
        }
        if (text == null)
        {
            byte[]? embedded = EmbeddedContent.ReadAllBytes(relative);
            if (embedded != null)
            {
                text = Encoding.UTF8.GetString(embedded);
                origin = "embedded:" + relative;
            }
        }
        if (text == null) return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            List<BlockDef> blocks = new();
            List<ButtonDef> buttons = new();
            if (doc.RootElement.TryGetProperty("blocks", out JsonElement bs))
            {
                foreach (JsonElement e in bs.EnumerateArray())
                {
                    int id = e.GetProperty("id").GetInt32();
                    blocks.Add(new BlockDef
                    {
                        Id = id,
                        SourceId = e.TryGetProperty("source_id", out JsonElement sourceId) ? sourceId.GetInt32() : id,
                        Button = e.GetProperty("button").GetInt32(),
                        Hp = e.TryGetProperty("hp", out JsonElement hp) ? hp.GetInt32() : 50,
                        Name = e.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "",
                        Min = Vec(e.GetProperty("min")),
                        Max = Vec(e.GetProperty("max"))
                    });
                }
            }
            if (doc.RootElement.TryGetProperty("buttons", out JsonElement btns))
            {
                foreach (JsonElement e in btns.EnumerateArray())
                {
                    buttons.Add(new ButtonDef
                    {
                        Button = e.GetProperty("button").GetInt32(),
                        Team = e.TryGetProperty("team", out JsonElement t) ? (byte)t.GetInt32() : (byte)1,
                        Name = e.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "",
                        Min = Vec(e.GetProperty("min")),
                        Max = Vec(e.GetProperty("max"))
                    });
                }
            }
            map.Blocks = blocks.ToArray();
            map.Buttons = buttons.ToArray();
            Console.WriteLine($"props {map.Key}: {map.Blocks.Length} blocks, {map.Buttons.Length} buttons ({origin})");
            foreach (IGrouping<int, BlockDef> group in map.Blocks.GroupBy(b => b.SourceId))
            {
                if (group.Count() > 1)
                {
                    // Not a data bug: one stage (source_id) may consist of several
                    // physical pieces. The props layer must damage and remove the
                    // whole group, exactly like ZombieMode.PhotonAddDamage does.
                    Console.WriteLine($"props {map.Key}: source_id {group.Key} is shared by " +
                                      $"{group.Count()} blocks (ids " +
                                      string.Join(",", group.Select(b => b.Id)) + "), one stage");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("props load failed " + origin + ": " + ex.Message);
        }
    }

    private static string PropsRelative(string relative)
    {
        if (relative.EndsWith(".zombie.vlmap", StringComparison.OrdinalIgnoreCase))
            return relative[..^".zombie.vlmap".Length] + ".props.json";
        return Path.ChangeExtension(relative, ".props.json").Replace('\\', '/');
    }

    private static Vector3 Vec(JsonElement e)
    {
        return new Vector3(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
    }

    /// <summary>One .vlmap, either on disk or inside the embedded archive.</summary>
    private readonly struct MapSource
    {
        public readonly string Relative;
        public readonly string DisplayPath;
        public readonly string? Path;
        public readonly ZipArchiveEntry? Entry;

        private MapSource(string relative, string displayPath, string? path, ZipArchiveEntry? entry)
        {
            Relative = relative;
            DisplayPath = displayPath;
            Path = path;
            Entry = entry;
        }

        public bool Embedded => Entry != null;

        public static MapSource FromDisk(string path, string relative)
        {
            return new MapSource(relative, path, path, null);
        }

        public static MapSource FromEmbedded(ZipArchiveEntry entry, string relative)
        {
            return new MapSource(relative, "embedded:" + relative, null, entry);
        }
    }
}

public static class MapLookup
{
    public static MapData? Find(Dictionary<string, MapData> maps, string key, string category, bool zombie)
    {
        string suffix = zombie ? "#zombie" : "";
        if (!string.IsNullOrWhiteSpace(key))
        {
            string wanted = key.EndsWith("#zombie", StringComparison.OrdinalIgnoreCase) ? key : key + suffix;
            if (maps.TryGetValue(wanted, out MapData? direct)) return direct;
            if (!string.IsNullOrWhiteSpace(category) && maps.TryGetValue(category + "/" + wanted, out MapData? nested)) return nested;

            foreach (KeyValuePair<string, MapData> kv in maps)
            {
                MapData map = kv.Value;
                if (map.IsZombie != zombie) continue;
                if (map.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) return map;
                if (!string.IsNullOrWhiteSpace(category) &&
                    map.Name.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    map.Category.Equals(category, StringComparison.OrdinalIgnoreCase)) return map;
            }
        }
        return null;
    }

    public static MapData? FindAny(Dictionary<string, MapData> maps, string key, bool zombie)
    {
        return Find(maps, key, "", zombie);
    }
}
