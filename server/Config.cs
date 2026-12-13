namespace VlalStrike.Server;

public sealed class Config
{
    public int Port = 14883;
    public string MapsDir = "maps";
    public string DbPath = "data/vlalstrike.db";
    public string Name = "VlalStrike";
    public int MaxRooms = 512;
    public int TickRate = 30;
    public bool Verbose;
    public bool Diag;
    public float Seconds; // 0 = run until Ctrl-C

    // A player that sends no packet at all for this long is removed from the
    // room like a normal disconnect. The client pings every second and sends
    // CPos/CInput at 30 Hz, so this only fires for a frozen, crashed or
    // force-stopped app, never for a slow level load.
    public float IdleTimeout = 15f;

    // Built-in bots. The server owns them, so a restart brings the rooms back
    // without a separate --bot process.
    public bool BotsEnabled = true;
    public int BotsMin = 90;
    public int BotsMax = 120;
    public int BotRooms = 15;

    public static Config Parse(string[] args)
    {
        Config config = new();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? value = null;
            int eq = arg.IndexOf('=');
            if (eq > 0)
            {
                value = arg[(eq + 1)..];
                arg = arg[..eq];
            }

            string Next()
            {
                if (value != null) return value;
                if (i + 1 < args.Length) return args[++i];
                return "";
            }

            switch (arg)
            {
                case "--port": config.Port = int.TryParse(Next(), out int port) ? port : config.Port; break;
                case "--maps": config.MapsDir = Next(); break;
                case "--db": config.DbPath = Next(); break;
                case "--name": config.Name = Next(); break;
                case "--max-rooms": config.MaxRooms = int.TryParse(Next(), out int maxRooms) ? maxRooms : config.MaxRooms; break;
                case "--tick": config.TickRate = Math.Clamp(int.TryParse(Next(), out int tick) ? tick : config.TickRate, 10, 60); break;
                case "--verbose": config.Verbose = true; break;
                case "--diag": config.Diag = true; break;
                case "--seconds": config.Seconds = MathF.Max(0f, float.TryParse(Next(), out float secs) ? secs : config.Seconds); break;
                case "--idle-timeout": config.IdleTimeout = Math.Clamp(float.TryParse(Next(), out float idle) ? idle : config.IdleTimeout, 5f, 300f); break;
                case "--bots-min": config.BotsMin = Math.Max(0, int.TryParse(Next(), out int botsMin) ? botsMin : config.BotsMin); break;
                case "--bots-max": config.BotsMax = Math.Max(0, int.TryParse(Next(), out int botsMax) ? botsMax : config.BotsMax); break;
                case "--bot-rooms": config.BotRooms = Math.Clamp(int.TryParse(Next(), out int botRooms) ? botRooms : config.BotRooms, 1, 64); break;
                case "--no-bots": config.BotsEnabled = false; break;
                case "--bots":
                    config.BotsEnabled = !int.TryParse(Next(), out int bots) || bots > 0;
                    if (bots > 0)
                    {
                        config.BotsMin = bots;
                        config.BotsMax = bots;
                    }
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine("VlalStrike.Server --port 14883 --maps maps --db data/vlalstrike.db --name VlalStrike --max-rooms 512 --tick 30 --bots-min 90 --bots-max 120 --bot-rooms 15 --no-bots --idle-timeout 15 --verbose --diag --seconds 60");
                    Environment.Exit(0);
                    break;
            }
        }

        if (config.BotsMax < config.BotsMin) config.BotsMax = config.BotsMin;
        return config;
    }
}
