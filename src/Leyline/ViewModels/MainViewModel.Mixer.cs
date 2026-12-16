using Leyline.Audio;
using Leyline.Models;
using Leyline.Services;
using Leyline.VirtualAudio;
using NAudio.CoreAudioApi;

namespace Leyline.ViewModels;

/// <summary>What the strip mixer needs: sends by mix, solo, app lassoing and the "not set up yet" checks.</summary>
public sealed partial class MainViewModel
{
    // ---- Sends --------------------------------------------------------------------------------------------------

    /// <summary>
    /// A channel's send to a mix: the first four mixes have their own; device mixes and custom mixes keep theirs in
    /// ExtraMixSends (made on first use).
    /// </summary>
    public MixSendState SendFor(ChannelStripModel channel, OutputMixBusModel mix)
    {
        int index = MixBuses.IndexOf(mix);
        switch (index)
        {
            case 0: return channel.PersonalMix;
            case 1: return channel.StreamMix;
            case 2: return channel.DiscordMix;
            case 3: return channel.MicRecMix;
        }
        if (!channel.ExtraMixSends.TryGetValue(mix.Id, out var send))
        {
            var sends = new Dictionary<string, MixSendState>(channel.ExtraMixSends)
            {
                [mix.Id] = send = new MixSendState { IsEnabled = false, Volume = 0.85f }
            };
            channel.ExtraMixSends = sends;
        }
        return send;
    }

    /// <summary>Turns a channel's send to a mix on or off, live.</summary>
    public void SetSend(ChannelStripModel channel, OutputMixBusModel mix, bool on)
    {
        var send = SendFor(channel, mix);
        send.IsEnabled = on;
        if (on && !IsSoloActive)
            send.IsMuted = false;
        if (MixBuses.IndexOf(mix) >= EngineMixCount || mix.IsDeviceMix)
        {
            channel.ExtraMixSends = new Dictionary<string, MixSendState>(channel.ExtraMixSends);
            Engine.AddOrRestartChannel(channel);
        }
        SaveConfig();
    }

    // ---- Adding and removing outputs and buses ---------------------------------------------------------------------

    /// <summary>Listening devices that don't play a mix yet (not the main one, not Leyline's own).</summary>
    public List<AudioDeviceInfo> UnusedListenDevices() => ListenDevices
        .Where(d => d.Id != SelectedMonitorDevice?.Id && !MixBuses.Any(m => m.IsDeviceMix && m.OutputDeviceId == d.Id))
        .ToList();

    /// <summary>Another place to listen: a mix of its own that plays on that device.</summary>
    public void AddDeviceMix(AudioDeviceInfo device)
    {
        if (MixBuses.Any(m => m.IsDeviceMix && m.OutputDeviceId == device.Id))
            return;
        var mix = new OutputMixBusModel { Name = ShortDeviceName(device.Name), Icon = "", IsDeviceMix = true, OutputDeviceId = device.Id };
        Config.MixBuses.Add(mix);
        MixBuses.Add(mix);
        ApplyDeviceMixes();
        SaveConfig();
        StatusBannerText = $"Added {mix.Name} as a place to listen.";
    }

    /// <summary>
    /// Removes a listening device's mix or a bus you added. The built-in mixes (Personal, Stream, Discord Record,
    /// Mic Rec) stay: Leyline's devices and the engine use them.
    /// </summary>
    public bool CanRemoveMix(OutputMixBusModel mix) => mix.IsDeviceMix || MixBuses.IndexOf(mix) >= EngineMixCount;

    public void RemoveMix(OutputMixBusModel mix)
    {
        if (!CanRemoveMix(mix))
            return;
        int index = MixBuses.IndexOf(mix);
        if (ListeningMixIndex == index)
            ListeningMixIndex = 0;
        foreach (var channel in Config.Channels)
        {
            if (channel.ExtraMixSends.ContainsKey(mix.Id))
            {
                var sends = new Dictionary<string, MixSendState>(channel.ExtraMixSends);
                sends.Remove(mix.Id);
                channel.ExtraMixSends = sends;
            }
        }
        Config.MixBuses.Remove(mix);
        MixBuses.Remove(mix);
        if (ListeningMixIndex > index)
            ListeningMixIndex--;
        if (mix.IsDeviceMix)
            ApplyDeviceMixes();
        else
            NumberBuses();
        SaveConfig();
        StatusBannerText = $"Removed {mix.Name}.";
    }

    /// <summary>The buses: every mix except Personal (index 0) and the listening devices' mixes.</summary>
    private IEnumerable<OutputMixBusModel> Buses() => MixBuses.Skip(1).Where(m => !m.IsDeviceMix);

