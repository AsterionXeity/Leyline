using NAudio.Wave;

namespace Leyline.Audio;

/// <summary>
/// Reads a <see cref="BufferedWaveProvider"/> that one thread fills (a capture) while an output drains it, and keeps
/// the audio waiting in it to a few milliseconds. The two sides start at different moments and can run on different
/// clocks (a USB headset against a Leyline cable), so without this the buffer settles at whatever it happened to
/// accumulate, up to its full size, and that stays as delay. Every half second this works out the part of the buffer
/// no read needed in that time (the smallest surplus left after a read, minus a small safety margin) and plays it away
/// gradually: each read takes a few more frames than it gives and resamples them, never more than 2% faster, so there is
/// no jump in the sound (a cut there was heard as static). When the buffer is about to run short the same resampling
/// stretches what is there instead of playing silence.
/// </summary>
public sealed class LowLatencyBufferReader : ISampleProvider
{
    private const double SafetyMs = 5.0;
    private const double WindowMs = 500.0;
    private const int MaxRatePercent = 2;

    private readonly BufferedWaveProvider _buffer;
    private readonly ISampleProvider _samples;
    private readonly int _blockAlign;
    private readonly int _bytesPerSample;
    private readonly int _channels;
    private readonly int _safetyBytes;
    private readonly int _windowSamples;
    private int _minSurplus = int.MaxValue;
    private int _samplesSinceTrim;
    private int _framesToDrop;
    private float[] _scratch = [];

    public LowLatencyBufferReader(BufferedWaveProvider buffer)
    {
        _buffer = buffer;
        _samples = buffer.ToSampleProvider();
        var format = buffer.WaveFormat;
        _blockAlign = format.BlockAlign;
        _bytesPerSample = format.BitsPerSample / 8;
        _channels = format.Channels;
        _safetyBytes = (int)(format.AverageBytesPerSecond * SafetyMs / 1000.0) / _blockAlign * _blockAlign;
        _windowSamples = (int)(format.SampleRate * format.Channels * WindowMs / 1000.0);
    }

    public WaveFormat WaveFormat => _samples.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int surplus = _buffer.BufferedBytes - count * _bytesPerSample;
        if (surplus < _minSurplus)
            _minSurplus = surplus;

        _samplesSinceTrim += count;
        if (_samplesSinceTrim >= _windowSamples)
        {
            int excess = (_minSurplus - _safetyBytes) / _blockAlign;
            _framesToDrop = Math.Max(0, excess);
            _minSurplus = int.MaxValue;
            _samplesSinceTrim = 0;
        }

        int framesOut = count / _channels;
        int available = _buffer.BufferedBytes / _blockAlign;
        int maxChange = Math.Max(1, framesOut * MaxRatePercent / 100);

        int framesIn = framesOut;
        if (_framesToDrop > 0 && available >= framesOut + 1)
            framesIn = framesOut + Math.Min(Math.Min(_framesToDrop, maxChange), available - framesOut);
        else if (available < framesOut && available >= framesOut - maxChange && available > 1)
            framesIn = available;   // about to run short: stretch what is there instead of a gap

        if (framesIn == framesOut || framesOut < 2)
            return _samples.Read(buffer, offset, count);

        int samplesIn = framesIn * _channels;
        if (_scratch.Length < samplesIn)
            _scratch = new float[samplesIn];
        int read = _samples.Read(_scratch, 0, samplesIn);
        if (read < samplesIn)
            Array.Clear(_scratch, read, samplesIn - read);
        if (framesIn > framesOut)
            _framesToDrop -= framesIn - framesOut;

        // Linear resampling of framesIn frames onto framesOut frames
        double step = (framesIn - 1) / (double)(framesOut - 1);
        for (int f = 0; f < framesOut; f++)
        {
            double pos = f * step;
            int i = (int)pos;
            float t = (float)(pos - i);
            int j = Math.Min(i + 1, framesIn - 1);
            for (int c = 0; c < _channels; c++)
            {
                float a = _scratch[i * _channels + c], b = _scratch[j * _channels + c];
                buffer[offset + f * _channels + c] = a + (b - a) * t;
            }
        }
        return count;
    }
}
