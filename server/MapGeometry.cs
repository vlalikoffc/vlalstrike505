using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace VlalStrike.Server;

// Collision geometry exported from the Unity scene by
// client/Assets/Editor/ExportCollision.cs. One dump per map variant holds the
// exact shapes PhysX uses: oriented boxes, mesh triangles, spheres, capsules.
// Triggers are kept but never used for movement.
//
// The binary is raw deflate; the layout is documented in the exporter. The
// loader is strict about the header so a stale or foreign file fails loudly
// instead of producing a map with holes.

public enum ShapeType : byte
{
    Unknown = 0,
    Box = 1,
    Sphere = 2,
    Capsule = 3,
    Mesh = 4
}

public struct PhysMaterial
{
    public bool Present;
    public float DynamicFriction;
    public float StaticFriction;
    public float Bounciness;
    public byte FrictionCombine;
    public byte BounceCombine;
}

public struct Shape
{
    public ShapeType Type;
    public bool IsTrigger;
    public bool IsStatic;
    public bool Convex;
    /// <summary>Server-simulated dynamic prop (zombie barricade, button). It is in
    /// the dump so the server can tell "a barrier I move" from "no collider", but
    /// it never blocks movement or a ray until the props layer activates it.</summary>
    public bool IsDynamic;
    /// <summary>False when the world matrix cannot be inverted: the primitive
    /// is skipped instead of being treated as an identity-matrix phantom at
    /// the world origin.</summary>
    public bool Valid;
    public int Layer;
    public string Path;
    public Matrix4x4 Matrix;
    public Matrix4x4 Inverse;
    public Vector3 Center;
    public Vector3 Size;
    public float Radius;
    public float Height;
    public int Direction;
    public int TriStart;
    public int TriCount;
    public PhysMaterial Material;
    public Vector3 Min;
    public Vector3 Max;
    public float MaxScale;

    public bool IsPrimitive => Type == ShapeType.Box || Type == ShapeType.Sphere || Type == ShapeType.Capsule;
}

public sealed class MapGeometry
{
    public const string Magic = "VLMGEO01";
    public const uint FormatVersion = 1;

    public string Name = "";
    public string Category = "";
    public string Variant = "";
    public string UnityVersion = "";
    public Vector3 Gravity;
    public float DefaultContactOffset;
    public int SolverIterations;
    public float FixedDeltaTime;
    public bool QueriesHitTriggers;
    public bool QueriesHitBackfaces;
    public bool[] LayerCollides = Array.Empty<bool>();
    public Vector3 Min;
    public Vector3 Max;
    public Shape[] Shapes = Array.Empty<Shape>();
    public Tri[] Triangles = Array.Empty<Tri>();
    public int[] TriangleShape = Array.Empty<int>();
    public int Boxes;
    public int Meshes;
    public int Spheres;
    public int Capsules;
    public int TriggerShapes;
    /// <summary>Dynamic shapes (bit 8): kept in the dump, never in the static BVH.</summary>
    public int DynamicShapes;

    public static string FileName(string category, string name, string variant)
    {
        string suffix = variant.Length > 0 && variant != "default" ? "." + variant : "";
        string file = name + suffix + ".geom";
        return category.Length > 0 ? Path.Combine(category, file) : file;
    }

