using System.Numerics;
using VlalStrike.Server;
using VlalStrike.Shared;

namespace VlalStrike.Tests;

/// <summary>
/// Server-side behaviour of the shipped movement path: the shared motor
/// (shared/MoveSim.cs) running against the real collision adapter
/// (server/ServerCollisionWorld.cs) and a BVH built from triangles, which is
/// exactly what the game does on the exported Unity geometry. These tests
/// assert what a player feels — walking speed, jump height, bunny-hop abuse,
/// stairs, standing height, walls — not that a method was called.
/// </summary>
internal static class MovementTests
{
    private const float Step = MoveConfig.FixedStep;

    public static void Register()
    {
        Program.AddTest(("server move: walk speed matches the client and stopping takes the client's time", ServerWalkSpeed));
        Program.AddTest(("server move: jump peak and air time match the client curve", ServerJump));
        Program.AddTest(("server move: holding jump for 2 s gives exactly one jump", ServerNoBunnyHop));
        Program.AddTest(("server move: a 0.28 m step is climbed, a 0.5 m ledge is not", ServerStepUp));
        Program.AddTest(("server move: standing rest is one skin width above the floor", ServerGroundSkin));
        Program.AddTest(("server move: a wall stops the capsule at its radius", ServerWall));
        Program.AddTest(("server move: a 30 Hz tick moves the same distance as 50 Hz", ServerTickRateIndependent));
    }

    private static MoveConfig Config() => MoveConfig.CreateDefault();

    private static MoveInput Input(float moveX = 0f, float moveZ = 0f, bool jump = false, float yaw = 0f)
    {
        return new MoveInput
        {
            MoveX = moveX,
            MoveZ = moveZ,
            Buttons = jump ? MoveButtons.Jump : MoveButtons.None,
            Yaw = yaw,
            Pitch = 0f,
            Dt = Step,
        };
    }

    private static void Run(ServerCollisionWorld world, ref MoveState state, MoveInput input, float seconds,
        float mass = 0.022f)
    {
        MoveConfig cfg = Config();
        int count = Math.Max(1, (int)MathF.Round(seconds / Step));
        for (int i = 0; i < count; i++)
            MoveSim.Step(ref state, in input, in cfg, mass, false, world);
    }

    private static MoveState Spawn(Vector3 feet)
    {
        MoveState st = MoveState.Create(feet);
        st.Grounded = true;
        st.HadGround = true;
        st.GroundNormal = Vector3.UnitY;
        return st;
    }

    // ------------------------------------------------------------------ tests

