using System;
using System.Collections.Generic;
using LiteNetLib;
using UnityEngine;

/// <summary>
/// Network state of the players in the room: the roster from SPlayers (v8
/// trailer: explicit version, fixed stride, three skin slots, clan), the
/// snapshot from SSnapshot, remote interpolation samples, the input stream to
/// the server and the reconciliation of the local player.
///
/// F5.1 keeps the net core only. Bodies are not instantiated here: the
/// 5.0.5 prefab needs ControllerManager.ForceRemote so a remote copy does not
/// take over the camera and input, and that flag is added in F5.3 together
/// with the PhotonView owner guard (09-client-net-audit.md §6.4). The state
/// below is what F5.4 renders from: TryGetRemote gives the interpolated pose,
/// appearance and weapon of every other player.
/// </summary>
public sealed class NetPlayers : MonoBehaviour
{
	/// <summary>One remote player as the renderer sees it.</summary>
	public struct RemoteView
	{
		public ushort Id;
		public string Name;
		public byte Team;
		public bool Alive;
		public bool Zombie;
		public bool Grounded;
		public bool Reloading;
		public Vector3 Position;
		public float Yaw;
		public float Pitch;
		public int Health;
		public byte WeaponSlot;
		public int WeaponId;
		public int WeaponSkinId;
		public int Level;
		public int AccountKey;
		public int Head;
		public int Body;
		public int Legs;
		public string Clan;
		public int Kills;
		public int Deaths;
	}

	private struct RemoteSample
	{
		public float Time;
		public Vector3 Pos;
		public float Yaw;
		public float Pitch;
	}

	private sealed class Remote
	{
		public ushort Id;
		public string Name = "";
		public byte Team;
		public bool Alive;
		public bool Zombie;
		public bool Grounded;
		public bool Reloading;
		public int Health;
		public byte WeaponSlot;
		public int WeaponId = -1;
		public int WeaponSkinId;
		public int Level;
		public int AccountKey;
		public int Head;
		public int Body;
		public int Legs;
		public string Clan = "";
		public int Kills;
		public int Deaths;

		public Vector3 Position;
		public float Yaw;
		public float Pitch;

		public readonly RemoteSample[] Samples = new RemoteSample[32];
		public int SampleStart;
		public int SampleCount;

		public void ClearSamples()
		{
			SampleStart = 0;
			SampleCount = 0;
		}

		public void AddSample(RemoteSample sample)
		{
			int capacity = Samples.Length;
			Samples[(SampleStart + SampleCount) % capacity] = sample;
			if (SampleCount < capacity)
			{
				SampleCount++;
			}
			else
			{
				SampleStart = (SampleStart + 1) % capacity;
			}
		}

		public RemoteSample GetSample(int index)
		{
			return Samples[(SampleStart + index) % Samples.Length];
		}
	}

	private struct InputSample
	{
		public uint Seq;
		public Vector3 Pos;
		public float Yaw;
		public float Pitch;
	}

	private const float InputInterval = 1f / 30f;
	private const float AmmoQueryInterval = 0.2f;
	private const float RemoteDelay = 0.1f;
	private const float MaxExtrapolation = 0.15f;
	private const float HardSnapDistance = 2f;
	private const float SmoothDistance = 0.25f;
	private const float RemoteTeleportDistance = 4f;
	private const int HistoryCapacity = 120;

	public static NetPlayers Instance { get; private set; }

	/// <summary>
	/// Jump bit of CInput. PlayerInput in 5.0.5 has no public jump state, so the
	/// input layer sets this (F5.4 wires PlayerInput.IsJump into it); it stays
	/// false and the server sees a jump-free input until then.
	/// Crouch is never set: 5.0.5 has no crouch, the protocol keeps the bit
	/// reserved and the server ignores it.
	/// </summary>
	public bool Jump;

	/// <summary>Ammo state of the local weapon, straight from SWeaponState.</summary>
	public NetClient.WeaponStatePacket LocalWeapon;
	public bool HasLocalWeapon;

	private readonly Dictionary<ushort, Remote> _remotes = new Dictionary<ushort, Remote>();
	private readonly List<ushort> _remoteIds = new List<ushort>();
	private PlayerInput _local;

