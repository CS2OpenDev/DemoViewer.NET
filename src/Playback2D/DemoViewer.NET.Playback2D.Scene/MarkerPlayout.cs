#region

using DemoViewer.NET.Playback2D.Levels;

#endregion

namespace DemoViewer.NET.Playback2D;

/// <summary>
///     The <see cref="MarkerSmoothing.Interpolate" /> model: a small jitter buffer. Each slot keeps its
///     last few samples with the tick they were taken at, and a playout clock, in ticks, runs a little
///     behind the newest sample at the measured sample rate. A dot is drawn where its sampled path was at
///     the clock's tick.
///     <para>
///         Why a clock rather than gliding toward each sample as it arrives: a renderer sees a 64 Hz
///         sample on a frame boundary, every 2 or 3 frames at 144 Hz, and the play loop's timer adds its
///         own jitter. A glide timed from when the sample was noticed inherits all of that, and measured
///         at 144 Hz its speed varied by about a third. The clock only steers gently toward the samples,
///         so the arrival jitter never reaches the drawn speed.
///     </para>
/// </summary>
internal sealed class MarkerPlayout
{
    // How many samples a slot keeps. The clock trails the newest by a few ticks at most, so this only
    // needs to cover that span at the highest playback speed.
    private const int HistoryLength = 8;

    // The clock trails the newest sample by this many sample intervals, and never by fewer than
    // MinDelayTicks: enough that the next sample has normally arrived before the clock needs it.
    private const double DelayIntervals = 1.5;

    private const double MinDelayTicks = 2.0;

    // Steering: the share of the clock's error removed per second. Slow enough that arrival jitter does
    // not reach the drawn speed, fast enough to absorb a speed change within a fraction of a second.
    private const double SteerPerSecond = 4.0;

    // An error this many delays wide is a jump, not drift: re-sync instead of steering.
    private const double ResyncDelays = 4.0;

    // No new sample for this many measured sample intervals means playback stopped: the clock settles
    // onto the newest sample so a paused dot sits on its true position, not a delay behind it. Scaled by
    // the interval so that the normal gaps of a slow feed, plus a late timer fire, are not read as a pause.
    private const double StalledIntervals = 3.0;

    // Bounds on that threshold: the floor keeps 1x from stalling on a single late fire, the ceiling keeps a
    // pause at a very slow speed from waiting long to settle.
    private const double MinStalledSeconds = 0.1;

    private const double MaxStalledSeconds = 0.5;

    // Within this many ticks of its target the clock lands on it exactly. Steering only ever removes a
    // share of the error, so without this a paused clock creeps toward the newest sample forever and the
    // dot it places can stay a rounding error short of it, keeping the scene redrawing.
    private const double SettleTicks = 1e-3;

    // Weight of the newest measurement in the running rate and ticks-per-sample estimates.
    private const double Averaging = 0.1;

    private readonly Dictionary<int, Track> _tracks = new(16);

    private double _clock;
    private bool _clockValid;
    private int _newestTick = int.MinValue;
    private double _rate; // ticks per second, measured
    private double _sinceSample;
    private double _ticksPerSample = 1;

    /// <summary>Forgets every track and the clock. The measured rate survives: it is a property of the source.</summary>
    public void Clear()
    {
        _tracks.Clear();
        _clockValid = false;
        _newestTick = int.MinValue;
    }

    /// <summary>Drops a slot's history.</summary>
    public void Remove(int slot) => _tracks.Remove(slot);

    /// <summary>Whether a slot has history.</summary>
    public bool Contains(int slot) => _tracks.ContainsKey(slot);

    /// <summary>Tracked slots, for pruning.</summary>
    public IEnumerable<int> Slots => _tracks.Keys;

