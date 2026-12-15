using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

// Exports every trigger volume of a map scene into a JSON sidecar the server can
// load. The .vlmap already carries collision geometry, but not which trigger does
// what or where it sends the player.
//
// Unlike the 3.7.0 exporter this does not read a whitelist of map names and does
// not only look at TriggerTeleport/ClimbSystem: it walks the whole scene, finds
// every object that either has a trigger collider or carries a component whose
// name/behaviour looks like a gameplay trigger, and writes each one with its
// type, path, bounds and the serialized parameters. Types the server does not
// simulate yet are still exported (with a note in the report), never dropped.
//
// Output: server/maps/triggers.json, version 2:
//   { "version": 2, "unity": "...", "types": {"<Component>": count},
//     "maps": { "Category/Name": { "teleports": [...], "climbs": [...],
//                                  "triggers": [ {type,name,path,layer,
//                                                 min,max,components,params} ] } } }
public static class MapTriggersExporter
{
    const string MapsRoot = "Assets/Levels/Maps";
    const string OutputName = "triggers.json";

    // Tutorials stay on the client (owner decision V-10).
    const string TutorialsRoot = "Assets/Levels/Maps/Tutorials/";

    // Components that are trigger logic in 5.0.5 (PlayerInput/OnTriggerEnter
    // implementations). A scene object carrying one of these is exported even
    // when its collider is not flagged as a trigger, so an authoring mistake is
    // visible in the dump instead of silently lost.
    static readonly string[] KnownTriggerTypes =
    {
        "TriggerTeleport", "ClimbSystem", "DeadTrigger", "TrapTrigger",
        "RadiationTrigger", "PickupWeaponTrigger", "WaterSystem",
        "KingHillTrigger", "TriggerCallback", "PlayerTriggerDetector",
        "ZombieBlock", "ZombieButton"
    };

