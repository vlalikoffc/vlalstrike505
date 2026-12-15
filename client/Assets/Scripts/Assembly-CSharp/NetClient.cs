using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>
/// Transport and protocol core of the 5.0.5 client: LiteNetLib connection,
/// LAN discovery and manual IP, the room list, create/join/leave with the
/// leave flow (ack timeout + GoOffline, otherwise the server keeps a ghost
/// player), reconnects, and parsing of every v8 message.
///
/// F5.1 deliberately stops at the transport boundary: parsed gameplay data is
/// exposed as fields and C# events, it does not touch actors, HUD or the
/// account. The 5.0.5 tree does not have NetSetRoundState, ShowServerResult,
/// ApplyServerProfile, PlayerInput.IsJump or ControllerManager.ForceRemote —
/// those belong to mPhotonSettings/GameManager/ControllerManager, which are
/// F5.3/F5.4 files. See 14-f5-1-transport.md for the exact list.
/// </summary>
public sealed class NetClient : MonoBehaviour
{
	public enum State
	{
		Idle,
		Searching,
		Connecting,
		Authenticating,
		Ready,
		Reconnecting
	}

	/// <summary>One row of the server roster (SPlayers).</summary>
	public sealed class PlayerInfo
	{
		public ushort Id;
		public string Name = "";
		public byte Team;
		public bool Alive;
		public bool Zombie;
		public int Kills;
		public int Deaths;
		/// <summary>Account level from the trailer (trailerVersion 1, u8).</summary>
		public int Level;
		/// <summary>Numeric account key from the trailer, for friend matching.</summary>
		public int AccountKey;
		/// <summary>Character skin slots 0..8, 0 = default atlas sprite.</summary>
		public int Head;
		public int Body;
		public int Legs;
		/// <summary>Clan tag, empty when the player has none.</summary>
		public string Clan = "";
		/// <summary>Head slot, kept for the callers that want one skin number.</summary>
		public int Skin => Head;
	}

	/// <summary>One card of the server browser (SRoomList).</summary>
	public struct NetRoom
	{
		public int Id;
		public string Name;
		public byte Mode;
		public string Map;
		public byte Players;
		public byte Max;
		public bool HasPassword;
		public byte State;
		/// <summary>Only mode weapon id, 0 for every other mode.</summary>
		public ushort OnlyWeaponId;
	}

	public struct MatchResult
	{
		public int Kills;
		public int Deaths;
		public int Headshots;
		public long Money;
		public long Xp;
		public byte Mode;
	}

	public struct ServerInfo
	{
		public string Name;
		public int Version;
		public int TickRate;
		public int Rooms;
		public int Players;
		public int MaxRooms;
		public long Now;
	}

	public struct ShotPacket
	{
		public ushort ShooterId;
		public byte Slot;
		public Vector3 Origin;
		public Vector3 Direction;
		public Vector3 End;
		public ushort HitId;
		public bool Hit;
		public bool Headshot;
		public int WeaponId;
		public int SkinId;
	}

	public struct DeathPacket
	{
		public ushort VictimId;
		public string VictimName;
		public byte VictimTeam;
		public ushort KillerId;
		public string KillerName;
		public byte KillerTeam;
		public byte Slot;
		public bool Headshot;
		public int WeaponId;
		public int SkinId;
		public int Damage;
		public Vector3 Point;
	}

	public struct RespawnPacket
	{
		public ushort Id;
		public byte Team;
		public bool Zombie;
		public int Health;
		public int MaxHealth;
		public byte Slot;
		public Vector3 Position;
		public float Yaw;
	}

	public struct DamagePacket
	{
		public ushort TargetId;
		public ushort AttackerId;
		public int Amount;
		public int Health;
		public Vector3 Point;
	}

	public struct RoundPacket
	{
		public byte State;
		public int Blue;
		public int Red;
		public float Timer;
		public string Message;
	}

	public struct WeaponPacket
	{
		public ushort Id;
		public byte Slot;
		public int WeaponId;
		public int SkinId;
	}

	public struct ChatPacket
	{
		public ushort Id;
		public string Name;
		public byte Team;
		public string Text;
	}

	public struct WeaponStatePacket
	{
		public byte Slot;
		public int Mag;
		public int Reserve;
		public int MagMax;
		public bool Reloading;
		public int ReloadEndMs;
		public int WeaponId;
	}

	public static NetClient Instance { get; private set; }

	public State CurrentState { get; private set; }
	public bool IsReady => CurrentState == State.Ready;
	/// <summary>True while a tutorial/range/offline match owns the game: gameplay
	/// packets from a stale room are ignored and no input is sent.</summary>
	public bool LocalSession { get; private set; }
	public string StatusText = "";

	// --- account, from SHello / SProfile -------------------------------
	public string AccountId = "";
	public string AccountName = "";
	public string Clan = "";
	public long Currency;
	public long Xp;
	public int Level = 1;
	public int Kills;
	public int Deaths;
	public int Headshots;
	public long Gold;
	public int ItemsCount;
	public int SkinHead;
	public int SkinBody;
	public int SkinLegs;
	public bool HasProfile;

	public int PingMs;

	// --- server, from SHello / SServerInfo / SVersionMismatch ----------
	public string ServerName = "";
	public int ServerVersion;
	public ServerInfo Info;
	/// <summary>Version the server reported in SVersionMismatch (118), 0 otherwise.</summary>
	public int MismatchServerVersion;
	public string MismatchText = "";

	// --- room ---------------------------------------------------------
	public NetRoom[] Rooms = new NetRoom[0];
	public ushort PlayerId;
	public int RoomId = -1;
	public string RoomMap = "";
	public string RoomCategory = "";
	public byte RoomMode;
	public byte MyTeam;
	public ushort OnlyWeaponId;
	public Vector3 Spawn;
	public float SpawnYaw;
	public int TickRate = 30;
	public byte RoomState;
	public byte RoomMaxPlayers = 12;
	public ushort ScoreBlue;
	public ushort ScoreRed;
	public float RoundTimer;
	public readonly List<PlayerInfo> Players = new List<PlayerInfo>();

	// --- match result (SMatchResult) ----------------------------------
	public bool HasMatchResult;
	public MatchResult Match;

	/// <summary>Last SJoinDeny reason code, see NetProtocol.Deny*.</summary>
	public byte LastDenyCode;

	// --- events -------------------------------------------------------
	public event Action Ready;
	public event Action RoomsUpdated;
	public event Action Joined;
	public event Action Left;
	public event Action Disconnected;
	public event Action NameRequired;
	public event Action<string> Denied;
	public event Action<string> NameAccepted;
	public event Action<string> NameDenied;
	public event Action<int, string> VersionMismatch;
	public event Action<ServerInfo> ServerInfoUpdated;
	public event Action<MatchResult> MatchEnded;
	public event Action<string, string> MapChanged;
	public event Action<ChatPacket> ChatReceived;
	public event Action<RoundPacket> RoundChanged;
	public event Action<ShotPacket> ShotReceived;
	public event Action<DeathPacket> DeathReceived;
	public event Action<RespawnPacket> RespawnReceived;
	public event Action<DamagePacket> DamageReceived;
	public event Action<WeaponPacket> WeaponChanged;
	public event Action<WeaponStatePacket> WeaponStateUpdated;
	/// <summary>Mode and admin-relay events (kinds 8..20) with the raw body,
	/// so F5.4/F6 can decode them without another message number.</summary>
	public event Action<byte, byte[]> ModeEvent;
	public event Action<string> StatusChanged;

