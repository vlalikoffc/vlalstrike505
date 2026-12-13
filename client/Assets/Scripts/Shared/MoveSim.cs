// MoveSim — клиентская математика движения UFPS 5.0.5, перенесённая 1:1.
//
// Источник истины: client/Assets/Scripts/Assembly-CSharp/vp_FPController.cs
// 5.0.5 (далее vp_FPController.cs), PlayerInput.cs, vp_Component.cs, nValue.cs
// и префаб client/Assets/Resources/player/Player.prefab. У каждой константы
// ниже стоит ссылка file:line 5.0.5 — при расхождении между этим файлом и
// клиентом прав клиент.
//
// Отличия от физики 3.7.0 (то, ради чего файл написан заново):
//   * UpdateSliding (vp_FPController.cs:332-386) — соскальзывание на склонах
//     круче PhysicsSlopeSlideLimit, внешняя сила и SlideFallSpeed;
//   * PhysicsSlopeSlideLimit = 45 (Player.prefab:238-245), было 30;
//   * PhysicsSlopeSlidiness = 0.15 (Player.prefab:247-254);
//   * UpdateJump (vp_FPController.cs:297-300) — только деление Y на
//     1 + MotorJumpForceDamping: ни MotorJumpForceHold, ни skip-кадров в
//     5.0.5 больше нет (полей в vp_FPController.cs нет вовсе);
//   * порядок кадра FixedUpdate (vp_FPController.cs:247-258):
//     UpdateMotor -> UpdateJump -> UpdateForces -> UpdateSliding ->
//     FixedMove -> UpdateCollisions -> UpdatePlatformMove;
//   * MotorDoubleJump есть в 5.0.5 (vp_FPController.cs:60), но в префабе
//     выключен (Player.prefab:210, MotorDoubleJump: 0), поэтому CanStartJump
//     двойного прыжка не делает — как и в клиенте с этим префабом.
//
// Файл компилируется в двух местах:
//   * сервер  — server/VlalStrike.Server.csproj (<Compile Include="..\shared\MoveSim.cs" />);
//   * клиент  — побайтовая копия client/Assets/Scripts/Shared/MoveSim.cs,
//               сверяется по sha256 (tools/sync-shared.sh, тест "shared: ...").
// Правится только shared/MoveSim.cs, копия генерируется скриптом.
//
// Запрещено: UnityEngine, аллокации, свои формулы и «примерно такие» числа.
// Разрешено: System, System.Numerics (профиль клиента — .NET 4.x / Unity 2021.3).
//
// Осознанно не перенесено:
//   * DeflectHorizontalForce (vp_FPController.cs:607-639) — в клиенте
//     PhysicsWallFriction = 0 и PhysicsWallBounce = 0 (Player.prefab:256-273),
//     поэтому ветка только разворачивает внешнюю силу вдоль стены; внешняя
//     сила у нас есть лишь от скольжения, а стену гасит геометрия;
//   * SmoothMove/Update -> LateUpdate (vp_FPController.cs:236-245) — это
//     интерполяция картинки, симуляция её не читает;
//   * платформы (UpdatePlatformMove, vp_FPController.cs:528-546) — сервер
//     двигает игрока вместе с платформой в Room, мотор об этом не знает.

using System;
using System.Numerics;

namespace VlalStrike.Shared
{
    /// <summary>
    /// Все числа мотора. Значения по умолчанию собирает <see cref="CreateDefault"/>
    /// — они сняты с клиента 5.0.5 (CryptoFloat в префабе декодирован), не придуманы.
    /// Поля не readonly, чтобы тесты и режимы (зомби, вода, серф) могли менять
    /// отдельные параметры.
    /// </summary>
    public struct MoveConfig
    {
        /// <summary>FPS из vp_Component.cs:61 (Time.deltaTime * 60).</summary>
        public const float Fps = 60f;

