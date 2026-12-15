using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using UnityEngine;

/// <summary>
/// Event bridge between the game's PUN-shaped event channel and SEvent (106).
///
/// Outgoing: PhotonEvent builds Hashtable {1: tag, 2: id, 3: timestamp,
/// 4: object[] parameters} and calls PhotonNetwork.RaiseEvent(20, ...). v8 has
/// no free client event: every tag becomes either a real client message or a
/// logged refusal. Receivers (RaiseEventOptions.TargetActors / ReceiverGroup)
/// are honoured or refused, never silently broadcast.
///
/// Incoming: NetClient raises typed events and ModeEvent(kind, body). The
/// SEvent kinds of v8 are 1..20; the table below is the single place that says
/// what each kind is and where it goes. Player kinds (1..7) stay with NetPlayers
/// and the round systems; mode/admin kinds are handed to PhotonNetwork.OnEventCall
/// with the tag the game listens on.
///
/// Nothing here guesses a body layout: kinds whose body format is defined by F6
/// (mode/score/admin relays) are logged once and not invoked with made-up
/// parameters, so a handler never receives a wrong shape.
/// </summary>
public static class PhotonEvents
{
	/// <summary>Event code the game's PhotonEvent channel sends on (PhotonEvent.code).</summary>
	public const byte TagChannel = 20;

	/// <summary>One route of the SEvent kind table.</summary>
	public struct KindRoute
	{
		public byte Kind;
		public string Name;
		public PhotonEventTag Tag;
		public string Route;

		public KindRoute(byte kind, string name, PhotonEventTag tag, string route)
		{
			Kind = kind;
			Name = name;
			Tag = tag;
			Route = route;
		}
	}

	/// <summary>
	/// SEvent kinds 1..20 of protocol v8. Tag is PhotonEventTag.None when the
	/// kind is player state (NetPlayers / round systems) instead of an event.
	/// </summary>
	public static readonly KindRoute[] Kinds = new KindRoute[20]
	{
		new KindRoute(NetProtocol.EShot, "EShot", PhotonEventTag.None, "NetPlayers.ShotReceived -> hit FX (F5.4)"),
		new KindRoute(NetProtocol.EDeath, "EDeath", PhotonEventTag.None, "NetPlayers.DeathReceived -> death (F5.4)"),
		new KindRoute(NetProtocol.ERespawn, "ERespawn", PhotonEventTag.None, "NetPlayers.RespawnReceived -> respawn (F5.4)"),
		new KindRoute(NetProtocol.EChat, "EChat", PhotonEventTag.ChatNewLine, "OnEventCall(ChatNewLine: text, local=false)"),
		new KindRoute(NetProtocol.ERound, "ERound", PhotonEventTag.None, "NetPlayers.RoundChanged -> round HUD (F5.4)"),
		new KindRoute(NetProtocol.EDamage, "EDamage", PhotonEventTag.None, "NetPlayers.DamageReceived -> damage numbers (F5.4)"),
		new KindRoute(NetProtocol.EWeapon, "EWeapon", PhotonEventTag.None, "NetPlayers.WeaponChanged -> held weapon (F5.4)"),
		new KindRoute(NetProtocol.EBombState, "EBombState", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EGoal, "EGoal", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EJuggernaut, "EJuggernaut", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EGunGameLevel, "EGunGameLevel", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EMinigame, "EMinigame", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EDeathRunTrap, "EDeathRunTrap", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EHunterState, "EHunterState", PhotonEventTag.None, "mode relay, body F6"),
		new KindRoute(NetProtocol.EScoreUpdate, "EScoreUpdate", PhotonEventTag.UpdateScore, "score of the round is SEvent, max score is not in v8"),
		new KindRoute(NetProtocol.ESpray, "ESpray", PhotonEventTag.CreateSpray, "admin relay, body F6 -> CreateSpray(dir, pos, url, size)"),
		new KindRoute(NetProtocol.EMusic, "EMusic", PhotonEventTag.StreamMusic, "admin relay, body F6 -> StreamMusic(action, ...)"),
		new KindRoute(NetProtocol.EVoteStart, "EVoteStart", PhotonEventTag.StartKickVote, "admin relay, body F6 -> StartKickVote"),
		new KindRoute(NetProtocol.EVoice, "EVoice", PhotonEventTag.PushToTalk, "admin relay, body F6 -> PushToTalk"),
		new KindRoute(NetProtocol.EVideo, "EVideo", PhotonEventTag.CreateVideo, "admin relay, body F6 -> CreateVideo(action, ...)")
	};

