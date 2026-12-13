namespace VlalStrike.Server;

/// <summary>Why a CInput frame was not queued.</summary>
public enum InputAccept : byte
{
    Accepted = 0,
    /// <summary>seq &lt;= last accepted: duplicate, rollback, or seq 0.</summary>
    Stale = 1,
    /// <summary>More than <see cref="PlayerInputQueue.MaxPerTick"/> accepted in one server tick.</summary>
    OverRate = 2,
    /// <summary>Ring buffer full: the server is not keeping up.</summary>
    Full = 3,
    /// <summary>Non-finite move or angle.</summary>
    Invalid = 4
}

/// <summary>One accepted client frame, already clamped for simulation.</summary>
public readonly struct InputFrame
{
    public readonly uint Seq;
    /// <summary>Client delta time in 1/60 s, clamped to 1..4.</summary>
    public readonly byte DtTicks;
    public readonly float MoveX;
    public readonly float MoveZ;
    public readonly float Yaw;
    public readonly float Pitch;
    public readonly byte Buttons;

    public InputFrame(uint seq, byte dtTicks, float moveX, float moveZ, float yaw, float pitch, byte buttons)
    {
        Seq = seq;
        DtTicks = dtTicks;
        MoveX = moveX;
        MoveZ = moveZ;
        Yaw = yaw;
        Pitch = pitch;
        Buttons = buttons;
    }

    public float Dt => DtTicks / 60f;
}

/// <summary>
/// Per-player CInput ring buffer. Invariants:
///  * only seq strictly greater than <see cref="LastAccepted"/> is queued, so a
///    duplicated or reordered packet can never rewind the controls;
///  * at most <see cref="MaxPerTick"/> frames are accepted per server tick;
///    everything above that is dropped and counted (a burst cannot make the
///    player run faster than 4 ticks of client time per frame);
///  * the buffer keeps the newest frames when full and never overwrites an
///    old one, so simulation stays in order;
///  * dt is clamped to 1..4 ticks (1/60 s) and its sum is kept, so the room
///    can simulate exactly the client time that was accepted.
/// Not thread-safe: LiteNetLib is polled and Room ticks on the same thread.
/// </summary>
public sealed class PlayerInputQueue
{
    public const int Capacity = 256;
    public const int MaxPerTick = 8;
    public const byte MinDtTicks = 1;
    public const byte MaxDtTicks = 4;

    private readonly InputFrame[] _frames = new InputFrame[Capacity];
    private int _head;      // index of the oldest frame
    private int _count;
    private int _acceptedThisTick;
    private int _pendingDtTicks;

    public uint LastAccepted { get; private set; }
    public int Pending => _count;
    public int PendingDtTicks => _pendingDtTicks;
    public float PendingSeconds => _pendingDtTicks / 60f;

    public long AcceptedFrames { get; private set; }
    public long DroppedStale { get; private set; }
    public long DroppedOverRate { get; private set; }
    public long DroppedFull { get; private set; }
    public long DroppedInvalid { get; private set; }

    public long DroppedTotal => DroppedStale + DroppedOverRate + DroppedFull + DroppedInvalid;

    /// <summary>Called once per server tick, before Drain.</summary>
    public void BeginTick() => _acceptedThisTick = 0;

