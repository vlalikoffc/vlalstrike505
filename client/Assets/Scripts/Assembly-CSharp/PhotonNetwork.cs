using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using UnityEngine;

/// <summary>
/// PUN 1.87 shaped static facade over the custom 5.0.5 protocol.
///
/// The game code (PushMode, sTweenTimer, HUD, PhotonView users) was written
/// against PUN and calls PhotonNetwork.player / room / isMasterClient and so
/// on without an instance, so this class keeps every public signature of
/// PUN 1.87 and answers from NetClient / NetPlayers instead of NetworkingPeer.
///
/// F5.2 step 1 covers the data surface only: players, room, connection state,
/// counters and the tuning knobs. RPC dispatch, Instantiate/Destroy, room
/// management (CreateRoom/JoinRoom/LeaveRoom), LoadLevel, RaiseEvent,
/// OnEventCall and view serialization are step 2 and are intentionally
/// absent here instead of being silent no-ops.
///
/// Nothing on this page invents values. Where the protocol v8 has no
/// equivalent (master client, PUN auth, interest groups, open/visible room
/// flags, server wall clock) the member returns a documented default and logs
/// exactly one warning per member, so a missing mapping shows up in the log
/// once instead of hiding.
/// </summary>
public static class PhotonNetwork
{
	public delegate void EventCallback(byte eventCode, object content, int senderId);

	public const string versionPUN = "1.87";

	/// <summary>Legacy 16 bit view id space of Photon (0..65535).</summary>
	public const int MAX = 65535;

	internal const string serverSettingsAssetFile = "PhotonServerSettings";

	/// <summary>View ids per actor, same number PUN 1.87 uses.</summary>
	public static readonly int MAX_VIEW_IDS = 100;

	// Kept so the remaining PUN files in the tree still bind to this class.
	internal static readonly PhotonHandler photonMono;

	/// <summary>
	/// Thin bridge over NetClient with the members the game calls on PUN's
	/// NetworkingPeer. Never null: PhotonView, PhotonPlayer and Room read it
	/// before a connection exists. See NetPeerBridge.cs.
	/// </summary>
	internal static readonly NetPeerBridge networkingPeer = new NetPeerBridge();

	public static ServerSettings PhotonServerSettings;

	public static bool InstantiateInRoomOnly = true;

	public static PhotonLogLevel logLevel = PhotonLogLevel.ErrorsOnly;

	public static float precisionForVectorSynchronization = 9.9E-05f;

	public static float precisionForQuaternionSynchronization = 1f;

	public static float precisionForFloatSynchronization = 0.01f;

	public static bool UseRpcMonoBehaviourCache;

	public static bool StartRpcsAsCoroutine;

	public static float BackgroundTimeout;

	/// <summary>Step 2 (event pump). Declared here so callers keep binding.</summary>
	public static EventCallback OnEventCall;

	internal static int lastUsedViewSubId;
	internal static int lastUsedViewSubIdStatic;
	internal static List<int> manuallyAllocatedViewIds = new List<int>();

	public static string gameVersion { get; set; }

	private static bool isOfflineMode;
	private static bool m_automaticallySyncScene;
	private static bool m_autoCleanUpPlayerObjects;
	private static bool m_isMessageQueueRunning = true;
	private static int m_sendRate = 30;
	private static int m_sendRateOnSerialize = 30;
	private static string m_playerName = string.Empty;
	private static AuthenticationValues m_authValues;
	private static bool m_enableLobbyStatistics;

	private static readonly HashSet<string> WarnedMembers = new HashSet<string>();

	/// <summary>
	/// Exactly one warning per member: the facade has a hole, the log says it
	/// once, the rest of the frame loop stays quiet.
	/// </summary>
	internal static void WarnOnce(string member, string message)
	{
		if (!WarnedMembers.Add(member))
		{
			return;
		}
		string line = "[PhotonNetwork] " + member + ": " + message;
		VlalLog.Info(line);
		UnityEngine.Debug.LogWarning(line);
	}

	private static NetClient Net
	{
		get
		{
			NetClient net = NetClient.Instance;
			if (net != null)
			{
				// First touch anywhere in the game wires the SEvent pump and the
				// view pass. Idempotent, one bool test per call.
				PhotonEvents.Hook(net);
			}
			return net;
		}
	}

