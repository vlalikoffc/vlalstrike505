using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

/// <summary>
/// F5.2: RPC dispatcher for the 38 distinct [PunRPC] method names the modes use.
///
/// PUN carried an RPC as a free-form byte event with a string method name and
/// a serialized argument list. Protocol v8 has no such message: the client
/// sends typed packets (CInput, CSelectWeapon, CTeam, CSetName...) and the
/// server relays game events as SEvent with a kind. So this table records,
/// for every RPC name, which v8 route replaces it:
///
///   * ServerOwned - the server decides and relays it (SEvent kind, SMapChange,
///     SPlayers). A client send is refused with a log naming the route: faking
///     it locally would desync the room.
///   * ClientPacket - the client really does send this state today, as a
///     typed C* packet; the few with an exact NetClient method are forwarded.
///
/// An unknown name is never guessed: it is logged as an error and refused.
/// Nothing here invents a payload - a route decides relevance, NetClient
/// decides the bytes.
/// </summary>
public static class PhotonRpc
{
	public struct Route
	{
		public byte Message;
		public byte Kind;
		public bool ServerOwned;
		public string Note;

		public Route(byte message, byte kind, bool serverOwned, string note)
		{
			Message = message;
			Kind = kind;
			ServerOwned = serverOwned;
			Note = note;
		}

		public bool IsEmpty
		{
			get
			{
				return Message == 0;
			}
		}
	}

	/// <summary>Name to v8 route. One entry per [PunRPC] name in the modes.</summary>
	private static readonly Dictionary<string, Route> Table = BuildTable();

	private static readonly HashSet<string> RefusedOnce = new HashSet<string>();

	private static readonly Dictionary<string, MethodInfo> MethodCache = new Dictionary<string, MethodInfo>();

	public static int Count
	{
		get
		{
			return Table.Count;
		}
	}

	private static Dictionary<string, Route> BuildTable()
	{
		Dictionary<string, Route> t = new Dictionary<string, Route>(64);
		string input = "state rides in CInput snapshots";
		string server = "the server owns it";

		// --- player state the client really sends -------------------------
		t["PhotonSetPosition"] = new Route(NetProtocol.CInput, 0, false, input);
		t["PhotonSetRotation"] = new Route(NetProtocol.CInput, 0, false, input);
		t["PhotonFire"] = new Route(NetProtocol.CInput, 0, false, "fire is the CInput button bit 4");
		t["PhotonFireWeapon"] = new Route(NetProtocol.CInput, 0, false, "fire is the CInput button bit 4");
		t["PhotonReloadWeapon"] = new Route(NetProtocol.CInput, 0, false, "reload is the CInput button bit 8");
		t["PhotonSetTeam"] = new Route(NetProtocol.CTeam, 0, false, "team selection is CTeam");
		t["PhotonSetWeapon"] = new Route(NetProtocol.CSelectWeapon, 0, false, "weapon choice is CSelectWeapon");
		t["PhotonForce"] = new Route(0, 0, false, "no v8 equivalent, a physics push stays local");
		t["PhotonConnected"] = new Route(NetProtocol.SPlayers, 0, true, "the roster arrives as SPlayers");
		t["PhotonNextLevel"] = new Route(NetProtocol.SMapChange, 0, true, "map changes arrive as SMapChange");
		t["UpdateTimer"] = new Route(NetProtocol.SEvent, NetProtocol.ERound, true, server);
		t["StartTimer"] = new Route(NetProtocol.SEvent, NetProtocol.ERound, true, server);
		t["PhotonSendTime"] = new Route(NetProtocol.SEvent, NetProtocol.ERound, true, server);
		t["PhotonStartRound"] = new Route(NetProtocol.SEvent, NetProtocol.ERound, true, server);
		t["OnFinishRound"] = new Route(NetProtocol.SEvent, NetProtocol.ERound, true, server);
		t["PhotonDead"] = new Route(NetProtocol.SEvent, NetProtocol.EDeath, true, server);
		t["OnKilledPlayer"] = new Route(NetProtocol.SEvent, NetProtocol.EDeath, true, server);
		t["OnSendKillerInfo"] = new Route(NetProtocol.SEvent, NetProtocol.EDeath, true, server);
		t["HitPlayer"] = new Route(NetProtocol.SEvent, NetProtocol.EDamage, true, server);
		t["PhotonDamage"] = new Route(NetProtocol.SEvent, NetProtocol.EDamage, true, server);
		t["PhotonAddDamage"] = new Route(NetProtocol.SEvent, NetProtocol.EDamage, true, server);
		t["PhotonSpawnPlayer"] = new Route(NetProtocol.SEvent, NetProtocol.ERespawn, true, server);
		t["OnCreatePlayer"] = new Route(NetProtocol.SEvent, NetProtocol.ERespawn, true, server);
		t["PhotonActivePlayer"] = new Route(NetProtocol.SEvent, NetProtocol.ERespawn, true, server);
		t["PhotonDeactivePlayer"] = new Route(NetProtocol.SEvent, NetProtocol.ERespawn, true, server);
		t["PhotonOnScore"] = new Route(NetProtocol.SEvent, NetProtocol.EScoreUpdate, true, server);
		t["OnWinPlayer"] = new Route(NetProtocol.SEvent, NetProtocol.EScoreUpdate, true, server);
		t["PhotonUpdateFireStatValue"] = new Route(NetProtocol.SEvent, NetProtocol.EScoreUpdate, true, server);
		t["GoalPlayer"] = new Route(NetProtocol.SEvent, NetProtocol.EGoal, true, server);
		t["AutoGoal"] = new Route(NetProtocol.SEvent, NetProtocol.EGoal, true, server);
		t["SetNextJuggernaut"] = new Route(NetProtocol.SEvent, NetProtocol.EJuggernaut, true, server);
		t["CheckPlayers"] = new Route(NetProtocol.SEvent, NetProtocol.EMinigame, true, server);
		t["PhotonHideBlock"] = new Route(NetProtocol.SEvent, NetProtocol.EBombState, true, server);
		t["PhotonHideBoxes"] = new Route(NetProtocol.SEvent, NetProtocol.EBombState, true, server);
		t["DeactiveBlock"] = new Route(NetProtocol.SEvent, NetProtocol.EBombState, true, server);
		t["DeactiveBlocks"] = new Route(NetProtocol.SEvent, NetProtocol.EBombState, true, server);
		t["EventPickupBox"] = new Route(NetProtocol.SEvent, NetProtocol.EBombState, true, server);
		t["MasterPickupBox"] = new Route(NetProtocol.SEvent, NetProtocol.EBombState, true, server);
		return t;
	}

