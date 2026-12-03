using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Leyline.VirtualAudio;

/// <summary>
/// Reads a Render cable (what apps play into it) as a recording source for a channel: raises
/// <see cref="DataAvailable"/> with 2 ms of 16-bit 48 kHz stereo audio per block, paced by the clock rather than by
/// a device, so a channel reads its apps' audio straight from the USB stream with no Windows recording endpoint.
/// </summary>
public sealed class CableReader(VirtualCable cable) : IWaveIn
{
    const int BlockMs = 2;

    volatile bool _running;
    Thread? _thread;

    public WaveFormat WaveFormat { get; set; } = new(VirtualCable.Rate, 16, VirtualCable.Channels);

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        if (_running) return;
        cable.ResetConsumer();
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = $"leyline-cable-in {cable.Name}" };
        _thread.Start();
    }

    public void StopRecording()
    {
        _running = false;
        if (_thread is { } thread && thread != Thread.CurrentThread)
            thread.Join();
    }

    void Run()
    {
        var samples = new short[BlockMs * VirtualCable.FramesPerMs * VirtualCable.Channels];
        var bytes = new byte[samples.Length * 2];
        var clock = Stopwatch.StartNew();
        long blocksDone = 0;
        Exception? error = null;
        try
        {
            while (_running)
            {
                // One block per elapsed 2 ms (counting sleeps would fall behind: Sleep(1) often lasts ~2 ms)
                long due = clock.ElapsedMilliseconds / BlockMs;
                for (; blocksDone < due && _running; blocksDone++)
                {
                    cable.Read(samples);
                    MemoryMarshal.AsBytes(samples.AsSpan()).CopyTo(bytes);
                    DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));
                }
                Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    public void Dispose() => StopRecording();
}

/// <summary>
/// Plays a mix into a Capture cable (Stream Mix, Microphone) so apps can record it: pulls 2 ms blocks from the mix
/// at the clock's pace and writes them to the cable as 16-bit stereo. Stands in for a WasapiOut on the mix.
/// </summary>
public sealed class CableOutput(VirtualCable cable) : IWavePlayer
{
    const int BlockMs = 2;

    IWaveProvider? _source;
    volatile bool _running;
    Thread? _thread;

    public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
    public float Volume { get; set; } = 1f;
    public WaveFormat OutputWaveFormat => new(VirtualCable.Rate, 16, VirtualCable.Channels);

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    /// <summary>The mix, as 32-bit float 48 kHz stereo (what Leyline's mixes produce).</summary>
    public void Init(IWaveProvider waveProvider)
    {
        if (waveProvider.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat ||
            waveProvider.WaveFormat.SampleRate != VirtualCable.Rate || waveProvider.WaveFormat.Channels != VirtualCable.Channels)
            throw new ArgumentException($"CableOutput needs 32-bit float {VirtualCable.Rate} Hz stereo, got {waveProvider.WaveFormat}");
        _source = waveProvider;
    }

    public void Play()
    {
        if (_source == null) throw new InvalidOperationException("Init first");
        if (_running) return;
        _running = true;
        PlaybackState = PlaybackState.Playing;
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = $"leyline-cable-out {cable.Name}" };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        if (_thread is { } thread && thread != Thread.CurrentThread)
            thread.Join();
    }

    public void Pause() => Stop();

    void Run()
    {
        int samples = BlockMs * VirtualCable.FramesPerMs * VirtualCable.Channels;
        var floats = new byte[samples * 4];
        var pcm = new short[samples];
        var clock = Stopwatch.StartNew();
        long blocksDone = 0;
        Exception? error = null;
        try
        {
            while (_running)
            {
                long due = clock.ElapsedMilliseconds / BlockMs;
                for (; blocksDone < due && _running; blocksDone++)
                {
                    int read = _source!.Read(floats, 0, floats.Length);
                    if (read < floats.Length)
                        Array.Clear(floats, read, floats.Length - read);
                    var f = MemoryMarshal.Cast<byte, float>(floats.AsSpan());
                    float volume = Volume;
                    for (int i = 0; i < samples; i++)
                        pcm[i] = (short)Math.Clamp(f[i] * volume * 32767f, -32768f, 32767f);
                    cable.Write(pcm);
                }
                Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        PlaybackState = PlaybackState.Stopped;
        PlaybackStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    public void Dispose() => Stop();
}
