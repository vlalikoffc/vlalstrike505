using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Play-mode proof of the F5.3 offline path: every entry into the tutorial and
/// the shooting range has to spawn the local player, keep the camera and the
/// controls alive and log no exception.
///
/// Entry points (BS505_OFFLINE_ENTRY):
///   logo-tutorial  - Logo.LoadTutorial(), the first launch path
///   menu-tutorial  - the menu's tutorial button, which is a persistent call
///                    of mPhotonSettings.OnCreateServerOffline("MainTutorial")
///   menu-range     - the menu's range button, OnCreateServerOffline("Shooting Range")
///   direct-tutorial- Application.LoadLevel(3) with no session at all: the
///   direct-range    scene itself has to open the local session (and the same
///                    for buildIndex 4), independent of the entry point
///
/// Run from the repository root:
///   BS505_OFFLINE_ENTRY=logo-tutorial tools/build.sh offline-scene
/// The editor enters play mode, runs the real entry call, waits for the scene
/// timers, checks the live objects and exits with 0 or 1.
/// </summary>
public static class BSOfflineScene
{
    const string TriggerFile = "Temp/bs-offline-scene.trigger";

    // The scenes run their spawn in a 0.05s TimerManager callback and the
    // player needs a few frames to stand up, so the checks wait for realtime.
    const double SettleSeconds = 3.5;

    static string entry = "logo-tutorial";
    static int ticks;
    static int stage;
    static int passed;
    static int failed;
    static double stageStart;
    static bool armed;
    static bool inputSent;
    static EditorApplication.CallbackFunction tick;
    static readonly List<string> exceptions = new List<string>();

    /// <summary>Batch entry point (-executeMethod).</summary>
    public static void Run()
    {
        string requested = Environment.GetEnvironmentVariable("BS505_OFFLINE_ENTRY");
        if (string.IsNullOrEmpty(requested))
        {
            requested = "logo-tutorial";
        }
        requested = requested.Trim().ToLowerInvariant();
        string trigger = TriggerPath();
        File.WriteAllText(trigger, requested);
        Debug.Log("[OFFSCENE] trigger " + trigger + " entry=" + requested + ", entering play mode");
        EditorApplication.EnterPlaymode();
    }

    [InitializeOnLoadMethod]
    static void Arm()
    {
        string trigger = TriggerPath();
        if (!File.Exists(trigger) || armed)
        {
            return;
        }
        entry = File.ReadAllText(trigger).Trim().ToLowerInvariant();
        ticks = 0;
        stage = 0;
        passed = 0;
        failed = 0;
        stageStart = 0.0;
        inputSent = false;
        exceptions.Clear();
        armed = true;
        // The play-mode domain reload wipes statics, so the driver is armed
        // again here and waits for the player loop to be really running.
        tick = Tick;
        EditorApplication.update += tick;
        Application.logMessageReceived += OnLog;
        Debug.Log("[OFFSCENE] armed entry=" + entry + " isPlaying=" + EditorApplication.isPlaying);
    }