    private static void ServerWalkSpeed()
    {
        MapData map = Builder.Flat();
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 0.08f, -6f));

        // 1 s to reach terminal speed, then measure the next second.
        Run(world, ref st, Input(0f, 1f), 1f);
        Vector3 mark = st.Position;
        Run(world, ref st, Input(0f, 1f), 1f);
        float speed = (st.Position - mark).Length() / 1f;

        Check.Near(5.58f, speed, 0.12f, "AK-47 walking speed on the server");
        Check.True(st.Grounded, "the capsule stays on the floor while walking");

        // Releasing the stick must decay like the client, not stop dead and
        // not keep gliding: the client's damping is 0.17 per 20 ms step.
        Vector3 stopMark = st.Position;
        Run(world, ref st, Input(), 1f);
        float slide = (st.Position - stopMark).Length();
        Check.True(slide < 1.0f, $"after release the body coasts {slide:F2} m, not further");
    }

    private static void ServerJump()
    {
        MapData map = Builder.Flat();
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));
        MoveConfig cfg = Config();

        float restY = st.Position.Y;
        float peak = restY;
        int airSteps = 0;
        bool wasGrounded = true;

        // Tap jump once, then idle: the client's jump is a single impulse.
        for (int i = 0; i < 100; i++)
        {
            MoveInput input = Input(jump: i == 0);
            MoveSim.Step(ref st, in input, in cfg, 0.022f, false, world);
            peak = MathF.Max(peak, st.Position.Y);
            if (!st.Grounded) airSteps++;
            else if (!wasGrounded && i > 5) break;
            wasGrounded = st.Grounded;
        }

        Check.Near(0.859f, peak - restY, 0.08f, "jump peak above the floor");
        Check.Near(0.52f, airSteps * Step, 0.08f, "air time of one jump");
    }

    private static void ServerNoBunnyHop()
    {
        MapData map = Builder.Flat();
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));

        int jumps = 0;
        bool wasGrounded = st.Grounded;
        for (int i = 0; i < 100; i++)   // 2 s of holding the button
        {
            MoveInput input = Input(jump: true);
            MoveConfig held = Config();
            MoveSim.Step(ref st, in input, in held, 0.022f, false, world);
            if (wasGrounded && !st.Grounded) jumps++;
            wasGrounded = st.Grounded;
        }

        Check.Eq(1, jumps, "jumps started while the button was held for 2 s");
        Check.True(st.Grounded, "the body is back on the floor at the end");
    }

    private static void ServerStepUp()
    {
        ServerCollisionWorld low = new(Builder.Stair(0.28f));
        MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));
        Run(low, ref st, Input(0f, 1f), 2f);
        Check.True(st.Position.Y > 0.25f, $"a 0.28 m step is climbed (y={st.Position.Y:F2})");

        ServerCollisionWorld high = new(Builder.Stair(0.5f));
        MoveState blocked = Spawn(new Vector3(0f, 0.08f, 0f));
        Run(high, ref blocked, Input(0f, 1f), 2f);
        Check.True(blocked.Position.Y < 0.2f, $"a 0.5 m ledge is not climbed (y={blocked.Position.Y:F2})");
        Check.True(blocked.Position.Z < 2.2f, "the capsule is stopped by the ledge, not inside it");
    }

    private static void ServerGroundSkin()
    {
        MapData map = Builder.Flat();
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 2f, 0f));

        Run(world, ref st, Input(), 2f);
        Check.True(st.Grounded, "the falling body lands");
        Check.Near(0.08f, st.Position.Y, 0.03f, "rest height above the floor (Unity skin width)");
    }

    private static void ServerWall()
    {
        MapData map = Builder.Wall();
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));

        Run(world, ref st, Input(0f, 1f), 3f);
        // The wall sits at z = 5; the capsule is 0.375 wide, so it must stop
        // short of it by its radius and never pass through.
        Check.True(st.Position.Z <= 5f - 0.34f, $"the capsule stops at z={st.Position.Z:F2}, wall at 5");
        Check.True(st.Position.Z > 4.4f, "the capsule reaches the wall instead of stopping in air");
    }

    private static void ServerTickRateIndependent()
    {
        // 2 s of walking simulated at 50 Hz and at 30 Hz must agree: the body
        // advances on the client's fixed step, not on the tick rate.
        MapData map = Builder.Flat();
        ServerCollisionWorld world = new(map);

        MoveState fast = Spawn(new Vector3(0f, 0.08f, -6f));
        Run(world, ref fast, Input(0f, 1f), 2f);

        // A 30 Hz server adds 33.3 ms per tick and simulates whole 20 ms steps,
        // carrying the remainder, so both runs execute the same 100 steps.
        MoveState slow = Spawn(new Vector3(0f, 0.08f, -6f));
        double carry = 0;
        for (int tick = 0; tick < 60; tick++)
        {
            carry += 1.0 / 30.0;
            while (carry >= Step)
            {
                Run(world, ref slow, Input(0f, 1f), Step);
                carry -= Step;
            }
        }

        float difference = MathF.Abs(fast.Position.Z - slow.Position.Z);
        Check.True(difference < 0.12f, $"30 Hz and 50 Hz paths differ by {difference:F3} m");
    }

    // --------------------------------------------------------------- geometry

    internal sealed class Builder
    {
        public static MapData Flat()
        {
            List<Tri> tris = new()
            {
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(-30f, 0f, 30f), new Vector3(30f, 0f, 30f)),
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, 30f), new Vector3(30f, 0f, -30f)),
            };
            return Make(tris);
        }

        public static MapData Stair(float height)
        {
            List<Tri> tris = new()
            {
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(-30f, 0f, 2f), new Vector3(30f, 0f, 2f)),
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, 2f), new Vector3(30f, 0f, -30f)),
                // Front face of the ledge.
                Trio(new Vector3(-30f, 0f, 2f), new Vector3(-30f, height, 2f), new Vector3(30f, height, 2f)),
                Trio(new Vector3(-30f, 0f, 2f), new Vector3(30f, height, 2f), new Vector3(30f, 0f, 2f)),
                // Top of the ledge.
                Trio(new Vector3(-30f, height, 2f), new Vector3(-30f, height, 30f), new Vector3(30f, height, 30f)),
                Trio(new Vector3(-30f, height, 2f), new Vector3(30f, height, 30f), new Vector3(30f, height, 2f)),
            };
            return Make(tris);
        }

        /// <summary>Flat floor for z &lt; 0 and a straight ramp rising in +Z
        /// from z = 0 to z = 12 at the given angle.</summary>
        public static MapData Ramp(float degrees)
        {
            float rad = degrees * MathF.PI / 180f;
            float top = 12f * MathF.Tan(rad);
            List<Tri> tris = new()
            {
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(-30f, 0f, 0f), new Vector3(30f, 0f, 0f)),
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, 0f), new Vector3(30f, 0f, -30f)),
                Trio(new Vector3(-30f, 0f, 0f), new Vector3(-30f, top, 12f), new Vector3(30f, top, 12f)),
                Trio(new Vector3(-30f, 0f, 0f), new Vector3(30f, top, 12f), new Vector3(30f, 0f, 0f)),
                Trio(new Vector3(-30f, top, 12f), new Vector3(-30f, top, 30f), new Vector3(30f, top, 30f)),
                Trio(new Vector3(-30f, top, 12f), new Vector3(30f, top, 30f), new Vector3(30f, top, 12f)),
            };
            return Make(tris);
        }

        /// <summary>Floor with a straight gap of the given width across z = 0.</summary>
        public static MapData Crack(float gap)
        {
            float h = gap * 0.5f;
            List<Tri> tris = new()
            {
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(-30f, 0f, -h), new Vector3(30f, 0f, -h)),
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, -h), new Vector3(30f, 0f, -30f)),
                Trio(new Vector3(-30f, 0f, h), new Vector3(-30f, 0f, 30f), new Vector3(30f, 0f, 30f)),
                Trio(new Vector3(-30f, 0f, h), new Vector3(30f, 0f, 30f), new Vector3(30f, 0f, h)),
            };
            return Make(tris);
        }

        /// <summary>A single walkway of the given width whose top is at <paramref name="top"/>.</summary>
        public static MapData Beam(float width, float top)
        {
            float h = width * 0.5f;
            List<Tri> tris = new()
            {
                Trio(new Vector3(-h, top, -30f), new Vector3(-h, top, 30f), new Vector3(h, top, 30f)),
                Trio(new Vector3(-h, top, -30f), new Vector3(h, top, 30f), new Vector3(h, top, -30f)),
                // Side faces so a body sliding off hits the beam, not a void.
                Trio(new Vector3(-h, top, -30f), new Vector3(-h, 0f, -30f), new Vector3(-h, 0f, 30f)),
                Trio(new Vector3(-h, top, -30f), new Vector3(-h, 0f, 30f), new Vector3(-h, top, 30f)),
                Trio(new Vector3(h, top, -30f), new Vector3(h, 0f, 30f), new Vector3(h, 0f, -30f)),
                Trio(new Vector3(h, top, -30f), new Vector3(h, top, 30f), new Vector3(h, 0f, 30f)),
            };
            MapData map = Make(tris);
            map.Min = new Vector3(-40f, -5f, -40f);
            return map;
        }

        /// <summary>Floor whose triangles are wound downwards, as a mirrored
        /// Unity mesh can be. PhysX still collides with it.</summary>
        public static MapData FloorBackwards()
        {
            List<Tri> tris = new()
            {
                Raw(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, 30f), new Vector3(-30f, 0f, 30f)),
                Raw(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, -30f), new Vector3(30f, 0f, 30f)),
            };
            MapData map = Make(tris);
            map.Bvh = new Bvh(map.Solid, Array.Empty<Shape>());
            return map;
        }

        /// <summary>Floor made of one box primitive, uniformly scaled k times.</summary>
        public static MapData BoxFloor(float scale)
        {
            Matrix4x4 matrix = Matrix4x4.CreateScale(scale);
            Shape box = new()
            {
                Type = ShapeType.Box,
                Valid = true,
                Matrix = matrix,
                Inverse = Matrix4x4.CreateScale(1f / scale),
                Center = new Vector3(0f, -1f, 0f),
                Size = new Vector3(60f, 2f, 60f),
                MaxScale = scale,
                IsStatic = true,
            };
            Vector3 half = new(30f * scale, 1f * scale, 30f * scale);
            box.Min = new Vector3(-half.X, box.Center.Y * scale - half.Y, -half.Z);
            box.Max = new Vector3(half.X, box.Center.Y * scale + half.Y, half.Z);
            MapData map = Make(new List<Tri>());
            map.Shapes = new[] { box };
            map.Bvh = new Bvh(map.Solid, map.Shapes);
            map.Min = new Vector3(-40f, -40f, -40f);
            map.Max = new Vector3(40f, 40f, 40f);
            return map;
        }

        /// <summary>Mesh floor and a box whose top is the same plane.</summary>
        public static MapData BoxOverMesh()
        {
            MapData map = Flat();
            Shape box = new()
            {
                Type = ShapeType.Box,
                Valid = true,
                Matrix = Matrix4x4.Identity,
                Inverse = Matrix4x4.Identity,
                Center = new Vector3(0f, -0.5f, 0f),
                Size = new Vector3(60f, 1f, 60f),
                MaxScale = 1f,
                IsStatic = true,
                Min = new Vector3(-30f, -1f, -30f),
                Max = new Vector3(30f, 0f, 30f),
            };
            map.Shapes = new[] { box };
            map.Bvh = new Bvh(map.Solid, map.Shapes);
            return map;
        }

        public static MapData Wall()
        {
            List<Tri> tris = new()
            {
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(-30f, 0f, 30f), new Vector3(30f, 0f, 30f)),
                Trio(new Vector3(-30f, 0f, -30f), new Vector3(30f, 0f, 30f), new Vector3(30f, 0f, -30f)),
                Trio(new Vector3(-30f, 0f, 5f), new Vector3(-30f, 4f, 5f), new Vector3(30f, 4f, 5f)),
                Trio(new Vector3(-30f, 0f, 5f), new Vector3(30f, 4f, 5f), new Vector3(30f, 0f, 5f)),
            };
            return Make(tris);
        }

        private static MapData Make(List<Tri> tris)
        {
            MapData map = new()
            {
                Name = "flat",
                Category = "tests",
                Key = "tests/flat",
                Min = new Vector3(-40f, -5f, -40f),
                Max = new Vector3(40f, 40f, 40f),
            };
            // Two spawns on the floor so a room can place bodies without a
            // real map: blue at -2, red at +2 on the Z axis.
            map.Spawns = new[]
            {
                new SpawnPoint { Position = new Vector3(-2f, 0.1f, 0f), Euler = new Vector3(0f, 90f, 0f), Team = 1 },
                new SpawnPoint { Position = new Vector3(2f, 0.1f, 0f), Euler = new Vector3(0f, 270f, 0f), Team = 2 },
            };
            map.BlueIndex = 0;
            map.RedIndex = 1;
            map.RandomIndices = new[] { 0, 1 };
            map.ValidSpawns = new[] { 0, 1 };
            map.Solid = tris.ToArray();
            map.NavSolid = map.Solid;
            map.Bvh = new Bvh(map.Solid, Array.Empty<Shape>());
            return map;
        }

        /// <summary>Triangle whose winding is taken as given: the normal may
        /// point down, as in a mirrored mesh.</summary>
        private static Tri Raw(Vector3 a, Vector3 b, Vector3 c) => MapData.MakeTri(a, b, c);

        /// <summary>Triangle with its geometric normal, wound so it points up.</summary>
        private static Tri Trio(Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 normal = Vector3.Cross(b - a, c - a);
            if (normal.Y < 0f)
            {
                (b, c) = (c, b);
                normal = -normal;
            }
            normal = Vector3.Normalize(normal);
            return new Tri
            {
                A = a,
                B = b,
                C = c,
                Normal = normal,
                Min = Vector3.Min(a, Vector3.Min(b, c)),
                Max = Vector3.Max(a, Vector3.Max(b, c)),
            };
        }
    }
}
