namespace VlalStrike.Server;

public static class Protocol
{
    // v8 is the 5.0.5 line. The number moves because the wire is not
    // compatible in either direction: SPlayers gained an explicit trailer
    // version and a fixed stride, SJoinOk/SSnapshot/SProfile carry three
    // character-skin slots and a clan, rooms carry the Only weapon and the
    // room list takes a mode filter, and CReady/CPos are gone. It is 8 and
    // not 7 because a 3.7.0 client must get a clear refusal: its discovery
    // reply check compares the version, so it says "server not found"
    // instead of connecting and then failing a handshake with a misleading
    // "room not found". A client that does connect anyway is answered with
    // SVersionMismatch, never with SJoinDeny("room not found").
    public const int Version = 8;

    // client -> server. Flat 1..14 with no holes: CReady (old 11) and CPos
    // (old 14) were deleted in v8, so the messages after them moved down.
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
    // 15..18 are reserved for the economy/social layer (F7, protocol v9 per
    // decision В-01): CShopBuy, CCaseOpen, CDailyClaim, CLeaderboard. They
    // are intentionally not defined in v8, so nothing can occupy the numbers
    // with a half-finished body.

    // server -> client. Flat 101..118, the new message goes on the end.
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
    // 119..122 are reserved for F7 / protocol v9: SShopResult, SCaseResult,
    // SDailyState, SLeaderboard. Same rule: no half-filled bodies in v8.

    // SJoinDeny reason codes. 0 is a generic refusal that only has text
    // (unknown room, bad token, unknown mode); everything the client can act
    // on has a stable number.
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
    // Mode events (F6). The server owns the score and the round, so these
    // are the only way a 5.0.5 mode event reaches the client.
    public const byte EBombState = 8;
    public const byte EGoal = 9;
    public const byte EJuggernaut = 10;
    public const byte EGunGameLevel = 11;
    public const byte EMinigame = 12;
    public const byte EDeathRunTrap = 13;
    public const byte EHunterState = 14;
    public const byte EScoreUpdate = 15;
    // Admin relaying (В-13): the server checks the rights and re-sends the
    // payload; there is no audio/video decoding on the server.
    public const byte ESpray = 16;
    public const byte EMusic = 17;
    public const byte EVoteStart = 18;
    public const byte EVoice = 19;
    public const byte EVideo = 20;

    // v8 CInput body, counted after the type byte (22 bytes, unchanged since
    // v7): u32 seq, u8 dtTicks (1/60 s, clamped 1..4), f32 moveX, f32 moveZ,
    // f32 yaw, f32 pitch, u8 buttons. The server still parses it strictly by
    // size, so a stale 21-byte body is dropped whole.
    public const int InputBodySize = 22;

    // Old v6 CInput body: seq + 4 floats + buttons, no dt (21 bytes).
    // Only used to recognise and drop the packet with a counter.
    public const int LegacyInputBodySize = 21;

    // CInput.buttons. Bits come from the 3.7.0 input layer and are unchanged
    // in 5.0.5: Jump 1, Crouch 2 (reserved: 5.0.5 has no crouch, the bit is
    // never set and the server ignores it), Fire 4, Reload 8.
    public const byte BtnJump = 1;
    public const byte BtnCrouch = 2;
    public const byte BtnFire = 4;
    public const byte BtnReload = 8;

    // CSelectWeapon stickers: 5.0.5 shows exactly four sticker slots (slot
    // 1..4, the client's popup lists "1 2 3 4"), each holding a sticker id
    // from the 45-entry catalogue. A body outside these limits is refused
    // whole, the held weapon stays as it was.
    public const int MaxStickers = 4;

    // Room list filter: 255 means "every mode".
    public const byte RoomListAllModes = 255;

    public const string ConnectionKey = "vlalstrike";
    public const string DiscoveryRequest = "VLSQ1";
    public const string DiscoveryReply = "VLSR1";
}