        /// <summary>Фиксированный шаг: nValue.cs:111 (float002 0.02) и vp_FPController.cs:168.</summary>
        public const float FixedStep = 0.02f;

        /// <summary>Скин капсулы: Player.prefab:105 (m_SkinWidth 0.08).</summary>
        public const float SkinWidth = 0.08f;

        /// <summary>Допуск заземления: vp_FPController.cs:411 (m_SkinWidth + 0.001).</summary>
        public const float GroundTolerance = SkinWidth + 0.001f;

        /// <summary>PlayerSpeed: PlayerInput.cs:11 (0.18f); зомби 0.2 — NetClient.cs.</summary>
        public float PlayerSpeed;

        /// <summary>MotorDamping: Player.prefab:141-148 (0.17).</summary>
        public float MotorDamping;

        /// <summary>MotorBackwardsSpeed: Player.prefab:150-157 (0.9) — vp_FPController.cs:191-193.</summary>
        public float MotorBackwardsSpeed;

        /// <summary>MotorAirSpeed: Player.prefab:159-166 (0.35).</summary>
        public float MotorAirSpeed;

        /// <summary>MotorSlopeSpeedUp: Player.prefab:168-175 (1).</summary>
        public float MotorSlopeSpeedUp;

        /// <summary>MotorSlopeSpeedDown: Player.prefab:177-184 (1).</summary>
        public float MotorSlopeSpeedDown;

        /// <summary>MotorJumpForce: Player.prefab:192-199 (0.15).</summary>
        public float MotorJumpForce;

        /// <summary>MotorJumpForceDamping: Player.prefab:201-208 (0.1) — шаг давит Ty /= 1.1.</summary>
        public float MotorJumpForceDamping;

        /// <summary>
        /// MotorJumpForceHold/HoldDamping остались в API 3.7.0, но в 5.0.5
        /// таких полей нет: UpdateJump (vp_FPController.cs:297-300) их не читает.
        /// Значения 0 — как в 3.7.0.
        /// </summary>
        public float MotorJumpForceHold;

        /// <summary>См. <see cref="MotorJumpForceHold"/>.</summary>
        public float MotorJumpForceHoldDamping;

        /// <summary>PhysicsForceDamping: Player.prefab:211-218 (0.05) — гасит внешнюю силу.</summary>
        public float PhysicsForceDamping;

        /// <summary>PhysicsGravityModifier: Player.prefab:229-236 (0.2).</summary>
        public float PhysicsGravityModifier;

        /// <summary>nValue.gravity: nValue.cs:147 (-9.81), сверяется в Awake (vp_FPController.cs:199).</summary>
        public float GravityY;

        /// <summary>Радиус капсулы: vp_FPController.cs:201 (radius = 0.375).</summary>
        public float Radius;

        /// <summary>Высота капсулы: Player.prefab:101 (m_Height 1.49).</summary>
        public float Height;

        /// <summary>Шаг вверх: Player.prefab:104 (m_StepOffset 0.3).</summary>
        public float StepOffset;

        /// <summary>Предел склона: Player.prefab:103 (m_SlopeLimit 45).</summary>
        public float SlopeLimit;

        /// <summary>
        /// PhysicsSlopeSlideLimit: Player.prefab:238-245 (45). В коде клиента
        /// инициализатор 30f (vp_FPController.cs:80), но префаб его
        /// перекрывает — 5.0.5 играет с 45.
        /// </summary>
        public float PhysicsSlopeSlideLimit;

        /// <summary>PhysicsSlopeSlidiness: Player.prefab:247-254 (0.15).</summary>
        public float PhysicsSlopeSlidiness;

