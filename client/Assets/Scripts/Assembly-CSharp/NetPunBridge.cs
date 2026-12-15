using System;
using System.Collections.Generic;
using System.Text;
using ExitGames.Client.Photon;
using UnityEngine;

/// <summary>
/// Bridges the v8 transport (NetClient) onto the PUN callback surface that the
/// game still implements (PhotonClassesManager.SendMessage -> PunBehaviour.*).
///
/// After the hybrid decision the old NetworkingPeer is out of the loop, so
/// nothing raised those callbacks any more: OnJoinedRoom never fired, the map
/// never loaded and the player never spawned. This component is the single
/// place where NetClient events become PUN messages, so the existing overrides
/// (about fifty across the modes) keep working unchanged. It invents no data:
/// every argument comes from the NetClient row that caused the callback.
/// </summary>
public sealed class NetPunBridge : MonoBehaviour
{
	private static NetPunBridge _instance;

	/// <summary>Creates the bridge once; the object survives scene loads.</summary>
	public static NetPunBridge Ensure()
	{
		if (_instance != null)
		{
			return _instance;
		}
		GameObject go = new GameObject("NetPunBridge");
		UnityEngine.Object.DontDestroyOnLoad(go);
		_instance = go.AddComponent<NetPunBridge>();
		return _instance;
	}

	private NetClient _client;

	private readonly Dictionary<ushort, PhotonPlayer> _roster = new Dictionary<ushort, PhotonPlayer>();

	/// <summary>Cheap roster signature: enough to notice a join or a leave.</summary>
	private string _rosterSignature = string.Empty;

	private bool _readySent;

	private void Awake()
	{
		_instance = this;
	}

	private void OnDestroy()
	{
		if (_instance == this)
		{
			_instance = null;
		}
		Detach();
	}

	private void Update()
	{
		NetClient client = NetClient.Instance;
		if (client != _client)
		{
			Attach(client);
		}
		if (_client != null)
		{
			PollRoster();
		}
	}

	private void Attach(NetClient client)
	{
		Detach();
		_client = client;
		if (client == null)
		{
			return;
		}
		client.Ready += OnNetReady;
		client.Joined += OnNetJoined;
		client.Left += OnNetLeft;
		client.Disconnected += OnNetDisconnected;
		client.Denied += OnNetDenied;
		client.RoomsUpdated += OnNetRoomsUpdated;
		client.MapChanged += OnNetMapChanged;
		Debug.Log("[Bridge] attached to NetClient, state=" + client.CurrentState);
		if (client.IsReady)
		{
			OnNetReady();
		}
	}

	private void Detach()
	{
		if (_client == null)
		{
			return;
		}
		_client.Ready -= OnNetReady;
		_client.Joined -= OnNetJoined;
		_client.Left -= OnNetLeft;
		_client.Disconnected -= OnNetDisconnected;
		_client.Denied -= OnNetDenied;
		_client.RoomsUpdated -= OnNetRoomsUpdated;
		_client.MapChanged -= OnNetMapChanged;
		_client = null;
		_readySent = false;
		_roster.Clear();
		_rosterSignature = string.Empty;
	}

	// ------------------------------------------------------------------
	// Transport events -> PUN messages
	// ------------------------------------------------------------------

	private void OnNetReady()
	{
		if (_readySent)
		{
			return;
		}
		_readySent = true;
		Send(PhotonNetworkingMessage.OnConnectedToPhoton);
	}

	private void OnNetJoined()
	{
		// The roster arrives right after SJoinOk: snapshot it first so the
		// players already in the room are not reported as just connected.
		SnapshotRoster();
		Send(PhotonNetworkingMessage.OnJoinedRoom);
	}

	private void OnNetLeft()
	{
		_roster.Clear();
		_rosterSignature = string.Empty;
		Send(PhotonNetworkingMessage.OnLeftRoom);
	}

	private void OnNetDisconnected()
	{
		_roster.Clear();
		_rosterSignature = string.Empty;
		_readySent = false;
		Send(PhotonNetworkingMessage.OnDisconnectedFromPhoton);
	}

