using Beebyte.Obfuscator;
using ExitGames.Client.Photon;
using Photon;
using UnityEngine;

/// <summary>
/// Connect hub of 5.0.5, ported to the v8 transport (NetClient) the same way
/// 3.7.0 does it: the UI listens to NetClient events instead of waiting for
/// PUN callbacks that no longer exist. The PUN-shaped pieces other files use
/// (region prefs, RoomInfo rows, offlineMode flag) are kept as they are.
/// </summary>
public class mPhotonSettings : PunBehaviour
{
	public const string regionKey = "Region";

	private string SelectMap;

	private bool newRegion;

	private RoomInfo queueRoom;

	private static mPhotonSettings instance;

	private bool wantServerPanel;

	/// <summary>One map load per room: a repeated Joined must not load twice.</summary>
	private int lastLoadedRoomId = -2;

	private static bool RejectOnlineAction()
	{
		if (!AccountManager.IsOfflineProfile)
		{
			return false;
		}
		// The offline flag is cleared by the server handshake (SHello). While the
		// link is still coming up the honest text is "connecting", not "offline
		// build": a player who taps Play in that second must not be told that the
		// build has no multiplayer.
		NetClient client = NetClient.Instance;
		if (client != null && (client.CurrentState == NetClient.State.Authenticating ||
			client.CurrentState == NetClient.State.Connecting || client.CurrentState == NetClient.State.Searching || client.CurrentState == NetClient.State.Reconnecting))
		{
			UIToast.Show(Localization.Get("Connecting") + "...");
			return true;
		}
		UIToast.Show("Online multiplayer is unavailable in this offline build.");
		return true;
	}

	public static bool hasRegion
	{
		get
		{
			return PlayerPrefs.HasKey("Region");
		}
	}

	public static string region
	{
		get
		{
			if (hasRegion)
			{
				return PlayerPrefs.GetString("Region");
			}
			return "Best";
		}
		set
		{
			PlayerPrefs.SetString("Region", value);
		}
	}

	private void Start()
	{
		instance = this;
		PhotonClassesManager.Add(this);
		PhotonNetwork.automaticallySyncScene = true;
		PhotonNetwork.offlineMode = false;
		NetClient client = NetClient.Ensure();
		client.Ready += OnNetReady;
		client.Joined += OnNetJoined;
		client.Left += OnNetLeft;
		client.Disconnected += OnNetDisconnected;
		client.Denied += OnNetDenied;
		NetPunBridge.Ensure();
		// v8 has no cloud regions: the server is found by LAN broadcast or by a
		// stored address, so the menu can already look for it here.
		client.AutoConnect();
	}

	private void OnDestroy()
	{
		if (NetClient.Instance != null)
		{
			NetClient.Instance.Ready -= OnNetReady;
			NetClient.Instance.Joined -= OnNetJoined;
			NetClient.Instance.Left -= OnNetLeft;
			NetClient.Instance.Disconnected -= OnNetDisconnected;
			NetClient.Instance.Denied -= OnNetDenied;
		}
		if (instance == this)
		{
			instance = null;
		}
	}

	private void OnNetReady()
	{
		NetClient client = NetClient.Instance;
		if (client == null)
		{
			return;
		}
		VlalLog.Info("ready account=" + client.AccountId + " name=" + client.AccountName + " v=" + client.ServerVersion);
		if (string.IsNullOrEmpty(client.AccountName) && AccountManager.instance != null &&
			!string.IsNullOrEmpty(AccountManager.instance.Data.AccountName))
		{
			// CSetName. Level, clan and skins are server-owned in v8 and come back
			// in SProfile, so nothing is guessed on the client.
			client.SetName(AccountManager.instance.Data.AccountName);
		}
		mVersionManager.UpdateRegion();
		mFriendsManager.Init();
		if (wantServerPanel)
		{
			wantServerPanel = false;
			mPopUp.HideAll("Server");
			mPanelManager.ShowPanel("Server", true);
		}
		client.RequestRooms();
	}