        /// <summary>Значения клиентского префаба и кода 5.0.5, без правок.</summary>
        public static MoveConfig CreateDefault()
        {
            MoveConfig c = default;
            c.PlayerSpeed = 0.18f;             // PlayerInput.cs:11
            c.MotorDamping = 0.17f;            // Player.prefab:141
            c.MotorBackwardsSpeed = 0.9f;      // Player.prefab:150
            c.MotorAirSpeed = 0.35f;           // Player.prefab:159
            c.MotorSlopeSpeedUp = 1f;          // Player.prefab:168
            c.MotorSlopeSpeedDown = 1f;        // Player.prefab:177
            c.MotorJumpForce = 0.15f;          // Player.prefab:192
            c.MotorJumpForceDamping = 0.1f;    // Player.prefab:201
            c.MotorJumpForceHold = 0f;         // в 5.0.5 поля нет: vp_FPController.cs:297-300
            c.MotorJumpForceHoldDamping = 0f;  // там же
            c.PhysicsForceDamping = 0.05f;     // Player.prefab:211
            c.PhysicsGravityModifier = 0.2f;   // Player.prefab:229
            c.GravityY = -9.81f;               // nValue.cs:147
            c.Radius = 0.375f;                 // vp_FPController.cs:201
            c.Height = 1.49f;                  // Player.prefab:101
            c.StepOffset = 0.3f;               // Player.prefab:104
            c.SlopeLimit = 45f;                // Player.prefab:103
            c.PhysicsSlopeSlideLimit = 45f;    // Player.prefab:238
            c.PhysicsSlopeSlidiness = 0.15f;   // Player.prefab:247
            return c;
        }
    }

    /// <summary>Кнопки кадра — те же биты, что шлёт клиент (NetPlayers.cs:213-228).</summary>
    [Flags]
    public enum MoveButtons
    {
        None = 0,
        Jump = 1,
        Fire = 2,
        Reload = 4,
        Scope = 8,
    }

    /// <summary>Один шаг ввода. MoveX/MoveZ — сырые оси клиента (MoveAxis).</summary>
    public struct MoveInput
    {
        /// <summary>Горизонтальная ось (MoveAxis.x), стрейф.</summary>
        public float MoveX;

        /// <summary>Вертикальная ось (MoveAxis.y), вперёд/назад: PlayerInput.cs:282-291.</summary>
        public float MoveZ;

        public MoveButtons Buttons;

        /// <summary>Градусы, как FPCamera.Yaw (vp_FPCamera.cs:145-152).</summary>
        public float Yaw;

        /// <summary>Градусы, как FPCamera.Pitch; положительный — вниз (vp_FPCamera.cs:166-178).</summary>
        public float Pitch;

        /// <summary>Шаг симуляции, с. Клиент всегда 0.02 (nValue.cs:111).</summary>
        public float Dt;
    }

    /// <summary>
    /// Состояние мотора — поля клиента под своими именами
    /// (vp_FPController.cs:30-120), плюс последний ground hit.
    /// </summary>
    public struct MoveState
    {
        /// <summary>Низ капсулы (transform.position клиента).</summary>
        public Vector3 Position;

        /// <summary>m_MotorThrottle: «тяга» в единицах Delta, не м/с.</summary>
        public Vector3 Throttle;

        /// <summary>m_FallSpeed: вертикальная тяга в единицах Delta.</summary>
        public float FallSpeed;

        /// <summary>m_LastFallSpeed.</summary>
        public float LastFallSpeed;

        /// <summary>m_HighestFallSpeed (для FallImpact при приземлении).</summary>
        public float HighestFallSpeed;

        /// <summary>m_FallImpact: 0 - m_HighestFallSpeed (vp_FPController.cs:456).</summary>
        public float FallImpact;

        /// <summary>
        /// m_MotorJumpForceAcc из 3.7.0. В 5.0.5 такого поля нет
        /// (vp_FPController.cs:297-300), значение всегда 0 — оставлено ради API.
        /// </summary>
        public float JumpForceAcc;

        /// <summary>m_Grounded: результат SphereCast после Move (vp_FPController.cs:411-412).</summary>
        public bool Grounded;

        /// <summary>
        /// m_MotorJumpDone (vp_FPController.cs:55): true — кнопку отпускали после
        /// последнего прыжка, значит прыжок разрешён. Стартовое значение в клиенте true.
        /// </summary>
        public bool JumpDone;

