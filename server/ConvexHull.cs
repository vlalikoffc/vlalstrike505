using System.Numerics;

namespace VlalStrike.Server;

/// <summary>
/// Convex hull of a vertex cloud, used for MeshCollider.convex shapes.
///
/// PhysX does not raycast the raw triangles of a convex mesh collider: it cooks
/// the hull of the vertices and hits that. Testing the raw triangles directly
/// reports hits a few millimetres too late on the footballs, because the hull
/// sits outside the triangle soup. Building the hull here keeps the dump
/// unchanged and puts the server on the same surface as PhysX.
///
/// Incremental hull, point by point: start from a tetrahedron, then for every
/// remaining point drop the faces it sees and stitch the horizon to it.
/// </summary>
internal static class ConvexHull
{
    private const int MaxInput = 4096;

    public static bool TryBuild(List<Vector3> input, out List<Tri> hull)
    {
        hull = new List<Tri>();
        if (input.Count < 4 || input.Count > MaxInput) return false;

        // Deduplicate: the incremental hull breaks on repeated points.
        List<Vector3> p = new(input.Count);
        HashSet<(float, float, float)> seen = new();
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        foreach (Vector3 v in input)
        {
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) return false;
            if (!seen.Add((v.X, v.Y, v.Z))) continue;
            p.Add(v);
            min = Vector3.Min(min, v);
            max = Vector3.Max(max, v);
        }
        if (p.Count < 4) return false;

        float diag = (max - min).Length();
        if (diag <= 1e-6f) return false;
        double eps = 1e-7 * diag;

        // Seed tetrahedron: extreme point, farthest point, farthest from that
        // line, farthest from that plane. Bails out on flat clouds.
        int i0 = 0;
        for (int i = 1; i < p.Count; i++) if (p[i].X < p[i0].X) i0 = i;

        int i1 = -1;
        double best = eps * eps;
        for (int i = 0; i < p.Count; i++)
        {
            double d = Dist2(p[i], p[i0]);
            if (d > best) { best = d; i1 = i; }
        }
        if (i1 < 0) return false;

        int i2 = -1;
        best = eps * eps;
        Vector3 e01 = p[i1] - p[i0];
        for (int i = 0; i < p.Count; i++)
        {
            double d = Cross(e01, p[i] - p[i0]).LengthSquared() / Math.Max(e01.LengthSquared(), 1e-12f);
            if (d > best) { best = d; i2 = i; }
        }
        if (i2 < 0) return false;

        Vector3 seedNormal = Vector3.Cross(e01, p[i2] - p[i0]);
        double area = seedNormal.Length();
        if (area <= eps) return false;
        seedNormal /= (float)area;

        int i3 = -1;
        best = eps;
        for (int i = 0; i < p.Count; i++)
        {
            double d = Math.Abs(Dot(seedNormal, p[i] - p[i0]));
            if (d > best) { best = d; i3 = i; }
        }
        if (i3 < 0) return false;

        Vector3 inside = (p[i0] + p[i1] + p[i2] + p[i3]) * 0.25f;

        List<Face> faces = new(64);
        AddFace(faces, p, i0, i1, i2, inside, eps);
        AddFace(faces, p, i0, i3, i1, inside, eps);
        AddFace(faces, p, i1, i3, i2, inside, eps);
        AddFace(faces, p, i2, i3, i0, inside, eps);
        if (faces.Count != 4) return false;

        bool[] used = new bool[p.Count];
        used[i0] = used[i1] = used[i2] = used[i3] = true;

        List<int[]> horizon = new(32);
        List<Face> visible = new(16);
        List<Face> next = new(64);

        for (int vi = 0; vi < p.Count; vi++)
        {
            if (used[vi]) continue;
            Vector3 v = p[vi];

            visible.Clear();
            for (int f = 0; f < faces.Count; f++)
            {
                Face face = faces[f];
                if (Dot(face.Normal, v - p[face.A]) > eps) visible.Add(face);
            }
            if (visible.Count == 0) continue; // already inside the hull

            // Horizon: edges seen from exactly one of the visible faces.
            horizon.Clear();
            for (int f = 0; f < visible.Count; f++)
            {
                Face face = visible[f];
                AddEdge(horizon, face.A, face.B);
                AddEdge(horizon, face.B, face.C);
                AddEdge(horizon, face.C, face.A);
            }

            next.Clear();
            for (int f = 0; f < faces.Count; f++)
            {
                bool drop = false;
                for (int k = 0; k < visible.Count; k++)
                {
                    if (faces[f].A == visible[k].A && faces[f].B == visible[k].B && faces[f].C == visible[k].C)
                    {
                        drop = true;
                        break;
                    }
                }
                if (!drop) next.Add(faces[f]);
            }

            for (int h = 0; h < horizon.Count; h++)
                AddFace(next, p, horizon[h][0], horizon[h][1], vi, inside, eps);

            faces.Clear();
            faces.AddRange(next);
        }

        if (faces.Count < 4) return false;

        // Safety net: a dropped vertex would silently shrink the collider, which
        // shows up as a rare phantom pass-through rather than a loud failure.
        double slack = 1e-5 * diag;
        foreach (Vector3 v in p)
        {
            foreach (Face face in faces)
            {
                if (Dot(face.Normal, v - p[face.A]) > slack)
                {
                    hull.Clear();
                    return false;
                }
            }
        }

        foreach (Face face in faces)
            hull.Add(MapData.MakeTri(p[face.A], p[face.B], p[face.C]));
        return hull.Count >= 4;
    }

    private struct Face
    {
        public int A, B, C;
        public Vector3 Normal;
    }

    private static void AddFace(List<Face> faces, List<Vector3> p, int a, int b, int c, Vector3 inside, double eps)
    {
        if (a == b || b == c || a == c) return;
        Vector3 normal = Vector3.Cross(p[b] - p[a], p[c] - p[a]);
        float length = normal.Length();
        if (length <= (float)eps) return;
        normal /= length;
        // Every face points away from the tetrahedron's interior, which is
        // always inside the final hull.
        if (Dot(normal, p[a] - inside) < 0f)
        {
            (b, c) = (c, b);
            normal = -normal;
        }
        faces.Add(new Face { A = a, B = b, C = c, Normal = normal });
    }

    private static void AddEdge(List<int[]> horizon, int a, int b)
    {
        for (int i = 0; i < horizon.Count; i++)
        {
            if (horizon[i][0] == b && horizon[i][1] == a)
            {
                horizon.RemoveAt(i);
                return;
            }
            if (horizon[i][0] == a && horizon[i][1] == b) return;
        }
        horizon.Add(new[] { a, b });
    }

    private static double Dist2(Vector3 a, Vector3 b)
    {
        double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y, dz = (double)a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    private static double Dot(Vector3 a, Vector3 b)
    {
        return (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;
    }

    private static Vector3 Cross(Vector3 a, Vector3 b)
    {
        return Vector3.Cross(a, b);
    }
}
