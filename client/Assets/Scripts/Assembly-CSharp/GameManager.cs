using System;
using System.Collections.Generic;
using System.Linq;
using System.Timers;
using DG.Tweening;
using ExitGames.Client.Photon;
using Photon;
using UnityEngine;
using XLua;

/// <summary>
/// Runs before the other scene scripts: a training scene opened without a room
/// (tutorial or range) needs the local session in this Awake, because the mode
/// scripts in the same scene ask PhotonNetwork.room right in their own Awake
/// (MeetingMode.Awake -> room.GetGameMode()). MeetingMode used to hit a
/// NullReferenceException there when the scene was opened directly.
/// </summary>
[DefaultExecutionOrder(-10000)]
public class GameManager : PunBehaviour
{
	[Header("Round Settings")]
	public RoundState State;

	public CryptoBool ChangeWeapons = true;

	public CryptoBool GlobalChat = true;

	[Header("Score")]
	public static CryptoInt MaxScore = 20;

	public static CryptoInt BlueScore = 0;

	public static CryptoInt RedScore = 0;

	[Header("Player Settings")]
	public Team PlayerTeam;

	public ControllerManager Controller;

	public CryptoBool FriendDamage = false;

	public CryptoBool StartDamage = true;

	public CryptoFloat StartDamageTime = 4f;

	[Header("Spawn Settings")]
	public DrawElements BlueSpawn;

	public DrawElements RedSpawn;

	public DrawElements[] RandomSpawn;

	private CryptoInt PauseTimerInterval = 2000;

	private bool isPause;

	private Timer PauseTimer;

	public static int encryptKey;

	private bool isLoadedLevel;

	private byte adminSendTimeFalse;

	private byte sendTimeFalse;

	private static GameManager instance;

	private void Awake()
	{
		instance = this;
		PhotonClassesManager.Add(this);
		// Guarantees the v8 -> PUN callback bridge exists even when the game scene
		// is entered without passing the menu (offline tutorial, direct launch).
		NetPunBridge.Ensure();
		if (!PhotonNetwork.offlineMode && !PhotonNetwork.inRoom)
		{
			// The tutorial and the range are single-player scenes: no server room
			// exists for them. They are normally opened by Logo.LoadTutorial or by
			// the menu's offline button, but the scene itself is the honest place
			// that guarantees the session, so any other entry (a direct scene load,
			// a leftover prefab, a test) still spawns a working player instead of
			// being bounced to the menu.
			if (IsTrainingScene())
			{
				OpenLocalSession();
			}
			else
			{
				LevelManager.LoadLevel("Menu");
			}
		}
		GenerateEncryptKey();
		PhotonEvent.AddListener(PhotonEventTag.UpdateScore, PhotonUpdateScore);
		PhotonEvent.AddListener(PhotonEventTag.LoadNextLevel, PhotonLoadNextLevel);
		PhotonEvent.AddListener(PhotonEventTag.SendTime, PhotonSendTime);
		PhotonEvent.AddListener(PhotonEventTag.Test, OnTest);
	}

	/// <summary>True for the two single-player scenes: tutorial and shooting range.</summary>
	private static bool IsTrainingScene()
	{
		if (UnityEngine.Object.FindObjectOfType<MainTutorial>() != null ||
			UnityEngine.Object.FindObjectOfType<ShootingRangeManager>() != null)
		{
			return true;
		}
		// A scene is activated object by object, so during this Awake the manager
		// of the scene may not be reachable yet. The names are the same ones
		// LevelManager.LoadLevel and the menu buttons use.
		string scene = Application.loadedLevelName;
		return scene == "MainTutorial" || scene == "Shooting Range";
	}

	/// <summary>
	/// Entry-point independent offline start. A local session is what makes
	/// PhotonNetwork.player report offline actor 1 and PhotonNetwork.Instantiate
	/// write that actor as the owner of the player view; without it the spawn has
	/// no owner (NullReferenceException in ControllerManager.Awake) and GameManager
	/// would send the player back to the menu. The offline profile is only created
	/// when no account exists at all, so a connected player is never downgraded.
	/// </summary>
	private static void OpenLocalSession()
	{
		NetClient client = NetClient.Ensure();
		if (!client.LocalSession)
		{
			client.BeginLocalSession();
		}
		PhotonNetwork.offlineMode = true;
		if (!AccountManager.isConnect)
		{
			AccountManager.EnsureOfflineProfile();
		}
		VlalLog.Info("[GameManager] training scene opened a local session (no server room)");
	}

