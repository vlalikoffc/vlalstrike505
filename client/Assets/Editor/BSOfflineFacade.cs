using System;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Checks for the PUN facade on the offline path (F5.3): the tutorial and the
/// shooting range run without a server, so the facade has to answer a roster
/// for the local session, own the spawned view and return to the menu when the
/// player leaves.
///
/// Run from the repository root:
///   Unity -batchmode -projectPath client -executeMethod BSOfflineFacade.Run -logFile -
/// The editor enters play mode for a couple of frames (DontDestroyOnLoad and
/// prefab instantiation are play-mode only), runs the checks before the game
/// scene can do anything, and exits with 0 or 1. One log line per check.
/// </summary>
public static class BSOfflineFacade
{
    const string TriggerFile = "Temp/bs-offline-facade.trigger";

    static int passed;
    static int failed;
    static int ticks;
    static EditorApplication.CallbackFunction waitLoop;

    /// <summary>Batch entry point (-executeMethod).</summary>
    public static void Run()
    {
        string trigger = TriggerPath();
        File.WriteAllText(trigger, DateTime.UtcNow.ToString("o"));
        Debug.Log("[OFFLINETEST] trigger " + trigger + ", entering play mode");
        EditorApplication.EnterPlaymode();
    }

    [InitializeOnLoadMethod]
    static void Arm()
    {
        string trigger = TriggerPath();
        if (!File.Exists(trigger))
        {
            return;
        }
        // The play-mode domain reload wipes statics, so the loop is armed again
        // here and waits for the player loop to be really running.
        ticks = 0;
        waitLoop = delegate { WaitForPlay(trigger); };
        EditorApplication.update += waitLoop;
        Debug.Log("[OFFLINETEST] armed, isPlaying=" + EditorApplication.isPlaying);
    }

    static void WaitForPlay(string trigger)
    {
        if (!EditorApplication.isPlaying || EditorApplication.isCompiling)
        {
            TimedOut(trigger);
            return;
        }
        ticks++;
        if (ticks < 2)
        {
            return;
        }
        EditorApplication.update -= waitLoop;
        waitLoop = null;
        Execute(trigger);
    }

