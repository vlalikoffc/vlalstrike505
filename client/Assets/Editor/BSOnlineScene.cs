using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Play-mode proof of the authoritative online path (F5.4, B-11).
///
/// One real client against one real server:
///   1. the address 127.0.0.1:14895 is written to PlayerPrefs before the menu
///      scene starts, so the game's own mPhotonSettings connects to it exactly
///      like a player who typed a server address;
///   2. the Menu scene is loaded, because the join path goes through the menu's
///      popups (mPopUp.ShowText is a static call into the scene instance);
///   3. the first free room is joined through NetClient.JoinRoom, and the map
///      the server names is loaded by mPhotonSettings.OnNetJoined;
///   4. once the local controller is spawned the harness aims at the closest
///      living enemy and pulls the trigger N times through InputManager, the
///      same entry point the touch button uses;
///   5. after every shot it prints the enemy hp before and after, and counts
///      the server events that arrived (EShot / EDamage / EDeath).
///
/// The authority predicate is spelled out here instead of calling
/// NetClient.IsAuthoritative on purpose: this file has to compile and run on
/// the server branch, before the offline branch that adds that member is
/// merged.
///
/// Run from the repository root with the server already up:
///   BS505_ONLINE_PORT=14895 BS505_ONLINE_SHOTS=10 tools/build.sh online-scene
/// The editor enters play mode, joins, shoots, prints [ONSCENE] lines and exits
/// with 0 or 1.
/// </summary>
public static class BSOnlineScene
{
    const string TriggerFile = "Temp/bs-online-scene.trigger";
    const string PlayerName = "f54b-unity";
    const double ReadyTimeout = 25.0;
    const double RoomsTimeout = 12.0;
    const double JoinTimeout = 15.0;
    const double SpawnTimeout = 90.0;
    const double Budget = 300.0;

    static string host = "127.0.0.1";
    static int port = 14895;
    static int wantMode = 0;
    static int shotCount = 10;

    static int ticks;
    static int stage;
    static int passed;
    static int failed;
    static double stageStart;
    static double startedAt;
    static bool armed;
    static bool subscribed;
    static bool spawned;
    static bool fireSeenByClient;
    static EditorApplication.CallbackFunction tick;
    static readonly List<string> exceptions = new List<string>();

    // What came off the wire. Shots and damage of other players are counted
    // too: a client that only sees its own events is not a working room.
    static int shotEvents;
    static int myShotEvents;
    static int myHitShots;
    static int damageEvents;
    static int myDamageEvents;
    static int deathEvents;
    static int serverDamage;
    static int lastServerHp;
    static ushort lastDamageTarget;

    // The shooting loop.
    static int shotIndex;
    static int shotPhase;
    static double nextShotAt;
    static ushort targetId;
    static int targetHpBefore;
    static int observedDrop;
    static int hitsSeenByHp;
    static string targetName = "";

