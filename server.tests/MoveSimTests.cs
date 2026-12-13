using System.Numerics;
using System.Security.Cryptography;
using VlalStrike.Shared;

namespace VlalStrike.Tests;

/// <summary>
/// Движение: shared/MoveSim.cs против независимой транскрипции клиента.
///
/// Транскрипция ниже написана руками по строкам
/// client/Assets/Scripts/Assembly-CSharp/vp_FPController.cs и не вызывает
/// MoveSim — иначе тест проверял бы сам себя. Числа в ней — литералы из
/// Player.prefab, чтобы смена конфига в модуле не «подстраивала» эталон.
/// </summary>
internal static class MoveTests
{
    public static void Register()
    {
        Program.AddTest(("move parity: 100 steps forward/back/strafe/air match the client transcription", MoveModelParity));
        Program.AddTest(("move: steady speed per weapon mass (AK/Glock/Knife/Zombie) is the client's", MoveSpeedPerWeapon));
        Program.AddTest(("move: stick tilt does not change distance (input is normalized)", MoveNormalization));
        Program.AddTest(("move: backwards is 0.9 of forward", MoveBackwards));
        Program.AddTest(("move: jump peak and air time come from the client gravity", JumpHeight));
        Program.AddTest(("move: holding jump never bunny-hops", JumpNoBunnyHop));
        Program.AddTest(("move: ladder has no gravity and moves by pitch, exit falls again", ClimbNoGravity));
        Program.AddTest(("move: MoveConfig defaults are the player prefab values", MoveConfigMatchesPrefab));
        Program.AddTest(("shared: client copy of MoveSim.cs is byte-identical to shared/", SharedCopyIsIdentical));
    }

    // ---------- мир для тестов: ровный пол ----------

    private sealed class FlatWorld : ICollisionWorld
    {
        public readonly float Floor;

        public FlatWorld(float floor = 0f) => Floor = floor;

        public MoveResult Move(Vector3 feet, Vector3 delta, float radius, float height, bool grounded)
        {
            Vector3 p = feet + delta;
            bool hit = false;
            if (p.Y < Floor)
            {
                p.Y = Floor;   // CharacterController не пускает капсулу сквозь пол
                hit = true;
            }
            return new MoveResult(p, hit);
        }

        public bool CheckGround(Vector3 feet, float radius, float tolerance, out GroundInfo ground)
        {
            // vp_FPController.cs:454: SphereCast от feet+radius вниз на skinWidth+0.001.
            if (feet.Y <= Floor + tolerance + 1e-5f)
            {
                ground = new GroundInfo(Vector3.UnitY, 0f);
                return true;
            }
            ground = new GroundInfo(Vector3.UnitY, 0f);
            return false;
        }
    }

    private static MoveInput In(float mx, float mz, MoveButtons buttons, float yaw = 0f)
    {
        MoveInput i = default;
        i.MoveX = mx;
        i.MoveZ = mz;
        i.Buttons = buttons;
        i.Yaw = yaw;
        i.Pitch = 0f;
        i.Dt = 0.02f;       // TimeManager.asset:6
        return i;
    }

    // ---------- независимая транскрипция клиента ----------

    private struct RefState
    {
        public Vector3 Pos;
        public Vector3 Throttle;
        public float FallSpeed;
        public bool Grounded;
        public bool JumpDone;
        public bool HadGround;
        public Vector3 Normal;
    }

