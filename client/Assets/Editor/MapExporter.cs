using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// Exports every map scene into a compact binary the .NET server can load:
// world-space collision triangles, spawn areas, bounds. No Unity needed on the server.
//
// A map has two variants:
//   <Name>.vlmap        - default geometry (TDM and every non-zombie mode)
//   <Name>.zombie.vlmap - default geometry + objects that ModeObject enables for
//                         GameMode.ZombieSurvival (parkour blocks, extra cover).
// ZombieBlock / ZombieButton are not baked into either variant: they are dynamic
// props written to <Name>.props.json and simulated by the server.
public static class MapExporter
{
    // KingHillTrigger carries no serialized radius in 5.0.5; the owner fixed it at 3000.
    private const float KingZoneRadius = 3000f;
    private const string MapsRoot = "Assets/Levels/Maps";
    private const string TutorialsRoot = "Assets/Levels/Maps/Tutorials/";
    private const string Magic = "VLMAP001";
    private const uint Version = 2;
    private const int ZombieMode = 7;

    // A filtered run (MAPEXPORT_ONLY="Skyline,Others/3000") re-exports a few
    // maps only; the manifest merge below keeps every other index entry, so the
    // partial run cannot silently shrink server/maps/manifest.json.
    private const string OnlyEnvVar = "MAPEXPORT_ONLY";

    [MenuItem("BlockStrike/Export All Maps")]
    public static void ExportAll()
    {
        string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string outRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", "server", "maps"));
        Directory.CreateDirectory(outRoot);

        string[] guids = AssetDatabase.FindAssets("t:Scene", new[] { MapsRoot });
        List<string> paths = new List<string>();
        foreach (string guid in guids)
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            // Tutorials stay on the client (owner decision V-10): 69 scenes minus
            // the two tutorial scenes make the 67 playable maps.
            if (p.StartsWith(TutorialsRoot, StringComparison.Ordinal)) continue;
            if (p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                paths.Add(p);
        }
        paths.Sort(StringComparer.Ordinal);
        paths = FilterScenes(paths);
        Debug.Log("MAPEXPORT start scenes=" + paths.Count + " only=" + (Environment.GetEnvironmentVariable(OnlyEnvVar) ?? "-"));

        string manifestPath = Path.Combine(outRoot, "manifest.json");
        Dictionary<string, string> manifest = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in ReadManifestEntries(manifestPath)) manifest[FileKey(line)] = line;
        int ok = 0;
        int failed = 0;
        int propsErrors = 0;

        foreach (string path in paths)
        {
            try
            {
                string rel = path.Substring(MapsRoot.Length + 1);
                string noExt = Path.ChangeExtension(rel, null);

                ExportResult def = ExportScene(path, 0);
                if (def != null) propsErrors += def.PropErrors;
                if (def == null)
                {
                    failed++;
                    continue;
                }

                string defRel = noExt + ".vlmap";
                string defDst = Path.Combine(outRoot, defRel);
                Directory.CreateDirectory(Path.GetDirectoryName(defDst));
                File.WriteAllBytes(defDst, def.Data);
                WriteProps(outRoot, noExt, def.PropsJson);

                ExportResult zomb = ExportScene(path, ZombieMode);
                if (zomb != null)
                {
                    string zombRel = noExt + ".zombie.vlmap";
                    string zombDst = Path.Combine(outRoot, zombRel);
                    Directory.CreateDirectory(Path.GetDirectoryName(zombDst));
                    File.WriteAllBytes(zombDst, zomb.Data);
                    WriteProps(outRoot, noExt, zomb.PropsJson);
                    manifest[FileKey(zomb.Json)] = zomb.Json;
                    ok++;
                    Debug.Log("MAPEXPORT ok " + zombRel + " tris=" + zomb.Triangles + " spawns=" + zomb.Spawns);
                }

                manifest[FileKey(def.Json)] = def.Json;
                ok++;
                Debug.Log("MAPEXPORT ok " + defRel + " tris=" + def.Triangles + " spawns=" + def.Spawns +
                          " zombieProps=" + def.BlockCount + "/" + def.ButtonCount);
            }
            catch (Exception ex)
            {
                Debug.LogError("MAPEXPORT failed " + path + " :: " + ex);
                failed++;
            }
        }

