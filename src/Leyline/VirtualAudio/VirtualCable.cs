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
/// One virtual cable: a lock-protected ring of 16-bit stereo frames between the side that produces audio and the side
/// that consumes it. The consumer (<see cref="Read"/>) stays <see cref="LagMs"/> behind the producer and records
/// silence while it waits or after it runs out, so a late burst does not gap. 48 kHz only.
/// </summary>
public sealed class VirtualCable(string name, CableDirection direction)
{
    public const int Rate = 48000, Channels = 2, FramesPerMs = Rate / 1000;

    public string Name { get; set; } = name;
    public CableDirection Direction { get; } = direction;

    /// <summary>
    /// Consumer lag behind the producer, in milliseconds (tuned by measurement). Windows sends and fetches 10 ms of
    /// USB audio at a time, so the side facing Windows needs 10 ms plus margin: playback cables get their audio in
    /// 10 ms bursts (15 ms had no dropouts, 10 gapped); recording cables are written in small steady blocks by
    /// Leyline and read 10 ms at once.
    /// </summary>
    public int LagMs { get; set; } = direction == CableDirection.Capture ? 13 : 15;

    public long Underruns { get; private set; }

    readonly short[] _ring = new short[Rate * Channels];   // 1 s
    readonly object _lock = new();
    long _write, _read;
    bool _primed;

    int LagSamples => LagMs * FramesPerMs * Channels;

    /// <summary>Producer side: append interleaved stereo samples.</summary>
    public void Write(ReadOnlySpan<short> samples)
    {
        lock (_lock)
        {
            foreach (short s in samples)
                _ring[_write++ % _ring.Length] = s;
            // Producer ran far ahead of a stalled consumer: drop the backlog so latency cannot grow without bound.
            if (_write - _read > _ring.Length / 2)
            {
                _read = _write - LagSamples;
                _primed = false;
            }
        }
    }

    /// <summary>Consumer side: fill with the lagged stream, or silence while priming or after an underrun.</summary>
    public void Read(Span<short> samples)
    {
        lock (_lock)
        {
            long available = _write - _read;
            if (!_primed)
            {
                if (available < LagSamples) { samples.Clear(); return; }
                _read = _write - LagSamples;   // start one lag behind the newest audio
                _primed = true;
                available = LagSamples;
            }
            if (available < samples.Length)
            {
                Underruns++;
                _primed = false;
                samples.Clear();
                return;
            }
            for (int i = 0; i < samples.Length; i++)
                samples[i] = _ring[_read++ % _ring.Length];
        }
    }

    /// <summary>Restart the consumer one lag behind the newest audio (host re-opened the stream).</summary>
    public void ResetConsumer()
    {
        lock (_lock) { _read = Math.Max(0, _write - LagSamples); _primed = false; }
    }
}
