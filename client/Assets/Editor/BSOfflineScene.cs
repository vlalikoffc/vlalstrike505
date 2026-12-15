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
            Done(failed == 0 ? 0 : 1);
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

    // ---------------------------------------------------------------- plumbing

    static void OnLog(string condition, string stackTrace, LogType type)
    {
        if (type == LogType.Exception)
        {
            exceptions.Add(condition + "\n" + stackTrace);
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