	private static ServerSettings Settings
	{
		get
		{
			if (PhotonServerSettings == null)
			{
				PhotonServerSettings = Resources.Load<ServerSettings>(serverSettingsAssetFile);
			}
			return PhotonServerSettings;
		}
	}

	// ---------------------------------------------------------------- players

	/// <summary>
	/// Local player as PUN would report it: NetClient.PlayerId plus the name
	/// from the server roster (SPlayers), falling back to the account name.
	/// </summary>
	public static PhotonPlayer player
	{
		get
		{
			NetClient net = Net;
			if (net == null)
			{
				return null;
			}
			return new PhotonPlayer(true, net.PlayerId, LocalName(net));
		}
	}

	/// <summary>Everyone the server roster reports, local player included, sorted by id.</summary>
	public static PhotonPlayer[] playerList
	{
		get
		{
			NetClient net = Net;
			if (net == null || net.Players == null || net.Players.Count == 0)
			{
				return new PhotonPlayer[0];
			}
			List<NetClient.PlayerInfo> rows = new List<NetClient.PlayerInfo>(net.Players);
			rows.Sort(delegate(NetClient.PlayerInfo a, NetClient.PlayerInfo b)
			{
				return a.Id.CompareTo(b.Id);
			});
			PhotonPlayer[] list = new PhotonPlayer[rows.Count];
			for (int i = 0; i < rows.Count; i++)
			{
				NetClient.PlayerInfo row = rows[i];
				list[i] = new PhotonPlayer(row.Id == net.PlayerId, row.Id, row.Name);
			}
			return list;
		}
	}

	public static PhotonPlayer[] otherPlayers
	{
		get
		{
			NetClient net = Net;
			PhotonPlayer[] all = playerList;
			if (all.Length == 0 || net == null)
			{
				return new PhotonPlayer[0];
			}
			List<PhotonPlayer> others = new List<PhotonPlayer>(all.Length);
			for (int i = 0; i < all.Length; i++)
			{
				if (!all[i].IsLocal)
				{
					others.Add(all[i]);
				}
			}
			return others.ToArray();
		}
	}

	/// <summary>
	/// Protocol v8 is server authoritative: no client runs the room, every
	/// round decision comes from the server. PUN's master client therefore has
	/// no counterpart and stays null instead of being faked to the local player.
	/// </summary>
	public static PhotonPlayer masterClient
	{
		get
		{
			WarnOnce("masterClient", "protocol v8 is server authoritative, there is no master client");
			return null;
		}
	}

	public static bool isMasterClient
	{
		get
		{
			WarnOnce("isMasterClient", "protocol v8 is server authoritative, no client is master");
			return false;
		}
	}

	public static string playerName
	{
		get
		{
			NetClient net = Net;
			if (net != null)
			{
				string name = LocalName(net);
				if (!string.IsNullOrEmpty(name))
				{
					return name;
				}
			}
			return m_playerName;
		}
		set
		{
			m_playerName = value;
			WarnOnce("playerName.set", "kept locally; renaming goes through NetClient.SetName in step 2");
		}
	}

	/// <summary>Name of the local player: roster row first, account name second.</summary>
	private static string LocalName(NetClient net)
	{
		if (net.Players != null)
		{
			for (int i = 0; i < net.Players.Count; i++)
			{
				if (net.Players[i].Id == net.PlayerId && !string.IsNullOrEmpty(net.Players[i].Name))
				{
					return net.Players[i].Name;
				}
			}
		}
		return net.AccountName;
	}

	/// <summary>PUN lobby friends; the social layer is a later phase, so the list is empty for now.</summary>
	public static List<FriendInfo> Friends { get; internal set; }

	// ------------------------------------------------------------------ room

	public static Room room
	{
		get
		{
			NetClient net = Net;
			if (net == null || net.RoomId < 0)
			{
				return null;
			}
			string name = string.IsNullOrEmpty(net.RoomMap) ? "room-" + net.RoomId : net.RoomMap;
			RoomOptions options = new RoomOptions();
			options.MaxPlayers = (net.RoomMaxPlayers == 0) ? (byte)12 : net.RoomMaxPlayers;
			options.IsOpen = true;
			options.IsVisible = true;
			Room built = new Room(name, options);
			// GamePropertyKey.PlayerCount (252); the server never sends open/visible flags.
			Hashtable cache = new Hashtable();
			cache[(byte)252] = (byte)Mathf.Clamp(net.Players == null ? 0 : net.Players.Count, 0, 255);
			built.InternalCacheProperties(cache);
			WarnOnce("room.IsOpen/IsVisible", "protocol v8 has no open/visible flags, defaulted to true");
			return built;
		}
	}