        /// <summary>Кнопка прыжка на прошлом шаге (для отчёта; мотор решает по JumpDone).</summary>
        public bool WasJumpHeld;

        /// <summary>m_LastGroundHit.transform != null на прошлом шаге.</summary>
        public bool HadGround;

        /// <summary>Прошлый шаг был на лестнице (нужно, чтобы поймать вход -> Stop()).</summary>
        public bool OnLadder;

        /// <summary>Нормаль последней найденной земли (m_GroundHit.normal).</summary>
        public Vector3 GroundNormal;

        /// <summary>GroundAngle последней земли, градусы (vp_FPController.cs:168-172).</summary>
        public float GroundAngle;

        /// <summary>
        /// m_ExternalForce (vp_FPController.cs:90): в 3.7.0 в мотор не входил,
        /// в 5.0.5 через него работает скольжение — AddForce (vp_FPController.cs:369).
        /// Гасится в UpdateForces (vp_FPController.cs:327).
        /// </summary>
        public Vector3 ExternalForce;

        /// <summary>m_Slide (vp_FPController.cs:94).</summary>
        public bool Slide;

        /// <summary>m_SlideFast (vp_FPController.cs:96).</summary>
        public bool SlideFast;

        /// <summary>m_SlopeSlideSpeed (vp_FPController.cs:100).</summary>
        public float SlopeSlideSpeed;

        /// <summary>m_OnSteepGroundSince (vp_FPController.cs:98) — время Time.time.</summary>
        public float OnSteepGroundSince;

        /// <summary>m_SlideFallSpeed (vp_FPController.cs:97).</summary>
        public float SlideFallSpeed;

        /// <summary>Модельное время, аналог Time.time: растёт на dt каждый шаг.</summary>
        public float SimTime;

        /// <summary>Новый игрок: всё в нулях, как после Awake, но прыжок разрешён.</summary>
        public static MoveState Create(Vector3 position)
        {
            MoveState s = default;
            s.Position = position;
            s.JumpDone = true;        // vp_FPController.cs:55: m_MotorJumpDone = true
            s.GroundNormal = Vector3.UnitY;
            return s;
        }
    }

    /// <summary>Результат перемещения капсулы в мир.</summary>
    public readonly struct MoveResult
    {
        /// <summary>Фактическая позиция низа капсулы после коллизии.</summary>
        public readonly Vector3 Position;

        /// <summary>Мир считает, что игрок на земле. MoveSim это поле не читает.</summary>
        public readonly bool Grounded;

        public MoveResult(Vector3 position, bool grounded)
        {
            Position = position;
            Grounded = grounded;
        }
    }

    /// <summary>Ground hit: нормаль и угол к вертикали в градусах (как GroundAngle).</summary>
    public readonly struct GroundInfo
    {
        public readonly Vector3 Normal;

        /// <summary>Vector3.Angle(normal, up) — vp_FPController.cs:168-172.</summary>
        public readonly float Angle;

        public GroundInfo(Vector3 normal, float angle)
        {
            Normal = normal;
            Angle = angle;
        }
    }

    /// <summary>
    /// Мир коллизий. Реализации пишут сервер (BVH, server/Collision.cs) и клиент
    /// (CharacterController). MoveSim сам ничего не решает про стены и ступени.
    /// </summary>
    public interface ICollisionWorld
    {
        /// <summary>
        /// Сдвинуть капсулу от feet на delta с учётом геометрии.
        /// feet — низ капсулы, delta — смещение за шаг (уже умноженное на Delta).
        /// </summary>
        MoveResult Move(Vector3 feet, Vector3 delta, float radius, float height, bool grounded);

        /// <summary>
        /// Аналог SphereCast из vp_FPController.cs:411: есть ли земля под капсулой
        /// в пределах tolerance (0.081 м) от низа капсулы.
        /// </summary>
        bool CheckGround(Vector3 feet, float radius, float tolerance, out GroundInfo ground);
    }