    public static MapGeometry? TryLoad(string path)
    {
        if (!File.Exists(path)) return null;
        using FileStream fs = File.OpenRead(path);
        using DeflateStream ds = new(fs, CompressionMode.Decompress);
        using BinaryReader br = new(ds, Encoding.UTF8);

        string magic = Encoding.ASCII.GetString(br.ReadBytes(8));
        if (magic != Magic) throw new InvalidDataException("bad geometry magic in " + path);
        uint version = br.ReadUInt32();
        if (version != FormatVersion) throw new InvalidDataException("unsupported geometry version " + version + " in " + path);

        MapGeometry g = new()
        {
            Name = br.ReadString(),
            Category = br.ReadString(),
            Variant = br.ReadString(),
            UnityVersion = br.ReadString()
        };

        g.Gravity = ReadVec3(br);
        g.DefaultContactOffset = br.ReadSingle();
        g.SolverIterations = br.ReadInt32();
        g.FixedDeltaTime = br.ReadSingle();
        g.QueriesHitTriggers = br.ReadByte() != 0;
        g.QueriesHitBackfaces = br.ReadByte() != 0;
        g.LayerCollides = new bool[32 * 32];
        for (int i = 0; i < g.LayerCollides.Length; i++) g.LayerCollides[i] = br.ReadByte() != 0;

        g.Min = ReadVec3(br);
        g.Max = ReadVec3(br);

        int colliderCount = checked((int)br.ReadUInt32());
        List<Shape> shapes = new(colliderCount);
        List<Tri> triangles = new(4096);
        List<int> triShape = new(4096);

        float[] matrix = new float[16];
        int rawTriangles = 0;
        for (int i = 0; i < colliderCount; i++)
        {
            Shape s = new();
            s.Type = (ShapeType)br.ReadByte();
            byte flags = br.ReadByte();
            s.IsTrigger = (flags & 1) != 0;
            s.IsStatic = (flags & 2) != 0;
            s.Convex = (flags & 4) != 0;
            s.IsDynamic = (flags & 8) != 0;
            s.Layer = br.ReadInt32();
            s.Path = br.ReadString();
            for (int k = 0; k < 16; k++) matrix[k] = br.ReadSingle();
            s.Matrix = FromUnity(matrix);
            if (Matrix4x4.Invert(s.Matrix, out Matrix4x4 inv))
            {
                s.Inverse = inv;
                s.Valid = true;
            }
            else
            {
                s.Inverse = Matrix4x4.Identity;
                s.Valid = false;
            }
            s.MaxScale = MaxScale(s.Matrix);
            int shapeIndex = shapes.Count;

            switch (s.Type)
            {
                case ShapeType.Box:
                    s.Center = ReadVec3(br);
                    s.Size = ReadVec3(br);
                    break;
                case ShapeType.Sphere:
                    s.Center = ReadVec3(br);
                    s.Radius = br.ReadSingle();
                    break;
                case ShapeType.Capsule:
                    s.Center = ReadVec3(br);
                    s.Radius = br.ReadSingle();
                    s.Height = br.ReadSingle();
                    s.Direction = br.ReadInt32();
                    break;
                case ShapeType.Mesh:
                {
                    int vertexCount = br.ReadInt32();
                    Vector3[] vertices = new Vector3[vertexCount];
                    for (int v = 0; v < vertexCount; v++)
                        vertices[v] = Vector3.Transform(ReadVec3(br), s.Matrix);
                    int indexCount = br.ReadInt32();
                    int[] indices = new int[indexCount];
                    for (int v = 0; v < indexCount; v++) indices[v] = br.ReadInt32();
                    rawTriangles += (indexCount + 2) / 3;
                    s.TriStart = triangles.Count;
                    if (s.Valid)
                    {
                        for (int v = 0; v + 2 < indexCount; v += 3)
                        {
                            triangles.Add(MapData.MakeTri(vertices[indices[v]], vertices[indices[v + 1]], vertices[indices[v + 2]]));
                            triShape.Add(shapeIndex);
                        }
                    }
                    s.TriCount = triangles.Count - s.TriStart;
                    break;
                }
                default:
                    throw new InvalidDataException("unsupported shape type " + s.Type + " in " + path);
            }

            if (br.ReadByte() != 0)
            {
                s.Material.Present = true;
                s.Material.DynamicFriction = br.ReadSingle();
                s.Material.StaticFriction = br.ReadSingle();
                s.Material.Bounciness = br.ReadSingle();
                s.Material.FrictionCombine = br.ReadByte();
                s.Material.BounceCombine = br.ReadByte();
            }

            ComputeBounds(ref s, triangles);
            shapes.Add(s);
        }

        uint triangleCount = br.ReadUInt32();
        if (triangleCount != (uint)rawTriangles)
            throw new InvalidDataException("geometry triangle count mismatch in " + path);

        g.Shapes = shapes.ToArray();
        g.Triangles = triangles.ToArray();
        g.TriangleShape = triShape.ToArray();
        // Recompute every AABB after the triangle pass: mesh bounds depend on
        // the triangles stored above, and a stale box made the broad phase of
        // the contact resolver miss the primitive that was just moved.
        for (int i = 0; i < g.Shapes.Length; i++)
            if (g.Shapes[i].Valid) ComputeBounds(ref g.Shapes[i], triangles);
        foreach (Shape s in g.Shapes)
        {
            if (!s.Valid) continue;
            if (s.IsTrigger) { g.TriggerShapes++; continue; }
            if (s.IsDynamic) { g.DynamicShapes++; continue; }
            switch (s.Type)
            {
                case ShapeType.Box: g.Boxes++; break;
                case ShapeType.Mesh: g.Meshes++; break;
                case ShapeType.Sphere: g.Spheres++; break;
                case ShapeType.Capsule: g.Capsules++; break;
            }
        }
        return g;
    }