	public static bool inRoom
	{
		get
		{
			NetClient net = Net;
			return net != null && net.RoomId >= 0 && net.CurrentState == NetClient.State.Ready;
		}
	}

	// -------------------------------------------------------------- connection

	public static bool connected
	{
		get
		{
			NetClient net = Net;
			if (net == null)
			{
				return false;
			}
			// Authenticating means the socket is open and the handshake is on
			// the wire; Ready means the server accepted us. Reconnecting is the
			// retry timer, so the link is down there.
			return net.CurrentState == NetClient.State.Authenticating || net.CurrentState == NetClient.State.Ready;
		}
	}

	public static bool connecting
	{
		get
		{
			NetClient net = Net;
			return net != null && (net.CurrentState == NetClient.State.Connecting || net.CurrentState == NetClient.State.Searching);
		}
	}

	public static ClientState connectionStateDetailed
	{
		get
		{
			NetClient net = Net;
			if (net == null)
			{
				return ClientState.Disconnected;
			}
			switch (net.CurrentState)
			{
			case NetClient.State.Searching:
				// LAN discovery runs before any socket is opened.
				return ClientState.ConnectingToNameServer;
			case NetClient.State.Connecting:
				return ClientState.ConnectingToMasterserver;
			case NetClient.State.Authenticating:
				return ClientState.Authenticating;
			case NetClient.State.Ready:
				return ClientState.Joined;
			case NetClient.State.Reconnecting:
				return ClientState.ConnectingToMasterserver;
			default:
				return ClientState.Disconnected;
			}
		}
	}

	/// <summary>
	/// PUN's "which peer is answering". v8 has a single server: the same socket
	/// answers the roster and hosts the rooms, so this is MasterServer outside a
	/// room and GameServer inside one, which is what PUN reports in the same two
	/// situations.
	/// </summary>
	public static ServerConnection Server
	{
		get
		{
			return inRoom ? ServerConnection.GameServer : ServerConnection.MasterServer;
		}
	}

	public static bool offlineMode
	{
		get
		{
			return isOfflineMode;
		}		set
		{
			isOfflineMode = value;
			if (value)
			{
				WarnOnce("offlineMode", "offline rooms are gone in 5.0.5; the flag is stored but changes nothing");
			}
		}
	}

	public static AuthenticationValues AuthValues
	{
		get
		{
			return m_authValues;
		}
		set
		{
			m_authValues = value;
			if (value != null)
			{
				WarnOnce("AuthValues", "protocol v8 authenticates with the account token, PUN auth values are ignored");
			}
		}
	}

	/// <summary>Round trip of the last CPing/SPong, 0 while not connected.</summary>
	public static int GetPing()
	{
		NetClient net = Net;
		return (net == null) ? 0 : net.PingMs;
	}

	/// <summary>
	/// Milliseconds. NetClient keeps no server clock (SPong carries only the
	/// echo), so this is local milliseconds since startup: good for deltas,
	/// not comparable with the server timeline.
	/// </summary>
	public static int ServerTimestamp
	{
		get
		{
			WarnOnce("ServerTimestamp", "no server clock in protocol v8, using local milliseconds since startup");
			return (int)(Time.realtimeSinceStartup * 1000.0);
		}
	}

	/// <summary>Same clock as ServerTimestamp, expressed in seconds like PUN's time.</summary>
	public static double time
	{
		get
		{
			return ServerTimestamp / 1000.0;
		}
	}

	// ---------------------------------------------------------------- tuning

	public static bool automaticallySyncScene
	{
		get
		{
			return m_automaticallySyncScene;
		}
		set
		{
			m_automaticallySyncScene = value;
			if (value)
			{
				WarnOnce("automaticallySyncScene", "map changes come from SMapChange, no scene sync is needed");
			}
		}
	}

	public static bool autoCleanUpPlayerObjects
	{
		get
		{
			return m_autoCleanUpPlayerObjects;
		}
		set
		{
			m_autoCleanUpPlayerObjects = value;
			if (value)
			{
				WarnOnce("autoCleanUpPlayerObjects", "view cleanup is owned by NetPlayers; the flag does nothing");
			}
		}
	}