    /// <summary>Мотор. Один вызов = один FixedUpdate клиента.</summary>
    public static class MoveSim
    {
        private const float Deg2Rad = (float)(Math.PI / 180.0);
        private const float Rad2Deg = (float)(180.0 / Math.PI);

        // vp_FPController.cs:332-386, nValue: 0.01 (:105), 0.05 (:107), 0.125 (:135),
        // 0.0001 (:109), 90 (:119), 85f — литерал в DeflectDownForce (:594).
        private const float SlideEpsilon = 0.0001f;
        private const float SlideBleed = 1f + 0.05f;

        /// <summary>
        /// Шаг движения. weaponMass — Mass оружия из Weapons.g.cs (SetPlayerSpeed,
        /// PlayerInput.cs:594), у зомби 0 при PlayerSpeed 0.2.
        /// Возвращает m_Grounded после шага.
        /// </summary>
        public static bool Step(ref MoveState st, in MoveInput input, in MoveConfig cfg,
            float weaponMass, bool onLadder, ICollisionWorld world)
        {
            float dt = input.Dt;
            if (dt <= 0f) dt = MoveConfig.FixedStep;

            // vp_Component.cs:56-61: Delta = Time.deltaTime * FPS (в FixedUpdate 1.2).
            float delta = dt * MoveConfig.Fps;

            // Аналог Time.time для UpdateSliding (:365, :371).
            st.SimTime += dt;

            // Вход на лестницу: PlayerInput.SetClimb(true) зовёт FPController.Stop()
            // (PlayerInput.cs:601-607), а Stop() обнуляет тягу, внешнюю силу и
            // падение (vp_FPController.cs:576-588).
            bool ladderEntered = onLadder && !st.OnLadder;
            if (ladderEntered)
            {
                st.Throttle = Vector3.Zero;
                st.ExternalForce = Vector3.Zero;
                st.FallSpeed = 0f;
                st.LastFallSpeed = 0f;
                st.HighestFallSpeed = 0f;
                st.JumpForceAcc = 0f;
            }
            st.OnLadder = onLadder;

            // ---- вход: PlayerInput.UpdateMove -> OnValue_InputMoveVector
            // (PlayerInput.cs:282-291 нормализует; vp_FPController.cs:191-193 — назад *0.9)
            float wishX = input.MoveX;
            float wishZ = input.MoveZ;
            if (ladderEntered)
            {
                wishX = 0f;
                wishZ = 0f;
            }
            float mag = (float)Math.Sqrt(wishX * wishX + wishZ * wishZ);
            if (mag > 1e-5f)          // Vector2.Normalize: kEpsilon = 1e-5
            {
                wishX /= mag;
                wishZ /= mag;
            }
            else
            {
                wishX = 0f;
                wishZ = 0f;
            }
            if (wishZ < 0f)           // vp_FPController.cs:191-193: value.y < 0 -> * MotorBackwardsSpeed
            {
                wishX *= cfg.MotorBackwardsSpeed;
                wishZ *= cfg.MotorBackwardsSpeed;
            }

            float yaw = input.Yaw * Deg2Rad;
            float sinYaw = (float)Math.Sin(yaw);
            float cosYaw = (float)Math.Cos(yaw);
            Vector3 forward = new Vector3(sinYaw, 0f, cosYaw);   // Transform.forward
            Vector3 right = new Vector3(cosYaw, 0f, -sinYaw);    // Transform.right

            // MotorAcceleration = PlayerSpeed - mass (PlayerInput.cs:594-597),
            // множитель 0.1 — vp_FPController.cs:284.
            float accel = (cfg.PlayerSpeed - weaponMass) * 0.1f;

            // ---- UpdateMotor (vp_FPController.cs:259-299)
            if (!onLadder)
            {
                // UpdateSlopeFactor (vp_FPController.cs:488-526) читает нормаль
                // прошлого ground hit и текущую тягу.
                float slopeFactor = st.Grounded ? SlopeFactor(st, cfg) : 1f;

                // vp_FPController.cs:275-283: air = grounded ? 1 : MotorAirSpeed.
                float air = st.Grounded ? 1f : cfg.MotorAirSpeed;

                // vp_FPController.cs:284-285: (T + u * Accel*0.1 * air) * slope.
                float add = accel * air * slopeFactor;
                st.Throttle += forward * (wishZ * add);
                st.Throttle += right * (wishX * add);

                // vp_FPController.cs:286-287: только X и Z.
                float damp = 1f + cfg.MotorDamping * air;
                st.Throttle.X /= damp;
                st.Throttle.Z /= damp;
            }
            else
            {
                // UpdateThrottleFree (vp_FPController.cs:289-295): направление по камере,
                // без воздуха и без slope. Y не демпфируется здесь (его давит UpdateJump).
                float cp = (float)Math.Cos(input.Pitch * Deg2Rad);
                Vector3 camForward = new Vector3(sinYaw * cp, -(float)Math.Sin(input.Pitch * Deg2Rad), cosYaw * cp);
                st.Throttle += camForward * (wishZ * accel);
                st.Throttle += right * (wishX * accel);
                float damp = 1f + cfg.MotorDamping;
                st.Throttle.X /= damp;
                st.Throttle.Z /= damp;
            }

            // vp_FPController.cs:262: SnapToZero(m_MotorThrottle), epsilon 1e-4.
            st.Throttle = SnapToZero(st.Throttle);

            // ---- прыжок: PlayerInput.UpdateJump (PlayerInput.cs:305-331) +
            // CanStartJump/OnStartJump/OnStopJump (vp_FPController.cs:641-717)
            bool jumpHeld = (input.Buttons & MoveButtons.Jump) != 0;
            bool canStartJump = !onLadder
                && st.Grounded
                && st.JumpDone
                && st.GroundAngle <= cfg.SlopeLimit;   // vp_FPController.cs:641-679

            if (!onLadder && jumpHeld)
            {
                if (canStartJump)
                {
                    // OnStartJump (vp_FPController.cs:681-703). MotorDoubleJump = 0
                    // в префабе (:210), поэтому ветка двойного прыжка не работает.
                    st.Throttle.Y = cfg.MotorJumpForce;
                    st.JumpDone = false;
                }
            }
            else
            {
                // OnStopJump (vp_FPController.cs:705-716): в том числе на лестнице.
                st.JumpDone = true;
            }
            st.WasJumpHeld = jumpHeld;

            // UpdateJump (vp_FPController.cs:297-300): только давление Y.
            st.Throttle.Y /= 1f + cfg.MotorJumpForceDamping;

            // ---- гравитация: UpdateForces (vp_FPController.cs:302-330)
            // На лестнице PhysicsGravityModifier = 0 (PlayerInput.cs:601-611).
            float gravityModifier = onLadder ? 0f : cfg.PhysicsGravityModifier;
            // Приращение за шаг: -9.81 * 0.2 * 0.002 = -0.003924 при 20 мс.
            // dt пересчитан относительно фиксированного шага клиента, чтобы
            // ускорение оставалось 11.77 м/с² при любом шаге.
            float gravityStep = cfg.GravityY * gravityModifier * 0.002f * (dt / MoveConfig.FixedStep);
            if (st.Grounded && st.FallSpeed <= 0f)
            {
                st.FallSpeed = gravityStep;
            }
            else
            {
                st.FallSpeed += gravityStep;
            }
            if (st.FallSpeed < st.LastFallSpeed)
            {
                st.HighestFallSpeed = st.FallSpeed;
            }
            st.LastFallSpeed = st.FallSpeed;
            // vp_FPController.cs:327: внешняя сила гаснет каждый шаг.
            st.ExternalForce /= 1f + cfg.PhysicsForceDamping;

            // ---- UpdateSliding (vp_FPController.cs:332-386)
            UpdateSliding(ref st, cfg);

            // ---- FixedMove (vp_FPController.cs:387-427)
            Vector3 moveDir = st.ExternalForce;
            moveDir += st.Throttle;
            moveDir.Y += st.FallSpeed;

            float antiBump = 0f;
            if (st.Grounded && st.Throttle.Y <= 0.001f)
            {
                // :397-401: max(stepOffset, горизонтальная длина moveDir).
                float horizontal = (float)Math.Sqrt(moveDir.X * moveDir.X + moveDir.Z * moveDir.Z);
                antiBump = Math.Max(cfg.StepOffset, horizontal);
                moveDir.Y -= antiBump;
            }

            MoveResult moved = world.Move(st.Position, moveDir * delta, cfg.Radius, cfg.Height, st.Grounded);
            Vector3 position = moved.Position;

            // :411-412: SphereCast -> m_Grounded и m_GroundHit.
            bool hadGround = st.HadGround;
            bool grounded = world.CheckGround(position, cfg.Radius, MoveConfig.GroundTolerance, out GroundInfo ground);

            // :413-421: земля пропала, а анти-бамп толкал вниз — вернуть смещение.
            if (!grounded && hadGround && antiBump != 0f)
            {
                MoveResult lifted = world.Move(position, new Vector3(0f, antiBump * delta, 0f),
                    cfg.Radius, cfg.Height, false);
                position = lifted.Position;
                // m_Grounded здесь НЕ пересчитывается — как в клиенте (:412 выше).
            }

            st.Grounded = grounded;
            if (grounded)
            {
                st.GroundNormal = ground.Normal;
                st.GroundAngle = ground.Angle;
            }

            // ---- UpdateCollisions (vp_FPController.cs:447-486): новый контакт с землёй.
            if (grounded && !hadGround)
            {
                st.FallImpact = -st.HighestFallSpeed;
                DeflectDownForce(ref st, cfg);      // :458
                st.Throttle.Y = 0f;                 // :468
                st.JumpForceAcc = 0f;
                st.HighestFallSpeed = 0f;           // :463
            }
            st.HadGround = st.Grounded;
            st.Position = position;

            return st.Grounded;
        }

