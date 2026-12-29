using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Leyline.Models;
using Leyline.Services;
using Leyline.VirtualAudio;

namespace Leyline.Audio;

public sealed class ChannelStripProcessor : IDisposable
{
    public const int EngineSampleRate = 48000;
    public static readonly WaveFormat EngineWaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(EngineSampleRate, 2);

    private readonly BufferedWaveProvider _personalBuffer;
    private readonly BufferedWaveProvider _streamBuffer;
    private readonly BufferedWaveProvider _discordBuffer;
    private readonly BufferedWaveProvider _micRecBuffer;

    private IWaveIn? _captureDevice;
    private readonly List<ProcessLoopbackCapture> _appCaptures = new();
    private readonly object _appCaptureLock = new();
    private object? _appCaptureStart;   // the start in progress or done; null once stopped
    private volatile bool _isRunning;
    private float _smoothedPeakL;
    private float _smoothedPeakR;
    private readonly Func<string, bool> _isMixOutputDevice;

    public ChannelStripModel Model { get; }
    public FxChainProcessor DspProcessor { get; }

    public ISampleProvider MonitorOutput { get; }
    public ISampleProvider StreamOutput { get; }
    public ISampleProvider DiscordOutput { get; }
    public ISampleProvider MicRecOutput { get; }

    // The engine's mixes that play on a device mix's device as well (by its mix ID)
    private readonly Func<string, int[]?> _engineMixesOnDeviceOf;

    public ChannelStripProcessor(ChannelStripModel model, Func<string, bool> isMixOutputDevice, Func<string, int[]?> engineMixesOnDeviceOf)
    {
        _engineMixesOnDeviceOf = engineMixesOnDeviceOf;
        Model = model;
        _isMixOutputDevice = isMixOutputDevice;
        DspProcessor = new FxChainProcessor();

        _personalBuffer = CreateBusBuffer();
        _streamBuffer = CreateBusBuffer();
        _discordBuffer = CreateBusBuffer();
        _micRecBuffer = CreateBusBuffer();

        MonitorOutput = new BusBranchSampleProvider(_personalBuffer, () =>
            (Model.IsInputMuted || !Model.PersonalMix.IsEnabled || Model.PersonalMix.IsMuted)
                ? 0f
                : Model.InputVolume * Model.PersonalMix.Volume);

        StreamOutput = new BusBranchSampleProvider(_streamBuffer, () =>
            (Model.IsInputMuted || !Model.StreamMix.IsEnabled || Model.StreamMix.IsMuted)
                ? 0f
                : Model.InputVolume * Model.StreamMix.Volume);

        DiscordOutput = new BusBranchSampleProvider(_discordBuffer, () =>
            (Model.IsInputMuted || !Model.DiscordMix.IsEnabled || Model.DiscordMix.IsMuted)
                ? 0f
                : Model.InputVolume * Model.DiscordMix.Volume);

        MicRecOutput = new BusBranchSampleProvider(_micRecBuffer, () =>
            (Model.IsInputMuted || !Model.MicRecMix.IsEnabled || Model.MicRecMix.IsMuted)
                ? 0f
                : Model.InputVolume * Model.MicRecMix.Volume);
    }

    // Device mixes (one per extra listening device): this channel's send to each, by mix ID. Replaced, never
    // changed in place: the capture thread reads it.
    private Dictionary<string, (BufferedWaveProvider Buffer, ISampleProvider Output)> _deviceSends = new();

    /// <summary>This channel's send to a device mix (Model.ExtraMixSends[mixId]), created on first use.</summary>
    public ISampleProvider GetDeviceSend(string mixId)
    {
        lock (_deviceSendLock)
        {
            if (_deviceSends.TryGetValue(mixId, out var existing))
                return existing.Output;
            var buffer = CreateBusBuffer();
            var output = new BusBranchSampleProvider(buffer, () =>
                Model.IsInputMuted || !Model.ExtraMixSends.TryGetValue(mixId, out var send) || !send.IsEnabled || send.IsMuted ||
                PlaysThereAlready(mixId)
                    ? 0f
                    : Model.InputVolume * send.Volume);
            _deviceSends = new Dictionary<string, (BufferedWaveProvider, ISampleProvider)>(_deviceSends) { [mixId] = (buffer, output) };
            return output;
        }
    }

