/// <summary>
/// Wire contract of protocol v8, client side. Every number here must match
/// server/Protocol.cs exactly: the server parses the client bodies strictly by
/// size and drops anything that does not fit, and it answers a wrong version
/// with SVersionMismatch (118) instead of a generic join refusal.
///
/// v8 is the 5.0.5 line. It differs from v7 in both directions:
///   * CReady (old 11) and CPos (old 14) are gone, the client messages after
///     them moved down, so CProfile/CSetName/CDiag/CWeaponQuery are 11..14;
///   * SPlayers carries an explicit u8 trailerVersion followed by a fixed
///     stride (no more guessing by packet length);
///   * SJoinOk/SSnapshot/SProfile carry three character-skin slots and a clan;
///   * SJoinOk and the room list carry the Only weapon id, CRoomList carries a
///     mode filter, SJoinDeny carries a reason code, SMatchResult carries the
///     mode, and SVersionMismatch (118) is a message of its own.
/// </summary>
public static class NetProtocol
{
	public const int Version = 8;
	public const int Port = 14883;
	public const string ExternalHost = "212.164.115.37";
	public const string ConnectionKey = "vlalstrike";
	public const string DiscoveryRequest = "VLSQ1";
	public const string DiscoveryReply = "VLSR1";

	/// <summary>PlayerPrefs key of the 64-hex account token.</summary>
	public const string TokenPrefsKey = "vlal.token";
	/// <summary>PlayerPrefs key of a manually entered server address ("host" or "host:port").</summary>
	public const string ServerPrefsKey = "vlal.server";
	/// <summary>PlayerPrefs key that switches CDiag/diagnostic file logging on.</summary>
	public const string DiagPrefsKey = "vlal.diag";

	// client -> server: flat 1..14, no holes (CReady and CPos were deleted).
	public const byte CHello = 1;
	public const byte CRoomList = 2;
	public const byte CCreateRoom = 3;
	public const byte CJoinRoom = 4;
	public const byte CLeaveRoom = 5;
	public const byte CInput = 6;
	public const byte CSelectWeapon = 7;
	public const byte CTeam = 8;
	public const byte CChat = 9;
	public const byte CPing = 10;
	public const byte CProfile = 11;
	public const byte CSetName = 12;
	public const byte CDiag = 13;
	public const byte CWeaponQuery = 14;
	// 15..18 belong to the economy/social layer (v9, F7): CShopBuy, CCaseOpen,
	// CDailyClaim, CLeaderboard. Not defined in v8 on purpose.

	// server -> client: flat 101..118.
	public const byte SHello = 101;
	public const byte SRoomList = 102;
	public const byte SJoinOk = 103;
	public const byte SJoinDeny = 104;
	public const byte SSnapshot = 105;
	public const byte SEvent = 106;
	public const byte SPong = 107;
	public const byte SProfile = 108;
	public const byte SServerInfo = 109;
	public const byte SLeft = 110;
	public const byte SNameOk = 111;
	public const byte SNameDeny = 112;
	public const byte SCorrect = 113;
	public const byte SPlayers = 114;
	public const byte SMapChange = 115;
	public const byte SMatchResult = 116;
	public const byte SWeaponState = 117;
	public const byte SVersionMismatch = 118;
	// 119..122 belong to v9 (F7): SShopResult, SCaseResult, SDailyState,
	// SLeaderboard.

	// SJoinDeny reason codes. 0 only has text, everything the client can act on
	// has a stable number.
	public const byte DenyOther = 0;
	public const byte DenyVersionMismatch = 1;
	public const byte DenyRoomFull = 2;
	public const byte DenyPassword = 3;
	public const byte DenyNameRequired = 4;
	public const byte DenyBanned = 5;

