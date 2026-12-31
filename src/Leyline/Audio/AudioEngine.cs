using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Leyline.Models;
using Leyline.Services;
using Leyline.VirtualAudio;

namespace Leyline.Audio;

public sealed class AudioEngine : IDisposable
{
    public const int SampleRate = ChannelStripProcessor.EngineSampleRate;
    public static readonly WaveFormat Format = ChannelStripProcessor.EngineWaveFormat;

    private readonly object _engineLock = new();
    // Shared-mode output buffer for the monitor, Stream Mix and Mic Rec outputs. Measured Browser cable -> Stream Mix
    // cable, 10, 15 and 20 ms gave the same end-to-end latency (Windows mixes in 10 ms periods), so this keeps the
    // most headroom for effect chains. LowLatencyBufferReader keeps the per-mix buffers in front of it near empty.
    private const int OutputLatencyMs = 20;

    private readonly List<ChannelStripProcessor> _channels = new();

    private readonly MixingSampleProvider _personalMixer;
    private readonly MixingSampleProvider _streamMixer;
    private readonly MixingSampleProvider _discordMixer;
    private readonly MixingSampleProvider _micRecMixer;

    private readonly MasterBusSampleProvider _personalMasterProvider;
    private readonly MasterBusSampleProvider _streamMasterProvider;
    private readonly MasterBusSampleProvider _discordMasterProvider;
    private readonly MasterBusSampleProvider _micRecMasterProvider;

    private IWavePlayer? _monitorOut;
    private IWavePlayer? _streamOut;     // a Windows device, or a Leyline cable (CableOutput)
    private IWavePlayer? _micRecOut;
    private IWavePlayer? _discordOut;    // Leyline's "Discord Record" cable (OBS can record the Discord Record Mix)

    // The monitor's copy of the mix it plays, when that mix already has its own output (see GetMonitorSource)
    private (MasterBusSampleProvider Mix, BufferedWaveProvider Tap)? _monitorTap;

    // Extra devices each mix also plays to (index as _listeningMixIndex), and the outputs playing them
    private readonly List<string>[] _extraOutputIds = [new(), new(), new(), new()];
    private readonly List<ExtraOutput> _extraOutputs = new();

    private sealed record ExtraOutput(int Mix, string DeviceId, IWavePlayer Output, BufferedWaveProvider? Tap);

    /// <summary>A mix of its own for one listening device (the setup's "where do you hear each" columns).</summary>
    public sealed record DeviceMixSpec(string MixId, string DeviceId, Func<float> Volume);

    private sealed class DeviceMix(DeviceMixSpec spec, MixingSampleProvider mixer, MasterBusSampleProvider master)
    {
        public DeviceMixSpec Spec { get; } = spec;
        public MixingSampleProvider Mixer { get; } = mixer;

        /// <summary>What the output plays: the mixer with the mix's volume and limiter.</summary>
        public MasterBusSampleProvider Master { get; } = master;

        public IWavePlayer? Output { get; private set; }

        public void Open()
        {
            try { Output?.Stop(); Output?.Dispose(); } catch { }
            Output = CreateMixOutput(Spec.DeviceId, Master);
        }
    }

    // Device mixes whose device the engine's own mixes play on as well, and which of those (index as
    // _listeningMixIndex). Replaced, never changed in place: the playback threads read it.
    private volatile Dictionary<string, int[]> _sharedDevices = new();

    private readonly List<DeviceMix> _deviceMixes = new();

    // The device mixes' masters by mix id, for their meters. Replaced, never changed in place: the UI thread reads it
    // without the engine's lock.
    private volatile Dictionary<string, MasterBusSampleProvider> _deviceMixMasters = new();
    private string _currentMonitorDeviceId = string.Empty;
    private string _currentStreamDeviceId = string.Empty;
    private string _requestedStreamDeviceId = string.Empty;  // user's Stream output choice ("" = none)
    private string _streamCableDeviceId = string.Empty;      // Leyline "Stream Mix" cable: default Stream output
    private string _currentMicRecDeviceId = string.Empty;    // Leyline "Microphone" cable
    private string _currentDiscordDeviceId = string.Empty;   // Leyline "Discord Record" cable
    private int _listeningMixIndex; // 0: Personal Mix, 1: Stream Mix, 2: Discord Record Mix, 3: Mic Rec Mix

    private WaveFileWriter? _streamRecorder;
    private readonly object _recordLock = new();

    public FxChainProcessor MonitorMasterDsp { get; }
    public FxChainProcessor StreamMasterDsp { get; }

    /// <summary>Points the two master buses at their effect chains. Call on the UI thread.</summary>
    public void AttachMasterFx(FxChainModel monitor, FxChainModel stream)
    {
        MonitorMasterDsp.Attach(monitor);
        StreamMasterDsp.Attach(stream);
    }

    public float MonitorMasterVolume { get; set; } = 0.95f;
    public float StreamMasterVolume { get; set; } = 0.95f;
    public bool IsMonitorMasterMuted { get; set; }
    public bool IsStreamMasterMuted { get; set; }

    public float MonitorPeakLeft => _personalMasterProvider.SmoothedPeakLeft;
    public float MonitorPeakRight => _personalMasterProvider.SmoothedPeakRight;
    public float StreamPeakLeft => _streamMasterProvider.SmoothedPeakLeft;
    public float StreamPeakRight => _streamMasterProvider.SmoothedPeakRight;

