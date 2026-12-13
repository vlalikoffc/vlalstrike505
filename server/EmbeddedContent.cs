using System.IO.Compression;
using System.Reflection;

namespace VlalStrike.Server;

/// <summary>
/// Read-only view of the maps/ folder packed into the assembly by the
/// PackEmbeddedMaps build target. The archive is opened once; entries are read
/// on demand, so the hundred-plus megabytes of map data are never duplicated
/// in memory and a published server runs without any files next to it.
/// </summary>
public static class EmbeddedContent
{
    public const string ResourceName = "VlalStrike.Server.embedded-maps.zip";

    private static readonly Lazy<ZipArchive?> Archive =
        new(Open, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool Available => Archive.Value != null;

    public static IEnumerable<ZipArchiveEntry> Entries()
    {
        return Archive.Value?.Entries ?? Enumerable.Empty<ZipArchiveEntry>();
    }

    public static ZipArchiveEntry? Find(string relativePath)
    {
        string wanted = Normalize(relativePath);
        foreach (ZipArchiveEntry entry in Entries())
        {
            if (string.Equals(Normalize(entry.FullName), wanted, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    public static Stream? OpenRead(string relativePath)
    {
        return Find(relativePath)?.Open();
    }

    public static byte[]? ReadAllBytes(string relativePath)
    {
        using Stream? stream = OpenRead(relativePath);
        if (stream == null) return null;
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static string Normalize(string path)
    {
        return path.Replace('\\', '/').TrimStart('/');
    }

    /// <summary>FNV-1a: stable across runs, used to key caches on content.</summary>
    public static long StableHash(ReadOnlySpan<byte> bytes)
    {
        ulong hash = 14695981039346656037UL;
        foreach (byte b in bytes)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return (long)(hash & 0x7FFFFFFFFFFFFFFF);
    }

    private static ZipArchive? Open()
    {
        try
        {
            Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (stream == null)
            {
                Console.WriteLine("embedded maps: archive not found in " + Assembly.GetExecutingAssembly().GetName().Name);
                return null;
            }
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }
        catch (Exception ex)
        {
            Console.WriteLine("embedded maps: cannot open archive: " + ex.Message);
            return null;
        }
    }
}