	public static bool TryResolve(string methodName, out Route route)
	{
		return Table.TryGetValue(methodName, out route);
	}

	/// <summary>
	/// A mode asks to send an RPC. v8 has no free-form RPC, so the request is
	/// either forwarded as the typed packet the protocol defines for that
	/// state, or refused with a log naming the route that owns it now.
	/// </summary>
	public static bool Send(string methodName, object[] parameters)
	{
		Route route;
		if (!Table.TryGetValue(methodName, out route))
		{
			Debug.LogError("[PhotonRpc] unknown RPC  + methodName + , refused: protocol v8 has no such route");
			VlalLog.Info("[PhotonRpc] unknown RPC " + methodName + " refused");
			return false;
		}
		NetClient net = NetClient.Instance;
		if (route.IsEmpty || route.ServerOwned || net == null)
		{
			LogRefused(methodName, route);
			return false;
		}
		// The exact forwards: same fields, same meaning.
		if (route.Message == NetProtocol.CSetName && parameters != null && parameters.Length >= 1 && parameters[0] is string)
		{
			net.SetName((string)parameters[0]);
			return true;
		}
		if (route.Message == NetProtocol.CTeam && parameters != null && parameters.Length >= 1 && parameters[0] is byte)
		{
			net.SendTeam((byte)parameters[0]);
			return true;
		}
		LogRefused(methodName, route);
		return false;
	}

	private static void LogRefused(string methodName, Route route)
	{
		if (!RefusedOnce.Add(methodName))
		{
			return;
		}
		string routeText = route.IsEmpty ? "no v8 equivalent" : ("message " + route.Message + (route.Kind == 0 ? string.Empty : "/kind " + route.Kind));
		Debug.LogWarning("[PhotonRpc] RPC  + methodName +  is not sent by a client in v8 (" + routeText + ", " + route.Note + ")");
		VlalLog.Info("[PhotonRpc] refused " + methodName + ": " + routeText);
	}

	/// <summary>Every RPC name the 5.0.5 modes declare, for the audit and the tests.</summary>
	public static string[] Names()
	{
		string[] names = new string[Table.Count];
		Table.Keys.CopyTo(names, 0);
		Array.Sort(names);
		return names;
	}

	/// <summary>RPC names that a server event of this message/kind feeds, sorted.</summary>
	public static string[] NamesFor(byte message, byte kind)
	{
		List<string> names = new List<string>();
		foreach (KeyValuePair<string, Route> pair in Table)
		{
			if (pair.Value.Message == message && pair.Value.Kind == kind)
			{
				names.Add(pair.Key);
			}
		}
		names.Sort();
		return names.ToArray();
	}

	/// <summary>
	/// Receive side: a server event of this message/kind is handed to every
	/// [PunRPC] method on the target whose name matches, with arity checked
	/// against the content. Returns how many ran; 0 means the event has no
	/// handler on that object, which the caller may log with its own context.
	/// </summary>
	public static int Dispatch(object target, byte message, byte kind, object[] content)
	{
		if (target == null)
		{
			return 0;
		}
		string[] names = NamesFor(message, kind);
		if (names.Length == 0)
		{
			Debug.LogWarning("[PhotonRpc] no RPC mapped to message " + message + "/kind " + kind);
			return 0;
		}
		int count = content == null ? 0 : content.Length;
		int ran = 0;
		for (int i = 0; i < names.Length; i++)
		{
			MethodInfo method = Find(target.GetType(), names[i], count);
			if (method == null)
			{
				continue;
			}
			try
			{
				method.Invoke(target, content);
				ran++;
			}
			catch (Exception e)
			{
				Debug.LogError("[PhotonRpc] " + names[i] + " threw: " + e.Message);
				VlalLog.Info("[PhotonRpc] " + names[i] + " threw: " + e);
			}
		}
		return ran;
	}

	private static MethodInfo Find(Type type, string name, int arity)
	{
		string key = type.FullName + "|" + name + "|" + arity;
		MethodInfo cached;
		if (MethodCache.TryGetValue(key, out cached))
		{
			return cached;
		}
		MethodInfo found = null;
		Type walk = type;
		while (walk != null && walk != typeof(object))
		{
			MethodInfo[] methods = walk.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			for (int i = 0; i < methods.Length; i++)
			{
				if (methods[i].Name == name && methods[i].GetParameters().Length == arity)
				{
					found = methods[i];
					break;
				}
			}
			if (found != null)
			{
				break;
			}
			walk = walk.BaseType;
		}
		MethodCache[key] = found;
		return found;
	}
}