    private int BusCount() => Buses().Count();

    private static readonly System.Text.RegularExpressions.Regex AutoBusName =
        new(@"^(Bus|Custom Mix) \d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Buses that still carry a numbered name ("Bus 5", or the old "Custom Mix 5") are numbered by where they sit:
    /// Bus 1, Bus 2 and so on. A bus you named yourself keeps its name.
    /// </summary>
    public void NumberBuses()
    {
        int n = 0;
        foreach (var bus in Buses().ToList())
        {
            n++;
            if (AutoBusName.IsMatch(bus.Name) && bus.Name != $"Bus {n}")
                bus.Name = $"Bus {n}";
        }
    }

    /// <summary>Renames a bus (or another listening device's mix). A blank name puts its number back.</summary>
    public void RenameMix(OutputMixBusModel mix, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            name = mix.IsDeviceMix ? mix.Name : $"Bus {Buses().ToList().IndexOf(mix) + 1}";
        if (name == mix.Name)
            return;
        mix.Name = name;
        SaveConfig();
    }

    // ---- Solo ---------------------------------------------------------------------------------------------------

    private readonly HashSet<string> _soloed = new();
    private readonly Dictionary<string, bool> _mutedBeforeSolo = new();

    public bool IsSoloActive => _soloed.Count > 0;
    public bool IsSoloed(ChannelStripModel channel) => _soloed.Contains(channel.Id);

    /// <summary>Solo: you hear only the soloed channels (the others' sends to what you listen to are muted meanwhile).</summary>
    public void ToggleSolo(ChannelStripModel channel)
    {
        bool wasActive = IsSoloActive;
        if (!_soloed.Remove(channel.Id))
            _soloed.Add(channel.Id);

        if (!wasActive && IsSoloActive)
            foreach (var ch in Channels)
                _mutedBeforeSolo[ch.Id] = ch.PersonalMix.IsMuted;

        if (!IsSoloActive)
        {
            foreach (var ch in Channels)
                if (_mutedBeforeSolo.TryGetValue(ch.Id, out bool muted))
                    ch.PersonalMix.IsMuted = muted;
            _mutedBeforeSolo.Clear();
            return;
        }
        foreach (var ch in Channels)
            ch.PersonalMix.IsMuted = !_soloed.Contains(ch.Id) || (_mutedBeforeSolo.TryGetValue(ch.Id, out bool m) && m);
    }

    // ---- Apps ---------------------------------------------------------------------------------------------------

    /// <summary>The channel an app is on (by process name), if any.</summary>
    public ChannelStripModel? ChannelForApp(string processName) =>
        Channels.FirstOrDefault(c => c.AssignedApps.Any(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Takes an app off a channel: it plays on Windows' default device again.</summary>
    public void RemoveAppFromChannel(ChannelStripModel channel, string processName)
    {
        var app = channel.AssignedApps.FirstOrDefault(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
        if (app == null)
            return;
        if (app.ActiveProcessId != 0)
            PolicyConfigClient.SetApplicationOutputEndpoint(app.ActiveProcessId, null);
        Config.SavedAppRoutes.Remove(app.ProcessName);
        channel.AssignedApps.Remove(app);
        channel.NotifyAppsChanged();
        UpdateChannelRoutedAppCounts();
        Engine.AddOrRestartChannel(channel);
        SaveConfig();
    }

    /// <summary>Puts an app on a channel (off any other one first).</summary>
    public void LassoApp(ChannelStripModel channel, string displayName, string processName, uint processId)
    {
        foreach (var other in Channels.Where(c => c != channel).ToList())
            RemoveAppFromChannel(other, processName);
        AddAppToChannel(channel, displayName, processName, processId);
        UpdateChannelRoutedAppCounts();
    }

    /// <summary>
    /// An app's real name, program and icon source: from the running process when it plays (<paramref name="processId"/>
    /// not 0), else from what Leyline learned before or how it is installed. The same lookup the setup uses.
    /// </summary>
    public KnownAppInfo AppInfo(string processName, uint processId) => KnownApp(processName, processId);

    /// <summary>Installed apps Leyline knows (Steam / Epic games, voice, music and browser programs, apps seen before).</summary>
    public List<KnownAppInfo> KnownInstalledApps() =>
        Config.KnownApps.Values.Where(IsInstalled)
            .Concat(InstalledApps.All())
            .GroupBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    // ---- Not set up yet ---------------------------------------------------------------------------------------

    // Windows' default devices are read on a pool thread and kept here. The mixer asks for them from its per-frame
    // handler (CompositionTarget.Rendering), and a COM call from the UI thread pumps window messages while it waits
    // for Windows' audio service (slow while devices come and go): XAML then runs its own queued work inside its frame
    // tick and fails fast (0xc000027b, E_UNEXPECTED from CXcpDispatcher::OnReentrancyProtectedWindowMessage).
    private MMDeviceEnumerator? _defaultsEnumerator;   // used only by the one refresh running on a pool thread
    private readonly object _defaultsLock = new();
    private string? _defaultPlaybackId;
    private string? _defaultCommunicationsId;
    private bool _defaultsKnown;
    private long _defaultsReadAt = long.MinValue / 2;
    private int _defaultsRefreshing;
    private const int DefaultsRefreshMs = 1000;

    /// <summary>
    /// Windows' default playback device (or default for calls), or null; also false until it has been read once.
    /// Never waits on Windows: it answers from the last reading and starts a new one in the background when that is
    /// older than a second.
    /// </summary>
    private bool TryGetWindowsDefaultPlaybackId(bool communications, out string? id)
    {
        RefreshWindowsDefaults();
        lock (_defaultsLock)
        {
            id = communications ? _defaultCommunicationsId : _defaultPlaybackId;
            return _defaultsKnown;
        }
    }

    private void RefreshWindowsDefaults(bool now = false)
    {
        if (!now && Environment.TickCount64 - Interlocked.Read(ref _defaultsReadAt) < DefaultsRefreshMs)
            return;
        if (Interlocked.Exchange(ref _defaultsRefreshing, 1) == 1)
            return;
        Task.Run(() =>
        {
            try
            {
                _defaultsEnumerator ??= new MMDeviceEnumerator();
                string? Read(Role role)
                {
                    try
                    {
                        using var device = _defaultsEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                        return device.ID;
                    }
                    catch
                    {
                        return null;   // no default device, or Windows' audio service is busy
                    }
                }
                string? playback = Read(Role.Multimedia);
                string? communications = Read(Role.Communications);
                lock (_defaultsLock)
                {
                    _defaultPlaybackId = playback;
                    _defaultCommunicationsId = communications;
                    _defaultsKnown = true;
                }
            }
            catch
            {
                // the enumerator itself could not be made: try again on the next refresh
            }
            finally
            {
                Interlocked.Exchange(ref _defaultsReadAt, Environment.TickCount64);
                Volatile.Write(ref _defaultsRefreshing, 0);
            }
        });
    }

    /// <summary>
    /// What a channel still needs before it works, or null: a microphone to listen to, or (Desktop, Communications)
    /// Windows sending its sound to Leyline's device. Until Windows' defaults have been read, assumes they are set.
    /// </summary>
    public string? ChannelSetupNeeded(ChannelStripModel channel)
    {
        if (channel.SourceType == ChannelSourceType.MicrophoneInput)
            return string.IsNullOrWhiteSpace(channel.DeviceId) ? "input" : null;
        if (channel.CableId.Equals("System", StringComparison.OrdinalIgnoreCase))
        {
            string? id = LeylineCableService.FindEndpointId("System");
            return id != null && TryGetWindowsDefaultPlaybackId(false, out var current)
                && !id.Equals(current, StringComparison.OrdinalIgnoreCase) ? "default" : null;
        }
        if (channel.CableId.Equals("VoiceChat", StringComparison.OrdinalIgnoreCase))
        {
            string? id = LeylineCableService.FindEndpointId("VoiceChat");
            return id != null && TryGetWindowsDefaultPlaybackId(true, out var current)
                && !id.Equals(current, StringComparison.OrdinalIgnoreCase) ? "communications" : null;
        }
        return null;
    }

    /// <summary>Makes a channel's Leyline device Windows' default (Desktop) or default for calls (Communications).</summary>
    public bool MakeChannelWindowsDefault(ChannelStripModel channel)
    {
        string? id = LeylineCableService.FindEndpointId(channel.CableId);
        if (id == null)
            return false;
        bool calls = channel.CableId.Equals("VoiceChat", StringComparison.OrdinalIgnoreCase);
        bool done = EndpointNames.SetDefault(id, communications: calls);
        RefreshWindowsDefaults(now: true);   // the setup chip and guide see the new default within a moment
        return done;
    }

    /// <summary>The engine's sample rate in kHz, for the status bar.</summary>
    public static int EngineSampleRateKhz => AudioEngine.SampleRate / 1000;
}