        /// <summary>
        /// vp_FPController.cs:332-386 без изменений. Тяга, скользящая вниз по
        /// склону, живёт во внешней силе; сильный склон (круче slopeLimit)
        /// разгоняет её со временем (OnSteepGroundSince), а SlideFallSpeed
        /// переносит высоту в падение, когда склон кончился в воздухе.
        /// </summary>
        private static void UpdateSliding(ref MoveState st, in MoveConfig cfg)
        {
            bool slideFast = st.SlideFast;
            st.Slide = false;

            if (!st.Grounded)
            {
                st.OnSteepGroundSince = 0f;
                st.SlideFast = false;
            }
            else if (st.GroundAngle > cfg.PhysicsSlopeSlideLimit)
            {
                st.Slide = true;
                if (st.GroundAngle <= cfg.SlopeLimit)
                {
                    st.SlopeSlideSpeed = Math.Max(st.SlopeSlideSpeed, cfg.PhysicsSlopeSlidiness * 0.01f);
                    st.OnSteepGroundSince = 0f;
                    st.SlideFast = false;
                    st.SlopeSlideSpeed = Math.Abs(st.SlopeSlideSpeed) < SlideEpsilon
                        ? 0f
                        : st.SlopeSlideSpeed / SlideBleed;
                }
                else
                {
                    if (st.SlopeSlideSpeed > 0.01f)
                    {
                        st.SlideFast = true;
                    }
                    if (st.OnSteepGroundSince == 0f)
                    {
                        st.OnSteepGroundSince = st.SimTime;
                    }
                    st.SlopeSlideSpeed += cfg.PhysicsSlopeSlidiness * 0.01f
                        * ((st.SimTime - st.OnSteepGroundSince) * 0.125f);
                    st.SlopeSlideSpeed = Math.Max(cfg.PhysicsSlopeSlidiness * 0.01f, st.SlopeSlideSpeed);
                }

                // AddForce(Cross(Cross(GroundNormal, down), GroundNormal) * speed) — :369.
                Vector3 down = new Vector3(0f, -1f, 0f);
                Vector3 along = Vector3.Cross(Vector3.Cross(st.GroundNormal, down), st.GroundNormal);
                st.ExternalForce += along * st.SlopeSlideSpeed;
            }
            else
            {
                st.OnSteepGroundSince = 0f;
                st.SlideFast = false;
                st.SlopeSlideSpeed = 0f;
            }

            if (st.Throttle != Vector3.Zero)
            {
                st.Slide = false;
            }

            if (st.SlideFast)
            {
                st.SlideFallSpeed = st.Position.Y;      // :378-381
            }
            else if (slideFast && !st.Grounded)
            {
                st.FallSpeed = st.Position.Y - st.SlideFallSpeed;
                st.FallSpeed = Math.Clamp(st.FallSpeed, 0f, 0.01f);
            }
        }