    /// <summary>vp_FPController.cs:203-213 + 270-299 + 301-314 + 343-357 + 436-511.</summary>
    private static void RefStep(ref RefState s, float mx, float mz, bool jump, float yaw, bool ladder,
        float mass, float floor)
    {
        const float Delta = 1.2f;          // 0.02 * 60 (vp_Component.cs:61-67)

        // вход: m_MoveVector = value.normalized, назад * 0.9 (vp_FPController.cs:211)
        float len = MathF.Sqrt(mx * mx + mz * mz);
        if (len > 1e-5f)
        {
            mx /= len;
            mz /= len;
        }
        else
        {
            mx = 0f;
            mz = 0f;
        }
        if (mz < 0f)
        {
            mx *= 0.9f;
            mz *= 0.9f;
        }

        float accel = (0.18f - mass) * 0.1f;       // PlayerInput.cs:521-523, vp_FPController.cs:287
        float yawRad = yaw * MathF.PI / 180f;
        Vector3 forward = new(MathF.Sin(yawRad), 0f, MathF.Cos(yawRad));
        Vector3 right = new(MathF.Cos(yawRad), 0f, -MathF.Sin(yawRad));

        if (!ladder)
        {
            float air = s.Grounded ? 1f : 0.35f;   // :286, prefab:120
            float slope = 1f;
            if (s.Grounded)
            {
                float angle = AngleBetween(s.Normal, s.Throttle);   // :540
                slope = 1f + (1f - angle / 90f);
                if (MathF.Abs(1f - slope) < 0.01f) slope = 1f;
                else if (slope > 1f) slope = (1f / slope) * 1.2f;    // MotorSlopeSpeedDown == 1
                else slope = slope * 1.2f;                           // MotorSlopeSpeedUp == 1
            }
            s.Throttle += forward * (mz * accel * air * slope);      // :287
            s.Throttle += right * (mx * accel * air * slope);        // :288
            s.Throttle.X /= 1f + 0.17f * air;                        // :289, prefab:118
            s.Throttle.Z /= 1f + 0.17f * air;                        // :290
        }
        else
        {
            // :293-299, без воздуха, Y демпфируется только UpdateJump
            Vector3 fly = forward; // pitch 0 в этих тестах
            s.Throttle += fly * (mz * accel);
            s.Throttle += right * (mx * accel);
            s.Throttle.X /= 1f + 0.17f;
            s.Throttle.Z /= 1f + 0.17f;
        }

        // :280, SnapToZero 1e-4
        if (MathF.Abs(s.Throttle.X) < 1e-4f) s.Throttle.X = 0f;
        if (MathF.Abs(s.Throttle.Y) < 1e-4f) s.Throttle.Y = 0f;
        if (MathF.Abs(s.Throttle.Z) < 1e-4f) s.Throttle.Z = 0f;

        // прыжок: CanStartJump :683-702, OnStartJump/OnStopJump :704-717
        bool canJump = s.Grounded && s.JumpDone;
        if (!ladder && jump)
        {
            if (canJump)
            {
                s.Throttle.Y = 0.15f;     // prefab:129
                s.JumpDone = false;
            }
        }
        else
        {
            s.JumpDone = true;
        }
        s.Throttle.Y /= 1f + 0.1f;        // :313, prefab:130

        // гравитация :347-351: -9.81 * 0.2 * 0.002
        float g = ladder ? 0f : -0.003924f;
        s.FallSpeed = (s.Grounded && s.FallSpeed <= 0f) ? g : s.FallSpeed + g;

        // FixedMove :436-470
        Vector3 d = s.Throttle;
        d.Y += s.FallSpeed;
        float anti = 0f;
        if (s.Grounded && s.Throttle.Y <= 0.001f)
        {
            anti = MathF.Max(0.3f, MathF.Sqrt(d.X * d.X + d.Z * d.Z));   // :445, prefab:84
            d.Y -= anti;
        }
        Vector3 p = s.Pos + d * Delta;
        if (p.Y < floor) p.Y = floor;
        bool had = s.HadGround;
        bool ground = p.Y <= floor + 0.081f;   // :454, prefab:85 + 0.001
        if (!ground && had && anti != 0f)
        {
            p.Y += anti * Delta;               // :465
        }

        s.Pos = p;
        s.Grounded = ground;
        if (ground) s.Normal = Vector3.UnitY;
        if (ground && !had)                     // :509-510
        {
            s.Throttle.Y = 0f;
        }
        s.HadGround = ground;
    }

    private static float AngleBetween(Vector3 a, Vector3 b)
    {
        float denom = MathF.Sqrt(a.LengthSquared() * b.LengthSquared());
        if (denom < 1e-15f) return 0f;
        float dot = Math.Clamp(Vector3.Dot(a, b) / denom, -1f, 1f);
        return MathF.Acos(dot) * 180f / MathF.PI;
    }

    // ---------- 1. паритет ----------

    private static void MoveModelParity()
    {
        Parity("forward", 1f, 0f, 0f, 0f, 0f, false);
        Parity("back", 0f, -1f, 0f, 0f, 0f, false);
        Parity("strafe+yaw37", 1f, 0.3f, 37f, 0f, 0f, false);
        Parity("air", 1f, 0f, 15f, -1000f, 6f, false);
        Parity("jump@5", 1f, 0f, 0f, 0f, 0f, true);
    }