    private static void ComputeBounds(ref Shape s, List<Tri> triangles)
    {
        switch (s.Type)
        {
            case ShapeType.Box:
            {
                Vector3 half = s.Size * 0.5f;
                Vector3 min = new(float.MaxValue);
                Vector3 max = new(float.MinValue);
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = s.Center + new Vector3(
                        (i & 1) == 0 ? -half.X : half.X,
                        (i & 2) == 0 ? -half.Y : half.Y,
                        (i & 4) == 0 ? -half.Z : half.Z);
                    Vector3 world = Vector3.Transform(corner, s.Matrix);
                    min = Vector3.Min(min, world);
                    max = Vector3.Max(max, world);
                }
                s.Min = min;
                s.Max = max;
                break;
            }
            case ShapeType.Sphere:
            {
                Vector3 center = Vector3.Transform(s.Center, s.Matrix);
                float radius = s.Radius * s.MaxScale;
                s.Min = center - new Vector3(radius);
                s.Max = center + new Vector3(radius);
                break;
            }
            case ShapeType.Capsule:
            {
                CapsuleAxis(in s, out Vector3 a, out Vector3 b, out float radius);
                s.Min = Vector3.Min(a, b) - new Vector3(radius);
                s.Max = Vector3.Max(a, b) + new Vector3(radius);
                break;
            }
            case ShapeType.Mesh:
            {
                if (s.TriCount == 0)
                {
                    s.Min = s.Max = Vector3.Transform(s.Center, s.Matrix);
                    break;
                }
                Vector3 min = new(float.MaxValue);
                Vector3 max = new(float.MinValue);
                for (int i = s.TriStart; i < s.TriStart + s.TriCount; i++)
                {
                    Tri t = triangles[i];
                    min = Vector3.Min(min, t.Min);
                    max = Vector3.Max(max, t.Max);
                }
                s.Min = min;
                s.Max = max;
                break;
            }
        }
    }

    public static void CapsuleAxis(in Shape s, out Vector3 a, out Vector3 b, out float radius)
    {
        float scale = s.MaxScale;
        radius = s.Radius * scale;
        Vector3 axis = s.Direction == 0 ? Vector3.UnitX : s.Direction == 2 ? Vector3.UnitZ : Vector3.UnitY;
        float half = MathF.Max(0f, s.Height * 0.5f - s.Radius) * scale;
        Vector3 center = Vector3.Transform(s.Center, s.Matrix);
        Vector3 worldAxis = Vector3.TransformNormal(axis, s.Matrix);
        float length = worldAxis.Length();
        if (length > 1e-8f) worldAxis /= length;
        a = center - worldAxis * half;
        b = center + worldAxis * half;
    }

    // Unity stores localToWorld row-major with column-vector semantics; the
    // System.Numerics type uses row-vector semantics, so transpose on load.
    private static Matrix4x4 FromUnity(float[] m)
    {
        return new Matrix4x4(
            m[0], m[4], m[8], m[12],
            m[1], m[5], m[9], m[13],
            m[2], m[6], m[10], m[14],
            m[3], m[7], m[11], m[15]);
    }

    private static float MaxScale(Matrix4x4 m)
    {
        float sx = new Vector3(m.M11, m.M12, m.M13).Length();
        float sy = new Vector3(m.M21, m.M22, m.M23).Length();
        float sz = new Vector3(m.M31, m.M32, m.M33).Length();
        return MathF.Max(sx, MathF.Max(sy, sz));
    }

    private static Vector3 ReadVec3(BinaryReader br)
    {
        return new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
    }
}

