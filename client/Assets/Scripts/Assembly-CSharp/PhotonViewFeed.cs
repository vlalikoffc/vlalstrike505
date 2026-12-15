using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using UnityEngine;

/// <summary>
/// View serialization pass for protocol v8.
///
/// PUN drives OnPhotonSerializeView from NetworkingPeer.RunViewUpdate with a
/// byte buffer it owns. v8 has no such buffer: the only per-actor state on the
/// wire is the player snapshot (SSnapshot 105 / SPlayers 114) that NetPlayers
/// already interpolates. So the pass here is read-only for remote owners and a
/// no-op for the local owner (the local transform travels in CInput, sending it
/// twice would fight the server).
///
/// The payload handed to PhotonStream has a FIXED layout and a fixed count,
/// Stride entries, always in the same order. There is no "read until the buffer
/// ends" heuristic: a component that wants more values than the stride carries
/// gets none and keeps its current value (PhotonStream's documented behaviour),
/// and a change of the layout is a compile-time edit of this file.
///
///   [0] Vector3 position
///   [1] float   yaw
///   [2] float   pitch
///   [3] bool    alive
///   [4] byte    team
/// </summary>
public static class PhotonViewFeed
{
	/// <summary>Number of values in one view payload. Fixed by this file, never by the packet length.</summary>
	public const int Stride = 5;

	private static readonly HashSet<string> Warned = new HashSet<string>();
	private static readonly List<PhotonView> Buffer = new List<PhotonView>(32);

	private static void WarnOnce(string key, string message)
	{
		if (!Warned.Add(key))
		{
			return;
		}
		VlalLog.Info("[PhotonView] " + message);
	}

	/// <summary>"key=value, ..." for refusal logs; NaN and nulls stay readable.</summary>
	public static string KeyList(Hashtable table)
	{
		if (table == null || table.Count == 0)
		{
			return "empty";
		}
		System.Text.StringBuilder builder = new System.Text.StringBuilder(table.Count * 8);
		foreach (System.Collections.DictionaryEntry entry in table)
		{
			if (builder.Length > 0)
			{
				builder.Append(", ");
			}
			builder.Append(entry.Key);
			builder.Append('=');
			builder.Append(entry.Value == null ? "null" : entry.Value.ToString());
		}
		return builder.ToString();
	}

	/// <summary>Called when a new scene is loaded: the previous views are gone.</summary>
	public static void Reset()
	{
		Buffer.Clear();
	}

	/// <summary>
	/// One serialization pass: every registered remote view gets the pose of its
	/// owner from NetPlayers. Views owned by the local player are skipped once
	/// with a log line, views of players the server did not report yet are
	/// skipped quietly (join in progress).
	/// </summary>
	public static void RunViewUpdate(NetPeerBridge bridge)
	{
		NetClient net = NetClient.Instance;
		NetPeerBridge peer = bridge ?? PhotonNetwork.networkingPeer;
		if (net == null || peer == null || !net.IsReady)
		{
			return;
		}
		NetPlayers players = NetPlayers.Instance;
		Buffer.Clear();
		foreach (PhotonView view in peer.Views)
		{
			if (view != null)
			{
				Buffer.Add(view);
			}
		}
		for (int i = 0; i < Buffer.Count; i++)
		{
			PhotonView view = Buffer[i];
			if (view == null)
			{
				continue;
			}
			if (view.ownerId == net.PlayerId)
			{
				WarnOnce("local:" + view.viewID, "view " + view.viewID + " is owned by the local player; the pose goes in CInput, not in a serialize view");
				continue;
			}
			NetPlayers.RemoteView remote;
			if (players == null || !players.TryGetRemote((ushort)view.ownerId, out remote))
			{
				continue;
			}
			object[] payload = new object[Stride];
			payload[0] = remote.Position;
			payload[1] = remote.Yaw;
			payload[2] = remote.Pitch;
			payload[3] = remote.Alive;
			payload[4] = remote.Team;
			PhotonStream stream = new PhotonStream(false, payload);
			PhotonPlayer sender = PhotonPlayer.Find(view.ownerId);
			PhotonMessageInfo info = new PhotonMessageInfo(sender, PhotonNetwork.ServerTimestamp, view);
			try
			{
				view.DeserializeView(stream, info);
			}
			catch (Exception exception)
			{
				WarnOnce("view:" + view.viewID, "view " + view.viewID + " OnPhotonSerializeView threw: " + exception.Message);
			}
		}
		Buffer.Clear();
	}
}

/// <summary>
/// 30 Hz driver for PhotonViewFeed. PhotonHandler exists in the tree but nothing
/// creates it (no AddComponent anywhere), and PUN's update loop is not ours to
/// run, so the view pass gets its own small MonoBehaviour owned by NetClient's
/// lifetime.
/// </summary>
public sealed class PhotonViewFeedDriver : MonoBehaviour
{
	public static PhotonViewFeedDriver Instance { get; private set; }

	public static void Ensure()
	{
		if (Instance != null)
		{
			return;
		}
		GameObject go = new GameObject("PhotonViewFeed");
		UnityEngine.Object.DontDestroyOnLoad(go);
		Instance = go.AddComponent<PhotonViewFeedDriver>();
	}

	private float nextPass;

	private void Awake()
	{
		if (Instance != null && Instance != this)
		{
			UnityEngine.Object.Destroy(base.gameObject);
			return;
		}
		Instance = this;
	}

	private void Update()
	{
		NetClient net = NetClient.Instance;
		if (net == null || !net.IsReady)
		{
			return;
		}
		float now = Time.unscaledTime;
		if (now < nextPass)
		{
			return;
		}
		int tickRate = net.TickRate > 0 ? net.TickRate : 30;
		nextPass = now + 1f / tickRate;
		PhotonViewFeed.RunViewUpdate(null);
	}
}