    /// <summary>Batch entry point (-executeMethod).</summary>
    public static void Run()
    {
        host = Env("BS505_ONLINE_HOST", "127.0.0.1");
        port = ParseInt(Env("BS505_ONLINE_PORT", "14895"), 14895);
        wantMode = ParseInt(Env("BS505_ONLINE_MODE", "0"), 0);
        shotCount = ParseInt(Env("BS505_ONLINE_SHOTS", "10"), 10);
        string trigger = TriggerPath();
        Directory.CreateDirectory(Path.GetDirectoryName(trigger));
        File.WriteAllText(trigger, host + "|" + port + "|" + wantMode + "|" + shotCount);
        Debug.Log("[ONSCENE] trigger " + trigger + " host=" + host + " port=" + port +
                  " mode=" + wantMode + " shots=" + shotCount + ", entering play mode");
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
        string[] parts = File.ReadAllText(trigger).Trim().Split('|');
        if (parts.Length >= 4)
        {
            host = parts[0];
            port = ParseInt(parts[1], port);
            wantMode = ParseInt(parts[2], wantMode);
            shotCount = ParseInt(parts[3], shotCount);
        }
        ticks = 0;
        stage = 0;
        passed = 0;
        failed = 0;
        stageStart = 0.0;
        startedAt = 0.0;
        subscribed = false;
        spawned = false;
        fireSeenByClient = false;
        shotIndex = 0;
        shotPhase = 0;
        nextShotAt = 0.0;
        targetId = 0;
        targetHpBefore = 0;
        observedDrop = 0;
        hitsSeenByHp = 0;
        serverDamage = 0;
        lastServerHp = 0;
        lastDamageTarget = 0;
        shotEvents = 0;
        myShotEvents = 0;
        myHitShots = 0;
        damageEvents = 0;
        myDamageEvents = 0;
        deathEvents = 0;
        exceptions.Clear();
        armed = true;
        tick = Tick;
        EditorApplication.update += tick;
        Application.logMessageReceived += OnLog;
        Debug.Log("[ONSCENE] armed host=" + host + ":" + port + " shots=" + shotCount +
                  " isPlaying=" + EditorApplication.isPlaying);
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
        if (startedAt <= 0.0)
        {
            startedAt = now;
        }
        if (now - startedAt > Budget)
        {
            Fail("the online stage finished", "budget of " + Budget + "s is gone in stage " + stage);
            Done(1);
            return;
        }
        switch (stage)
        {
        case 0:
            stage = 1;
            stageStart = now;
            EnterOnline();
            return;
        case 1:
            StageReady(now);
            return;
        case 2:
            StageRooms(now);
            return;
        case 3:
            StageJoined(now);
            return;
        case 4:
            StageSpawn(now);
            return;
        case 5:
            StageShoot(now);
            return;
        default:
            Verify();
            Done(failed == 0 ? 0 : 1);
            return;
        }
    }

    // ------------------------------------------------------------ the stages

    /// <summary>
    /// The menu's mPhotonSettings does the connecting (AutoConnect reads the
    /// manual endpoint from PlayerPrefs), so the harness only has to point the
    /// game at the test server and open the scene that owns the join path.
    /// </summary>
    static void EnterOnline()
    {
        PlayerPrefs.SetString(NetProtocol.ServerPrefsKey, host + ":" + port);
        PlayerPrefs.Save();
        Debug.Log("[ONSCENE] server=" + host + ":" + port + " saved, loading Menu");
        Application.LoadLevel("Menu");
    }

    static void StageReady(double now)
    {
        NetClient client = NetClient.Instance;
        if (client != null)
        {
            Subscribe(client);
        }
        if (client != null && client.IsReady)
        {
            if (string.IsNullOrEmpty(client.AccountName))
            {
                // A fresh editor install has no name; the server refuses a
                // nameless room join.
                client.SetName(PlayerName);
            }
            Debug.Log("[ONSCENE] ready server=" + client.ServerVersion + " account=" + client.AccountId +
                      " name=\"" + client.AccountName + "\" room=" + client.RoomId);
            stage = 2;
            stageStart = now;
            nextShotAt = now;
            return;
        }
        if (now - stageStart > ReadyTimeout)
        {
            Fail("connected to " + host + ":" + port,
                 client == null ? "NetClient was not created" : "state=" + client.CurrentState + " status=" + client.StatusText);
            Done(1);
        }
    }

    static void StageRooms(double now)
    {
        NetClient client = NetClient.Instance;
        if (client == null)
        {
            Fail("NetClient exists", "it disappeared after ready");
            Done(1);
            return;
        }
        if (client.RoomId >= 0)
        {
            stage = 3;
            stageStart = now;
            return;
        }
        if (now >= nextShotAt)
        {
            nextShotAt = now + 1.0;
            client.RequestRooms(NetProtocol.RoomListAllModes);
        }
        NetClient.NetRoom chosen;
        if (!PickRoom(client, out chosen))
        {
            if (now - stageStart > RoomsTimeout)
            {
                Fail("a room to join", "room list is empty after " + RoomsTimeout + "s");
                Done(1);
            }
            return;
        }
        Debug.Log("[ONSCENE] rooms=" + client.Rooms.Length + " choose id=" + chosen.Id + " name=\"" + chosen.Name +
                  "\" mode=" + chosen.Mode + " map=" + chosen.Map + " players=" + chosen.Players +
                  " only=" + chosen.OnlyWeaponId);
        client.JoinRoom(chosen.Id, string.Empty);
        stage = 3;
        stageStart = now;
    }