    static void TimedOut(string trigger)
    {
        if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(trigger)).TotalSeconds < 300)
        {
            return;
        }
        EditorApplication.update -= waitLoop;
        waitLoop = null;
        File.Delete(trigger);
        Debug.LogError("[OFFLINETEST] play mode never started");
        EditorApplication.Exit(2);
    }

    static void Execute(string trigger)
    {
        int code = 1;
        try
        {
            code = RunChecks();
        }
        catch (Exception error)
        {
            Debug.LogError("[OFFLINETEST] crashed: " + error);
            code = 1;
        }
        finally
        {
            if (File.Exists(trigger))
            {
                File.Delete(trigger);
            }
        }
        Debug.Log("[OFFLINETEST] exit=" + code);
        EditorApplication.Exit(code);
    }

    // ------------------------------------------------------------- the checks

    static int RunChecks()
    {
        passed = 0;
        failed = 0;
        AccountManager.EnsureOfflineProfile();
        NetClient net = NetClient.Ensure();
        net.GoOffline();
        OfflineAccountFlag();
        OfflineLocalPlayer(net);
        OfflineOwnerIsLocal(net);
        OfflineRoom(net);
        OfflineExitToMenu(net);
        OnlineRoster(net);
        Debug.Log("[OFFLINETEST] passed=" + passed + " failed=" + failed);
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// The Play button (mPhotonSettings) refuses every online action while
    /// AccountManager.IsOfflineProfile is true. That flag used to be set in
    /// Awake and never cleared, so a real server was refused as "offline build";
    /// it also came back after every tutorial run. Both are checked here.
    /// </summary>
    static void OfflineAccountFlag()
    {
        Check("account: a fresh client is an offline profile", AccountManager.IsOfflineProfile);
        string offlineId = AccountManager.AccountID;
        AccountManager.AttachOnlineAccount("server-account-1", "ServerNick");
        Check("account: the server handshake clears the offline flag", !AccountManager.IsOfflineProfile);
        Check("account: the server id replaces the placeholder", ((string)AccountManager.AccountID) == "server-account-1");
        AccountManager.EnsureOfflineProfile();
        Check("account: a tutorial run does not put the client back to offline", !AccountManager.IsOfflineProfile);
        Check("account: the server id survives a tutorial run", ((string)AccountManager.AccountID) == "server-account-1");
        Check("account: the placeholder id was different", ((string)offlineId) != ((string)AccountManager.AccountID));
    }

    static void OfflineLocalPlayer(NetClient net)
    {
        net.PlayerId = 0;
        net.Players.Clear();
        net.BeginLocalSession();
        PhotonNetwork.offlineMode = true;

        PhotonPlayer local = PhotonNetwork.player;
        Check("offline: player is not null", local != null);
        Check("offline: player id is the local spawn id (1)", local != null && local.ID == 1);
        Check("offline: player row is local", local != null && local.IsLocal);
        Check("offline: NickName does not throw", local != null && local.NickName != null);

        PhotonPlayer[] list = PhotonNetwork.playerList;
        Check("offline: playerList has exactly one row", list.Length == 1);
        Check("offline: the row is the local player", list.Length == 1 && list[0].ID == 1 && list[0].IsLocal);
        Check("offline: otherPlayers is empty", PhotonNetwork.otherPlayers.Length == 0);

        // ControllerManager.Awake line 25: base.photonView.owner.NickName
        Check("offline: PhotonPlayer.Find(local id) is not null", PhotonPlayer.Find(local.ID) != null);
    }

    static void OfflineOwnerIsLocal(NetClient net)
    {
        GameObject go = new GameObject("offline-view-test");
        try
        {
            PhotonView view = go.AddComponent<PhotonView>();
            int id = PhotonNetwork.AllocateViewID(1);
            Check("offline: view id allocated", id > 0);
            view.viewID = id;
            Check("offline: ownerId is 1", view.ownerId == 1);
            Check("offline: view.isMine is true", view.isMine);
            Check("offline: view.owner is not null", view.owner != null);
            Check("offline: view.owner.NickName readable", view.owner != null && view.owner.NickName != null);
        }
        finally
        {
            UnityEngine.Object.Destroy(go);
        }
    }

    static void OfflineRoom(NetClient net)
    {
        // GameManager.Awake reads room.Name / MaxPlayers while the map loads,
        // so a local session has to answer with a room object.
        Room room = PhotonNetwork.room;
        Check("offline: room is not null", room != null);
        Check("offline: room has a name", room != null && !string.IsNullOrEmpty(room.Name));
        Check("offline: room reports max players", room != null && room.MaxPlayers > 0);
    }

    static void OfflineExitToMenu(NetClient net)
    {
        int left = 0;
        bool sessionDuringCallback = true;
        Action handler = delegate
        {
            left++;
            sessionDuringCallback = net.LocalSession;
        };
        net.Left += handler;
        try
        {
            // The exit button and MainTutorial.Skip both end here.
            PhotonNetwork.LeaveRoom();
        }
        finally
        {
            net.Left -= handler;
        }
        Check("exit: OnLeftRoom fired once", left == 1);
        Check("exit: local session already over inside OnLeftRoom", !sessionDuringCallback);
        Check("exit: local session ended", !net.LocalSession);
        Check("exit: offline flag cleared", !PhotonNetwork.offlineMode);
        Check("exit: room is gone in the menu", PhotonNetwork.room == null);
        Check("exit: playerList empty without a session", PhotonNetwork.playerList.Length == 0);
        Check("exit: player is not a leftover local row", PhotonNetwork.player == null || PhotonNetwork.player.ID == 0);
    }

    static void OnlineRoster(NetClient net)
    {
        net.PlayerId = 7;
        net.Players.Clear();
        net.Players.Add(Row(9, "nine"));
        net.Players.Add(Row(3, "three"));
        net.Players.Add(Row(7, "local"));

        PhotonPlayer[] list = PhotonNetwork.playerList;
        Check("online: playerList is exactly the roster (3)", list.Length == 3);
        Check("online: playerList sorted by id", list.Length == 3 && list[0].ID == 3 && list[1].ID == 7 && list[2].ID == 9);
        int locals = 0;
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i].IsLocal)
            {
                locals++;
            }
        }
        Check("online: exactly one local row, no synthetic duplicate", locals == 1);
        Check("online: player id is the server id", PhotonNetwork.player != null && PhotonNetwork.player.ID == 7);
        Check("online: otherPlayers is the roster minus me", PhotonNetwork.otherPlayers.Length == 2);
        Check("online: Find walks the roster", PhotonPlayer.Find(3) != null && PhotonPlayer.Find(42) == null);

        GameObject go = new GameObject("online-view-test");
        try
        {
            PhotonView view = go.AddComponent<PhotonView>();
            view.viewID = PhotonNetwork.AllocateViewID(7);
            Check("online: ownerId comes from the view id", view.ownerId == 7);
            Check("online: view.isMine is true for my object", view.isMine);
        }
        finally
        {
            UnityEngine.Object.Destroy(go);
        }

        net.Players.Clear();
        net.PlayerId = 0;
    }

    // ---------------------------------------------------------------- helpers

    static string TriggerPath()
    {
        return Path.GetFullPath(Path.Combine(Application.dataPath, "..", TriggerFile));
    }

    static NetClient.PlayerInfo Row(ushort id, string name)
    {
        NetClient.PlayerInfo row = new NetClient.PlayerInfo();
        row.Id = id;
        row.Name = name;
        row.Team = 1;
        row.Alive = true;
        return row;
    }

    static void Check(string name, bool ok)
    {
        if (ok)
        {
            passed++;
            Debug.Log("[OFFLINETEST] PASS " + name);
            return;
        }
        Fail(name, "expected true");
    }

    static void Fail(string name, string detail)
    {
        failed++;
        Debug.LogError("[OFFLINETEST] FAIL " + name + ": " + detail);
    }
}