	// SEvent kinds, flat 1..20.
	public const byte EShot = 1;
	public const byte EDeath = 2;
	public const byte ERespawn = 3;
	public const byte EChat = 4;
	public const byte ERound = 5;
	public const byte EDamage = 6;
	public const byte EWeapon = 7;
	// Mode events (F6 on the server side). Score and round belong to the
	// server, these are the only way a 5.0.5 mode event reaches the client.
	public const byte EBombState = 8;
	public const byte EGoal = 9;
	public const byte EJuggernaut = 10;
	public const byte EGunGameLevel = 11;
	public const byte EMinigame = 12;
	public const byte EDeathRunTrap = 13;
	public const byte EHunterState = 14;
	public const byte EScoreUpdate = 15;
	// Admin relays (В-13): the server checks the rights and re-sends the body.
	public const byte ESpray = 16;
	public const byte EMusic = 17;
	public const byte EVoteStart = 18;
	public const byte EVoice = 19;
	public const byte EVideo = 20;

	/// <summary>
	/// CInput body after the type byte: u32 seq, u8 dtTicks (1/60 s, 1..4),
	/// f32 moveX, f32 moveZ, f32 yaw, f32 pitch, u8 buttons. 22 bytes, same as
	/// v7; the server drops anything else whole.
	/// </summary>
	public const int InputBodySize = 22;

	/// <summary>Old v6 CInput body (no dt), kept only to recognise a stale packet.</summary>
	public const int LegacyInputBodySize = 21;

	// CInput.buttons. Jump 1, Crouch 2, Fire 4, Reload 8.
	// 5.0.5 has no crouch: BtnCrouch stays as a documented reserved bit and the
	// client never sets it.
	public const byte BtnJump = 1;
	public const byte BtnCrouch = 2;
	public const byte BtnFire = 4;
	public const byte BtnReload = 8;

	/// <summary>CSelectWeapon carries at most four (slot, sticker) pairs.</summary>
	public const int MaxStickers = 4;

	/// <summary>CRoomList mode filter: 255 means every mode.</summary>
	public const byte RoomListAllModes = 255;

	/// <summary>SPlayers trailer version. v1 = fixed stride, see NetClient.</summary>
	public const byte PlayersTrailerVersion = 1;

	/// <summary>Highest character-skin slot the server accepts (0..8).</summary>
	public const int MaxPlayerSkin = 8;

	public const int NameMin = 3;
	public const int NameMax = 12;

	public static bool IsAllowedNameChar(char c)
	{
		if (c >= 'a' && c <= 'z') return true;
		if (c >= 'A' && c <= 'Z') return true;
		if (c >= 'а' && c <= 'я') return true;
		if (c >= 'А' && c <= 'Я') return true;
		if (c == 'ё' || c == 'Ё') return true;
		if (c >= '0' && c <= '9') return true;
		return c == '-' || c == '_' || c == '#' || c == '@' || c == '$' || c == '&' || c == '!' || c == '?';
	}

	public static string FilterName(string text)
	{
		if (string.IsNullOrEmpty(text)) return string.Empty;
		System.Text.StringBuilder sb = new System.Text.StringBuilder(text.Length);
		for (int i = 0; i < text.Length; i++)
		{
			if (IsAllowedNameChar(text[i])) sb.Append(text[i]);
		}
		return sb.ToString();
	}

	/// <summary>
	/// Same rules as NameRules.Validate on the server (3..12, the allowed set
	/// above). Returns null when the name is fine, otherwise the reason shown
	/// to the player. The server re-checks: this is only to fail fast.
	/// </summary>
	public static string ValidateName(string name)
	{
		if (string.IsNullOrEmpty(name)) return "Введите ник";
		string trimmed = name.Trim();
		if (trimmed.Length < NameMin) return "Ник короче " + NameMin + " символов";
		if (trimmed.Length > NameMax) return "Ник длиннее " + NameMax + " символов";
		for (int i = 0; i < trimmed.Length; i++)
		{
			if (!IsAllowedNameChar(trimmed[i])) return "Недопустимый символ";
		}
		return null;
	}

	/// <summary>Token format the server accepts: exactly 64 hex characters.</summary>
	public static bool IsToken(string token)
	{
		if (string.IsNullOrEmpty(token) || token.Length != 64) return false;
		for (int i = 0; i < token.Length; i++)
		{
			char c = token[i];
			bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
			if (!hex) return false;
		}
		return true;
	}
}