	private void OnNetDenied(string reason)
	{
		NetClient client = _client;
		short code = (client == null) ? (short)0 : (short)client.LastDenyCode;
		Send(PhotonNetworkingMessage.OnPhotonJoinRoomFailed, code, reason ?? string.Empty);
	}

	private void OnNetRoomsUpdated()
	{
		Send(PhotonNetworkingMessage.OnReceivedRoomListUpdate);
	}

	private void OnNetMapChanged(string previous, string next)
	{
		Hashtable changed = new Hashtable();
		changed["map"] = next ?? string.Empty;
		changed["previous"] = previous ?? string.Empty;
		Send(PhotonNetworkingMessage.OnPhotonCustomRoomPropertiesChanged, changed);
	}

	// ------------------------------------------------------------------
	// Roster diff -> OnPhotonPlayerConnected / OnPhotonPlayerDisconnected
	// ------------------------------------------------------------------

	private void PollRoster()
	{
		NetClient client = _client;
		if (client == null || !client.IsReady || client.RoomId < 0)
		{
			return;
		}
		string signature = Signature(client);
		if (signature == _rosterSignature)
		{
			return;
		}
		_rosterSignature = signature;
		DiffRoster(client);
	}

	private static string Signature(NetClient client)
	{
		StringBuilder sb = new StringBuilder(64);
		sb.Append(client.Players.Count);
		for (int i = 0; i < client.Players.Count; i++)
		{
			sb.Append(':').Append(client.Players[i].Id);
		}
		return sb.ToString();
	}

	private void DiffRoster(NetClient client)
	{
		// Someone left: everything we knew that the server no longer reports.
		List<ushort> gone = null;
		foreach (KeyValuePair<ushort, PhotonPlayer> pair in _roster)
		{
			if (!HasPlayer(client, pair.Key))
			{
				if (gone == null)
				{
					gone = new List<ushort>();
				}
				gone.Add(pair.Key);
			}
		}
		if (gone != null)
		{
			for (int i = 0; i < gone.Count; i++)
			{
				PhotonPlayer player = _roster[gone[i]];
				_roster.Remove(gone[i]);
				Send(PhotonNetworkingMessage.OnPhotonPlayerDisconnected, player);
			}
		}
		// Someone joined.
		for (int i = 0; i < client.Players.Count; i++)
		{
			NetClient.PlayerInfo info = client.Players[i];
			if (_roster.ContainsKey(info.Id))
			{
				continue;
			}
			PhotonPlayer player = new PhotonPlayer(info.Id == client.PlayerId, info.Id, info.Name ?? string.Empty);
			_roster[info.Id] = player;
			Send(PhotonNetworkingMessage.OnPhotonPlayerConnected, player);
		}
	}

	private void SnapshotRoster()
	{
		_roster.Clear();
		NetClient client = _client;
		if (client == null)
		{
			_rosterSignature = string.Empty;
			return;
		}
		for (int i = 0; i < client.Players.Count; i++)
		{
			NetClient.PlayerInfo info = client.Players[i];
			_roster[info.Id] = new PhotonPlayer(info.Id == client.PlayerId, info.Id, info.Name ?? string.Empty);
		}
		_rosterSignature = Signature(client);
	}

	private static bool HasPlayer(NetClient client, ushort id)
	{
		for (int i = 0; i < client.Players.Count; i++)
		{
			if (client.Players[i].Id == id)
			{
				return true;
			}
		}
		return false;
	}

	// ------------------------------------------------------------------

	/// <summary>
	/// One place where a game callback exception is caught: a broken override
	/// must not break the receive loop or eat the next callback.
	/// </summary>
	private static void Send(PhotonNetworkingMessage message, params object[] parameters)
	{
		try
		{
			PhotonClassesManager.SendMessage(message, parameters);
		}
		catch (Exception e)
		{
			Debug.LogError("[Bridge] " + message + " threw: " + e);
		}
	}
}