    private static void Parity(string name, float mx, float mz, float yaw, float floorY, float startY, bool jump)
    {
        MoveConfig cfg = MoveConfig.CreateDefault();
        MoveState st = MoveState.Create(new Vector3(0f, startY, 0f));
        FlatWorld world = new(floorY);
        RefState rs = default;
        rs.Pos = st.Position;
        rs.JumpDone = true;
        rs.Normal = Vector3.UnitY;

        float maxPos = 0f;
        float maxVel = 0f;
        for (int i = 0; i < 100; i++)
        {
            bool j = jump && i >= 5;
            MoveSim.Step(ref st, In(mx, mz, j ? MoveButtons.Jump : MoveButtons.None, yaw), cfg, 0.022f, false, world);
            RefStep(ref rs, mx, mz, j, yaw, false, 0.022f, floorY);

            Vector3 dp = st.Position - rs.Pos;
            maxPos = MathF.Max(maxPos, MathF.Abs(dp.X) + MathF.Abs(dp.Y) + MathF.Abs(dp.Z));
            Vector3 dv = st.Throttle - rs.Throttle;
            maxVel = MathF.Max(maxVel, MathF.Abs(dv.X) + MathF.Abs(dv.Y) + MathF.Abs(dv.Z));

            Check.True(MathF.Abs(st.FallSpeed - rs.FallSpeed) <= 1e-4f,
                $"{name} step {i}: FallSpeed {st.FallSpeed} vs {rs.FallSpeed}");
            Check.Eq(rs.Grounded, st.Grounded, $"{name} step {i}: grounded");
            Check.Eq(rs.JumpDone, st.JumpDone, $"{name} step {i}: jump done");
        }

        Check.True(maxPos <= 1e-4f, $"{name}: position drifted by {maxPos} (tol 1e-4)");
        Check.True(maxVel <= 1e-4f, $"{name}: throttle drifted by {maxVel} (tol 1e-4)");
        Console.WriteLine($"     parity {name}: pos err {maxPos:E2}, throttle err {maxVel:E2}");
    }

    // ---------- 2. скорости по оружию ----------

    private static float SteadySpeed(float mass, float playerSpeed, int steps = 400)
    {
        MoveConfig cfg = MoveConfig.CreateDefault();
        cfg.PlayerSpeed = playerSpeed;
        MoveState st = MoveState.Create(Vector3.Zero);
        FlatWorld world = new();
        for (int i = 0; i < steps; i++)
        {
            MoveSim.Step(ref st, In(0f, 1f, MoveButtons.None), cfg, mass, false, world);
        }
        Vector3 before = st.Position;
        int tail = 100;
        for (int i = 0; i < tail; i++)
        {
            MoveSim.Step(ref st, In(0f, 1f, MoveButtons.None), cfg, mass, false, world);
        }
        return (st.Position - before).Length() / (tail * 0.02f);
    }

    private static void MoveSpeedPerWeapon()
    {
        // Равновесие тяги: T = u*Accel*0.1/0.17, скорость = T*60 = Accel*35.294.
        (string name, float mass, float playerSpeed, float expected)[] rows =
        {
            ("AK-47 Mass 0.022", 0.022f, 0.18f, 5.58f),
            ("Glock Mass 0.01", 0.01f, 0.18f, 6.00f),
            ("Knife Mass 0.001", 0.001f, 0.18f, 6.32f),
            ("Zombie Accel 0.2", 0f, 0.2f, 7.06f),
        };
        foreach ((string name, float mass, float playerSpeed, float expected) in rows)
        {
            float got = SteadySpeed(mass, playerSpeed);
            Console.WriteLine($"     speed {name}: {got:F3} m/s (expected {expected:F2})");
            Check.Near(expected, got, 0.03f, $"steady speed {name}");
        }
    }

    // ---------- 3. нормализация ----------

    private static void MoveNormalization()
    {
        float Path(float wish)
        {
            MoveConfig cfg = MoveConfig.CreateDefault();
            MoveState st = MoveState.Create(Vector3.Zero);
            FlatWorld world = new();
            Vector3 before = st.Position;
            for (int i = 0; i < 100; i++)
            {
                MoveSim.Step(ref st, In(0f, wish, MoveButtons.None), cfg, 0.022f, false, world);
            }
            return (st.Position - before).Length();
        }

        float small = Path(0.3f);
        float full = Path(1f);
        Console.WriteLine($"     path 0.3 stick = {small:F3} m, full stick = {full:F3} m");
        Check.Near(full, small, full * 0.01f, "0.3 stick must travel the same as full stick");
    }

    // ---------- 4. назад ----------

