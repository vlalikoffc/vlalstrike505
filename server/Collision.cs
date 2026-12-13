using System.Numerics;

namespace VlalStrike.Server;

public static class Collision
{
    // Hitscan body: kept at the values the client draws for remote players so
    // damage zones and lag compensation do not change with the movement fix.
    public const float Radius = 0.35f;
    public const float Height = 1.8f;
    public const float EyeHeight = 1.62f;
    public const float MaxStep = 0.25f;

    // Movement capsule: shared/MoveSim.cs CreateDefault (vp_FPController 0.375,
    // Player.prefab 1.49). Spawn checks, navmesh probes and depenetration must
    // use the same capsule the motor moves, otherwise a spot that is free for
    // 0.35/1.8 is embedded for the real body.
    public const float CapsuleRadius = 0.375f;
    public const float CapsuleHeight = 1.49f;
    /// <summary>Player.prefab m_SlopeLimit: walkable up to 45 degrees.</summary>
    public const float SlopeLimit = 45f;

    public static void Move(MapData map, ref Vector3 position, ref Vector3 velocity, float dt, List<int> cache, out bool grounded)
    {
        Vector3 delta = velocity * dt;
        float length = delta.Length();
        int steps = Math.Max(1, (int)MathF.Ceiling(length / MaxStep));
        Vector3 step = delta / steps;
        for (int i = 0; i < steps; i++)
        {
            position += step;
            Resolve(map, ref position, ref velocity, cache);
        }
        grounded = CheckGround(map, position);
        if (grounded && velocity.Y < 0f) velocity.Y = 0f;
    }

    /// <summary>
    /// Sweeps the capsule out of geometry: gathers every penetration, resolves
    /// the deepest one, projects the cancelled part of the motion onto the
    /// contact plane and repeats. A contact with a walkable normal (angle from
    /// up &lt;= <see cref="SlopeLimit"/>) is a support, not a wall: it lifts the
    /// capsule vertically and never pushes it back along the slope, which was
    /// the backwards roll on every ramp. The total correction per call is
    /// capped so one bad frame cannot teleport the body.
    /// </summary>
    public static void Resolve(MapData map, ref Vector3 position, ref Vector3 velocity, List<int> cache,
        float radius = CapsuleRadius, float height = CapsuleHeight,
        float maxPush = 0.6f, float slopeLimit = SlopeLimit)
    {
        if (!IsFinite(position)) return;

        Vector3 start = position;
        float cosLimit = MathF.Cos(slopeLimit * MathF.PI / 180f);
        float maxPushSquared = maxPush * maxPush;

        for (int pass = 0; pass < 4; pass++)
        {
            Vector3 low = position + new Vector3(0f, radius, 0f);
            Vector3 high = position + new Vector3(0f, height - radius, 0f);
            Vector3 min = Vector3.Min(low, high) - new Vector3(radius + 0.05f);
            Vector3 max = Vector3.Max(low, high) + new Vector3(radius + 0.05f);

            // Re-queried every pass: the previous push moved the capsule, so an
            // AABB from before that push would miss or duplicate primitives.
            map.Bvh.Query(min, max, cache);

            Vector3 bestNormal = Vector3.Zero;
            float bestDepth = 1e-5f;

            for (int s = 0; s < 3; s++)
            {
                Vector3 center = SphereCenter(position, radius, height, s);
                for (int i = 0; i < cache.Count; i++)
                {
                    ref Tri tri = ref map.Solid[cache[i]];
                    Vector3 closest = ClosestPointOnTriangle(center, tri);
                    Vector3 delta = center - closest;
                    float dist2 = delta.LengthSquared();
                    if (!float.IsFinite(dist2)) continue;
                    if (dist2 >= radius * radius) continue;

                    float dist = MathF.Sqrt(dist2);
                    float depth = radius - dist;
                    if (depth <= bestDepth) continue;
                    bestDepth = depth;
                    bestNormal = dist > 1e-5f ? delta / dist : tri.Normal;
                }
            }

            // Primitive colliders are analytic in PhysX, so they are resolved
            // analytically here too instead of as tessellated triangles.
            for (int i = 0; i < map.Shapes.Length; i++)
            {
                ref readonly Shape shape = ref map.Shapes[i];
                if (shape.Max.X < min.X || shape.Min.X > max.X) continue;
                if (shape.Max.Y < min.Y || shape.Min.Y > max.Y) continue;
                if (shape.Max.Z < min.Z || shape.Min.Z > max.Z) continue;
                for (int s = 0; s < 3; s++)
                {
                    Vector3 center = SphereCenter(position, radius, height, s);
                    if (!Shapes.Closest(shape, center, out Vector3 closest, out Vector3 fallback)) continue;
                    Vector3 delta = center - closest;
                    float dist2 = delta.LengthSquared();
                    if (!float.IsFinite(dist2)) continue;
                    if (dist2 >= radius * radius) continue;

                    float dist = MathF.Sqrt(dist2);
                    float depth = radius - dist;
                    if (depth <= bestDepth) continue;
                    bestDepth = depth;
                    bestNormal = dist > 1e-5f ? delta / dist : fallback;
                }
            }

            if (bestDepth <= 1e-5f) break;

            if (bestNormal.Y >= cosLimit)
            {
                // Support: lift straight up. The horizontal part of the motion
                // is the player's walk and stays untouched.
                position.Y += bestDepth / MathF.Max(bestNormal.Y, 0.2f);
                if (velocity.Y < 0f) velocity.Y = 0f;
            }
            else
            {
                position += bestNormal * bestDepth;
                float vn = Vector3.Dot(velocity, bestNormal);
                if (vn < 0f) velocity -= bestNormal * vn;
            }

            Vector3 pushed = position - start;
            float pushedLength = pushed.Length();
            if (pushedLength > maxPush)
            {
                position = start + pushed * (maxPush / pushedLength);
                break;
            }
        }
    }

