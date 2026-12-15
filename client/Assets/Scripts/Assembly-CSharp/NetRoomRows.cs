using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Turns the v8 room rows (NetClient.Rooms, SRoomList 102) into the PUN-shaped
/// RoomInfo objects the 5.0.5 UI was written against: keys 255/252/253/254 plus
/// the game's own string keys, and roomId so a click can send CJoinRoom with
/// the exact id instead of matching names.
/// </summary>
public static class NetRoomRows
{
	public const string RoomIdKey = roomId;

	/// <summary>Rows of the given client, empty when there is no link yet.</summary>
	public static RoomInfo[] BuildFrom(NetClient client)
	{
		if (client == null || client.Rooms == null)
		{
			return new RoomInfo[0];
		}
		return Build(client.Rooms);
	}

	public static RoomInfo[] Build(NetClient.NetRoom[] rows)
	{
		if (rows == null || rows.Length == 0)
		{
			return new RoomInfo[0];
		}
		RoomInfo[] list = new RoomInfo[rows.Length];
		for (int i = 0; i < rows.Length; i++)
		{
			NetClient.NetRoom row = rows[i];
			RoomInfo info = new RoomInfo(Name(row), Properties(row));
			list[i] = info;
		}
		return list;
	}

	/// <summary>Display name of a row; the id keeps nameless rooms apart.</summary>
	public static string Name(NetClient.NetRoom row)
	{
		return string.IsNullOrEmpty(row.Name) ? room- + row.Id : row.Name;
	}

	/// <summary>
	/// PUN property shape: 255 max players, 252 player count, 253/254 open and
	/// visible (v8 has no such flags, a listed room accepts joins), the game's
	/// own keys and the numeric id.
	/// </summary>
	public static Hashtable Properties(NetClient.NetRoom row)
	{
		Hashtable props = new Hashtable(10);
		props[(byte)255] = row.Max;
		props[(byte)252] = row.Players;
		props[(byte)253] = true;
		props[(byte)254] = true;
		props[PhotonCustomValue.sceneNameKey] = row.Map ?? string.Empty;
		props[PhotonCustomValue.gameModeKey] = row.Mode;
		props[PhotonCustomValue.onlyWeaponKey] = (byte)Mathf.Clamp((int)row.OnlyWeaponId, 0, 255);
		// The server never sends the password, so a protected room carries a
		// marker: HasPassword() is true, the text is not the real password.
		props[PhotonCustomValue.passwordKey] = row.HasPassword ? *** : string.Empty;
		props[RoomIdKey] = row.Id;
		return props;
	}
}