// Analytic ray and closest-point queries for the primitive shapes. Mesh
// triangles go through Bvh instead.
public static class Shapes
{
    public static bool Raycast(in Shape s, Vector3 origin, Vector3 direction, float maxDistance,
        out float distance, out Vector3 normal)
    {
        switch (s.Type)
        {
            case ShapeType.Box: return RayBox(in s, origin, direction, maxDistance, out distance, out normal);
            case ShapeType.Sphere: return RaySphere(in s, origin, direction, maxDistance, out distance, out normal);
            case ShapeType.Capsule: return RayCapsule(in s, origin, direction, maxDistance, out distance, out normal);
            default:
                distance = 0;
                normal = Vector3.Zero;
                return false;
        }
    }

    private static bool RayBox(in Shape s, Vector3 origin, Vector3 direction, float maxDistance,
        out float distance, out Vector3 normal)
    {
        distance = 0;
        normal = Vector3.Zero;
        Vector3 p = Vector3.Transform(origin, s.Inverse) - s.Center;
        Vector3 d = Vector3.TransformNormal(direction, s.Inverse);
        Vector3 h = Vector3.Abs(s.Size) * 0.5f;

        float tmin = 0f;
        float tmax = maxDistance;
        int entryAxis = -1;
        float entrySign = 1f;
        int exitAxis = -1;
        float exitSign = 1f;
        bool inside = true;

        for (int a = 0; a < 3; a++)
        {
            float pa = a == 0 ? p.X : a == 1 ? p.Y : p.Z;
            float da = a == 0 ? d.X : a == 1 ? d.Y : d.Z;
            float ha = a == 0 ? h.X : a == 1 ? h.Y : h.Z;
            if (pa < -ha || pa > ha) inside = false;
            if (MathF.Abs(da) < 1e-12f)
            {
                if (pa < -ha || pa > ha) return false;
                continue;
            }
            float inv = 1f / da;
            float t1 = (-ha - pa) * inv;
            float t2 = (ha - pa) * inv;
            float entrySignAxis = -1f;
            if (t1 > t2)
            {
                (t1, t2) = (t2, t1);
                entrySignAxis = 1f;
            }
            if (t1 > tmin)
            {
                tmin = t1;
                entryAxis = a;
                entrySign = entrySignAxis;
            }
            if (t2 < tmax)
            {
                tmax = t2;
                exitAxis = a;
                exitSign = -entrySignAxis;
            }
            if (tmin > tmax) return false;
        }

        // Unity does not report a collider when the ray starts inside it, so a
        // probe spawned inside a block must stay a miss like on the client.
        if (inside) return false;

        bool startedInside = entryAxis < 0;
        if (startedInside)
        {
            if (exitAxis < 0) return false;
            distance = tmax;
            normal = LocalNormal(exitAxis, exitSign, s);
            return true;
        }

        distance = tmin;
        normal = LocalNormal(entryAxis, entrySign, s);
        return true;
    }