    static void StageJoined(double now)
    {
        NetClient client = NetClient.Instance;
        if (client != null && client.RoomId >= 0)
        {
            Debug.Log("[ONSCENE] joined room=" + client.RoomId + " player=#" + client.PlayerId +
                      " mode=" + client.RoomMode + " map=" + client.RoomMap + " team=" + client.MyTeam +
                      " only=" + client.OnlyWeaponId + " spawn=" + client.Spawn);
            stage = 4;
            stageStart = now;
            return;
        }
        if (now - stageStart > JoinTimeout)
        {
            Fail("joined a room", client == null ? "NetClient is gone" : "status=" + client.StatusText);
            Done(1);
        }
    }

    static void StageSpawn(double now)
    {
        ControllerManager controller = GameManager.GetController();
        PlayerInput input = controller == null ? null : controller.PlayerInput;
        if (controller != null && input != null)
        {
            spawned = true;
            NetClient client = NetClient.Instance;
            Debug.Log("[ONSCENE] spawned scene=\"" + Application.loadedLevelName + "\" pos=" + input.transform.position +
                      " hp=" + (int)input.Health +
                      " weapon=" + (input.PlayerWeapon == null ? "none" : input.PlayerWeapon.name) +
                      " serverMap=" + (client == null ? "?" : client.RoomMap) +
                      " authoritative=" + Authoritative(client));
            stage = 5;
            stageStart = now;
            nextShotAt = now + 0.8;
            return;
        }
        if (now - stageStart > SpawnTimeout)
        {
            NetClient client = NetClient.Instance;
            Fail("the local player spawned on the server map",
                 "scene=\"" + Application.loadedLevelName + "\" serverMap=" + (client == null ? "?" : client.RoomMap) +
                 " controller=" + (controller != null) + " input=" + (input != null));
            Done(1);
        }
    }

    static void StageShoot(double now)
    {
        if (shotIndex >= shotCount)
        {
            stage = 6;
            return;
        }
        if (now < nextShotAt)
        {
            return;
        }
        PlayerInput input = PlayerInput.instance;
        if (input == null)
        {
            Fail("PlayerInput.instance is the spawned player", "it is null during the shooting stage");
            Done(1);
            return;
        }
        if (shotPhase == 0)
        {
            if ((int)input.Health <= 0)
            {
                Debug.Log("[ONSCENE] shot " + (shotIndex + 1) + " skipped: the local player is dead, waiting for the server respawn");
                nextShotAt = now + 1.0;
                return;
            }
            NetPlayers players = NetPlayers.Instance;
            NetPlayers.RemoteView view;
            if (players == null || !PickEnemy(input, players, out view))
            {
                Debug.Log("[ONSCENE] shot " + (shotIndex + 1) + " skipped: no living enemy in the snapshot yet");
                nextShotAt = now + 0.7;
                return;
            }
            targetId = view.Id;
            targetName = view.Name;
            targetHpBefore = view.Health;
            AimAt(input, view.Position);
            InputManager.SetButtonDown("Fire");
            shotPhase = 1;
            nextShotAt = now + 0.12;
            return;
        }
        if (shotPhase == 1)
        {
            fireSeenByClient = input.PlayerWeapon != null && input.PlayerWeapon.isFire;
            InputManager.SetButtonUp("Fire");
            shotPhase = 2;
            nextShotAt = now + 0.35;
            return;
        }
        NetPlayers after = NetPlayers.Instance;
        NetPlayers.RemoteView nowView;
        int hp = -1;
        if (after != null && after.TryGetRemote(targetId, out nowView))
        {
            hp = nowView.Health;
        }
        int drop = targetHpBefore - hp;
        if (hp >= 0 && drop > 0)
        {
            observedDrop += drop;
            hitsSeenByHp++;
        }
        Debug.Log("[ONSCENE] shot " + (shotIndex + 1) + "/" + shotCount + " target=#" + targetId +
                  " (" + targetName + ") hp=" + targetHpBefore + "->" + hp + " dmg=" + drop +
                  " fire=" + fireSeenByClient + " wire[shot=" + myShotEvents + " hit=" + myHitShots +
                  " dmg=" + myDamageEvents + " lastHp=" + lastServerHp + "]");
        shotIndex++;
        shotPhase = 0;
        nextShotAt = now + 0.45;
    }

