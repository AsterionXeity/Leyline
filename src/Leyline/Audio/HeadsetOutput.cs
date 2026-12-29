using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Leyline.Audio;

/// <summary>
/// Plays a mix to a device you listen on, without other apps being able to record it. Apps play into Leyline's
/// cables and Leyline plays them again here, so a recording of the whole PC (Discord sharing a full screen) would hold
/// everything twice: an echo of the game, and the people in the call hearing themselves. Discord leaves out only its
/// own playback, not Leyline's copy of it. Otherwise the same as an event-driven shared-mode WasapiOut.
/// </summary>
public sealed class HeadsetOutput(MMDevice device, int latencyMs) : IWavePlayer
{
    // AUDCLNT_STREAMFLAGS_PREVENT_LOOPBACK_CAPTURE: keeps the stream out of process loopback recordings (all of the PC
    // but one program, as Discord makes). A recording of the device itself still has it, so programs that record a
    // virtual device (Steam, VoiceMeeter) keep working. Not in the public SDK headers; measured on Windows 10 19045.
    const uint PreventLoopbackCapture = 0x01000000;
    const uint SharedFlags = (uint)(AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm |
                                    AudioClientStreamFlags.SrcDefaultQuality);

    // AUDCLNT_E_DEVICE_INVALIDATED: the device is gone, or changing its format just now
    const int DeviceInvalidated = unchecked((int)0x88890004);

    AudioClient? _client;
    AudioRenderClient? _render;
    IWaveProvider? _source;
    EventWaitHandle? _event;
    Thread? _thread;
    volatile bool _running;

    public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
    public float Volume { get; set; } = 1f;
    public WaveFormat OutputWaveFormat => _source?.WaveFormat ?? device.AudioClient.MixFormat;

    /// <summary>False when Windows didn't accept the option and the playback can be recorded like any other.</summary>
    public bool IsHiddenFromRecording { get; private set; }

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    /// <summary>The mix, as 32-bit float (Windows converts it to the device's format).</summary>
    public void Init(IWaveProvider waveProvider)
    {
        if (waveProvider.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
            throw new ArgumentException($"HeadsetOutput needs 32-bit float, got {waveProvider.WaveFormat}");

        try
        {
            _client = Open(waveProvider.WaveFormat, SharedFlags | PreventLoopbackCapture);
            IsHiddenFromRecording = true;
        }
        catch (COMException ex) when (ex.HResult != DeviceInvalidated)
        {
            // Hearing the mix matters more than hiding it
            _client = Open(waveProvider.WaveFormat, SharedFlags);
        }

        _event = new EventWaitHandle(false, EventResetMode.AutoReset);
        _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        _render = _client.AudioRenderClient;
        _source = waveProvider;
    }

    AudioClient Open(WaveFormat format, uint flags)
    {
        var client = device.AudioClient;   // a new client each time: one that failed to initialize can't be used again
        try
        {
            client.Initialize(AudioClientShareMode.Shared, (AudioClientStreamFlags)flags, latencyMs * 10_000L, 0, format, Guid.Empty);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Play()
    {
        if (_source == null) throw new InvalidOperationException("Init first");
        if (_running) return;
        _running = true;
        PlaybackState = PlaybackState.Playing;
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "leyline-headset-out" };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _event?.Set();
        if (_thread is { } thread && thread != Thread.CurrentThread)
            thread.Join();
        _thread = null;
    }

    public void Pause() => Stop();

    void Run()
    {
        Exception? error = null;
        try
        {
            int bufferFrames = _client!.BufferSize;
            var buffer = new byte[bufferFrames * _source!.WaveFormat.BlockAlign];
            Fill(buffer, bufferFrames);
            _client.Start();
            while (_running)
            {
                _event!.WaitOne(3 * latencyMs);
                if (!_running) break;
                int free = bufferFrames - _client.CurrentPadding;   // throws once the device is gone
                if (free > 0)
                    Fill(buffer, free);
            }
            _client.Stop();
            _client.Reset();
        }
        catch (Exception ex)
        {
            error = ex;
        }
        _running = false;
        PlaybackState = PlaybackState.Stopped;
        PlaybackStopped?.Invoke(this, new StoppedEventArgs(error));
    }

    void Fill(byte[] buffer, int frames)
    {
        int bytes = frames * _source!.WaveFormat.BlockAlign;
        int read = _source.Read(buffer, 0, bytes);
        if (read < bytes)
            Array.Clear(buffer, read, bytes - read);
        if (Volume != 1f)
        {
            var samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, bytes));
            for (int i = 0; i < samples.Length; i++)
                samples[i] *= Volume;
        }
        IntPtr target = _render!.GetBuffer(frames);
        Marshal.Copy(buffer, 0, target, bytes);
        _render.ReleaseBuffer(frames, AudioClientBufferFlags.None);
    }

    public void Dispose()
    {
        Stop();
        _client?.Dispose();
        _client = null;
        _render = null;
        _event?.Dispose();
        _event = null;
    }
}
