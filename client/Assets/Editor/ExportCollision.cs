using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// Collision geometry parity exporter.
//
// The server must collide with exactly the shapes PhysX sees in a map scene, so
// this dumps them instead of tessellating guesses:
//   * BoxCollider    -> oriented box (local center/size + world matrix)
//   * MeshCollider   -> local vertices + indices; the loader applies the matrix
//   * SphereCollider -> analytic sphere (none in current maps, kept for future)
//   * CapsuleCollider-> analytic capsule (none in current maps, kept for future)
//   * triggers       -> exported but flagged; never used for movement
//
// Filtering rules that matter for parity:
//   * colliders on inactive GameObjects are skipped (PhysX skips them too);
//     the old MapExporter exported them, which put invisible walls on the server
//   * ModeObject targets are switched to the exported variant first, exactly
//     like the client does when a mode starts
//   * ZombieBlock / ZombieButton are dynamic props simulated by the server, so
//     their colliders are excluded from the static dump
//
// Output, relative to server/maps-geom:
//   <Category>/<Name>.geom              default variant
//   <Category>/<Name>.zombie.geom       geometry + objects enabled for zombie
//   <Category>/<Name>[.zombie].rays.json random per-collider ray probes
//   collision.manifest.json             index: file, sha256, counts, bounds
//
// Binary is raw deflate (no gzip header) so re-exports are byte-identical when
// the scene did not change; the manifest hash then stays stable in git.
public static class ExportCollision
{
    public const string MapsRoot = "Assets/Levels/Maps";
    private const string TutorialsRoot = "Assets/Levels/Maps/Tutorials/";
    public const string GeomDirName = "maps-geom";
    public const string ManifestName = "collision.manifest.json";

    private const string Magic = "VLMGEO01";
    private const uint FormatVersion = 1;
    private const int ZombieMode = 7;
    private const int DefaultRayCount = 2000;
    private const int ZombieRayCount = 1000;

    private const int TypeBox = 1;
    private const int TypeSphere = 2;
    private const int TypeCapsule = 3;
    private const int TypeMesh = 4;

    // Re-exporting a single map must not drop the other index entries, so a
    // filtered run merges its entries into the existing manifest instead of
    // rewriting it from the current run alone. VLMAP_ONLY is a comma separated
    // list of scene path fragments, e.g. "Skyline,Office,Others/3000".
    private const string OnlyEnvVar = "VLMAP_ONLY";

    private struct RaySample
    {
        public Vector3 Origin;
        public Vector3 Dir;
        public bool Hit;
        public float Distance;
        public Vector3 Point;
        public string ColliderType;
        public string ColliderName;
    }

    private class MapDump
    {
        public string Name;
        public string Category;
        public string Variant;
        public string FileName;
        public byte[] Data;
        public int Boxes, Meshes, Spheres, Capsules, Triggers, SolidColliders, SkippedInactive, SkippedDynamic, DynamicColliders;
        public long Vertices, Triangles;
        public Vector3 Min, Max;
        public string RayFile;
        public int RayCount, RayHits;
        public float MaxRayDistance;
        public string RayJson;
    }

    [MenuItem("BlockStrike/Export Collision Geometry")]
    public static void ExportGeometryMenu()
    {
        Run(true, false);
    }

    [MenuItem("BlockStrike/Export Collision Rays")]
    public static void ExportRaysMenu()
    {
        Run(false, true);
    }

    // Geometry + 2000 Unity raycasts per map, written next to each other.
    [MenuItem("BlockStrike/Export Collision Parity (geometry + rays)")]
    public static void ExportParityMenu()
    {
        Run(true, true);
    }

    // Batch entry: -batchmode -quit -executeMethod ExportCollision.ExportParity
    public static void ExportParity()
    {
        int failed = Run(true, true);
        if (Application.isBatchMode) EditorApplication.Exit(failed > 0 ? 2 : 0);
    }