	/// <summary>Room whose SJoinOk spawn point was already applied.</summary>
	private int _spawnRoomId = -2;
	private float _nextSend;
	private float _nextAmmoQuery;
	private float _lastInputAt;
	private uint _seq = 1;
	private int _lastHealth = -1;
	private string _sceneName = "";

	private readonly InputSample[] _history = new InputSample[HistoryCapacity];
	private int _historyStart;
	private int _historyCount;

	private Vector3 _corrOffset;
	private float _corrRemaining;
	private bool _corrActive;
	private uint _lastAckSeq;
	private uint _lastCorrectionNumber;

	public event Action<ushort> RemoteAdded;
	public event Action<ushort> RemoteRemoved;

	private void Awake()
	{
		Instance = this;
		UnityEngine.Object.DontDestroyOnLoad(base.gameObject);
		_sceneName = CurrentScene();
	}

	private void OnDestroy()
	{
		if (Instance == this)
		{
			Instance = null;
		}
		ClearRemotes();
	}

	private static string CurrentScene()
	{
		// LevelManager.GetSceneName is the 5.0.5 accessor; Application.
		// loadedLevelName and OnLevelWasLoaded are Unity 4/5 APIs that Unity
		// 2021 no longer drives, so the scene change is polled instead.
		try
		{
			return LevelManager.GetSceneName() ?? "";
		}
		catch (Exception)
		{
			return "";
		}
	}

	private void DetectSceneChange()
	{
		string scene = CurrentScene();
		if (string.Equals(scene, _sceneName, StringComparison.Ordinal))
		{
			return;
		}
		_sceneName = scene;
		ClearRemotes();
		_local = null;
		_lastHealth = -1;
		_lastAckSeq = 0;
		_lastCorrectionNumber = 0;
		_lastInputAt = 0f;
		HasLocalWeapon = false;
		ClearHistory();
		StopCorrection();
		VlalLog.Info("scene changed to \"" + scene + "\", net state reset");
	}

	public void ClearRemotes()
	{
		if (_remotes.Count > 0)
		{
			List<ushort> ids = new List<ushort>(_remotes.Keys);
			_remotes.Clear();
			_remoteIds.Clear();
			Action<ushort> handler = RemoteRemoved;
			if (handler != null)
			{
				for (int i = 0; i < ids.Count; i++)
				{
					handler(ids[i]);
				}
			}
		}
	}

	public int RemoteCount => _remoteIds.Count;

	/// <summary>Ids of the players currently in the room, in roster order.</summary>
	public IList<ushort> RemoteIds => _remoteIds;

	public bool TryGetRemote(ushort id, out RemoteView view)
	{
		Remote r;
		if (!_remotes.TryGetValue(id, out r))
		{
			view = default(RemoteView);
			return false;
		}
		view = new RemoteView();
		view.Id = r.Id;
		view.Name = r.Name;
		view.Team = r.Team;
		view.Alive = r.Alive;
		view.Zombie = r.Zombie;
		view.Grounded = r.Grounded;
		view.Reloading = r.Reloading;
		view.Position = r.Position;
		view.Yaw = r.Yaw;
		view.Pitch = r.Pitch;
		view.Health = r.Health;
		view.WeaponSlot = r.WeaponSlot;
		view.WeaponId = r.WeaponId;
		view.WeaponSkinId = r.WeaponSkinId;
		view.Level = r.Level;
		view.AccountKey = r.AccountKey;
		view.Head = r.Head;
		view.Body = r.Body;
		view.Legs = r.Legs;
		view.Clan = r.Clan;
		view.Kills = r.Kills;
		view.Deaths = r.Deaths;
		return true;
	}