	private void OnNetDisconnected()
	{
		wantServerPanel = false;
		lastLoadedRoomId = -2;
		mPopUp.HideAll("Menu");
	}

	private void OnNetLeft()
	{
		lastLoadedRoomId = -2;
	}

	private void OnNetDenied(string reason)
	{
		NetClient client = NetClient.Instance;
		byte code = (client == null) ? (byte)0 : client.LastDenyCode;
		VlalLog.Info("join denied code=" + code + " reason=" + reason);
		if (queueRoom != null)
		{
			RoomInfo retry = queueRoom;
			TimerManager.In(1f, delegate
			{
				if (queueRoom != null)
				{
					OnJoinServer(retry);
				}
			});
			return;
		}
		mPopUp.HideAll("ServerList", false);
		if (!string.IsNullOrEmpty(reason))
		{
			UIToast.Show(reason);
			return;
		}
		UIToast.Show(Localization.Get("The server is full"));
	}

	[SkipRename]
	public void OnConnectToPhoton()
	{
		if (RejectOnlineAction())
		{
			return;
		}
		if (!AccountManager.isConnect)
		{
			UIToast.Show(Localization.Get("Connection account"));
			return;
		}
		NetClient client = NetClient.Ensure();
		if (client.IsReady)
		{
			mPopUp.HideAll("Server");
			mPanelManager.ShowPanel("Server", true);
			client.RequestRooms();
			return;
		}
		wantServerPanel = true;
		mPopUp.ShowText(Localization.Get("Connecting") + "...");
		client.ConnectNow();
		newRegion = false;
	}

	[SkipRename]
	public void OnSelectBestRegion(string region)
	{
		if (!(mPhotonSettings.region == region))
		{
			mPhotonSettings.region = region;
			newRegion = true;
			mVersionManager.UpdateRegion();
			if (NetClient.Instance != null && NetClient.Instance.IsReady)
			{
				NetClient.Instance.LeaveRoom();
			}
		}
	}

	public static void OnCreateServer()
	{
		if (RejectOnlineAction())
		{
			return;
		}
		if (!AccountManager.isConnect)
		{
			UIToast.Show(Localization.Get("Connection account"));
			return;
		}
		NetClient client = NetClient.Instance;
		if (client == null || !client.IsReady)
		{
			UIToast.Show(Localization.Get("Connecting") + "...");
			return;
		}
		if (string.IsNullOrEmpty(client.AccountName))
		{
			UIToast.Show(Localization.Get("Connection account"));
			return;
		}
		mPopUp.ShowText(Localization.Get("Creating Server") + "...");
		GameMode gameMode = mCreateServer.GetGameMode();
		string serverName = mCreateServer.GetServerName();
		int maxPlayers = mCreateServer.GetMaxPlayers();
		maxPlayers = ((!(mCreateServer.GetMap() == "50Traps")) ? Mathf.Clamp(maxPlayers, 4, 12) : Mathf.Clamp(maxPlayers, 4, 32));
		string password = mCreateServer.GetPassword();
		string map = mCreateServer.GetMap();
		client.EndLocalSession();
		PhotonNetwork.offlineMode = false;
		client.CreateRoom(serverName, password, (byte)gameMode, map, (byte)maxPlayers,
			(gameMode == GameMode.Only) ? mServerSettings.GetOnlyWeapon() : 0);
		AppMetrica.Instance.ReportEvent("Create Server", gameMode.ToString(), map);
	}

	public static void OnQueueServer(RoomInfo room)
	{
		if (RejectOnlineAction())
		{
			return;
		}
		instance.queueRoom = room;
		mPopUp.ShowPopup(Localization.Get("Please wait") + "...", Localization.Get("Queue"), Localization.Get("Exit"), delegate
		{
			instance.queueRoom = null;
			mPopUp.HideAll("ServerList", false);
		});
		OnJoinServer(room);
	}

