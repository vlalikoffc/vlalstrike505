// F3-fix diagnostic probe. Read-only: opens one map scene, applies the same
// variant + dynamic-prop pass the exporter does, then replays the exact rays
// from its .rays.json against EVERY collider in the physics scene. Every hit is
// tagged with the classification the exporter would give it (solid / trigger /
// dynamic / skipped-inactive), and carries full identity (instanceID, hierarchy
// path, mesh instanceID, convex, enabled) so a dump/server disagreement can be
// traced to a concrete object.
//
// Batch entry:
//   -batchmode -quit -executeMethod F3FixRayProbe.Probe
//     -probeScene    Assets/Levels/Maps/Others/Office/Office.unity
//     -probeRays     /tmp/probe-rays.txt
//     -probeOut      /tmp/probe-out.txt
//     -probeVariant  0|7        (0 = default, 7 = ZombieMode)
//
// Rays file: one ray per line, "label|ox oy oz|dx dy dz" (invariant culture).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class F3FixRayProbe
{
    private const int ZombieMode = 7;

    private sealed class RayLine
    {
        public string Label;
        public Vector3 Origin;
        public Vector3 Direction;
    }

    private static HashSet<GameObject> dynamicRoots;
    private static bool recook;

    public static void Probe()
    {
        string scenePath = Arg("-probeScene");
        string raysPath = Arg("-probeRays");
        string outPath = Arg("-probeOut");
        int variant = int.Parse(Arg("-probeVariant") ?? "0", CultureInfo.InvariantCulture);
        recook = (Arg("-probeRecook") ?? "0") == "1";
        if (string.IsNullOrEmpty(scenePath) || string.IsNullOrEmpty(raysPath) || string.IsNullOrEmpty(outPath))
        {
            Console.WriteLine("PROBE missing args");
            EditorApplication.Exit(2);
            return;
        }

        List<RayLine> rays = new List<RayLine>();
        foreach (string line in File.ReadAllLines(raysPath))
        {
            string t = line.Trim();
            if (t.Length == 0 || t[0] == '#') continue;
            string[] parts = t.Split('|');
            if (parts.Length != 3) continue;
            rays.Add(new RayLine
            {
                Label = parts[0],
                Origin = Vec(parts[1]),
                Direction = Vec(parts[2]).normalized
            });
        }

        Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
        ApplyVariant(scene, variant);
        dynamicRoots = FindDynamicRoots(scene);
        Physics.SyncTransforms();

        Collider[] all = UnityEngine.Object.FindObjectsOfType<Collider>(true);
        int solid = 0, trigger = 0, dynamic = 0, inactive = 0;
        foreach (Collider c in all)
        {
            string tag = Classify(c);
            if (tag == "solid") solid++;
            else if (tag == "trigger") trigger++;
            else if (tag == "dynamic") dynamic++;
            else inactive++;
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("PROBE scene=" + scenePath + " variant=" + variant +
                      " loaded=" + scene.isLoaded + " colliders=" + all.Length +
                      " solid=" + solid + " triggers=" + trigger + " dynamic=" + dynamic +
                      " skippedInactive=" + inactive + " rays=" + rays.Count);

        foreach (RayLine ray in rays)
        {
            sb.AppendLine();
            sb.AppendLine("RAY " + ray.Label + " o=" + V(ray.Origin) + " d=" + V(ray.Direction));

            List<string> hits = new List<string>();
            List<float> dists = new List<float>();
            List<Collider> orderCollider = new List<Collider>();
            foreach (Collider c in all)
            {
                if (c == null) continue;
                string tag = Classify(c);
                Ray r = new Ray(ray.Origin, ray.Direction);
                RaycastHit hit;
                if (!c.Raycast(r, out hit, 5000f)) continue;
                hits.Add(tag + " " + Describe(c, hit));
                dists.Add(hit.distance);
                orderCollider.Add(c);
            }

            int[] order = new int[hits.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            float[] keys = dists.ToArray();
            Array.Sort(keys, order);

            sb.AppendLine("  per-collider hits=" + hits.Count + " (nearest first)");
            int shown = 0;
            for (int k = 0; k < order.Length; k++)
            {
                sb.AppendLine("   t=" + keys[k].ToString("F4", CultureInfo.InvariantCulture) + " " + hits[order[k]]);
                if (++shown >= 12)
                {
                    sb.AppendLine("   ... (" + (hits.Count - shown) + " more)");
                    break;
                }
            }

            if (recook && order.Length > 0)
            {
                Collider nearest = orderCollider[order[0]];
                if (nearest is MeshCollider)
                {
                    float before = keys[0];
                    float after = Recook(nearest, ray, out bool recooked);
                    sb.AppendLine("  RECOOK " + ray.Label + " t_before=" +
                                  before.ToString("F4", CultureInfo.InvariantCulture) +
                                  " t_after=" + after.ToString("F4", CultureInfo.InvariantCulture) +
                                  " delta=" + ((after - before) * 1000f).ToString("F4", CultureInfo.InvariantCulture) +
                                  " mm recooked=" + (recooked ? 1 : 0));
                }
                else
                {
                    sb.AppendLine("  RECOOK " + ray.Label + " nearest is not a MeshCollider, skipped");
                }
            }
        }

        File.WriteAllText(outPath, sb.ToString());
        Console.WriteLine(sb.ToString());
        Console.WriteLine("PROBE wrote " + outPath);
        EditorApplication.Exit(0);
    }

    // Drops PhysX's cooked copy of a MeshCollider and forces a fresh cook from
    // the same mesh. In-memory only: the scene is never saved.
    private static float Recook(Collider collider, RayLine ray, out bool recooked)
    {
        recooked = false;
        MeshCollider mc = collider as MeshCollider;
        if (mc == null || mc.sharedMesh == null) return -1f;
        Mesh mesh = mc.sharedMesh;
        bool convex = mc.convex;
        mc.enabled = false;
        mc.sharedMesh = null;
        mc.convex = !convex;
        Physics.SyncTransforms();
        mc.convex = convex;
        mc.sharedMesh = mesh;
        mc.enabled = true;
        Physics.SyncTransforms();
        recooked = true;
        RaycastHit hit;
        if (!mc.Raycast(new Ray(ray.Origin, ray.Direction), out hit, 5000f)) return -1f;
        return hit.distance;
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
        if (roots == null || roots.Count == 0) return false;
        Transform t = go.transform;
        while (t != null)
        {
            if (roots.Contains(t.gameObject)) return true;
            t = t.parent;
        }
        return false;
    }

    // Same order as ExportCollision.ExportScene: dynamic first, then inactive.
    private static string Classify(Collider c)
    {
        if (IsUnder(c.gameObject, dynamicRoots)) return "DYNAMIC";
        if (!c.enabled || !c.gameObject.activeInHierarchy) return "SKIPPED";
        bool known = c is BoxCollider || c is MeshCollider || c is SphereCollider || c is CapsuleCollider;
        if (!known) return "UNKNOWN";
        return c.isTrigger ? "trigger" : "solid";
    }

    private static string Describe(Collider c, RaycastHit hit)
    {
        GameObject go = c.gameObject;
        StringBuilder sb = new StringBuilder();
        MeshCollider mc = c as MeshCollider;
        BoxCollider bc = c as BoxCollider;
        sb.Append(c.GetType().Name);
        sb.Append(" id=").Append(c.GetInstanceID());
        sb.Append(" go=\"").Append(Path(go)).Append("\"");
        sb.Append(" enabled=").Append(c.enabled ? 1 : 0);
        sb.Append(" trigger=").Append(c.isTrigger ? 1 : 0);
        sb.Append(" layer=").Append(go.layer);
        if (mc != null)
        {
            sb.Append(" convex=").Append(mc.convex ? 1 : 0);
            sb.Append(" meshId=").Append(mc.sharedMesh != null ? mc.sharedMesh.GetInstanceID() : 0);
            sb.Append(" mesh=\"").Append(mc.sharedMesh != null ? mc.sharedMesh.name : "null").Append("\"");
            sb.Append(" verts=").Append(mc.sharedMesh != null ? mc.sharedMesh.vertexCount : 0);
            sb.Append(" tris=").Append(mc.sharedMesh != null ? mc.sharedMesh.triangles.Length / 3 : 0);
        }
        if (bc != null)
        {
            sb.Append(" size=").Append(V(bc.size)).Append(" center=").Append(V(bc.center));
        }
        sb.Append(" scale=").Append(V(c.transform.lossyScale));
        sb.Append(" point=").Append(V(hit.point));
        sb.Append(" normal=").Append(V(hit.normal));
        sb.Append(" comps=");
        MonoBehaviour[] mbs = go.GetComponents<MonoBehaviour>();
        for (int i = 0; i < mbs.Length && i < 6; i++)
            if (mbs[i] != null) sb.Append(mbs[i].GetType().Name).Append(',');
        return sb.ToString();
    }

    private static string Path(GameObject go)
    {
        string p = go.name;
        Transform t = go.transform.parent;
        int guard = 0;
        while (t != null && guard++ < 12)
        {
            p = t.name + "/" + p;
            t = t.parent;
        }
        return p;
    }

    private static string V(Vector3 v)
    {
        return "(" + v.x.ToString("R", CultureInfo.InvariantCulture) + "," +
               v.y.ToString("R", CultureInfo.InvariantCulture) + "," +
               v.z.ToString("R", CultureInfo.InvariantCulture) + ")";
    }

    private static Vector3 Vec(string s)
    {
        string[] p = s.Trim().Replace("(", "").Replace(")", "").Split(new[] { ',' }, StringSplitOptions.None);
        return new Vector3(F(p[0]), F(p[1]), F(p[2]));
    }

    private static float F(string s)
    {
        return float.Parse(s.Trim(), CultureInfo.InvariantCulture);
    }

    private static string Arg(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}