	private void Update()
	{
		DetectSceneChange();

		NetClient client = NetClient.Instance;
		if (client == null || !client.IsReady || client.LocalSession || client.RoomId < 0)
		{
			StopCorrection();
			return;
		}

		EnsureLocal();
		if (_local == null)
		{
			return;
		}

		float now = Time.unscaledTime;
		if (now >= _nextAmmoQuery)
		{
			_nextAmmoQuery = now + AmmoQueryInterval;
			client.SendWeaponQuery();
		}

		if (now < _nextSend)
		{
			return;
		}

		float dt = _lastInputAt > 0f ? now - _lastInputAt : InputInterval;
		_lastInputAt = now;
		_nextSend = now + InputInterval;
		byte dtTicks = (byte)Mathf.Clamp(Mathf.RoundToInt(dt * 60f), 1, 4);

		Vector2 move = _local.MoveAxis;
		float yaw = _local.FPCamera != null ? _local.FPCamera.Yaw : 0f;
		float pitch = _local.FPCamera != null ? _local.FPCamera.Pitch : 0f;

		byte buttons = 0;
		if (Jump)
		{
			buttons |= NetProtocol.BtnJump;
		}
		if (_local.PlayerWeapon != null)
		{
			if (_local.PlayerWeapon.isFire)
			{
				buttons |= NetProtocol.BtnFire;
			}
			if (_local.PlayerWeapon.isReload)
			{
				buttons |= NetProtocol.BtnReload;
			}
		}

		uint seq = _seq++;
		client.SendInput(seq, dtTicks, move.x, move.y, yaw, pitch, buttons);
		PushHistory(seq, _local.transform.position, yaw, pitch);
	}

	private void LateUpdate()
	{
		UpdateLocalCorrection();
		RenderRemotes();
	}

	private void EnsureLocal()
	{
		if (_local != null)
		{
			return;
		}
		try
		{
			ControllerManager controller = GameManager.GetController();
			if (controller != null)
			{
				_local = controller.PlayerInput;
			}
		}
		catch (Exception)
		{
			_local = null;
		}
		if (_local != null)
		{
			_lastHealth = -1;
			Debug.Log("[Net] local input ready pos=" + _local.transform.position);
			ApplyServerSpawn();
		}
	}


	/// <summary>
	/// SJoinOk carries the spawn point the server picked (Spawn, SpawnYaw). The
	/// prefab is created at the origin by GameManager, so the first correction
	/// would teleport the player anyway; placing it here makes the entry land
	/// on the map at once. Runs once per room.
	/// </summary>
	private void ApplyServerSpawn()
	{
		NetClient client = NetClient.Instance;
		if (client == null || _spawnRoomId == client.RoomId)
		{
			return;
		}
		if (client.Spawn == Vector3.zero && Mathf.Approximately(client.SpawnYaw, 0f))
		{
			// A room whose spawn is exactly the origin is legitimate, but without a
			// yaw it is far more likely to be a roster row that never arrived.
			return;
		}
		_spawnRoomId = client.RoomId;
		SnapLocal(client.Spawn, client.SpawnYaw, 0f);
		Debug.Log("[Net] spawn snap to " + client.Spawn + " yaw=" + client.SpawnYaw.ToString("F1") + " room=" + client.RoomId);
	}

	private void PushHistory(uint seq, Vector3 pos, float yaw, float pitch)
	{
		int capacity = HistoryCapacity;
		InputSample sample = default(InputSample);
		sample.Seq = seq;
		sample.Pos = pos;
		sample.Yaw = yaw;
		sample.Pitch = pitch;
		if (_historyCount < capacity)
		{
			_history[(_historyStart + _historyCount) % capacity] = sample;
			_historyCount++;
		}
		else
		{
			_history[_historyStart] = sample;
			_historyStart = (_historyStart + 1) % capacity;
		}
	}

	private void ClearHistory()
	{
		_historyStart = 0;
		_historyCount = 0;
	}

	private void PruneHistory(uint ack)
	{
		int capacity = HistoryCapacity;
		while (_historyCount > 0 && _history[_historyStart].Seq <= ack)
		{
			_historyStart = (_historyStart + 1) % capacity;
			_historyCount--;
		}
	}

	private bool TryGetHistory(uint ack, out InputSample sample)
	{
		sample = default(InputSample);
		int capacity = HistoryCapacity;
		for (int i = _historyCount - 1; i >= 0; i--)
		{
			InputSample s = _history[(_historyStart + i) % capacity];
			if (s.Seq <= ack)
			{
				sample = s;
				return true;
			}
		}
		return false;
	}