    private static Vector3 LocalNormal(int axis, float sign, in Shape s)
    {
        Vector3 local = axis == 0 ? new Vector3(sign, 0, 0) : axis == 1 ? new Vector3(0, sign, 0) : new Vector3(0, 0, sign);
        Vector3 world = Vector3.TransformNormal(local, Matrix4x4.Transpose(s.Inverse));
        float length = world.Length();
        return length > 1e-8f ? world / length : Vector3.UnitY;
    }

    private static bool RaySphere(in Shape s, Vector3 origin, Vector3 direction, float maxDistance,
        out float distance, out Vector3 normal)
    {
        distance = 0;
        normal = Vector3.Zero;
        Vector3 p = Vector3.Transform(origin, s.Inverse) - s.Center;
        Vector3 d = Vector3.TransformNormal(direction, s.Inverse);
        float r = s.Radius;
        float a = Vector3.Dot(d, d);
        if (a < 1e-12f) return false;
        float b = Vector3.Dot(p, d);
        float c = Vector3.Dot(p, p) - r * r;
        // Unity never reports a collider the ray starts inside.
        if (c < 0f) return false;
        float disc = b * b - a * c;
        if (disc < 0f) return false;
        float sq = MathF.Sqrt(disc);
        float t = (-b - sq) / a;
        if (t < 0f) return false;
        if (t > maxDistance) return false;
        Vector3 hit = p + d * t;
        distance = t;
        Vector3 world = Vector3.TransformNormal(hit, Matrix4x4.Transpose(s.Inverse));
        float length = world.Length();
        normal = length > 1e-8f ? world / length : Vector3.UnitY;
        return true;
    }

    private static bool RayCapsule(in Shape s, Vector3 origin, Vector3 direction, float maxDistance,
        out float distance, out Vector3 normal)
    {
        distance = 0;
        normal = Vector3.Zero;
        Vector3 p = Vector3.Transform(origin, s.Inverse) - s.Center;
        Vector3 d = Vector3.TransformNormal(direction, s.Inverse);
        float a = Vector3.Dot(d, d);
        if (a < 1e-12f) return false;

        Vector3 axis = s.Direction == 0 ? Vector3.UnitX : s.Direction == 2 ? Vector3.UnitZ : Vector3.UnitY;
        float half = MathF.Max(0f, s.Height * 0.5f - s.Radius);
        float r = s.Radius;
        // Unity never reports a collider the ray starts inside.
        float startAxial = Math.Clamp(Vector3.Dot(p, axis), -half, half);
        if ((p - axis * startAxial).LengthSquared() < r * r) return false;
        float best = maxDistance;
        bool hit = false;
        Vector3 bestNormal = Vector3.Zero;

        Vector3 dPerp = d - axis * Vector3.Dot(d, axis);
        Vector3 pPerp = p - axis * Vector3.Dot(p, axis);
        float aPerp = Vector3.Dot(dPerp, dPerp);
        float tCylinder = -1f;
        if (aPerp > 1e-12f)
        {
            float b = Vector3.Dot(pPerp, dPerp);
            float c = Vector3.Dot(pPerp, pPerp) - r * r;
            float disc = b * b - aPerp * c;
            if (disc >= 0f)
            {
                float t = (-b - MathF.Sqrt(disc)) / aPerp;
                float axial = Vector3.Dot(p + d * t, axis);
                if (t >= 0f && t <= best && MathF.Abs(axial) <= half) tCylinder = t;
            }
        }

        for (int side = -1; side <= 1; side += 2)
        {
            Vector3 center = axis * (half * side);
            Vector3 oc = p - center;
            float b = Vector3.Dot(oc, d);
            float c = Vector3.Dot(oc, oc) - r * r;
            float disc = b * b - a * c;
            if (disc < 0f) continue;
            float t = (-b - MathF.Sqrt(disc)) / a;
            if (t < 0f || t > best) continue;
            best = t;
            hit = true;
            bestNormal = oc + d * t;
        }

        if (tCylinder >= 0f && tCylinder <= best)
        {
            best = tCylinder;
            hit = true;
            bestNormal = pPerp + dPerp * tCylinder;
        }

        if (!hit) return false;
        distance = best;
        Vector3 world = Vector3.TransformNormal(bestNormal, Matrix4x4.Transpose(s.Inverse));
        float length = world.Length();
        normal = length > 1e-8f ? world / length : Vector3.UnitY;
        return true;
    }