    private static int Run(bool geometry, bool rays)
    {
        string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string outRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", "server", GeomDirName));
        Directory.CreateDirectory(outRoot);

        string[] scenes = FilterScenes(FindScenes());
        Debug.Log("GEOMEXPORT start scenes=" + scenes.Length + " out=" + outRoot +
                  " geometry=" + geometry + " rays=" + rays + " unity=" + Application.unityVersion +
                  " only=" + (Environment.GetEnvironmentVariable(OnlyEnvVar) ?? "-"));
        if (scenes.Length == 0)
        {
            Debug.LogError("GEOMEXPORT no scenes under " + MapsRoot);
            return 1;
        }

        List<MapDump> dumps = new List<MapDump>();
        int failed = 0;
        foreach (string path in scenes)
        {
            int[] variants = { 0, ZombieMode };
            foreach (int variant in variants)
            {
                try
                {
                    MapDump dump = ExportScene(path, variant, outRoot, geometry, rays);
                    if (dump != null) dumps.Add(dump);
                }
                catch (Exception ex)
                {
                    failed++;
                    Debug.LogError("GEOMEXPORT failed " + path + " variant=" + variant + " :: " + ex);
                }
            }
        }

        if (geometry) WriteManifest(outRoot, dumps);
        Debug.Log("GEOMEXPORT done scenes=" + scenes.Length + " dumps=" + dumps.Count + " failed=" + failed);
        return failed;
    }

    // Full runs see every scene; a filtered run is a deliberate partial export,
    // so the manifest merge in WriteManifest keeps the untouched entries.
    private static string[] FilterScenes(string[] scenes)
    {
        string only = Environment.GetEnvironmentVariable(OnlyEnvVar);
        if (string.IsNullOrEmpty(only)) return scenes;

        string[] wanted = only.Split(',');
        List<string> kept = new List<string>();
        foreach (string scene in scenes)
        {
            foreach (string fragment in wanted)
            {
                string f = fragment.Trim();
                if (f.Length == 0) continue;
                if (scene.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) continue;
                kept.Add(scene);
                break;
            }
        }
        if (kept.Count == 0)
            throw new Exception(OnlyEnvVar + "=" + only + " matched no scene under " + MapsRoot);
        Debug.Log("GEOMEXPORT filter " + OnlyEnvVar + "=" + only + " kept=" + kept.Count + "/" + scenes.Length);
        return kept.ToArray();
    }

