using LiteNetLib.Utils;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// SPlayers is the packet the scoreboard and the remote spawns are built from.
/// v8 keeps the six-field rows byte-identical and replaces the size-guessed
/// v7 tail with an explicit <c>u8 trailerVersion</c> and a fixed stride.
/// </summary>
internal static class PlayersTrailerTests
{
    public static void Register()
    {
        Program.AddTest(("players: rows stay the same, trailer v1 carries level, key, three skins and clan",
            RowsUnchangedTrailerV1));
        Program.AddTest(("players: a zombie skin of 99 is clamped and an invalid level is refused",
            TrailerClampsSkinAndLevel));
        Program.AddTest(("players: an empty room writes count 0 with a trailer version",
            EmptyRoomTrailer));
    }

    private static void RowsUnchangedTrailerV1()
    {
        using Arena a = new();
        Player dummy = a.AddDummy(2);
        dummy.Level = 42;
        dummy.AccountKey = 123456;
        dummy.Head = 1;
        dummy.Body = 2;
        dummy.Legs = 3;
        dummy.Clan = "VLAL";

        byte[] packet = LastPlayersPacket(a);
        NetDataReader r = new NetDataReader(packet);

        Check.Eq((int)Protocol.SPlayers, (int)r.GetByte(), "message type");
        int count = r.GetByte();
        Check.Eq(2, count, "row count");

        // The rows are exactly the v7 ones: a client that only knows them reads
        // the count, walks the block and lands on the trailer version byte.
        bool sawTester = false;
        bool sawDummy = false;
        for (int i = 0; i < count; i++)
        {
            ushort id = r.GetUShort();
            string name = r.GetString();
            r.GetByte(); // team
            byte flags = r.GetByte();
            int kills = r.GetUShort();
            int deaths = r.GetUShort();
            if (id == 1)
            {
                sawTester = true;
                Check.Eq("tester", name, "tester name");
            }
            else if (id == 2)
            {
                sawDummy = true;
                Check.Eq("dummy2", name, "dummy name");
                Check.Eq(0, (flags & 2), "dummy is not a zombie");
                Check.Eq(0, kills, "dummy kills");
                Check.Eq(0, deaths, "dummy deaths");
            }
        }
        Check.True(sawTester && sawDummy, "both rows are present");

        // The version byte is what makes the tail self-describing: the old
        // v7 parser guessed the stride from the remaining bytes.
        Check.Eq(1, (int)r.GetByte(), "trailer version 1");

        int levelTester = -1;
        int levelDummy = -1;
        int keyTester = -1;
        int keyDummy = -1;
        int headTester = -1;
        int headDummy = -1;
        string? clanTester = null;
        string? clanDummy = null;
        for (int i = 0; i < count; i++)
        {
            ushort id = r.GetUShort();
            int level = r.GetByte();
            int key = r.GetInt();
            int head = r.GetByte();
            int body = r.GetByte();
            int legs = r.GetByte();
            string clan = r.GetString();
            if (id == 1)
            {
                levelTester = level;
                keyTester = key;
                headTester = head;
                clanTester = clan;
            }
            else if (id == 2)
            {
                levelDummy = level;
                keyDummy = key;
                headDummy = head;
                clanDummy = clan;
                Check.Eq(2, body, "dummy body slot");
                Check.Eq(3, legs, "dummy legs slot");
            }
        }
        Check.Eq(0, r.AvailableBytes, "the whole packet is consumed");
        Check.Eq(1, levelTester, "tester level default");
        Check.Eq(0, keyTester, "tester account key default");
        Check.Eq(0, headTester, "tester has no character skin");
        Check.Eq("", clanTester, "tester has no clan");
        Check.Eq(42, levelDummy, "dummy level");
        Check.Eq(123456, keyDummy, "dummy account key");
        Check.Eq(1, headDummy, "dummy head slot");
        Check.Eq("VLAL", clanDummy, "dummy clan");
    }

    private static void TrailerClampsSkinAndLevel()
    {
        using Arena a = new();
        Player dummy = a.AddDummy(2);
        dummy.Level = 999;
        dummy.Head = 99;
        dummy.Body = -5;
        dummy.Legs = 12;
        dummy.Clan = "";

        byte[] packet = LastPlayersPacket(a);
        NetDataReader r = new NetDataReader(packet);
        r.GetByte();
        int count = r.GetByte();
        for (int i = 0; i < count; i++)
        {
            r.GetUShort();
            r.GetString();
            r.GetByte();
            r.GetByte();
            r.GetUShort();
            r.GetUShort();
        }
        Check.Eq(1, (int)r.GetByte(), "trailer version 1");
        for (int i = 0; i < count; i++)
        {
            ushort id = r.GetUShort();
            int level = r.GetByte();
            r.GetInt();
            int head = r.GetByte();
            int body = r.GetByte();
            int legs = r.GetByte();
            r.GetString();
            if (id == 2)
            {
                Check.Eq(255, level, "level is a byte on the wire and is clamped, never wrapped");
                Check.Eq(Room.MaxPlayerSkin, head, "zombie sprite id is clamped to the atlas range");
                Check.Eq(0, body, "a negative slot falls back to the default sprite");
                Check.Eq(Room.MaxPlayerSkin, legs, "an out-of-range slot is clamped, not wrapped");
            }
        }
        Check.Eq(0, r.AvailableBytes, "the whole packet is consumed");
    }

    private static void EmptyRoomTrailer()
    {
        // No peers needed: the serializer is the unit under test, and a room
        // with zero players is exactly the state after the last one leaves.
        NetDataWriter writer = new();
        Room.WritePlayers(writer, Array.Empty<Player>());
        byte[] packet = writer.CopyData();
        NetDataReader r = new NetDataReader(packet);
        Check.Eq((int)Protocol.SPlayers, (int)r.GetByte(), "message type");
        Check.Eq(0, (int)r.GetByte(), "no rows");
        Check.Eq(1, (int)r.GetByte(), "the trailer version is written even for an empty room");
        Check.Eq(0, r.AvailableBytes, "nothing else follows");
    }

    /// <summary>Triggers a real SendPlayers and returns the packet the loopback
    /// client received, so the test sees the same bytes a live client gets.</summary>
    private static byte[] LastPlayersPacket(Arena a)
    {
        // Drain everything the joins sent earlier, including packets still in
        // flight, so the explicit SendPlayers below is the only candidate.
        long quiet = Environment.TickCount64 + 50;
        while (Environment.TickCount64 < quiet)
        {
            a.Net.Pump();
            if (a.Net.Received.Count > 0)
            {
                a.Net.Received.Clear();
                quiet = Environment.TickCount64 + 50;
            }
            Thread.Sleep(2);
        }

        a.Room.SendPlayers();
        byte[]? found = null;
        long until = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < until)
        {
            while (a.Net.Received.Count > 0)
            {
                byte[] data = a.Net.Received.Dequeue();
                if (data.Length > 0 && data[0] == Protocol.SPlayers)
                {
                    found = data;
                    break;
                }
            }
            if (found != null) break;
            a.Net.Pump();
            Thread.Sleep(2);
        }
        Check.True(found != null, "SendPlayers put an SPlayers packet on the wire");
        return found!;
    }
}