	public static bool autoJoinLobby
	{
		get
		{
			ServerSettings settings = Settings;
			return settings != null && settings.JoinLobby;
		}
		set
		{
			ServerSettings settings = Settings;
			if (settings != null)
			{
				settings.JoinLobby = value;
			}
			if (value)
			{
				WarnOnce("autoJoinLobby", "protocol v8 has no lobby: the room list is in NetClient.Rooms");
			}
		}
	}

	public static bool EnableLobbyStatistics
	{
		get
		{
			ServerSettings settings = Settings;
			if (settings != null)
			{
				return settings.EnableLobbyStatistics || m_enableLobbyStatistics;
			}
			return m_enableLobbyStatistics;
		}
		set
		{
			m_enableLobbyStatistics = value;
			ServerSettings settings = Settings;
			if (settings != null)
			{
				settings.EnableLobbyStatistics = value;
			}
			WarnOnce("EnableLobbyStatistics", "lobby statistics are not part of protocol v8");
		}
	}

	/// <summary>PUN send rate in packets per second; the 5.0.5 protocol ticks at 30 Hz.</summary>
	public static int sendRate
	{
		get
		{
			NetClient net = Net;
			if (net != null && net.TickRate > 0)
			{
				return net.TickRate;
			}
			return m_sendRate;
		}
		set
		{
			m_sendRate = Mathf.Max(1, value);
			WarnOnce("sendRate", "the protocol ticks at the server TickRate, the value is stored only");
		}
	}

	public static int sendRateOnSerialize
	{
		get
		{
			return m_sendRateOnSerialize;
		}
		set
		{
			m_sendRateOnSerialize = Mathf.Max(1, value);
			WarnOnce("sendRateOnSerialize", "snapshots are server driven, the value is stored only");
		}
	}

	public static bool isMessageQueueRunning
	{
		get
		{
			return m_isMessageQueueRunning;
		}
		set
		{
			m_isMessageQueueRunning = value;
		}
	}

	// ----------------------------------------------------------------- rooms

	/// <summary>
	/// Room list as PUN hands it out: one RoomInfo per row of the server
	/// roster (SRoomList), built from the same numbers the room browser
	/// shows. Protocol v8 carries no open/visible flags, so both are true.
	/// </summary>
	public static RoomInfo[] GetRoomList()
	{
		NetClient net = Net;
		if (net == null || net.Rooms == null || net.Rooms.Length == 0)
		{
			return new RoomInfo[0];
		}
		RoomInfo[] list = new RoomInfo[net.Rooms.Length];
		for (int i = 0; i < net.Rooms.Length; i++)
		{
			NetClient.NetRoom row = net.Rooms[i];
			Hashtable props = new Hashtable();
			props[(byte)255] = row.Max;
			props[(byte)252] = row.Players;
			props[(byte)253] = true;
			props[(byte)254] = true;
			string name = string.IsNullOrEmpty(row.Name) ? "room-" + row.Id : row.Name;
			list[i] = new RoomInfo(name, props);
		}
		return list;
	}

	/// <summary>Leaving a room is a real protocol message (CLeaveRoom).</summary>
	public static void LeaveRoom()
	{
		NetClient net = Net;
		if (net == null)
		{
			return;
		}
		net.LeaveRoom();
	}

	/// <summary>Leaving the server is dropping the peer; AutoConnect brings it back.</summary>
	public static void Disconnect()
	{
		NetClient net = Net;
		if (net == null)
		{
			return;
		}
		if (net.RoomId >= 0)
		{
			net.LeaveRoom();
		}
		net.GoOffline();
	}

	/// <summary>Protocol v8 has no cloud regions: the call falls through to discovery.</summary>
	public static bool ConnectToRegion(CloudRegionCode region, string gameVersion, string appId = null)
	{
		WarnOnce("ConnectToRegion", "protocol v8 connects by LAN discovery or a stored address, there are no cloud regions");
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		net.AutoConnect();
		return true;
	}

	public static bool ConnectToBestCloudServer(string gameVersion, string appId = null)
	{
		WarnOnce("ConnectToBestCloudServer", "protocol v8 connects by LAN discovery or a stored address, there is no region ping");
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		net.AutoConnect();
		return true;
	}

	// ------------------------------------------------------ not ported yet