    // Closest point on the shape surface (or inside) plus an outward normal.
    // Used by capsule-vs-world resolution.
    public static bool Closest(in Shape s, Vector3 point, out Vector3 closest, out Vector3 normal)
    {
        switch (s.Type)
        {
            case ShapeType.Box: return ClosestBox(in s, point, out closest, out normal);
            case ShapeType.Sphere: return ClosestSphere(in s, point, out closest, out normal);
            case ShapeType.Capsule: return ClosestCapsule(in s, point, out closest, out normal);
            default:
                closest = point;
                normal = Vector3.UnitY;
                return false;
        }
    }

    private static bool ClosestBox(in Shape s, Vector3 point, out Vector3 closest, out Vector3 normal)
    {
        Vector3 p = Vector3.Transform(point, s.Inverse) - s.Center;
        Vector3 h = Vector3.Abs(s.Size) * 0.5f;
        Vector3 c = new(
            Math.Clamp(p.X, -h.X, h.X),
            Math.Clamp(p.Y, -h.Y, h.Y),
            Math.Clamp(p.Z, -h.Z, h.Z));

        Vector3 localNormal;
        if (c == p)
        {
            float dx = h.X - MathF.Abs(p.X);
            float dy = h.Y - MathF.Abs(p.Y);
            float dz = h.Z - MathF.Abs(p.Z);
            if (dx <= dy && dx <= dz)
            {
                c = new Vector3(MathF.Sign(p.X) * h.X, p.Y, p.Z);
                localNormal = new Vector3(MathF.Sign(p.X), 0, 0);
            }
            else if (dy <= dz)
            {
                c = new Vector3(p.X, MathF.Sign(p.Y) * h.Y, p.Z);
                localNormal = new Vector3(0, MathF.Sign(p.Y), 0);
            }
            else
            {
                c = new Vector3(p.X, p.Y, MathF.Sign(p.Z) * h.Z);
                localNormal = new Vector3(0, 0, MathF.Sign(p.Z));
            }
        }
        else
        {
            localNormal = p - c;
        }

        closest = Vector3.Transform(c + s.Center, s.Matrix);
        Vector3 world = Vector3.TransformNormal(localNormal, Matrix4x4.Transpose(s.Inverse));
        float length = world.Length();
        normal = length > 1e-8f ? world / length : Vector3.UnitY;
        return true;
    }

    private static bool ClosestSphere(in Shape s, Vector3 point, out Vector3 closest, out Vector3 normal)
    {
        Vector3 center = Vector3.Transform(s.Center, s.Matrix);
        float radius = s.Radius * s.MaxScale;
        Vector3 delta = point - center;
        float length = delta.Length();
        normal = length > 1e-6f ? delta / length : Vector3.UnitY;
        closest = center + normal * radius;
        return true;
    }

    private static bool ClosestCapsule(in Shape s, Vector3 point, out Vector3 closest, out Vector3 normal)
    {
        MapGeometry.CapsuleAxis(in s, out Vector3 a, out Vector3 b, out float radius);
        Vector3 ab = b - a;
        float lengthSquared = ab.LengthSquared();
        float t = lengthSquared > 1e-12f ? Math.Clamp(Vector3.Dot(point - a, ab) / lengthSquared, 0f, 1f) : 0f;
        Vector3 axisPoint = a + ab * t;
        Vector3 delta = point - axisPoint;
        float length = delta.Length();
        normal = length > 1e-6f ? delta / length : Vector3.UnitY;
        closest = axisPoint + normal * radius;
        return true;
    }
}