    public InputAccept Enqueue(uint seq, byte dtTicks, float moveX, float moveZ, float yaw, float pitch, byte buttons)
    {
        if (!float.IsFinite(moveX) || !float.IsFinite(moveZ) || !float.IsFinite(yaw) || !float.IsFinite(pitch))
        {
            DroppedInvalid++;
            return InputAccept.Invalid;
        }

        // v7 clients start at seq 1. Duplicates and rollbacks are dropped
        // before any rate check so the counters stay meaningful.
        if (seq == 0 || seq <= LastAccepted)
        {
            DroppedStale++;
            return InputAccept.Stale;
        }

        if (_acceptedThisTick >= MaxPerTick)
        {
            DroppedOverRate++;
            return InputAccept.OverRate;
        }

        if (_count >= Capacity)
        {
            // Drop the newest frame: skipping ahead would desync the
            // simulation more than falling one tick behind.
            DroppedFull++;
            return InputAccept.Full;
        }

        byte dt = Math.Clamp(dtTicks, MinDtTicks, MaxDtTicks);
        _frames[(_head + _count) % Capacity] = new InputFrame(
            seq, dt,
            Math.Clamp(moveX, -1f, 1f),
            Math.Clamp(moveZ, -1f, 1f),
            yaw % 360f,
            Math.Clamp(pitch, -89f, 89f),
            buttons);
        _count++;
        _pendingDtTicks += dt;
        LastAccepted = seq;
        AcceptedFrames++;
        _acceptedThisTick++;
        return InputAccept.Accepted;
    }

    /// <summary>Pops up to <paramref name="max"/> frames, oldest first.</summary>
    public int Drain(Span<InputFrame> destination, int max = MaxPerTick)
    {
        int n = Math.Min(Math.Min(max, _count), destination.Length);
        if (n <= 0) return 0;
        for (int i = 0; i < n; i++)
        {
            InputFrame frame = _frames[_head];
            _head = (_head + 1) % Capacity;
            _count--;
            _pendingDtTicks -= frame.DtTicks;
            destination[i] = frame;
        }
        return n;
    }

    /// <summary>Convenience overload for the room's per-tick buffer.</summary>
    public int Drain(List<InputFrame> destination, int max = MaxPerTick)
    {
        int n = Math.Min(max, _count);
        if (n <= 0) return 0;
        for (int i = 0; i < n; i++)
        {
            InputFrame frame = _frames[_head];
            _head = (_head + 1) % Capacity;
            _count--;
            _pendingDtTicks -= frame.DtTicks;
            destination.Add(frame);
        }
        return n;
    }

    public bool TryDequeue(out InputFrame frame)
    {
        if (_count == 0)
        {
            frame = default;
            return false;
        }
        frame = _frames[_head];
        _head = (_head + 1) % Capacity;
        _count--;
        _pendingDtTicks -= frame.DtTicks;
        return true;
    }

    /// <summary>
    /// Drops pending frames but keeps LastAccepted: used on respawn/teleport
    /// so inputs queued while dead or before a teleport are never replayed.
    /// </summary>
    public void Clear()
    {
        _head = 0;
        _count = 0;
        _pendingDtTicks = 0;
        _acceptedThisTick = 0;
    }

    /// <summary>Full reset for a recycled player id (new session).</summary>
    public void Reset()
    {
        Clear();
        _acceptedThisTick = 0;
        LastAccepted = 0;
        AcceptedFrames = 0;
        DroppedStale = 0;
        DroppedOverRate = 0;
        DroppedFull = 0;
        DroppedInvalid = 0;
    }
}

/// <summary>
/// Player id -> input queue registry. This is the hand-off point between
/// NetServer (fills the queue from CInput) and Room (drains it during Tick)
/// without adding fields to Player. The server is single-threaded: the main
/// loop polls LiteNetLib and ticks every room on the same thread.
/// </summary>
public static class PlayerInputs
{
    private static readonly Dictionary<int, PlayerInputQueue> Queues = new();

    public static PlayerInputQueue GetOrCreate(int playerId)
    {
        if (!Queues.TryGetValue(playerId, out PlayerInputQueue? queue))
        {
            queue = new PlayerInputQueue();
            Queues[playerId] = queue;
        }
        return queue;
    }

    public static PlayerInputQueue? Find(int playerId) =>
        Queues.TryGetValue(playerId, out PlayerInputQueue? queue) ? queue : null;

    public static bool Remove(int playerId) => Queues.Remove(playerId);

    public static int Count => Queues.Count;

    /// <summary>Only for tests: the live server keeps queues per session.</summary>
    public static void ClearAll() => Queues.Clear();
}