    /// <summary>
    ///     One rendered frame: take the frame's samples, move the clock, write each slot's drawn position
    ///     into <paramref name="drawn" />.
    /// </summary>
    /// <param name="markers">The frame's markers.</param>
    /// <param name="dt">Seconds since the previous rendered frame.</param>
    /// <param name="isDiscontinuity">A seek: every dot snaps.</param>
    /// <param name="tick">The tick the markers were sampled at; negative when unknown.</param>
    /// <param name="crossings">Level crossings, which snap like a teleport.</param>
    /// <param name="snapDistanceSq">A move at least this far (squared) is a teleport.</param>
    /// <param name="drawn">Receives each slot's drawn position.</param>
    /// <returns>True while any dot is drawn short of its newest sample.</returns>
    public bool Advance(IReadOnlyList<PlayerMarker> markers, double dt, bool isDiscontinuity, int tick,
        LevelCrossingTracker? crossings, float snapDistanceSq, Dictionary<int, (float X, float Y)> drawn)
    {
        if (isDiscontinuity || (tick >= 0 && _newestTick != int.MinValue && tick < _newestTick))
        {
            Clear();
        }

        // Without a tick (a caller on the old signature), a frame whose positions changed is the next one.
        if (tick < 0)
        {
            tick = _newestTick == int.MinValue ? 0 : _newestTick + (AnyTargetMoved(markers) ? 1 : 0);
        }

        _sinceSample += dt;
        bool newSample = tick != _newestTick;
        if (newSample)
        {
            Measure(tick);
        }

        AdvanceClock(dt);

        bool anyMoving = false;
        for (int i = 0; i < markers.Count; i++)
        {
            PlayerMarker m = markers[i];
            if (!_tracks.TryGetValue(m.Slot, out Track? track))
            {
                track = new Track();
                _tracks[m.Slot] = track;
            }

            if (newSample || track.Count == 0)
            {
                bool snap = track.Count == 0 || crossings?.Crossed(m.Slot) == true ||
                            track.NewestDistanceSq(m.WorldX, m.WorldY) >= snapDistanceSq;
                if (snap)
                {
                    track.Reset();
                }

                track.Add(tick, m.WorldX, m.WorldY);
                track.Chasing = false;
            }
            else if (track.NewestDistanceSq(m.WorldX, m.WorldY) > 0)
            {
                // The same tick with the player moved: not playback but an edit, such as the strat
                // canvas republishing a frame. There is no sampled path to play out, so the dot chases
                // the new spot the way the exponential model does, until the next tick arrives.
                bool snap = crossings?.Crossed(m.Slot) == true ||
                            track.NewestDistanceSq(m.WorldX, m.WorldY) >= snapDistanceSq;
                track.Add(tick, m.WorldX, m.WorldY);
                track.Chasing = !snap;
                if (snap)
                {
                    track.Reset();
                    track.Add(tick, m.WorldX, m.WorldY);
                }
            }

            if (track.Chasing && drawn.TryGetValue(m.Slot, out (float X, float Y) cur))
            {
                anyMoving |= Chase(track, cur, dt, out (float X, float Y) next);
                drawn[m.Slot] = next;
                continue;
            }

            track.Chasing = false;
            (float X, float Y) p = track.At(_clock);
            drawn[m.Slot] = p;
            anyMoving |= track.IsBehind(p);
        }

        return anyMoving;
    }

    // One exponential step toward the slot's newest sample; true while it has not settled.
    private static bool Chase(Track track, (float X, float Y) cur, double dt, out (float X, float Y) next)
    {
        (float tx, float ty) = track.Newest;
        float dx = tx - cur.X, dy = ty - cur.Y;
        if (dx * dx + dy * dy <= MarkerSmoother.SettleEpsilonSq)
        {
            next = (tx, ty);
            track.Chasing = false;
            return false;
        }

        float t = (float)(1 - Math.Exp(-MarkerSmoother.LerpResponse * dt));
        next = (cur.X + dx * t, cur.Y + dy * t);
        return true;
    }

