using System.Collections.ObjectModel;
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
        .Where(d => d.Id != SelectedMonitorDevice?.Id && !PlaysPersonalMixToo(d.Id) && !MixBuses.Any(m => m.IsDeviceMix && m.OutputDeviceId == d.Id))
        .ToList();

    // Chosen in the Personal mix's settings ("Also play this mix on"): every channel you hear already plays there
    private bool PlaysPersonalMixToo(string deviceId) =>
        MixBuses.Count > 0 && MixBuses[0].ExtraOutputDeviceIds.Contains(deviceId, StringComparer.OrdinalIgnoreCase);

    /// <summary>Other listening devices' mixes on the device you listen on right now: one button stands for both.</summary>
    public List<OutputMixBusModel> MixesOnMainDevice() => SelectedMonitorDevice is { IsNone: false } main
        ? MixBuses.Where(m => m.IsDeviceMix && m.OutputDeviceId.Equals(main.Id, StringComparison.OrdinalIgnoreCase)).ToList()
        : [];

    /// <summary>The device a listening mix (Personal, or another device's) plays on; null while it's unplugged.</summary>
    public AudioDeviceInfo? ListenDeviceOf(OutputMixBusModel mix) => mix.IsDeviceMix
        ? ListenDevices.FirstOrDefault(d => d.Id == mix.OutputDeviceId)
        : SelectedMonitorDevice;

    private ListenKind ListenKindOf(OutputMixBusModel mix) =>
        ListenDeviceOf(mix)?.ListenKind ?? mix.ListenKind ?? AudioEngine.ListenKindOf(mix.Name);

    /// <summary>Whether a listening mix plays on speakers.</summary>
    public bool PlaysOnSpeakers(OutputMixBusModel mix) => ListenKindOf(mix) == ListenKind.Speakers;

    /// <summary>
    /// The devices to pick from where you listen: only headphones for headphones and only speakers for speakers.
    /// Anything else (a monitor, a digital output) is added as a place of its own. While your device is unplugged,
    /// or gone for good, every device is listed. A new list each time: replacing it can't move the selection.
    /// </summary>
    public List<AudioDeviceInfo> MainListenChoices { get; private set; } = [];

    private void RefreshMainListenChoices()
    {
        var kind = Config.MonitorListenKind ?? SelectedMonitorDevice?.ListenKind ?? ListenKind.Other;
        bool missing = !ListenDevices.Any(d => d.Id == Config.MonitorOutputDeviceId);
        MainListenChoices = ListenDevices.Where(d => missing || d.ListenKind == kind).ToList();
        OnPropertyChanged(nameof(MainListenChoices));
    }

    /// <summary>Listens on a device from one of the lists (which can hold an older look-up of it).</summary>
    public void ListenOn(AudioDeviceInfo picked)
    {
        if (ListenDevices.FirstOrDefault(d => d.Id == picked.Id) is not { } device)
            return;
        SelectedMonitorDevice = device;
        if (Config.MonitorOutputDeviceId == device.Id)
            return;
        // It only stood in for an unplugged device, and now it was chosen. Not in the property: a bound list can write
        // its selection back without anyone choosing, which would forget the unplugged one.
        Config.MonitorOutputDeviceId = device.Id;
        Config.MonitorListenKind = device.ListenKind;
        RefreshMainListenChoices();
        OnPropertyChanged(nameof(SelectedMonitorDevice));
        SaveConfig();
    }

    // Remembers what each listening device is while it's plugged in
    private void RememberListenKinds()
    {
        foreach (var mix in MixBuses.Where(m => m.IsDeviceMix))
            mix.ListenKind = ListenDeviceOf(mix)?.ListenKind ?? mix.ListenKind;
    }

    /// <summary>The devices another listening device's mix can move to: the same kind, and not in use already.</summary>
    public List<AudioDeviceInfo> ListenChoicesFor(OutputMixBusModel mix)
    {
        var kind = ListenKindOf(mix);
        var unused = UnusedListenDevices();
        return ListenDevices.Where(d => d.Id == mix.OutputDeviceId || (d.ListenKind == kind && unused.Contains(d))).ToList();
    }

    /// <summary>Plays another listening device's mix on a different device; the channels keep their sends to it.</summary>
    public void MoveDeviceMix(OutputMixBusModel mix, AudioDeviceInfo device)
    {
        if (!mix.IsDeviceMix || mix.OutputDeviceId == device.Id || !UnusedListenDevices().Any(d => d.Id == device.Id))
            return;
        // A name you gave it stays
        if (ListenDeviceOf(mix) is { } old && mix.Name == ShortDeviceName(old.Name))
            mix.Name = ShortDeviceName(device.Name);
        mix.OutputDeviceId = device.Id;
        mix.ListenKind = device.ListenKind;
        ApplyDeviceMixes();
        SaveConfig();
        StatusBannerText = $"{mix.Name} now plays on {device.Name}.";
    }

    /// <summary>Changes when the lists of listening devices do: what is plugged in, its kind and what is in use.</summary>
    public string ListenDevicesKey() => string.Join("|", ListenDevices.Select(d => $"{d.Id}:{d.Name}:{d.ListenKind}")
        .Concat(MixBuses.Where(m => m.IsDeviceMix).Select(m => m.OutputDeviceId))
        .Concat(MixBuses.Take(1).SelectMany(m => m.ExtraOutputDeviceIds))
        .Concat(MainListenChoices.Select(d => d.Id))
        .Append(SelectedMonitorDevice?.Id ?? string.Empty));

    /// <summary>
    /// This PC's speakers, while you don't listen on any yet: each channel then has a button to play there. Virtual
    /// ones (Steam Streaming Speakers) aren't speakers you can hear, and neither is the headphone jack on a microphone.
    /// </summary>
    public List<AudioDeviceInfo> SpeakersToOffer() =>
        MixBuses.Any(m => m.IsDeviceMix && PlaysOnSpeakers(m) && ListenDeviceOf(m) is not { IsMicrophoneJack: true }) ||
        SelectedMonitorDevice is { IsSpeakers: true, IsVirtual: false, IsMicrophoneJack: false }
            ? []
            : UnusedListenDevices().Where(d => d is { IsSpeakers: true, IsVirtual: false, IsMicrophoneJack: false }).ToList();

    /// <summary>Another place to listen: a mix of its own that plays on that device.</summary>
    public void AddDeviceMix(AudioDeviceInfo device)
    {
        if (MixBuses.Any(m => m.IsDeviceMix && m.OutputDeviceId == device.Id))
            return;
        var mix = new OutputMixBusModel { Name = ShortDeviceName(device.Name), Icon = "", IsDeviceMix = true, OutputDeviceId = device.Id, ListenKind = device.ListenKind };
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

    /// <summary>
    /// The same, with the slow part (the first look through the installed apps, and reading the running program) on a
    /// pool thread. Call it from the UI thread: what was learned is remembered there.
    /// </summary>
    public async Task<KnownAppInfo> AppInfoAsync(string processName, uint processId)
    {
        string name = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        var seen = await Task.Run(() =>
        {
            InstalledApps.All();
            return processId != 0 ? AppCatalog.Describe(processId, name) : null;
        });
        return KnownApp(processName, processId, seen);
    }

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
}