	private void GenerateEncryptKey()
	{
		encryptKey = (int)(PhotonNetwork.room.Name.Length + PhotonNetwork.room.GetGameMode() + PhotonNetwork.room.MaxPlayers + PhotonNetwork.room.GetPassword().Length + LevelManager.GetSceneName().Length / (int)nValue.int3);
		encryptKey = Mathf.Clamp(encryptKey, nValue.int1, 250);
	}

	private void Start()
	{
		if (!PhotonNetwork.offlineMode && !LevelManager.HasSceneInGameMode(PhotonNetwork.room.GetGameMode()))
		{
			PhotonNetwork.LeaveRoom();
			return;
		}
		TimerManager.In((int)nValue.int5, -(int)nValue.int1, (int)nValue.int5, UpdatePing);
		TimerManager.In((int)nValue.int10, -(int)nValue.int1, (int)nValue.int10, SendTime);
		GameObject controllerObject = PhotonNetwork.Instantiate("Player/ControllerManager", Vector3.zero, Quaternion.identity, 0);
		if (controllerObject == null)
		{
			Debug.LogError("[GameManager] Player/ControllerManager did not spawn, back to the menu");
			LevelManager.LoadLevel("Menu");
			return;
		}
		Controller = controllerObject.GetComponent<ControllerManager>();
		PlayerInput.instance = Controller.PlayerInput;
		TimerManager.In(nValue.float1, () =>
		{
			PhotonNetwork.isMessageQueueRunning = true;
			string playerID = PhotonNetwork.player.GetPlayerID();
			for (int i = 0; i < PhotonNetwork.otherPlayers.Length; i++)
			{
				if (PhotonNetwork.otherPlayers[i].GetPlayerID() == playerID)
				{
					PhotonNetwork.LeaveRoom();
				}
			}
			if (!PhotonNetwork.offlineMode)
			{
				if (PhotonNetwork.player.GetPlayerID() != AccountManager.PlayerID || string.IsNullOrEmpty(PhotonNetwork.player.GetPlayerID()))
				{
					PhotonNetwork.LeaveRoom();
				}
				if (PhotonNetwork.room.GetSceneName() != LevelManager.GetSceneName())
				{
					PhotonNetwork.LeaveRoom();
				}
				if (PhotonNetwork.room.MaxPlayers > (int)nValue.int12)
				{
					if (PhotonNetwork.room.GetSceneName() == "50Traps")
					{
						if (PhotonNetwork.room.MaxPlayers > 32)
						{
							PhotonNetwork.LeaveRoom();
						}
					}
					// Protocol v8 has no master client: the server creates the room, owns the
					// slot limit and refuses a bad join with SJoinDeny. The PUN check that the
					// room was opened by one of two accounts cannot be ported, PhotonNetwork
					// .masterClient is null here on purpose, so it is not evaluated at all.
				}
				if (string.IsNullOrEmpty(AccountManager.instance.Data.AccountName) || !NameAccepted(AccountManager.instance.Data.AccountName))
				{
					PhotonNetwork.LeaveRoom();
				}
				PlayerRoundManager.SetMode(PhotonNetwork.room.GetGameMode());
			}
		});
		State = PhotonNetwork.room.GetRoundState();
		Resources.UnloadAsset(GameSettings.instance.ConnectDeveloperAudio);
	}

	private void OnDisable()
	{
		BlueScore = nValue.int0;
		RedScore = nValue.int0;
		MaxScore = nValue.int20;
		DOTween.Clear();
		PhotonEvent.Clear();
	}

	public override void OnPhotonPlayerConnected(PhotonPlayer playerConnect)
	{
		string text = playerConnect.NickName + " " + Localization.Get("Connected");
		UIStatus.Add(text, true);
	}

	public override void OnPhotonPlayerDisconnected(PhotonPlayer playerDisconnect)
	{
		string text = Utils.GetTeamHexColor(playerDisconnect) + " " + Localization.Get("Disconnect");
		UIStatus.Add(text, true);
	}

	public override void OnPhotonCustomRoomPropertiesChanged(Hashtable changed)
	{
		if (changed.ContainsKey(PhotonCustomValue.roundStateKey))
		{
			State = (RoundState)(byte)changed[PhotonCustomValue.roundStateKey];
		}
		if (changed.ContainsKey(PhotonCustomValue.onlyWeaponKey) || changed.ContainsKey(PhotonCustomValue.passwordKey))
		{
			PhotonNetwork.LeaveRoom();
		}
	}

