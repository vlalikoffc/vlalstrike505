using System.Globalization;
using VlalStrike.Server;

namespace VlalStrike.Tests;

/// <summary>
/// R0: строка метрик на тело. Её печатает минутная статистика сервера и
/// ответ на CDiag, поэтому она обязана быть одной строкой, разбираться на
/// key=value и показывать именно те счётчики, которые тик уже ведёт
/// (seq/ack, коррекции, дропы очереди ввода, позиция, оружие, состояние).
/// Проверяется поведение с точки зрения человека, который читает лог:
/// строку можно грепнуть, разобрать и сверить с живым прогоном.
/// </summary>
internal static class MetricsTests
{
    public static void Register()
    {
        Program.AddTest(("metrics: one R0 line per body, every token is key=value, name is last", LineShape));
        Program.AddTest(("metrics: a body without a peer reports ping=-1 and zero counters", NoPeerCounters));
        Program.AddTest(("metrics: input queue drops, the ack and the pending backlog reach the line", QueueCounters));
    }

    private static void LineShape()
    {
        using Arena a = new();
        Player p = a.P;
        // A player name is free text: a space in it must not break the line.
        p.Name = "tester two";

        string line = a.Room.Metrics(p);

        Check.True(line.IndexOf('\n') < 0 && line.IndexOf('\r') < 0, "a single line, no newlines: " + line);
        Dictionary<string, string> kv = Pairs(line);
        Check.Eq(line, a.Room.Metrics(p), "reading the line does not change any counter");
        Check.Eq("1", kv["room"], "room id");
        Check.Eq("T", kv["mode"], "mode letter");
        Check.Eq("1", kv["id"], "player id");
        Check.Eq("0", kv["bot"], "a real client is not a bot");
        Check.Eq("1", kv["alive"], "spawned body is alive");
        Check.Eq("100/100", kv["hp"], "health/max at spawn");
        Check.Eq("tester two", kv["name"], "name stays raw and last");
        Check.Eq("0", kv["z"], "a TDM body is not a zombie");
        Check.True(int.Parse(kv["ping"], CultureInfo.InvariantCulture) >= 0, "a real peer has a measured ping: " + kv["ping"]);
        Check.True(uint.Parse(kv["seq"], CultureInfo.InvariantCulture) == p.LastInputSeq, "seq is the newest accepted frame");
        Check.True(uint.Parse(kv["ack"], CultureInfo.InvariantCulture) == p.AckSeq, "ack is the newest simulated frame");
        Check.True(kv["pos"].Split(',').Length == 3, "pos is x,y,z: " + kv["pos"]);
        Check.True(kv.ContainsKey("corr") && kv.ContainsKey("rej") && kv.ContainsKey("st"), "correction/reject/stuck keys are present");
        Check.True(kv.ContainsKey("w") && kv.ContainsKey("slot"), "weapon and slot are present");
        Check.True(double.Parse(kv["cli"], CultureInfo.InvariantCulture) >= double.Parse(kv["sim"], CultureInfo.InvariantCulture),
            "client time can never be behind the simulated time");
    }

    private static void NoPeerCounters()
    {
        using Arena a = new();
        // A bot or a test body: no session, no input queue, no measured trip.
        Player ghost = new() { Id = 987654, Name = "ghost" };
        Check.True(PlayerInputs.Find(ghost.Id) == null, "no queue was created for the ghost");

        Dictionary<string, string> kv = Pairs(a.Room.Metrics(ghost));

        Check.Eq("-1", kv["ping"], "no peer means no measured ping, not a fake zero");
        Check.Eq("987654", kv["id"], "the line describes that body");
        Check.Eq("0", kv["in"], "no accepted frames");
        Check.Eq("0", kv["drop"], "no dropped frames");
        Check.Eq("0", kv["dStale"], "no stale drops");
        Check.Eq("0", kv["dRate"], "no over-rate drops");
        Check.Eq("0", kv["dFull"], "no full-buffer drops");
        Check.Eq("0", kv["dBad"], "no invalid drops");
        Check.Eq("0", kv["pend"], "nothing pending");
        Check.Eq("0", kv["back"], "no unacknowledged client time");
        Check.Eq("0", kv["seq"], "nothing accepted");
        Check.Eq("0", kv["ack"], "nothing simulated");
        Check.Eq("0", kv["alive"], "an unspawned body is dead");
        Check.Eq("0/100", kv["hp"], "zero health does not print a fraction of a life");
        Check.Eq("ghost", kv["name"], "name");
        Check.True(PlayerInputs.Find(ghost.Id) == null, "measuring a body must not create a queue");
    }