	/// <summary>
	/// Outgoing tags of the game's PhotonEvent channel: what a tag becomes on
	/// the v8 wire. Empty Route means "refused, see the reason".
	/// </summary>
	public static readonly KindRoute[] Tags = new KindRoute[18]
	{
		new KindRoute(0, "None", PhotonEventTag.None, "no tag, refused"),
		new KindRoute(1, "CreateSpray", PhotonEventTag.CreateSpray, "v8 sprays are an admin relay (ESpray), the client cannot send one"),
		new KindRoute(2, "StreamMusic", PhotonEventTag.StreamMusic, "v8 music is an admin relay (EMusic), the client cannot send one"),
		new KindRoute(3, "StatusNewLine", PhotonEventTag.StatusNewLine, "local UI text, no wire message in v8"),
		new KindRoute(4, "ChatNewLine", PhotonEventTag.ChatNewLine, "CChat (room wide)"),
		new KindRoute(5, "ShowMainStatus", PhotonEventTag.ShowMainStatus, "local UI text, no wire message in v8"),
		new KindRoute(6, "ClickButton", PhotonEventTag.ClickButton, "local UI relay, no wire message in v8"),
		new KindRoute(7, "StartKickVote", PhotonEventTag.StartKickVote, "v8 votes are started by the server (EVoteStart)"),
		new KindRoute(8, "KickPlayer", PhotonEventTag.KickPlayer, "kicking is a server admin action, no client op in v8"),
		new KindRoute(9, "PushToTalk", PhotonEventTag.PushToTalk, "v8 voice is an admin relay (EVoice), the client cannot send one"),
		new KindRoute(10, "GetPlayerInfo", PhotonEventTag.GetPlayerInfo, "profile comes from SProfile / CProfile"),
		new KindRoute(11, "SetPlayerInfo", PhotonEventTag.SetPlayerInfo, "player props do not exist in v8, name = CSetName, team = CTeam"),
		new KindRoute(12, "UpdateScore", PhotonEventTag.UpdateScore, "score is decided by the server (EScoreUpdate)"),
		new KindRoute(13, "LoadNextLevel", PhotonEventTag.LoadNextLevel, "map changes come from the server (SMapChange)"),
		new KindRoute(14, "Test", PhotonEventTag.Test, "developer console command, no wire message in v8"),
		new KindRoute(15, "SendTime", PhotonEventTag.SendTime, "server clock is not exposed by v8"),
		new KindRoute(16, "CreateVideo", PhotonEventTag.CreateVideo, "v8 video is an admin relay (EVideo), the client cannot send one"),
		new KindRoute(17, "CreateWeapon", PhotonEventTag.CreateWeapon, "weapons go through CSelectWeapon, not an event")
	};

	private static readonly HashSet<string> Warned = new HashSet<string>();
	private static bool hooked;

	/// <summary>Name of an SEvent kind, for logs.</summary>
	public static string KindName(byte kind)
	{
		for (int i = 0; i < Kinds.Length; i++)
		{
			if (Kinds[i].Kind == kind)
			{
				return Kinds[i].Name;
			}
		}
		return "kind-" + kind;
	}

	/// <summary>Name of a PhotonEventTag, for logs.</summary>
	public static string TagName(byte tag)
	{
		for (int i = 0; i < Tags.Length; i++)
		{
			if (Tags[i].Kind == tag)
			{
				return Tags[i].Name;
			}
		}
		return "tag-" + tag;
	}

	private static void WarnOnce(string key, string message)
	{
		if (!Warned.Add(key))
		{
			return;
		}
		VlalLog.Info("[PhotonEvents] " + message);
		UnityEngine.Debug.LogWarning("[PhotonEvents] " + message);
	}

	/// <summary>
	/// Subscribes to NetClient once. Called from the PhotonNetwork.Net getter,
	/// so the bridge is live before the first scene touches PhotonNetwork.
	/// </summary>
	public static void Hook(NetClient net)
	{
		if (hooked || net == null)
		{
			return;
		}
		hooked = true;
		net.ChatReceived += OnChat;
		net.ModeEvent += OnModeEvent;
		net.ServerInfoUpdated += OnServerInfo;
		PhotonViewFeedDriver.Ensure();
		VlalLog.Info("[PhotonEvents] hooked: SEvent kinds 1..7 stay with NetPlayers, 8..20 go to OnEventCall");
	}

	/// <summary>SServerInfo is the only server clock in v8: anchor it once per handshake.</summary>
	private static void OnServerInfo(NetClient.ServerInfo info)
	{
		PhotonNetwork.NoteServerClock(info.Now);
	}

	// ---------------------------------------------------------------- incoming

	private static void OnChat(NetClient.ChatPacket packet)
	{
		Hashtable table = NewTable(PhotonEventTag.ChatNewLine);
		table[(byte)4] = new object[2] { packet.Text, false };
		Deliver(table, (int)packet.Id);
	}