	private void StopCorrection()
	{
		_corrActive = false;
		_corrOffset = Vector3.zero;
		_corrRemaining = 0f;
	}

	/// <summary>
	/// SCorrect v8: position, angles, ack, grounded, velocityY and the monotonic
	/// correction number. The error is measured against the local position when
	/// the acknowledged input was sent, so movement made after the ack is not
	/// dragged backwards.
	/// </summary>
	public void OnCorrection(Vector3 pos, float yaw, float pitch, uint ack, bool grounded, float velocityY, uint correctionNumber)
	{
		NetClient client = NetClient.Instance;
		if (client == null || client.LocalSession || client.RoomId < 0)
		{
			return;
		}
		// Corrections can overtake each other on the wire; the number says
		// which one is the newest.
		if (correctionNumber != 0 && correctionNumber <= _lastCorrectionNumber)
		{
			return;
		}
		if (correctionNumber != 0)
		{
			_lastCorrectionNumber = correctionNumber;
		}
		EnsureLocal();
		if (_local == null)
		{
			return;
		}
		try
		{
			if (ack != 0 && ack <= _lastAckSeq)
			{
				return;
			}
			Vector3 before = _local.transform.position;
			InputSample angleRef = default(InputSample);
			bool hasAngleRef = ack != 0 && TryGetHistory(ack, out angleRef);
			InputSample positionRef = default(InputSample);
			bool hasPositionRef = hasAngleRef;
			if (hasPositionRef)
			{
				InputSample after;
				positionRef = TryGetHistory(ack + 1, out after) ? after : angleRef;
			}
			if (ack != 0)
			{
				PruneHistory(ack);
				_lastAckSeq = ack;
			}

			Vector3 error = hasPositionRef ? (pos - positionRef.Pos) : (pos - before);
			// Anything below the physics contact tolerance is noise: the capsule
			// rests one skin width above the floor, so a few millimetres of
			// vertical error is always there. Chasing it is exactly the constant
			// jitter this code used to produce.
			if (error.magnitude < 0.03f)
			{
				error = Vector3.zero;
			}
			if (grounded && Mathf.Abs(error.y) < 0.15f)
			{
				error.y = 0f;
			}
			// A correction must never lift the body off a ledge or drop it
			// through the floor: vertical reconciliation is the grounded flag's
			// business, not the position's.
			if (Mathf.Abs(velocityY) < 0.01f)
			{
				error.y = 0f;
			}

			bool teleport = error.magnitude > HardSnapDistance;
			if (teleport)
			{
				SnapLocal(pos, yaw, pitch);
				ClearHistory();
				StopCorrection();
				Debug.Log("[Net] correction snap from=(" + Fmt(before) + ") to=(" + Fmt(pos) + ") d=" +
					error.magnitude.ToString("F2") + " ack=" + ack + " n=" + correctionNumber);
				return;
			}

			if (error.sqrMagnitude < 0.000004f)
			{
				return;
			}

			float distance = error.magnitude;
			float duration = distance <= SmoothDistance
				? 0.1f
				: Mathf.Lerp(0.1f, 0.3f, Mathf.InverseLerp(SmoothDistance, HardSnapDistance, distance));
			// Accumulate instead of overwriting: a snapshot arrives every 100 ms
			// while a correction needs ~120 ms to play out.
			_corrOffset += error;
			_corrOffset = Vector3.ClampMagnitude(_corrOffset, HardSnapDistance - 0.01f);
			_corrRemaining = duration;
			_corrActive = true;
		}
		catch (Exception e)
		{
			Debug.LogWarning("[Net] correction: " + e.Message);
		}
	}

	private void SnapLocal(Vector3 pos, float yaw, float pitch)
	{
		if (_local == null)
		{
			return;
		}
		if (_local.FPController != null)
		{
			_local.FPController.SetPosition(pos);
		}
		if (_local.FPCamera != null)
		{
			_local.FPCamera.SetRotation(new Vector2(Mathf.Clamp(pitch, -89f, 89f), yaw));
		}
	}