    private static void MoveBackwards()
    {
        float Path(float wishZ)
        {
            MoveConfig cfg = MoveConfig.CreateDefault();
            MoveState st = MoveState.Create(Vector3.Zero);
            FlatWorld world = new();
            Vector3 before = st.Position;
            for (int i = 0; i < 120; i++)
            {
                MoveSim.Step(ref st, In(0f, wishZ, MoveButtons.None), cfg, 0.022f, false, world);
            }
            return (st.Position - before).Length();
        }

        float forward = Path(1f);
        float back = Path(-1f);
        float ratio = back / forward;
        Console.WriteLine($"     forward {forward:F3} m, backwards {back:F3} m, ratio {ratio:F4}");
        Check.Near(0.9f, ratio, 0.02f, "backwards/forward ratio");
    }

    // ---------- 5. прыжок ----------

    private static (float Peak, float AirTime) JumpArc()
    {
        MoveConfig cfg = MoveConfig.CreateDefault();
        MoveState st = MoveState.Create(Vector3.Zero);
        FlatWorld world = new();
        // Первый шаг клиента: игрок ещё не знает, что стоит на земле, — даём
        // ground check сработать, как в первом FixedUpdate.
        MoveSim.Step(ref st, In(0f, 0f, MoveButtons.None), cfg, 0.022f, false, world);
        Check.True(st.Grounded, "jump test must start on the ground");
        float peak = 0f;
        bool airborne = false;
        float airTime = 0f;
        // кнопку держим один шаг, дальше отпускаем
        MoveSim.Step(ref st, In(0f, 0f, MoveButtons.Jump), cfg, 0.022f, false, world);
        if (!st.Grounded)
        {
            airborne = true;
            airTime = 0.02f;   // сам прыжковый шаг тоже в воздухе
        }
        for (int i = 0; i < 200; i++)
        {
            MoveSim.Step(ref st, In(0f, 0f, MoveButtons.None), cfg, 0.022f, false, world);
            peak = MathF.Max(peak, st.Position.Y);
            if (airborne)
            {
                airTime += 0.02f;
                if (st.Grounded) break;
            }
            else if (!st.Grounded)
            {
                airborne = true;
            }
        }
        return (peak, airTime);
    }

    private static void JumpHeight()
    {
        (float peak, float airTime) = JumpArc();
        Console.WriteLine($"     jump peak {peak:F3} m, air time {airTime:F3} s (26 steps x 20 ms)");

        // Пик из клиентской модели: импульс 0.15, Ty /= 1.1 за шаг, g 11.77 м/с².
        Check.Near(0.9f, peak, 0.05f, "jump peak");

        // Время — НЕ аналитическая оценка 0.70 с из PLAN §0.2: при шаге 20 мс
        // интегратор (сначала делит Ty, потом двигает) даёт 26 шагов = 0.52 с.
        // Проверяется реальное поведение клиентской модели, см. P1.2-movesim.md.
        Check.Near(0.52f, airTime, 0.021f, "jump air time");
    }

    // ---------- 6. нет баннихопа ----------

    private static void JumpNoBunnyHop()
    {
        MoveConfig cfg = MoveConfig.CreateDefault();
        MoveState st = MoveState.Create(Vector3.Zero);
        FlatWorld world = new();
        MoveSim.Step(ref st, In(0f, 0f, MoveButtons.None), cfg, 0.022f, false, world);
        int jumps = 0;
        bool prevGrounded = st.Grounded;
        for (int i = 0; i < 100; i++)   // 2 с удержания
        {
            MoveSim.Step(ref st, In(0f, 1f, MoveButtons.Jump), cfg, 0.022f, false, world);
            if (st.Throttle.Y > 0.1f && prevGrounded && st.Throttle.Y > cfg.MotorJumpForce * 0.8f)
            {
                jumps++;
            }
            prevGrounded = st.Grounded;
        }
        Console.WriteLine($"     jumps while holding 2 s: {jumps}, grounded at end: {st.Grounded}");
        Check.Eq(1, jumps, "jumps while the button is held");
        Check.True(st.Grounded, "player must be back on the ground at the end");
        Check.Eq(false, st.JumpDone, "jump stays done until the button is released");
    }

    // ---------- 7. лестница ----------