    public static bool TryFit(MapData map, ref Vector3 position, List<int> cache, float maxPush,
        float radius = CapsuleRadius, float height = CapsuleHeight)
    {
        Vector3 original = position;
        Vector3 velocity = Vector3.Zero;
        Resolve(map, ref position, ref velocity, cache, radius, height);
        return (position - original).Length() <= maxPush;
    }

    /// <summary>True when a capsule with the given radius fits at the position.</summary>
    public static bool PointFree(MapData map, Vector3 position, float radius, List<int> cache,
        float height = CapsuleHeight)
    {
        Vector3 low = position + new Vector3(0, radius, 0);
        Vector3 high = position + new Vector3(0, height - radius, 0);
        Vector3 min = Vector3.Min(low, high) - new Vector3(radius + 0.04f);
        Vector3 max = Vector3.Max(low, high) + new Vector3(radius + 0.04f);
        map.Bvh.Query(min, max, cache);

        for (int s = 0; s < 3; s++)
        {
            Vector3 center = position + new Vector3(0, radius + (height - radius * 2f) * (s / 2f), 0);
            for (int i = 0; i < cache.Count; i++)
            {
                ref Tri tri = ref map.Solid[cache[i]];
                Vector3 closest = ClosestPointOnTriangle(center, tri);
                if ((center - closest).LengthSquared() < radius * radius) return false;
            }
            for (int i = 0; i < map.Shapes.Length; i++)
            {
                ref readonly Shape shape = ref map.Shapes[i];
                if (shape.Max.X < min.X || shape.Min.X > max.X) continue;
                if (shape.Max.Y < min.Y || shape.Min.Y > max.Y) continue;
                if (shape.Max.Z < min.Z || shape.Min.Z > max.Z) continue;
                if (!Shapes.Closest(shape, center, out Vector3 shapeClosest, out _)) continue;
                if ((center - shapeClosest).LengthSquared() < radius * radius) return false;
            }
        }
        return true;
    }

    private static Vector3 SphereCenter(Vector3 feet, float radius, float height, int index)
    {
        return feet + new Vector3(0f, radius + (height - radius * 2f) * (index / 2f), 0f);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);


    public static bool CheckGround(MapData map, Vector3 position)
    {
        Vector3 origin = position + new Vector3(0, 0.08f, 0);
        return map.Bvh.Raycast(origin, -Vector3.UnitY, 0.22f, out _, out _);
    }

    public static bool RayPlayers(Vector3 origin, Vector3 direction, float maxDistance,
        IEnumerable<(int Id, Vector3 Feet, float Radius, float Height)> players,
        out int hitId, out float hitDistance, out Vector3 hitPoint)
    {
        hitId = -1;
        hitDistance = maxDistance;
        hitPoint = origin + direction * maxDistance;

        foreach ((int id, Vector3 feet, float radius, float height) in players)
        {
            for (int s = 0; s < 6; s++)
            {
                Vector3 center = feet + new Vector3(0, radius + (height - radius * 2f) * (s / 5f), 0);
                if (!RaySphere(origin, direction, center, radius, out float t)) continue;
                if (t >= hitDistance) continue;
                hitDistance = t;
                hitId = id;
                hitPoint = origin + direction * t;
            }
        }
        return hitId >= 0;
    }

    public static bool RaySphere(Vector3 origin, Vector3 direction, Vector3 center, float radius, out float t)
    {
        t = 0;
        Vector3 oc = origin - center;
        float b = Vector3.Dot(oc, direction);
        float c = Vector3.Dot(oc, oc) - radius * radius;
        float disc = b * b - c;
        if (disc < 0f) return false;
        float sq = MathF.Sqrt(disc);
        float t0 = -b - sq;
        if (t0 < 0f) t0 = -b + sq;
        if (t0 < 0f) return false;
        t = t0;
        return true;
    }

    public static Vector3 ClosestPointOnTriangle(Vector3 p, in Tri tri)
    {
        Vector3 a = tri.A, b = tri.B, c = tri.C;
        Vector3 ab = b - a;
        Vector3 ac = c - a;
        Vector3 ap = p - a;

        float d1 = Vector3.Dot(ab, ap);
        float d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return a;

        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp);
        float d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return b;

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float denom = d1 - d3;
            float v = MathF.Abs(denom) > 1e-8f ? d1 / denom : 0f;
            return a + ab * v;
        }

        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp);
        float d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return c;

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float denom = d2 - d6;
            float w = MathF.Abs(denom) > 1e-8f ? d2 / denom : 0f;
            return a + ac * w;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float denom = (d4 - d3) + (d5 - d6);
            float w = MathF.Abs(denom) > 1e-8f ? (d4 - d3) / denom : 0f;
            return b + (c - b) * w;
        }

        float denomAll = va + vb + vc;
        if (MathF.Abs(denomAll) < 1e-8f) return a;
        float inv = 1f / denomAll;
        float vv = vb * inv;
        float ww = vc * inv;
        Vector3 result = a + ab * vv + ac * ww;
        if (!float.IsFinite(result.X) || !float.IsFinite(result.Y) || !float.IsFinite(result.Z))
            return a;
        return result;
    }

    public static Vector3 DirectionFromAngles(float yawDegrees, float pitchDegrees)
    {
        float yaw = yawDegrees * MathF.PI / 180f;
        float pitch = pitchDegrees * MathF.PI / 180f;
        float cp = MathF.Cos(pitch);
        return new Vector3(MathF.Sin(yaw) * cp, -MathF.Sin(pitch), MathF.Cos(yaw) * cp);
    }
}