    static void Tick()
    {
        string trigger = TriggerPath();
        if (!File.Exists(trigger))
        {
            EditorApplication.update -= tick;
            tick = null;
            return;
        }
        if (!EditorApplication.isPlaying || EditorApplication.isCompiling)
        {
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(trigger)).TotalSeconds > 300.0)
            {
                Fail("play mode started", "timed out after 300s");
                Done(2);
            }
            return;
        }
        ticks++;
        if (ticks < 2)
        {
            return;
        }
        double now = EditorApplication.timeSinceStartup;
        switch (stage)
        {
        case 0:
            stage = 1;
            stageStart = now;
            EnterScene();
            return;
        case 1:
            if (now - stageStart < SettleSeconds)
            {
                return;
            }
            VerifyScene();
            stage = 2;
            stageStart = now;
            return;
        case 2:
            if (!inputSent)
            {
                inputSent = true;
                stageStart = now;
                // Same call the touch buttons make: InputManager is the single
                // entry of the input layer.
                InputManager.SetAxis("Vertical", 1f);
                InputManager.SetAxis("Horizontal", 1f);
                return;
            }
            if (now - stageStart < 0.4)
            {
                return;
            }
            VerifyInput();
            InputManager.SetAxis("Vertical", 0f);
            InputManager.SetAxis("Horizontal", 0f);
            stage = 3;
            stageStart = now;
            if (IsRange())
            {
                BeginShots();
            }
            else
            {
                BeginWalk(now);
            }
            return;
        case 3:
            if (!IsRange() && !walkDone)
            {
                TickWalk(now);
                return;
            }
            if (!shotsStarted)
            {
                shotsStarted = true;
                BeginShots();
                return;
            }
            TickShots(now);
            return;
        case 4:
            VerifyShots();
            if (IsRange())
            {
                Done(failed == 0 ? 0 : 1);
                return;
            }
            if (!walkReached6 || !tutorialAllDown)
            {
                // Do not pretend the last steps ran when the course or the
                // targets did not get there for real.
                Done(1);
                return;
            }
            stage = 5;
            stageStart = now;
            tailPhase = 0;
            tailAt = now;
            return;
        case 5:
            TickTail(now);
            return;
        }
    }

    // ------------------------------------------------------------ entry points

    static void EnterScene()
    {
        if (AccountManager.instance == null)
        {
            // The Logo/Menu scenes carry this component; the harness starts from
            // an empty scene, so it is created the same way the game creates it.
            AccountManager.Init();
        }
        NetClient net = NetClient.Ensure();
        Debug.Log("[OFFSCENE] entry=" + entry + " account=" + AccountManager.PlayerID + " session=" + net.LocalSession);
        switch (entry)
        {
        case "menu-tutorial":
            InvokeMenuButton("MainTutorial");
            return;
        case "menu-range":
            InvokeMenuButton("Shooting Range");
            return;
        case "direct-tutorial":
            Application.LoadLevel(TutorialIndex);
            return;
        case "direct-range":
            Application.LoadLevel(RangeIndex);
            return;
        default:
            InvokeLogoLoadTutorial();
            return;
        }
    }

    const int TutorialIndex = 3;
    const int RangeIndex = 4;

    /// <summary>
    /// The menu button: both training buttons are a persistent call of
    /// mPhotonSettings.OnCreateServerOffline(scene) on the menu's component
    /// (Menu.unity, fileID 7459), so the same method is called with the same
    /// argument here.
    /// </summary>
    static void InvokeMenuButton(string scene)
    {
        GameObject holder = new GameObject("offscene-menu-button");
        holder.SetActive(false);
        mPhotonSettings settings = holder.AddComponent<mPhotonSettings>();
        settings.OnCreateServerOffline(scene);
    }

    /// <summary>The first launch: Logo.LoadTutorial() as OnAnimation calls it.</summary>
    static void InvokeLogoLoadTutorial()
    {
        GameObject logoObject = new GameObject("offscene-logo");
        logoObject.SetActive(false);
        Logo logo = logoObject.AddComponent<Logo>();
        MethodInfo loadTutorial = typeof(Logo).GetMethod("LoadTutorial", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (loadTutorial == null)
        {
            Fail("Logo.LoadTutorial found", "method is missing");
            return;
        }
        loadTutorial.Invoke(logo, null);
    }

    // ------------------------------------------------------------------ checks

    static bool IsRange()
    {
        return entry.EndsWith("range");
    }

    static void VerifyScene()
    {
        string expectedName = IsRange() ? "Shooting Range" : "MainTutorial";
        int expectedIndex = IsRange() ? RangeIndex : TutorialIndex;
        Check("scene loaded: " + expectedName, Application.loadedLevelName == expectedName);
        Check("scene build index " + expectedIndex, Application.loadedLevel == expectedIndex);

        NetClient net = NetClient.Instance;
        Check("local session is up", net != null && net.LocalSession);
        Check("offline mode is up", PhotonNetwork.offlineMode);

        GameManager game = UnityEngine.Object.FindObjectOfType<GameManager>();
        Check("GameManager present", game != null);
        ControllerManager controller = (game == null) ? null : game.Controller;
        Check("player controller spawned", controller != null);
        if (controller == null)
        {
            return;
        }
        PhotonView view = controller.photonView;
        Check("controller view id allocated", view != null && view.viewID > 0);
        Check("controller owner id is the local actor", view != null && PhotonNetwork.player != null && view.ownerId == PhotonNetwork.player.ID);
        Check("controller isMine (Awake took the local branch)", view != null && view.isMine);
        Check("controller owner is not null", view != null && view.owner != null);
        Check("controller owner nickname readable", view != null && view.owner != null && view.owner.NickName != null);
        Check("controller has PlayerInput", controller.PlayerInput != null);
        Check("controller did not take the remote branch", controller.PlayerSkin == null);
        Check("PlayerInput.instance is the spawned one", controller.PlayerInput != null && PlayerInput.instance == controller.PlayerInput);

        if (controller.PlayerInput == null)
        {
            return;
        }
        PlayerInput input = controller.PlayerInput;
        Check("FPController present", input.FPController != null);
        Check("FPCamera present", input.FPCamera != null);
        Check("PlayerTransform present", input.PlayerTransform != null);
        Check("PlayerCamera present", input.PlayerCamera != null);
        Check("PlayerCamera is rendering", input.PlayerCamera != null && input.PlayerCamera.enabled && input.PlayerCamera.gameObject.activeInHierarchy);
        PlayerWeapons probes = input.PlayerWeapon;
        Debug.Log("[OFFSCENE] player state time=" + Time.time.ToString("F2") + " frame=" + Time.frameCount
            + " scaledTime=" + Time.timeScale
            + " timerManager=" + (UnityEngine.Object.FindObjectOfType<TimerManager>() != null)
            + " weapon=" + (probes == null ? "none" : "enabled=" + probes.enabled + " active=" + probes.gameObject.activeInHierarchy
                + " wielded=" + probes.Wielded + " canFire=" + probes.CanFire + " selected=" + probes.SelectedWeapon)
            + " cameraEnabled=" + (input.PlayerCamera == null ? "none" : input.PlayerCamera.enabled.ToString())
            + " cameraActive=" + (input.PlayerCamera == null ? "none" : input.PlayerCamera.gameObject.activeInHierarchy.ToString()));
        Check("PlayerWeapon present", input.PlayerWeapon != null);
        Check("active camera is not null", CameraManager.GetActiveCamera() != null);
        Vector3 position = input.PlayerTransform.position;
        Check("player position is finite", !float.IsNaN(position.x) && !float.IsNaN(position.y) && !float.IsNaN(position.z));
        Check("no exception logged", exceptions.Count == 0);

        if (IsRange())
        {
            Check("shooting range manager present", UnityEngine.Object.FindObjectOfType<ShootingRangeManager>() != null);
        }
        else
        {
            Check("tutorial manager present", UnityEngine.Object.FindObjectOfType<MainTutorial>() != null);
        }
        VerifyCameraFallbacks();
    }

    /// <summary>
    /// The camera call of the range (CameraManager.ActiveStaticCamera, from
    /// ShootingRangeManager.Start) and the one of the tutorial
    /// (CameraManager.DeactiveAll) used to throw as soon as one of the scene
    /// pieces was missing: no CameraManager, no SkyboxManager, no StaticPoint.
    /// Each case is forced here and has to pass with a warning only.
    /// </summary>
    static void VerifyCameraFallbacks()
    {
        GameObject point = null;
        try
        {
            point = GameObject.FindGameObjectWithTag("StaticPoint");
        }
        catch (UnityException)
        {
            point = null;
        }
        int before = exceptions.Count;
        if (point != null)
        {
            point.SetActive(false);
        }
        CameraManager.ActiveStaticCamera();
        Check("camera without StaticPoint does not throw", exceptions.Count == before);
        if (point != null)
        {
            point.SetActive(true);
        }

        before = exceptions.Count;
        SetStaticField(typeof(SkyboxManager), "instance", null);
        CameraManager.DeactiveAll();
        CameraManager.ActiveStaticCamera();
        Check("camera without SkyboxManager does not throw", exceptions.Count == before);

        before = exceptions.Count;
        SetStaticField(typeof(CameraManager), "instance", null);
        CameraManager.ActiveStaticCamera();
        CameraManager.DeactiveAll();
        Check("active camera without CameraManager is null, not a throw", exceptions.Count == before && CameraManager.GetActiveCamera() != null);
        CameraManager found = UnityEngine.Object.FindObjectOfType<CameraManager>();
        SetStaticField(typeof(CameraManager), "instance", found);
        SkyboxManager skybox = UnityEngine.Object.FindObjectOfType<SkyboxManager>();
        SetStaticField(typeof(SkyboxManager), "instance", skybox);
        CameraManager.DeactiveAll();
        Check("camera still works after the forced failures", CameraManager.GetActiveCamera() != null);
    }

    static void SetStaticField(Type type, string field, object value)
    {
        FieldInfo info = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (info == null)
        {
            Fail("field " + type.Name + "." + field + " found", "reflection returned null");
            return;
        }
        info.SetValue(null, value);
    }

    static void VerifyInput()
    {
        PlayerInput input = PlayerInput.instance;
        // PlayerInput.UpdateMove normalises the axis every frame, so the check is
        // "the value arrived", not "the value is exactly 1".
        Check("input axis reached PlayerInput", input != null && input.MoveAxis.y > 0.5f);
        Check("input axis reached the controller", input != null && input.FPController != null && input.FPController.OnValue_InputMoveVector.y > 0.5f);
        Check("no exception logged while driving the input", exceptions.Count == 0);
    }

    // ------------------------------------------------------ stage 3: shooting

    // The shooting stage drives the two public calls a touch button drives
    // (InputManager.SetButtonDown / SetButtonUp) and then reads the real result
    // out of the scene: target HP for the range, TutorialTarget callbacks for
    // the tutorial. Nothing is simulated: this is the shipped FireData path,
    // including the camera gate and the send to the target.
    //
    // Environment:
    //   BS505_OFFLINE_SHOTS=n     how many shots at the range (default 1)
    //   BS505_OFFLINE_AIM=sky     one shot straight up: nothing may be damaged
    //   BS505_OFFLINE_FORCE_AUTH=1  force the live-room predicate only, without
    //                             any connection, to prove the local damage
    //                             branch is skipped when a server owns damage
    const double ShotPressSeconds = 0.05;
    const double ShotMeasureSeconds = 0.25;

    static string aimMode = "target";
    static int shotsRequested = 1;
    static int shotIndex;
    static int shotHits;
    static int localDamageCalls;
    static double nextShot;
    static int shotPhase;
    static double shotPhaseStart;
    static string lastShotLine;
    static long clientLogOffset;
    static int windowFired;
    static int windowHits;
    static int windowDeliveries;
    static int windowGateTrue;
    static int windowMin;
    static int windowMax;
    static string windowMembers = "";
    static int totalFired;
    static int totalHits;
    static int totalDeliveries;
    static List<ShootingRangeTarget> rangeTargets;
    static MainTutorial tutorial;
    static TutorialTarget[] tutorialTargets;
    static string aimedName = "none";
    static Vector3 aimPoint;
    static float aimDistance;
    static Vector3 aimDirection;
    static Transform aimRoot;
    static bool reaimPending;
    static int tutorialChosen = -1;
    static Dictionary<int, int> hpBefore;
    static bool tutorialPrepared;
    static bool tutorialAllDown;
    static int tutorialDownCount;
    static double tutorialWaitSince;
    static double tutorialWhyAt;
    static bool shotsStarted;
    static bool walkDone;
    static bool walkReached6;
    static bool walkLineDone;
    static int walkLineStep;
    static double walkLineAt;
    static int walkClimb;
    static double walkClimbAt;
    static int walkIndex;
    static int walkJumps;
    static int walkStuck;
    static double walkStuckAt;
    static double walkNextJump;
    static double walkStepStart;
    static double walkLogAt;
    static Vector3 walkLastPos;
    static List<TutorialTrigger> walkZones;
    static List<string> walkSteps;
    static int tailPhase;
    static double tailAt;
    static bool forcedAuthority;
    static NetClient.State savedState;
    static bool savedLocalSession;
    static int savedRoomId;

    static PlayerWeapons.PlayerWeaponData SelectedWeapon(PlayerWeapons weapons)
    {
        if (weapons == null)
        {
            return null;
        }
        switch (weapons.SelectedWeapon)
        {
        case WeaponType.Rifle:
            return weapons.RifleData;
        case WeaponType.Pistol:
            return weapons.PistolData;
        default:
            return weapons.KnifeData;
        }
    }

    static void BeginShots()
    {
        string mode = Environment.GetEnvironmentVariable("BS505_OFFLINE_AIM");
        aimMode = string.IsNullOrEmpty(mode) ? "target" : mode.Trim().ToLowerInvariant();
        shotsRequested = 1;
        int parsed;
        string count = Environment.GetEnvironmentVariable("BS505_OFFLINE_SHOTS");
        if (!string.IsNullOrEmpty(count) && int.TryParse(count, out parsed) && parsed > 0)
        {
            shotsRequested = parsed;
        }
        if (aimMode == "sky")
        {
            // One shot: a miss must not damage anything.
            shotsRequested = 1;
        }
        if (!IsRange())
        {
            // Press one arms the tutorial targets, then one press per target
            // (Target1, Target2, Target3) with a few retries allowed for spread.
            shotsRequested = 12;
        }

        NetClient net = NetClient.Instance;
        forcedAuthority = Environment.GetEnvironmentVariable("BS505_OFFLINE_FORCE_AUTH") == "1";
        if (forcedAuthority && net != null)
        {
            // Gate test only: pretend a room owns the match so the local damage
            // branch has to be skipped. No connection, no packet, no fake health.
            savedState = net.CurrentState;
            savedLocalSession = net.LocalSession;
            savedRoomId = net.RoomId;
            typeof(NetClient).GetProperty("CurrentState").GetSetMethod(true).Invoke(net, new object[] { NetClient.State.Ready });
            typeof(NetClient).GetProperty("LocalSession").GetSetMethod(true).Invoke(net, new object[] { false });
            net.RoomId = 7;
            Debug.Log("[OFFSCENE] forced authority: predicate only, no live room, no transport");
        }
        Check("authority matches this run", net != null && net.IsAuthoritative == forcedAuthority);

        PlayerInput input = PlayerInput.instance;
        PlayerWeapons weapons = (input == null) ? null : input.PlayerWeapon;
        Check("weapon owner present for the shots", weapons != null);
        if (weapons == null)
        {
            shotsRequested = 0;
            return;
        }
        PlayerWeapons.PlayerWeaponData weapon = SelectedWeapon(weapons);
        Debug.Log("[OFFSCENE] shots=" + shotsRequested + " aim=" + aimMode + " selected=" + weapons.SelectedWeapon
            + " weapon=" + (int)weapon.ID + " body=" + (int)weapon.BodyDamage + " fireRate=" + (float)weapon.FireRate
            + " ammo=" + (int)weapon.Ammo + "/" + (int)weapon.AmmoMax + " wielded=" + weapons.Wielded
            + " authoritative=" + net.IsAuthoritative + " forced=" + forcedAuthority);

        if (IsRange())
        {
            ShootingRangeFreeFire freeFire = UnityEngine.Object.FindObjectOfType<ShootingRangeFreeFire>();
            rangeTargets = (freeFire == null) ? new List<ShootingRangeTarget>() : freeFire.Targets;
            int active = 0;
            int alive = 0;
            for (int i = 0; i < rangeTargets.Count; i++)
            {
                if (rangeTargets[i] == null)
                {
                    continue;
                }
                if (rangeTargets[i].GetActive())
                {
                    active++;
                }
                if (rangeTargets[i].Health > 0)
                {
                    alive++;
                }
            }
            Debug.Log("[OFFSCENE] range targets=" + rangeTargets.Count + " active=" + active + " alive=" + alive);
            if (aimMode != "sky")
            {
                Check("shooting range has an activated target", active > 0);
            }
        }
        else
        {
            tutorial = UnityEngine.Object.FindObjectOfType<MainTutorial>();
            Check("tutorial manager present for the shots", tutorial != null);
            if (tutorial != null)
            {
                tutorialTargets = new TutorialTarget[] { tutorial.Target1, tutorial.Target2, tutorial.Target3 };
            }
        }
        hpBefore = new Dictionary<int, int>();
        nextShot = 0.0;
        shotPhase = 0;
        tutorialChosen = -1;
        tutorialAllDown = false;
        tutorialDownCount = 0;
        tutorialWaitSince = 0.0;
        tutorialWhyAt = 0.0;
        totalFired = 0;
        totalHits = 0;
        totalDeliveries = 0;
    }

    static void TickShots(double now)
    {
        if (!IsRange() && !tutorialPrepared)
        {
            // The tutorial reaches its target step only after the player picks
            // up the rifle, which is what Tutorial06 does for real.
            tutorialPrepared = true;
            if (walkReached6)
            {
                // The walk into the tutorial's own trigger zone ran
                // Tutorial06 through its UnityEvent: nothing is called by
                // hand here.
                Debug.Log("[OFFSCENE] rifle step already opened by the course trigger, waiting for its reload timer");
                nextShot = now + 3.8;
                return;
            }
            Fail("tutorial rifle step opened by walking into its trigger", "trigger Tutorial06 never fired");
            // No reflection fallback: the course itself has to reach the zone.
            shotIndex = shotsRequested;
            stage = 4;
            stageStart = now;
            return;
        }

        switch (shotPhase)
        {
        case 0:
            if (shotIndex >= shotsRequested || (!IsRange() && tutorialAllDown))
            {
                stage = 4;
                stageStart = now;
                return;
            }
            if (now < nextShot)
            {
                return;
            }
            BeginShot(now);
            return;
        case 1:
            if (now - shotPhaseStart < 0.15)
            {
                return;
            }
            if (reaimPending)
            {
                // The camera position follows the player one LateUpdate later,
                // so the aim is refreshed from where the eye really is now.
                reaimPending = false;
                RefreshAim();
                shotPhaseStart = now;
                return;
            }
            DescribeAim();
            if (aimRoot != null && !LineOfSight(aimRoot))
            {
                // The harness does not walk the level: if the scene hides the
                // target from where the player stands, that is reported as is.
                Fail("shot " + (shotIndex + 1) + " has the target in sight", "blocked: " + ProbeAim());
                shotIndex++;
                shotPhase = 0;
                nextShot = now + 0.2;
                return;
            }
            InputManager.SetButtonDown("Fire");
            shotPhase = 2;
            shotPhaseStart = now;
            return;
        case 2:
            if (now - shotPhaseStart < ShotPressSeconds)
            {
                return;
            }
            InputManager.SetButtonUp("Fire");
            shotPhase = 3;
            shotPhaseStart = now;
            return;
        default:
            if (now - shotPhaseStart < ShotMeasureSeconds)
            {
                return;
            }
            MeasureShot();
            shotPhase = 0;
            return;
        }
    }

    static void BeginShot(double now)
    {
        PlayerInput input = PlayerInput.instance;
        PlayerWeapons weapons = (input == null) ? null : input.PlayerWeapon;
        PlayerWeapons.PlayerWeaponData weapon = SelectedWeapon(weapons);
        StartLogWindow();
        hpBefore.Clear();
        aimRoot = null;
        reaimPending = false;
        aimedName = "none";
        string probe = "none";
        if (IsRange())
        {
            int healed = 0;
            for (int i = 0; i < rangeTargets.Count; i++)
            {
                ShootingRangeTarget target = rangeTargets[i];
                if (target == null)
                {
                    continue;
                }
                // Setup only: a target that dies inside the window is reset by
                // the range (ShootingRangeTarget.SetActive -> Health = 100), and
                // the measured damage would be clamped. Full health keeps one
                // press a clean measurement of what the weapon really did.
                if (target.Health != 100)
                {
                    target.Health = 100;
                    healed++;
                }
                hpBefore[target.GetInstanceID()] = target.Health;
            }
            if (healed > 0)
            {
                Debug.Log("[OFFSCENE] setup: " + healed + " target(s) restored to 100 hp");
            }
            if (aimMode == "sky")
            {
                aimedName = "sky";
                AimCamera(input.PlayerCamera.transform.position + Vector3.up * 30f);
            }
            else
            {
                ShootingRangeTarget target = ClosestVisibleTarget();
                if (target == null)
                {
                    Fail("shot " + (shotIndex + 1) + " has a target", "no active target left in the range");
                    shotIndex++;
                    nextShot = now + 0.2;
                    return;
                }
                aimedName = target.name;
                aimRoot = target.transform;
                aimPoint = TargetPoint(target.transform);
                Vector3 eye = input.PlayerCamera.transform.position;
                aimDistance = Vector3.Distance(eye, aimPoint);
                aimDirection = (aimPoint - eye).normalized;
                AimCamera(aimPoint);
                probe = ProbeAim();
            }
        }
        else if (shotIndex > 0 && tutorialTargets != null)
        {
            if (tutorialChosen < 0 && !ChooseTutorialTarget())
            {
                // No teleport and no manual activation: the tutorial itself
                // turns targets on and advances them. Wait for the next active
                // target to be in sight from where the player really stands.
                if (tutorialWaitSince == 0.0)
                {
                    tutorialWaitSince = now;
                }
                double waited = now - tutorialWaitSince;
                if (waited < 0.7)
                {
                    Debug.Log("[OFFSCENE] waiting for the next active tutorial target in view, at "
                        + input.PlayerTransform.position.ToString("F1"));
                }
                if (waited > 15.0)
                {
                    Fail("tutorial target to shoot appears in view",
                        "no active target visible after " + waited.ToString("F1") + "s at " + input.PlayerTransform.position.ToString("F1"));
                    shotIndex = shotsRequested;
                    return;
                }
                nextShot = now + 0.4;
                shotPhase = 0;
                return;
            }
            tutorialWaitSince = 0.0;
            TutorialTarget chosen = (tutorialChosen < 0) ? null : tutorialTargets[tutorialChosen];
            if (chosen == null)
            {
                shotPhase = 1;
                shotPhaseStart = now;
                return;
            }
            aimedName = chosen.name;
            aimRoot = chosen.transform;
            aimPoint = TargetPoint(chosen.transform);
            Vector3 eye = input.PlayerCamera.transform.position;
            aimDistance = Vector3.Distance(eye, aimPoint);
            aimDirection = (aimPoint - eye).normalized;
            AimCamera(aimPoint);
            probe = ProbeAim();
        }
        else
        {
            aimedName = "arming-press";
        }

        Debug.Log("[OFFSCENE] shot " + (shotIndex + 1) + "/" + shotsRequested + " aim=" + aimedName
            + " weapon=" + (weapon == null ? "none" : ((int)weapon.ID).ToString())
            + " body=" + (weapon == null ? 0 : (int)weapon.BodyDamage)
            + " ammo=" + (weapon == null ? 0 : (int)weapon.Ammo)
            + " state=" + (weapons == null ? "none" : "enabled=" + weapons.enabled + " wielded=" + weapons.Wielded
                + " canFire=" + weapons.CanFire + " lastFire=" + (weapon == null ? 0f : weapon.LastFire).ToString("F2")
                + " time=" + Time.time.ToString("F2") + " camEnabled=" + (input.PlayerCamera == null ? "none" : input.PlayerCamera.enabled.ToString()))
            + " target1=" + (tutorialTargets == null || tutorialTargets[0] == null ? "n/a" : tutorialTargets[0].GetActive().ToString())
            + " chosen=" + tutorialChosen
            + " probe=" + probe
            + " authoritative=" + (NetClient.Instance != null && NetClient.Instance.IsAuthoritative));
        shotPhase = 1;
        shotPhaseStart = now;
    }

    static void MeasureShot()
    {
        PlayerInput input = PlayerInput.instance;
        PlayerWeapons weapons = (input == null) ? null : input.PlayerWeapon;
        PlayerWeapons.PlayerWeaponData weapon = SelectedWeapon(weapons);
        // The shot chain logs through VlalLog into the client's own file; the
        // window of this shot is everything written since the button went down.
        ReadLogWindow();
        bool shotLogged = lastShotLine != null;
        bool gate = shotLogged && lastShotLine.Contains("gate=True");
        string number = (shotIndex + 1).ToString();
        bool authoritative = NetClient.Instance != null && NetClient.Instance.IsAuthoritative;
        totalFired += windowFired;
        totalHits += windowHits;
        totalDeliveries += windowDeliveries;

        if (IsRange())
        {
            string hitName = "none";
            int damage = 0;
            int grew = 0;
            for (int i = 0; i < rangeTargets.Count; i++)
            {
                ShootingRangeTarget target = rangeTargets[i];
                if (target == null)
                {
                    continue;
                }
                int id = target.GetInstanceID();
                int oldHealth = hpBefore.ContainsKey(id) ? hpBefore[id] : target.Health;
                int newHealth = target.Health;
                if (newHealth < oldHealth)
                {
                    hitName = target.name;
                    damage += oldHealth - newHealth;
                }
                else if (newHealth > oldHealth)
                {
                    grew++;
                }
            }
            Debug.Log("[OFFSCENE] shot " + number + "/" + shotsRequested + " aim=" + aimedName
                + " bullets=" + windowFired + " hits=" + windowHits + " deliveries=" + windowDeliveries
                + " members=" + (windowMembers.Length == 0 ? "none" : windowMembers)
                + " gate=" + (windowGateTrue > 0) + " hpDamage=" + damage + " target=" + hitName
                + " expect=" + windowMin + ".." + windowMax + " grew=" + grew
                + " authoritative=" + authoritative + " localDamageTotal=" + localDamageCalls);

            if (aimMode == "sky")
            {
                Check("shot " + number + " straight up hit nothing", windowHits == 0);
                Check("shot " + number + " straight up changed no target hp", damage == 0);
                Check("shot " + number + " still ran the shot chain", windowFired >= 1);
            }
            else if (authoritative)
            {
                // A live room owns damage: the chain runs, the local delivery
                // must not happen, and no hp may change on the client.
                Check("shot " + number + " ran the shot chain", windowFired >= 1);
                Check("shot " + number + " hit geometry", windowHits >= 1);
                Check("shot " + number + " delivered no local damage", windowDeliveries == 0 && localDamageCalls == 0);
                Check("shot " + number + " changed no target hp while a server owns damage", damage == 0);
            }
            else
            {
                Check("shot " + number + " ran the shot chain", windowFired >= 1);
                Check("shot " + number + " hit a target", windowHits >= 1);
                Check("shot " + number + " delivered local damage for every hit", windowHits >= 1 && windowDeliveries == windowHits);
                Check("shot " + number + " hp damage " + damage + " in " + windowMin + ".." + windowMax,
                    windowHits >= 1 && damage >= windowMin && damage <= windowMax);
                if (windowHits >= 1)
                {
                    shotHits += windowHits;
                }
            }
        }
        else if (shotIndex == 0)
        {
            Debug.Log("[OFFSCENE] press " + number + " armed the tutorial: target1="
                + (tutorialTargets == null || tutorialTargets[0] == null ? "n/a" : tutorialTargets[0].GetActive().ToString())
                + " gate=" + gate + " shotLog=" + (shotLogged ? "yes" : "no"));
        }
        else
        {
            if (aimRoot != null)
            {
                Check("tutorial shot " + number + " delivered local damage", windowDeliveries >= 1);
            }
            Debug.Log("[OFFSCENE] shot " + number + "/" + shotsRequested + " aim=" + aimedName
                + " gate=" + (windowGateTrue > 0) + " bullets=" + windowFired + " hits=" + windowHits
                + " deliveries=" + windowDeliveries + " target1Active="
                + (tutorialTargets == null || tutorialTargets[0] == null ? "n/a" : tutorialTargets[0].GetActive().ToString())
                + " target2Active="
                + (tutorialTargets == null || tutorialTargets[1] == null ? "n/a" : tutorialTargets[1].GetActive().ToString())
                + " target3Active="
                + (tutorialTargets == null || tutorialTargets[2] == null ? "n/a" : tutorialTargets[2].GetActive().ToString())
                + " authoritative=" + authoritative + " localDamage=" + localDamageCalls);
            if (windowDeliveries >= 1 && tutorialChosen >= 0 && tutorialTargets != null
                && tutorialTargets[tutorialChosen] != null && !tutorialTargets[tutorialChosen].GetActive())
            {
                int down = tutorialChosen;
                Check("tutorial target " + (down + 1) + " went down", true);
                Debug.Log("[OFFSCENE] TutorialTarget down #" + (down + 1) + " at "
                    + Time.time.ToString("F2") + "s, ui " + UiFlags());
                tutorialDownCount++;
                tutorialChosen = -1;
            }
        }
        if (!IsRange() && tutorialTargets != null && tutorialTargets.Length >= 3 && tutorialDownCount > 0)
        {
            tutorialAllDown = tutorialTargets[0] != null && tutorialTargets[1] != null && tutorialTargets[2] != null
                && !tutorialTargets[0].GetActive() && !tutorialTargets[1].GetActive() && !tutorialTargets[2].GetActive();
        }

        shotIndex++;
        if (tutorialTargets != null && !IsRange())
        {
            nextShot = EditorApplication.timeSinceStartup + 1.0;
        }
        else
        {
            double gap = 0.35;
            if (weapon != null && (float)weapon.FireRate + 0.15 > gap)
            {
                gap = (float)weapon.FireRate + 0.15;
            }
            nextShot = EditorApplication.timeSinceStartup + gap;
        }
    }

    static void VerifyShots()
    {
        if (!IsRange())
        {
            bool haveTargets = tutorialTargets != null && tutorialTargets.Length >= 3
                && tutorialTargets[0] != null && tutorialTargets[1] != null && tutorialTargets[2] != null;
            bool t1 = haveTargets && tutorialTargets[0].GetActive();
            bool t2 = haveTargets && tutorialTargets[1].GetActive();
            bool t3 = haveTargets && tutorialTargets[2].GetActive();
            bool down = haveTargets && !t1 && !t2 && !t3;
            Debug.Log("[OFFSCENE] tutorial result: target1Active=" + t1 + " target2Active=" + t2
                + " target3Active=" + t3 + " down=" + tutorialDownCount
                + " localDamage=" + localDamageCalls);
            Check("tutorial target went down", down);
            Check("tutorial targets went down one by one in order", tutorialDownCount == 3);
            Check("tutorial delivered local damage for each target", localDamageCalls >= 3);
        }
        if (IsRange() && aimMode != "sky" && !forcedAuthority)
        {
            int want = Mathf.CeilToInt(totalFired * 0.8f);
            Check("bullets that hit: " + totalHits + "/" + totalFired + " >= 80%", totalFired > 0 && totalHits >= want);
            Check("every hit was delivered locally: " + totalDeliveries + "/" + totalHits,
                totalHits > 0 && totalDeliveries == totalHits);
            Debug.Log("[OFFSCENE] shots requested=" + shotsRequested + " presses=" + shotIndex
                + " bullets=" + totalFired + " hits=" + totalHits + " deliveries=" + totalDeliveries
                + " localDamage=" + localDamageCalls);
        }
        else
        {
            Debug.Log("[OFFSCENE] shots requested=" + shotsRequested + " done=" + shotIndex + " hits=" + shotHits
                + " localDamage=" + localDamageCalls);
        }
        NetClient net = NetClient.Instance;
        if (forcedAuthority && net != null)
        {
            typeof(NetClient).GetProperty("CurrentState").GetSetMethod(true).Invoke(net, new object[] { savedState });
            typeof(NetClient).GetProperty("LocalSession").GetSetMethod(true).Invoke(net, new object[] { savedLocalSession });
            net.RoomId = savedRoomId;
            Debug.Log("[OFFSCENE] authority restored: authoritative=" + net.IsAuthoritative + " local=" + net.LocalSession);
        }
        Check("no exception logged while shooting", exceptions.Count == 0);
    }

    static bool LineOfSight(Transform root)
    {
        PlayerInput input = PlayerInput.instance;
        if (input == null || input.PlayerCamera == null)
        {
            return false;
        }
        Vector3 origin = input.PlayerCamera.transform.position;
        Ray ray = new Ray(origin, (aimPoint - origin).normalized);
        RaycastHit hit;
        if (!Physics.Raycast(ray, out hit, aimDistance + 1f, input.PlayerWeapon.FireLayers))
        {
            return false;
        }
        return hit.transform == root || hit.transform.IsChildOf(root);
    }

    /// <summary>
    /// Picks the tutorial target the player can really see from where he stands
    /// (the corridor hides some of them), preferring one the tutorial already
    /// activated. An inactive but visible one is activated with the same public
    /// call MainTutorial uses (TutorialTarget.SetActive(true)).
    /// </summary>
    static bool ChooseTutorialTarget()
    {
        if (tutorialTargets == null)
        {
            return false;
        }
        // Only a target the tutorial itself activated may be shot. Turning an
        // inactive target on here would skip MainTutorial's own step logic.
        for (int i = 0; i < tutorialTargets.Length; i++)
        {
            TutorialTarget target = tutorialTargets[i];
            if (target == null || !target.GetActive())
            {
                continue;
            }
            if (!VisibleFromCamera(target.transform))
            {
                if (Time.time >= tutorialWhyAt)
                {
                    tutorialWhyAt = Time.time + 2.0;
                    PlayerInput input = PlayerInput.instance;
                    Vector3 eye = input.PlayerCamera.transform.position;
                    Vector3 point = TargetPoint(target.transform);
                    Ray ray = new Ray(eye, (point - eye).normalized);
                    RaycastHit hit;
                    string blocker = "none";
                    if (Physics.Raycast(ray, out hit, Vector3.Distance(eye, point) + 0.5f, input.PlayerWeapon.FireLayers))
                    {
                        blocker = hit.collider.name + "@" + hit.distance.ToString("F2") + " tag=" + hit.collider.tag
                            + " layer=" + hit.collider.gameObject.layer + " bounds=" + hit.collider.bounds.center.ToString("F1");
                    }
                    Debug.Log("[OFFSCENE] target " + (i + 1) + " active but not visible from " + eye.ToString("F2")
                        + " point=" + point.ToString("F2") + " blocker=" + blocker);
                }
                continue;
            }
            tutorialChosen = i;
            Debug.Log("[OFFSCENE] shooting active tutorial target " + (i + 1) + " (" + target.name + ")");
            return true;
        }
        return false;
    }

    static bool VisibleFromCamera(Transform root)
    {
        PlayerInput input = PlayerInput.instance;
        if (input == null || input.PlayerCamera == null || input.PlayerWeapon == null)
        {
            return false;
        }
        Vector3 point = TargetPoint(root);
        Vector3 origin = input.PlayerCamera.transform.position;
        Ray ray = new Ray(origin, (point - origin).normalized);
        RaycastHit hit;
        float distance = Vector3.Distance(origin, point);
        if (!Physics.Raycast(ray, out hit, distance + 0.5f, input.PlayerWeapon.FireLayers))
        {
            return false;
        }
        return hit.transform == root || hit.transform.IsChildOf(root);
    }

    static void RefreshAim()
    {
        PlayerInput input = PlayerInput.instance;
        if (input == null || input.PlayerCamera == null)
        {
            return;
        }
        Vector3 eye = input.PlayerCamera.transform.position;
        aimDistance = Vector3.Distance(eye, aimPoint);
        aimDirection = (aimPoint - eye).normalized;
        AimCamera(aimPoint);
    }

    static void DescribeAim()
    {
        PlayerInput input = PlayerInput.instance;
        PlayerWeapons weapons = (input == null) ? null : input.PlayerWeapon;
        Camera shotCamera = (weapons == null) ? null : weapons.PlayerCamera;
        if (input == null || shotCamera == null)
        {
            Debug.Log("[OFFSCENE] aim state: no shot camera");
            return;
        }
        Vector3 forward = shotCamera.transform.forward;
        float dot = Vector3.Dot(forward, aimDirection);
        Debug.Log("[OFFSCENE] aim state camera=" + shotCamera.name
            + " sameAsPlayerCamera=" + (shotCamera == input.PlayerCamera)
            + " sameTransform=" + (shotCamera.transform == input.FPCamera.Transform)
            + " pos=" + shotCamera.transform.position.ToString("F2")
            + " forward=" + forward.ToString("F3")
            + " wanted=" + aimDirection.ToString("F3")
            + " dot=" + dot.ToString("F3")
            + " distance=" + aimDistance.ToString("F2")
            + " weaponDistance=" + (weapons == null ? 0f : (float)SelectedWeapon(weapons).Distance)
            + " probe=" + ProbeAim());
    }

    // ------------------------------------------------------- client log window

    static string ClientLogPath()
    {
        return Path.Combine(Application.persistentDataPath, "vlal-log.txt");
    }

    static void StartLogWindow()
    {
        string path = ClientLogPath();
        clientLogOffset = File.Exists(path) ? new FileInfo(path).Length : 0L;
        lastShotLine = null;
        windowFired = 0;
        windowHits = 0;
        windowDeliveries = 0;
        windowGateTrue = 0;
        windowMin = 0;
        windowMax = 0;
        windowMembers = "";
    }

    /// <summary>
    /// Reads what the client wrote to its own log since the last call and keeps
    /// the shot lines plus the count of real local damage deliveries.
    /// </summary>
    static void ReadLogWindow()
    {
        string path = ClientLogPath();
        if (!File.Exists(path))
        {
            return;
        }
        string text;
        using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (stream.Length <= clientLogOffset)
            {
                return;
            }
            stream.Seek(clientLogOffset, SeekOrigin.Begin);
            byte[] buffer = new byte[stream.Length - clientLogOffset];
            int read = stream.Read(buffer, 0, buffer.Length);
            clientLogOffset = stream.Position;
            text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        PlayerInput input = PlayerInput.instance;
        PlayerWeapons.PlayerWeaponData weapon = (input == null) ? null : SelectedWeapon(input.PlayerWeapon);
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.IndexOf("[Shot]", StringComparison.Ordinal) < 0)
            {
                continue;
            }
            if (line.IndexOf("fireData", StringComparison.Ordinal) >= 0)
            {
                windowFired++;
                if (line.IndexOf("gate=True", StringComparison.Ordinal) >= 0)
                {
                    windowGateTrue++;
                }
                if (line.IndexOf("tag=DamageObject", StringComparison.Ordinal) >= 0)
                {
                    windowHits++;
                }
                if (lastShotLine == null)
                {
                    lastShotLine = line.Trim();
                }
                continue;
            }
            if (line.IndexOf("local damage", StringComparison.Ordinal) >= 0)
            {
                // Written right before SendMessage("Damage") on the target, so
                // this count is the number of real local deliveries and it must
                // stay 0 while a live room owns damage.
                localDamageCalls++;
                windowDeliveries++;
                AddMemberRange(weapon, MemberOf(line));
            }
        }
    }

    /// <summary>Collider (body part) name written by PlayerWeapons.LogLocalDamage.</summary>
    static string MemberOf(string line)
    {
        int at = line.IndexOf("target=", StringComparison.Ordinal);
        if (at < 0)
        {
            return "";
        }
        at += 7;
        int end = line.IndexOf(' ', at);
        return (end < 0) ? line.Substring(at) : line.Substring(at, end - at);
    }

    /// <summary>
    /// Expected damage of one delivered hit. The target recomputes it from the
    /// body part (ShootingRangeTargetDamage -> WeaponManager.GetMemberDamage),
    /// so the body part from the log gives the documented range.
    /// </summary>
    static void AddMemberRange(PlayerWeapons.PlayerWeaponData weapon, string member)
    {
        if (weapon == null)
        {
            return;
        }
        int damage;
        int spread;
        switch (member)
        {
        case "Face":
            damage = (int)weapon.FaceDamage;
            spread = 5;
            break;
        case "Hands":
            damage = (int)weapon.HandDamage;
            spread = 3;
            break;
        case "Legs":
            damage = (int)weapon.LegDamage;
            spread = 2;
            break;
        default:
            damage = (int)weapon.BodyDamage;
            spread = 4;
            break;
        }
        if (damage == 100 || damage == 0)
        {
            spread = 0;
        }
        windowMin += damage - spread;
        windowMax += damage + spread;
        windowMembers += (windowMembers.Length == 0 ? "" : "+") + (member.Length == 0 ? "?" : member);
    }

    // ---------------------------------------------------------------- aiming

    static void AimCamera(Vector3 point)
    {
        PlayerInput input = PlayerInput.instance;
        if (input == null || input.FPCamera == null || input.PlayerCamera == null)
        {
            return;
        }
        Vector3 origin = input.PlayerCamera.transform.position;
        Vector3 direction = point - origin;
        if (direction.sqrMagnitude < 0.0001f)
        {
            return;
        }
        direction.Normalize();
        // vp_FPCamera composes yaw around up first, then -pitch around left,
        // so a positive pitch looks down. Yaw must be set first: its setter
        // clears the scene initial rotation.
        input.FPCamera.Yaw = Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
        input.FPCamera.Pitch = -Mathf.Asin(Mathf.Clamp(direction.y, -1f, 1f)) * Mathf.Rad2Deg;
    }

    static string ProbeAim()
    {
        PlayerInput input = PlayerInput.instance;
        if (input == null || input.PlayerCamera == null || input.PlayerWeapon == null)
        {
            return "no-camera";
        }
        Ray ray = input.PlayerCamera.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
        RaycastHit hit;
        if (!Physics.Raycast(ray, out hit, 300f, input.PlayerWeapon.FireLayers))
        {
            return "nothing";
        }
        return hit.transform.name + "@" + hit.distance.ToString("F2") + " tag=" + hit.transform.tag;
    }

    static Vector3 TargetPoint(Transform root)
    {
        ShootingRangeTargetDamage[] parts = root.GetComponentsInChildren<ShootingRangeTargetDamage>(true);
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == null || parts[i].Member != PlayerSkinMember.Body)
            {
                continue;
            }
            Collider body = parts[i].GetComponent<Collider>();
            if (body != null)
            {
                return body.bounds.center;
            }
        }
        // Tutorial targets are hit through a trigger box (tag DamageObject),
        // so a trigger collider is their body too.
        Collider[] colliders = root.GetComponentsInChildren<Collider>(true);
        for (int i = 0; i < colliders.Length; i++)
        {
            if (colliders[i] != null && colliders[i].enabled)
            {
                return colliders[i].bounds.center;
            }
        }
        return root.position;
    }

    /// <summary>
    /// Closest active target that the camera can really see. The range hides
    /// part of its targets behind cover and activates a random five, so taking
    /// the closest one blindly can mean shooting a wall; a real player shoots
    /// what is in front of him. Falls back to the closest active target so a
    /// fully covered range is still reported instead of silently skipped.
    /// </summary>
    static ShootingRangeTarget ClosestVisibleTarget()
    {
        PlayerInput input = PlayerInput.instance;
        Vector3 origin = (input != null && input.PlayerCamera != null) ? input.PlayerCamera.transform.position : Vector3.zero;
        ShootingRangeTarget bestVisible = null;
        float bestVisibleDistance = float.MaxValue;
        ShootingRangeTarget best = null;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < rangeTargets.Count; i++)
        {
            ShootingRangeTarget target = rangeTargets[i];
            if (target == null || !target.GetActive() || target.Health <= 0)
            {
                continue;
            }
            float distance = Vector3.Distance(origin, TargetPoint(target.transform));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = target;
            }
            if (distance < bestVisibleDistance && VisibleFromCamera(target.transform))
            {
                bestVisibleDistance = distance;
                bestVisible = target;
            }
        }
        return (bestVisible != null) ? bestVisible : best;
    }

    // ------------------------------------------------- tutorial course walk

    // The tutorial steps 02..06 are not called by code: the level has five
    // TutorialTrigger zones, and each UnityEvent fires one step when the player
    // walks in (TutorialTrigger.OnTriggerEnter, tag "Player"). The harness
    // therefore walks the course for real: it aims the camera at the next zone,
    // holds the movement axis and presses jump when the geometry stops it.
    // Nothing is repositioned, nothing is invoked by hand.
    const float WalkNearMetres = 0.0f;

    static void BeginWalk(double now)
    {
        tutorial = UnityEngine.Object.FindObjectOfType<MainTutorial>();
        Check("tutorial manager present for the walk", tutorial != null);
        TutorialTrigger[] found = UnityEngine.Object.FindObjectsOfType<TutorialTrigger>();
        walkZones = new List<TutorialTrigger>();
        walkSteps = new List<string>();
        for (int i = 0; i < found.Length; i++)
        {
            TutorialTrigger zone = found[i];
            if (zone == null)
            {
                continue;
            }
            string step = (zone.Callback == null) ? "" : zone.Callback.GetPersistentMethodName(0);
            if (string.IsNullOrEmpty(step) || !step.StartsWith("Tutorial0", StringComparison.Ordinal) || step == "Tutorial01")
            {
                continue;
            }
            // Keep the course order: the method each zone calls *is* the order.
            int at = walkSteps.Count;
            for (int j = 0; j < walkSteps.Count; j++)
            {
                if (string.CompareOrdinal(walkSteps[j], step) > 0)
                {
                    at = j;
                    break;
                }
            }
            walkSteps.Insert(at, step);
            walkZones.Insert(at, zone);
        }
        walkIndex = 0;
        walkJumps = 0;
        walkStuck = 0;
        walkClimb = 0;
        walkClimbAt = 0.0;
        walkStepStart = now;
        walkStuckAt = now;
        walkNextJump = 0.0;
        walkDone = false;
        walkReached6 = false;
        walkLineDone = false;
        walkLineStep = 0;
        walkLineAt = 0.0;
        PlayerInput input = PlayerInput.instance;
        walkLastPos = (input == null || input.PlayerTransform == null) ? Vector3.zero : input.PlayerTransform.position;
        string list = "";
        for (int i = 0; i < walkSteps.Count; i++)
        {
            list += (i == 0 ? "" : " -> ") + walkSteps[i] + "@" + walkZones[i].transform.position.ToString("F1");
        }
        Debug.Log("[OFFSCENE] course zones found=" + walkZones.Count + ": " + list + " player=" + walkLastPos.ToString("F1"));
        Check("tutorial course has all five trigger zones", walkZones.Count == 5);
        if (walkZones.Count == 0)
        {
            walkDone = true;
        }
    }

    static void TickWalk(double now)
    {
        PlayerInput input = PlayerInput.instance;
        if (input == null || input.PlayerTransform == null)
        {
            Fail("player is present for the walk", "no PlayerInput/PlayerTransform");
            walkDone = true;
            return;
        }
        if (walkIndex >= walkZones.Count)
        {
            Vector3 pos = input.PlayerTransform.position;
            if (walkReached6 && !walkLineDone)
            {
                // The invisible barrier at z 24..25 is on layer 23 (IgnoreFire):
                // it stops the body but not shots or sight, so the player shoots
                // the targets from the Tutorial06 trigger zone itself.
                walkLineDone = true;
                Debug.Log("[OFFSCENE] Tutorial06 zone passed, shooting from the zone, player="
                    + pos.ToString("F1") + " time=" + Time.time.ToString("F2"));
            }
            walkDone = true;
            InputManager.SetAxis("Vertical", 0f);
            Debug.Log("[OFFSCENE] course walk finished, zones=" + walkIndex + " jumps=" + walkJumps + " time=" + (now - walkStepStart).ToString("F1"));
            return;
        }
        TutorialTrigger zone = walkZones[walkIndex];
        string step = walkSteps[walkIndex];
        if (ZoneActivated(zone))
        {
            double took = now - walkStepStart;
            Debug.Log("[OFFSCENE] PASS " + step + " ran: walked into its zone at " + zone.transform.position.ToString("F1")
                + " in " + took.ToString("F1") + "s, ui " + UiFlags());
            passed++;
            if (step == "Tutorial06")
            {
                walkReached6 = true;
            }
            walkIndex++;
            walkStepStart = now;
            walkStuckAt = now;
            walkStuck = 0;
            walkClimb = 0;
            return;
        }
        Vector3 position = input.PlayerTransform.position;
        Vector3 target = zone.transform.position;
        if (step == "Tutorial05" && TickWalkClimb(now, input, position))
        {
            return;
        }
        // Aim level at the zone: movement follows the camera, and looking at the
        // floor would walk the player into it.
        AimCamera(new Vector3(target.x, position.y + 1.2f, target.z));
        InputManager.SetAxis("Vertical", 1f);
        if (now >= walkNextJump)
        {
            InputManager.SetButtonUp("Jump");
        }
        float moved = Vector3.Distance(position, walkLastPos);
        walkLastPos = position;
        if (moved > 0.02f)
        {
            walkStuckAt = now;
            walkStuck = 0;
        }
        else if (now - walkStuckAt > 0.5)
        {
            walkStuck++;
            if (walkStuck <= 6)
            {
                // Real jump input, the same call the touch button makes.
                InputManager.SetButtonDown("Jump");
                walkNextJump = now + 0.25;
                walkJumps++;
                Debug.Log("[OFFSCENE] " + step + ": blocked, jump #" + walkJumps + " at " + position.ToString("F1")
                    + " distance=" + Vector3.Distance(position, target).ToString("F1"));
            }
            walkStuckAt = now;
        }
        if (now - walkStepStart > 45.0)
        {
            Fail("tutorial step " + step + " was reached by walking", "stuck at " + position.ToString("F1")
                + " zone=" + target.ToString("F1") + " distance=" + Vector3.Distance(position, target).ToString("F1")
                + " jumps=" + walkJumps);
            walkDone = true;
            InputManager.SetAxis("Vertical", 0f);
            return;
        }
        if (now - walkStepStart > 8.0 && now >= walkLogAt)
        {
            walkLogAt = now + 4.0;
            Debug.Log("[OFFSCENE] " + step + " walking: player=" + position.ToString("F1") + " zone=" + target.ToString("F1")
                + " distance=" + Vector3.Distance(position, target).ToString("F1") + " jumps=" + walkJumps);
        }
    }

    /// <summary>
    /// The straight path from Tutorial04 to Tutorial05 is closed by the Wall
    /// (BoxCollider x 16..16.5, y -3..0, z 25..36); the level puts a Ladder
    /// with a ClimbSystem trigger at x ~15.7, z 27.5 and z 33.5. This walks to
    /// the ladder, lets the real ClimbSystem set Climb=true, looks up while
    /// holding the move axis (Climb switches the motor to free-fly), crosses
    /// over the wall and drops on the far side. Real input only.
    /// </summary>
    static bool TickWalkClimb(double now, PlayerInput input, Vector3 position)
    {
        const float LadderX = 15.7f;
        const float LadderZ = 33.5f;
        const float BaseX = 14.6f;
        if (walkClimb == 0)
        {
            walkClimb = 1;
            walkClimbAt = now;
            Debug.Log("[OFFSCENE] Tutorial04 ladder: wall blocks straight path, walking to base (" + BaseX + ", " + LadderZ
                + "), player=" + position.ToString("F1") + " time=" + Time.time.ToString("F2"));
        }
        if (walkClimb == 1)
        {
            AimCamera(new Vector3(BaseX, position.y + 1.2f, LadderZ));
            InputManager.SetAxis("Vertical", 1f);
            float flat = Vector2.Distance(new Vector2(position.x, position.z), new Vector2(BaseX, LadderZ));
            if (flat < 0.45f || (position.x > 14.8f && Mathf.Abs(position.z - LadderZ) < 0.4f))
            {
                walkClimb = 2;
                walkClimbAt = now;
                Debug.Log("[OFFSCENE] Tutorial04 ladder base reached at " + position.ToString("F1") + " time=" + Time.time.ToString("F2"));
            }
            else if (now - walkClimbAt > 10.0)
            {
                return FailWalkClimb("base", position, now);
            }
            return true;
        }
        if (walkClimb == 2)
        {
            AimCamera(new Vector3(LadderX, position.y + 1.2f, LadderZ));
            InputManager.SetAxis("Vertical", 1f);
            bool climbing = (bool)input.Climb;
            if (climbing)
            {
                walkClimb = 3;
                walkClimbAt = now;
                Debug.Log("[OFFSCENE] Tutorial04 ladder trigger entered: Climb=true at " + position.ToString("F1")
                    + " time=" + Time.time.ToString("F2"));
            }
            else if (now - walkClimbAt > 8.0)
            {
                return FailWalkClimb("trigger", position, now);
            }
            return true;
        }
        if (walkClimb == 3)
        {
            AimCamera(new Vector3(position.x + 0.05f, position.y + 5f, position.z));
            InputManager.SetAxis("Vertical", 1f);
            bool climbing = (bool)input.Climb;
            if (position.y >= 1.0f || !climbing)
            {
                Debug.Log("[OFFSCENE] Tutorial04 climb top reached: player=" + position.ToString("F1") + " climb=" + climbing
                    + " time=" + Time.time.ToString("F2"));
                walkClimb = 4;
                walkClimbAt = now;
            }
            else if (now - walkClimbAt > 12.0)
            {
                return FailWalkClimb("ascend", position, now);
            }
            return true;
        }
        if (walkClimb == 4)
        {
            AimCamera(new Vector3(position.x + 5f, position.y + 0.1f, position.z));
            InputManager.SetAxis("Vertical", 1f);
            if (position.x >= 17.3f)
            {
                Debug.Log("[OFFSCENE] Tutorial04 ladder crossed the wall: player=" + position.ToString("F1")
                    + " time=" + Time.time.ToString("F2"));
                walkClimb = 5;
                walkClimbAt = now;
            }
            else if (now - walkClimbAt > 10.0)
            {
                return FailWalkClimb("cross wall", position, now);
            }
            return true;
        }
        if (walkClimb == 5)
        {
            InputManager.SetAxis("Vertical", 0f);
            if (position.y <= -2.3f)
            {
                Debug.Log("[OFFSCENE] Tutorial04 landed on the far side: player=" + position.ToString("F1")
                    + " time=" + Time.time.ToString("F2"));
                walkClimb = 6;
                walkClimbAt = now;
            }
            else if (now - walkClimbAt > 8.0)
            {
                return FailWalkClimb("land", position, now);
            }
            return true;
        }
        return false;
    }

    static void LogWalkBlockers(Vector3 pos, Vector3 way)
    {
        Collider[] hits = Physics.OverlapSphere(pos + Vector3.up * 0.75f, 0.75f);
        string names = "";
        for (int i = 0; i < hits.Length; i++)
        {
            Collider c = hits[i];
            names += (i == 0 ? "" : "; ") + c.name + " trigger=" + c.isTrigger
                + " center=" + c.bounds.center.ToString("F1") + " size=" + c.bounds.size.ToString("F1");
        }
        Debug.Log("[OFFSCENE] blockers at " + pos.ToString("F1") + ": " + (names.Length == 0 ? "none" : names));
        Vector3 dir = way - pos;
        dir.y = 0f;
        if (dir.sqrMagnitude < 0.01f)
        {
            return;
        }
        dir.Normalize();
        RaycastHit hit;
        if (Physics.Raycast(pos + Vector3.up * 0.75f, dir, out hit, 3f))
        {
            Debug.Log("[OFFSCENE] blocker ray dir=" + dir.ToString("F1") + " hit=" + hit.collider.name
                + " at " + hit.point.ToString("F1") + " tag=" + hit.collider.tag + " trigger=" + hit.collider.isTrigger
                + " bounds=" + hit.collider.bounds.center.ToString("F1") + "/" + hit.collider.bounds.size.ToString("F1"));
        }
        else
        {
            Debug.Log("[OFFSCENE] blocker ray dir=" + dir.ToString("F1") + " hit=none");
        }
    }

    static bool FailWalkClimb(string phase, Vector3 position, double now)
    {
        Fail("Tutorial04/05 ladder: " + phase, "player=" + position.ToString("F1")
            + " phase=" + walkClimb + " time=" + (now - walkClimbAt).ToString("F1") + "s");
        walkDone = true;
        InputManager.SetAxis("Vertical", 0f);
        return true;
    }

    static bool ZoneActivated(TutorialTrigger zone)
    {
        FieldInfo field = typeof(TutorialTrigger).GetField("Activated", BindingFlags.Instance | BindingFlags.NonPublic);
        return field != null && zone != null && (bool)field.GetValue(zone);
    }

    /// <summary>What the tutorial step turned on: its own observable effect.</summary>
    static string UiFlags()
    {
        string look = "n/a";
        string jump = "n/a";
        string fire = "n/a";
        string reload = "n/a";
        string weapon = "n/a";
        try
        {
            look = (UIControllerList.TouchLook == null) ? "none" : UIControllerList.TouchLook.gameObject.activeSelf.ToString();
            jump = (UIControllerList.Jump == null || UIControllerList.Jump.cachedGameObject == null) ? "none" : UIControllerList.Jump.cachedGameObject.activeSelf.ToString();
            fire = (UIControllerList.Fire == null || UIControllerList.Fire.cachedGameObject == null) ? "none" : UIControllerList.Fire.cachedGameObject.activeSelf.ToString();
            reload = (UIControllerList.Reload == null || UIControllerList.Reload.cachedGameObject == null) ? "none" : UIControllerList.Reload.cachedGameObject.activeSelf.ToString();
            weapon = (UIControllerList.SelectWeapon == null || UIControllerList.SelectWeapon.cachedGameObject == null) ? "none" : UIControllerList.SelectWeapon.cachedGameObject.activeSelf.ToString();
        }
        catch (Exception error)
        {
            return "ui-error:" + error.GetType().Name;
        }
        return "look=" + look + " jump=" + jump + " fire=" + fire + " reload=" + reload + " select=" + weapon;
    }

    // ------------------------------------------------- tutorial tail: steps 06_2..06_4

    static void TickTail(double now)
    {
        if (tailPhase == 0)
        {
            tailPhase = 1;
            tailAt = now + 3.4;
            string before = HandlerNames();
            bool reloadButton = UIControllerList.Reload != null && UIControllerList.Reload.cachedGameObject != null
                && UIControllerList.Reload.cachedGameObject.activeSelf;
            Debug.Log("[OFFSCENE] step Tutorial06_2 (reload): waiting for button+handler, reloadButton=" + reloadButton
                + " listeners=" + before + " time=" + Time.time.ToString("F2"));
            Check("Tutorial06_2 enabled the reload button", reloadButton);
            Check("Tutorial06_2 subscribed Tutorial06_3 to Reload", before.Contains("MainTutorial.Tutorial06_3"));
            InputManager.SetButtonDown("Reload");
            InputManager.SetButtonUp("Reload");
            Debug.Log("[OFFSCENE] pressed Reload for Tutorial06_3, listeners after=" + HandlerNames()
                + " ui " + UiFlags());
            return;
        }
        if (now < tailAt)
        {
            return;
        }
        PlayerInput input = PlayerInput.instance;
        PlayerWeapons weapons = (input == null) ? null : input.PlayerWeapon;
        if (tailPhase == 1)
        {
            tailPhase = 2;
            tailAt = now + 2.0;
            int slot = WeaponManager.GetSelectWeapon(WeaponType.Pistol);
            int rifleSlot = WeaponManager.GetSelectWeapon(WeaponType.Rifle);
            bool hasPistol = WeaponManager.HasSelectWeapon(WeaponType.Pistol);
            bool inHand = weapons != null && weapons.SelectedWeapon == WeaponType.Pistol;
            bool accountPistol = AccountManager.GetWeapon(2);
            FieldInfo reloading = (weapons == null) ? null : typeof(PlayerWeapons).GetField("isReload", BindingFlags.Instance | BindingFlags.NonPublic);
            object reloadValue = (reloading == null) ? "n/a" : reloading.GetValue(weapons);
            string listeners = HandlerNames();
            Debug.Log("[OFFSCENE] step Tutorial06_3 (pistol): waiting done after 2.5s timer, pistolSlot=" + slot
                + " hasSelectWeapon=" + hasPistol + " AccountManager.GetWeapon(2)=" + accountPistol
                + " rifleSlot=" + rifleSlot
                + " selected=" + (weapons == null ? "none" : weapons.SelectedWeapon.ToString())
                + " pistolData=" + ((weapons == null || weapons.PistolData == null) ? "none"
                    : ((int)weapons.PistolData.ID + "/enabled=" + weapons.PistolData.Enabled + "/ammo=" + (int)weapons.PistolData.Ammo))
                + " wielded=" + (weapons == null ? "n/a" : weapons.Wielded.ToString())
                + " isReload=" + reloadValue
                + " time=" + Time.time.ToString("F2")
                + " listeners=" + listeners);
            Debug.Log("[OFFSCENE] step Tutorial06_3 (pistol): ui " + UiFlags());
            Check("Tutorial06_3 saw the account owns pistol id 2", accountPistol);
            Check("Tutorial06_3 gave the pistol slot (SelectedPistol == 2)", slot == 2 && hasPistol);
            Check("Tutorial06_3 put the pistol in the player's hands", inHand);
            Check("Tutorial06_3 updated the pistol weapon data (ID 2, enabled)", weapons != null && weapons.PistolData != null
                && (int)weapons.PistolData.ID == 2 && weapons.PistolData.Enabled);
            Check("Tutorial06_3 subscribed Tutorial06_4 to SelectWeapon", listeners.Contains("MainTutorial.Tutorial06_4"));
            InputManager.SetButtonDown("SelectWeapon");
            InputManager.SetButtonUp("SelectWeapon");
            Debug.Log("[OFFSCENE] pressed SelectWeapon for Tutorial06_4, listeners after=" + HandlerNames());
            return;
        }
        tailPhase = 3;
        bool finished = PlayerPrefs.GetInt("Tutorial", 0) == 1;
        Debug.Log("[OFFSCENE] step Tutorial06_4 (select weapon): waiting done after 1s timer, PlayerPrefs Tutorial="
            + PlayerPrefs.GetInt("Tutorial", 0) + " finished=" + finished + " ui " + UiFlags()
            + " listeners=" + HandlerNames() + " time=" + Time.time.ToString("F2"));
        Check("tutorial reached its last step and saved Tutorial=1", finished);
        Check("no exception logged during the tutorial tail", exceptions.Count == 0);
        Done(failed == 0 ? 0 : 1);
    }

    /// <summary>Names of the handlers on the button-down event, in order.</summary>
    static string HandlerNames()
    {
        FieldInfo field = typeof(InputManager).GetField("GetButtonDownEvent", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Delegate handlers = (field == null) ? null : (Delegate)field.GetValue(null);
        if (handlers == null)
        {
            return "none";
        }
        Delegate[] list = handlers.GetInvocationList();
        string names = "";
        for (int i = 0; i < list.Length; i++)
        {
            string owner = (list[i].Target == null) ? "" : (list[i].Target.GetType().Name + ".");
            names += (i == 0 ? "" : ",") + owner + list[i].Method.Name;
        }
        return names;
    }

    // ---------------------------------------------------------------- plumbing

    static void OnLog(string condition, string stackTrace, LogType type)
    {
        if (type == LogType.Exception)
        {
            exceptions.Add(condition + "\n" + stackTrace);
            return;
        }
        if (type != LogType.Log)
        {
            return;
        }
        if (condition.StartsWith("[Shot]"))
        {
            lastShotLine = condition;
        }
    }

    static void Done(int code)
    {
        Debug.Log("[OFFSCENE] entry=" + entry + " passed=" + passed + " failed=" + failed + " exceptions=" + exceptions.Count);
        for (int i = 0; i < exceptions.Count; i++)
        {
            Debug.LogError("[OFFSCENE] exception " + (i + 1) + ": " + exceptions[i]);
        }
        string trigger = TriggerPath();
        if (File.Exists(trigger))
        {
            File.Delete(trigger);
        }
        EditorApplication.update -= tick;
        tick = null;
        Application.logMessageReceived -= OnLog;
        Debug.Log("[OFFSCENE] exit=" + code);
        EditorApplication.Exit(code);
    }

    static string TriggerPath()
    {
        return Path.GetFullPath(Path.Combine(Application.dataPath, "..", TriggerFile));
    }

    static void Check(string name, bool ok)
    {
        if (ok)
        {
            passed++;
            Debug.Log("[OFFSCENE] PASS " + name);
            return;
        }
        Fail(name, "expected true");
    }

    static void Fail(string name, string detail)
    {
        failed++;
        Debug.LogError("[OFFSCENE] FAIL " + name + ": " + detail);
    }
}