	private EventBasedNetListener _listener;
	private NetManager _net;
	private NetPeer _peer;
	private IPEndPoint _sessionEndpoint;
	private IPEndPoint _manualEndpoint;
	private string _token = "";

	private float _searchUntil;
	private float _nextBroadcast;
	private float _nextExternal;
	private float _nextReconnect;
	private float _nextPing;
	private float _nextRooms;
	private float _reconnectDelay = 1f;
	private bool _suppressReconnect;
	private bool _leaving;
	private float _leaveDeadline;
	private const float LeaveTimeout = 1.5f;
	private string _roomsSignature = "";
	private string _playersSignature = "";
	private byte _roomListFilter = NetProtocol.RoomListAllModes;

	private const float SearchWindow = 20f;
	private const float BroadcastInterval = 0.75f;
	private const float ExternalInterval = 4f;
	private const float RoomListInterval = 2f;

	/// <summary>Creates the client singleton (once) and keeps it across scenes.</summary>
	public static NetClient Ensure()
	{
		if (Instance != null)
		{
			return Instance;
		}
		GameObject go = new GameObject("NetClient");
		UnityEngine.Object.DontDestroyOnLoad(go);
		Instance = go.AddComponent<NetClient>();
		return Instance;
	}

	public static void EnsureNetPlayers()
	{
		if (NetPlayers.Instance == null)
		{
			GameObject go = new GameObject("NetPlayers");
			UnityEngine.Object.DontDestroyOnLoad(go);
			go.AddComponent<NetPlayers>();
		}
	}

	private void Awake()
	{
		VlalLog.Init();
		if (Instance != null && Instance != this)
		{
			UnityEngine.Object.Destroy(base.gameObject);
			return;
		}
		Instance = this;
		UnityEngine.Object.DontDestroyOnLoad(base.gameObject);

		_token = LoadToken();
		_manualEndpoint = LoadManualEndpoint();

		_listener = new EventBasedNetListener();
		_net = new NetManager(_listener)
		{
			UnconnectedMessagesEnabled = true,
			BroadcastReceiveEnabled = true,
			AutoRecycle = true,
			UpdateTime = 15,
			DisconnectTimeout = 15000
		};

		_listener.PeerConnectedEvent += OnPeerConnected;
		_listener.PeerDisconnectedEvent += OnPeerDisconnected;
		_listener.NetworkReceiveEvent += OnReceive;
		_listener.NetworkReceiveUnconnectedEvent += OnReceiveUnconnected;

		if (!_net.Start())
		{
			Debug.LogError("[Net] failed to start udp socket");
			SetStatus("UDP error");
		}
		else
		{
			Debug.Log("[Net] socket started, token=" + SafeTokenPrefix() + "...");
		}
		EnsureNetPlayers();
	}

	private void OnDestroy()
	{
		if (_net != null)
		{
			_net.Stop();
		}
		if (Instance == this)
		{
			Instance = null;
		}
	}

	private void OnApplicationPause(bool paused)
	{
		if (paused)
		{
			// Android kills the process without OnApplicationQuit; settings must
			// be on disk before that.
			PlayerPrefs.Save();
		}
	}

	private void OnApplicationQuit()
	{
		PlayerPrefs.Save();
	}

	private void Update()
	{
		if (_net == null)
		{
			return;
		}
		_net.PollEvents();

		float now = Time.unscaledTime;

		// Leave flow: the reliable CLeaveRoom either lands and the server
		// answers SLeft, or the ack never comes. In the second case the local
		// room is cleared and the socket dropped, otherwise the server keeps a
		// ghost in the room and the menu still believes it is in a match.
		if (_leaving && now >= _leaveDeadline)
		{
			Debug.Log("[Net] leave ack timeout, forcing room cleanup");
			ApplyLeft();
			if (_peer != null)
			{
				_peer.Disconnect();
			}
		}

		if (CurrentState == State.Searching)
		{
			if (now >= _nextBroadcast)
			{
				_nextBroadcast = now + BroadcastInterval;
				SendDiscovery();
			}
			if (now >= _nextExternal)
			{
				_nextExternal = now + ExternalInterval;
				TryExternal();
			}
			if (now >= _searchUntil)
			{
				CurrentState = State.Reconnecting;
				_reconnectDelay = 2f;
				_nextReconnect = now;
				SetStatus("Server not found");
				Debug.Log("[Net] search window over, keep trying in background");
			}
		}
		else if (CurrentState == State.Reconnecting && _peer == null && !_suppressReconnect)
		{
			if (now >= _nextReconnect)
			{
				_nextReconnect = now + _reconnectDelay;
				_reconnectDelay = Mathf.Min(_reconnectDelay + 1f, 5f);
				if (_sessionEndpoint != null)
				{
					ConnectTo(_sessionEndpoint);
				}
				else
				{
					CurrentState = State.Searching;
					_searchUntil = now + SearchWindow;
					_nextBroadcast = now;
					_nextExternal = now;
					SetStatus("Searching...");
				}
			}
		}

		if (_peer != null && CurrentState == State.Ready)
		{
			if (now >= _nextPing)
			{
				_nextPing = now + 1f;
				NetDataWriter w = new NetDataWriter();
				w.Put(NetProtocol.CPing);
				w.Put(now);
				_peer.Send(w, DeliveryMethod.Unreliable);
				PingMs = _peer.RoundTripTime;
			}
			if (now >= _nextRooms)
			{
				_nextRooms = now + RoomListInterval;
				RequestRooms(_roomListFilter);
			}
		}
	}

	// ------------------------------------------------------------------
	// Connection: manual IP, LAN discovery, external host, reconnect
	// ------------------------------------------------------------------

	/// <summary>
	/// Connect to a server typed by the player or stored in PlayerPrefs.
	/// Accepts "1.2.3.4", "1.2.3.4:14883", "host" or "host:port". Returns false
	/// on a malformed address so the caller can show the error and keep the
	/// menu alive.
	/// </summary>
	public bool ConnectToIp(string address, int port = 0)
	{
		IPEndPoint endpoint;
		if (!TryParseEndpoint(address, port, out endpoint))
		{
			SetStatus("Bad server address");
			Debug.LogWarning("[Net] bad server address \"" + address + "\"");
			return false;
		}
		_manualEndpoint = endpoint;
		_sessionEndpoint = endpoint;
		PlayerPrefs.SetString(NetProtocol.ServerPrefsKey, address.Trim());
		PlayerPrefs.Save();
		_suppressReconnect = false;
		if (_peer != null)
		{
			_peer.Disconnect();
			return true;
		}
		ConnectTo(endpoint);
		return true;
	}

