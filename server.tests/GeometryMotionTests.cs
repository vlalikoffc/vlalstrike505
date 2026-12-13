using System.IO.Compression;
using System.Numerics;
using VlalStrike.Server;
using VlalStrike.Shared;

namespace VlalStrike.Tests;

/// <summary>
/// What a player feels on the real collision geometry: ramps at the slope
/// limit, steps, a hairline crack between two floor tiles, a narrow beam, a
/// mirrored floor, scaled box primitives and a box sitting on the mesh. Every
/// check runs the shipped motor against the shipped collision adapter.
/// </summary>
internal static class GeometryMotionTests
{
    private const float Step = MoveConfig.FixedStep;

    public static void Register()
    {
        Program.AddTest(("sim geometry: ramps of 10/20/30 degrees are walked at flat speed with no back step", RampWalk));
        Program.AddTest(("sim geometry: a 60 degree face is not climbed", SteepFace));
        Program.AddTest(("sim geometry: steps up to 0.32 m are climbed, 0.42 m and above are not", StepHeights));
        Program.AddTest(("sim geometry: a 5 mm and a 1 cm floor crack never drops the ground", CrackGround));
        Program.AddTest(("sim geometry: a 0.10 m beam carries the capsule for 2 s", BeamEdge));
        Program.AddTest(("sim geometry: a mirrored (down-wound) floor still supports the capsule", BackWoundFloor));
        Program.AddTest(("sim geometry: a box primitive supports the capsule at scale 0.5/1/2", ScaledBox));
        Program.AddTest(("sim geometry: a box on the mesh causes no depenetration for 10 s", BoxOverMeshRest));
        Program.AddTest(("sim geometry: a degenerate world matrix is skipped by the loader", DegenerateMatrix));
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

    private static float FlatSpeed()
    {
        ServerCollisionWorld world = new(MovementTests.Builder.Flat());
        MoveState st = Spawn(new Vector3(0f, 0.08f, -6f));
        Run(world, ref st, Input(0f, 1f), 1f);
        Vector3 mark = st.Position;
        Run(world, ref st, Input(0f, 1f), 1f);
        return (st.Position - mark).Length() / 1f;
    }

    private static void RampWalk()
    {
        float flat = FlatSpeed();
        Check.True(flat > 5.2f, $"flat walking speed {flat:F2} m/s");

        foreach (float degrees in new[] { 10f, 20f, 30f })
        {
            ServerCollisionWorld world = new(MovementTests.Builder.Ramp(degrees));
            MoveState st = Spawn(new Vector3(0f, 0.08f, -6f));
            // Reach terminal speed on the flat part, then measure fully on the
            // ramp so the entry transition does not hide the slope speed.
            Run(world, ref st, Input(0f, 1f), 1.5f);

            Vector3 mark = st.Position;
            float startY = st.Position.Y;
            Vector3 previous = st.Position;
            int backSteps = 0;
            int airSteps = 0;
            MoveConfig cfg = Config();
            for (int i = 0; i < 50; i++)
            {
                MoveSim.Step(ref st, Input(0f, 1f), in cfg, 0.022f, false, world);
                if (st.Position.Z < previous.Z - 1e-3f) backSteps++;
                if (!st.Grounded) airSteps++;
                previous = st.Position;
            }

            // The client 5.0.5 really does walk a slope slower than flat.
            // UpdateSlopeFactor (client/Assets/Scripts/Assembly-CSharp/
            // vp_FPController.cs:488-524) computes
            //     1 + (1 - Angle(groundNormal, throttle) / 90)
            // and climbing makes that Angle 90 + slope, so the factor becomes
            // 1 - slope/90; MotorSlopeSpeedUp == 1 (Player.prefab:168) means
            // "multiply by nValue.float12 = 1.2". Horizontal speed is then
            // flat * factor and the path along the surface divides by
            // cos(slope). A flat-speed 0.95 threshold is unreachable at 30 deg
            // by design (0.8 / cos 30 = 0.92), so compare with the client.
            float path = (st.Position - mark).Length() / 1f;
            float slopeFactor = (1f - degrees / 90f) * 1.2f;
            float expected = flat * slopeFactor / MathF.Cos(degrees * MathF.PI / 180f);
            Check.True(MathF.Abs(path - expected) <= expected * 0.03f,
                $"{degrees} deg ramp surface speed {path:F2} m/s vs client {expected:F2} m/s " +
                $"(flat {flat:F2} m/s, slope factor {slopeFactor:F3})");
            Check.Eq(0, backSteps, $"{degrees} deg ramp steps that slid backwards");
            Check.Eq(0, airSteps, $"{degrees} deg ramp steps without ground");
            Check.True(st.Position.Y > startY + 0.5f,
                $"{degrees} deg ramp actually climbed (dy={st.Position.Y - startY:F2} m)");
        }
    }

    private static void SteepFace()
    {
        // 60 degrees is past the 45 degree limit: the body must stop at the
        // foot instead of walking up the face.
        MapData map = MovementTests.Builder.Ramp(60f);
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 0.08f, -3f));
        Run(world, ref st, Input(0f, 1f), 3f);
        Check.True(st.Position.Y < 0.6f, $"a 60 degree face is not climbed (y={st.Position.Y:F2})");
        Check.True(st.Position.Z < 3f, $"the body stays near the foot (z={st.Position.Z:F2})");
        Check.True(float.IsFinite(st.Position.X) && float.IsFinite(st.Position.Y), "position stays finite");
    }

    private static void StepHeights()
    {
        // Unity's controller climbs StepOffset (0.3) plus the skin width, so a
        // 0.32 m step is normal and 0.42 m is not.
        foreach (float height in new[] { 0.20f, 0.28f, 0.32f })
        {
            ServerCollisionWorld world = new(MovementTests.Builder.Stair(height));
            MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));
            Run(world, ref st, Input(0f, 1f), 2f);
            Check.True(st.Position.Y > height - 0.02f,
                $"{height:F2} m step is climbed (y={st.Position.Y:F2})");
        }
        foreach (float height in new[] { 0.42f, 0.50f })
        {
            ServerCollisionWorld world = new(MovementTests.Builder.Stair(height));
            MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));
            Run(world, ref st, Input(0f, 1f), 2f);
            Check.True(st.Position.Y < 0.20f,
                $"{height:F2} m ledge is not climbed (y={st.Position.Y:F2})");
            Check.True(st.Position.Z < 2.2f, $"the capsule is stopped at the {height:F2} m ledge");
        }
    }

    private static void CrackGround()
    {
        foreach (float gap in new[] { 0.005f, 0.01f })
        {
            ServerCollisionWorld world = new(MovementTests.Builder.Crack(gap));
            MoveState st = Spawn(new Vector3(0f, 0.08f, -3f));
            MoveConfig cfg = Config();
            int airSteps = 0;
            float lowest = st.Position.Y;
            for (int i = 0; i < 150; i++) // 3 s, crosses the crack at ~5.5 m/s
            {
                MoveSim.Step(ref st, Input(0f, 1f), in cfg, 0.022f, false, world);
                if (!st.Grounded) airSteps++;
                lowest = MathF.Min(lowest, st.Position.Y);
            }
            Check.Eq(0, airSteps, $"{gap * 1000f:F0} mm crack steps without ground");
            Check.True(lowest > 0.03f, $"{gap * 1000f:F0} mm crack never dips (minY={lowest:F3})");
            Check.True(st.Position.Z > 3f, $"{gap * 1000f:F0} mm crack is crossed (z={st.Position.Z:F2})");
        }
    }

    private static void BeamEdge()
    {
        ServerCollisionWorld world = new(MovementTests.Builder.Beam(0.10f, 1f));
        // 3 cm off the centre: the capsule (0.375 r) hangs over both edges.
        MoveState st = Spawn(new Vector3(0.03f, 1.08f, -10f));
        MoveConfig cfg = Config();
        int airSteps = 0;
        float lowest = st.Position.Y;
        for (int i = 0; i < 100; i++) // 2 s along the beam
        {
            MoveSim.Step(ref st, Input(0f, 1f), in cfg, 0.022f, false, world);
            if (!st.Grounded) airSteps++;
            lowest = MathF.Min(lowest, st.Position.Y);
        }
        Check.Eq(0, airSteps, "beam steps without ground");
        Check.True(lowest > 1.0f, $"the body never falls off the 0.10 m beam (minY={lowest:F2})");
        Check.True(st.Position.Z > -2f, $"the body keeps advancing along the beam (z={st.Position.Z:F2})");
    }

    private static void BackWoundFloor()
    {
        MapData map = MovementTests.Builder.FloorBackwards();
        ServerCollisionWorld world = new(map);
        MoveState st = Spawn(new Vector3(0f, 1.5f, 0f));
        Run(world, ref st, Input(), 1.5f);
        Check.True(st.Grounded, "a down-wound floor still reports ground");
        Check.Near(0.08f, st.Position.Y, 0.03f, "rest height on a down-wound floor");

        Run(world, ref st, Input(0f, 1f), 2f);
        Check.True(st.Position.Y > 0.02f, $"walking does not fall through (y={st.Position.Y:F2})");
        Check.True(st.Position.Z > 5f, "the body walks across the mirrored floor");
    }

    private static void ScaledBox()
    {
        foreach (float scale in new[] { 0.5f, 1f, 2f })
        {
            ServerCollisionWorld world = new(MovementTests.Builder.BoxFloor(scale));
            MoveState st = Spawn(new Vector3(0f, 3f, 0f));
            Vector3 mark = st.Position;
            Run(world, ref st, Input(), 2f);
            Check.True(st.Grounded, $"box x{scale} reports ground");
            Check.Near(0.08f, st.Position.Y, 0.02f, $"rest height on a box scaled x{scale}");
            Check.True((st.Position - mark).Length() < 3.2f, $"box x{scale} does not eject the body");
        }
    }

    private static void BoxOverMeshRest()
    {
        ServerCollisionWorld world = new(MovementTests.Builder.BoxOverMesh());
        MoveState st = Spawn(new Vector3(0f, 0.08f, 0f));
        Run(world, ref st, Input(), 0.5f);
        Vector3 rest = st.Position;
        float worst = 0f;
        for (int i = 0; i < 500; i++) // 10 s idle
        {
            Run(world, ref st, Input(), Step);
            worst = MathF.Max(worst, (st.Position - rest).Length());
        }
        Check.True(float.IsFinite(worst), "position stays finite");
        Check.True(worst < 0.005f, $"10 s of idle moved the body by {worst:F4} m (depenetration jitter)");
    }

    private static void DegenerateMatrix()
    {
        string path = Path.Combine(Path.GetTempPath(), "vlal-degenerate.geom");
        WriteGeometryDump(path);
        try
        {
            MapGeometry? g = MapGeometry.TryLoad(path);
            Check.True(g != null, "a dump with one degenerate collider still loads");
            Check.Eq(2, g!.Shapes.Length, "both colliders are read");
            Check.True(!g.Shapes[0].Valid, "the singular matrix is marked invalid");
            Check.True(g.Shapes[1].Valid, "the normal box stays valid");
            Check.Eq(1, g.Boxes, "only the valid box is counted");
            Check.Eq(0, g.Triangles.Length, "no phantom triangles");
            Check.True(float.IsFinite(g.Min.X) && float.IsFinite(g.Max.Y), "bounds stay finite");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Minimal VLMGEO01 dump: one box with an all-zero world matrix and
    /// one normal box. Mirrors what Unity writes for a broken transform.</summary>
    private static void WriteGeometryDump(string path)
    {
        using FileStream fs = File.Create(path);
        using DeflateStream ds = new(fs, CompressionLevel.Optimal);
        using BinaryWriter w = new(ds, System.Text.Encoding.UTF8);
        w.Write(System.Text.Encoding.ASCII.GetBytes(MapGeometry.Magic));
        w.Write(MapGeometry.FormatVersion);
        w.Write("tests");
        w.Write("degenerate");
        w.Write("");
        w.Write("0");
        Vec3(w, new Vector3(0f, -9.81f, 0f));
        w.Write(0.01f);
        w.Write(6);
        w.Write(0.02f);
        w.Write((byte)0);
        w.Write((byte)0);
        for (int i = 0; i < 32 * 32; i++) w.Write((byte)1);
        Vec3(w, new Vector3(-40f, -40f, -40f));
        Vec3(w, new Vector3(40f, 40f, 40f));
        w.Write(2u);

        w.Write((byte)ShapeType.Box);
        w.Write((byte)2); // static
        w.Write(0);
        w.Write("degenerate");
        for (int i = 0; i < 16; i++) w.Write(0f); // singular
        Vec3(w, Vector3.Zero);
        Vec3(w, new Vector3(2f, 2f, 2f));
        w.Write((byte)0);

        w.Write((byte)ShapeType.Box);
        w.Write((byte)2);
        w.Write(0);
        w.Write("floor");
        float[] identity = { 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f };
        foreach (float f in identity) w.Write(f);
        Vec3(w, new Vector3(0f, -1f, 0f));
        Vec3(w, new Vector3(60f, 2f, 60f));
        w.Write((byte)0);

        w.Write(0u); // triangles
    }

    private static void Vec3(BinaryWriter w, Vector3 v)
    {
        w.Write(v.X);
        w.Write(v.Y);
        w.Write(v.Z);
    }
}