	private void UpdateLocalCorrection()
	{
		if (!_corrActive)
		{
			return;
		}
		NetClient client = NetClient.Instance;
		if (client == null || !client.IsReady || client.LocalSession || _local == null)
		{
			StopCorrection();
			return;
		}
		float dt = Time.deltaTime;
		if (_corrRemaining <= 0f || dt <= 0f)
		{
			StopCorrection();
			return;
		}
		// Move, never teleport: the CharacterController sorts out walls, steps
		// and slopes itself, and the residual is capped to 3 m/s so even a
		// large error is a glide instead of a pop.
		float k = Mathf.Clamp01(dt / 0.12f);
		float maxStep = 3f * dt;
		Vector3 step = Vector3.ClampMagnitude(_corrOffset * k, maxStep);
		if (step.sqrMagnitude > 0.00000001f)
		{
			CharacterController controller = _local.FPController != null ? _local.FPController.mCharacterController : null;
			if (controller != null && controller.enabled)
			{
				controller.Move(step);
			}
			else if (_local.FPController != null)
			{
				_local.FPController.SetPosition(_local.transform.position + step);
			}
			_corrOffset -= step;
		}
		_corrRemaining -= dt;
		if (_corrRemaining <= 0f || _corrOffset.sqrMagnitude < 0.000001f)
		{
			StopCorrection();
		}
	}

	// ------------------------------------------------------------------
	// SSnapshot
	// ------------------------------------------------------------------

	public void OnSnapshot(NetPacketReader reader)
	{
		NetClient client = NetClient.Instance;
		if (client == null)
		{
			return;
		}

		reader.GetUInt();          // tick
		reader.GetFloat();         // server time
		reader.GetByte();          // round state (SPlayers/SRound own the HUD)
		reader.GetUShort();        // blue
		reader.GetUShort();        // red
		reader.GetFloat();         // round timer
		int count = reader.GetByte();
		ushort myId = client.PlayerId;

		for (int i = 0; i < count; i++)
		{
			ushort id = reader.GetUShort();
			byte flags = reader.GetByte();
			byte team = reader.GetByte();
			Vector3 pos = new Vector3(reader.GetFloat(), reader.GetFloat(), reader.GetFloat());
			float yaw = reader.GetFloat();
			float pitch = reader.GetFloat();
			ushort health = reader.GetUShort();
			byte slot = reader.GetByte();
			int weaponId = reader.GetUShort();
			int weaponSkin = reader.GetUShort();
			ushort kills = reader.GetUShort();
			ushort deaths = reader.GetUShort();
			// v8: three character-skin slots travel with the body.
			int head = reader.GetByte();
			int body = reader.GetByte();
			int legs = reader.GetByte();

			bool alive = (flags & 1) != 0;
			bool zombie = (flags & 2) != 0;
			try
			{
				if (id == myId)
				{
					ApplyLocal(health, alive);
				}
				else
				{
					ApplyRemote(id, flags, team, pos, yaw, pitch, slot, weaponId, weaponSkin, health, kills, deaths,
						zombie, alive, head, body, legs);
				}
			}
			catch (Exception e)
			{
				Debug.LogWarning("[Net] player " + id + " update: " + e.Message);
			}
		}
	}

	private void ApplyLocal(ushort health, bool alive)
	{
		if (_local == null || !alive)
		{
			return;
		}
		if (_lastHealth != health)
		{
			_lastHealth = health;
			_local.SetHealth(health);
		}
	}