    /// <summary>The level a device mix plays at, after its volume (0 when it has no output).</summary>
    public float DeviceMixPeak(string mixId) => _deviceMixMasters.TryGetValue(mixId, out var master)
        ? Math.Max(master.SmoothedPeakLeft, master.SmoothedPeakRight)
        : 0f;

    public bool IsRecordingStream { get; private set; }
    public string ActiveRecordingPath { get; private set; } = string.Empty;

    public AudioEngine()
    {
        // Until AttachMasterFx, both masters run the -1 dB limiter the old default chain had.
        MonitorMasterDsp = FxChainProcessor.WithSafetyLimiter();
        StreamMasterDsp = FxChainProcessor.WithSafetyLimiter();

        _personalMixer = new MixingSampleProvider(Format) { ReadFully = true };
        _streamMixer = new MixingSampleProvider(Format) { ReadFully = true };
        _discordMixer = new MixingSampleProvider(Format) { ReadFully = true };
        _micRecMixer = new MixingSampleProvider(Format) { ReadFully = true };

        _personalMasterProvider = new MasterBusSampleProvider(
            _personalMixer,
            MonitorMasterDsp,
            () => IsMonitorMasterMuted ? 0f : MonitorMasterVolume,
            null);

        _streamMasterProvider = new MasterBusSampleProvider(
            _streamMixer,
            StreamMasterDsp,
            () => IsStreamMasterMuted ? 0f : StreamMasterVolume,
            WriteRecordedStreamSamples);

        _discordMasterProvider = new MasterBusSampleProvider(
            _discordMixer,
            FxChainProcessor.WithSafetyLimiter(),
            () => 1.0f,
            null);

        _micRecMasterProvider = new MasterBusSampleProvider(
            _micRecMixer,
            FxChainProcessor.WithSafetyLimiter(),
            () => 1.0f,
            null);
    }

    /// <summary>
    /// Enumerates audio endpoints while strictly excluding Elgato Virtual Audio drivers.
    /// </summary>
    public static List<AudioDeviceInfo> EnumerateDevices()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string defaultCaptureId = string.Empty;
            string defaultRenderId = string.Empty;

            try { defaultCaptureId = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID; } catch { }
            try { defaultRenderId = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }

