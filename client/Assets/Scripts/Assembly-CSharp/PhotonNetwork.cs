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

	/// <summary>
	/// PUN's app version string. The v8 handshake carries NetProtocol.Version in
	/// CHello, so this stays informational: it reports the wire version when
	/// nothing set it, which is what the log and the about-screen show.
	/// </summary>
	public static string gameVersion
	{
		get
		{
			// Always the wire version: in v8 the handshake carries NetProtocol.Version
			// in CHello and the server rejects anything else, so a PUN version string
			// would be a lie the about-screen and the logs would repeat.
			return NetProtocol.Version.ToString();
		}
		set
		{
			m_gameVersion = value;
			WarnOnce("gameVersion", "v8 negotiates NetProtocol.Version (" + NetProtocol.Version + "), the PUN version string is informational");
		}
	}

	private static string m_gameVersion = NetProtocol.Version.ToString();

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

	// Server clock anchor from SServerInfo (uptime in whole seconds).
	private static long m_serverClockAtInfo;
	private static float m_serverClockLocal;
	private static bool m_hasServerClock;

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
	/// Actor number the local player owns outside a server room. Protocol v8
	/// numbers actors inside the room; a local session (tutorial, range) has no
	/// room and no SJoinOk, so PUN's offline actor 1 is used instead and the
	/// view ids / isMine checks stay consistent with PhotonNetwork.Instantiate.
	/// </summary>
	private const ushort LocalActorId = 1;

	/// <summary>
	/// Actor number of the local player: the server roster id when a room is
	/// joined, the offline actor in a local session, 0 when there is neither.
	/// PhotonView.isMine, PhotonView.owner and PhotonPlayer.Find all reach the
	/// local player through this number, so it has to be the same in one place.
	/// </summary>
	private static ushort EffectivePlayerId(NetClient net)
	{
		if (net == null)
		{
			return 0;
		}
		if (net.PlayerId > 0)
		{
			return net.PlayerId;
		}
		if (net.LocalSession)
		{
			return LocalActorId;
		}
		return 0;
	}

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
			return Row(net, EffectivePlayerId(net), LocalName(net), null);
		}
	}

	/// <summary>Everyone the server roster reports, local player included, sorted by id.</summary>
	public static PhotonPlayer[] playerList
	{
		get
		{
			NetClient net = Net;
			if (net == null)
			{
				return new PhotonPlayer[0];
			}
			if (net.Players == null || net.Players.Count == 0)
			{
				// A local session has no server roster, but the game still asks
				// for itself through PhotonPlayer.Find (PhotonView.owner,
				// ControllerManager.Awake): the local actor is the whole roster.
				if (!net.LocalSession)
				{
					return new PhotonPlayer[0];
				}
				return new PhotonPlayer[1] { Row(net, LocalActorId, LocalName(net), null) };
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
			list[i] = Row(net, row);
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
			NetClient net = Net;
			if (net != null && net.IsReady)
			{
				// CSetName; a name shorter than the protocol allows is refused
				// by NetClient.NameDenied with the same text the server would use.
				net.SetName(value);
				return;
			}
			WarnOnce("playerName.set", "stored locally; the rename is sent with the next CSetName after the handshake");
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
		if (!string.IsNullOrEmpty(net.AccountName))
		{
			return net.AccountName;
		}
		// Local session: no SPlayers row exists and the socket may never have
		// been up, so the offline profile is the only source of a name.
		if (net.LocalSession && AccountManager.instance != null && AccountManager.instance.Data != null)
		{
			return AccountManager.instance.Data.AccountName;
		}
		return net.AccountName;
	}


	/// <summary>
	/// PUN-shaped row for one roster entry, with the numbers the game reads
	/// through the PhotonCustomValue extensions (team, kills, deaths, level,
	/// clan, account id). The local row also carries AccountManager.PlayerID:
	/// GameManager validates it after the spawn and would leave the room with
	/// an empty id.
	/// </summary>
	private static PhotonPlayer Row(NetClient net, NetClient.PlayerInfo row)
	{
		bool isLocal = net != null && row.Id == net.PlayerId;
		string account = isLocal ? AccountManager.PlayerID : string.Empty;
		return Row(net, row.Id, row.Name, row, row.Team, row.Alive, row.Kills, row.Deaths, row.Level, row.Clan, account);
	}

	private static PhotonPlayer Row(NetClient net, ushort id, string name, NetClient.PlayerInfo row)
	{
		bool isLocal = net != null && id == EffectivePlayerId(net);
		string account = isLocal ? AccountManager.PlayerID : string.Empty;
		if (row == null)
		{
			return Row(net, id, name, null, 0, false, 0, 0, 0, string.Empty, account);
		}
		return Row(net, id, name, row, row.Team, row.Alive, row.Kills, row.Deaths, row.Level, row.Clan, account);
	}

	private static PhotonPlayer Row(NetClient net, ushort id, string name, NetClient.PlayerInfo row, byte team, bool alive, int kills, int deaths, int level, string clan, string accountId)
	{
		bool isLocal = net != null && id == EffectivePlayerId(net);
		PhotonPlayer player = new PhotonPlayer(isLocal, id, name ?? string.Empty);
				int ping = 0;
		if (isLocal && net != null)
		{
			ping = net.PingMs;
		}
		Hashtable props = PhotonCustomValue.NetRowProperties(team, alive, kills, deaths, level, clan, accountId, ping);
		foreach (object key in props.Keys)
		{
			player.CustomProperties[key] = props[key];
		}
		return player;
	}

	/// <summary>PUN lobby friends; the social layer is a later phase, so the list is empty for now.</summary>
	public static List<FriendInfo> Friends { get; internal set; }

	// ------------------------------------------------------------------ room

	public static Room room
	{
		get
		{
			NetClient net = Net;
			if (net == null)
			{
				return null;
			}
			// An offline tutorial/range match has no server room, but the game
			// still asks the room for its mode and map, so the local session
			// answers with the values CreateRoom was called with.
			bool local = net.LocalSession;
			if (net.RoomId < 0 && !local)
			{
				return null;
			}
			string name;
			if (!string.IsNullOrEmpty(m_roomName))
			{
				name = m_roomName;
			}
			else if (!string.IsNullOrEmpty(net.RoomMap))
			{
				name = net.RoomMap;
			}
			else
			{
				name = "room-" + net.RoomId;
			}
			RoomOptions options = new RoomOptions();
			options.MaxPlayers = (net.RoomMaxPlayers == 0) ? (byte)12 : net.RoomMaxPlayers;
			options.IsOpen = true;
			options.IsVisible = true;
			Room built = new Room(name, options);
			string map = string.IsNullOrEmpty(net.RoomMap) ? m_localMap : net.RoomMap;
			int players = (net.Players == null) ? 0 : net.Players.Count;
			NetClient.NetRoom self = default(NetClient.NetRoom);
			self.Id = net.RoomId;
			self.Name = name;
			self.Mode = net.RoomMode;
			self.Map = map;
			self.Players = (byte)Mathf.Clamp(players, 0, 255);
			self.Max = options.MaxPlayers;
			self.State = net.RoomState;
			self.OnlyWeaponId = net.OnlyWeaponId;
			Hashtable cache = NetRoomRows.Properties(self);
			cache[PhotonCustomValue.roundStateKey] = net.RoomState;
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
	/// Server timeline in milliseconds.
	///
	/// SServerInfo carries Now: the server's uptime in whole seconds at the
	/// moment of the handshake. That anchor plus local elapsed time gives a
	/// clock the whole room shares to second precision, which is what the round
	/// timers compare against. Without the handshake the local stopwatch is
	/// used and the fallback is logged once.
	/// </summary>
	public static int ServerTimestamp
	{
		get
		{
			if (!m_hasServerClock)
			{
				WarnOnce("ServerTimestamp", "no SServerInfo yet, using local milliseconds since startup");
				return (int)(Time.realtimeSinceStartup * 1000.0);
			}
			double seconds = m_serverClockAtInfo + (Time.realtimeSinceStartup - m_serverClockLocal);
			return (int)(seconds * 1000.0);
		}
	}

	/// <summary>Called when SServerInfo lands: the only server clock v8 exposes.</summary>
	internal static void NoteServerClock(long serverSeconds)
	{
		m_serverClockAtInfo = serverSeconds;
		m_serverClockLocal = Time.realtimeSinceStartup;
		m_hasServerClock = true;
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
	/// The custom keys the UI reads (s, g, o, p) are filled from the row:
	/// map, mode, only-mode weapon and "has a password" (never the password
	/// itself, v8 does not send it).
	/// </summary>
	public static RoomInfo[] GetRoomList()
	{
		NetClient net = Net;
		RoomIds.Clear();
		if (net == null || net.Rooms == null || net.Rooms.Length == 0)
		{
			return new RoomInfo[0];
		}
		RoomInfo[] list = new RoomInfo[net.Rooms.Length];
		for (int i = 0; i < net.Rooms.Length; i++)
		{
			NetClient.NetRoom row = net.Rooms[i];
			string name = NetRoomRows.Name(row);
			// One row builder for the facade and the browser (NetRoomRows.cs):
			// keys 255/252/253/254, the game keys and "roomId".
			list[i] = new RoomInfo(name, NetRoomRows.Properties(row));
			if (!RoomIds.ContainsKey(name))
			{
				RoomIds[name] = row.Id;
			}
			else
			{
				WarnOnce("roomlist:duplicate:" + name, "two rooms are called '" + name + "', joining by name takes the first one (id " + RoomIds[name] + ")");
			}
		}
		return list;
	}

	/// <summary>Id of a room from the last SRoomList, -1 when it is gone.</summary>
	private static int ResolveRoomId(NetClient net, string roomName)
	{
		string name = roomName ?? string.Empty;
		if (RoomIds.Count == 0 && net.Rooms != null)
		{
			for (int i = 0; i < net.Rooms.Length; i++)
			{
				if (!RoomIds.ContainsKey(NetRoomRows.Name(net.Rooms[i])))
				{
					RoomIds[NetRoomRows.Name(net.Rooms[i])] = net.Rooms[i].Id;
				}
			}
		}
		int id;
		if (RoomIds.TryGetValue(name, out id))
		{
			return id;
		}
		// "room-<id>" is how we name rows without a server name.
		if (name.StartsWith("room-", StringComparison.Ordinal))
		{
			int parsed;
			if (int.TryParse(name.Substring(5), out parsed))
			{
				return parsed;
			}
		}
		return -1;
	}

	/// <summary>Leaving a room is a real protocol message (CLeaveRoom).</summary>
	public static void LeaveRoom()
	{
		NetClient net = Net;
		if (net == null)
		{
			return;
		}
		// The PUN callbacks (OnLeftRoom among them) are delivered synchronously
		// inside this call, and they still have to see the offline flag:
		// GameManager picks the menu path by it. Clearing the flag afterwards is
		// what returns the client to the online menu — a stale true would turn
		// the next CreateRoom into another local session.
		net.LeaveRoom();
		m_roomName = string.Empty;
		m_localMap = string.Empty;
		isOfflineMode = false;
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

	// ------------------------------------------------------ rooms (v8)

	/// <summary>Name of the room we created or joined, reported as Room.Name.</summary>
	private static string m_roomName;

	/// <summary>Map of an offline (local session) match: no server mirrors it.</summary>
	private static string m_localMap = string.Empty;

	/// <summary>Name -> room id of the last SRoomList, used to join by name.</summary>
	private static readonly Dictionary<string, int> RoomIds = new Dictionary<string, int>(32);

	private static string StringProp(Hashtable table, string key)
	{
		if (table == null || !table.ContainsKey(key))
		{
			return string.Empty;
		}
		object value = table[key];
		return (value is string) ? (string)value : string.Empty;
	}

	private static byte ByteProp(Hashtable table, string key, byte fallback)
	{
		if (table == null || !table.ContainsKey(key))
		{
			return fallback;
		}
		object value = table[key];
		if (value is byte)
		{
			return (byte)value;
		}
		if (value is int)
		{
			return (byte)Mathf.Clamp((int)value, 0, 255);
		}
		return fallback;
	}

	/// <summary>PUN's short form: room with default options (TDM, current map, 12 slots).</summary>
	public static bool CreateRoom(string roomName)
	{
		RoomOptions options = new RoomOptions();
		options.MaxPlayers = 12;
		options.IsOpen = true;
		options.IsVisible = true;
		return CreateRoom(roomName, options, null);
	}

	/// <summary>
	/// Room creation through CCreateRoom: name, password, mode, map, slots and
	/// the only-mode weapon. In offline mode the call opens a local session
	/// instead (tutorial, range), because a server room cannot exist there.
	/// </summary>
	public static bool CreateRoom(string roomName, RoomOptions roomOptions, TypedLobby typedLobby)
	{
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		string name = string.IsNullOrEmpty(roomName) ? "room" : roomName;
		Hashtable custom = (roomOptions == null) ? null : roomOptions.CustomRoomProperties;
		string password = StringProp(custom, PhotonCustomValue.passwordKey);
		byte mode = ByteProp(custom, PhotonCustomValue.gameModeKey, (byte)GameMode.TeamDeathmatch);
		string map = StringProp(custom, PhotonCustomValue.sceneNameKey);
		if (string.IsNullOrEmpty(map))
		{
			map = SceneManagerHelper.ActiveSceneName;
		}
		byte maxPlayers = (roomOptions == null || roomOptions.MaxPlayers == 0) ? (byte)12 : roomOptions.MaxPlayers;
		int onlyWeapon = ByteProp(custom, PhotonCustomValue.onlyWeaponKey, 0);
		m_roomName = name;
		m_localMap = map;
		if (isOfflineMode || net.LocalSession)
		{
			net.BeginLocalSession();
			VlalLog.Info("[PhotonNetwork] CreateRoom('" + name + "') offline: local session, map " + map);
			return true;
		}
		if (!net.IsReady)
		{
			WarnOnce("CreateRoom:offline", "CreateRoom while no server link is ready, nothing was sent");
			return false;
		}
		net.CreateRoom(name, password, mode, map, maxPlayers, onlyWeapon);
		return true;
	}

	/// <summary>
	/// Join by room name: the id comes from the last SRoomList (the list the
	/// room browser showed), then CJoinRoom carries id and password.
	/// </summary>
	public static bool JoinRoom(string roomName)
	{
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		if (!net.IsReady)
		{
			WarnOnce("JoinRoom:offline", "JoinRoom while no server link is ready, nothing was sent");
			return false;
		}
		int id = ResolveRoomId(net, roomName);
		if (id < 0)
		{
			WarnOnce("JoinRoom:missing:" + roomName, "room '" + roomName + "' is not in SRoomList, ask for the list first (JoinLobby)");
			return false;
		}
		// v8 checks the password on the server. The 5.0.5 UI has no password
		// field, so a protected room answers SJoinDeny(DenyPassword) with text;
		// sending a guessed password would be worse than the server's answer.
		net.JoinRoom(id, string.Empty);
		m_roomName = roomName;
		WarnOnce("JoinRoom:password", "protected rooms need a password the 5.0.5 UI never asks for: the server answers SJoinDeny(3) and its text is shown");
		return true;
	}

	/// <summary>Join when the room exists, create it otherwise (PUN semantics).</summary>
	public static bool JoinOrCreateRoom(string roomName, RoomOptions roomOptions, TypedLobby typedLobby)
	{
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		if (net.IsReady && ResolveRoomId(net, roomName) >= 0)
		{
			return JoinRoom(roomName);
		}
		return CreateRoom(roomName, roomOptions, typedLobby);
	}

	/// <summary>v8 has no lobby state: the call only asks for the room list.</summary>
	public static bool JoinLobby(TypedLobby typedLobby)
	{
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		if (!net.IsReady)
		{
			WarnOnce("JoinLobby:offline", "JoinLobby while no server link is ready, nothing was sent");
			return false;
		}
		net.RequestRooms();
		WarnOnce("JoinLobby", "v8 has no lobby state, JoinLobby only requests the room list (CRoomList, every mode)");
		return true;
	}

	// ------------------------------------------------------ not ported yet

	public static bool RaiseEvent(byte eventCode, object eventContent, bool sendReliable, RaiseEventOptions raiseEventOptions)
	{
		return PhotonEvents.Raise(eventCode, eventContent, sendReliable, raiseEventOptions);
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

	/// <summary>
	/// Allocates a view id for an actor: actorId * ViewIdStride + index, first
	/// index that is free in the local registry (1..999). The server has no
	/// view-id message, so the client allocates from this rule and every peer
	/// derives the owner from the id the same way.
	/// </summary>
	public static int AllocateViewID(int actorId)
	{
		NetClient net = Net;
		int actor = actorId;
		if (actor <= 0)
		{
			// Same rule as PhotonNetwork.player: the roster id in a room, the
			// offline actor in a local session.
			actor = EffectivePlayerId(net);
		}
		if (actor <= 0)
		{
			WarnOnce("AllocateViewID:actor", "no actor id yet (server roster not received), view id not allocated");
			return 0;
		}
		for (int index = 1; index <= NetPeerBridge.MaxViewIndex; index++)
		{
			int candidate = actor * NetPeerBridge.ViewIdStride + index;
			if (networkingPeer.GetPhotonView(candidate) == null)
			{
				return candidate;
			}
		}
		UnityEngine.Debug.LogError("[PhotonNetwork] actor " + actor + " used all " + NetPeerBridge.MaxViewIndex + " view ids");
		VlalLog.Info("[PhotonNetwork] AllocateViewID: actor " + actor + " exhausted its view id range");
		return 0;
	}

	/// <summary>
	/// Local instantiation under a network view id.
	///
	/// Protocol v8 spawns players from the server roster (SPlayers), so there is
	/// no "spawn this object for everyone" message: the call creates the prefab
	/// locally (the only caller is GameManager spawning the local
	/// Player/ControllerManager) and gives it a view id, which is what PUN did
	/// on the owner side as well.
	/// </summary>
	public static GameObject Instantiate(string prefabName, Vector3 position, Quaternion rotation, int group)
	{
		GameObject prefab = LoadPrefab(prefabName);
		if (prefab == null)
		{
			return null;
		}
		// The view id and the owner have to be in place *before* the clone's Awake
		// runs: ControllerManager.Awake asks photonView.isMine and photonView.owner,
		// and a PUN clone only carries ownerId 0 until Instantiate writes the real
		// actor. Unity runs Awake inside Object.Instantiate, so the prefab is cloned
		// inactive, numbered, and activated afterwards: Awake then sees the local
		// actor as its owner instead of nobody (that was the offline regression:
		// isMine false, owner null, no PlayerInput, dead buttons).
		bool prefabActive = prefab.activeSelf;
		if (prefabActive)
		{
			prefab.SetActive(false);
		}
		GameObject instance;
		try
		{
			instance = UnityEngine.Object.Instantiate(prefab, position, rotation);
		}
		finally
		{
			if (prefabActive)
			{
				prefab.SetActive(true);
			}
		}
		instance.name = prefabName;
		PhotonView view = instance.GetComponent<PhotonView>();
		NetClient net = Net;
		// The owner has to be the actor PhotonNetwork.player reports, otherwise
		// PhotonView.isMine answers false for the local object: a local session
		// has no server roster and no PlayerId, so it falls back to the offline
		// actor instead of a bare 1 that player never carries.
		int actor = EffectivePlayerId(net);
		if (actor <= 0)
		{
			actor = LocalActorId;
		}
		if (view != null)
		{
			int id = AllocateViewID(actor);
			if (id == 0)
			{
				UnityEngine.Object.Destroy(instance);
				return null;
			}
			view.viewID = id;
			view.ownerId = actor;
		}
		else
		{
			WarnOnce("Instantiate:noview:" + prefabName, "prefab '" + prefabName + "' has no PhotonView, instantiated as a plain local object");
		}
		// Awake/OnEnable run here, with viewID and ownerId already set. A prefab
		// that is inactive in Resources keeps its clone inactive (PUN did the same).
		if (prefabActive && !instance.activeSelf)
		{
			instance.SetActive(true);
		}
		return instance;
	}

	private static GameObject LoadPrefab(string prefabName)
	{
		if (string.IsNullOrEmpty(prefabName))
		{
			WarnOnce("Instantiate:noname", "Instantiate without a prefab name");
			return null;
		}
		GameObject prefab = Resources.Load<GameObject>(prefabName);
		if (prefab != null)
		{
			return prefab;
		}
		string lower = prefabName.ToLowerInvariant();
		if (!string.Equals(lower, prefabName, StringComparison.Ordinal))
		{
			prefab = Resources.Load<GameObject>(lower);
			if (prefab != null)
			{
				WarnOnce("Instantiate:case:" + prefabName, "prefab '" + prefabName + "' is stored as '" + lower + "' in Resources");
				return prefab;
			}
		}
		WarnOnce("Instantiate:missing:" + prefabName, "prefab '" + prefabName + "' is not in Resources");
		UnityEngine.Debug.LogError("[PhotonNetwork] Instantiate: prefab '" + prefabName + "' not found in Resources");
		return null;
	}

	/// <summary>Destroys a local object; remote-owned views belong to the server roster.</summary>
	public static void Destroy(PhotonView targetView)
	{
		if (targetView == null)
		{
			return;
		}
		NetClient net = Net;
		if (net != null && targetView.ownerId != 0 && targetView.ownerId != net.PlayerId)
		{
			WarnOnce("Destroy:remote", "view " + targetView.viewID + " belongs to actor " + targetView.ownerId + "; v8 removes remote objects only when the roster says so, the local copy stays");
			return;
		}
		networkingPeer.LocalCleanPhotonView(targetView);
		UnityEngine.Object.Destroy(targetView.gameObject);
	}

	public static void Destroy(GameObject targetGo)
	{
		if (targetGo == null)
		{
			return;
		}
		PhotonView view = targetGo.GetComponent<PhotonView>();
		if (view != null)
		{
			Destroy(view);
			return;
		}
		UnityEngine.Object.Destroy(targetGo);
	}

	/// <summary>v8 relays no buffered RPCs, so a per-actor RPC buffer does not exist.</summary>
	public static void RemoveRPCs(PhotonPlayer player)
	{
		WarnOnce("RemoveRPCs", "v8 has no buffered RPCs, nothing to remove for actor " + (player == null ? "?" : player.ID.ToString()));
	}

	/// <summary>Removes the local copies of the views an actor owns (level change, disconnect).</summary>
	public static void DestroyPlayerObjects(PhotonPlayer player)
	{
		if (player == null)
		{
			WarnOnce("DestroyPlayerObjects:null", "DestroyPlayerObjects without a player");
			return;
		}
		NetClient net = Net;
		if (net != null && player.ID != net.PlayerId)
		{
			WarnOnce("DestroyPlayerObjects:remote", "actor " + player.ID + " is not local; v8 removes remote objects from the roster");
			return;
		}
		List<PhotonView> doomed = new List<PhotonView>();
		foreach (PhotonView view in networkingPeer.Views)
		{
			if (view != null && view.ownerId == player.ID)
			{
				doomed.Add(view);
			}
		}
		for (int i = 0; i < doomed.Count; i++)
		{
			PhotonView view = doomed[i];
			if (view == null)
			{
				continue;
			}
			networkingPeer.LocalCleanPhotonView(view);
			UnityEngine.Object.Destroy(view.gameObject);
		}
		VlalLog.Info("[PhotonNetwork] DestroyPlayerObjects(" + player.ID + "): " + doomed.Count + " local view(s) removed");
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