        /// <summary>
        /// vp_FPController.cs:590-605: падение на крутой склон уходит в
        /// скольжение, на почти вертикальный — ещё и в горизонтальный толчок.
        /// </summary>
        private static void DeflectDownForce(ref MoveState st, in MoveConfig cfg)
        {
            if (st.GroundAngle > cfg.PhysicsSlopeSlideLimit)
            {
                st.SlopeSlideSpeed = st.FallImpact * 0.25f;
            }
            if (st.GroundAngle > 85f)
            {
                // HorizontalVector(normal * impact) = (x, 0, z).
                Vector3 push = st.GroundNormal * st.FallImpact;
                st.Throttle.X += push.X;
                st.Throttle.Z += push.Z;
                st.Grounded = false;
            }
        }

        /// <summary>vp_FPController.cs:488-526 без изменений.</summary>
        private static float SlopeFactor(in MoveState st, in MoveConfig cfg)
        {
            float angle = Angle(st.GroundNormal, st.Throttle);   // Vector3.Angle(normal, throttle)
            float factor = 1f + (1f - angle / 90f);
            if ((float)Math.Abs(1f - factor) < 0.01f)
            {
                return 1f;
            }
            if (factor > 1f)
            {
                if (cfg.MotorSlopeSpeedDown == 1f)
                {
                    return (1f / factor) * 1.2f;
                }
                return factor * cfg.MotorSlopeSpeedDown;
            }
            factor = cfg.MotorSlopeSpeedUp == 1f ? factor * 1.2f : factor * cfg.MotorSlopeSpeedUp;
            return st.GroundAngle > cfg.SlopeLimit ? 0f : factor;
        }

        /// <summary>Unity Vector3.Angle: acos(dot/(|a||b|)), нулевой вектор даёт 0.</summary>
        private static float Angle(Vector3 from, Vector3 to)
        {
            float denom = (float)Math.Sqrt(from.LengthSquared() * to.LengthSquared());
            if (denom < 1e-15f)
            {
                return 0f;
            }
            float dot = Vector3.Dot(from, to) / denom;
            if (dot < -1f) dot = -1f;
            if (dot > 1f) dot = 1f;
            return (float)Math.Acos(dot) * Rad2Deg;
        }

        /// <summary>vp_MathUtility SnapToZero, epsilon 1e-4.</summary>
        private static Vector3 SnapToZero(Vector3 v)
        {
            const float epsilon = 0.0001f;
            if (Math.Abs(v.X) < epsilon) v.X = 0f;
            if (Math.Abs(v.Y) < epsilon) v.Y = 0f;
            if (Math.Abs(v.Z) < epsilon) v.Z = 0f;
            return v;
        }
    }
}