            // The physical devices with inputs, and whether those are all microphones (disabled and unplugged ones too)
            var microphones = new Dictionary<Guid, bool>();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active | DeviceState.Disabled | DeviceState.Unplugged))
            {
                if (PhysicalDeviceOf(dev) is { } recorder)
                    microphones[recorder] = FormFactorOf(dev) == 4 && microphones.GetValueOrDefault(recorder, true);
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                // Strictly exclude Elgato drivers as requested
                if (dev.FriendlyName.Contains("Elgato", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isVirt = IsVirtualEndpointName(dev.FriendlyName);
                list.Add(new AudioDeviceInfo
                {
                    Id = dev.ID,
                    Name = dev.FriendlyName,
                    Kind = AudioEndpointKind.CaptureInput,
                    IsDefault = dev.ID == defaultCaptureId,
                    IsVirtual = isVirt
                });
            }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                // Strictly exclude Elgato drivers as requested
                if (dev.FriendlyName.Contains("Elgato", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isVirt = IsVirtualEndpointName(dev.FriendlyName);
                list.Add(new AudioDeviceInfo
                {
                    Id = dev.ID,
                    Name = dev.FriendlyName,
                    Kind = isVirt ? AudioEndpointKind.VirtualEndpoint : AudioEndpointKind.RenderOutput,
                    IsDefault = dev.ID == defaultRenderId,
                    IsVirtual = isVirt,
                    ListenKind = ListenKindOf(dev, dev.FriendlyName),
                    IsMicrophoneJack = PhysicalDeviceOf(dev) is { } player && microphones.GetValueOrDefault(player) && !IsSoundAdapterName(dev.FriendlyName)
                });
            }
        }
        catch
        {
        }
        return list;
    }

    // PKEY_AudioEndpoint_FormFactor: what Windows takes the device for (1 is speakers, 3 headphones, 4 a microphone,
    // 5 a headset)
    private static readonly PropertyKey FormFactor = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    private static int FormFactorOf(MMDevice device)
    {
        try
        {
            if (device.Properties.Contains(FormFactor))
                return Convert.ToInt32(device.Properties[FormFactor].Value);
        }
        catch { }
        return -1;
    }

    // PKEY_Device_ContainerId: the same for everything in one physical device
    private static readonly PropertyKey ContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
    private static readonly Guid ThisPc = new("00000000-0000-0000-ffff-ffffffffffff");

    // A USB sound adapter has a microphone input as well, but speakers may well be plugged into it. They are called
    // "USB Audio Device", "USB PnP Sound Device", "USB Audio CODEC"; a microphone goes by its own name.
    private static bool IsSoundAdapterName(string name) =>
        name.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Sound", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("DAC", StringComparison.OrdinalIgnoreCase);

    /// <summary>The device an endpoint is part of; null for what is built into the PC (and virtual devices).</summary>
    private static Guid? PhysicalDeviceOf(MMDevice device)
    {
        try
        {
            if (device.Properties.Contains(ContainerId) && device.Properties[ContainerId].Value is Guid id && id != Guid.Empty && id != ThisPc)
                return id;
        }
        catch { }
        return null;
    }

    private static ListenKind ListenKindOf(MMDevice device, string name)
    {
        int form = FormFactorOf(device);
        // The name first: many USB headsets tell Windows they are speakers
        return ListenKindOf(name) is var byName and not ListenKind.Other ? byName
            : form is 3 or 5 ? ListenKind.Headphones
            : form == 1 ? ListenKind.Speakers
            : ListenKind.Other;
    }

    /// <summary>What a device's name says it is ("Headphones (Arctis Nova Pro)").</summary>
    public static ListenKind ListenKindOf(string name)
    {
        bool Says(string word) => name.Contains(word, StringComparison.OrdinalIgnoreCase);
        return Says("Headphone") || Says("Headset") || Says("Earphone") || Says("Earbud") || Says("AirPods") ? ListenKind.Headphones
            : name.StartsWith("Speaker", StringComparison.OrdinalIgnoreCase) ? ListenKind.Speakers
            : ListenKind.Other;
    }

    public static bool IsVirtualEndpointName(string friendlyName)
    {
        return friendlyName.Contains("Leyline", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase);
    }

    public void SetListeningMixIndex(int mixIndex)
    {
        lock (_engineLock)
        {
            _listeningMixIndex = Math.Clamp(mixIndex, 0, 3);
            SetMonitorOutputDevice(_currentMonitorDeviceId);
        }
    }

    /// <summary>
    /// Connects the user's selected Monitoring Output Device STRICTLY to the selected Listening Mix.
    /// If deviceId is empty ("None"), monitoring is completely turned off (never auto-selects a default device).
    /// </summary>
    public void SetMonitorOutputDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            string previousId = _currentMonitorDeviceId;
            _currentMonitorDeviceId = deviceId ?? string.Empty;
            RebuildMonitorAndExtraOutputs();
            RestartChannelsOnDevices(previousId, _currentMonitorDeviceId);
        }
    }

    /// <summary>
    /// Opens everything that plays on a device again: a change of its format in Windows ends those streams. Windows can
    /// need a moment before it lets a stream open again, so check <see cref="OutputsRun"/> a little later. Slow: not
    /// for the UI thread. Channels that record from the device: <see cref="RestartChannelsOn"/>.
    /// </summary>
    public void ReopenOutputs(string deviceId, string monitorDeviceId)
    {
        lock (_engineLock)
        {
            bool Same(string id) => deviceId.Equals(id, StringComparison.OrdinalIgnoreCase);
            // Still held by another program: leave the other devices playing instead of rebuilding them for nothing
            if (Same(monitorDeviceId) && _monitorOut == null && !CanOpen(deviceId))
                return;
            _currentMonitorDeviceId = monitorDeviceId;
            try
            {
                // First: whether the others read the Stream Mix or a copy of it depends on this one being open
                bool isStream = Same(_currentStreamDeviceId);
                if (isStream)
                    ApplyStreamOutputDevice(_currentStreamDeviceId);
                if (isStream || Same(monitorDeviceId) || _extraOutputIds.Any(ids => ids.Any(Same)))
                    RebuildMonitorAndExtraOutputs();
            }
            finally
            {
                // A device that didn't open is forgotten; this one is only busy
                _currentMonitorDeviceId = monitorDeviceId;
            }
            foreach (var mix in _deviceMixes.Where(m => Same(m.Spec.DeviceId)))
                mix.Open();
        }
    }

    private static bool CanOpen(string deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(deviceId);
            if (device.State != DeviceState.Active)
                return false;
            using var client = device.AudioClient;
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.None, OutputLatencyMs * 10_000L, 0, client.MixFormat, Guid.Empty);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // When to try a stopped output again: another program can hold its device, so less and less often
    private readonly Dictionary<string, (long NotBefore, long Wait)> _retries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts the outputs besides the listening device that have stopped or never opened (unplugged and back, format
    /// changed in Windows, held by another program). The ones that play are left alone. Slow: not for the UI thread.
    /// </summary>
    public void ReopenStoppedOutputs()
    {
        lock (_engineLock)
        {
            var stoppedMixes = _deviceMixes.Where(m => !Plays(m.Output)).ToList();
            var stoppedExtras = new List<(int Mix, string DeviceId)>();
            for (int mix = 0; mix < _extraOutputIds.Length; mix++)
            {
                foreach (string id in _extraOutputIds[mix])
                {
                    bool onMonitor = _listeningMixIndex == mix && id.Equals(_currentMonitorDeviceId, StringComparison.OrdinalIgnoreCase);
                    if (!onMonitor && !_extraOutputs.Any(o => o.Mix == mix && o.DeviceId.Equals(id, StringComparison.OrdinalIgnoreCase) && Plays(o.Output)))
                        stoppedExtras.Add((mix, id));
                }
            }
            bool streamStopped = !string.IsNullOrWhiteSpace(_currentStreamDeviceId) && !Plays(_streamOut) &&
                                 !_currentStreamDeviceId.Equals(_currentMonitorDeviceId, StringComparison.OrdinalIgnoreCase) &&
                                 !LeylineCableService.TryGetCable(_currentStreamDeviceId, out _);
            if (stoppedMixes.Count == 0 && stoppedExtras.Count == 0 && !streamStopped)
            {
                _retries.Clear();
                return;
            }

            using var enumerator = new MMDeviceEnumerator();
            bool Due(string key, string deviceId)
            {
                try
                {
                    using var device = enumerator.GetDevice(deviceId);
                    if (device.State == DeviceState.Active)
                        return !_retries.TryGetValue(key, out var retry) || Environment.TickCount64 >= retry.NotBefore;
                }
                catch { }
                _retries.Remove(key);   // unplugged: try at once when it's back
                return false;
            }
            void Tried(string key, bool plays)
            {
                if (plays)
                {
                    _retries.Remove(key);
                    return;
                }
                long wait = _retries.TryGetValue(key, out var last) ? Math.Min(60_000, last.Wait * 2) : 4_000;
                _retries[key] = (Environment.TickCount64 + wait, wait);
            }

            // A Stream output of your choice (Leyline's own cable looks after itself)
            if (streamStopped)
            {
                string key = "stream" + _currentStreamDeviceId;
                bool hadOutput = _streamOut != null;
                if (Due(key, _currentStreamDeviceId))
                {
                    ApplyStreamOutputDevice(_currentStreamDeviceId);
                    Tried(key, Plays(_streamOut));
                }
                else if (hadOutput)
                {
                    try { _streamOut?.Stop(); _streamOut?.Dispose(); } catch { }
                    _streamOut = null;
                }
                // Only when it started or gave up reading the mix: the others then change to a copy, or read it themselves
                if (hadOutput || _streamOut != null)
                    RefreshMonitorSourceIfListeningTo(1);
            }

            foreach (var mix in stoppedMixes)
            {
                string key = mix.Spec.MixId + mix.Spec.DeviceId;
                if (!Due(key, mix.Spec.DeviceId))
                    continue;
                mix.Open();
                Tried(key, Plays(mix.Output));
            }

            foreach (var group in stoppedExtras.GroupBy(e => e.Mix))
            {
                int mix = group.Key;
                var ended = _extraOutputs.Where(o => o.Mix == mix && !Plays(o.Output)).ToList();
                bool readerEnded = ended.Any(o => o.Tap == null);
                foreach (var output in ended)
                    CloseExtraOutput(output);
                if (readerEnded)
                {
                    // It read the mix and the others play copies of what it read: the first of them takes over
                    var others = _extraOutputs.Where(o => o.Mix == mix).ToList();
                    foreach (var output in others)
                        CloseExtraOutput(output);
                    foreach (var output in others)
                        OpenExtraOutput(mix, output.DeviceId, enumerator);
                }
                foreach (var (_, id) in group)
                {
                    bool Same(ExtraOutput o) => o.Mix == mix && o.DeviceId.Equals(id, StringComparison.OrdinalIgnoreCase);
                    string key = mix + id;
                    if (_extraOutputs.Any(Same) || !Due(key, id))
                        continue;
                    OpenExtraOutput(mix, id, enumerator);
                    Tried(key, _extraOutputs.Any(o => Same(o) && Plays(o.Output)));
                }
            }
            FindSharedDevices();
        }
    }

    private static bool Plays(IWavePlayer? output) => output?.PlaybackState == PlaybackState.Playing;

    // A device mix can be on a device that plays an engine mix too (you listen on the speakers it was made for, or
    // Leyline fell back to them). A channel in both would play there twice: ChannelStripProcessor leaves one out.
    private void FindSharedDevices()
    {
        var shared = new Dictionary<string, int[]>();
        foreach (var mix in _deviceMixes)
        {
            bool Same(string id) => mix.Spec.DeviceId.Equals(id, StringComparison.OrdinalIgnoreCase);
            var playing = _extraOutputs.Where(o => Same(o.DeviceId)).Select(o => o.Mix).ToList();
            if (_monitorOut != null && Same(_currentMonitorDeviceId))
                playing.Add(_listeningMixIndex);
            if (playing.Count > 0)
                shared[mix.Spec.MixId] = playing.Distinct().ToArray();
        }
        _sharedDevices = shared;
    }

    private int[]? EngineMixesOnDeviceOf(string mixId) => _sharedDevices.GetValueOrDefault(mixId);

    // The mixes you listen to (the Personal Mix as "", device mixes by ID) that play on one of these devices. Waits for
    // the engine: not for the UI or audio threads.
    private HashSet<string> ListeningMixesOn(IReadOnlySet<string> deviceIds)
    {
        lock (_engineLock)
        {
            var mixes = _deviceMixes.Where(m => deviceIds.Contains(m.Spec.DeviceId)).Select(m => m.Spec.MixId).ToHashSet();
            if ((_monitorOut != null && _listeningMixIndex == 0 && deviceIds.Contains(_currentMonitorDeviceId)) ||
                _extraOutputs.Any(o => o.Mix == 0 && deviceIds.Contains(o.DeviceId)))
                mixes.Add(string.Empty);
            return mixes;
        }
    }

    /// <summary>
    /// Whether everything that should play on a device does. <paramref name="monitorDeviceId"/>: the device you chose to
    /// listen on, which the engine forgets when it doesn't open.
    /// </summary>
    public bool OutputsRun(string deviceId, string monitorDeviceId)
    {
        bool Same(string id) => deviceId.Equals(id, StringComparison.OrdinalIgnoreCase);
        lock (_engineLock)
        {
            bool isMonitor = Same(monitorDeviceId);
            if (isMonitor && !(Same(_currentMonitorDeviceId) && Plays(_monitorOut)))
                return false;
            if (Same(_currentStreamDeviceId) && !isMonitor && !Plays(_streamOut))
                return false;
            for (int mix = 0; mix < _extraOutputIds.Length; mix++)
            {
                if (_extraOutputIds[mix].Any(Same) && !(isMonitor && _listeningMixIndex == mix) &&
                    !_extraOutputs.Any(o => o.Mix == mix && Same(o.DeviceId) && Plays(o.Output)))
                    return false;
            }
            return _deviceMixes.All(m => !Same(m.Spec.DeviceId) || Plays(m.Output));
        }
    }

    /// <summary>Starts the channels that record from a device again. UI thread: it changes their models.</summary>
    public void RestartChannelsOn(string deviceId)
    {
        lock (_engineLock)
        {
            foreach (var model in _channels.Select(c => c.Model)
                         .Where(m => deviceId.Equals(m.DeviceId, StringComparison.OrdinalIgnoreCase)).ToList())
                AddOrRestartChannel(model);
        }
    }

    private void ApplyMonitorOutputDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            _monitorOut?.Stop();
            _monitorOut?.Dispose();
            _monitorOut = null;
            if (_monitorTap is { } previousTap)
                previousTap.Mix.RemoveTap(previousTap.Tap);
            _monitorTap = null;
            _currentMonitorDeviceId = deviceId ?? string.Empty;

            // If user selected "None", keep monitoring completely off
            if (string.IsNullOrWhiteSpace(deviceId))
                return;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var target = enumerator.GetDevice(deviceId);
                if (target == null || target.State != DeviceState.Active || target.DataFlow != DataFlow.Render)
                {
                    _currentMonitorDeviceId = string.Empty;
                    return;
                }

                _monitorOut = new HeadsetOutput(target, OutputLatencyMs);
                _monitorOut.Init(GetMonitorSource(_listeningMixIndex));
                _monitorOut.Play();
            }
            catch
            {
                // Nothing reads the mix here: without this the extra outputs would wait for copies of it
                try { _monitorOut?.Dispose(); } catch { }
                _monitorOut = null;
                if (_monitorTap is { } tap)
                    tap.Mix.RemoveTap(tap.Tap);
                _monitorTap = null;
                _currentMonitorDeviceId = string.Empty;
            }
        }
    }

    /// <summary>
    /// The user's Stream output choice. Empty ("None") sends the Stream Mix to Leyline's "Stream Mix" cable
    /// (see SetStreamMixCableDevice) so OBS can record it without any setup.
    /// </summary>
    public void SetStreamOutputDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            _requestedStreamDeviceId = deviceId ?? string.Empty;
            ApplyEffectiveStreamOutput();
        }
    }

    /// <summary>Playback endpoint of Leyline's "Stream Mix" cable (empty when the driver is not running).</summary>
    public void SetStreamMixCableDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            _streamCableDeviceId = deviceId ?? string.Empty;
            ApplyEffectiveStreamOutput();
        }
    }

    private void ApplyEffectiveStreamOutput()
    {
        string effective = string.IsNullOrWhiteSpace(_requestedStreamDeviceId) ? _streamCableDeviceId : _requestedStreamDeviceId;
        if (effective.Equals(_currentStreamDeviceId, StringComparison.OrdinalIgnoreCase) && (_streamOut != null || string.IsNullOrWhiteSpace(effective)))
            return;

        string previousId = _currentStreamDeviceId;
        ApplyStreamOutputDevice(effective);
        RestartChannelsOnDevices(previousId, _currentStreamDeviceId);
        RefreshMonitorSourceIfListeningTo(1);
    }

    /// <summary>
    /// Mic Rec mix output: Leyline's "Microphone" cable, which voice apps use as their microphone.
    /// Empty stops the output.
    /// </summary>
    public void SetMicRecOutputDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            string previousId = _currentMicRecDeviceId;
            _micRecOut?.Stop();
            _micRecOut?.Dispose();
            _micRecOut = null;
            _currentMicRecDeviceId = deviceId ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                _micRecOut = CreateMixOutput(deviceId, _micRecMasterProvider);
            }

            RestartChannelsOnDevices(previousId, _currentMicRecDeviceId);
            RefreshMonitorSourceIfListeningTo(3);
        }
    }

    /// <summary>
    /// Discord Record mix output: Leyline's "Discord Record" cable, a recording device OBS (or anything) can record.
    /// Empty stops the output.
    /// </summary>
    public void SetDiscordOutputDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            string previousId = _currentDiscordDeviceId;
            _discordOut?.Stop();
            _discordOut?.Dispose();
            _discordOut = null;
            _currentDiscordDeviceId = deviceId ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                _discordOut = CreateMixOutput(deviceId, _discordMasterProvider);
            }

            RestartChannelsOnDevices(previousId, _currentDiscordDeviceId);
            RefreshMonitorSourceIfListeningTo(2);
        }
    }

    /// <summary>
    /// What the monitor plays when listening to a mix. A mix that already has its own output (Stream Mix to its
    /// cable or device, Mic Rec to the Microphone cable) is read by that output, so the monitor listens to a copy
    /// (tap) instead; two readers on one mix would each get every other block.
    /// </summary>
    private ISampleProvider GetMonitorSource(int mixIndex)
    {
        var mix = MixProvider(mixIndex);
        if (!HasOwnOutput(mixIndex))
            return mix;

        var (reader, tap) = mix.AddTap();
        _monitorTap = (mix, tap);
        return reader;
    }

    private MasterBusSampleProvider MixProvider(int mixIndex) => mixIndex switch
    {
        1 => _streamMasterProvider,
        2 => _discordMasterProvider,
        3 => _micRecMasterProvider,
        _ => _personalMasterProvider
    };

    // Stream Mix (its cable or device) and Mic Rec (the Microphone cable) are read by their own outputs
    private bool HasOwnOutput(int mixIndex) =>
        (mixIndex == 1 && _streamOut != null) || (mixIndex == 2 && _discordOut != null) || (mixIndex == 3 && _micRecOut != null);

    // A mix's own output changed: the monitor and extra outputs on it switch between reading it and a copy
    private void RefreshMonitorSourceIfListeningTo(int mixIndex)
    {
        if (_listeningMixIndex == mixIndex || _extraOutputIds[mixIndex].Count > 0)
            RebuildMonitorAndExtraOutputs();
    }

    /// <summary>
    /// Extra devices a mix also plays to, besides the monitor (when listening to it) and the mix's own output, such as
    /// speakers next to the headphones. Leyline's own cables and the monitor device itself are not allowed by the UI.
    /// </summary>
    public void SetMixExtraOutputs(int mixIndex, IEnumerable<string> deviceIds)
    {
        if (mixIndex < 0 || mixIndex >= _extraOutputIds.Length)
            return;

        lock (_engineLock)
        {
            var previous = _extraOutputIds[mixIndex];
            _extraOutputIds[mixIndex] = deviceIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            RebuildMonitorAndExtraOutputs();

            foreach (string id in previous.Union(_extraOutputIds[mixIndex], StringComparer.OrdinalIgnoreCase))
                RestartChannelsOnDevices(string.Empty, id);
        }
    }

    /// <summary>Devices a mix is playing to right now (monitor, its own output and extra outputs).</summary>
    public int GetMixOutputCount(int mixIndex)
    {
        lock (_engineLock)
        {
            int count = _extraOutputs.Count(e => e.Mix == mixIndex);
            if (_monitorOut != null && _listeningMixIndex == mixIndex)
                count++;
            if (HasOwnOutput(mixIndex))
                count++;
            return count;
        }
    }

    // Each mix is read by one output; any other output on it plays a copy (two readers would each get every other
    // block). Which output reads the mix depends on the monitor, the mix's own output and its extra outputs, so the
    // monitor and all extra outputs are rebuilt together whenever one of them changes.
    private void RebuildMonitorAndExtraOutputs()
    {
        foreach (var extra in _extraOutputs.ToList())
            CloseExtraOutput(extra);

        ApplyMonitorOutputDevice(_currentMonitorDeviceId);

        using var enumerator = new MMDeviceEnumerator();
        for (int mixIndex = 0; mixIndex < _extraOutputIds.Length; mixIndex++)
        {
            foreach (string deviceId in _extraOutputIds[mixIndex])
            {
                if (_monitorOut != null && _listeningMixIndex == mixIndex &&
                    deviceId.Equals(_currentMonitorDeviceId, StringComparison.OrdinalIgnoreCase))
                    continue;   // already playing this mix there

                OpenExtraOutput(mixIndex, deviceId, enumerator);
            }
        }
        FindSharedDevices();
    }

    private void OpenExtraOutput(int mixIndex, string deviceId, MMDeviceEnumerator enumerator)
    {
        var mix = MixProvider(mixIndex);
        bool mixIsRead = HasOwnOutput(mixIndex) || (_monitorOut != null && _listeningMixIndex == mixIndex) ||
                         _extraOutputs.Any(o => o.Mix == mixIndex);
        BufferedWaveProvider? tap = null;
        IWavePlayer? output = null;
        try
        {
            var device = enumerator.GetDevice(deviceId);
            if (device == null || device.State != DeviceState.Active || device.DataFlow != DataFlow.Render)
                return;

            ISampleProvider source = mix;
            if (mixIsRead)
                (source, tap) = mix.AddTap();

            output = new HeadsetOutput(device, OutputLatencyMs);
            output.Init(source);
            output.Play();
            _extraOutputs.Add(new ExtraOutput(mixIndex, deviceId, output, tap));
        }
        catch
        {
            try { output?.Dispose(); } catch { }
            if (tap != null)
                mix.RemoveTap(tap);
        }
    }

    private void CloseExtraOutput(ExtraOutput extra)
    {
        try { extra.Output.Stop(); extra.Output.Dispose(); } catch { }
        if (extra.Tap != null)
            MixProvider(extra.Mix).RemoveTap(extra.Tap);
        _extraOutputs.Remove(extra);
    }

    private void ApplyStreamOutputDevice(string? deviceId)
    {
        lock (_engineLock)
        {
            _streamOut?.Stop();
            _streamOut?.Dispose();
            _streamOut = null;
            _currentStreamDeviceId = deviceId ?? string.Empty;

            if (string.IsNullOrWhiteSpace(deviceId))
                return;

            // Never let StreamOut play to the same physical headphones as MonitorOut (would cause Stream Mix bleed into headphones!)
            if (!string.IsNullOrWhiteSpace(_currentMonitorDeviceId) &&
                deviceId.Equals(_currentMonitorDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _streamOut = CreateMixOutput(deviceId, _streamMasterProvider, recordable: true);
        }
    }

    /// <summary>
    /// Plays a mix into a Leyline cable (a cable device ID, see LeylineCableService.CableDeviceId) or a Windows
    /// playback device. Null when the device is missing or fails to open. <paramref name="recordable"/>: the device is
    /// there for other programs to record (a Stream output you chose), so they must be able to.
    /// </summary>
    private static IWavePlayer? CreateMixOutput(string deviceId, ISampleProvider mix, bool recordable = false)
    {
        try
        {
            IWavePlayer output;
            if (LeylineCableService.TryGetCable(deviceId, out var cable))
            {
                output = new CableOutput(cable);
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                var target = enumerator.GetDevice(deviceId);
                if (target == null || target.State != DeviceState.Active || target.DataFlow != DataFlow.Render)
                    return null;
                output = recordable
                    ? new WindowsOutput(target, OutputLatencyMs)
                    : new HeadsetOutput(target, OutputLatencyMs);
            }
            output.Init(mix);
            output.Play();
            return output;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when a mix is currently playing to this device. Channels must never loopback-capture it,
    /// or the mix would be fed back into itself (doubled audio / echo).
    /// </summary>
    private bool IsMixOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        return deviceId.Equals(_currentMonitorDeviceId, StringComparison.OrdinalIgnoreCase) ||
               deviceId.Equals(_currentStreamDeviceId, StringComparison.OrdinalIgnoreCase) ||
               deviceId.Equals(_currentMicRecDeviceId, StringComparison.OrdinalIgnoreCase) ||
               deviceId.Equals(_currentDiscordDeviceId, StringComparison.OrdinalIgnoreCase) ||
               _extraOutputIds.Any(ids => ids.Contains(deviceId, StringComparer.OrdinalIgnoreCase)) ||
               _deviceMixes.Any(m => m.Spec.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Sets the device mixes: each plays the channels that send to it (ChannelStripModel.ExtraMixSends) to its
    /// own device. Replaces the previous set.
    /// </summary>
    public void SetDeviceMixes(IEnumerable<DeviceMixSpec> specs)
    {
        lock (_engineLock)
        {
            var before = _deviceMixes.Select(m => m.Spec.DeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var old in _deviceMixes)
            {
                try { old.Output?.Stop(); old.Output?.Dispose(); } catch { }
            }
            _deviceMixes.Clear();

            foreach (var spec in specs)
            {
                if (string.IsNullOrWhiteSpace(spec.DeviceId))
                    continue;
                var mixer = new MixingSampleProvider(Format) { ReadFully = true };
                foreach (var ch in _channels)
                    mixer.AddMixerInput(ch.GetDeviceSend(spec.MixId));
                var master = new MasterBusSampleProvider(mixer, FxChainProcessor.WithSafetyLimiter(), spec.Volume, null);
                var mix = new DeviceMix(spec, mixer, master);
                mix.Open();
                _deviceMixes.Add(mix);
            }
            _deviceMixMasters = _deviceMixes.ToDictionary(m => m.Spec.MixId, m => m.Master);
            FindSharedDevices();

            // A channel must not record a device a mix plays on now, and may again once none does
            before.SymmetricExceptWith(_deviceMixes.Select(m => m.Spec.DeviceId));
            foreach (string id in before)
                RestartChannelsOnDevices(string.Empty, id);
        }
    }

    // Restart channels bound to a device whose mix-output status changed, so the loopback guard re-evaluates.
    private void RestartChannelsOnDevices(string previousId, string newId)
    {
        if (string.Equals(previousId, newId, StringComparison.OrdinalIgnoreCase))
            return;

        var affected = _channels
            .Select(c => c.Model)
            .Where(m => !string.IsNullOrWhiteSpace(m.DeviceId) &&
                        (m.DeviceId.Equals(previousId, StringComparison.OrdinalIgnoreCase) ||
                         m.DeviceId.Equals(newId, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var model in affected)
            AddOrRestartChannel(model);
    }

    public ChannelStripProcessor AddOrRestartChannel(ChannelStripModel model)
    {
        lock (_engineLock)
        {
            RemoveChannel(model.Id);
            var proc = new ChannelStripProcessor(model, IsMixOutputDevice, EngineMixesOnDeviceOf, ListeningMixesOn);
            _channels.Add(proc);
            _personalMixer.AddMixerInput(proc.MonitorOutput);
            _streamMixer.AddMixerInput(proc.StreamOutput);
            _discordMixer.AddMixerInput(proc.DiscordOutput);
            _micRecMixer.AddMixerInput(proc.MicRecOutput);
            foreach (var mix in _deviceMixes)
                mix.Mixer.AddMixerInput(proc.GetDeviceSend(mix.Spec.MixId));
            proc.Start();
            return proc;
        }
    }

    public ChannelStripProcessor? GetChannelProcessor(string channelId)
    {
        lock (_engineLock)
        {
            return _channels.FirstOrDefault(c => c.Model.Id == channelId);
        }
    }

    public void RemoveChannel(string channelId)
    {
        lock (_engineLock)
        {
            var existing = _channels.FirstOrDefault(c => c.Model.Id == channelId);
            if (existing != null)
            {
                _personalMixer.RemoveMixerInput(existing.MonitorOutput);
                _streamMixer.RemoveMixerInput(existing.StreamOutput);
                _discordMixer.RemoveMixerInput(existing.DiscordOutput);
                _micRecMixer.RemoveMixerInput(existing.MicRecOutput);
                foreach (var (mixId, output) in existing.DeviceSends)
                    _deviceMixes.FirstOrDefault(m => m.Spec.MixId == mixId)?.Mixer.RemoveMixerInput(output);
                existing.Dispose();
                _channels.Remove(existing);
            }
        }
    }

    /// <summary>
    /// Decays and publishes all meters; <paramref name="elapsedMs"/> since the last call keeps the fall-off speed
    /// the same at any UI frame rate (the decay factors were tuned for 30 updates per second).
    /// </summary>
    public void UpdateAllMeters(double elapsedMs)
    {
        double ticks = elapsedMs / 33.3;
        float channelDecay = (float)Math.Pow(0.84, ticks);
        float masterDecay = (float)Math.Pow(0.88, ticks);

        // Called on the UI thread every frame: never wait for the engine (a channel starting or stopping on a
        // device Windows is slow with can hold the lock for seconds). Skip this frame instead.
        if (!Monitor.TryEnter(_engineLock))
            return;
        try
        {
            foreach (var ch in _channels)
            {
                ch.DecayAndPublishMeters(channelDecay);
            }
            _personalMasterProvider.DecayMeters(masterDecay);
            _streamMasterProvider.DecayMeters(masterDecay);
            _discordMasterProvider.DecayMeters(masterDecay);
            _micRecMasterProvider.DecayMeters(masterDecay);
            foreach (var mix in _deviceMixes)
                mix.Master.DecayMeters(masterDecay);
        }
        finally
        {
            Monitor.Exit(_engineLock);
        }
    }

    public string ToggleStreamRecording()
    {
        lock (_recordLock)
        {
            if (IsRecordingStream && _streamRecorder != null)
            {
                _streamRecorder.Dispose();
                _streamRecorder = null;
                IsRecordingStream = false;
                return ActiveRecordingPath;
            }

            string recDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Leyline Recordings");
            Directory.CreateDirectory(recDir);

            string filePath = Path.Combine(recDir, $"Leyline_StreamMix_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
            _streamRecorder = new WaveFileWriter(filePath, Format);
            ActiveRecordingPath = filePath;
            IsRecordingStream = true;
            return filePath;
        }
    }

    private void WriteRecordedStreamSamples(float[] buffer, int offset, int count)
    {
        if (!IsRecordingStream) return;
        lock (_recordLock)
        {
            _streamRecorder?.WriteSamples(buffer, offset, count);
        }
    }

    public void Dispose()
    {
        lock (_engineLock)
        {
            _monitorOut?.Stop();
            _monitorOut?.Dispose();
            _streamOut?.Stop();
            _streamOut?.Dispose();
            _micRecOut?.Stop();
            _micRecOut?.Dispose();
            _discordOut?.Stop();
            _discordOut?.Dispose();
            foreach (var extra in _extraOutputs)
            {
                extra.Output.Stop();
                extra.Output.Dispose();
            }
            _extraOutputs.Clear();
            foreach (var mix in _deviceMixes)
            {
                mix.Output?.Stop();
                mix.Output?.Dispose();
            }
            _deviceMixes.Clear();

            foreach (var ch in _channels)
                ch.Dispose();
            _channels.Clear();

            MonitorMasterDsp.Dispose();
            StreamMasterDsp.Dispose();
        }

        lock (_recordLock)
        {
            _streamRecorder?.Dispose();
            _streamRecorder = null;
        }
    }

    private sealed class MasterBusSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly FxChainProcessor _dsp;
        private readonly Func<float> _masterVolumeGetter;
        private readonly Action<float[], int, int>? _tapCallback;
        private BufferedWaveProvider[] _taps = [];   // replaced, never changed in place: Read runs on an output thread
        private readonly object _tapLock = new();
        private byte[] _tapBytes = [];

        public float SmoothedPeakLeft { get; private set; }
        public float SmoothedPeakRight { get; private set; }

        public WaveFormat WaveFormat => Format;

        public MasterBusSampleProvider(
            ISampleProvider source,
            FxChainProcessor dsp,
            Func<float> masterVolumeGetter,
            Action<float[], int, int>? tapCallback)
        {
            _source = source;
            _dsp = dsp;
            _masterVolumeGetter = masterVolumeGetter;
            _tapCallback = tapCallback;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            int frames = read / 2;
            if (frames <= 0) return read;

            float vol = _masterVolumeGetter();
            for (int i = 0; i < read; i++)
            {
                buffer[offset + i] *= vol;
            }

            Span<float> span = buffer.AsSpan(offset, frames * 2);
            _dsp.ProcessStereoInterleaved(
                span,
                frames,
                0f,
                out float pL,
                out float pR);

            SmoothedPeakLeft = Math.Max(pL, SmoothedPeakLeft * 0.85f);
            SmoothedPeakRight = Math.Max(pR, SmoothedPeakRight * 0.85f);

            _tapCallback?.Invoke(buffer, offset, read);

            var taps = _taps;
            if (taps.Length > 0)
            {
                int bytes = read * sizeof(float);
                if (_tapBytes.Length < bytes)
                    _tapBytes = new byte[bytes];
                Buffer.BlockCopy(buffer, offset * sizeof(float), _tapBytes, 0, bytes);
                foreach (var tap in taps)
                    tap.AddSamples(_tapBytes, 0, bytes);
            }

            return read;
        }

        /// <summary>
        /// A copy of this mix for another output to play while one output reads the mix itself. Every block this mix
        /// produces is copied into the tap until <see cref="RemoveTap"/>.
        /// </summary>
        public (ISampleProvider Reader, BufferedWaveProvider Tap) AddTap()
        {
            var tap = new BufferedWaveProvider(Format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(250),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            lock (_tapLock)
                _taps = [.. _taps, tap];
            return (new LowLatencyBufferReader(tap), tap);
        }

        public void RemoveTap(BufferedWaveProvider tap)
        {
            lock (_tapLock)
                _taps = _taps.Where(t => !ReferenceEquals(t, tap)).ToArray();
        }

        public void DecayMeters(float decay)
        {
            SmoothedPeakLeft *= decay;
            SmoothedPeakRight *= decay;
            if (SmoothedPeakLeft < 0.0005f) SmoothedPeakLeft = 0f;
            if (SmoothedPeakRight < 0.0005f) SmoothedPeakRight = 0f;
        }
    }
}