    // Through the mix you listen to, on the same device: a second time would only double it
    private bool PlaysThereAlready(string mixId)
    {
        if (_engineMixesOnDeviceOf(mixId) is not { } mixes)
            return false;
        foreach (int index in mixes)
        {
            var send = index switch { 0 => Model.PersonalMix, 1 => Model.StreamMix, 2 => Model.DiscordMix, _ => Model.MicRecMix };
            if (send.IsEnabled && !send.IsMuted)
                return true;
        }
        return false;
    }

    /// <summary>The device mixes this channel sends to (for removing them from their mixers).</summary>
    public IEnumerable<(string MixId, ISampleProvider Output)> DeviceSends =>
        _deviceSends.Select(kv => (kv.Key, kv.Value.Output));

    private readonly object _deviceSendLock = new();

    private static BufferedWaveProvider CreateBusBuffer() => new(EngineWaveFormat)
    {
        BufferDuration = TimeSpan.FromMilliseconds(160),
        DiscardOnBufferOverflow = true,
        ReadFully = true
    };

    public void Start()
    {
        Stop();
        _isRunning = true;
        DspProcessor.Attach(Model.Fx);

        try
        {
            if (Model.SourceType == ChannelSourceType.MicrophoneInput)
            {
                // Strictly hardware/virtual eCapture ONLY; never fallback to default if unselected
                StartStrictMicrophoneCapture();
                return;
            }

            if (!string.IsNullOrWhiteSpace(Model.CableId) && !string.IsNullOrWhiteSpace(Model.DeviceId))
            {
                // Leyline cable: apps are routed to its playback device (once Windows has created it, DeviceId);
                // the channel reads what they play straight from the cable.
                if (!string.IsNullOrWhiteSpace(Model.DeviceId))
                    RouteAssignedAppsToVirtualDevice(Model.DeviceId);
                StartCableCapture();
            }
            else if (!string.IsNullOrWhiteSpace(Model.DeviceId))
            {
                // Other virtual devices: loopback-capture the playback endpoint
                RouteAssignedAppsToVirtualDevice(Model.DeviceId);
                StartVirtualBusLoopbackCapture();
            }

            // A channel with a Leyline cable only ever reads the cable. While the cable's device isn't there (Leyline
            // just started, or the device is switched off) its apps play somewhere else, often on another channel's
            // cable: recording them as well would play them twice. The channel restarts once the device appears.
            if (!string.IsNullOrWhiteSpace(Model.CableId))
            {
                if (string.IsNullOrWhiteSpace(Model.DeviceId))
                    Model.StatusText = "Waiting for Leyline's audio devices";
                return;
            }

            // Fallback path: If no virtual playback device is assigned/active on this channel, use per-process loopback
            // capture. Not when a mix plays on the channel's device: its apps are heard there already.
            if (_captureDevice == null && !_isMixOutputDevice(Model.DeviceId))
            {
                StartAssignedAppCaptures();
            }
        }
        catch (Exception ex)
        {
            Model.StatusText = $"Error: {ex.Message}";
        }
    }