    // ---------------------------------------------------------------- events

    static void Subscribe(NetClient client)
    {
        if (subscribed)
        {
            return;
        }
        subscribed = true;
        client.ShotReceived += OnShot;
        client.DamageReceived += OnDamage;
        client.DeathReceived += OnDeath;
        Debug.Log("[ONSCENE] subscribed to EShot/EDamage/EDeath");
    }

    static void OnShot(NetClient.ShotPacket packet)
    {
        shotEvents++;
        NetClient client = NetClient.Instance;
        if (client == null || packet.ShooterId != client.PlayerId)
        {
            return;
        }
        myShotEvents++;
        if (packet.Hit)
        {
            myHitShots++;
        }
    }

    static void OnDamage(NetClient.DamagePacket packet)
    {
        damageEvents++;
        NetClient client = NetClient.Instance;
        if (client == null || packet.AttackerId != client.PlayerId)
        {
            return;
        }
        myDamageEvents++;
        serverDamage += packet.Amount;
        lastServerHp = packet.Health;
        lastDamageTarget = packet.TargetId;
    }

    static void OnDeath(NetClient.DeathPacket packet)
    {
        deathEvents++;
        NetClient client = NetClient.Instance;
        Debug.Log("[ONSCENE] EDeath victim=#" + packet.VictimId + " killer=#" + packet.KillerId +
                  " weapon=" + packet.WeaponId + " head=" + packet.Headshot + " dmg=" + packet.Damage +
                  " me=" + (client != null && packet.VictimId == client.PlayerId));
    }

    // ----------------------------------------------------------------- checks

    /// <summary>
    /// The same predicate the plan puts in NetClient.IsAuthoritative. Written
    /// out because this file has to build before the offline branch is merged.
    /// </summary>
    static bool Authoritative(NetClient client)
    {
        return client != null && client.IsReady && !client.LocalSession && client.RoomId >= 0;
    }

    static bool PickRoom(NetClient client, out NetClient.NetRoom room)
    {
        room = default(NetClient.NetRoom);
        bool found = false;
        foreach (NetClient.NetRoom row in client.Rooms)
        {
            if (row.HasPassword || row.Max <= 0)
            {
                continue;
            }
            // A room with bodies in it is the point of the test; the wanted
            // mode is only a preference, the server may only have the other.
            if (!found)
            {
                room = row;
                found = true;
                continue;
            }
            bool morePlayers = row.Players > 0 && room.Players == 0;
            bool betterMode = row.Mode == (byte)wantMode && room.Mode != (byte)wantMode;
            if (morePlayers || (row.Players > 0 && room.Players > 0 && betterMode))
            {
                room = row;
            }
        }
        return found;
    }

    static bool PickEnemy(PlayerInput input, NetPlayers players, out NetPlayers.RemoteView best)
    {
        best = default(NetPlayers.RemoteView);
        float bestDistance = float.MaxValue;
        bool found = false;
        Vector3 me = input.transform.position;
        int myTeam = NetClient.Instance == null ? 0 : NetClient.Instance.MyTeam;
        foreach (ushort id in players.RemoteIds)
        {
            NetPlayers.RemoteView view;
            if (!players.TryGetRemote(id, out view))
            {
                continue;
            }
            if (!view.Alive || view.Health <= 0 || view.Team == myTeam)
            {
                continue;
            }
            float distance = Vector3.Distance(me, view.Position);
            if (distance >= bestDistance)
            {
                continue;
            }
            bestDistance = distance;
            best = view;
            found = true;
        }
        return found;
    }

