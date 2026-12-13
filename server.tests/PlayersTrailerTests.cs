using LiteNetLib.Utils;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// SPlayers is the packet the scoreboard and the remote spawns are built from.
/// The trailer is append-only: an old client reads the rows and ignores the
/// tail, so the rows must stay byte-identical while the trailer grows.
/// </summary>
internal static class PlayersTrailerTests
{
    public static void Register()
    {
        Program.AddTest(("players: SPlayers rows are unchanged and the trailer carries level and skin",
            RowsUnchangedTrailerCarriesLevelAndSkin));
        Program.AddTest(("players: a zombie skin of 99 never reaches the wire, 0 stays default",
            TrailerClampsSkin));
    }

    private static void RowsUnchangedTrailerCarriesLevelAndSkin()
    {
        using Arena a = new();
        Player dummy = a.AddDummy(2);
        dummy.Level = 42;
        dummy.AccountKey = 123456;
        dummy.SkinId = 5;

        byte[] packet = LastPlayersPacket(a);
        NetDataReader r = new NetDataReader(packet);

        Check.Eq((int)Protocol.SPlayers, (int)r.GetByte(), "message type");
        int count = r.GetByte();
        Check.Eq(2, count, "row count");

        // The old parser: six fields per row, nothing else. It must still walk
        // the whole row block and end exactly where the trailer starts.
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
        Check.Eq(count * 12, r.AvailableBytes, "old client stops before the 12-byte trailer elements");

        // The new parser: id, level, account key, character skin.
        int levelTester = -1;
        int levelDummy = -1;
        int skinTester = -1;
        int skinDummy = -1;
        for (int i = 0; i < count; i++)
        {
            ushort id = r.GetUShort();
            int level = r.GetInt();
            int key = r.GetInt();
            int skin = r.GetUShort();
            if (id == 1)
            {
                levelTester = level;
                skinTester = skin;
                Check.Eq(0, key, "tester account key default");
            }
            else if (id == 2)
            {
                levelDummy = level;
                skinDummy = skin;
                Check.Eq(123456, key, "dummy account key");
            }
        }
        Check.Eq(0, r.AvailableBytes, "the whole packet is consumed");
        Check.Eq(1, levelTester, "tester level default");
        Check.Eq(0, skinTester, "tester has no character skin");
        Check.Eq(42, levelDummy, "dummy level");
        Check.Eq(5, skinDummy, "dummy character skin");
    }

    private static void TrailerClampsSkin()
    {
        using Arena a = new();
        Player dummy = a.AddDummy(2);
        dummy.Level = 150;
        dummy.SkinId = 99;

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
        for (int i = 0; i < count; i++)
        {
            ushort id = r.GetUShort();
            r.GetInt();
            r.GetInt();
            int skin = r.GetUShort();
            if (id == 2)
            {
                Check.Eq(Room.MaxPlayerSkin, skin, "zombie sprite id is clamped to the atlas range");
            }
            else
            {
                Check.Eq(0, skin, "a player without a skin keeps the default sprite");
            }
        }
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