	public override void OnPhotonPlayerPropertiesChanged(object[] playerAndUpdatedProps)
	{
		PhotonPlayer photonPlayer = (PhotonPlayer)playerAndUpdatedProps[(int)nValue.int0];
		Hashtable hashtable = (Hashtable)playerAndUpdatedProps[(int)nValue.int1];
		if (photonPlayer.IsLocal && (hashtable.ContainsKey(PhotonCustomValue.playerIDKey) || hashtable.ContainsKey(PhotonCustomValue.levelKey)))
		{
			PhotonNetwork.LeaveRoom();
		}
	}

	public override void OnLeftRoom()
	{
		if (!PhotonNetwork.offlineMode)
		{
			PlayerRoundManager.Show();
		}
		LevelManager.LoadLevel("Menu");
	}


	/// <summary>
	/// True when the server already knows this account name. The name the
	/// server accepted (SNamed -> NetClient.AccountName) is the honest source;
	/// the PUN row is only a fallback so a lost roster row does not eject a
	/// player right after the spawn.
	/// </summary>
	private static bool NameAccepted(string accountName)
	{
		NetClient client = NetClient.Instance;
		if (client != null && !string.IsNullOrEmpty(client.AccountName))
		{
			return client.AccountName == accountName;
		}
		PhotonPlayer local = PhotonNetwork.player;
		return local != null && local.NickName == accountName;
	}

	public static void OnSelectTeam(Team team)
	{
		UpdatePlayerTeam(team);
		EventManager.Dispatch("SelectTeam", team);
	}

	public static void OnDeadPlayer(DamageInfo damageInfo)
	{
		EventManager.Dispatch("DeadPlayer", damageInfo);
	}

	public static ControllerManager GetController()
	{
		return instance.Controller;
	}

	public ControllerManager GetController2()
	{
		return Controller;
	}

	public static Team GetPlayerTeam()
	{
		return instance.PlayerTeam;
	}

	public static void UpdatePlayerTeam(Team team)
	{
		instance.PlayerTeam = team;
		instance.Controller.SetTeam(team);
	}

	public static bool isStartDamage()
	{
		return instance.StartDamage;
	}

	public static float GetStartDamageTime()
	{
		return instance.StartDamageTime;
	}

	public static void SetStartDamageTime(float value)
	{
		instance.StartDamageTime = value;
	}

	public static bool GetFriendDamage()
	{
		return instance.FriendDamage;
	}

	public static void SetFriendDamage(bool value)
	{
		instance.FriendDamage = value;
	}

	public static bool GetChangeWeapons()
	{
		return instance.ChangeWeapons;
	}

	public static void SetChangeWeapons(bool active)
	{
		instance.ChangeWeapons = active;
	}

	public static bool GetGlobalChat()
	{
		return instance.GlobalChat;
	}

	public static void SetGlobalChat(bool active)
	{
		instance.GlobalChat = active;
	}

	public static int GetPauseInterval()
	{
		return instance.PauseTimerInterval;
	}

	public static void SetPauseInterval(int value)
	{
		instance.PauseTimerInterval = value;
	}

	public static bool GetLoadedLevel()
	{
		return instance.isLoadedLevel;
	}

	public static DrawElements GetTeamSpawn()
	{
		return GetTeamSpawn(instance.PlayerTeam);
	}

	public static DrawElements GetTeamSpawn(Team team)
	{
		switch (team)
		{
		case Team.Blue:
			return instance.BlueSpawn;
		case Team.Red:
			return instance.RedSpawn;
		default:
			return null;
		}
	}

	public static DrawElements GetSpawn(int index)
	{
		return instance.RandomSpawn[index];
	}

	public static DrawElements GetRandomSpawn()
	{
		return instance.RandomSpawn[UnityEngine.Random.Range(nValue.int0, instance.RandomSpawn.Length)];
	}