    private static void ClimbNoGravity()
    {
        MoveConfig cfg = MoveConfig.CreateDefault();
        MoveState st = MoveState.Create(new Vector3(0f, 5f, 0f));
        FlatWorld world = new(-1000f);

        MoveInput up = default;
        up.MoveX = 0f;
        up.MoveZ = 1f;
        up.Yaw = 0f;
        up.Pitch = -30f;      // смотрим вверх: Forward.y = -sin(-30) = +0.5
        up.Dt = 0.02f;

        for (int i = 0; i < 60; i++)
        {
            MoveSim.Step(ref st, up, cfg, 0.022f, true, world);
        }

        float vy = st.Throttle.Y * 60f;
        // T_y: T = (T + Accel*0.1*sin(pitch)) / 1.1  ->  T = 10*Accel*0.1*sin
        // (Y демпфируется только MotorJumpForceDamping = 1.1, не MotorDamping)
        float expected = 60f * 10f * (0.18f - 0.022f) * 0.1f * 0.5f;
        Console.WriteLine($"     climb vy {vy:F3} m/s (expected {expected:F3}), fallSpeed {st.FallSpeed:F6}");
        Check.Near(expected, vy, 0.05f, "vertical climb speed follows pitch");
        Check.Near(0f, st.FallSpeed, 1e-6f, "gravity is off on the ladder");
        Check.True(st.Position.Y > 5.5f, "climbing up must gain height");
        Check.Eq(false, st.Grounded, "ladder is not ground");

        // вышли с лестницы: гравитация вернулась
        float enteredFall = st.FallSpeed;
        for (int i = 0; i < 10; i++)
        {
            MoveSim.Step(ref st, In(0f, 0f, MoveButtons.None), cfg, 0.022f, false, world);
        }
        Console.WriteLine($"     after ladder: fallSpeed {enteredFall:F6} -> {st.FallSpeed:F6}");
        Check.True(st.FallSpeed < -0.003f, "falling again after the ladder");
    }

    // ---------- 8. конфиг = префаб ----------

    private static void MoveConfigMatchesPrefab()
    {
        MoveConfig c = MoveConfig.CreateDefault();
        Check.Near(0.18f, c.PlayerSpeed, 0f, "PlayerSpeed (PlayerInput.cs:12)");
        Check.Near(0.17f, c.MotorDamping, 0f, "MotorDamping (Player.prefab:118)");
        Check.Near(0.9f, c.MotorBackwardsSpeed, 0f, "MotorBackwardsSpeed (Player.prefab:119)");
        Check.Near(0.35f, c.MotorAirSpeed, 0f, "MotorAirSpeed (Player.prefab:120)");
        Check.Near(1f, c.MotorSlopeSpeedUp, 0f, "MotorSlopeSpeedUp (Player.prefab:126)");
        Check.Near(1f, c.MotorSlopeSpeedDown, 0f, "MotorSlopeSpeedDown (Player.prefab:127)");
        Check.Near(0.15f, c.MotorJumpForce, 0f, "MotorJumpForce (Player.prefab:129)");
        Check.Near(0.1f, c.MotorJumpForceDamping, 0f, "MotorJumpForceDamping (Player.prefab:130)");
        Check.Near(0f, c.MotorJumpForceHold, 0f, "MotorJumpForceHold (Player.prefab:131)");
        Check.Near(0f, c.MotorJumpForceHoldDamping, 0f, "MotorJumpForceHoldDamping (Player.prefab:132)");
        Check.Near(0.2f, c.PhysicsGravityModifier, 0f, "PhysicsGravityModifier (Player.prefab:135)");
        Check.Near(-9.81f, c.GravityY, 0f, "Physics.gravity.y (DynamicsManager.asset:6)");
        Check.Near(0.375f, c.Radius, 0f, "radius (vp_FPController.cs:219)");
        Check.Near(1.49f, c.Height, 0f, "height (Player.prefab:81)");
        Check.Near(0.3f, c.StepOffset, 0f, "stepOffset (Player.prefab:84)");
        Check.Near(45f, c.SlopeLimit, 0f, "slopeLimit (Player.prefab:83)");
        Check.Near(0.081f, MoveConfig.GroundTolerance, 0f, "ground tolerance (vp_FPController.cs:454)");
    }

    // ---------- 9. копия в клиенте ----------

    private static void SharedCopyIsIdentical()
    {
        string shared = Path.Combine(Program.RepoRoot, "shared", "MoveSim.cs");
        string client = Path.Combine(Program.RepoRoot, "client", "Assets", "Scripts", "Shared", "MoveSim.cs");
        Check.True(File.Exists(shared), $"missing {shared}");
        Check.True(File.Exists(client), $"missing {client} (run: sh tools/sync-shared.sh --write)");
        string a = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(shared)));
        string b = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(client)));
        Check.Eq(a, b, "client/Assets/Scripts/Shared/MoveSim.cs must be a byte copy of shared/MoveSim.cs");
        Console.WriteLine($"     shared sha256 {a.ToLowerInvariant()}");
    }
}