	private void ApplyRemote(ushort id, byte flags, byte team, Vector3 pos, float yaw, float pitch, byte slot,
		int weaponId, int weaponSkin, ushort health, ushort kills, ushort deaths, bool zombie, bool alive,
		int head, int body, int legs)
	{
		Remote r;
		if (!_remotes.TryGetValue(id, out r))
		{
			r = new Remote();
			r.Id = id;
			r.Name = NameFor(id);
			_remotes[id] = r;
			_remoteIds.Add(id);
			Action<ushort> added = RemoteAdded;
			if (added != null)
			{
				added(id);
			}
			Debug.Log("[Net] remote " + id + " seen at (" + Fmt(pos) + ")");
		}

		r.Team = team;
		r.Health = health;
		r.Kills = kills;
		r.Deaths = deaths;
		r.Zombie = zombie;
		r.Alive = alive;
		r.Grounded = (flags & 4) != 0;
		r.Reloading = (flags & 16) != 0;
		r.Head = head;
		r.Body = body;
		r.Legs = legs;
		if (r.Level == 0)
		{
			r.Level = LevelFor(id);
		}

		if (alive && r.SampleCount > 0)
		{
			RemoteSample last = r.GetSample(r.SampleCount - 1);
			if ((pos - last.Pos).sqrMagnitude > RemoteTeleportDistance * RemoteTeleportDistance)
			{
				r.ClearSamples();
			}
		}
		if (!alive)
		{
			r.ClearSamples();
		}

		RemoteSample sample = default(RemoteSample);
		sample.Time = Time.unscaledTime;
		sample.Pos = pos;
		sample.Yaw = yaw;
		sample.Pitch = pitch;
		r.AddSample(sample);

		r.WeaponSlot = slot;
		r.WeaponId = weaponId;
		r.WeaponSkinId = weaponSkin;
	}

	private void RenderRemotes()
	{
		if (_remotes.Count == 0)
		{
			return;
		}
		float renderTime = Time.unscaledTime - RemoteDelay;
		foreach (Remote r in _remotes.Values)
		{
			if (!r.Alive || r.SampleCount == 0)
			{
				continue;
			}
			Vector3 pos;
			float yaw;
			float pitch;
			Evaluate(r, renderTime, out pos, out yaw, out pitch);
			r.Position = pos;
			r.Yaw = yaw;
			r.Pitch = pitch;
		}
	}