	public static void OnJoinChat(string chatName)
	{
		if (RejectOnlineAction())
		{
			return;
		}
		// v8 has no separate chat rooms: chat rides on CChat inside the room.
		mPopUp.HideAll("ChatWindow", false);
		VlalLog.Info("join chat '" + chatName + "': chat is in-room in v8, no separate room is created");
	}

	[SkipRename]
	public void OnCreateServerOffline(string scene)
	{
		AccountManager.EnsureOfflineProfile();
		SelectMap = scene;
		if (NetClient.Instance != null)
		{
			NetClient.Instance.LeaveRoom();
			NetClient.Instance.BeginLocalSession();
		}
		// The flag is what GameManager checks to stay in the scene and skip the
		// server-side room validation: a local session has no room on the server.
		PhotonNetwork.offlineMode = true;
		PlayerRoundManager.Clear();
		PlayerRoundManager.SetMode(GameMode.TeamDeathmatch);
		LevelManager.LoadLevel(scene);
	}

	public static void OnJoinServer(RoomInfo room)
	{
		if (RejectOnlineAction())
		{
			return;
		}
		if (!AccountManager.isConnect)
		{
			UIToast.Show(Localization.Get("Connection account"));
			return;
		}
		NetClient client = NetClient.Instance;
		if (client == null || !client.IsReady)
		{
			UIToast.Show(Localization.Get("Connecting") + "...");
			return;
		}
		if (string.IsNullOrEmpty(client.AccountName))
		{
			UIToast.Show(Localization.Get("Connection account"));
			return;
		}
		if (room == null)
		{
			return;
		}
		object idValue;
		if (room.customProperties == null || !room.customProperties.TryGetValue(NetRoomRows.RoomIdKey, out idValue))
		{
			UIToast.Show(Localization.Get("The server with the selected data was not found. You want to create your own server?"));
			return;
		}
		if (instance.queueRoom == null)
		{
			mPopUp.ShowText(Localization.Get("Connecting") + "...");
			AppMetrica.Instance.ReportEvent("Join Server", room.GetGameMode().ToString(), room.GetSceneName());
		}
		client.EndLocalSession();
		PhotonNetwork.offlineMode = false;
		instance.SelectMap = room.GetSceneName();
		// CJoinRoom by the id from SRoomList, not by name: two rooms can share a
		// name and the row the player clicked is the id the server sent.
		client.JoinRoom((int)idValue, string.Empty);
	}

	/// <summary>
	/// SJoinOk landed (NetClient.Joined). The map is the server's (RoomMap), not
	/// the row the player clicked: the server owns the room and can change the
	/// map. A local session has no SJoinOk, so it loads the scene right away.
	/// </summary>
	private void OnNetJoined()
	{
		NetClient client = NetClient.Instance;
		if (client == null)
		{
			return;
		}
		if (client.LocalSession)
		{
			if (!string.IsNullOrEmpty(SelectMap) && lastLoadedRoomId != -1)
			{
				lastLoadedRoomId = -1;
				mPopUp.ShowText(Localization.Get("Loading") + "...");
				LevelManager.LoadLevel(SelectMap);
			}
			return;
		}
		if (lastLoadedRoomId == client.RoomId)
		{
			return;
		}
		if (string.IsNullOrEmpty(client.RoomMap))
		{
			VlalLog.Info("joined room " + client.RoomId + " without a map name, staying in the menu");
			return;
		}
		lastLoadedRoomId = client.RoomId;
		SelectMap = client.RoomMap;
		PlayerRoundManager.Clear();
		PlayerRoundManager.SetMode((GameMode)client.RoomMode);
		mPopUp.ShowText(Localization.Get("Loading") + "...");
		PhotonNetwork.isMessageQueueRunning = false;
		LevelManager.LoadLevel(client.RoomMap);
	}
}
