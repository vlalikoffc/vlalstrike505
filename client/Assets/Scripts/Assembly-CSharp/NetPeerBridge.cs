using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using UnityEngine;

/// <summary>
/// Thin stand-in for PUN's NetworkingPeer (104 KB) over the 5.0.5 transport.
///
/// The game reaches the transport through PhotonNetwork.networkingPeer in 65
/// places (Room, PhotonView, PhotonPlayer, PhotonHandler, RegionManager). Those
/// members are implemented here on top of NetClient / NetPlayers; nothing is
/// invented and no PUN state machine is emulated:
///
///   * roster, room, connection state, ping   -> NetClient fields;
///   * view registry (viewID -> PhotonView)   -> local dictionary, keyed by the
///     view id rule documented in PROGRESS-F52.md;
///   * room / actor custom properties         -> refused, protocol v8 has none
///     (map = SMapChange, round = SEvent ERound, name = CSetName, team = CTeam);
///   * master client                          -> v8 is server authoritative;
///   * send / dispatch pumps                  -> LiteNetLib pumps itself inside
///     NetClient.Update, so the PUN pumps answer "nothing left to do".
///
/// Every refusal logs once, so a missing mapping shows up in the log instead of
/// behaving like a silent no-op.
/// </summary>
public sealed class NetPeerBridge
{
	/// <summary>View ids per actor: viewID = actorId * ViewIdStride + index.</summary>
	public const int ViewIdStride = 1000;

	/// <summary>Highest index inside one actor's stride; 0 means "no view".</summary>
	public const int MaxViewIndex = ViewIdStride - 1;

	private readonly Dictionary<int, PhotonPlayer> _actors = new Dictionary<int, PhotonPlayer>(16);
	private readonly Dictionary<int, PhotonView> _views = new Dictionary<int, PhotonView>(32);
	private readonly List<int> _deadViews = new List<int>(8);
	private static readonly List<Region> NoRegions = new List<Region>();

	private int _rosterSignature = 1;
	private float _readyAt;
	private float _lastOutgoing;
	private int _levelPrefix;
	private bool _warnedRoomProps;
	private bool _warnedActorProps;
	private bool _warnedOwnership;
	private bool _warnedLevelProps;
	private bool _warnedSendPump;

	private static NetClient Net
	{
		get
		{
			return NetClient.Instance;
		}
	}

	// ---------------------------------------------------------------- roster

	/// <summary>Actors as PUN keeps them: actorId -> PhotonPlayer, local included.</summary>
	public Dictionary<int, PhotonPlayer> mActors
	{
		get
		{
			RefreshActors();
			return _actors;
		}
	}

	public PhotonPlayer[] PlayerList
	{
		get
		{
			return PhotonNetwork.playerList;
		}
	}

	public PhotonPlayer MyPlayer
	{
		get
		{
			return PhotonNetwork.player;
		}
	}

	public PhotonPlayer mLocalPlayer
	{
		get
		{
			return PhotonNetwork.player;
		}
	}

	/// <summary>Protocol v8 has no master client: every decision belongs to the server.</summary>
	public int mMasterClientId
	{
		get
		{
			return -1;
		}
	}

	public PhotonPlayer GetPlayerWithId(int id)
	{
		RefreshActors();
		PhotonPlayer found;
		if (_actors.TryGetValue(id, out found))
		{
			return found;
		}
		return null;
	}

	/// <summary>
	/// Rebuilds the actor dictionary when the server roster changed. The roster
	/// arrives whole in SPlayers, so a cheap signature (count, ids, name
	/// lengths, teams) is enough to know when to rebuild.
	/// </summary>
	private void RefreshActors()
	{
		NetClient net = Net;
		if (net == null || net.Players == null)
		{
			if (_actors.Count != 0)
			{
				_actors.Clear();
				_rosterSignature = 1;
			}
			return;
		}
		int signature = net.Players.Count * 397 + 1;
		for (int i = 0; i < net.Players.Count; i++)
		{
			NetClient.PlayerInfo row = net.Players[i];
			signature ^= row.Id * 31 + (row.Name == null ? 0 : row.Name.Length) * 7 + row.Team;
		}
		if (signature == _rosterSignature)
		{
			return;
		}
		_rosterSignature = signature;
		_actors.Clear();
		for (int i = 0; i < net.Players.Count; i++)
		{
			NetClient.PlayerInfo row = net.Players[i];
			PhotonPlayer player = new PhotonPlayer(row.Id == net.PlayerId, row.Id, row.Name);
			Hashtable props = new Hashtable();
			props[(byte)255] = row.Name;
			props["t"] = row.Team;
			props["k"] = row.Kills;
			props["d"] = row.Deaths;
			props["de"] = !row.Alive;
			props["l"] = row.Level;
			player.InternalCacheProperties(props);
			_actors[row.Id] = player;
		}
	}

