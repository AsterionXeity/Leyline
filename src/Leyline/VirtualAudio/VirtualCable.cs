using System.Runtime.InteropServices;

namespace Leyline.VirtualAudio;

/// <summary>Which way audio flows on a Leyline virtual cable.</summary>
public enum CableDirection
{
    /// <summary>Apps play into it; Leyline reads what they played (System, Game, Browser, ...). A Windows playback device.</summary>
    Render,

    /// <summary>Leyline writes into it; apps record it (Stream Mix for OBS, Microphone for Discord). A Windows recording device.</summary>
    Capture,
}

/// <summary>
/// One virtual cable: a ring of 16-bit stereo frames between the side that produces audio and the side that consumes
/// it. The consumer (<see cref="Read"/>) stays <see cref="LagMs"/> behind the producer and records silence while it
/// waits or after it runs out, so a late burst does not gap. 48 kHz only.
/// <para>
/// The ring and its counters live in memory that may be shared between processes (<see cref="CableSection"/>): the
/// Leyline Audio service produces a playback cable and the app consumes it, and the other way round for a recording
/// cable. There is exactly one producer and one consumer, so it needs no lock: the producer copies the samples and
/// then publishes its write index; the consumer keeps its read position to itself. Until <see cref="Bind"/> is
/// called the cable uses private memory (Leyline hosting the sound card itself).
/// </para>
/// </summary>
public sealed unsafe class VirtualCable
{
    public const int Rate = 48000, Channels = 2, FramesPerMs = Rate / 1000;
    const int RingSamples = CableSection.RingSamples;

    // Control block offsets (each side's hot field on its own cache line)
    const int OffWrite = 0, OffResetGen = 64, OffLag = 72, OffUnderruns = 80, OffStretched = 88, OffSqueezed = 96;

    public string Name { get; set; }
    public CableDirection Direction { get; }

    byte* _block;

    public VirtualCable(string name, CableDirection direction)
    {
        Name = name;
        Direction = direction;
        _block = (byte*)NativeMemory.AllocZeroed((nuint)CableSection.CableBytes);
    }

    /// <summary>Moves the cable onto a shared block (the consumer starts again one lag behind the newest audio).</summary>
    public void Bind(byte* block) => _block = block;

    int DefaultLagMs => Direction == CableDirection.Capture ? 13 : 10;

    /// <summary>
    /// Consumer lag behind the producer, in milliseconds (tuned by measurement). Playback cables: with usbip-win2's
    /// low-latency receive, Windows' audio arrives steadily enough that 12, 10 and 8 ms all played without a gap at
    /// full CPU load on every core (15 was needed with the default receive mode); 10 keeps a margin. Recording
    /// cables are written in small steady blocks by Leyline and read 10 ms at once by Windows: 13 ms. A gap raises
    /// a cable's lag by 5 ms, and it steps back down after a calm spell.
    /// </summary>
    public int LagMs
    {
        get { int lag = Volatile.Read(ref *(int*)(_block + OffLag)); return lag > 0 ? lag : DefaultLagMs; }
        set => Volatile.Write(ref *(int*)(_block + OffLag), value);
    }

    public long Underruns
    {
        get => Volatile.Read(ref *(long*)(_block + OffUnderruns));
        private set => Volatile.Write(ref *(long*)(_block + OffUnderruns), value);
    }

    /// <summary>Frames repeated (producer slower than us) and dropped (faster), to keep in step without gaps.</summary>
    public long Stretched
    {
        get => Volatile.Read(ref *(long*)(_block + OffStretched));
        private set => Volatile.Write(ref *(long*)(_block + OffStretched), value);
    }

    public long Squeezed
    {
        get => Volatile.Read(ref *(long*)(_block + OffSqueezed));
        private set => Volatile.Write(ref *(long*)(_block + OffSqueezed), value);
    }

    /// <summary>The most the lag grows to after gaps (latency stays small, but no endless clicking).</summary>
    public const int MaxLagMs = 40;

    // Consumer state: only the consumer's thread touches these
    byte* _consumerBlock;
    int _seenResetGen;
    long _read;
    bool _primed;
    double _avgFill = -1, _targetFill;
    int _readsSincePrime, _sinceCorrection;
    long _calmSince;   // Stopwatch timestamp of the last gap (or lag step down)

    /// <summary>After this long without a gap, a lag raised by gaps steps back down by 5 ms (one step at a time).</summary>
    static readonly long CalmTicks = 30 * System.Diagnostics.Stopwatch.Frequency;

    int LagSamples => LagMs * FramesPerMs * Channels;

    /// <summary>Producer side: append interleaved stereo samples.</summary>
    public void Write(ReadOnlySpan<short> samples)
    {
        byte* block = _block;
        long* writeIndex = (long*)(block + OffWrite);
        short* ring = (short*)(block + CableSection.ControlBytes);
        long write = Volatile.Read(ref *writeIndex);
        while (samples.Length > 0)
        {
            int pos = (int)(write % RingSamples);
            int n = Math.Min(samples.Length, RingSamples - pos);
            samples[..n].CopyTo(new Span<short>(ring + pos, n));
            samples = samples[n..];
            write += n;
        }
        // Publish only after the samples are in place, so the consumer never reads half-written audio
        Volatile.Write(ref *writeIndex, write);
    }