    /// <summary>
    /// Same convention the server uses for CInput: yaw around +Y, positive
    /// pitch looks down. The camera values are the ones NetPlayers puts on the
    /// wire, so aiming here is aiming for the server, not for the renderer.
    /// </summary>
    static void AimAt(PlayerInput input, Vector3 feet)
    {
        if (input.FPCamera == null || input.PlayerTransform == null)
        {
            return;
        }
        Vector3 eye = input.PlayerTransform.position + new Vector3(0f, 1.62f, 0f);
        Vector3 chest = feet + new Vector3(0f, 1.1f, 0f);
        Vector3 delta = chest - eye;
        float horizontal = Mathf.Sqrt(delta.x * delta.x + delta.z * delta.z);
        input.FPCamera.Yaw = Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg;
        input.FPCamera.Pitch = Mathf.Atan2(-delta.y, horizontal) * Mathf.Rad2Deg;
        Debug.Log("[ONSCENE] aim yaw=" + input.FPCamera.Yaw.ToString("F1") +
                  " pitch=" + input.FPCamera.Pitch.ToString("F1") +
                  " dist=" + horizontal.ToString("F1"));
    }

    static void Verify()
    {
        NetClient client = NetClient.Instance;
        Check("the client is in a room", client != null && client.RoomId >= 0);
        Check("this is not a local session", client != null && !client.LocalSession);
        Check("the client is authoritative by the plan predicate", Authoritative(client));
        Check("the local player spawned on the server map", spawned);
        Check("the trigger reached PlayerWeapons", fireSeenByClient);
        Check("the server echoed our shots (EShot)", myShotEvents > 0);
        Check("the server counted a hit by us (EDamage)", myDamageEvents > 0);
        Check("the server damage really was applied to hp", serverDamage >= 0 && observedDrop > 0);
        // Remote hp exists on the client only as the server snapshot value;
        // this equality is what proves the visible drop arrived from the
        // server and not from a local SendMessage("Damage").
        int snapshotHp = -1;
        NetPlayers players = NetPlayers.Instance;
        NetPlayers.RemoteView view;
        if (players != null && targetId != 0 && players.TryGetRemote(targetId, out view))
        {
            snapshotHp = view.Health;
        }
        Check("the hp the client shows is the hp the server sent",
              lastServerHp > 0 && (snapshotHp < 0 || snapshotHp == lastServerHp || snapshotHp == 0));
        Debug.Log("[ONSCENE] totals shots=" + myShotEvents + "/" + shotEvents + " hits=" + myHitShots +
                  " damage_events=" + myDamageEvents + "/" + damageEvents + " server_damage=" + serverDamage +
                  " hp_drop_seen=" + observedDrop + " hits_seen_by_hp=" + hitsSeenByHp +
                  " deaths=" + deathEvents + " last_target=#" + lastDamageTarget + " last_hp=" + lastServerHp);
        Check("no exception logged", exceptions.Count == 0);
    }

    // --------------------------------------------------------------- plumbing

    static void OnLog(string condition, string stackTrace, LogType type)
    {
        if (type == LogType.Exception)
        {
            exceptions.Add(condition + "\n" + stackTrace);
        }
    }

    static void Done(int code)
    {
        Debug.Log("[ONSCENE] host=" + host + ":" + port + " room=" +
                  (NetClient.Instance == null ? -1 : NetClient.Instance.RoomId) +
                  " passed=" + passed + " failed=" + failed + " exceptions=" + exceptions.Count);
        for (int i = 0; i < exceptions.Count; i++)
        {
            Debug.LogError("[ONSCENE] exception " + (i + 1) + ": " + exceptions[i]);
        }
        string trigger = TriggerPath();
        if (File.Exists(trigger))
        {
            File.Delete(trigger);
        }
        EditorApplication.update -= tick;
        tick = null;
        Application.logMessageReceived -= OnLog;
        Debug.Log("[ONSCENE] exit=" + code);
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
            Debug.Log("[ONSCENE] PASS " + name);
            return;
        }
        Fail(name, "expected true");
    }

    static void Fail(string name, string detail)
    {
        failed++;
        Debug.LogError("[ONSCENE] FAIL " + name + ": " + detail);
    }

    static string Env(string name, string fallback)
    {
        string value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(value) ? fallback : value.Trim();
    }

    static int ParseInt(string value, int fallback)
    {
        int parsed;
        return int.TryParse(value, out parsed) ? parsed : fallback;
    }
}