	private static void OnModeEvent(byte kind, byte[] body)
	{
		KindRoute route = default(KindRoute);
		bool found = false;
		for (int i = 0; i < Kinds.Length; i++)
		{
			if (Kinds[i].Kind == kind)
			{
				route = Kinds[i];
				found = true;
				break;
			}
		}
		if (!found)
		{
			WarnOnce("kind:" + kind, "unknown SEvent kind " + kind + " (" + (body == null ? 0 : body.Length) + " bytes), dropped");
			return;
		}
		if (route.Tag == PhotonEventTag.None)
		{
			// Player state kinds belong to NetPlayers / the round systems; they
			// are not events of the PUN channel and must not be forwarded there.
			WarnOnce("kind:" + kind, route.Name + " is player state, handled by NetPlayers, not routed to OnEventCall");
			return;
		}
		WarnOnce("kind-body:" + kind, route.Name + " body format belongs to F6, the tag " + route.Tag + " is not invoked with invented parameters (" + (body == null ? 0 : body.Length) + " bytes)");
	}

	/// <summary>
	/// Hands a PUN-shaped table to PhotonNetwork.OnEventCall. The game's
	/// PhotonEvent decodes keys 1..4, so the shape must match exactly.
	/// </summary>
	private static void Deliver(Hashtable table, int senderId)
	{
		PhotonNetwork.EventCallback callback = PhotonNetwork.OnEventCall;
		if (callback == null)
		{
			WarnOnce("nohandler", "OnEventCall is null, event " + TagName((byte)table[(byte)1]) + " has no listener");
			return;
		}
		try
		{
			callback(TagChannel, table, senderId);
		}
		catch (Exception exception)
		{
			string line = "[PhotonEvents] handler of " + TagName((byte)table[(byte)1]) + " threw: " + exception.Message;
			VlalLog.Info(line);
			UnityEngine.Debug.LogError(line);
		}
	}

	private static Hashtable NewTable(PhotonEventTag tag)
	{
		Hashtable table = new Hashtable(4);
		table[(byte)1] = (byte)tag;
		table[(byte)2] = 0;
		table[(byte)3] = PhotonNetwork.ServerTimestamp;
		return table;
	}

	// ---------------------------------------------------------------- outgoing

	/// <summary>
	/// PhotonNetwork.RaiseEvent -> here. Returns true only when a v8 message was
	/// actually sent; everything else is refused with one log line per tag.
	/// </summary>
	public static bool Raise(byte eventCode, object eventContent, bool sendReliable, RaiseEventOptions options)
	{
		NetClient net = NetClient.Instance;
		Hashtable table = eventContent as Hashtable;
		if (net == null || !net.IsReady)
		{
			WarnOnce("raise:offline", "RaiseEvent(" + eventCode + ") while not ready, nothing sent");
			return false;
		}
		if (table == null)
		{
			WarnOnce("raise:content", "RaiseEvent(" + eventCode + ") without the PhotonEvent table, refused");
			return false;
		}
		if (eventCode != TagChannel)
		{
			WarnOnce("raise:code:" + eventCode, "raw event id " + eventCode + " has no v8 message (only SEvent kinds, server -> client)");
			return false;
		}
		byte tag = 0;
		if (table.ContainsKey((byte)1) && table[(byte)1] is byte)
		{
			tag = (byte)table[(byte)1];
		}
		if (tag == 0)
		{
			WarnOnce("raise:tag0", "RaiseEvent without a tag, refused");
			return false;
		}
		if (tag == (byte)PhotonEventTag.ChatNewLine)
		{
			return SendChat(table, options);
		}
		KindRoute route = default(KindRoute);
		for (int i = 0; i < Tags.Length; i++)
		{
			if (Tags[i].Kind == tag)
			{
				route = Tags[i];
				break;
			}
		}
		string name = string.IsNullOrEmpty(route.Name) ? ("tag-" + tag) : route.Name;
		string reason = string.IsNullOrEmpty(route.Route) ? "no route in protocol v8" : route.Route;
		WarnOnce("raise:" + tag, name + " refused: " + reason);
		return false;
	}

	/// <summary>
	/// Chat is the only tag with a real v8 message (CChat, room wide). A
	/// targeted chat is refused instead of being turned into a broadcast.
	/// </summary>
	private static bool SendChat(Hashtable table, RaiseEventOptions options)
	{
		NetClient net = NetClient.Instance;
		if (options != null && options.TargetActors != null && options.TargetActors.Length > 0)
		{
			WarnOnce("chat:target", "CChat is room wide, a targeted ChatNewLine is refused instead of being broadcast");
			return false;
		}
		if (options != null && options.Receivers == ReceiverGroup.MasterClient)
		{
			WarnOnce("chat:master", "v8 has no master client, a ChatNewLine to MasterClient is refused");
			return false;
		}
		string text = Parameter(table, 0) as string;
		if (string.IsNullOrEmpty(text))
		{
			WarnOnce("chat:empty", "ChatNewLine without text, not sent");
			return false;
		}
		net.SendChat(text);
		return true;
	}

	/// <summary>parameters array of the PhotonEvent table (key 4).</summary>
	private static object Parameter(Hashtable table, int index)
	{
		if (!table.ContainsKey((byte)4))
		{
			return null;
		}
		object[] parameters = table[(byte)4] as object[];
		if (parameters == null || index >= parameters.Length)
		{
			return null;
		}
		return parameters[index];
	}
}
