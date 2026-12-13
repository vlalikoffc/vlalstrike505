using System.Numerics;

namespace VlalStrike.Server;

public sealed class Bvh
{
    private struct Node
    {
        public Vector3 Min;
        public Vector3 Max;
        public int Left;
        public int Right;
        public int Start;
        public int Count;
    }

    private readonly Tri[] _tris;
    private readonly int[] _order;
    private readonly Shape[] _shapes;
    private readonly bool[] _twoSided;
    private Node[] _nodes = new Node[64];
    private int _nodeCount;

    /// <summary>
    /// PhysX ignores the back side of mesh colliders by default
    /// (Physics.queriesHitBackfaces == false). The exporter records the setting,
    /// and rays must honour it to match the client. Contact resolution stays
    /// two-sided on purpose: a player must never fall through a floor because a
    /// triangle was modelled upside down.
    /// </summary>
    public bool CullBackfaces;

    public Bvh(Tri[] tris) : this(tris, Array.Empty<Shape>(), Array.Empty<bool>())
    {
    }

    public Bvh(Tri[] tris, Shape[] shapes) : this(tris, shapes, Array.Empty<bool>())
    {
    }

    /// <param name="twoSided">
    /// Per triangle: true means the surface is a solid volume whose outer side
    /// can face either way (cooked convex hulls), so the back-face cull is
    /// skipped for it. Empty means no triangle is two-sided.
    /// </param>
    public Bvh(Tri[] tris, Shape[] shapes, bool[] twoSided)
    {
        _tris = tris;
        _shapes = shapes ?? Array.Empty<Shape>();
        _twoSided = twoSided ?? Array.Empty<bool>();
        _order = new int[tris.Length];
        for (int i = 0; i < _order.Length; i++) _order[i] = i;

        if (tris.Length == 0)
        {
            _nodes[0] = new Node { Min = Vector3.Zero, Max = Vector3.Zero, Left = -1, Right = -1, Start = 0, Count = 0 };
            _nodeCount = 1;
            return;
        }

        BuildNode(0, tris.Length, 0);
    }