    private static void QueueCounters()
    {
        using Arena a = new();
        Player p = a.P;
        PlayerInputQueue queue = PlayerInputs.GetOrCreate(p.Id);
        // Three frames of one client tick each: 1/60 s is less than the 20 ms
        // server step, so one frame alone can never be simulated (its client
        // time has to add up first). A real client sends a frame every tick.
        Check.Eq(InputAccept.Accepted, queue.Enqueue(1, 1, 0f, 0f, 0f, 0f, 0), "seq 1 accepted");
        Check.Eq(InputAccept.Stale, queue.Enqueue(1, 1, 0f, 0f, 0f, 0f, 0), "duplicate is dropped");
        Check.Eq(InputAccept.Stale, queue.Enqueue(0, 1, 0f, 0f, 0f, 0f, 0), "seq 0 is dropped");
        Check.Eq(InputAccept.Accepted, queue.Enqueue(2, 1, 0f, 0f, 0f, 0f, 0), "seq 2 accepted");
        Check.Eq(InputAccept.Accepted, queue.Enqueue(3, 1, 0f, 0f, 0f, 0f, 0), "seq 3 accepted");

        Dictionary<string, string> before = Pairs(a.Room.Metrics(p));
        Check.Eq("3", before["in"], "three accepted frames are counted");
        Check.Eq("2", before["drop"], "both drops are counted");
        Check.Eq("2", before["dStale"], "they are stale drops");
        Check.Eq("3", before["pend"], "the accepted frames wait for the tick");
        Check.Eq("0", before["ack"], "nothing has been simulated yet");

        a.Step(0.02f);

        Dictionary<string, string> after = Pairs(a.Room.Metrics(p));
        Check.Eq("0", after["pend"], "the tick drained the whole burst");
        Check.Eq("3", after["seq"], "seq is the newest accepted frame");
        // 50 ms of client time is two whole 20 ms steps, so frames 1 and 2
        // are covered; frame 3 still waits for its remaining 10 ms.
        Check.Eq("2", after["ack"], "the ack stops at the newest fully simulated frame");
        Check.Eq("1", after["back"], "the one uncovered frame is shown as backlog");
        Check.Eq("3", after["in"], "accepted frames keep counting");
        Check.Eq("2", after["drop"], "drops keep counting");
        Check.True(double.Parse(after["sim"], CultureInfo.InvariantCulture) > 0d, "the server simulated real client time: " + after["sim"]);
        Check.True(double.Parse(after["sim"], CultureInfo.InvariantCulture) <= double.Parse(after["cli"], CultureInfo.InvariantCulture),
            "simulated time never runs ahead of client time: " + after["sim"] + " > " + after["cli"]);
        PlayerInputs.Remove(p.Id);
    }

    /// <summary>
    /// Parses the line like a log consumer would: the R0 tag, then key=value
    /// tokens, with the free-text name (spaces allowed) last.
    /// </summary>
    private static Dictionary<string, string> Pairs(string line)
    {
        string[] parts = line.Split(' ');
        Check.Eq("R0", parts[0], "the line starts with the R0 tag: " + line);
        Dictionary<string, string> map = new();
        for (int i = 1; i < parts.Length; i++)
        {
            string part = parts[i];
            int eq = part.IndexOf('=');
            Check.True(eq > 0, "every token is key=value, bad token '" + part + "' in: " + line);
            string key = part[..eq];
            Check.True(!map.ContainsKey(key), "duplicate key '" + key + "' in: " + line);
            if (key == "name")
            {
                map[key] = string.Join(' ', parts[i..])["name=".Length..];
                return map;
            }
            map[key] = part[(eq + 1)..];
        }
        throw new CheckException("no name= token in: " + line);
    }
}