	/// <summary>Step 3: NetClient.CreateRoom carries name, password, mode, map and slots.</summary>
	public static bool CreateRoom(string roomName)
	{
		WarnOnce("CreateRoom", "room creation moves onto NetClient.CreateRoom in step 3, the PUN call did nothing");
		return false;
	}

	public static bool CreateRoom(string roomName, RoomOptions roomOptions, TypedLobby typedLobby)
	{
		WarnOnce("CreateRoom(options)", "room creation moves onto NetClient.CreateRoom in step 3, the PUN call did nothing");
		return false;
	}

	public static bool JoinRoom(string roomName)
	{
		WarnOnce("JoinRoom", "joining goes through NetClient.JoinRoom(roomId, password) in step 3");
		return false;
	}

	public static bool JoinOrCreateRoom(string roomName, RoomOptions roomOptions, TypedLobby typedLobby)
	{
		WarnOnce("JoinOrCreateRoom", "joining goes through NetClient.JoinRoom(roomId, password) in step 3");
		return false;
	}

	public static bool RaiseEvent(byte eventCode, object eventContent, bool sendReliable, RaiseEventOptions raiseEventOptions)
	{
		WarnOnce("RaiseEvent", "mode events are server relayed, the PUN event path is step 3");
		return false;
	}

	/// <summary>
	/// v8 has no per-target RPC: the target is accepted and ignored, the route
	/// table in PhotonRpc decides what the call becomes. Unknown names and
	/// server-owned names are logged and refused there.
	/// </summary>
	public static void RPC(PhotonView view, string methodName, PhotonTargets target, bool encrypt, params object[] parameters)
	{
		PhotonRpc.Send(methodName, parameters);
	}

	public static void RPC(PhotonView view, string methodName, PhotonPlayer targetPlayer, bool encrypt, params object[] parameters)
	{
		PhotonRpc.Send(methodName, parameters);
	}

	public static GameObject Instantiate(string prefabName, Vector3 position, Quaternion rotation, int group)
	{
		WarnOnce("Instantiate", "network objects are spawned by NetPlayers, Instantiate over the wire is step 3");
		return null;
	}

	public static void RemoveRPCs(PhotonPlayer player)
	{
		WarnOnce("RemoveRPCs", "PUN buffered RPCs do not exist, events are not relayed yet");
	}

	public static void DestroyPlayerObjects(PhotonPlayer player)
	{
		WarnOnce("DestroyPlayerObjects", "network objects are owned by NetPlayers, the PUN destroy path is step 3");
	}

	public static bool CloseConnection(PhotonPlayer kickPlayer)
	{
		WarnOnce("CloseConnection", "kicking is an admin action on the server, the client has no such op");
		return false;
	}

	public static void SetMasterClient(PhotonPlayer player)
	{
		WarnOnce("SetMasterClient", "protocol v8 is server authoritative, there is no master client");
	}

	public static void LoadLevel(string sceneName)
	{
		UnityEngine.SceneManagement.SceneManager.LoadScene(sceneName);
	}

	public static void LoadLevel(int levelNumber)
	{
		UnityEngine.SceneManagement.SceneManager.LoadScene(levelNumber);
	}

	// --------------------------------------------------------------- obsolete

	public static void SetInterestGroups(byte group, bool enabled)
	{
		WarnOnce("SetInterestGroups", "interest groups are not part of protocol v8");
	}

	public static void SetInterestGroups(byte[] disableGroups, byte[] enableGroups)
	{
		WarnOnce("SetInterestGroups[]", "interest groups are not part of protocol v8");
	}

	public static void SetSendingEnabled(int group, bool enabled)
	{
		WarnOnce("SetSendingEnabled", "interest groups are not part of protocol v8");
	}

	public static void SetSendingEnabled(byte group, bool enabled)
	{
		WarnOnce("SetSendingEnabled(byte)", "interest groups are not part of protocol v8");
	}

	public static void SetSendingEnabled(int[] enableGroups, int[] disableGroups)
	{
		WarnOnce("SetSendingEnabled[]", "interest groups are not part of protocol v8");
	}

	public static void SetSendingEnabled(byte[] disableGroups, byte[] enableGroups)
	{
		WarnOnce("SetSendingEnabled(byte[])", "interest groups are not part of protocol v8");
	}

	public static void SwitchToProtocol(ConnectionProtocol cp)
	{
		WarnOnce("SwitchToProtocol", "protocol v8 is fixed: LiteNetLib UDP, version " + NetProtocol.Version);
	}
}
