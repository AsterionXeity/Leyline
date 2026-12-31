using System.Runtime.InteropServices;

namespace Leyline.Audio;

/// <summary>
/// Adds the recordings of a channel's apps together. Each app is recorded on its own thread; a block goes on once every
/// app has delivered its part of it. An app that stops delivering doesn't hold up the others: after 40 ms they go on
/// without it, until it delivers again. All recordings are 48 kHz stereo float and run on Windows' own audio clock, so
/// they don't drift apart.
/// </summary>
public sealed class AppCaptureMixer(Action<float[], int> onMixed)
{
    private const int MaxWaitSamples = ChannelStripProcessor.EngineSampleRate * 2 * 40 / 1000;

    private sealed class Source
    {
        public float[] Samples = new float[MaxWaitSamples * 2];
        public int Count;
        public bool IsLive;
    }

    private readonly object _lock = new();
    private readonly Dictionary<object, Source> _sources = new();

    /// <summary>A recording has ended: the others no longer wait for it.</summary>
    public void Remove(object recording)
    {
        lock (_lock)
            _sources.Remove(recording);
    }

    /// <summary>Adds what one app's recording delivered. Passes on (samples, frames) mixed blocks, one at a time.</summary>
    public void Write(object recording, ReadOnlySpan<byte> audio)
    {
        var samples = MemoryMarshal.Cast<byte, float>(audio);
        lock (_lock)
        {
            if (!_sources.TryGetValue(recording, out var source))
                _sources[recording] = source = new Source();
            if (source.Samples.Length < source.Count + samples.Length)
                Array.Resize(ref source.Samples, (source.Count + samples.Length) * 2);
            samples.CopyTo(source.Samples.AsSpan(source.Count));
            source.Count += samples.Length;
            source.IsLive = true;

            int ready = int.MaxValue;
            foreach (var s in _sources.Values)
                if (s.IsLive)
                    ready = Math.Min(ready, s.Count);

            if (source.Count - ready > MaxWaitSamples)
            {
                ready = source.Count;
                foreach (var s in _sources.Values)
                    s.IsLive = s.Count >= ready;
            }
            if (ready == 0)
                return;

            var mixed = new float[ready];
            foreach (var s in _sources.Values)
            {
                int count = Math.Min(ready, s.Count);
                for (int i = 0; i < count; i++)
                    mixed[i] += s.Samples[i];
                s.Count -= count;
                Array.Copy(s.Samples, count, s.Samples, 0, s.Count);
            }
            onMixed(mixed, ready / 2);
        }
    }
}
