using System.Numerics;
using VlalStrike.Shared;

namespace VlalStrike.Server;

/// <summary>
/// Collision world the shared motor (shared/MoveSim.cs) runs against.
/// The geometry comes from the Unity export (server/maps-geom), so the server
/// moves through the same triangles and shapes the client's CharacterController
/// does. This class only answers "where does the capsule end up" and "is there
/// ground under it"; the client-side counterpart does the same with the real
/// CharacterController.
///
/// Unity's controller sweeps the capsule and respects a step offset and a skin
/// width; this implementation sub-steps, pushes the capsule out of geometry,
/// retries a blocked walk from step height and keeps the capsule one skin width
/// above the floor. That last part matters: Physics moves the client to
/// ground + 0.08, so a server that rested the capsule on the floor would be
/// corrected up 8 cm every snapshot — the constant jitter we are removing here.
/// </summary>
public sealed class ServerCollisionWorld : ICollisionWorld
{
    /// <summary>Largest distance covered by a single sub-step, meters.</summary>
    private const float SubStep = 0.04f;

    /// <summary>Client controller values (Player.prefab) for step and skin.</summary>
    private static readonly MoveConfig Defaults = MoveConfig.CreateDefault();

    private readonly MapData _map;

    /// <summary>Skin snaps performed by the last <see cref="Move"/> call(s):
    /// read by Room after a motor step so "the floor lifted me" is a number.</summary>
    public int StepSnapUps { get; private set; }
    public float StepSnapMax { get; private set; }

    public void ResetStepCounters()
    {
        StepSnapUps = 0;
        StepSnapMax = 0f;
    }

    private void RecordSnap(float lift)
    {
        if (lift <= 1e-5f) return;
        StepSnapUps++;
        if (lift > StepSnapMax) StepSnapMax = lift;
    }

    public ServerCollisionWorld(MapData map)
    {
        _map = map;
    }

    public MoveResult Move(Vector3 feet, Vector3 delta, float radius, float height, bool grounded)
    {
        if (!IsFinite(feet) || !IsFinite(delta))
            return new MoveResult(feet, grounded);

        Vector3 start = feet;
        Vector3 position = feet;
        Vector3 zero = Vector3.Zero;
        float distance = delta.Length();

        if (distance > 1e-7f)
        {
            int steps = Math.Clamp((int)MathF.Ceiling(distance / SubStep), 1, 16);
            Vector3 step = delta / steps;
            for (int i = 0; i < steps; i++)
            {
                position += step;
                Collision.Resolve(_map, ref position, ref zero, Cache, radius, height);
            }

            // Step offset: a walk blocked by a low ledge is retried from step
            // height and dropped back onto its top, like CharacterController.
            float wanted = Horizontal(delta);
            float got = Horizontal(position - start);
            if (grounded && wanted > 1e-4f && got < wanted * 0.5f)
            {
                // Lift by CharacterController.stepOffset alone (0.3,
                // Player.prefab:104). The skin width is a contact offset, not
                // part of the step: adding it (0.38 total) let the capsule take
                // a 0.42 m ledge and walk up a 60 degree face.
                float lift = Defaults.StepOffset;
                Vector3 lifted = start + new Vector3(0f, lift, 0f);
                Vector3 candidate = lifted;
                // Retry the walk horizontally: replaying the anti-bump part of
                // the delta would drag the capsule back down into the ledge.
                Vector3 horizontalStep = new(step.X, 0f, step.Z);
                for (int i = 0; i < steps; i++)
                {
                    candidate += horizontalStep;
                    Collision.Resolve(_map, ref candidate, ref zero, Cache, radius, height);
                }
                float stepped = Horizontal(candidate - lifted);
                if (stepped > got + 1e-4f &&
                    DropToGround(candidate, radius, height, horizontalStep, out Vector3 dropped) &&
                    Horizontal(dropped - start) > got + 1e-4f)
                {
                    position = dropped;
                }
            }
        }

        // Keep the capsule a skin width above the floor while standing or
        // falling, exactly like the controller's contact offset does.
        if ((grounded || delta.Y <= 0f) &&
            GroundRay(position, radius, 0.25f, out float groundY, out _))
        {
            float target = groundY + MoveConfig.SkinWidth;
            if (position.Y < target)
            {
                RecordSnap(target - position.Y);
                position.Y = target;
            }
            else if (position.Y > target + Defaults.StepOffset) position.Y = target;
        }

        return new MoveResult(position, grounded);
    }

    public bool CheckGround(Vector3 feet, float radius, float tolerance, out GroundInfo ground)
    {
        ground = default;
        if (!GroundRay(feet, radius, tolerance, out _, out Vector3 normal)) return false;
        float angle = MathF.Acos(Math.Clamp(normal.Y, -1f, 1f)) * 180f / MathF.PI;
        ground = new GroundInfo(normal, angle);
        return true;
    }

    /// <summary>
    /// Casts a short ray down from the capsule bottom (+2 cm so a flush floor
    /// is still found) and reports the height of the surface under it.
    /// </summary>
    private bool GroundRay(Vector3 feet, float radius, float reach, out float groundY, out Vector3 normal)
    {
        groundY = 0f;
        normal = Vector3.UnitY;
        Vector3 origin = feet + new Vector3(0f, 0.02f, 0f);
        if (!_map.Bvh.Raycast(origin, -Vector3.UnitY, reach + 0.02f, out float distance, out Vector3 hitNormal))
            return false;
        groundY = origin.Y - distance;
        normal = hitNormal;
        return true;
    }

    /// <summary>
    /// Finds the surface a stepped-up capsule lands on. A capsule can stand on
    /// the edge of a ledge while its axis is still short of it, so the probe is
    /// repeated a radius forward: a point cast straight down would miss the top
    /// and refuse the step the controller actually takes.
    /// </summary>
    private bool DropToGround(Vector3 feet, float radius, float height, Vector3 horizontalStep, out Vector3 dropped)
    {
        dropped = feet;
        float reach = Defaults.StepOffset + MoveConfig.SkinWidth;
        if (!GroundRay(feet, radius, reach, out float groundY, out _))
        {
            float length = Horizontal(horizontalStep);
            if (length < 1e-5f) return false;
            Vector3 ahead = feet + horizontalStep * (radius * 0.95f / length);
            if (!GroundRay(ahead, radius, reach, out groundY, out _)) return false;
        }
        dropped.Y = groundY + MoveConfig.SkinWidth;
        return true;
    }

    private List<int> Cache => _cache ??= new List<int>(128);
    private List<int>? _cache;

    private static float Horizontal(Vector3 v) => MathF.Sqrt(v.X * v.X + v.Z * v.Z);

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