	/// <summary>Drops the stored manual server and goes back to LAN discovery.</summary>
	public void ForgetServer()
	{
		_manualEndpoint = null;
		_sessionEndpoint = null;
		PlayerPrefs.DeleteKey(NetProtocol.ServerPrefsKey);
		PlayerPrefs.Save();
	}

	public void AutoConnect()
	{
		_suppressReconnect = false;
		if (CurrentState == State.Ready || CurrentState == State.Authenticating || CurrentState == State.Connecting)
		{
			return;
		}
		if (_peer != null)
		{
			return;
		}
		// A stored/typed address wins over discovery: the player already said
		// where the server is, broadcasting into the LAN would be a surprise
		// connection to somebody else's machine.
		if (_manualEndpoint != null)
		{
			ConnectTo(_manualEndpoint);
			return;
		}
		if (_sessionEndpoint != null)
		{
			ConnectTo(_sessionEndpoint);
			return;
		}
		StartSearch();
	}

	public void ConnectNow()
	{
		if (IsReady)
		{
			return;
		}
		if (_manualEndpoint != null)
		{
			ConnectTo(_manualEndpoint);
			return;
		}
		if (_sessionEndpoint != null)
		{
			ConnectTo(_sessionEndpoint);
			return;
		}
		StartSearch();
	}

	public void StartSearch()
	{
		if (_peer != null)
		{
			return;
		}
		CurrentState = State.Searching;
		float now = Time.unscaledTime;
		_searchUntil = now + SearchWindow;
		_nextBroadcast = now;
		_nextExternal = now;
		SetStatus("Searching...");
		Debug.Log("[Net] search started: lan + " + NetProtocol.ExternalHost + ":" + NetProtocol.Port);
	}

	private void TryExternal()
	{
		if (_peer != null)
		{
			return;
		}
		Debug.Log("[Net] connecting to " + NetProtocol.ExternalHost + ":" + NetProtocol.Port);
		_net.Connect(NetProtocol.ExternalHost, NetProtocol.Port, NetProtocol.ConnectionKey);
	}

	private void ConnectTo(IPEndPoint endpoint)
	{
		if (_peer != null)
		{
			return;
		}
		if (CurrentState == State.Connecting || CurrentState == State.Authenticating)
		{
			return;
		}
		CurrentState = State.Connecting;
		SetStatus("Connecting " + endpoint);
		Debug.Log("[Net] connecting to " + endpoint);
		_net.Connect(endpoint, NetProtocol.ConnectionKey);
	}