    private bool AnyTargetMoved(IReadOnlyList<PlayerMarker> markers)
    {
        for (int i = 0; i < markers.Count; i++)
        {
            PlayerMarker m = markers[i];
            if (!_tracks.TryGetValue(m.Slot, out Track? t) || t.Count == 0 || t.NewestDistanceSq(m.WorldX, m.WorldY) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private void Measure(int tick)
    {
        // Measured up to the ceiling, not the current threshold, so a drop to a slow speed still gets
        // measured and the threshold can follow it.
        if (_newestTick != int.MinValue && _sinceSample > 0 && _sinceSample < MaxStalledSeconds)
        {
            int ticks = tick - _newestTick;
            double rate = ticks / _sinceSample;
            _rate = _rate > 0 ? _rate + (rate - _rate) * Averaging : rate;
            _ticksPerSample += (ticks - _ticksPerSample) * Averaging;
        }

        _newestTick = tick;
        _sinceSample = 0;
    }

    private void AdvanceClock(double dt)
    {
        double delay = Math.Max(MinDelayTicks, DelayIntervals * _ticksPerSample);
        bool stalled = _sinceSample >= StalledAfter() || _rate <= 0;
        double target = stalled ? _newestTick : _newestTick - delay;

        if (!_clockValid)
        {
            _clock = target;
            _clockValid = true;
            return;
        }

        if (!stalled)
        {
            _clock += dt * _rate;
        }

        double error = target - _clock;
        if (Math.Abs(error) > ResyncDelays * delay)
        {
            _clock = target;
        }
        else
        {
            _clock += error * Math.Min(1.0, (stalled ? SteerPerSecond * 4 : SteerPerSecond) * dt);
        }

        if (Math.Abs(target - _clock) < SettleTicks)
        {
            _clock = target;
        }

        _clock = Math.Min(_clock, _newestTick); // never extrapolate past the newest sample
    }

    private double StalledAfter() => _rate > 0
        ? Math.Clamp(StalledIntervals * _ticksPerSample / _rate, MinStalledSeconds, MaxStalledSeconds)
        : MinStalledSeconds;

    private sealed class Track
    {
        private readonly int[] _ticks = new int[HistoryLength];
        private readonly float[] _xs = new float[HistoryLength];
        private readonly float[] _ys = new float[HistoryLength];
        private int _start;

        public int Count { get; private set; }

        // Chasing an edit rather than playing out samples; see Advance.
        public bool Chasing { get; set; }

        public (float X, float Y) Newest => (_xs[Index(Count - 1)], _ys[Index(Count - 1)]);

        public void Reset()
        {
            Count = 0;
            _start = 0;
            Chasing = false;
        }

        public void Add(int tick, float x, float y)
        {
            if (Count > 0 && _ticks[Index(Count - 1)] == tick)
            {
                int last = Index(Count - 1);
                _xs[last] = x;
                _ys[last] = y;
                return;
            }

            if (Count == HistoryLength)
            {
                _start = (_start + 1) % HistoryLength;
                Count--;
            }

            int i = Index(Count);
            _ticks[i] = tick;
            _xs[i] = x;
            _ys[i] = y;
            Count++;
        }

        public float NewestDistanceSq(float x, float y)
        {
            int n = Index(Count - 1);
            float dx = x - _xs[n], dy = y - _ys[n];
            return dx * dx + dy * dy;
        }

        public bool IsBehind((float X, float Y) p)
        {
            int n = Index(Count - 1);
            return p.X != _xs[n] || p.Y != _ys[n];
        }

        // The sampled path at a fractional tick: held at the ends, linear between samples.
        public (float X, float Y) At(double clock)
        {
            // At or past the newest sample, exactly that sample: interpolating with a factor of 1 does
            // not always round back to it, and IsBehind compares exactly.
            int n = Index(Count - 1);
            if (clock >= _ticks[n])
            {
                return (_xs[n], _ys[n]);
            }

            int first = Index(0);
            if (clock <= _ticks[first])
            {
                return (_xs[first], _ys[first]);
            }

            for (int k = 1; k < Count; k++)
            {
                int b = Index(k);
                if (clock <= _ticks[b])
                {
                    int a = Index(k - 1);
                    float f = (float)((clock - _ticks[a]) / (_ticks[b] - _ticks[a]));
                    return (_xs[a] + (_xs[b] - _xs[a]) * f, _ys[a] + (_ys[b] - _ys[a]) * f);
                }
            }

            return (_xs[n], _ys[n]);
        }

        private int Index(int k) => (_start + k) % HistoryLength;
    }
}