	/// <summary>
	/// Interpolation with a 100 ms delay and a capped extrapolation, so a remote
	/// body is smooth without ever running far ahead of the last snapshot.
	/// </summary>
	private static void Evaluate(Remote r, float renderTime, out Vector3 pos, out float yaw, out float pitch)
	{
		int count = r.SampleCount;
		if (count <= 1)
		{
			RemoteSample only = r.GetSample(0);
			pos = only.Pos;
			yaw = only.Yaw;
			pitch = only.Pitch;
			return;
		}

		RemoteSample first = r.GetSample(0);
		RemoteSample last = r.GetSample(count - 1);
		if (renderTime <= first.Time)
		{
			pos = first.Pos;
			yaw = first.Yaw;
			pitch = first.Pitch;
			return;
		}
		if (renderTime >= last.Time)
		{
			RemoteSample prev = r.GetSample(count - 2);
			float gap = Mathf.Max(last.Time - prev.Time, 0.0001f);
			float extrapolate = Mathf.Min(renderTime - last.Time, MaxExtrapolation);
			Vector3 velocity = (last.Pos - prev.Pos) / gap;
			Vector3 step = velocity * extrapolate;
			if (step.sqrMagnitude > 4f)
			{
				step = step.normalized * 2f;
			}
			pos = last.Pos + step;
			yaw = last.Yaw;
			pitch = last.Pitch;
			return;
		}

		for (int i = 1; i < count; i++)
		{
			RemoteSample b = r.GetSample(i);
			if (b.Time < renderTime)
			{
				continue;
			}
			RemoteSample a = r.GetSample(i - 1);
			float span = b.Time - a.Time;
			float t = span > 0.0001f ? Mathf.Clamp01((renderTime - a.Time) / span) : 1f;
			pos = Vector3.Lerp(a.Pos, b.Pos, t);
			yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, t);
			pitch = Mathf.Lerp(a.Pitch, b.Pitch, t);
			return;
		}
		pos = last.Pos;
		yaw = last.Yaw;
		pitch = last.Pitch;
	}

	// ------------------------------------------------------------------
	// Roster and events
	// ------------------------------------------------------------------

	/// <summary>
	/// Applies the SPlayers roster: names, teams, level, account key, three skin
	/// slots, clan, score. A remote that is gone from the roster is removed, a
	/// new one is added. No scene objects here — F5.4 renders from RemoteView.
	/// </summary>
	public void SyncPlayers(List<NetClient.PlayerInfo> players)
	{
		if (players == null)
		{
			return;
		}
		NetClient client = NetClient.Instance;
		HashSet<ushort> seen = new HashSet<ushort>();
		for (int i = 0; i < players.Count; i++)
		{
			NetClient.PlayerInfo info = players[i];
			if (client != null && info.Id == client.PlayerId)
			{
				continue;
			}
			seen.Add(info.Id);
			Remote r;
			if (!_remotes.TryGetValue(info.Id, out r))
			{
				r = new Remote();
				r.Id = info.Id;
				r.Head = info.Head;
				r.Body = info.Body;
				r.Legs = info.Legs;
				_remotes[info.Id] = r;
				_remoteIds.Add(info.Id);
				VlalLog.Info("sync remote id=" + info.Id + " name=" + info.Name + " team=" + info.Team);
				Action<ushort> added = RemoteAdded;
				if (added != null)
				{
					added(info.Id);
				}
			}
			r.Name = info.Name ?? "";
			r.Team = info.Team;
			r.Alive = info.Alive;
			r.Zombie = info.Zombie;
			r.Kills = info.Kills;
			r.Deaths = info.Deaths;
			r.Level = info.Level;
			r.AccountKey = info.AccountKey;
			r.Head = info.Head;
			r.Body = info.Body;
			r.Legs = info.Legs;
			r.Clan = info.Clan ?? "";
		}

		List<ushort> remove = null;
		foreach (ushort id in _remotes.Keys)
		{
			if (seen.Contains(id))
			{
				continue;
			}
			if (remove == null)
			{
				remove = new List<ushort>();
			}
			remove.Add(id);
		}
		if (remove == null)
		{
			return;
		}
		for (int i = 0; i < remove.Count; i++)
		{
			_remotes.Remove(remove[i]);
			_remoteIds.Remove(remove[i]);
			Debug.Log("[Net] remote " + remove[i] + " left");
			Action<ushort> removed = RemoteRemoved;
			if (removed != null)
			{
				removed(remove[i]);
			}
		}
	}

	public void OnDeath(ushort id)
	{
		Remote r;
		if (_remotes.TryGetValue(id, out r))
		{
			r.Alive = false;
			r.ClearSamples();
		}
	}

	public void OnRespawn(ushort id, byte team, bool zombie)
	{
		Remote r;
		if (_remotes.TryGetValue(id, out r))
		{
			r.Alive = true;
			r.Team = team;
			r.Zombie = zombie;
			r.WeaponSlot = 0;
			r.WeaponId = -1;
			r.ClearSamples();
		}
	}

	public void OnWeapon(ushort id, byte slot, int weaponId, int skinId)
	{
		Remote r;
		if (_remotes.TryGetValue(id, out r))
		{
			r.WeaponSlot = slot;
			r.WeaponId = weaponId;
			r.WeaponSkinId = skinId;
		}
	}

	/// <summary>Server-authoritative ammo of the local weapon.</summary>
	public void OnWeaponState(NetClient.WeaponStatePacket packet)
	{
		NetClient client = NetClient.Instance;
		if (client == null || !client.IsReady || client.LocalSession)
		{
			return;
		}
		LocalWeapon = packet;
		HasLocalWeapon = true;
	}

	private string NameFor(ushort id)
	{
		NetClient client = NetClient.Instance;
		if (client == null)
		{
			return "";
		}
		for (int i = 0; i < client.Players.Count; i++)
		{
			if (client.Players[i].Id == id)
			{
				return client.Players[i].Name ?? "";
			}
		}
		return "";
	}

	private int LevelFor(ushort id)
	{
		NetClient client = NetClient.Instance;
		if (client == null)
		{
			return 0;
		}
		for (int i = 0; i < client.Players.Count; i++)
		{
			if (client.Players[i].Id == id)
			{
				return client.Players[i].Level;
			}
		}
		return 0;
	}

	private static string Fmt(Vector3 v)
	{
		return v.x.ToString("F2") + "," + v.y.ToString("F2") + "," + v.z.ToString("F2");
	}
}