    // What the client does with the component, so the server side can be written
    // from the dump alone.
    static readonly Dictionary<string, string> Behaviour = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "TriggerTeleport", "teleports the player on enter (Position, else Target, else TargetElement spawn)" },
        { "ClimbSystem", "sets climbing on while the player stands inside" },
        { "DeadTrigger", "kills the player on enter (nValue.int10000 damage)" },
        { "TrapTrigger", "deals nValue.int1000 damage on enter" },
        { "RadiationTrigger", "damages the listed team every Period while inside" },
        { "PickupWeaponTrigger", "gives the listed rifle for 0.05 s on enter" },
        { "WaterSystem", "turns water mode on inside, freeGravity from the inspector" },
        { "KingHillTrigger", "king-of-the-hill capture volume (logic lives in the mode)" },
        { "TriggerCallback", "invokes inspector UnityEvents on enter/exit" },
        { "PlayerTriggerDetector", "kills PlayerInput.instance on enter" },
        { "ZombieBlock", "dynamic prop, simulated by the server (props.json)" },
        { "ZombieButton", "dynamic prop, simulated by the server (props.json)" }
    };

    [MenuItem("BlockStrike/Export Map Triggers")]
    public static void Run()
    {
        ExportAll();
        EditorApplication.Exit(0);
    }

    // Batch entry: -batchmode -quit -executeMethod MapTriggersExporter.ExportAll
    public static void ExportAll()
    {
        string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string serverRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", "server", "maps"));
        Directory.CreateDirectory(serverRoot);

        List<string> scenes = new List<string>();
        foreach (string guid in AssetDatabase.FindAssets("t:Scene", new[] { MapsRoot }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) continue;
            if (path.StartsWith(TutorialsRoot, StringComparison.Ordinal)) continue;
            scenes.Add(path);
        }
        scenes.Sort(StringComparer.Ordinal);
        Debug.Log("TRIGGEREXPORT scenes=" + scenes.Count + " unity=" + Application.unityVersion);

        Dictionary<string, int> typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        HashSet<string> unknownTypes = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> unknownObjects = new HashSet<string>(StringComparer.Ordinal);
        StringBuilder mapsJson = new StringBuilder();
        int mapCount = 0, teleports = 0, climbs = 0, volumes = 0;

        foreach (string path in scenes)
        {
            Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);

            List<string> tp = new List<string>();
            List<string> cl = new List<string>();
            List<string> tr = new List<string>();

            // Pass 1: every object that owns a trigger collider. That is what
            // Unity actually fires OnTriggerEnter on, whatever the script is.
            List<GameObject> ordered = new List<GameObject>();
            HashSet<GameObject> seen = new HashSet<GameObject>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Collider c in root.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || !c.isTrigger) continue;
                    if (seen.Add(c.gameObject)) ordered.Add(c.gameObject);
                }
            }

            // Pass 2: known trigger components whose collider is not flagged as a
            // trigger (authoring mistake or a marker object). Exported anyway, with
            // triggerCollider=false, so the dump shows the bug instead of hiding it.
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (MonoBehaviour mb in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    if (Array.IndexOf(KnownTriggerTypes, mb.GetType().Name) < 0) continue;
                    if (seen.Add(mb.gameObject)) ordered.Add(mb.gameObject);
                }
            }

            foreach (GameObject go in ordered)
            {
                bool isTrigger = HasTriggerCollider(go);
                string type = PrimaryType(go, out MonoBehaviour primary, out bool known);
                CollectUnknownTypes(go, unknownTypes);
                if (!known) unknownObjects.Add(type);

                Bounds b;
                if (!TryBounds(go, out b))
                {
                    // No collider: still exported (position only), because a
                    // trigger without a volume is a scene bug worth seeing.
                    b = new Bounds(go.transform.position, Vector3.zero);
                }

                string name = go.name;
                typeCounts.TryGetValue(type, out int typeSeen);
                typeCounts[type] = typeSeen + 1;

                tr.Add("        {\"type\":" + J(type) + ",\"name\":" + J(name) +
                       ",\"path\":" + J(PathOf(go.transform)) + ",\"layer\":" + go.layer +
                       ",\"triggerCollider\":" + (isTrigger ? "true" : "false") +
                       ",\"known\":" + (known ? "true" : "false") +
                       ",\"components\":" + ComponentList(go) +
                       ",\"min\":[" + F(b.min) + "],\"max\":[" + F(b.max) + "]" +
                       ",\"does\":" + J(Behaviour.TryGetValue(type, out string what) ? what : "unknown to the exporter") +
                       ",\"params\":{" + Params(primary) + "}}");

                TriggerTeleport t = go.GetComponent<TriggerTeleport>();
                if (t != null)
                {
                    Vector3 to;
                    float yaw;
                    string via;
                    Vector3 spawnSize = Vector3.zero;
                    if (t.Position != Vector3.zero) { to = t.Position; yaw = 0f; via = "position"; }
                    else if (t.Target != null) { to = t.Target.position; yaw = t.Target.eulerAngles.y; via = "target"; }
                    else if (t.TargetElement != null)
                    {
                        // DrawElements.GetSpawnPosition randomises inside Size;
                        // the server gets the spawn area centre plus its size.
                        to = t.TargetElement.transform.position;
                        yaw = t.TargetElement.transform.eulerAngles.y;
                        spawnSize = t.TargetElement.Size;
                        via = "element";
                    }
                    else
                    {
                        to = Vector3.zero; yaw = 0f; via = "none";
                    }
                    tp.Add("        {\"name\":" + J(name) + ",\"min\":[" + F(b.min) + "],\"max\":[" + F(b.max) +
                           "],\"to\":[" + F(to) + "],\"yaw\":" + F(yaw) + ",\"via\":" + J(via) +
                           ",\"spawnSize\":[" + F(spawnSize) + "]}");
                }
                else if (go.GetComponent<ClimbSystem>() != null)
                {
                    cl.Add("        {\"name\":" + J(name) + ",\"min\":[" + F(b.min) + "],\"max\":[" + F(b.max) + "]}");
                }
            }

            string rel = path.Substring(MapsRoot.Length + 1);
            rel = Path.ChangeExtension(rel, null).Replace("\\", "/");
            if (mapCount > 0) mapsJson.Append(",\n");
            mapsJson.Append("    ").Append(J(rel)).Append(": {\n");
            mapsJson.Append("      \"teleports\": [");
            mapsJson.Append(tp.Count > 0 ? "\n" + string.Join(",\n", tp) + "\n      " : "");
            mapsJson.Append("],\n");
            mapsJson.Append("      \"climbs\": [");
            mapsJson.Append(cl.Count > 0 ? "\n" + string.Join(",\n", cl) + "\n      " : "");
            mapsJson.Append("],\n");
            mapsJson.Append("      \"triggers\": [");
            mapsJson.Append(tr.Count > 0 ? "\n" + string.Join(",\n", tr) + "\n      " : "");
            mapsJson.Append("]\n    }");
            mapCount++;
            teleports += tp.Count;
            climbs += cl.Count;
            volumes += tr.Count;
            Debug.Log("TRIGGEREXPORT " + rel + " tp=" + tp.Count + " climb=" + cl.Count + " volumes=" + tr.Count);
        }

        StringBuilder sb = new StringBuilder(mapsJson.Length + 1024);
        sb.Append("{\n  \"version\": 2,\n");
        sb.Append("  \"unity\": ").Append(J(Application.unityVersion)).Append(",\n");
        sb.Append("  \"types\": {");
        bool firstType = true;
        List<string> typeNames = new List<string>(typeCounts.Keys);
        typeNames.Sort(StringComparer.Ordinal);
        foreach (string t in typeNames)
        {
            if (!firstType) sb.Append(", ");
            firstType = false;
            sb.Append(J(t)).Append(": ").Append(typeCounts[t]);
        }
        sb.Append("},\n");
        sb.Append("  \"unknownTypes\": [");
        List<string> unknownNames = new List<string>(unknownTypes);
        unknownNames.Sort(StringComparer.Ordinal);
        for (int i = 0; i < unknownNames.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(J(unknownNames[i]));
        }
        sb.Append("],\n");
        sb.Append("  \"unknownObjects\": [");
        List<string> unknownObjectNames = new List<string>(unknownObjects);
        unknownObjectNames.Sort(StringComparer.Ordinal);
        for (int i = 0; i < unknownObjectNames.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(J(unknownObjectNames[i]));
        }
        sb.Append("],\n");
        sb.Append("  \"maps\": {\n").Append(mapsJson).Append("\n  }\n}\n");

        string outPath = Path.Combine(serverRoot, OutputName);
        File.WriteAllText(outPath, sb.ToString());
        Debug.Log("TRIGGEREXPORT done maps=" + mapCount + " teleports=" + teleports +
                  " climbs=" + climbs + " volumes=" + volumes +
                  " unknownTypes=" + unknownNames.Count + " out=" + outPath);
    }

    // The component that decides what the volume does: a known trigger type if
    // the object has one, otherwise the first script that is not a mesh authoring
    // helper (ProBuilder is everywhere in these scenes).
    static string PrimaryType(GameObject go, out MonoBehaviour primary, out bool known)
    {
        primary = null;
        known = false;
        MonoBehaviour unknown = null;
        foreach (Component c in go.GetComponents<Component>())
        {
            if (!(c is MonoBehaviour mb)) continue;
            string t = mb.GetType().Name;
            if (Array.IndexOf(KnownTriggerTypes, t) >= 0) { primary = mb; known = true; return t; }
            if (unknown == null && !IsNoise(t)) unknown = mb;
        }
        primary = unknown;
        return unknown != null ? unknown.GetType().Name : "TriggerVolume";
    }

    static bool IsNoise(string type)
    {
        if (type.StartsWith("pb_", StringComparison.Ordinal)) return true;
        switch (type)
        {
            case "MeshFilter":
            case "MeshRenderer":
            case "MeshCollider":
            case "BoxCollider":
            case "SphereCollider":
            case "CapsuleCollider":
            case "Animator":
            case "Light":
            case "ParticleSystem":
            case "AudioSource":
            case "Camera":
            case "Terrain":
            case "LODGroup":
            case "ReflectionProbe":
                return true;
            default:
                return false;
        }
    }

    static void CollectUnknownTypes(GameObject go, HashSet<string> unknown)
    {
        foreach (Component c in go.GetComponents<Component>())
        {
            if (!(c is MonoBehaviour mb)) continue;
            string t = mb.GetType().Name;
            if (Array.IndexOf(KnownTriggerTypes, t) >= 0) continue;
            if (IsNoise(t)) continue;
            unknown.Add(t);
        }
    }

    static bool HasTriggerCollider(GameObject go)
    {
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
        {
            if (c == null) continue;
            if (c.isTrigger) return true;
        }
        return false;
    }

    static string ComponentList(GameObject go)
    {
        List<string> names = new List<string>();
        foreach (Component c in go.GetComponents<Component>())
        {
            if (c == null) { names.Add("MissingScript"); continue; }
            names.Add(c.GetType().Name);
        }
        return "[" + string.Join(",", names.ConvertAll(J).ToArray()) + "]";
    }

    // Top-level serialized fields of the component: ints, floats, bools, strings,
    // enums, vectors and object references (by name). Complex values are skipped.
    static string Params(MonoBehaviour mb)
    {
        if (mb == null) return "";
        List<string> parts = new List<string>();
        try
        {
            SerializedObject so = new SerializedObject(mb);
            SerializedProperty it = so.GetIterator();
            bool enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (it.propertyPath.IndexOf('.') >= 0) continue;
                string value = ParamValue(it);
                if (value != null) parts.Add(J(it.propertyPath) + ":" + value);
            }
        }
        catch (Exception ex)
        {
            return "\"_error\":" + J(ex.GetType().Name);
        }
        return string.Join(",", parts.ToArray());
    }

    static string ParamValue(SerializedProperty p)
    {
        switch (p.propertyType)
        {
            case SerializedPropertyType.Integer: return p.intValue.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
            case SerializedPropertyType.Float: return F(p.floatValue);
            case SerializedPropertyType.String: return J(p.stringValue);
            case SerializedPropertyType.Enum:
                if (p.enumNames != null && p.enumValueIndex >= 0 && p.enumValueIndex < p.enumNames.Length)
                    return J(p.enumNames[p.enumValueIndex]);
                return p.enumValueIndex.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Vector2: return "[" + F(p.vector2Value) + "]";
            case SerializedPropertyType.Vector3: return "[" + F(p.vector3Value) + "]";
            case SerializedPropertyType.Vector4: return "[" + F(p.vector4Value) + "]";
            case SerializedPropertyType.Quaternion: return "[" + F(p.quaternionValue.eulerAngles) + "]";
            case SerializedPropertyType.Color: return "[" + F(p.colorValue.r) + "," + F(p.colorValue.g) +
                                                        "," + F(p.colorValue.b) + "," + F(p.colorValue.a) + "]";
            case SerializedPropertyType.ObjectReference:
                UnityEngine.Object o = p.objectReferenceValue;
                return o == null ? "null" : J(o.name);
            case SerializedPropertyType.LayerMask: return p.intValue.ToString(CultureInfo.InvariantCulture);
            default: return null;
        }
    }

    static bool TryBounds(GameObject go, out Bounds bounds)
    {
        bounds = new Bounds();
        bool first = true;
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true))
        {
            if (c == null) continue;
            if (first) { bounds = c.bounds; first = false; }
            else bounds.Encapsulate(c.bounds);
        }
        if (first) return false;

        // A few authored triggers use a zero-size BoxCollider as a marker.
        // The client still fires when a player capsule crosses that point, so
        // give the exported volume enough room to be walked into.
        if (bounds.size.x < 0.3f && bounds.size.y < 0.3f && bounds.size.z < 0.3f)
            bounds.Expand(new Vector3(1.6f, 2.2f, 1.6f));
        else
        {
            Vector3 size = bounds.size;
            if (size.x < 0.3f) size.x = 0.3f;
            if (size.y < 0.3f) size.y = 0.3f;
            if (size.z < 0.3f) size.z = 0.3f;
            bounds.size = size;
        }
        return bounds.size.sqrMagnitude > 0.0001f;
    }

    static string PathOf(Transform t)
    {
        StringBuilder sb = new StringBuilder(t.name);
        while (t.parent != null)
        {
            t = t.parent;
            sb.Insert(0, t.name + "/");
        }
        return sb.ToString();
    }

    static string F(float v) { return v.ToString("F3", CultureInfo.InvariantCulture); }
    static string F(Vector3 v) { return F(v.x) + "," + F(v.y) + "," + F(v.z); }
    static string F(Vector2 v) { return F(v.x) + "," + F(v.y); }
    static string F(Vector4 v) { return F(v.x) + "," + F(v.y) + "," + F(v.z) + "," + F(v.w); }

    static string J(string s)
    {
        if (s == null) return "null";
        StringBuilder sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char ch in s)
        {
            if (ch == '"' || ch == '\\') sb.Append('\\');
            if (ch == '\n') { sb.Append("\\n"); continue; }
            if (ch == '\r') { sb.Append("\\r"); continue; }
            if (ch == '\t') { sb.Append("\\t"); continue; }
            sb.Append(ch);
        }
        sb.Append('"');
        return sb.ToString();
    }
}