    /// <summary>Consumer side: fill with the lagged stream, or silence while priming or after an underrun.</summary>
    public void Read(Span<short> samples)
    {
        byte* block = _block;
        long write = Volatile.Read(ref *(long*)(block + OffWrite));
        int resetGen = Volatile.Read(ref *(int*)(block + OffResetGen));
        if (block != _consumerBlock || resetGen != _seenResetGen)
        {
            // New memory (the app joined the service's cables) or the host re-opened the stream: start one lag
            // behind the newest audio
            _consumerBlock = block;
            _seenResetGen = resetGen;
            _read = Math.Max(0, write - LagSamples);
            _primed = false;
        }
        long available = write - _read;
        // Producer ran far ahead of a stalled (or absent) consumer: drop the backlog so latency cannot grow without
        // bound (and the producer never laps what we are reading)
        if (available > RingSamples / 2 || available < 0)
        {
            _read = Math.Max(0, write - LagSamples);
            _primed = false;
            available = write - _read;
        }
        short* ring = (short*)(block + CableSection.ControlBytes);
        if (!_primed)
        {
            if (available < LagSamples) { samples.Clear(); return; }
            _read = write - LagSamples;   // start one lag behind the newest audio
            _primed = true;
            _avgFill = -1;
            _targetFill = 0;
            _readsSincePrime = 0;
            _calmSince = System.Diagnostics.Stopwatch.GetTimestamp();
            available = LagSamples;
        }
        // A gap raised the lag (a busy moment): once it has played cleanly for a while, give the latency back. Lower
        // the fill we hold by 5 ms and the drift correction below drains it a frame at a time, inaudibly.
        if (_targetFill > 0 && LagMs > DefaultLagMs)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - _calmSince > CalmTicks)
            {
                _calmSince = now;
                int step = Math.Min(5, LagMs - DefaultLagMs);
                LagMs -= step;
                _targetFill = Math.Max(FramesPerMs * Channels, _targetFill - step * FramesPerMs * Channels);
            }
        }
        // Stay in step with the producer: its clock and ours differ a little, so the buffer slowly drains (or
        // fills) until it runs dry and plays a gap. Windows delivers in bursts, so compare the average fill with
        // the one we settled at, and repeat one frame when it sinks or skip one when it rises: inaudible.
        _avgFill = _avgFill < 0 ? available : _avgFill + (available - _avgFill) * 0.01;
        if (++_readsSincePrime == 300)
            _targetFill = _avgFill;
        int frame = Channels;
        int framesOut = samples.Length / frame;
        if (_targetFill > 0 && framesOut > 2 && available >= samples.Length + frame)
        {
            // Bursts move the fill by up to 10 ms, so only a lasting difference counts
            double off = (_avgFill - _targetFill) / (FramesPerMs * Channels);   // in ms
            int every = Math.Abs(off) > 8 ? 1 : Math.Abs(off) > 4 ? 8 : 0;
            if (every > 0 && ++_sinceCorrection >= every)
            {
                _sinceCorrection = 0;
                // Take one frame more (too full) or less (too empty) and blend it over the block: no jump
                int framesIn = framesOut + (off > 0 ? 1 : -1);
                Span<short> input = framesIn * frame <= 4096 ? stackalloc short[framesIn * frame] : new short[framesIn * frame];
                for (int i = 0; i < input.Length; i++)
                    input[i] = ring[_read++ % RingSamples];
                double step = (framesIn - 1) / (double)(framesOut - 1);
                for (int f = 0; f < framesOut; f++)
                {
                    double pos = f * step;
                    int i0 = (int)pos;
                    int i1 = Math.Min(i0 + 1, framesIn - 1);
                    double t = pos - i0;
                    for (int c = 0; c < frame; c++)
                        samples[f * frame + c] = (short)Math.Round(input[i0 * frame + c] + (input[i1 * frame + c] - input[i0 * frame + c]) * t);
                }
                if (off > 0) Squeezed++; else Stretched++;
                return;
            }
        }
        if (available < samples.Length)
        {
            Underruns++;
            // Ran dry: keep a little more in hand from now on, so the same late delivery doesn't gap again
            if (LagMs < MaxLagMs)
                LagMs = Math.Min(MaxLagMs, LagMs + 5);
            _primed = false;
            samples.Clear();
            return;
        }
        for (int i = 0; i < samples.Length; i++)
            samples[i] = ring[_read++ % RingSamples];
    }

    /// <summary>
    /// Restart the consumer one lag behind the newest audio (host re-opened the stream). Safe from any thread or
    /// process: it only bumps a counter the consumer checks on its next read.
    /// </summary>
    public void ResetConsumer() => Interlocked.Increment(ref *(int*)(_block + OffResetGen));
}