    private int BuildNode(int start, int count, int depth)
    {
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        Vector3 cmin = new(float.MaxValue);
        Vector3 cmax = new(float.MinValue);
        for (int i = start; i < start + count; i++)
        {
            ref Tri t = ref _tris[_order[i]];
            min = Vector3.Min(min, t.Min);
            max = Vector3.Max(max, t.Max);
            Vector3 c = (t.Min + t.Max) * 0.5f;
            cmin = Vector3.Min(cmin, c);
            cmax = Vector3.Max(cmax, c);
        }

        int nodeIndex = _nodeCount++;
        if (nodeIndex >= _nodes.Length) Array.Resize(ref _nodes, _nodes.Length * 2);

        bool leaf = count <= 8 || depth >= 26;
        if (leaf)
        {
            _nodes[nodeIndex] = new Node { Min = min, Max = max, Left = -1, Right = -1, Start = start, Count = count };
            return nodeIndex;
        }

        Vector3 extent = cmax - cmin;
        int axis = extent.X > extent.Y ? (extent.X > extent.Z ? 0 : 2) : (extent.Y > extent.Z ? 1 : 2);
        Array.Sort(_order, start, count, Comparer<int>.Create((a, b) =>
        {
            Vector3 ca = (_tris[a].Min + _tris[a].Max) * 0.5f;
            Vector3 cb = (_tris[b].Min + _tris[b].Max) * 0.5f;
            float va = axis == 0 ? ca.X : (axis == 1 ? ca.Y : ca.Z);
            float vb = axis == 0 ? cb.X : (axis == 1 ? cb.Y : cb.Z);
            return va.CompareTo(vb);
        }));

        int mid = count / 2;
        int left = BuildNode(start, mid, depth + 1);
        int right = BuildNode(start + mid, count - mid, depth + 1);
        _nodes[nodeIndex] = new Node { Min = min, Max = max, Left = left, Right = right, Start = 0, Count = 0 };
        return nodeIndex;
    }

    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance, out Vector3 normal)
        => Raycast(origin, direction, maxDistance, out distance, out normal, false);

    /// <summary>
    /// Ground probes are the one place where the back-face cull must not apply:
    /// a floor mesh wound upside down is still solid for the capsule (contacts
    /// are two-sided), so a centre ray that misses it would report "no ground"
    /// while the body is standing on it. Game rays keep the PhysX behaviour
    /// above and the Unity ray parity test depends on that.
    /// </summary>
    public bool RaycastGround(Vector3 origin, Vector3 direction, float maxDistance, out float distance, out Vector3 normal)
        => Raycast(origin, direction, maxDistance, out distance, out normal, true);

    private bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance, out Vector3 normal,
        bool ignoreBackfaces)
    {
        distance = maxDistance;
        normal = Vector3.Zero;
        if (_tris.Length == 0 && _shapes.Length == 0) return false;

        Vector3 inv = new(
            direction.X != 0 ? 1f / direction.X : float.PositiveInfinity,
            direction.Y != 0 ? 1f / direction.Y : float.PositiveInfinity,
            direction.Z != 0 ? 1f / direction.Z : float.PositiveInfinity);

        bool hit = false;
        Span<int> stack = stackalloc int[128];
        int sp = 0;
        if (_tris.Length > 0) stack[sp++] = 0;

        while (sp > 0)
        {
            int ni = stack[--sp];
            ref Node node = ref _nodes[ni];
            if (!HitBox(node.Min, node.Max, origin, inv, distance)) continue;

            if (node.Count > 0)
            {
                for (int i = node.Start; i < node.Start + node.Count; i++)
                {
                    ref Tri t = ref _tris[_order[i]];
                    if (!ignoreBackfaces && CullBackfaces && !TwoSided(_order[i]) &&
                        Vector3.Dot(t.Normal, direction) >= 0f) continue;
                    if (!HitTriangle(origin, direction, t, out float td, out Vector3 n)) continue;
                    if (td >= distance) continue;
                    distance = td;
                    normal = n;
                    hit = true;
                }
            }
            else
            {
                if (sp + 2 >= stack.Length) continue;
                stack[sp++] = node.Left;
                stack[sp++] = node.Right;
            }
        }

        // Primitive colliders (boxes and, on future maps, spheres/capsules).
        for (int i = 0; i < _shapes.Length; i++)
        {
            ref readonly Shape shape = ref _shapes[i];
            if (!HitBox(shape.Min, shape.Max, origin, inv, distance)) continue;
            if (!Shapes.Raycast(shape, origin, direction, distance, out float t, out Vector3 n)) continue;
            if (t >= distance) continue;
            distance = t;
            normal = n;
            hit = true;
        }

        return hit;
    }

    public void Query(Vector3 min, Vector3 max, List<int> results)
    {
        results.Clear();
        if (_tris.Length == 0) return;

        Span<int> stack = stackalloc int[128];
        int sp = 0;
        stack[sp++] = 0;
        while (sp > 0)
        {
            int ni = stack[--sp];
            ref Node node = ref _nodes[ni];
            if (!Overlaps(node.Min, node.Max, min, max)) continue;

            if (node.Count > 0)
            {
                for (int i = node.Start; i < node.Start + node.Count; i++)
                    results.Add(_order[i]);
            }
            else
            {
                if (sp + 2 >= stack.Length) continue;
                stack[sp++] = node.Left;
                stack[sp++] = node.Right;
            }
        }
    }

    private static bool HitBox(Vector3 min, Vector3 max, Vector3 origin, Vector3 inv, float maxT)
    {
        float t1 = (min.X - origin.X) * inv.X;
        float t2 = (max.X - origin.X) * inv.X;
        float tmin = MathF.Min(t1, t2);
        float tmax = MathF.Max(t1, t2);

        t1 = (min.Y - origin.Y) * inv.Y;
        t2 = (max.Y - origin.Y) * inv.Y;
        tmin = MathF.Max(tmin, MathF.Min(t1, t2));
        tmax = MathF.Min(tmax, MathF.Max(t1, t2));

        t1 = (min.Z - origin.Z) * inv.Z;
        t2 = (max.Z - origin.Z) * inv.Z;
        tmin = MathF.Max(tmin, MathF.Min(t1, t2));
        tmax = MathF.Min(tmax, MathF.Max(t1, t2));

        return tmax >= MathF.Max(tmin, 0f) && tmin < maxT;
    }

    private static bool Overlaps(Vector3 amin, Vector3 amax, Vector3 bmin, Vector3 bmax)
    {
        return amin.X <= bmax.X && amax.X >= bmin.X &&
               amin.Y <= bmax.Y && amax.Y >= bmin.Y &&
               amin.Z <= bmax.Z && amax.Z >= bmin.Z;
    }

    private bool TwoSided(int index) => (uint)index < (uint)_twoSided.Length && _twoSided[index];

    private static bool HitTriangle(Vector3 origin, Vector3 dir, in Tri t, out float distance, out Vector3 normal)
    {
        // Double precision on purpose: map triangles span hundreds of metres and
        // near-tangential probes are common. In float32 the cancellation in
        // (origin - A) moved grazing hits by metres, which then looked like a
        // geometry difference. PhysX rounds at the last bit; we must not add our
        // own error on top of it.
        distance = 0;
        normal = t.Normal;

        double ax = t.A.X, ay = t.A.Y, az = t.A.Z;
        double e1x = (double)t.B.X - ax;
        double e1y = (double)t.B.Y - ay;
        double e1z = (double)t.B.Z - az;
        double e2x = (double)t.C.X - ax;
        double e2y = (double)t.C.Y - ay;
        double e2z = (double)t.C.Z - az;
        double dx = dir.X, dy = dir.Y, dz = dir.Z;

        double px = dy * e2z - dz * e2y;
        double py = dz * e2x - dx * e2z;
        double pz = dx * e2y - dy * e2x;
        double det = e1x * px + e1y * py + e1z * pz;
        if (Math.Abs(det) < 1e-12) return false;
        double inv = 1.0 / det;

        double sx = (double)origin.X - ax;
        double sy = (double)origin.Y - ay;
        double sz = (double)origin.Z - az;
        double u = (sx * px + sy * py + sz * pz) * inv;
        if (u < 0.0 || u > 1.0) return false;

        double qx = sy * e1z - sz * e1y;
        double qy = sz * e1x - sx * e1z;
        double qz = sx * e1y - sy * e1x;
        double v = (dx * qx + dy * qy + dz * qz) * inv;
        if (v < 0.0 || u + v > 1.0) return false;

        double tt = (e2x * qx + e2y * qy + e2z * qz) * inv;
        if (tt < 0.0) return false;

        distance = (float)tt;
        if (Vector3.Dot(normal, dir) > 0f) normal = -normal;
        return true;
    }
}