    private void StartStrictMicrophoneCapture()
    {
        if (string.IsNullOrWhiteSpace(Model.DeviceId))
        {
            Model.DeviceName = "None";
            Model.StatusText = "Unselected";
            return;
        }

        using var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        try { device = enumerator.GetDevice(Model.DeviceId); } catch { }

        // STRICT FILTER: Must be an active Capture (eCapture) device, never a Render (output) device!
        if (device == null || device.State != DeviceState.Active || device.DataFlow != DataFlow.Capture)
        {
            Model.DeviceId = string.Empty;
            Model.DeviceName = "None";
            Model.StatusText = "No Input Selected";
            return;
        }

        // Leyline's own recording devices (Stream Mix, Microphone, Discord Record) carry its mixes: as an input they
        // would send a mix back into the mixes, and people in a call could hear themselves
        if (device.FriendlyName.Contains(LeylineDriverService.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            Model.DeviceId = string.Empty;
            Model.DeviceName = "None";
            Model.StatusText = "Leyline's own devices can't be an input";
            return;
        }

        Model.DeviceName = device.FriendlyName;
        var cap = new WasapiCapture(device, true, 20);
        cap.DataAvailable += OnCaptureDataAvailable;
        cap.RecordingStopped += OnCaptureStopped;
        _captureDevice = cap;
        cap.StartRecording();
        Model.StatusText = "Live Input";
    }

    private void StartCableCapture()
    {
        // A cable that a mix is playing into (Stream Mix / Microphone) would feed that mix back into itself.
        if (_isMixOutputDevice(Model.DeviceId))
        {
            Model.StatusText = "Skipped (Mix Output Cable)";
            return;
        }

        var cable = LeylineCableService.GetCable(Model.CableId);
        if (cable == null)
        {
            Model.StatusText = "Cable not available";
            return;
        }

        Model.DeviceName = $"{LeylineCableService.Find(Model.CableId)?.DisplayName ?? Model.CableId} ({LeylineDriverService.DeviceName})";

        var reader = new CableReader(cable);
        reader.DataAvailable += OnCaptureDataAvailable;
        reader.RecordingStopped += OnCaptureStopped;
        _captureDevice = reader;
        reader.StartRecording();
        Model.StatusText = string.IsNullOrWhiteSpace(Model.DeviceId) ? "Waiting for Leyline's audio devices" : "Routing Active";
    }

    private void StartVirtualBusLoopbackCapture()
    {
        if (string.IsNullOrWhiteSpace(Model.DeviceId))
            return;

        // Prevent loopback feedback: NEVER loopback-capture a device a mix is playing to (Monitor or Stream output)!
        if (_isMixOutputDevice(Model.DeviceId))
        {
            Model.StatusText = "Skipped (Mix Output Device)";
            return;
        }

        using var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        try { device = enumerator.GetDevice(Model.DeviceId); } catch { }

        if (device == null || device.State != DeviceState.Active || device.DataFlow != DataFlow.Render)
        {
            Model.StatusText = "Unselected";
            return;
        }

        // Never use Elgato Virtual Audio endpoints
        if (device.FriendlyName.Contains("Elgato", StringComparison.OrdinalIgnoreCase))
        {
            Model.DeviceId = string.Empty;
            Model.DeviceName = "None";
            return;
        }

        Model.DeviceName = device.FriendlyName;
        var loop = new WasapiLoopbackCapture(device);
        loop.DataAvailable += OnCaptureDataAvailable;
        loop.RecordingStopped += OnCaptureStopped;
        _captureDevice = loop;
        loop.StartRecording();
        Model.StatusText = "Routing Active";
    }

    private void RouteAssignedAppsToVirtualDevice(string virtualDeviceId)
    {
        if (string.IsNullOrWhiteSpace(virtualDeviceId))
            return;

        if (Model.TargetProcessId != 0)
        {
            PolicyConfigClient.SetApplicationOutputEndpoint(Model.TargetProcessId, virtualDeviceId);
        }

        foreach (var app in Model.AssignedApps)
        {
            try
            {
                string cleanName = app.ProcessName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
                var procs = Process.GetProcessesByName(cleanName);
                bool anyRunning = false;
                foreach (var p in procs)
                {
                    if (!p.HasExited)
                    {
                        anyRunning = true;
                        app.ActiveProcessId = (uint)p.Id;
                        PolicyConfigClient.SetApplicationOutputEndpoint((uint)p.Id, virtualDeviceId);
                    }
                }
                app.IsAvailable = anyRunning;
                if (!anyRunning)
                    app.ActiveProcessId = 0;
            }
            catch
            {
                app.IsAvailable = false;
            }
        }
    }

    private void StartAssignedAppCaptures()
    {
        var pids = new HashSet<uint>();

        if (Model.TargetProcessId != 0)
            pids.Add(Model.TargetProcessId);

        foreach (var app in Model.AssignedApps)
        {
            try
            {
                string cleanName = app.ProcessName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
                var procs = Process.GetProcessesByName(cleanName);
                var running = procs.FirstOrDefault(p => !p.HasExited);
                if (running != null)
                {
                    app.IsAvailable = true;
                    app.ActiveProcessId = (uint)running.Id;
                    pids.Add((uint)running.Id);
                }
                else
                {
                    app.IsAvailable = false;
                    app.ActiveProcessId = 0;
                }
            }
            catch
            {
                app.IsAvailable = false;
            }
        }

        if (pids.Count == 0)
        {
            Model.StatusText = "Idle (No Device / Active App)";
            return;
        }

        // In the background: Windows' audio service can take seconds to say where the apps play, and channels are
        // started on the window's thread
        var start = new object();
        lock (_appCaptureLock)
            _appCaptureStart = start;
        Task.Run(() => StartAppCaptures(pids, start));
    }

    private void StartAppCaptures(HashSet<uint> pids, object start)
    {
        // An app that plays into one of Leyline's cables is already on that cable's channel: recorded here as well,
        // it would be in the mixes twice. So would an app that another recorded one started.
        pids.ExceptWith(AppsPlayingIntoLeylineCables(pids));
        var toRecord = ProcessTree.WithoutDescendants(pids);

        lock (_appCaptureLock)
        {
            if (_appCaptureStart != start)
                return;   // stopped in the meantime

            Model.StatusText = toRecord.Count == 0 ? "Already plays through another channel" : $"Capturing {toRecord.Count} app(s)";
            var mixer = new AppCaptureMixer((samples, frames) =>
            {
                if (_isRunning)
                    ProcessAndDispatchStereo(samples, frames);
            });
            foreach (uint pid in toRecord)
            {
                var procCap = new ProcessLoopbackCapture(pid, string.Empty);
                procCap.DataAvailable += (_, e) => mixer.Write(procCap, e.Buffer.AsSpan(0, e.BytesRecorded));
                procCap.RecordingStopped += OnAppCaptureStopped;
                _appCaptures.Add(procCap);
                procCap.StartRecording();
            }
        }
    }

    /// <summary>
    /// The apps that play into a Leyline cable: one of the app's programs has a sound session there, or it has none
    /// anywhere yet and Windows' default device, where it will play, is a Leyline cable.
    /// </summary>
    private static List<uint> AppsPlayingIntoLeylineCables(IReadOnlyCollection<uint> pids)
    {
        static bool IsLeyline(MMDevice device) =>
            device.FriendlyName.Contains(LeylineDriverService.DeviceName, StringComparison.OrdinalIgnoreCase);

        try
        {
            // By name, as a browser plays from a different process than the one recorded (its whole tree is)
            var apps = pids.Select(ProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var onCable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var elsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var here = new List<string>();
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (session.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired)
                            here.Add(ProcessName(session.GetProcessID));
                    }
                    here.RemoveAll(name => !apps.Contains(name));
                    if (here.Count > 0)   // reading a device's name is the slow part (35 to 85 ms each)
                        (IsLeyline(device) ? onCable : elsewhere).UnionWith(here);
                }
            }

            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            bool defaultIsCable = IsLeyline(defaultDevice);
            return pids.Where(pid => ProcessName(pid) is var name &&
                                     (onCable.Contains(name) || (defaultIsCable && !elsewhere.Contains(name)))).ToList();
        }
        catch
        {
            return pids.ToList();   // can't tell: a silent channel is better than doubled sound
        }
    }

    private static string ProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return $"closed process {pid}";
        }
    }

    private void OnAppCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (!_isRunning || e.Exception == null)
            return;
        Model.StatusText = "Couldn't record an app";
        LeylineDriverService.Log($"channel {Model.Name}: recording an app failed: {e.Exception.Message}");
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isRunning || e.BytesRecorded <= 0)
            return;

        WaveFormat srcFmt = (sender as IWaveIn)?.WaveFormat ?? EngineWaveFormat;
        float[] stereo48k = ConvertToStereo48kFloat(e.Buffer, e.BytesRecorded, srcFmt, out int outFrames);
        if (outFrames > 0)
        {
            ProcessAndDispatchStereo(stereo48k, outFrames);
        }
    }

    private void ProcessAndDispatchStereo(float[] stereoBuffer, int sampleFrames)
    {
        Span<float> span = stereoBuffer.AsSpan(0, sampleFrames * 2);

        DspProcessor.ProcessStereoInterleaved(
            span,
            sampleFrames,
            Model.InputGainDb,
            out float peakL,
            out float peakR);

        _smoothedPeakL = Math.Max(peakL, _smoothedPeakL * 0.85f);
        _smoothedPeakR = Math.Max(peakR, _smoothedPeakR * 0.85f);

        if (Model.IsInputMuted)
        {
            _personalBuffer.ClearBuffer();
            _streamBuffer.ClearBuffer();
            _discordBuffer.ClearBuffer();
            _micRecBuffer.ClearBuffer();
            foreach (var send in _deviceSends.Values)
                send.Buffer.ClearBuffer();
            return;
        }

        byte[] byteBytes = MemoryMarshal.AsBytes(span).ToArray();

        // Strictly gate each mix buffer so muted/disabled mixes receive ZERO samples (eliminates mix bleed completely)
        if (Model.PersonalMix.IsEnabled && !Model.PersonalMix.IsMuted)
            _personalBuffer.AddSamples(byteBytes, 0, byteBytes.Length);
        else
            _personalBuffer.ClearBuffer();

        if (Model.StreamMix.IsEnabled && !Model.StreamMix.IsMuted)
            _streamBuffer.AddSamples(byteBytes, 0, byteBytes.Length);
        else
            _streamBuffer.ClearBuffer();

        if (Model.DiscordMix.IsEnabled && !Model.DiscordMix.IsMuted)
            _discordBuffer.AddSamples(byteBytes, 0, byteBytes.Length);
        else
            _discordBuffer.ClearBuffer();

        if (Model.MicRecMix.IsEnabled && !Model.MicRecMix.IsMuted)
            _micRecBuffer.AddSamples(byteBytes, 0, byteBytes.Length);
        else
            _micRecBuffer.ClearBuffer();

        foreach (var (mixId, send) in _deviceSends)
        {
            if (Model.ExtraMixSends.TryGetValue(mixId, out var state) && state.IsEnabled && !state.IsMuted)
                send.Buffer.AddSamples(byteBytes, 0, byteBytes.Length);
            else
                send.Buffer.ClearBuffer();
        }
    }

    public void DecayAndPublishMeters(float decay)
    {
        _smoothedPeakL *= decay;
        _smoothedPeakR *= decay;
        if (_smoothedPeakL < 0.0005f) _smoothedPeakL = 0f;
        if (_smoothedPeakR < 0.0005f) _smoothedPeakR = 0f;

        Model.PeakLeft = Model.IsInputMuted ? 0f : _smoothedPeakL * Model.InputVolume;
        Model.PeakRight = Model.IsInputMuted ? 0f : _smoothedPeakR * Model.InputVolume;
    }

    private static float[] ConvertToStereo48kFloat(byte[] rawBuffer, int bytesRecorded, WaveFormat fmt, out int outFrames)
    {
        int channels = Math.Max(1, fmt.Channels);
        int bits = fmt.BitsPerSample;
        int bytesPerSample = Math.Max(2, bits / 8);
        int frameSize = bytesPerSample * channels;
        int inFrames = bytesRecorded / frameSize;

        if (inFrames <= 0)
        {
            outFrames = 0;
            return [];
        }

        float[] inStereo = new float[inFrames * 2];
        Guid ieeeFloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt is WaveFormatExtensible ext && ext.SubFormat == ieeeFloatSubtype);

        for (int f = 0; f < inFrames; f++)
        {
            int frameOffset = f * frameSize;
            float left = ReadSampleAsFloat(rawBuffer, frameOffset, bits, isFloat);
            float right = channels >= 2
                ? ReadSampleAsFloat(rawBuffer, frameOffset + bytesPerSample, bits, isFloat)
                : left;

            inStereo[f * 2] = left;
            inStereo[f * 2 + 1] = right;
        }

        if (fmt.SampleRate == EngineSampleRate)
        {
            outFrames = inFrames;
            return inStereo;
        }

        double ratio = (double)EngineSampleRate / fmt.SampleRate;
        outFrames = Math.Max(1, (int)Math.Round(inFrames * ratio));
        float[] resampled = new float[outFrames * 2];

        for (int o = 0; o < outFrames; o++)
        {
            double srcPos = o / ratio;
            int idx0 = Math.Clamp((int)srcPos, 0, inFrames - 1);
            int idx1 = Math.Min(idx0 + 1, inFrames - 1);
            float frac = (float)(srcPos - idx0);

            resampled[o * 2] = inStereo[idx0 * 2] * (1f - frac) + inStereo[idx1 * 2] * frac;
            resampled[o * 2 + 1] = inStereo[idx0 * 2 + 1] * (1f - frac) + inStereo[idx1 * 2 + 1] * frac;
        }

        return resampled;
    }

    private static float ReadSampleAsFloat(byte[] buffer, int offset, int bits, bool isFloat)
    {
        if (offset + (bits / 8) > buffer.Length) return 0f;
        if (isFloat && bits == 32) return BitConverter.ToSingle(buffer, offset);
        if (bits == 16) return BitConverter.ToInt16(buffer, offset) / 32768f;
        if (bits == 24)
        {
            int s24 = (buffer[offset] | (buffer[offset + 1] << 8) | ((sbyte)buffer[offset + 2] << 16));
            return s24 / 8388608f;
        }
        if (bits == 32) return BitConverter.ToInt32(buffer, offset) / 2147483648f;
        return 0f;
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (_isRunning && e.Exception != null)
        {
            Model.StatusText = "Device Disconnected";
        }
    }

    public void Stop()
    {
        _isRunning = false;

        if (_captureDevice != null)
        {
            try
            {
                _captureDevice.DataAvailable -= OnCaptureDataAvailable;
                _captureDevice.RecordingStopped -= OnCaptureStopped;
                _captureDevice.StopRecording();
                _captureDevice.Dispose();
            }
            catch { }
            _captureDevice = null;
        }

        ProcessLoopbackCapture[] appCaptures;
        lock (_appCaptureLock)
        {
            _appCaptureStart = null;
            appCaptures = _appCaptures.ToArray();
            _appCaptures.Clear();
        }
        // Not waited for: one that Windows is still setting up can't stop until that is done. What they still deliver
        // is dropped (_isRunning).
        foreach (var appCap in appCaptures)
        {
            appCap.RecordingStopped -= OnAppCaptureStopped;
            Task.Run(appCap.Dispose);
        }

        _personalBuffer.ClearBuffer();
        _streamBuffer.ClearBuffer();
        _discordBuffer.ClearBuffer();
        _micRecBuffer.ClearBuffer();
    }

    public void Dispose()
    {
        Stop();
        DspProcessor.Dispose();
    }

    private sealed class BusBranchSampleProvider : ISampleProvider
    {
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _source;
        private readonly Func<float> _gainProvider;

        public WaveFormat WaveFormat => _source.WaveFormat;

        public BusBranchSampleProvider(BufferedWaveProvider buffer, Func<float> gainProvider)
        {
            _buffer = buffer;
            _source = new LowLatencyBufferReader(buffer);
            _gainProvider = gainProvider;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            float gain = _gainProvider();
            if (gain <= 0.00001f)
            {
                // Drain buffer and output strict 0.0f silence so muted channels never bleed
                _buffer.ClearBuffer();
                Array.Clear(buffer, offset, count);
                return count;
            }

            int read = _source.Read(buffer, offset, count);
            if (MathF.Abs(gain - 1.0f) > 0.0001f)
            {
                for (int i = 0; i < read; i++)
                {
                    buffer[offset + i] *= gain;
                }
            }
            return read;
        }
    }
}