	private void SendDiscovery()
	{
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.DiscoveryRequest);
		foreach (IPAddress address in BroadcastAddresses())
		{
			try
			{
				_net.SendUnconnectedMessage(w, new IPEndPoint(address, NetProtocol.Port));
			}
			catch (Exception e)
			{
				Debug.LogWarning("[Net] broadcast " + address + " failed: " + e.Message);
			}
		}
	}

	private static List<IPAddress> BroadcastAddresses()
	{
		List<IPAddress> list = new List<IPAddress>();
		list.Add(IPAddress.Broadcast);
		try
		{
			NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
			for (int i = 0; i < interfaces.Length; i++)
			{
				NetworkInterface ni = interfaces[i];
				if (ni.OperationalStatus != OperationalStatus.Up)
				{
					continue;
				}
				UnicastIPAddressInformationCollection addresses = ni.GetIPProperties().UnicastAddresses;
				for (int j = 0; j < addresses.Count; j++)
				{
					UnicastIPAddressInformation ua = addresses[j];
					if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
					{
						continue;
					}
					byte[] mask = ua.IPv4Mask != null ? ua.IPv4Mask.GetAddressBytes() : null;
					if (mask == null || mask.Length != 4)
					{
						continue;
					}
					byte[] ip = ua.Address.GetAddressBytes();
					byte[] broadcast = new byte[4];
					for (int k = 0; k < 4; k++)
					{
						broadcast[k] = (byte)(ip[k] | (mask[k] ^ 255));
					}
					list.Add(new IPAddress(broadcast));
				}
			}
		}
		catch (Exception e)
		{
			Debug.LogWarning("[Net] interfaces: " + e.Message);
		}
		return list;
	}

	private static bool TryParseEndpoint(string address, int port, out IPEndPoint endpoint)
	{
		endpoint = null;
		if (string.IsNullOrEmpty(address))
		{
			return false;
		}
		string host = address.Trim();
		int parsedPort = port > 0 ? port : NetProtocol.Port;
		int colon = host.LastIndexOf(':');
		if (colon > 0 && colon < host.Length - 1)
		{
			string portText = host.Substring(colon + 1);
			int value;
			if (int.TryParse(portText, out value) && value > 0 && value <= 65535)
			{
				parsedPort = value;
				host = host.Substring(0, colon);
			}
		}
		IPAddress ip;
		if (IPAddress.TryParse(host, out ip))
		{
			endpoint = new IPEndPoint(ip, parsedPort);
			return true;
		}
		try
		{
			IPAddress[] resolved = Dns.GetHostAddresses(host);
			for (int i = 0; i < resolved.Length; i++)
			{
				if (resolved[i].AddressFamily == AddressFamily.InterNetwork)
				{
					endpoint = new IPEndPoint(resolved[i], parsedPort);
					return true;
				}
			}
		}
		catch (Exception)
		{
		}
		return false;
	}

	private static IPEndPoint LoadManualEndpoint()
	{
		string saved = PlayerPrefs.GetString(NetProtocol.ServerPrefsKey, string.Empty);
		if (string.IsNullOrEmpty(saved))
		{
			return null;
		}
		IPEndPoint endpoint;
		return TryParseEndpoint(saved, 0, out endpoint) ? endpoint : null;
	}

	private void OnPeerConnected(NetPeer peer)
	{
		if (_peer != null)
		{
			peer.Disconnect();
			return;
		}
		_peer = peer;
		_sessionEndpoint = new IPEndPoint(peer.Address, peer.Port);
		CurrentState = State.Authenticating;
		SetStatus("Auth " + _sessionEndpoint);
		Debug.Log("[Net] connected to " + _sessionEndpoint + ", hello");
		SendHello();
	}

	private void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
	{
		if (peer != _peer)
		{
			return;
		}
		Debug.Log("[Net] disconnected: " + info.Reason);
		_peer = null;
		ClearRoom();
		if (_suppressReconnect)
		{
			CurrentState = State.Idle;
			SetStatus("Offline");
			return;
		}
		CurrentState = State.Reconnecting;
		_reconnectDelay = 1f;
		_nextReconnect = Time.unscaledTime + 1f;
		SetStatus("Disconnected");
		Action handler = Disconnected;
		if (handler != null)
		{
			handler();
		}
	}

	private void OnReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
	{
		try
		{
			if (reader.GetString() != NetProtocol.DiscoveryReply)
			{
				return;
			}
			string name = reader.GetString();
			int port = reader.GetInt();
			ushort rooms = reader.GetUShort();
			ushort players = reader.GetUShort();
			int version = reader.GetInt();
			Debug.Log("[Net] lan reply from " + remoteEndPoint + " name=" + name + " rooms=" + rooms + " players=" + players + " v=" + version);
			if (_peer != null)
			{
				return;
			}
			if (version != NetProtocol.Version)
			{
				// A v7 server answers discovery too. Connecting to it would end
				// in a handshake refusal; saying so here is the honest answer.
				SetStatus("Server is v" + version + ", client is v" + NetProtocol.Version);
				Debug.LogWarning("[Net] discovery from v" + version + " server ignored");
				return;
			}
			if (_manualEndpoint != null)
			{
				// The player pinned an address; a LAN reply must not hijack it.
				return;
			}
			ConnectTo(new IPEndPoint(remoteEndPoint.Address, port));
		}
		catch (Exception e)
		{
			Debug.LogWarning("[Net] discovery packet: " + e.Message);
		}
		finally
		{
			reader.Recycle();
		}
	}

	// ------------------------------------------------------------------
	// Receive
	// ------------------------------------------------------------------

	private void OnReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
	{
		try
		{
			if (peer != _peer)
			{
				return;
			}
			byte type = reader.GetByte();
			if ((type == NetProtocol.SSnapshot || type == NetProtocol.SCorrect || type == NetProtocol.SPlayers ||
				type == NetProtocol.SEvent || type == NetProtocol.SMapChange) &&
				(RoomId < 0 || _suppressReconnect))
			{
				// Never let a stale server room move the player in the menu,
				// tutorial or shooting range.
				return;
			}
			switch (type)
			{
			case NetProtocol.SHello:
				HandleHello(reader);
				break;
			case NetProtocol.SRoomList:
				HandleRoomList(reader);
				break;
			case NetProtocol.SJoinOk:
				HandleJoinOk(reader);
				break;
			case NetProtocol.SJoinDeny:
				HandleDeny(reader);
				break;
			case NetProtocol.SProfile:
				HandleProfile(reader);
				break;
			case NetProtocol.SMatchResult:
				HandleMatchResult(reader);
				break;
			case NetProtocol.SMapChange:
				HandleMapChange(reader);
				break;
			case NetProtocol.SNameOk:
				HandleNameOk(reader);
				break;
			case NetProtocol.SNameDeny:
				HandleNameDeny(reader);
				break;
			case NetProtocol.SVersionMismatch:
				HandleVersionMismatch(reader);
				break;
			case NetProtocol.SServerInfo:
				HandleServerInfo(reader);
				break;
			case NetProtocol.SSnapshot:
				if (NetPlayers.Instance != null)
				{
					NetPlayers.Instance.OnSnapshot(reader);
				}
				break;
			case NetProtocol.SCorrect:
				HandleCorrection(reader);
				break;
			case NetProtocol.SWeaponState:
				HandleWeaponState(reader);
				break;
			case NetProtocol.SLeft:
				ApplyLeft();
				break;
			case NetProtocol.SPong:
			{
				float sent = reader.GetFloat();
				reader.GetFloat();
				PingMs = Mathf.Max(0, Mathf.RoundToInt((Time.unscaledTime - sent) * 1000f));
				break;
			}
			case NetProtocol.SEvent:
				HandleEvent(reader);
				break;
			case NetProtocol.SPlayers:
				HandlePlayers(reader);
				break;
			default:
				// Unknown message: F5.1 never guesses a body.
				VlalLog.Info("unknown packet " + type);
				break;
			}
		}
		catch (Exception e)
		{
			Debug.LogWarning("[Net] packet error: " + e.Message);
			VlalLog.Info("packet error " + e.Message);
		}
		finally
		{
			reader.Recycle();
		}
	}

	private void HandleHello(NetPacketReader reader)
	{
		ushort id = reader.GetUShort();
		string serverName = reader.GetString();
		int version = reader.GetInt();
		float time = reader.GetFloat();
		AccountId = reader.GetString();
		AccountName = reader.GetString();
		Clan = reader.GetString();
		Currency = reader.GetLong();
		Xp = reader.GetLong();
		Level = reader.GetInt();
		Kills = reader.GetInt();
		Deaths = reader.GetInt();
		Headshots = reader.GetInt();
		Gold = reader.GetLong();
		ItemsCount = reader.GetUShort();
		for (int i = 0; i < ItemsCount; i++)
		{
			reader.GetString();
		}
		PlayerId = id;
		ServerName = serverName;
		ServerVersion = version;
		HasProfile = true;
		// SHello is the proof that a real server answered: the account is no
		// longer the offline placeholder, so the online doors (Play, create,
		// join) open again. Without this the client stayed "offline build"
		// forever and the Play button only showed a toast.
		AccountManager.AttachOnlineAccount(AccountId, AccountName);

		CurrentState = State.Ready;
		_reconnectDelay = 1f;
		SetStatus(serverName);
		Debug.Log("[Net] hello from " + serverName + " v" + version + " id=" + id + " account=" + AccountId +
			" name=\"" + AccountName + "\" clan=\"" + Clan + "\" money=" + Currency + " xp=" + Xp + " level=" + Level +
			" kd=" + Kills + "/" + Deaths + " hs=" + Headshots + " gold=" + Gold);
		VlalLog.Info("hello id=" + id + " account=" + AccountId + " name=\"" + AccountName + "\" v=" + version + " t=" + time.ToString("F1"));

		Action readyHandler = Ready;
		if (readyHandler != null)
		{
			readyHandler();
		}
		if (string.IsNullOrEmpty(AccountName))
		{
			Action nameHandler = NameRequired;
			if (nameHandler != null)
			{
				nameHandler();
			}
		}
		_nextRooms = Time.unscaledTime + 2.5f;
	}

	private void HandleProfile(NetPacketReader reader)
	{
		AccountId = reader.GetString();
		AccountName = reader.GetString();
		Clan = reader.GetString();
		Currency = reader.GetLong();
		Xp = reader.GetLong();
		Level = reader.GetInt();
		Kills = reader.GetInt();
		Deaths = reader.GetInt();
		Headshots = reader.GetInt();
		Gold = reader.GetLong();
		SkinHead = reader.GetByte();
		SkinBody = reader.GetByte();
		SkinLegs = reader.GetByte();
		ItemsCount = reader.GetUShort();
		for (int i = 0; i < ItemsCount; i++)
		{
			reader.GetString();
		}
		HasProfile = true;
		Debug.Log("[Net] profile money=" + Currency + " xp=" + Xp + " level=" + Level + " kd=" + Kills + "/" + Deaths +
			" hs=" + Headshots + " gold=" + Gold + " skins=" + SkinHead + "/" + SkinBody + "/" + SkinLegs + " clan=\"" + Clan + "\"");
	}

	private void HandleServerInfo(NetPacketReader reader)
	{
		Info = new ServerInfo();
		Info.Name = reader.GetString();
		Info.Version = reader.GetInt();
		Info.TickRate = reader.GetUShort();
		Info.Rooms = reader.GetUShort();
		Info.Players = reader.GetUShort();
		Info.MaxRooms = reader.GetUShort();
		Info.Now = reader.GetLong();
		VlalLog.Info("server info name=\"" + Info.Name + "\" v=" + Info.Version + " tick=" + Info.TickRate +
			" rooms=" + Info.Rooms + "/" + Info.MaxRooms + " players=" + Info.Players);
		Action<ServerInfo> handler = ServerInfoUpdated;
		if (handler != null)
		{
			handler(Info);
		}
	}

	private void HandleVersionMismatch(NetPacketReader reader)
	{
		MismatchServerVersion = reader.GetInt();
		MismatchText = reader.GetString();
		StatusText = MismatchText;
		Debug.LogError("[Net] protocol mismatch: " + MismatchText);
		VlalLog.Info("version mismatch server=" + MismatchServerVersion + " client=" + NetProtocol.Version);
		_suppressReconnect = true;
		CurrentState = State.Idle;
		if (_peer != null)
		{
			_peer.Disconnect();
		}
		Action<int, string> handler = VersionMismatch;
		if (handler != null)
		{
			handler(MismatchServerVersion, MismatchText);
		}
	}

	private void HandleMatchResult(NetPacketReader reader)
	{
		Match = new MatchResult();
		Match.Kills = reader.GetInt();
		Match.Deaths = reader.GetInt();
		Match.Headshots = reader.GetInt();
		Match.Money = reader.GetLong();
		Match.Xp = reader.GetLong();
		Match.Mode = reader.GetByte();
		HasMatchResult = true;
		Debug.Log("[Net] match result kd=" + Match.Kills + "/" + Match.Deaths + " hs=" + Match.Headshots +
			" money=" + Match.Money + " xp=" + Match.Xp + " mode=" + Match.Mode);
	}

	private void HandleMapChange(NetPacketReader reader)
	{
		string map = reader.GetString();
		string category = reader.GetString();
		float x = reader.GetFloat();
		float y = reader.GetFloat();
		float z = reader.GetFloat();
		float yaw = reader.GetFloat();

		RoomMap = map;
		RoomCategory = category;
		Spawn = new Vector3(x, y, z);
		SpawnYaw = yaw;
		Players.Clear();
		_playersSignature = "";
		if (NetPlayers.Instance != null)
		{
			NetPlayers.Instance.ClearRemotes();
		}
		Debug.Log("[Net] map change to " + category + "/" + map + " spawn=" + Spawn);
		VlalLog.Info("map change " + category + "/" + map + " spawn=" + Spawn);
		Action<string, string> handler = MapChanged;
		if (handler != null)
		{
			handler(map, category);
		}
	}

	private void HandleRoomList(NetPacketReader reader)
	{
		int count = reader.GetUShort();
		List<NetRoom> list = new List<NetRoom>(count);
		StringBuilder signature = new StringBuilder();
		for (int i = 0; i < count; i++)
		{
			NetRoom room = new NetRoom();
			room.Id = reader.GetInt();
			room.Name = reader.GetString();
			room.Mode = reader.GetByte();
			room.Map = reader.GetString();
			room.Players = reader.GetByte();
			room.Max = reader.GetByte();
			room.HasPassword = reader.GetBool();
			room.State = reader.GetByte();
			room.OnlyWeaponId = reader.GetUShort();
			list.Add(room);
			signature.Append(room.Id).Append(':').Append(room.Players).Append(':').Append(room.Mode).Append(';');
		}
		Rooms = list.ToArray();
		string sig = signature.ToString();
		if (sig != _roomsSignature)
		{
			_roomsSignature = sig;
			VlalLog.Info("roomlist n=" + count);
			Action handler = RoomsUpdated;
			if (handler != null)
			{
				handler();
			}
		}
	}

	private void HandlePlayers(NetPacketReader reader)
	{
		int count = reader.GetByte();
		List<PlayerInfo> list = new List<PlayerInfo>(count);
		StringBuilder signature = new StringBuilder();
		StringBuilder names = new StringBuilder();
		for (int i = 0; i < count; i++)
		{
			PlayerInfo info = new PlayerInfo();
			info.Id = reader.GetUShort();
			info.Name = reader.GetString();
			info.Team = reader.GetByte();
			byte flags = reader.GetByte();
			info.Alive = (flags & 1) != 0;
			info.Zombie = (flags & 2) != 0;
			info.Kills = reader.GetUShort();
			info.Deaths = reader.GetUShort();
			list.Add(info);
			signature.Append(info.Id).Append(':').Append(info.Team).Append(':').Append(info.Alive ? 1 : 0)
				.Append(':').Append(info.Zombie ? 1 : 0).Append(':').Append(info.Kills).Append(':').Append(info.Deaths).Append(';');
			if (names.Length > 0)
			{
				names.Append(", ");
			}
			names.Append(info.Name).Append('#').Append(info.Id);
			if (info.Id == PlayerId)
			{
				MyTeam = info.Team;
			}
		}

		// v8 trailer: u8 trailerVersion = 1, then a fixed stride per player:
		// u16 id, u8 level, i32 accountKey, u8 head, u8 body, u8 legs, string clan.
		// There is no guessing by the packet length any more: an unknown
		// version leaves the trailer unread instead of misreading it.
		if (reader.AvailableBytes >= 1)
		{
			byte trailerVersion = reader.GetByte();
			if (trailerVersion == NetProtocol.PlayersTrailerVersion)
			{
				for (int i = 0; i < count && reader.AvailableBytes > 0; i++)
				{
					ushort trailerId = reader.GetUShort();
					int level = reader.GetByte();
					int accountKey = reader.GetInt();
					int head = reader.GetByte();
					int body = reader.GetByte();
					int legs = reader.GetByte();
					string clan = reader.GetString();
					for (int j = 0; j < list.Count; j++)
					{
						if (list[j].Id != trailerId)
						{
							continue;
						}
						list[j].Level = Mathf.Clamp(level, 1, 250);
						list[j].AccountKey = accountKey;
						list[j].Head = Mathf.Clamp(head, 0, NetProtocol.MaxPlayerSkin);
						list[j].Body = Mathf.Clamp(body, 0, NetProtocol.MaxPlayerSkin);
						list[j].Legs = Mathf.Clamp(legs, 0, NetProtocol.MaxPlayerSkin);
						list[j].Clan = clan ?? "";
						break;
					}
				}
			}
			else
			{
				VlalLog.Info("players trailer v" + trailerVersion + " unknown, skipped");
			}
		}

		Players.Clear();
		Players.AddRange(list);
		EnsureNetPlayers();
		if (NetPlayers.Instance != null)
		{
			NetPlayers.Instance.SyncPlayers(Players);
		}
		string sig = signature.ToString();
		if (sig != _playersSignature)
		{
			_playersSignature = sig;
			VlalLog.Info("players online=" + Players.Count + " [" + names + "]");
		}
	}

	private void HandleEvent(NetPacketReader reader)
	{
		byte kind = reader.GetByte();
		switch (kind)
		{
		case NetProtocol.EShot:
			HandleShot(reader);
			break;
		case NetProtocol.EDeath:
			HandleDeath(reader);
			break;
		case NetProtocol.ERespawn:
			HandleRespawn(reader);
			break;
		case NetProtocol.EChat:
			HandleChat(reader);
			break;
		case NetProtocol.ERound:
			HandleRound(reader);
			break;
		case NetProtocol.EDamage:
			HandleDamage(reader);
			break;
		case NetProtocol.EWeapon:
			HandleWeapon(reader);
			break;
		default:
		{
			// Mode events (8..15) and admin relays (16..20): the body is not
			// decoded here because its layout belongs to the mode code (F6).
			// The raw tail is copied out of the reader, which is recycled right
			// after this call, and handed to whoever decodes that kind.
			byte[] payload = reader.AvailableBytes > 0 ? reader.GetRemainingBytes() : new byte[0];
			Action<byte, byte[]> modeHandler = ModeEvent;
			if (modeHandler != null)
			{
				modeHandler(kind, payload);
			}
			else
			{
				VlalLog.Info("mode event " + kind + " (" + payload.Length + " B) not handled");
			}
			break;
		}
		}
	}

	private void HandleShot(NetPacketReader reader)
	{
		ShotPacket packet = new ShotPacket();
		packet.ShooterId = reader.GetUShort();
		packet.Slot = reader.GetByte();
		packet.Origin = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		packet.Direction = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		packet.End = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		packet.HitId = reader.GetUShort();
		packet.Hit = reader.GetByte() != 0;
		packet.Headshot = reader.GetByte() != 0;
		packet.WeaponId = reader.GetUShort();
		packet.SkinId = reader.GetUShort();
		Action<ShotPacket> handler = ShotReceived;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleDeath(NetPacketReader reader)
	{
		DeathPacket packet = new DeathPacket();
		packet.VictimId = reader.GetUShort();
		packet.VictimName = reader.GetString();
		packet.VictimTeam = reader.GetByte();
		packet.KillerId = reader.GetUShort();
		packet.KillerName = reader.GetString();
		packet.KillerTeam = reader.GetByte();
		packet.Slot = reader.GetByte();
		packet.Headshot = reader.GetByte() != 0;
		packet.WeaponId = reader.GetUShort();
		packet.SkinId = reader.GetUShort();
		packet.Damage = reader.GetUShort();
		packet.Point = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		VlalLog.Info("death victim=" + packet.VictimName + "#" + packet.VictimId + " killer=" + packet.KillerName +
			"#" + packet.KillerId + " dmg=" + packet.Damage + " head=" + packet.Headshot);
		if (packet.VictimId != PlayerId && NetPlayers.Instance != null)
		{
			NetPlayers.Instance.OnDeath(packet.VictimId);
		}
		Action<DeathPacket> handler = DeathReceived;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleRespawn(NetPacketReader reader)
	{
		RespawnPacket packet = new RespawnPacket();
		packet.Id = reader.GetUShort();
		packet.Team = reader.GetByte();
		packet.Zombie = reader.GetByte() != 0;
		packet.Health = reader.GetUShort();
		packet.MaxHealth = reader.GetUShort();
		packet.Slot = reader.GetByte();
		packet.Position = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		packet.Yaw = reader.GetFloat();
		if (packet.Id == PlayerId)
		{
			MyTeam = packet.Team;
			Spawn = packet.Position;
			SpawnYaw = packet.Yaw;
		}
		else if (NetPlayers.Instance != null)
		{
			NetPlayers.Instance.OnRespawn(packet.Id, packet.Team, packet.Zombie);
		}
		Action<RespawnPacket> handler = RespawnReceived;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleChat(NetPacketReader reader)
	{
		ChatPacket packet = new ChatPacket();
		packet.Id = reader.GetUShort();
		packet.Name = reader.GetString();
		packet.Team = reader.GetByte();
		packet.Text = reader.GetString();
		VlalLog.Info("chat " + packet.Name + ": " + packet.Text);
		Action<ChatPacket> handler = ChatReceived;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleRound(NetPacketReader reader)
	{
		RoundPacket packet = new RoundPacket();
		packet.State = reader.GetByte();
		packet.Blue = reader.GetUShort();
		packet.Red = reader.GetUShort();
		packet.Timer = reader.GetFloat();
		packet.Message = reader.GetString();
		RoomState = packet.State;
		ScoreBlue = (ushort)packet.Blue;
		ScoreRed = (ushort)packet.Red;
		RoundTimer = packet.Timer;
		VlalLog.Info("round state=" + packet.State + " blue=" + packet.Blue + " red=" + packet.Red +
			" t=" + packet.Timer.ToString("F1") + " msg=" + packet.Message);
		Action<RoundPacket> handler = RoundChanged;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleDamage(NetPacketReader reader)
	{
		DamagePacket packet = new DamagePacket();
		packet.TargetId = reader.GetUShort();
		packet.AttackerId = reader.GetUShort();
		packet.Amount = reader.GetUShort();
		packet.Health = reader.GetUShort();
		packet.Point = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		Action<DamagePacket> handler = DamageReceived;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleWeapon(NetPacketReader reader)
	{
		WeaponPacket packet = new WeaponPacket();
		packet.Id = reader.GetUShort();
		packet.Slot = reader.GetByte();
		packet.WeaponId = reader.GetUShort();
		packet.SkinId = reader.GetUShort();
		if (packet.Id != PlayerId && NetPlayers.Instance != null)
		{
			NetPlayers.Instance.OnWeapon(packet.Id, packet.Slot, packet.WeaponId, packet.SkinId);
		}
		Action<WeaponPacket> handler = WeaponChanged;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleCorrection(NetPacketReader reader)
	{
		Vector3 pos = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
		float yaw = reader.GetFloat();
		float pitch = reader.GetFloat();
		uint ack = reader.GetUInt();
		// v7 trailer, always present on a v8 server: grounded, velocityY and
		// the correction counter. The client is required to read it.
		bool grounded = reader.GetByte() != 0;
		float velocityY = reader.GetFloat();
		uint correctionNumber = reader.GetUInt();
		if (NetPlayers.Instance != null)
		{
			NetPlayers.Instance.OnCorrection(pos, yaw, pitch, ack, grounded, velocityY, correctionNumber);
		}
	}

	private void HandleWeaponState(NetPacketReader reader)
	{
		WeaponStatePacket packet = new WeaponStatePacket();
		packet.Slot = reader.GetByte();
		packet.Mag = reader.GetUShort();
		packet.Reserve = reader.GetUShort();
		packet.MagMax = reader.GetUShort();
		packet.Reloading = reader.GetByte() != 0;
		packet.ReloadEndMs = reader.GetUShort();
		packet.WeaponId = reader.GetUShort();
		if (NetPlayers.Instance != null)
		{
			NetPlayers.Instance.OnWeaponState(packet);
		}
		Action<WeaponStatePacket> handler = WeaponStateUpdated;
		if (handler != null)
		{
			handler(packet);
		}
	}

	private void HandleJoinOk(NetPacketReader reader)
	{
		PlayerId = reader.GetUShort();
		RoomId = reader.GetInt();
		RoomMode = reader.GetByte();
		RoomMap = reader.GetString();
		RoomCategory = reader.GetString();
		MyTeam = reader.GetByte();
		float x = reader.GetFloat();
		float y = reader.GetFloat();
		float z = reader.GetFloat();
		SpawnYaw = reader.GetFloat();
		TickRate = reader.GetByte();
		RoomState = reader.GetByte();
		RoomMaxPlayers = reader.GetByte();
		ScoreBlue = reader.GetUShort();
		ScoreRed = reader.GetUShort();
		RoundTimer = reader.GetFloat();
		// v8 tail: Only weapon and the joining player's appearance.
		OnlyWeaponId = reader.GetUShort();
		SkinHead = reader.GetByte();
		SkinBody = reader.GetByte();
		SkinLegs = reader.GetByte();
		Clan = reader.GetString();
		Spawn = new Vector3(x, y, z);
		_playersSignature = "";
		Players.Clear();
		_leaving = false;
		EnsureNetPlayers();
		Debug.Log("[Net] joined room=" + RoomId + " player=" + PlayerId + " mode=" + RoomMode + " map=" +
			RoomCategory + "/" + RoomMap + " team=" + MyTeam + " spawn=" + Spawn + " tick=" + TickRate +
			" max=" + RoomMaxPlayers + " only=" + OnlyWeaponId);
		VlalLog.Info("join ok room=" + RoomId + " player=" + PlayerId + " mode=" + RoomMode + " map=" + RoomMap +
			" team=" + MyTeam + " spawn=" + Spawn + " max=" + RoomMaxPlayers);
		Action handler = Joined;
		if (handler != null)
		{
			handler();
		}
	}

	private void HandleDeny(NetPacketReader reader)
	{
		LastDenyCode = reader.GetByte();
		string reason = reader.GetString();
		StatusText = reason;
		Debug.LogWarning("[Net] denied (" + LastDenyCode + "): " + reason);
		VlalLog.Info("denied code=" + LastDenyCode + " reason=" + reason);
		Action<string> handler = Denied;
		if (handler != null)
		{
			handler(reason);
		}
	}

	private void HandleNameOk(NetPacketReader reader)
	{
		AccountName = reader.GetString();
		AccountManager.AttachOnlineAccount(AccountId, AccountName);
		Debug.Log("[Net] name accepted: " + AccountName);
		Action<string> handler = NameAccepted;
		if (handler != null)
		{
			handler(AccountName);
		}
	}

	private void HandleNameDeny(NetPacketReader reader)
	{
		string reason = reader.GetString();
		Debug.LogWarning("[Net] name denied: " + reason);
		Action<string> handler = NameDenied;
		if (handler != null)
		{
			handler(reason);
		}
	}

	// ------------------------------------------------------------------
	// Send
	// ------------------------------------------------------------------

	private void SendHello()
	{
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CHello);
		w.Put(NetProtocol.Version);
		w.Put(_token);
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
	}

	/// <summary>
	/// CInput v8: seq, dtTicks (1/60 s, clamped 1..4 on the server), move axis,
	/// angles, buttons. The body must be exactly 22 bytes after the type byte,
	/// so every field is written here and nothing else.
	/// </summary>
	public void SendInput(uint seq, byte dtTicks, float moveX, float moveZ, float yaw, float pitch, byte buttons)
	{
		if (LocalSession || _peer == null || !IsReady)
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CInput);
		w.Put(seq);
		w.Put(dtTicks);
		w.Put(moveX);
		w.Put(moveZ);
		w.Put(yaw);
		w.Put(pitch);
		w.Put(buttons);
		_peer.Send(w, DeliveryMethod.Unreliable);
	}

	public void SendWeaponQuery()
	{
		if (LocalSession || _peer == null || !IsReady || RoomId < 0)
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CWeaponQuery);
		_peer.Send(w, DeliveryMethod.Unreliable);
	}

	public void SendChat(string text)
	{
		if (_peer == null || !IsReady || string.IsNullOrEmpty(text))
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CChat);
		w.Put(text);
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
	}

	/// <summary>
	/// CTeam v8: team plus the three character-skin slots in one packet,
	/// exactly like the 5.0.5 appearance UI sets them.
	/// </summary>
	public void SendTeam(byte team, int head = 0, int body = 0, int legs = 0)
	{
		if (_peer == null || !IsReady)
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CTeam);
		w.Put(team);
		w.Put((byte)Mathf.Clamp(head, 0, NetProtocol.MaxPlayerSkin));
		w.Put((byte)Mathf.Clamp(body, 0, NetProtocol.MaxPlayerSkin));
		w.Put((byte)Mathf.Clamp(legs, 0, NetProtocol.MaxPlayerSkin));
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
		Debug.Log("[Net] select team " + team + " skins=" + head + "/" + body + "/" + legs);
	}

	/// <summary>
	/// CSelectWeapon: slot, weapon, skin and up to four (slot, sticker) byte
	/// pairs. Without the count byte the server refuses the whole body, so an
	/// empty sticker list is still written as a zero.
	/// </summary>
	public void SendWeapon(byte slot, int weaponId, int skinId, byte[] stickers = null)
	{
		if (_peer == null || !IsReady)
		{
			return;
		}
		int pairs = stickers != null ? Mathf.Min(stickers.Length / 2, NetProtocol.MaxStickers) : 0;
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CSelectWeapon);
		w.Put(slot);
		w.Put((ushort)Mathf.Clamp(weaponId, 0, 65535));
		w.Put((ushort)Mathf.Clamp(skinId, 0, 65535));
		w.Put((byte)pairs);
		for (int i = 0; i < pairs * 2; i++)
		{
			w.Put(stickers[i]);
		}
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
		VlalLog.Info("select weapon slot=" + slot + " id=" + weaponId + " skin=" + skinId + " stickers=" + pairs);
	}

	/// <summary>CDiag goes out only when the player switched diagnostics on and
	/// the client is connected; a log line must never cost a packet.</summary>
	public void Diag(string message)
	{
		NetPeer peer = _peer;
		if (peer == null || !VlalLog.DiagEnabled)
		{
			return;
		}
		try
		{
			string text = message ?? "";
			if (text.Length > 300)
			{
				text = text.Substring(0, 300);
			}
			NetDataWriter w = new NetDataWriter();
			w.Put(NetProtocol.CDiag);
			w.Put(text);
			peer.Send(w, DeliveryMethod.ReliableOrdered);
		}
		catch (Exception)
		{
		}
	}

	/// <summary>CRoomList v8 carries the mode filter, 255 = every mode.</summary>
	public void RequestRooms(byte modeFilter = NetProtocol.RoomListAllModes)
	{
		if (_peer == null || CurrentState != State.Ready)
		{
			return;
		}
		_roomListFilter = modeFilter;
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CRoomList);
		w.Put(modeFilter);
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
	}

	public void CreateRoom(string name, string password, byte mode, string map, byte maxPlayers, int onlyWeaponId = 0)
	{
		if (_peer == null || !IsReady)
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CCreateRoom);
		w.Put(name ?? "");
		w.Put(password ?? "");
		w.Put(mode);
		w.Put(map ?? "");
		w.Put(maxPlayers);
		w.Put((ushort)Mathf.Clamp(onlyWeaponId, 0, 65535));
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
		Debug.Log("[Net] create room \"" + name + "\" mode=" + mode + " map=" + map + " max=" + maxPlayers + " only=" + onlyWeaponId);
	}

	public void JoinRoom(int roomId, string password)
	{
		if (_peer == null || !IsReady)
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CJoinRoom);
		w.Put(roomId);
		w.Put(password ?? "");
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
		Debug.Log("[Net] join room " + roomId);
	}

	/// <summary>
	/// Leave flow. The reliable CLeaveRoom is sent once and the answer (SLeft)
	/// clears the room. If the answer does not arrive within LeaveTimeout the
	/// room is cleared locally and the socket is dropped: the server removes a
	/// disconnected peer itself, so no ghost stays in the room and no ghost
	/// stays on screen either.
	///
	/// A local session (tutorial, range) has no room and no peer answer, so
	/// leaving it is the local branch below: it ends the session and fires Left,
	/// which is what sends the player back to the menu — without it the exit
	/// button and the "training completed" path did nothing at all.
	/// </summary>
	public void LeaveRoom()
	{
		if (LocalSession)
		{
			ApplyLeft();
			return;
		}
		if (_peer == null || RoomId < 0)
		{
			ApplyLeft();
			return;
		}
		_leaving = true;
		_leaveDeadline = Time.unscaledTime + LeaveTimeout;
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CLeaveRoom);
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
		Debug.Log("[Net] leave room " + RoomId + " requested");
	}

	/// <summary>
	/// Hard stop used by tutorial/range and by the menu: clears the room and
	/// stops the reconnect loop, so a stale room cannot put players back into an
	/// offline scene.
	/// </summary>
	public void GoOffline()
	{
		_suppressReconnect = true;
		_leaving = false;
		ClearRoom();
		if (_peer != null)
		{
			_peer.Disconnect();
		}
		CurrentState = State.Idle;
		SetStatus("Offline");
		Debug.Log("[Net] offline mode");
		VlalLog.Info("offline mode");
	}

	/// <summary>True only when a live room on a real server owns the match.
	/// Mirrors the condition NetPlayers.Update already uses to decide whether
	/// input may be sent: everything else is a local game, exactly like the
	/// offline 5.0.5 build. Local damage is allowed only when this is false.</summary>
	public bool IsAuthoritative => Instance != null && IsReady && !LocalSession && RoomId >= 0;

	/// <summary>True while the local player may own an offline/local match
	/// (tutorial, range). Gameplay packets from a server room are ignored.</summary>
	public void BeginLocalSession()
	{
		if (LocalSession)
		{
			return;
		}
		LocalSession = true;
		if (_peer != null && RoomId >= 0)
		{
			LeaveRoom();
		}
		ClearRoom();
		VlalLog.Info("local session started");
	}

	public void EndLocalSession()
	{
		if (!LocalSession)
		{
			return;
		}
		LocalSession = false;
		VlalLog.Info("local session ended");
	}

	private void ClearRoom()
	{
		RoomId = -1;
		RoomMap = "";
		RoomCategory = "";
		OnlyWeaponId = 0;
		Players.Clear();
		_playersSignature = "";
		ScoreBlue = 0;
		ScoreRed = 0;
		RoundTimer = 0f;
		if (NetPlayers.Instance != null)
		{
			NetPlayers.Instance.ClearRemotes();
		}
	}

	private void ApplyLeft()
	{
		// A local session is a room from the game's point of view: leaving it has
		// to fire Left as well, and the flag itself must be dropped here, or the
		// next room would silently ignore CInput and gameplay packets.
		bool localSession = LocalSession;
		bool fireLeft = RoomId >= 0 || _leaving || Players.Count > 0 || localSession;
		LocalSession = false;
		_leaving = false;
		if (localSession)
		{
			VlalLog.Info("local session ended by leave");
		}
		MatchResult result = Match;
		bool hadResult = HasMatchResult;
		HasMatchResult = false;
		ClearRoom();
		if (hadResult)
		{
			// The rewards are settled by the server; the local result screen is
			// whoever listens (PlayerRoundManager, F5.4).
			Action<MatchResult> matchHandler = MatchEnded;
			if (matchHandler != null)
			{
				matchHandler(result);
			}
		}
		if (fireLeft)
		{
			Action leftHandler = Left;
			if (leftHandler != null)
			{
				leftHandler();
			}
		}
	}

	public void SetName(string name)
	{
		if (_peer == null || !IsReady)
		{
			return;
		}
		string error = NetProtocol.ValidateName(name);
		if (error != null)
		{
			// The server would answer SNameDeny; failing here keeps the prompt
			// responsive and the message identical.
			Action<string> denyHandler = NameDenied;
			if (denyHandler != null)
			{
				denyHandler(error);
			}
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CSetName);
		w.Put(name.Trim());
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
		Debug.Log("[Net] set name \"" + name + "\"");
	}

	public void RequestProfile()
	{
		if (_peer == null || !IsReady)
		{
			return;
		}
		NetDataWriter w = new NetDataWriter();
		w.Put(NetProtocol.CProfile);
		_peer.Send(w, DeliveryMethod.ReliableOrdered);
	}

	// ------------------------------------------------------------------
	// Helpers
	// ------------------------------------------------------------------

	private static string LoadToken()
	{
		string token = PlayerPrefs.GetString(NetProtocol.TokenPrefsKey, string.Empty);
		if (NetProtocol.IsToken(token))
		{
			return token;
		}
		token = NewToken();
		PlayerPrefs.SetString(NetProtocol.TokenPrefsKey, token);
		PlayerPrefs.Save();
		return token;
	}

	private static string NewToken()
	{
		byte[] bytes = new byte[32];
		using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
		{
			rng.GetBytes(bytes);
		}
		StringBuilder sb = new StringBuilder(64);
		for (int i = 0; i < bytes.Length; i++)
		{
			sb.Append(bytes[i].ToString("x2"));
		}
		return sb.ToString();
	}

	private string SafeTokenPrefix()
	{
		return string.IsNullOrEmpty(_token) ? "????" : _token.Substring(0, Mathf.Min(8, _token.Length));
	}

	private void SetStatus(string text)
	{
		StatusText = text;
		Action<string> handler = StatusChanged;
		if (handler != null)
		{
			handler(text);
		}
	}
}