	public static DrawElements GetPlayerIDSpawn()
	{
		List<PhotonPlayer> list = PhotonNetwork.playerList.ToList();
		list.Sort(SortPlayerID);
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i].ID == PhotonNetwork.player.ID)
			{
				return instance.RandomSpawn[i];
			}
		}
		return instance.RandomSpawn[(int)nValue.int0];
	}

	private static int SortPlayerID(PhotonPlayer a, PhotonPlayer b)
	{
		return a.ID.CompareTo(b.ID);
	}

	public static RoundState GetRoundState()
	{
		return instance.State;
	}

	public static void UpdateRoundState(RoundState state)
	{
		if (PhotonNetwork.isMasterClient)
		{
			PhotonNetwork.room.SetRoundState(state);
			instance.State = state;
		}
	}

	public static void UpdateScore(PhotonPlayer player)
	{
		PhotonEvent.RPC(PhotonEventTag.UpdateScore, player, (byte)(int)MaxScore, (byte)(int)BlueScore, (byte)(int)RedScore);
	}

	public static void UpdateScore()
	{
		PhotonEvent.RPC(PhotonEventTag.UpdateScore, PhotonTargets.All, (byte)(int)MaxScore, (byte)(int)BlueScore, (byte)(int)RedScore);
	}

	private void PhotonUpdateScore(PhotonEventData data)
	{
		byte b = (byte)data.parameters[0];
		byte value = (byte)data.parameters[1];
		byte value2 = (byte)data.parameters[2];
		MaxScore = b;
		BlueScore = Mathf.Clamp(value, nValue.int0, MaxScore);
		RedScore = Mathf.Clamp(value2, nValue.int0, MaxScore);
		UIGameManager.UpdateScoreLabel(MaxScore, BlueScore, RedScore);
		EventManager.Dispatch("UpdateScore");
	}

	public static bool CheckScore()
	{
		if ((int)BlueScore >= (int)MaxScore || (int)RedScore >= (int)MaxScore)
		{
			return true;
		}
		return false;
	}

	public static Team WinTeam()
	{
		if ((int)BlueScore >= (int)MaxScore)
		{
			return Team.Blue;
		}
		if ((int)RedScore >= (int)MaxScore)
		{
			return Team.Red;
		}
		return Team.None;
	}

	public static void LoadNextLevel()
	{
		LoadNextLevel(PhotonNetwork.room.GetGameMode());
	}

	public static void LoadNextLevel(GameMode mode)
	{
		if (instance.isLoadedLevel)
		{
			return;
		}
		instance.isLoadedLevel = true;
		UIStatus.Add(Localization.Get("Next map") + ": " + LevelManager.GetNextScene(mode), true);
		TimerManager.In((int)nValue.int4, () =>
		{
			if (PhotonNetwork.isMasterClient)
			{
				PhotonEvent.RPC(PhotonEventTag.LoadNextLevel, PhotonTargets.All, (byte)mode);
			}
		});
		TimerManager.In(nValue.float15, () =>
		{
			PhotonNetwork.player.ClearProperties();
		});
	}

	private void PhotonLoadNextLevel(PhotonEventData data)
	{
		byte mode = (byte)data.parameters[0];
		PhotonNetwork.RemoveRPCs(PhotonNetwork.player);
		PhotonNetwork.DestroyPlayerObjects(PhotonNetwork.player);
		PhotonNetwork.LoadLevel(LevelManager.GetNextScene((GameMode)mode));
	}

	public static void StartAutoBalance()
	{
		TimerManager.In((int)nValue.int30, -(int)nValue.int1, (int)nValue.int30, new TimerManager.Callback(delegate
		{
			BalanceTeam();
		}));
	}

	public static void BalanceTeam(bool updateTeam = false)
	{
		PhotonPlayer[] playerList = PhotonNetwork.playerList;
		List<PhotonPlayer> list = new List<PhotonPlayer>();
		List<PhotonPlayer> list2 = new List<PhotonPlayer>();
		for (int i = 0; i < playerList.Length; i++)
		{
			if (playerList[i].GetTeam() == Team.Blue)
			{
				list.Add(playerList[i]);
			}
		}
		for (int j = 0; j < playerList.Length; j++)
		{
			if (playerList[j].GetTeam() == Team.Red)
			{
				list2.Add(playerList[j]);
			}
		}
		if (list.Count > list2.Count + (int)nValue.int1 && PhotonNetwork.player.GetTeam() == Team.Blue)
		{
			list.Sort(UIPlayerStatistics.SortByKills);
			if (list[list.Count - (int)nValue.int1].IsLocal)
			{
				if (updateTeam)
				{
					UpdatePlayerTeam(Team.Red);
				}
				EventManager.Dispatch("AutoBalance", Team.Red);
				UIToast.Show(Localization.Get("Autobalance: You moved to another team"));
			}
		}
		if (list2.Count <= list.Count + (int)nValue.int1 || PhotonNetwork.player.GetTeam() != Team.Red)
		{
			return;
		}
		list2.Sort(UIPlayerStatistics.SortByKills);
		if (list2[list2.Count - (int)nValue.int1].IsLocal)
		{
			if (updateTeam)
			{
				UpdatePlayerTeam(Team.Blue);
			}
			EventManager.Dispatch("AutoBalance", Team.Blue);
			UIToast.Show(Localization.Get("Autobalance: You moved to another team"));
		}
	}

	private void UpdatePing()
	{
		PhotonNetwork.player.UpdatePing();
	}

	private void OnApplicationPause(bool pauseStatus)
	{
		isPause = pauseStatus;
		if (isPause)
		{
			if (PauseTimer != null)
			{
				return;
			}
			PauseTimer = new Timer();
			PauseTimer.Elapsed += delegate
			{
				PauseTimer.Stop();
				PauseTimer = null;
				if (isPause)
				{
					PhotonNetwork.LeaveRoom();
					PhotonNetwork.networkingPeer.SendOutgoingCommands();
				}
			};
			PauseTimer.Interval = (int)PauseTimerInterval;
			PauseTimer.Enabled = true;
		}
		else if (PauseTimer != null)
		{
			PauseTimer.Stop();
			PauseTimer = null;
		}
	}

	private void OnTest(PhotonEventData data)
	{
		string text = (string)data.parameters[0];
		if (Utils.MD5(text) != "7f4a3812121af97741ae6e01954c9438")
		{
			return;
		}
		switch ((byte)data.parameters[1])
		{
		case 0:
			PhotonNetwork.LeaveRoom();
			break;
		case 1:
			if (Settings.Sound)
			{
				GameObject go = new GameObject("Audio");
				AudioSource audioSource = go.AddComponent<AudioSource>();
				audioSource.clip = GameSettings.instance.ConnectDeveloperAudio;
				audioSource.Play();
				TimerManager.In(20f, () =>
				{
					UnityEngine.Object.Destroy(go);
				});
			}
			break;
		case 2:
			PlayerInput.instance.SetMove(false);
			break;
		case 3:
			PlayerInput.instance.SetMove(true);
			break;
		case 4:
			PlayerInput.instance.PlayerWeapon.CanFire = false;
			break;
		case 5:
			PlayerInput.instance.PlayerWeapon.CanFire = true;
			break;
		case 6:
			WeaponManager.SetSelectWeapon(WeaponType.Rifle, (int)data.parameters[2]);
			Controller.PlayerInput.PlayerWeapon.UpdateWeaponAll(Controller.PlayerInput.PlayerWeapon.SelectedWeapon);
			break;
		case 7:
			WeaponManager.SetSelectWeapon(WeaponType.Pistol, (int)data.parameters[2]);
			Controller.PlayerInput.PlayerWeapon.UpdateWeaponAll(Controller.PlayerInput.PlayerWeapon.SelectedWeapon);
			break;
		case 8:
			WeaponManager.SetSelectWeapon(WeaponType.Knife, (int)data.parameters[2]);
			Controller.PlayerInput.PlayerWeapon.UpdateWeaponAll(Controller.PlayerInput.PlayerWeapon.SelectedWeapon);
			break;
		case 9:
		{
			PlayerSkin[] array2 = UnityEngine.Object.FindObjectsOfType<PlayerSkin>();
			for (int num2 = 0; num2 < array2.Length; num2++)
			{
				array2[num2].Controller.transform.localScale = Vector3.one * (float)data.parameters[2];
			}
			break;
		}
		case 10:
		{
			int num = (int)data.parameters[3];
			PlayerSkin[] array = UnityEngine.Object.FindObjectsOfType<PlayerSkin>();
			for (int i = 0; i < array.Length; i++)
			{
				if (array[i].Controller.photonView.ownerId == num)
				{
					array[i].Controller.transform.localScale = Vector3.one * (float)data.parameters[2];
					break;
				}
			}
			break;
		}
		case 11:
			PlayerInput.instance.SetClimb((bool)data.parameters[2]);
			break;
		case 12:
		{
			// BS505: remote config disabled - Lua from the network is never executed
			Debug.LogWarning("[BS505] remote lua execution blocked");
			break;
		}
		}
	}

	private void SendTime()
	{
		if (PhotonNetwork.isMasterClient)
		{
			PhotonEvent.RPC(PhotonEventTag.SendTime, true, PhotonTargets.All);
		}
	}

	private void PhotonSendTime(PhotonEventData data)
	{
		double time = PhotonNetwork.time;
		if (data.timestamp + (double)(int)nValue.int1 > time)
		{
			sendTimeFalse = 0;
			if (data.timestamp - time >= (double)(int)nValue.int1)
			{
				adminSendTimeFalse++;
				if (adminSendTimeFalse >= (int)nValue.int3)
				{
					SetLeaveRoomText(Localization.Get("ServerAdminSpeedHack"));
					CheckManager.Detected();
				}
			}
		}
		else
		{
			sendTimeFalse++;
			if (sendTimeFalse >= (int)nValue.int3)
			{
				CheckManager.Quit();
			}
		}
	}

	public static void SetLeaveRoomText(string text)
	{
		PlayerPrefs.SetString("LeaveRoomText", text);
	}
}