        WriteManifest(manifestPath, manifest);
        // failed counts maps that produced no files; propsErrors counts data bugs
        // found inside written files (a wrong ZombieMode.Blocks registry). Both are
        // failures of the export, but they are not the same thing.
        Debug.Log(propsErrors == 0
            ? "MAPEXPORT done ok=" + ok + " failed=" + failed + " propsErrors=0 out=" + outRoot
            : "MAPEXPORT done ok=" + ok + " failed=" + failed + " propsErrors=" + propsErrors + " out=" + outRoot);
    }

    private static void WriteManifest(string path, Dictionary<string, string> entries)
    {
        List<string> files = new List<string>(entries.Keys);
        files.Sort(CompareIndexEntries);

        StringBuilder sb = new StringBuilder(1 << 16);
        sb.Append("{\n  \"version\": ").Append(Version).Append(",\n  \"maps\": [\n");
        for (int i = 0; i < files.Count; i++)
        {
            if (i > 0) sb.Append(",\n");
            sb.Append("    ").Append(entries[files[i]]);
        }
        sb.Append("\n  ]\n}\n");
        File.WriteAllText(path, sb.ToString());
    }

    // Same order the full export writes: by map, zombie variant first.
    private static int CompareIndexEntries(string a, string b)
    {
        int byMap = string.CompareOrdinal(MapKey(a), MapKey(b));
        return byMap != 0 ? byMap : VariantRank(a).CompareTo(VariantRank(b));
    }

    private static string MapKey(string file)
    {
        if (file.EndsWith(".zombie.vlmap", StringComparison.Ordinal))
            return file.Substring(0, file.Length - ".zombie.vlmap".Length);
        if (file.EndsWith(".vlmap", StringComparison.Ordinal))
            return file.Substring(0, file.Length - ".vlmap".Length);
        return file;
    }

    private static int VariantRank(string file)
    {
        return file.EndsWith(".zombie.vlmap", StringComparison.Ordinal) ? 0 : 1;
    }

    // Existing one-entry-per-line index, read back so a filtered run merges.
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

    private static List<string> FilterScenes(List<string> paths)
    {
        string only = Environment.GetEnvironmentVariable(OnlyEnvVar);
        if (string.IsNullOrEmpty(only)) return paths;

        string[] wanted = only.Split(',');
        List<string> kept = new List<string>();
        foreach (string scene in paths)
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
        return kept;
    }

    private static void WriteProps(string outRoot, string noExt, string props)
    {
        if (string.IsNullOrEmpty(props)) return;
        string path = Path.Combine(outRoot, noExt + ".props.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, props);
    }

    [MenuItem("BlockStrike/Debug Office Map")]
    public static void DebugMap()
    {
        Scene scene = EditorSceneManager.OpenScene("Assets/Levels/Maps/Others/Office/Office.unity", OpenSceneMode.Single);
        int total = 0, active = 0, disabled = 0, box = 0, mesh = 0, meshNull = 0, meshVerts = 0, meshTris = 0;
        foreach (Collider c in Resources.FindObjectsOfTypeAll<Collider>())
        {
            if (c == null || c.gameObject.scene != scene) continue;
            total++;
            if (!c.enabled || !c.gameObject.activeInHierarchy) { disabled++; continue; }
            active++;
            BoxCollider b = c as BoxCollider;
            if (b != null) { box++; continue; }
            MeshCollider mc = c as MeshCollider;
            if (mc != null)
            {
                mesh++;
                if (mc.sharedMesh == null) { meshNull++; continue; }
                meshVerts += mc.sharedMesh.vertexCount;
                int[] t = mc.sharedMesh.triangles;
                meshTris += t == null ? 0 : t.Length / 3;
            }
        }
        Debug.Log("MAPDEBUG total=" + total + " active=" + active + " disabled=" + disabled +
                  " box=" + box + " mesh=" + mesh + " meshNull=" + meshNull +
                  " meshVerts=" + meshVerts + " meshTris=" + meshTris);
    }

    private class ExportResult
    {
        public byte[] Data;
        public string Json;
        public string PropsJson;
        public int PropErrors;
        public int Triangles;
        public int Spawns;
        public int BlockCount;
        public int ButtonCount;
    }

    private static ExportResult ExportScene(string path, int variant)
    {
        Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);

        HashSet<GameObject> allModeTargets = new HashSet<GameObject>();
        HashSet<GameObject> activeModeTargets = new HashSet<GameObject>();
        foreach (ModeObject modeObject in Resources.FindObjectsOfTypeAll<ModeObject>())
        {
            if (modeObject == null || modeObject.gameObject.scene != scene || modeObject.Targets == null) continue;
            foreach (GameObject target in modeObject.Targets)
            {
                if (target == null) continue;
                allModeTargets.Add(target);
                if ((int)modeObject.Mode == variant) activeModeTargets.Add(target);
            }
        }

        // One walk over the scene collects every interactive component the props
        // sidecar needs. Everything is grouped per scene object, so a nested prefab
        // instance is dumped once, not once per FindObjectsOfTypeAll batch.
        HashSet<GameObject> dynamicRoots = new HashSet<GameObject>();
        List<ZombieBlock> blocks = new List<ZombieBlock>();
        List<ZombieButton> buttons = new List<ZombieButton>();
        List<TrapButton> trapButtons = new List<TrapButton>();
        List<MonoBehaviour> traps = new List<MonoBehaviour>();
        List<PickupWeaponTrigger> pickups = new List<PickupWeaponTrigger>();
        List<RadiationTrigger> radiationZones = new List<RadiationTrigger>();
        List<KingHillTrigger> kingZones = new List<KingHillTrigger>();
        ZombieEscapeManager escape = null;
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (MonoBehaviour mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                if (mb is ZombieBlock block)
                {
                    blocks.Add(block);
                    dynamicRoots.Add(block.gameObject);
                    if (block.ActiveBlock != null) dynamicRoots.Add(block.ActiveBlock);
                }
                else if (mb is ZombieButton zombieButton)
                {
                    buttons.Add(zombieButton);
                    dynamicRoots.Add(zombieButton.gameObject);
                }
                else if (mb is TrapButton trapButton) trapButtons.Add(trapButton);
                else if (mb is PickupWeaponTrigger pickup) pickups.Add(pickup);
                else if (mb is RadiationTrigger radiation) radiationZones.Add(radiation);
                else if (mb is KingHillTrigger king) kingZones.Add(king);
                else if (mb is ZombieEscapeManager escapeManager) escape = escapeManager;
                else
                {
                    // DeathRun traps all share the Trap* prefix and the same
                    // "Button"+Key channel (TrapEnable, TrapPosition, TrapPath, ...).
                    string typeName = mb.GetType().Name;
                    if (typeName.StartsWith("Trap", StringComparison.Ordinal)) traps.Add(mb);
                }
            }
        }

        GameManager gm = null;
        foreach (GameManager g in Resources.FindObjectsOfTypeAll<GameManager>())
        {
            if (g != null && g.gameObject.scene == scene) { gm = g; break; }
        }

        ZombieMode zombieMode = null;
        foreach (ZombieMode zm in Resources.FindObjectsOfTypeAll<ZombieMode>())
        {
            if (zm != null && zm.gameObject.scene == scene) { zombieMode = zm; break; }
        }
        int propErrors = 0;

        List<DrawElements> spawns = new List<DrawElements>();
        foreach (DrawElements d in Resources.FindObjectsOfTypeAll<DrawElements>())
        {
            if (d == null || d.gameObject.scene != scene) continue;
            if (IsExcluded(d.gameObject, allModeTargets, activeModeTargets, dynamicRoots)) continue;
            spawns.Add(d);
        }
        spawns.Sort((a, b) => string.CompareOrdinal(PathOf(a.transform), PathOf(b.transform)));

        int blueIndex = -1;
        int redIndex = -1;
        List<int> randomIndices = new List<int>();
        if (gm != null)
        {
            if (gm.BlueSpawn != null) blueIndex = spawns.IndexOf(gm.BlueSpawn);
            if (gm.RedSpawn != null) redIndex = spawns.IndexOf(gm.RedSpawn);
            if (gm.RandomSpawn != null)
            {
                foreach (DrawElements d in gm.RandomSpawn)
                {
                    int i = spawns.IndexOf(d);
                    if (i >= 0 && !randomIndices.Contains(i)) randomIndices.Add(i);
                }
            }
        }
        if (randomIndices.Count == 0 && blueIndex < 0 && redIndex < 0)
        {
            for (int i = 0; i < spawns.Count; i++) randomIndices.Add(i);
        }

        List<Vector3> solid = new List<Vector3>(1 << 16);
        List<Vector3> triggers = new List<Vector3>(1 << 12);
        int skipped = 0;

        foreach (Collider c in Resources.FindObjectsOfTypeAll<Collider>())
        {
            if (c == null || c.gameObject.scene != scene) continue;
            if (IsExcluded(c.gameObject, allModeTargets, activeModeTargets, dynamicRoots)) continue;

            // Map geometry is often left disabled in the scene and enabled on load.
            // Export every remaining collider so the server sees the complete map.
            List<Vector3> target = c.isTrigger ? triggers : solid;
            int before = target.Count;

            BoxCollider box = c as BoxCollider;
            if (box != null)
            {
                AddBox(target, box.transform, box.center, box.size);
            }
            else
            {
                MeshCollider mesh = c as MeshCollider;
                if (mesh != null)
                {
                    if (mesh.sharedMesh != null) AddMesh(target, mesh.transform, mesh.sharedMesh);
                }
                else
                {
                    SphereCollider sphere = c as SphereCollider;
                    if (sphere != null)
                    {
                        AddSphere(target, sphere.transform, sphere.center, sphere.radius);
                    }
                    else
                    {
                        CapsuleCollider capsule = c as CapsuleCollider;
                        if (capsule != null)
                        {
                            AddCapsule(target, capsule.transform, capsule.center, capsule.radius, capsule.height, capsule.direction);
                        }
                        else
                        {
                            skipped++;
                        }
                    }
                }
            }

            if (target.Count == before) skipped++;
        }

        Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        for (int i = 0; i < solid.Count; i++)
        {
            min = Vector3.Min(min, solid[i]);
            max = Vector3.Max(max, solid[i]);
        }
        if (solid.Count == 0)
        {
            min = Vector3.zero;
            max = Vector3.zero;
        }

        string rel = path.Substring(MapsRoot.Length + 1);
        string noExt = Path.ChangeExtension(rel, null);
        string name = Path.GetFileName(noExt);
        string category = Path.GetDirectoryName(noExt);
        if (category == null) category = string.Empty;
        category = category.Replace('\\', '/');
        string variantName = variant == ZombieMode ? "zombie" : "default";

        byte[] data;
        using (MemoryStream ms = new MemoryStream())
        using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
        {
            w.Write(Encoding.ASCII.GetBytes(Magic));
            w.Write(Version);
            w.Write(name);
            w.Write(category);
            w.Write(variantName);
            WriteVec3(w, min);
            WriteVec3(w, max);

            w.Write((uint)spawns.Count);
            for (int i = 0; i < spawns.Count; i++)
            {
                DrawElements d = spawns[i];
                WriteVec3(w, d.transform.position);
                WriteVec3(w, d.transform.eulerAngles);
                WriteVec3(w, d.Size);
                byte team = 0;
                if (i == blueIndex) team = 1;
                else if (i == redIndex) team = 2;
                byte flags = randomIndices.Contains(i) ? (byte)1 : (byte)0;
                w.Write(team);
                w.Write(flags);
            }

            w.Write(blueIndex);
            w.Write(redIndex);
            w.Write((uint)randomIndices.Count);
            foreach (int i in randomIndices) w.Write(i);

            w.Write((uint)(solid.Count / 3));
            foreach (Vector3 v in solid) WriteVec3(w, v);

            w.Write((uint)(triggers.Count / 3));
            foreach (Vector3 v in triggers) WriteVec3(w, v);

            data = ms.ToArray();
        }

        string json = string.Format(CultureInfo.InvariantCulture,
            "{{\"name\":\"{0}\",\"category\":\"{1}\",\"variant\":\"{2}\",\"file\":\"{3}\",\"spawns\":{4},\"triangles\":{5},\"triggers\":{6},\"bounds\":[{7},{8},{9},{10},{11},{12}],\"hasGameManager\":{13}}}",
            Escape(name), Escape(category), variantName, Escape(noExt + (variant == ZombieMode ? ".zombie" : "") + ".vlmap"), spawns.Count,
            solid.Count / 3, triggers.Count / 3,
            min.x, min.y, min.z, max.x, max.y, max.z, gm != null ? "true" : "false");

        Debug.Log("MAPEXPORT " + name + " " + variantName + " colliders skipped=" + skipped + " spawns=" + spawns.Count +
                  " random=" + randomIndices.Count + " tris=" + (solid.Count / 3) + " triggers=" + (triggers.Count / 3) +
                  " modeTargets=" + activeModeTargets.Count + "/" + allModeTargets.Count);

        return new ExportResult
        {
            Data = data,
            Json = json,
            PropsJson = BuildProps(name, category, variant, blocks, buttons, trapButtons, traps, pickups,
                radiationZones, kingZones, escape, zombieMode, scene, ref propErrors),
            PropErrors = propErrors,
            Triangles = solid.Count / 3,
            Spawns = spawns.Count,
            BlockCount = blocks.Count,
            ButtonCount = buttons.Count
        };
    }

    private static bool IsExcluded(GameObject go, HashSet<GameObject> allModeTargets, HashSet<GameObject> activeModeTargets, HashSet<GameObject> dynamicRoots)
    {
        if (IsUnder(go, dynamicRoots)) return true;
        if (IsUnder(go, allModeTargets) && !IsUnder(go, activeModeTargets)) return true;
        return false;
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

    // Props sidecar, version 2 (spec: 12-triggers-inventory.md §4).
    //
    // One file per map, shared by both .vlmap variants: MapData.PropsRelative
    // maps "<Name>.vlmap" and "<Name>.zombie.vlmap" to the same "<Name>.props.json",
    // so writing it twice would only overwrite the same bytes.
    //
    // Blocks are the zombie barricades. Their state at the start of a round is
    // always "open": ZombieBlock.StartRound sets actived = false, while the scene
    // itself is saved with every barrier switched on - exactly why the owner used
    // to see every hiding place closed. The dump never copies m_IsActive.
    //
    // Button volumes come from the trigger BoxCollider, not from the renderer
    // bounds; the renderer only gives the facing direction ("look").
    private const int PropsVersion = 2;
    private const float ButtonCooldown = 0.2f;   // ZombieButton/TrapButton StartRound: TimerManager.In(nValue.float02)
    private const int BlockHitsPerDamage = 1;    // ZombieBlock.Attack: CountAttack -= nValue.int1
    private const int BlockTeamDamage = 2;       // Team.Red, the only team that may damage a block

    private static string BuildProps(string name, string category, int variant, List<ZombieBlock> blocks,
        List<ZombieButton> buttons, List<TrapButton> trapButtons, List<MonoBehaviour> traps,
        List<PickupWeaponTrigger> pickups, List<RadiationTrigger> radiation, List<KingHillTrigger> king,
        ZombieEscapeManager escape, ZombieMode zombieMode, Scene scene, ref int errors)
    {
        // Both variants load the same props file, so only the first pass writes.
        if (variant != 0) return null;

        HashSet<ZombieBlock> registry = new HashSet<ZombieBlock>();
        int arrayLength = 0;
        int sceneOwned = 0;
        if (zombieMode != null && zombieMode.Blocks != null)
        {
            arrayLength = zombieMode.Blocks.Length;
            foreach (ZombieBlock registered in zombieMode.Blocks)
            {
                if (registered == null) continue;
                registry.Add(registered);
                // A ZombieMode left in a non-zombie scene (BlockParty, Push, Spleef)
                // keeps array slots pointing at prefab assets. Those are not map
                // objects and must not be compared with the scene.
                if (registered.gameObject.scene == scene) sceneOwned++;
            }
        }

        // ZombieMode.Blocks[] is the client's only damage registry: a component
        // that is not in it can never be broken (PhotonAddDamage walks Blocks[] and
        // nothing else). So the number of scene-owned entries must equal the number
        // of ZombieBlock components; a mismatch is a data bug in the scene
        // (Playground 14 vs 16, Sector 39 vs 40) and the export must say so.
        if (blocks.Count > 0 && zombieMode == null)
        {
            Debug.LogError("PROPSERROR " + category + "/" + name + " has " + blocks.Count +
                           " ZombieBlock components but no ZombieMode component at all");
            errors++;
        }
        else if (zombieMode != null && sceneOwned != blocks.Count)
        {
            Debug.LogError("PROPSERROR " + category + "/" + name + " ZombieMode.Blocks=" + arrayLength +
                           " (" + sceneOwned + " of them are objects of this scene) but the scene has " +
                           blocks.Count + " ZombieBlock components");
            errors++;
        }
        else if (arrayLength > 0 && sceneOwned == 0)
        {
            Debug.LogWarning("PROPSWARN " + category + "/" + name + " ZombieMode.Blocks=" + arrayLength +
                             " references no object of this scene (inert leftover, nothing to export)");
        }

        // One button opens several barricades and one Button number can be used by
        // two physical button walls; both are real game data and must be visible.
        Dictionary<int, int> blockUses = new Dictionary<int, int>();
        foreach (ZombieBlock block in blocks)
        {
            blockUses.TryGetValue(block.Button, out int used);
            blockUses[block.Button] = used + 1;
        }
        HashSet<int> buttonIds = new HashSet<int>();
        foreach (ZombieButton button in buttons) buttonIds.Add(button.Button);
        HashSet<int> seenButtons = new HashSet<int>();
        HashSet<int> duplicateButtons = new HashSet<int>();
        foreach (ZombieButton button in buttons)
            if (!seenButtons.Add(button.Button)) duplicateButtons.Add(button.Button);
        foreach (KeyValuePair<int, int> pair in blockUses)
        {
            if (pair.Value > 1)
                Debug.LogWarning("PROPSWARN " + category + "/" + name + " button " + pair.Key +
                                 " opens " + pair.Value + " blocks");
            if (pair.Key > 0 && !buttonIds.Contains(pair.Key))
                Debug.LogWarning("PROPSWARN " + category + "/" + name + " button " + pair.Key +
                                 " has no ZombieButton in the scene");
        }
        foreach (int duplicate in duplicateButtons)
            Debug.LogWarning("PROPSWARN " + category + "/" + name + " button " + duplicate +
                             " is used by more than one ZombieButton");

        StringBuilder sb = new StringBuilder(1 << 14);
        sb.Append("{\n  \"version\": ").Append(PropsVersion).Append(",\n");
        sb.Append("  \"map\": \"").Append(Escape(name)).Append("\",\n");
        sb.Append("  \"category\": \"").Append(Escape(category)).Append("\",\n");
        sb.Append("  \"variant\": \"").Append(blocks.Count > 0 || buttons.Count > 0 ? "zombie" : "all").Append("\",\n");

        sb.Append("  \"blocks\": [");
        for (int i = 0; i < blocks.Count; i++)
        {
            ZombieBlock block = blocks[i];
            if (i > 0) sb.Append(',');
            Bounds b = WorldBounds(block.gameObject);
            // "id" is a unique key for the server, "source_id" stays the scene value:
            // the client groups damage by ZombieBlock.ID, so two barricade pieces may
            // legitimately share it (Playground 5, Office 10, Sector 7).
            sb.Append("\n    {\"id\":").Append(i + 1)
              .Append(",\"source_id\":").Append(block.ID)
              .Append(",\"source_index\":").Append(i)
              .Append(",\"button\":").Append(block.Button)
              .Append(",\"hp\":").Append((int)block.CountAttack)
              .Append(",\"hits_per_damage\":").Append(BlockHitsPerDamage)
              .Append(",\"team_damage\":").Append(BlockTeamDamage)
              .Append(",\"name\":\"").Append(Escape(block.gameObject.name)).Append('"')
              .Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"initial\":\"open\"")
              .Append(",\"solid\":").Append(HasSolidCollider(block.gameObject) ? "true" : "false")
              .Append(",\"walkable\":false")
              .Append(",\"in_registry\":").Append(registry.Contains(block) ? "true" : "false")
              .Append(",\"active_block\":\"").Append(Escape(block.ActiveBlock != null ? block.ActiveBlock.name : "")).Append('"')
              .Append(",\"path\":\"").Append(Escape(PathOf(block.transform))).Append("\"}");
        }
        sb.Append(blocks.Count > 0 ? "\n  ],\n" : "],\n");

        sb.Append("  \"buttons\": [");
        int buttonIndex = 0;
        for (int i = 0; i < buttons.Count; i++)
        {
            ZombieButton button = buttons[i];
            if (buttonIndex++ > 0) sb.Append(',');
            Bounds b = ButtonVolume(button.gameObject);
            sb.Append("\n    {\"button\":").Append(button.Button)
              .Append(",\"source_index\":").Append(i)
              .Append(",\"kind\":\"zombie\"")
              .Append(",\"team\":").Append((int)button.PlayerTeam)
              .Append(",\"name\":\"").Append(Escape(button.gameObject.name)).Append('"')
              .Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"look\":[").Append(F(Look(button.ButtonRenderer, button.transform)))
              .Append("],\"cooldown\":").Append(F(ButtonCooldown))
              .Append(",\"once_per_round\":true")
              .Append(",\"switch_weapon\":0")
              .Append(",\"keycode\":\"").Append(Escape(button.Keycode.ToString())).Append('"')
              .Append(",\"path\":\"").Append(Escape(PathOf(button.transform))).Append("\"}");
        }
        for (int i = 0; i < trapButtons.Count; i++)
        {
            TrapButton button = trapButtons[i];
            if (buttonIndex++ > 0) sb.Append(',');
            Bounds b = ButtonVolume(button.gameObject);
            sb.Append("\n    {\"button\":").Append(button.Key)
              .Append(",\"source_index\":").Append(i)
              .Append(",\"kind\":\"trap\"")
              .Append(",\"team\":").Append((int)button.PlayerTeam)
              .Append(",\"name\":\"").Append(Escape(button.gameObject.name)).Append('"')
              .Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"look\":[").Append(F(Look(button.ButtonRenderer, button.transform)))
              .Append("],\"cooldown\":").Append(F(ButtonCooldown))
              .Append(",\"once_per_round\":true")
              .Append(",\"switch_weapon\":").Append(button.Weapon ? button.SelectWeapon : 0)
              .Append(",\"keycode\":\"").Append(Escape(button.Keycode.ToString())).Append('"')
              .Append(",\"path\":\"").Append(Escape(PathOf(button.transform))).Append("\"}");
        }
        sb.Append(buttonIndex > 0 ? "\n  ],\n" : "],\n");

        sb.Append("  \"traps\": [");
        for (int i = 0; i < traps.Count; i++)
        {
            MonoBehaviour trap = traps[i];
            if (i > 0) sb.Append(',');
            Bounds b;
            if (!TryBounds(trap.gameObject, out b)) b = new Bounds(trap.transform.position, Vector3.zero);
            SerializedObject so = new SerializedObject(trap);
            SerializedProperty key = so.FindProperty("Key");
            SerializedProperty target = so.FindProperty("Target");
            Transform targetTransform = target != null ? target.objectReferenceValue as Transform : null;
            sb.Append("\n    {\"kind\":\"").Append(Escape(trap.GetType().Name)).Append('"')
              .Append(",\"key\":").Append(key != null ? key.intValue : 0)
              .Append(",\"name\":\"").Append(Escape(trap.gameObject.name)).Append('"')
              .Append(",\"target\":\"").Append(Escape(targetTransform != null ? PathOf(targetTransform) : "")).Append('"')
              .Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"params\":{").Append(ParamsJson(so)).Append("}}");
        }
        sb.Append(traps.Count > 0 ? "\n  ],\n" : "],\n");

        sb.Append("  \"timers\": [");
        int timerIndex = 0;
        if (escape != null && escape.doors != null)
        {
            foreach (ZombieEscapeManager.DataClass door in escape.doors)
            {
                if (door == null) continue;
                if (timerIndex++ > 0) sb.Append(',');
                sb.Append("\n    {\"kind\":\"door\"")
                  .Append(",\"at\":").Append(F(door.time))
                  .Append(",\"action\":\"").Append(door.active ? "enable" : "disable").Append('"')
                  .Append(",\"target\":\"").Append(Escape(door.target != null ? PathOf(door.target) : "")).Append("\"}");
            }
        }
        if (escape != null && escape.spawn != null)
        {
            foreach (ZombieEscapeManager.SpawnClass spawn in escape.spawn)
            {
                if (spawn == null) continue;
                if (timerIndex++ > 0) sb.Append(',');
                sb.Append("\n    {\"kind\":\"spawn\"")
                  .Append(",\"at\":").Append(F(spawn.time))
                  .Append(",\"spawn\":[").Append(F(spawn.pos)).Append("],\"spawn_yaw\":").Append(F(spawn.rot.y))
                  .Append(",\"active\":").Append(spawn.active ? "true" : "false").Append('}');
            }
        }
        if (escape != null && escape.defaultSpawn != null)
        {
            if (timerIndex++ > 0) sb.Append(',');
            sb.Append("\n    {\"kind\":\"default_spawn\",\"at\":0")
              .Append(",\"spawn\":[").Append(F(escape.defaultSpawn.pos)).Append("],\"spawn_yaw\":")
              .Append(F(escape.defaultSpawn.rot.y)).Append(", \"active\":")
              .Append(escape.defaultSpawn.active ? "true" : "false").Append('}');
        }
        sb.Append(timerIndex > 0 ? "\n  ],\n" : "],\n");

        sb.Append("  \"pickups\": [");
        for (int i = 0; i < pickups.Count; i++)
        {
            PickupWeaponTrigger pickup = pickups[i];
            if (i > 0) sb.Append(',');
            Bounds b;
            if (!TryBounds(pickup.gameObject, out b)) b = new Bounds(pickup.transform.position, Vector3.zero);
            sb.Append("\n    {\"id\":").Append(i)
              .Append(",\"kind\":\"weapon\",\"weapons\":[").Append(pickup.Weapon).Append(']')
              .Append(",\"name\":\"").Append(Escape(pickup.gameObject.name)).Append('"')
              .Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"respawn\":\"round\",\"path\":\"").Append(Escape(PathOf(pickup.transform))).Append("\"}");
        }
        sb.Append(pickups.Count > 0 ? "\n  ],\n" : "],\n");

        sb.Append("  \"zones\": [");
        int zoneIndex = 0;
        foreach (RadiationTrigger radiationZone in radiation)
        {
            if (zoneIndex++ > 0) sb.Append(',');
            Bounds b;
            if (!TryBounds(radiationZone.gameObject, out b)) b = new Bounds(radiationZone.transform.position, Vector3.zero);
            sb.Append("\n    {\"kind\":\"radiation\",\"team\":").Append((int)radiationZone.PlayerTeam)
              .Append(",\"damage_min\":").Append(radiationZone.DamageMin)
              .Append(",\"damage_max\":").Append(radiationZone.DamageMax)
              .Append(",\"period\":").Append(F(radiationZone.Period))
              .Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"path\":\"").Append(Escape(PathOf(radiationZone.transform))).Append("\"}");
        }
        foreach (KingHillTrigger kingZone in king)
        {
            if (zoneIndex++ > 0) sb.Append(',');
            Bounds b;
            if (!TryBounds(kingZone.gameObject, out b)) b = new Bounds(kingZone.transform.position, Vector3.zero);
            // KingHillTrigger is an empty marker: the zone is a point plus a fixed
            // radius, not a box. Export the radius, otherwise min == max and the
            // server gets a zero-size volume (report 13, section 6).
            sb.Append("\n    {\"kind\":\"king\",\"radius\":").Append(F(KingZoneRadius)).Append(",\"min\":[").Append(F(b.min)).Append("],\"max\":[").Append(F(b.max))
              .Append("],\"path\":\"").Append(Escape(PathOf(kingZone.transform))).Append("\"}");
        }
        sb.Append(zoneIndex > 0 ? "\n  ]\n" : "]\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static Vector3 Look(Renderer renderer, Transform fallback)
    {
        return renderer != null ? renderer.transform.forward : fallback.forward;
    }

    private static bool HasSolidCollider(GameObject go)
    {
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
        {
            if (c == null) continue;
            if (!c.isTrigger) return true;
        }
        return false;
    }

    // World AABB of a collider from its serialized shape. Collider.bounds is
    // zero for a disabled collider, and both exporters run after the collision
    // pass that disables dynamic props, so measuring with bounds alone produced
    // 1x1x1 placeholders (Dust/Office blocks, Sector buttons).
    private static bool TryColliderVolume(Collider c, out Bounds bounds)
    {
        if (c == null) { bounds = new Bounds(); return false; }
        if (c.bounds.size.sqrMagnitude > 1e-6f) { bounds = c.bounds; return true; }
        Matrix4x4 m = c.transform.localToWorldMatrix;
        if (c is BoxCollider box)
        {
            Vector3 half = box.size * 0.5f;
            Vector3 center = box.center;
            bounds = new Bounds(m.MultiplyPoint3x4(center), Vector3.zero);
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = center + new Vector3(
                    (i & 1) == 0 ? -half.x : half.x,
                    (i & 2) == 0 ? -half.y : half.y,
                    (i & 4) == 0 ? -half.z : half.z);
                Vector3 world = m.MultiplyPoint3x4(corner);
                if (i == 0) bounds = new Bounds(world, Vector3.zero);
                bounds.Encapsulate(world);
            }
            return box.size.sqrMagnitude > 0f;
        }
        if (c is SphereCollider sphere)
        {
            float scale = MaxAbsScale(m);
            Vector3 world = m.MultiplyPoint3x4(sphere.center);
            bounds = new Bounds(world, Vector3.one * (2f * Mathf.Abs(sphere.radius) * scale));
            return true;
        }
        if (c is CapsuleCollider capsule)
        {
            float scale = MaxAbsScale(m);
            Vector3 world = m.MultiplyPoint3x4(capsule.center);
            Vector3 size = Vector3.one * (2f * Mathf.Abs(capsule.radius) * scale);
            size[capsule.direction] = Mathf.Abs(capsule.height) * scale;
            bounds = new Bounds(world, size);
            return true;
        }
        if (c is MeshCollider mesh && mesh.sharedMesh != null)
        {
            Bounds local = mesh.sharedMesh.bounds;
            Vector3 center = local.center;
            Vector3 extent = local.extents;
            bounds = new Bounds(m.MultiplyPoint3x4(center), Vector3.zero);
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = center + new Vector3(
                    (i & 1) == 0 ? -extent.x : extent.x,
                    (i & 2) == 0 ? -extent.y : extent.y,
                    (i & 4) == 0 ? -extent.z : extent.z);
                bounds.Encapsulate(m.MultiplyPoint3x4(corner));
            }
            return true;
        }
        bounds = new Bounds();
        return false;
    }

    private static float MaxAbsScale(Matrix4x4 m)
    {
        return Mathf.Max(Mathf.Abs(m.lossyScale.x), Mathf.Abs(m.lossyScale.y), Mathf.Abs(m.lossyScale.z));
    }

    // Activation volume: the trigger BoxCollider of the button object, exactly
    // the shape ZombieButton/TrapButton.OnTriggerEnter tests.
    private static Bounds ButtonVolume(GameObject go)
    {
        bool first = true;
        Bounds bounds = new Bounds(go.transform.position, Vector3.zero);
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
        {
            if (c == null || !c.isTrigger) continue;
            if (!TryColliderVolume(c, out Bounds volume)) continue;
            if (first) { bounds = volume; first = false; }
            else bounds.Encapsulate(volume);
        }
        if (first || bounds.size.sqrMagnitude < 0.01f)
        {
            Debug.LogWarning("PROPSWARN button without a usable trigger collider: " + PathOf(go.transform));
            bounds = WorldBounds(go);
        }
        return bounds;
    }

    static bool TryBounds(GameObject go, out Bounds bounds)
    {
        bounds = new Bounds(go.transform.position, Vector3.zero);
        bool first = true;
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
        {
            if (!TryColliderVolume(c, out Bounds volume)) continue;
            if (first) { bounds = volume; first = false; }
            else bounds.Encapsulate(volume);
        }
        return !first;
    }

    // Top-level serialized fields of a component, for the traps the props format
    // does not model field by field yet.
    private static string ParamsJson(SerializedObject so)
    {
        StringBuilder sb = new StringBuilder();
        SerializedProperty it = so.GetIterator();
        bool enter = true;
        while (it.NextVisible(enter))
        {
            enter = false;
            if (it.propertyPath.IndexOf('.') >= 0) continue;
            if (it.propertyPath == "m_Script") continue;
            string value = ParamValue(it);
            if (value == null) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append('"').Append(it.propertyPath).Append("\":").Append(value);
        }
        return sb.ToString();
    }

    private static string ParamValue(SerializedProperty p)
    {
        switch (p.propertyType)
        {
            case SerializedPropertyType.Integer: return p.intValue.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
            case SerializedPropertyType.Float: return F(p.floatValue);
            case SerializedPropertyType.String: return "\"" + Escape(p.stringValue) + "\"";
            case SerializedPropertyType.Enum:
                if (p.enumNames != null && p.enumValueIndex >= 0 && p.enumValueIndex < p.enumNames.Length)
                    return "\"" + Escape(p.enumNames[p.enumValueIndex]) + "\"";
                return p.enumValueIndex.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Vector2: return "[" + F(p.vector2Value.x) + "," + F(p.vector2Value.y) + "]";
            case SerializedPropertyType.Vector3: return "[" + F(p.vector3Value) + "]";
            case SerializedPropertyType.Vector4: return "[" + F(p.vector4Value.x) + "," + F(p.vector4Value.y) +
                                                           "," + F(p.vector4Value.z) + "," + F(p.vector4Value.w) + "]";
            case SerializedPropertyType.Quaternion: return "[" + F(p.quaternionValue.eulerAngles) + "]";
            case SerializedPropertyType.Color: return "[" + F(p.colorValue.r) + "," + F(p.colorValue.g) +
                                                        "," + F(p.colorValue.b) + "," + F(p.colorValue.a) + "]";
            case SerializedPropertyType.ObjectReference:
                UnityEngine.Object o = p.objectReferenceValue;
                return o == null ? "null" : "\"" + Escape(o.name) + "\"";
            case SerializedPropertyType.LayerMask: return p.intValue.ToString(CultureInfo.InvariantCulture);
            default: return null;
        }
    }

    private static Bounds WorldBounds(GameObject go)
    {
        bool first = true;
        Bounds bounds = new Bounds(go.transform.position, Vector3.zero);
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
        {
            if (!TryColliderVolume(c, out Bounds volume)) continue;
            if (first) { bounds = volume; first = false; }
            else bounds.Encapsulate(volume);
        }
        if (first)
        {
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (first) { bounds = r.bounds; first = false; }
                else bounds.Encapsulate(r.bounds);
            }
        }
        if (bounds.size.sqrMagnitude < 0.01f)
            bounds = new Bounds(go.transform.position, new Vector3(1f, 1f, 1f));
        return bounds;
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

    private static string Escape(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string F(float v)
    {
        return v.ToString("F3", CultureInfo.InvariantCulture);
    }

    private static string F(Vector3 v)
    {
        return F(v.x) + "," + F(v.y) + "," + F(v.z);
    }

    private static void WriteVec3(BinaryWriter w, Vector3 v)
    {
        w.Write(v.x);
        w.Write(v.y);
        w.Write(v.z);
    }

    private static void AddBox(List<Vector3> tris, Transform t, Vector3 center, Vector3 size)
    {
        Vector3 h = size * 0.5f;
        Vector3[] c = new Vector3[8];
        c[0] = t.TransformPoint(center + new Vector3(-h.x, -h.y, -h.z));
        c[1] = t.TransformPoint(center + new Vector3(h.x, -h.y, -h.z));
        c[2] = t.TransformPoint(center + new Vector3(h.x, h.y, -h.z));
        c[3] = t.TransformPoint(center + new Vector3(-h.x, h.y, -h.z));
        c[4] = t.TransformPoint(center + new Vector3(-h.x, -h.y, h.z));
        c[5] = t.TransformPoint(center + new Vector3(h.x, -h.y, h.z));
        c[6] = t.TransformPoint(center + new Vector3(h.x, h.y, h.z));
        c[7] = t.TransformPoint(center + new Vector3(-h.x, h.y, h.z));

        AddQuad(tris, c[0], c[2], c[1], c[3]);
        AddQuad(tris, c[4], c[5], c[6], c[7]);
        AddQuad(tris, c[0], c[1], c[5], c[4]);
        AddQuad(tris, c[3], c[7], c[6], c[2]);
        AddQuad(tris, c[0], c[4], c[7], c[3]);
        AddQuad(tris, c[1], c[2], c[6], c[5]);
    }

    private static void AddQuad(List<Vector3> tris, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        tris.Add(a); tris.Add(b); tris.Add(c);
        tris.Add(a); tris.Add(c); tris.Add(d);
    }

    private static void AddMesh(List<Vector3> tris, Transform t, Mesh mesh)
    {
        Vector3[] verts = mesh.vertices;
        int[] indices = mesh.triangles;
        if (verts == null || indices == null || indices.Length < 3) return;

        Matrix4x4 m = t.localToWorldMatrix;
        Vector3[] world = new Vector3[verts.Length];
        for (int i = 0; i < verts.Length; i++) world[i] = m.MultiplyPoint3x4(verts[i]);

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            tris.Add(world[indices[i]]);
            tris.Add(world[indices[i + 1]]);
            tris.Add(world[indices[i + 2]]);
        }
    }

    private static void AddSphere(List<Vector3> tris, Transform t, Vector3 center, float radius)
    {
        const int segments = 12;
        const int rings = 6;
        Vector3[] grid = new Vector3[(rings + 1) * (segments + 1)];
        for (int y = 0; y <= rings; y++)
        {
            float v = (float)y / rings;
            float phi = Mathf.PI * v;
            for (int x = 0; x <= segments; x++)
            {
                float u = (float)x / segments;
                float theta = Mathf.PI * 2f * u;
                Vector3 p = new Vector3(
                    Mathf.Sin(phi) * Mathf.Cos(theta),
                    Mathf.Cos(phi),
                    Mathf.Sin(phi) * Mathf.Sin(theta)) * radius;
                grid[y * (segments + 1) + x] = t.TransformPoint(center + p);
            }
        }
        for (int y = 0; y < rings; y++)
        {
            for (int x = 0; x < segments; x++)
            {
                Vector3 a = grid[y * (segments + 1) + x];
                Vector3 b = grid[y * (segments + 1) + x + 1];
                Vector3 c = grid[(y + 1) * (segments + 1) + x];
                Vector3 d = grid[(y + 1) * (segments + 1) + x + 1];
                AddQuad(tris, a, b, d, c);
            }
        }
    }

    private static void AddCapsule(List<Vector3> tris, Transform t, Vector3 center, float radius, float height, int direction)
    {
        float half = Mathf.Max(0f, height * 0.5f - radius);
        Vector3 axis = direction == 0 ? Vector3.right : (direction == 2 ? Vector3.forward : Vector3.up);
        AddSphere(tris, t, center + axis * half, radius);
        AddSphere(tris, t, center - axis * half, radius);
        Vector3 size;
        if (direction == 0) size = new Vector3(half * 2f, radius * 2f, radius * 2f);
        else if (direction == 2) size = new Vector3(radius * 2f, radius * 2f, half * 2f);
        else size = new Vector3(radius * 2f, half * 2f, radius * 2f);
        AddBox(tris, t, center, size);
    }
}