	// ------------------------------------------------------------------ room

	public Room CurrentRoom
	{
		get
		{
			return PhotonNetwork.room;
		}
	}

	/// <summary>Region list of PUN. v8 finds servers by broadcast, so it is empty, not null.</summary>
	public List<Region> AvailableRegions
	{
		get
		{
			return NoRegions;
		}
	}

	/// <summary>Level prefix of PUN view ids. Our ids carry the actor, not the level.</summary>
	public int currentLevelPrefix
	{
		get
		{
			return _levelPrefix;
		}
	}

	public void SetLevelPrefix(int prefix)
	{
		_levelPrefix = prefix;
	}

	// ------------------------------------------------------------ connection

	public ClientState State
	{
		get
		{
			return PhotonNetwork.connectionStateDetailed;
		}
	}

	public ClientState PeerState
	{
		get
		{
			return PhotonNetwork.connectionStateDetailed;
		}
	}

	/// <summary>Milliseconds since the handshake finished, 0 while not ready.</summary>
	public int ConnectionTime
	{
		get
		{
			NetClient net = Net;
			if (net == null || !net.IsReady)
			{
				_readyAt = 0f;
				return 0;
			}
			if (_readyAt <= 0f)
			{
				_readyAt = Time.unscaledTime;
			}
			return (int)((Time.unscaledTime - _readyAt) * 1000f);
		}
	}

	public int LastSendOutgoingTime
	{
		get
		{
			return (int)(_lastOutgoing * 1000f);
		}
	}

	/// <summary>
	/// LiteNetLib flushes on NetClient.Update: there is no outgoing queue to
	/// drain here, so the pump reports "nothing left" and the PUN while-loop
	/// in PhotonHandler ends after one call.
	/// </summary>
	public bool SendOutgoingCommands()
	{
		NetClient net = Net;
		if (net == null)
		{
			return false;
		}
		_lastOutgoing = Time.unscaledTime;
		if (!_warnedSendPump)
		{
			_warnedSendPump = true;
			VlalLog.Info("[Net] SendOutgoingCommands: LiteNetLib flushes inside NetClient.Update, the PUN pump is a no-op");
		}
		return false;
	}

	/// <summary>NetClient.Update already polled the socket this frame.</summary>
	public bool DispatchIncomingCommands()
	{
		return false;
	}

	public void SendAcksOnly()
	{
	}

	/// <summary>Per-view serialization pass, see PhotonViewFeed.RunViewUpdate.</summary>
	public void RunViewUpdate()
	{
		PhotonViewFeed.RunViewUpdate(this);
	}

	public void NewSceneLoaded()
	{
		PruneViews();
		PhotonViewFeed.Reset();
	}

	/// <summary>Room properties do not exist in v8: the level comes from SMapChange.</summary>
	public void SetLevelInPropsIfSynced(string levelName)
	{
		if (!_warnedLevelProps)
		{
			_warnedLevelProps = true;
			string line = "[PhotonNetwork] SetLevelInPropsIfSynced('" + levelName + "'): v8 has no room properties, the map arrives in SMapChange";
			VlalLog.Info(line);
		}
	}

	/// <summary>Map sync is server driven (SMapChange); nothing to load from props.</summary>
	public void LoadLevelIfSynced()
	{
	}

	/// <summary>No master client means nothing to switch.</summary>
	public void UpdateMasterClient()
	{
	}

	public void ConnectToRegionMaster(CloudRegionCode region)
	{
		NetClient net = Net;
		if (net == null)
		{
			return;
		}
		PhotonNetwork.WarnOnce("ConnectToRegionMaster", "v8 connects by discovery, the region '" + region + "' is ignored");
		net.AutoConnect();
	}

	// ------------------------------------------------------------ properties

	public bool OpSetPropertiesOfRoom(Hashtable properties)
	{
		return OpSetPropertiesOfRoom(properties, null, false);
	}

	/// <summary>Expected-value form of the PUN call; the expected table is ignored for the same reason.</summary>
	public bool OpSetPropertiesOfRoom(Hashtable properties, Hashtable expected)
	{
		return OpSetPropertiesOfRoom(properties, expected, false);
	}