    private static string[] FindScenes()
    {
        string[] guids = AssetDatabase.FindAssets("t:Scene", new[] { MapsRoot });
        List<string> paths = new List<string>();
        foreach (string guid in guids)
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            // Tutorials are client-only (V-10), same set as MapExporter.
            if (p.StartsWith(TutorialsRoot, StringComparison.Ordinal)) continue;
            if (p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) paths.Add(p);
        }
        paths.Sort(StringComparer.Ordinal);
        return paths.ToArray();
    }

    private static MapDump ExportScene(string path, int variant, string outRoot, bool geometry, bool rays)
    {
        // OpenScene(Single) on an already open dirty scene returns it unchanged,
        // so the second variant would inherit the first variant's activation.
        // The project ships its own UnityEngine.SceneManagement.SceneManager stub,
        // which shadows the engine type at compile time, so reach the real one
        // through reflection.
        Scene? open = FindOpenScene(path);
        if (open.HasValue) EditorSceneManager.CloseScene(open.Value, true);
        if (FindOpenScene(path).HasValue)
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
        ApplyVariant(scene, variant);
        Physics.SyncTransforms();

        HashSet<GameObject> dynamicRoots = FindDynamicRoots(scene);
        List<Collider> solid = new List<Collider>();
        List<Collider> triggers = new List<Collider>();
        List<Collider> dynamicColliders = new List<Collider>();
        int skippedInactive = 0;
        int skippedDynamic = 0;
        int skippedUnknown = 0;

        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (Collider c in root.GetComponentsInChildren<Collider>(true))
            {
                if (c == null) continue;
                if (IsUnder(c.gameObject, dynamicRoots))
                {
                    // Dynamic props are simulated by the server (props.json), so
                    // they must not block movement or a ray. They still go into
                    // the dump with the dynamic flag, so the server can tell "a
                    // barrier the server moves" from "the map has no collider
                    // there at all" instead of guessing.
                    dynamicColliders.Add(c);
                    c.enabled = false;
                    skippedDynamic++;
                    continue;
                }
                if (!c.enabled || !c.gameObject.activeInHierarchy)
                {
                    skippedInactive++;
                    continue;
                }
                bool known = c is BoxCollider || c is MeshCollider || c is SphereCollider || c is CapsuleCollider;
                if (!known)
                {
                    skippedUnknown++;
                    Debug.LogWarning("GEOMEXPORT unsupported collider " + c.GetType().Name + " at " + PathOf(c.transform));
                    continue;
                }
                if (c.isTrigger) triggers.Add(c);
                else solid.Add(c);
            }
        }

        Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        if (solid.Count > 0)
        {
            foreach (Collider c in solid)
            {
                min = Vector3.Min(min, c.bounds.min);
                max = Vector3.Max(max, c.bounds.max);
            }
        }
        else
        {
            min = Vector3.zero;
            max = Vector3.zero;
        }

        string rel = path.Substring(MapsRoot.Length + 1);
        string noExt = Path.ChangeExtension(rel, null);
        string category = Path.GetDirectoryName(noExt);
        if (category == null) category = "";
        category = category.Replace('\\', '/');

        MapDump dump = new MapDump
        {
            Name = Path.GetFileName(noExt),
            Category = category,
            Variant = variant == ZombieMode ? "zombie" : "default",
            Min = min,
            Max = max,
            SolidColliders = solid.Count,
            Triggers = triggers.Count,
            SkippedInactive = skippedInactive,
            SkippedDynamic = skippedDynamic,
            DynamicColliders = dynamicColliders.Count
        };
        dump.FileName = noExt + (variant == ZombieMode ? ".zombie" : "") + ".geom";

        foreach (Collider c in solid)
        {
            if (c is BoxCollider) dump.Boxes++;
            else if (c is MeshCollider) dump.Meshes++;
            else if (c is SphereCollider) dump.Spheres++;
            else if (c is CapsuleCollider) dump.Capsules++;
        }

        if (geometry)
        {
            dump.Data = BuildGeometry(solid, triggers, dynamicColliders, min, max, dump);
            string dst = Path.Combine(outRoot, dump.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.WriteAllBytes(dst, dump.Data);
        }

        if (rays && solid.Count > 0)
        {
            int count = variant == ZombieMode ? ZombieRayCount : DefaultRayCount;
            dump.MaxRayDistance = Mathf.Max(1f, (max - min).magnitude * 2f);
            List<RaySample> samples = CastRays(solid, min, max, count, Seed(dump.Name + "/" + dump.Category + "/" + dump.Variant));
            dump.RayCount = samples.Count;
            foreach (RaySample s in samples) if (s.Hit) dump.RayHits++;
            dump.RayFile = Path.ChangeExtension(dump.FileName, ".rays.json");
            dump.RayJson = BuildRaysJson(dump, samples, dump.MaxRayDistance);
            File.WriteAllText(Path.Combine(outRoot, dump.RayFile), dump.RayJson);
        }

        Debug.Log("GEOMEXPORT " + dump.Category + "/" + dump.Name + " " + dump.Variant +
                  " colliders=" + dump.SolidColliders + " box=" + dump.Boxes + " mesh=" + dump.Meshes +
                  " triggers=" + dump.Triggers + " skippedInactive=" + skippedInactive +
                  " skippedDynamic=" + skippedDynamic + " skippedUnknown=" + skippedUnknown +
                  " verts=" + dump.Vertices + " tris=" + dump.Triangles +
                  " bytes=" + (dump.Data == null ? 0 : dump.Data.Length) +
                  " rays=" + dump.RayCount + " hits=" + dump.RayHits);

        if (scene.IsValid()) EditorSceneManager.CloseScene(scene, true);
        return dump;
    }

    private static Scene? FindOpenScene(string path)
    {
        Type sceneManager = Type.GetType("UnityEngine.SceneManagement.SceneManager, UnityEngine.CoreModule");
        MethodInfo get = sceneManager == null ? null : sceneManager.GetMethod("GetSceneByPath", new[] { typeof(string) });
        if (get == null) return null;
        object result = get.Invoke(null, new object[] { path });
        if (result is Scene scene && scene.IsValid()) return scene;
        return null;
    }

    private static void ApplyVariant(Scene scene, int variant)
    {
        List<ModeObject> modes = new List<ModeObject>();
        foreach (GameObject root in scene.GetRootGameObjects())
            modes.AddRange(root.GetComponentsInChildren<ModeObject>(true));

        foreach (ModeObject mode in modes)
        {
            if (mode == null || mode.Targets == null) continue;
            bool active = (int)mode.Mode == variant;
            foreach (GameObject target in mode.Targets)
            {
                if (target == null) continue;
                if (target.scene != scene) continue;
                if (target.activeSelf != active) target.SetActive(active);
            }
        }
    }

    private static HashSet<GameObject> FindDynamicRoots(Scene scene)
    {
        HashSet<GameObject> roots = new HashSet<GameObject>();
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (ZombieBlock block in root.GetComponentsInChildren<ZombieBlock>(true))
            {
                if (block == null) continue;
                roots.Add(block.gameObject);
                if (block.ActiveBlock != null) roots.Add(block.ActiveBlock);
            }
            foreach (ZombieButton button in root.GetComponentsInChildren<ZombieButton>(true))
            {
                if (button == null) continue;
                roots.Add(button.gameObject);
            }
        }
        return roots;
    }

    private static bool IsUnder(GameObject go, HashSet<GameObject> roots)
    {
        if (roots.Count == 0) return false;
        Transform t = go.transform;
        while (t != null)
        {
            if (roots.Contains(t.gameObject)) return true;
            t = t.parent;
        }
        return false;
    }

    private static byte[] BuildGeometry(List<Collider> solid, List<Collider> triggers, List<Collider> dynamicColliders,
        Vector3 min, Vector3 max, MapDump dump)
    {
        List<Collider> all = new List<Collider>(solid.Count + triggers.Count + dynamicColliders.Count);
        all.AddRange(solid);
        all.AddRange(triggers);
        all.AddRange(dynamicColliders);
        HashSet<Collider> dynamicSet = new HashSet<Collider>(dynamicColliders);

        long verts = 0;
        int tris = 0;

        using (MemoryStream ms = new MemoryStream(1 << 20))
        {
            using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Compress, true))
            using (BinaryWriter w = new BinaryWriter(ds, Encoding.UTF8))
            {
                w.Write(Encoding.ASCII.GetBytes(Magic));
                w.Write(FormatVersion);
                w.Write(dump.Name);
                w.Write(dump.Category);
                w.Write(dump.Variant);
                w.Write(Application.unityVersion);

                WriteVec3(w, Physics.gravity);
                w.Write(Physics.defaultContactOffset);
                w.Write(Physics.defaultSolverIterations);
                w.Write(Time.fixedDeltaTime);
                w.Write((byte)(Physics.queriesHitTriggers ? 1 : 0));
                w.Write((byte)(Physics.queriesHitBackfaces ? 1 : 0));
                // 32x32 layer matrix, 1 = the pair collides.
                for (int i = 0; i < 32; i++)
                    for (int j = 0; j < 32; j++)
                        w.Write((byte)(Physics.GetIgnoreLayerCollision(i, j) ? 0 : 1));

                WriteVec3(w, min);
                WriteVec3(w, max);
                w.Write((uint)all.Count);

                foreach (Collider c in all)
                {
                    int type = 0;
                    byte flags = 0;
                    if (c.isTrigger) flags |= 1;
                    if (c.gameObject.isStatic) flags |= 2;
                    if (dynamicSet.Contains(c)) flags |= 8;   // server-simulated dynamic prop

                    if (c is BoxCollider) type = TypeBox;
                    else if (c is SphereCollider) type = TypeSphere;
                    else if (c is CapsuleCollider) type = TypeCapsule;
                    else if (c is MeshCollider)
                    {
                        type = TypeMesh;
                        if (((MeshCollider)c).convex) flags |= 4;
                    }

                    w.Write((byte)type);
                    w.Write(flags);
                    w.Write(c.gameObject.layer);
                    w.Write(PathOf(c.transform));

                    Matrix4x4 m = c.transform.localToWorldMatrix;
                    for (int r = 0; r < 4; r++)
                        for (int col = 0; col < 4; col++)
                            w.Write(m[r, col]);

                    if (type == TypeBox)
                    {
                        BoxCollider box = (BoxCollider)c;
                        WriteVec3(w, box.center);
                        WriteVec3(w, box.size);
                    }
                    else if (type == TypeSphere)
                    {
                        SphereCollider sphere = (SphereCollider)c;
                        WriteVec3(w, sphere.center);
                        w.Write(sphere.radius);
                    }
                    else if (type == TypeCapsule)
                    {
                        CapsuleCollider capsule = (CapsuleCollider)c;
                        WriteVec3(w, capsule.center);
                        w.Write(capsule.radius);
                        w.Write(capsule.height);
                        w.Write(capsule.direction);
                    }
                    else if (type == TypeMesh)
                    {
                        MeshCollider mesh = (MeshCollider)c;
                        Mesh shared = mesh.sharedMesh;
                        if (shared == null)
                        {
                            w.Write(0);
                            w.Write(0);
                        }
                        else
                        {
                            Vector3[] vertices = shared.vertices;
                            int[] indices = shared.triangles;
                            w.Write(vertices.Length);
                            for (int i = 0; i < vertices.Length; i++) WriteVec3(w, vertices[i]);
                            w.Write(indices.Length);
                            for (int i = 0; i < indices.Length; i++) w.Write(indices[i]);
                            verts += vertices.Length;
                            tris += indices.Length / 3;
                        }
                    }

                    PhysicMaterial mat = c.sharedMaterial;
                    if (mat == null)
                    {
                        w.Write((byte)0);
                    }
                    else
                    {
                        w.Write((byte)1);
                        w.Write(mat.dynamicFriction);
                        w.Write(mat.staticFriction);
                        w.Write(mat.bounciness);
                        w.Write((byte)(int)mat.frictionCombine);
                        w.Write((byte)(int)mat.bounceCombine);
                    }
                }

                w.Write((uint)tris);
            }

            dump.Vertices = verts;
            dump.Triangles = tris;
            return ms.ToArray();
        }
    }

    private static List<RaySample> CastRays(List<Collider> solid, Vector3 min, Vector3 max, int count, int seed)
    {
        List<Vector3> triA, triB, triC;
        List<float> cumulative;
        BuildSurfaceSamples(solid, out triA, out triB, out triC, out cumulative);
        float totalArea = cumulative.Count > 0 ? cumulative[cumulative.Count - 1] : 0f;

        Vector3 size = max - min;
        float maxDist = Mathf.Max(1f, size.magnitude * 2f);
        System.Random rng = new System.Random(seed);
        List<RaySample> rays = new List<RaySample>(count);
        int aimCount = totalArea > 0f ? (int)(count * 0.7f) : 0;

        Physics.queriesHitBackfaces = false;
        Physics.queriesHitTriggers = false;

        for (int i = 0; i < count; i++)
        {
            RaySample sample = new RaySample();
            if (i < aimCount)
            {
                Vector3 target = SampleSurface(triA, triB, triC, cumulative, totalArea, rng);
                Vector3 origin = Vector3.zero;
                bool placed = false;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    origin = RandomPoint(min, max, rng);
                    if ((target - origin).sqrMagnitude > 0.25f)
                    {
                        placed = true;
                        break;
                    }
                }
                if (!placed) origin = target + RandomUnit(rng) * (size.magnitude * 0.25f + 1f);
                sample.Origin = origin;
                sample.Dir = (target - origin).normalized;
            }
            else
            {
                sample.Origin = RandomPoint(min, max, rng);
                sample.Dir = RandomUnit(rng);
            }

            if (sample.Dir.sqrMagnitude < 1e-8f) sample.Dir = Vector3.forward;

            // Cast against the exported colliders one by one. A world raycast also
            // sees whatever else lives in the physics scene (leftovers of a scene
            // opened earlier in the session, props disabled for this variant), and
            // the probe then expects a hit the dump can never reproduce: Office
            // default had one such phantom 31 m in front of the real wall.
            Ray ray = new Ray(sample.Origin, sample.Dir);
            RaycastHit best = default;
            Collider bestCollider = null;
            float bestDistance = maxDist;
            foreach (Collider c in solid)
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                if (!c.Raycast(ray, out RaycastHit hit, bestDistance)) continue;
                if (bestCollider == null || hit.distance < bestDistance)
                {
                    best = hit;
                    bestCollider = c;
                    bestDistance = hit.distance;
                }
            }
            if (bestCollider != null)
            {
                sample.Hit = true;
                sample.Distance = best.distance;
                sample.Point = best.point;
                sample.ColliderType = bestCollider.GetType().Name;
                sample.ColliderName = bestCollider.gameObject.name;
            }
            rays.Add(sample);
        }

        return rays;
    }

    private static void BuildSurfaceSamples(List<Collider> solid, out List<Vector3> triA, out List<Vector3> triB,
        out List<Vector3> triC, out List<float> cumulative)
    {
        int capacity = 1024;
        triA = new List<Vector3>(capacity);
        triB = new List<Vector3>(capacity);
        triC = new List<Vector3>(capacity);
        cumulative = new List<float>(capacity);
        float total = 0f;

        foreach (Collider c in solid)
        {
            BoxCollider box = c as BoxCollider;
            if (box != null)
            {
                Vector3 h = box.size * 0.5f;
                Vector3[] p = new Vector3[8];
                int k = 0;
                for (int x = -1; x <= 1; x += 2)
                    for (int y = -1; y <= 1; y += 2)
                        for (int z = -1; z <= 1; z += 2)
                            p[k++] = box.transform.TransformPoint(box.center + new Vector3(h.x * x, h.y * y, h.z * z));
                // corner index bits: 4:x 2:y 1:z
                int[][] faces =
                {
                    new[] { 0, 1, 3, 2 }, new[] { 4, 6, 7, 5 }, new[] { 0, 4, 5, 1 },
                    new[] { 2, 3, 7, 6 }, new[] { 0, 2, 6, 4 }, new[] { 1, 5, 7, 3 }
                };
                foreach (int[] f in faces)
                {
                    AddSample(triA, triB, triC, cumulative, ref total, p[f[0]], p[f[1]], p[f[2]]);
                    AddSample(triA, triB, triC, cumulative, ref total, p[f[0]], p[f[2]], p[f[3]]);
                }
                continue;
            }

            MeshCollider mesh = c as MeshCollider;
            if (mesh == null || mesh.sharedMesh == null) continue;
            Mesh shared = mesh.sharedMesh;
            Vector3[] verts = shared.vertices;
            int[] indices = shared.triangles;
            Matrix4x4 m = mesh.transform.localToWorldMatrix;
            Vector3[] world = new Vector3[verts.Length];
            for (int i = 0; i < verts.Length; i++) world[i] = m.MultiplyPoint3x4(verts[i]);
            for (int i = 0; i + 2 < indices.Length; i += 3)
                AddSample(triA, triB, triC, cumulative, ref total,
                    world[indices[i]], world[indices[i + 1]], world[indices[i + 2]]);
        }
    }

    private static void AddSample(List<Vector3> a, List<Vector3> b, List<Vector3> c, List<float> cumulative,
        ref float total, Vector3 pa, Vector3 pb, Vector3 pc)
    {
        a.Add(pa);
        b.Add(pb);
        c.Add(pc);
        total += Vector3.Cross(pb - pa, pc - pa).magnitude * 0.5f;
        cumulative.Add(total);
    }

    private static Vector3 SampleSurface(List<Vector3> a, List<Vector3> b, List<Vector3> c, List<float> cumulative,
        float total, System.Random rng)
    {
        float r = (float)rng.NextDouble() * total;
        int lo = 0;
        int hi = cumulative.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (cumulative[mid] < r) lo = mid + 1;
            else hi = mid;
        }
        float u = (float)rng.NextDouble();
        float v = (float)rng.NextDouble();
        if (u + v > 1f)
        {
            u = 1f - u;
            v = 1f - v;
        }
        return a[lo] + (b[lo] - a[lo]) * u + (c[lo] - a[lo]) * v;
    }

    private static Vector3 RandomPoint(Vector3 min, Vector3 max, System.Random rng)
    {
        return new Vector3(
            min.x + (float)rng.NextDouble() * (max.x - min.x),
            min.y + (float)rng.NextDouble() * (max.y - min.y),
            min.z + (float)rng.NextDouble() * (max.z - min.z));
    }

    private static Vector3 RandomUnit(System.Random rng)
    {
        double z = rng.NextDouble() * 2.0 - 1.0;
        double angle = rng.NextDouble() * Math.PI * 2.0;
        double r = Math.Sqrt(Math.Max(0.0, 1.0 - z * z));
        return new Vector3((float)(r * Math.Cos(angle)), (float)z, (float)(r * Math.Sin(angle)));
    }

    private static int Seed(string text)
    {
        unchecked
        {
            int hash = (int)2166136261;
            foreach (char ch in text)
            {
                hash ^= ch;
                hash *= 16777619;
            }
            return hash;
        }
    }

    private static string BuildRaysJson(MapDump dump, List<RaySample> rays, float maxDistance)
    {
        StringBuilder sb = new StringBuilder(1 << 20);
        sb.Append("{\"map\":").Append(J(dump.Name));
        sb.Append(",\"category\":").Append(J(dump.Category));
        sb.Append(",\"variant\":").Append(J(dump.Variant));
        sb.Append(",\"count\":").Append(rays.Count);
        sb.Append(",\"maxDistance\":").Append(F(maxDistance));
        sb.Append(",\"rays\":[");
        for (int i = 0; i < rays.Count; i++)
        {
            if (i > 0) sb.Append(',');
            RaySample r = rays[i];
            sb.Append("{\"o\":[").Append(F(r.Origin)).Append(']');
            sb.Append(",\"d\":[").Append(F(r.Dir)).Append(']');
            if (r.Hit)
            {
                sb.Append(",\"hit\":true,\"t\":").Append(F(r.Distance));
                sb.Append(",\"p\":[").Append(F(r.Point)).Append(']');
                sb.Append(",\"c\":").Append(J(r.ColliderType));
                sb.Append(",\"n\":").Append(J(r.ColliderName));
            }
            else
            {
                sb.Append(",\"hit\":false");
            }
            sb.Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static void WriteManifest(string outRoot, List<MapDump> dumps)
    {
        string path = Path.Combine(outRoot, ManifestName);

        // Replace only the entries this run produced: a filtered export
        // (VLMAP_ONLY) must leave the rest of the index untouched.
        Dictionary<string, string> entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in ReadManifestEntries(path)) entries[FileKey(line)] = line;
        foreach (MapDump dump in dumps)
        {
            string line = ManifestEntry(dump);
            entries[FileKey(line)] = line;
        }

        List<string> files = new List<string>(entries.Keys);
        files.Sort(StringComparer.Ordinal);

        StringBuilder sb = new StringBuilder(1 << 16);
        sb.Append("{\n");
        sb.Append("  \"format\": \"").Append(Magic).Append("\",\n");
        sb.Append("  \"version\": ").Append(FormatVersion).Append(",\n");
        sb.Append("  \"unity\": \"").Append(Application.unityVersion).Append("\",\n");
        sb.Append("  \"units\": \"meters\",\n");
        sb.Append("  \"physics\": {\n");
        sb.Append("    \"gravity\": [").Append(F(Physics.gravity)).Append("],\n");
        sb.Append("    \"defaultContactOffset\": ").Append(F(Physics.defaultContactOffset)).Append(",\n");
        sb.Append("    \"defaultSolverIterations\": ").Append(Physics.defaultSolverIterations).Append(",\n");
        sb.Append("    \"fixedDeltaTime\": ").Append(F(Time.fixedDeltaTime)).Append(",\n");
        sb.Append("    \"queriesHitTriggers\": ").Append(Physics.queriesHitTriggers ? "true" : "false").Append(",\n");
        sb.Append("    \"queriesHitBackfaces\": ").Append(Physics.queriesHitBackfaces ? "true" : "false").Append("\n");
        sb.Append("  },\n");
        sb.Append("  \"maps\": [");
        for (int i = 0; i < files.Count; i++)
        {
            sb.Append(i == 0 ? "\n" : ",\n");
            sb.Append("    ").Append(entries[files[i]]);
        }
        sb.Append("\n  ]\n}\n");
        File.WriteAllText(path, sb.ToString());
    }

    private static string ManifestEntry(MapDump d)
    {
        StringBuilder sb = new StringBuilder(512);
        sb.Append("{\"name\":").Append(J(d.Name));
        sb.Append(",\"category\":").Append(J(d.Category));
        sb.Append(",\"variant\":").Append(J(d.Variant));
        sb.Append(",\"file\":").Append(J(d.FileName));
        sb.Append(",\"bytes\":").Append(d.Data == null ? 0 : d.Data.Length);
        sb.Append(",\"sha256\":").Append(J(d.Data == null ? "" : Sha256(d.Data)));
        sb.Append(",\"colliders\":").Append(d.SolidColliders);
        sb.Append(",\"boxes\":").Append(d.Boxes);
        sb.Append(",\"meshes\":").Append(d.Meshes);
        sb.Append(",\"spheres\":").Append(d.Spheres);
        sb.Append(",\"capsules\":").Append(d.Capsules);
        sb.Append(",\"triggers\":").Append(d.Triggers);
        sb.Append(",\"skippedInactive\":").Append(d.SkippedInactive);
        sb.Append(",\"skippedDynamic\":").Append(d.SkippedDynamic);
        sb.Append(",\"dynamic\":").Append(d.DynamicColliders);
        sb.Append(",\"vertices\":").Append(d.Vertices);
        sb.Append(",\"triangles\":").Append(d.Triangles);
        sb.Append(",\"bounds\":[").Append(F(d.Min)).Append(',').Append(F(d.Max)).Append(']');
        if (!string.IsNullOrEmpty(d.RayFile))
        {
            sb.Append(",\"rays\":").Append(J(d.RayFile));
            sb.Append(",\"rayCount\":").Append(d.RayCount);
            sb.Append(",\"rayHits\":").Append(d.RayHits);
            sb.Append(",\"rayMaxDistance\":").Append(F(d.MaxRayDistance));
        }
        sb.Append('}');
        return sb.ToString();
    }

    // Existing one-entry-per-line index, read back for the merge above.
    private static List<string> ReadManifestEntries(string path)
    {
        List<string> entries = new List<string>();
        if (!File.Exists(path)) return entries;
        bool inMaps = false;
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (!inMaps)
            {
                if (line.StartsWith("\"maps\"")) inMaps = true;
                continue;
            }
            if (line.StartsWith("]")) break;
            line = line.TrimEnd(',');
            if (line.StartsWith("{")) entries.Add(line);
        }
        return entries;
    }

    private static string FileKey(string entry)
    {
        const string tag = "\"file\":\"";
        int at = entry.IndexOf(tag, StringComparison.Ordinal);
        if (at < 0) return entry;
        at += tag.Length;
        int end = entry.IndexOf('"', at);
        return end < 0 ? entry : entry.Substring(at, end - at);
    }

    private static string Sha256(byte[] data)
    {
        using (SHA256 sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(data);
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    private static string PathOf(Transform t)
    {
        StringBuilder sb = new StringBuilder(t.name);
        while (t.parent != null)
        {
            t = t.parent;
            sb.Insert(0, t.name + "/");
        }
        return sb.ToString();
    }

    private static void WriteVec3(BinaryWriter w, Vector3 v)
    {
        w.Write(v.x);
        w.Write(v.y);
        w.Write(v.z);
    }

    private static string F(float v)
    {
        return v.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string F(Vector3 v)
    {
        return F(v.x) + "," + F(v.y) + "," + F(v.z);
    }

    private static string J(string s)
    {
        if (s == null) return "null";
        StringBuilder sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char ch in s)
        {
            if (ch == '"' || ch == '\\') sb.Append('\\');
            sb.Append(ch);
        }
        sb.Append('"');
        return sb.ToString();
    }
}
