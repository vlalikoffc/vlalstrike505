using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VlalStrike.Server;

public struct TriggerBox
{
    public Vector3 Min;
    public Vector3 Max;

    public bool Contains(Vector3 p, float pad = 0f)
    {
        return p.X >= Min.X - pad && p.X <= Max.X + pad &&
               p.Y >= Min.Y - pad && p.Y <= Max.Y + pad &&
               p.Z >= Min.Z - pad && p.Z <= Max.Z + pad;
    }

    public bool ContainsXZ(Vector3 p, float pad = 0f)
    {
        return p.X >= Min.X - pad && p.X <= Max.X + pad &&
               p.Z >= Min.Z - pad && p.Z <= Max.Z + pad;
    }
}

public sealed class TeleportTrigger
{
    public TriggerBox Box;
    public Vector3 To;
    public float Yaw;
    public string Name = "";
}

public sealed class ClimbVolume
{
    public TriggerBox Box;
    public string Name = "";
}

// Trigger geometry lives next to the .vlmap files in triggers.json. It is
// exported from the Unity scenes because the binary map only has collision
// triangles and cannot describe "this volume teleports there".
public static class MapTriggers
{
    /// <summary>Changes whenever triggers.json changes; part of the nav cache key.</summary>
    public static long Stamp { get; private set; }

    public static void Load(string root, Dictionary<string, MapData> maps)
    {
        string path = Path.Combine(root, "triggers.json");
        string text;
        string origin;
        if (File.Exists(path))
        {
            FileInfo info = new(path);
            Stamp = info.Length * 31 + info.LastWriteTimeUtc.Ticks;
            text = File.ReadAllText(path);
            origin = path;
        }
        else
        {
            // The host may ship without a maps folder: the same file is packed
            // into the assembly at build time.
            byte[]? embedded = EmbeddedContent.ReadAllBytes("triggers.json");
            if (embedded == null)
            {
                Console.WriteLine("triggers: " + path + " not found and no embedded triggers.json");
                return;
            }
            Stamp = embedded.Length * 31L + EmbeddedContent.StableHash(embedded);
            text = Encoding.UTF8.GetString(embedded);
            origin = "embedded triggers.json";
        }

        using JsonDocument doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("maps", out JsonElement mapsElement))
            throw new InvalidDataException("triggers.json has no maps object");

        int loadedMaps = 0, teleports = 0, climbs = 0;
        foreach (JsonProperty prop in mapsElement.EnumerateObject())
        {
            List<MapData> targets = new();
            HashSet<MapData> seen = new();
            foreach (MapData candidate in maps.Values)
            {
                if (!seen.Add(candidate)) continue;
                if (candidate.Name.Equals(prop.Name, StringComparison.OrdinalIgnoreCase) ||
                    (candidate.Category + "/" + candidate.Name).Equals(prop.Name, StringComparison.OrdinalIgnoreCase))
                    targets.Add(candidate);
            }
            if (targets.Count == 0) continue;

            List<TeleportTrigger> tp = new();
            List<ClimbVolume> cl = new();
            if (prop.Value.TryGetProperty("teleports", out JsonElement tps))
            {
                foreach (JsonElement e in tps.EnumerateArray())
                {
                    if (!e.TryGetProperty("to", out JsonElement to) ||
                        !e.TryGetProperty("min", out JsonElement min) ||
                        !e.TryGetProperty("max", out JsonElement max)) continue;
                    tp.Add(new TeleportTrigger
                    {
                        Name = e.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "",
                        Box = new TriggerBox { Min = Vec(min), Max = Vec(max) },
                        To = Vec(to),
                        Yaw = e.TryGetProperty("yaw", out JsonElement y) ? y.GetSingle() : 0f
                    });
                }
            }
            if (prop.Value.TryGetProperty("climbs", out JsonElement cls))
            {
                foreach (JsonElement e in cls.EnumerateArray())
                {
                    if (!e.TryGetProperty("min", out JsonElement min) ||
                        !e.TryGetProperty("max", out JsonElement max)) continue;
                    cl.Add(new ClimbVolume
                    {
                        Name = e.TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "",
                        Box = new TriggerBox { Min = Vec(min), Max = Vec(max) }
                    });
                }
            }

            foreach (MapData map in targets)
            {
                map.Teleports = tp.ToArray();
                map.Climbs = cl.ToArray();
            }
            teleports += tp.Count;
            climbs += cl.Count;
            loadedMaps++;
        }
        Console.WriteLine($"triggers: {loadedMaps} maps, {teleports} teleports, {climbs} climb volumes ({origin})");
    }

    private static Vector3 Vec(JsonElement e)
    {
        return new Vector3(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
    }
}