	/// <summary>
	/// v8 has no room custom properties. The call is refused once instead of
	/// pretending the value reached the room.
	/// </summary>
	public bool OpSetPropertiesOfRoom(Hashtable properties, Hashtable expected, bool webForward)
	{
		if (properties == null || properties.Count == 0)
		{
			return false;
		}
		if (!_warnedRoomProps)
		{
			_warnedRoomProps = true;
			string line = "[PhotonNetwork] OpSetPropertiesOfRoom(" + PhotonViewFeed.KeyList(properties) + "): v8 has no room properties; map = SMapChange, round = SEvent ERound, score = SEvent EScoreUpdate";
			VlalLog.Info(line);
			UnityEngine.Debug.LogWarning(line);
		}
		return false;
	}

	/// <summary>
	/// Actor properties are split: name goes through CSetName, team through
	/// CTeam, everything else has no v8 message and is refused.
	/// </summary>
	public bool OpSetPropertiesOfActor(int actorId, Hashtable properties, Hashtable expected, bool webForward)
	{
		NetClient net = Net;
		if (net == null || properties == null || properties.Count == 0)
		{
			return false;
		}
		bool sent = false;
		if (properties.ContainsKey(byte.MaxValue))
		{
			object name = properties[byte.MaxValue];
			if (name is string)
			{
				net.SetName((string)name);
				sent = true;
			}
		}
		if (properties.ContainsKey("t"))
		{
			object team = properties["t"];
			if (team is byte)
			{
				net.SendTeam((byte)team);
				sent = true;
			}
			else if (team is int)
			{
				net.SendTeam((byte)(int)team);
				sent = true;
			}
		}
		if (!sent && !_warnedActorProps)
		{
			_warnedActorProps = true;
			string line = "[PhotonNetwork] OpSetPropertiesOfActor(" + actorId + ", " + PhotonViewFeed.KeyList(properties) + "): v8 carries name (CSetName) and team (CTeam) only";
			VlalLog.Info(line);
			UnityEngine.Debug.LogWarning(line);
		}
		return sent;
	}

	public bool OpRaiseEvent(byte eventCode, object eventContent, bool sendReliable, RaiseEventOptions options)
	{
		return PhotonEvents.Raise(eventCode, eventContent, sendReliable, options);
	}

	// ---------------------------------------------------------------- views

	public void RegisterPhotonView(PhotonView view)
	{
		if (view == null || view.viewID == 0)
		{
			return;
		}
		_views[view.viewID] = view;
	}

	public bool LocalCleanPhotonView(PhotonView view)
	{
		if (view == null)
		{
			return false;
		}
		return _views.Remove(view.viewID);
	}

	public PhotonView GetPhotonView(int viewID)
	{
		PhotonView view;
		if (!_views.TryGetValue(viewID, out view))
		{
			return null;
		}
		if (view == null)
		{
			_views.Remove(viewID);
			return null;
		}
		return view;
	}

	public int ViewCount
	{
		get
		{
			return _views.Count;
		}
	}

	public Dictionary<int, PhotonView>.ValueCollection Views
	{
		get
		{
			return _views.Values;
		}
	}

	/// <summary>Drops views whose GameObject died with the previous scene.</summary>
	public void PruneViews()
	{
		_deadViews.Clear();
		foreach (KeyValuePair<int, PhotonView> pair in _views)
		{
			if (pair.Value == null)
			{
				_deadViews.Add(pair.Key);
			}
		}
		for (int i = 0; i < _deadViews.Count; i++)
		{
			_views.Remove(_deadViews[i]);
		}
		_deadViews.Clear();
	}

	/// <summary>PUN instantiation buffers do not exist in v8: NetPlayers spawns from SPlayers.</summary>
	public object[] FetchInstantiationData(int instantiationId)
	{
		return null;
	}

	public bool RequestOwnership(int viewId, int ownerId)
	{
		WarnOwnership("RequestOwnership", viewId);
		return false;
	}

	public bool TransferOwnership(int viewId, int newOwnerId)
	{
		WarnOwnership("TransferOwnership", viewId);
		return false;
	}

	private void WarnOwnership(string member, int viewId)
	{
		if (_warnedOwnership)
		{
			return;
		}
		_warnedOwnership = true;
		string line = "[PhotonNetwork] " + member + "(" + viewId + "): ownership is decided by the server in v8, the PUN transfer is refused";
		VlalLog.Info(line);
		UnityEngine.Debug.LogWarning(line);
	}
}
