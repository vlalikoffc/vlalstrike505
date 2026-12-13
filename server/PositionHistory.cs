using System.Numerics;

namespace VlalStrike.Server;

/// <summary>
/// Where a body was at a given server time.
///
/// The client renders other players about 100 ms in the past plus the network
/// delay, so when a player pulls the trigger they aim at a body that has
/// already moved on. Shooting at the server's live position therefore misses
/// exactly when the target is running — the "shots do not register" bug.
/// Fire is resolved against the past instead: the history below is rewound by
/// the shooter's own round trip and the client's render delay.
/// </summary>
public sealed class PositionHistory
{
    /// <summary>Samples kept. 64 ticks at 30 Hz is a bit over two seconds.</summary>
    private const int Size = 64;

    private readonly HistorySample[] _samples = new HistorySample[Size];
    private int _newest = -1;
    private int _count;

    public readonly struct HistorySample
    {
        public readonly float Time;
        public readonly Vector3 Feet;
        public readonly bool Grounded;

        public HistorySample(float time, Vector3 feet, bool grounded)
        {
            Time = time;
            Feet = feet;
            Grounded = grounded;
        }
    }

    public int Count => _count;

    public void Record(float time, Vector3 feet, bool grounded)
    {
        // A respawn or a teleport jumps thousands of units instantly. Keeping
        // the old samples would let a rewind pull a body back to where it used
        // to stand, so a large or backwards jump restarts the history.
        if (_newest >= 0)
        {
            HistorySample last = _samples[_newest];
            if (time <= last.Time || (feet - last.Feet).LengthSquared() > 9f)
                Clear();
        }

        _newest = (_newest + 1) % Size;
        _samples[_newest] = new HistorySample(time, feet, grounded);
        if (_count < Size) _count++;
    }

    public void Clear()
    {
        _newest = -1;
        _count = 0;
    }

    public HistorySample Newest => _newest >= 0 ? _samples[_newest] : default;

    /// <summary>
    /// Feet position at <paramref name="time"/>, interpolated between the two
    /// samples that bracket it. Times outside the window clamp to the oldest
    /// and the newest sample: a rewound body never runs off the history.
    /// </summary>
    public Vector3 At(float time, Vector3 fallback)
    {
        if (_count == 0) return fallback;
        HistorySample newest = _samples[_newest];
        if (time >= newest.Time || _count == 1) return newest.Feet;

        int newer = _newest;
        for (int i = 0; i < _count - 1; i++)
        {
            int older = (newer - 1 + Size) % Size;
            HistorySample a = _samples[older];
            HistorySample b = _samples[newer];
            if (time >= a.Time)
            {
                float span = b.Time - a.Time;
                if (span <= 1e-6f) return b.Feet;
                float t = Math.Clamp((time - a.Time) / span, 0f, 1f);
                return Vector3.Lerp(a.Feet, b.Feet, t);
            }
            newer = older;
        }

        // Older than anything kept: the oldest sample is the best guess.
        return _samples[( _newest - (_count - 1) + Size * 2) % Size].Feet;
    }
}
