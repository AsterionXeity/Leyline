using System.IO;
using Leyline.Audio;
using Leyline.Models;
using Leyline.Services;
using Leyline.VirtualAudio;

namespace Leyline.ViewModels;

/// <summary>An app the setup found, ticked when it should play on its group's channel.</summary>
public sealed class SetupApp
{
    public required string ProcessName { get; init; }
    public required string DisplayName { get; init; }
    public string ExePath { get; init; } = string.Empty;
    public bool IsOpen { get; init; }
    public bool IsChecked { get; set; }
}

/// <summary>An app channel in the setup (Voice chat, Games, Music, Browser) and the apps sorted into it.</summary>
public sealed class SetupAppChannel
{
    public required string PresetKey { get; init; }
    public required string CableId { get; init; }
    public required string Name { get; init; }
    public required string GroupLabel { get; init; }
    public required string GroupHint { get; init; }
    public required AppCategory Category { get; init; }
    public bool IsSelected { get; set; }
    public List<SetupApp> Apps { get; } = new();
    public IEnumerable<SetupApp> CheckedApps => Apps.Where(a => a.IsChecked);
}

/// <summary>What the person chose in the first-start setup.</summary>
public sealed class SetupChoices
{
    public List<AudioDeviceInfo> Inputs { get; } = new();
    public List<AudioDeviceInfo> ListenDevices { get; } = new();
    public List<SetupAppChannel> AppChannels { get; } = new();

    /// <summary>Where each channel is heard: channel key ("System" or a cable ID) → listening device IDs.</summary>
    public Dictionary<string, HashSet<string>> Hearing { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Channel volumes set on the setup's tiles (0..1), by channel key.</summary>
    public Dictionary<string, float> Volumes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool MakeSystemDefault { get; set; } = true;
    public bool MakeMicrophoneDefaultForVoice { get; set; }

    /// <summary>The hearing-table key of an input's channel.</summary>
    public static string InputKey(string deviceId) => "input:" + deviceId;
    public static bool IsInputKey(string key) => key.StartsWith("input:", StringComparison.Ordinal);

    public HashSet<string> HearingFor(string channelKey)
    {
        if (!Hearing.TryGetValue(channelKey, out var set))
            Hearing[channelKey] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return set;
    }
}

public sealed partial class MainViewModel
{
    /// <summary>The first-start setup runs until it is finished (or skipped for good).</summary>
    public bool NeedsFirstStartSetup => !Config.SetupCompleted;

    public bool FirstStartSetupWasPostponed => Config.SetupPostponed;

    /// <summary>Microphones and instruments the setup offers: active recording devices that are not Leyline's.</summary>
    public List<AudioDeviceInfo> SetupInputChoices() =>
        CaptureDevices.Where(d => !d.IsNone && !IsLeylineDevice(d)).ToList();

    /// <summary>Where the person listens: active playback devices that are not Leyline's.</summary>
    public List<AudioDeviceInfo> SetupListenChoices() =>
        RenderDevices.Where(d => !d.IsNone && !IsLeylineDevice(d)).ToList();

    // Only Leyline's own devices (and the old Leyline / VoidPatch copies) are left out. Other virtual devices, such
    // as Steam Streaming Speakers and Microphone, VB-Audio CABLE or VoiceMeeter, are real choices: you can listen on
    // them or record from them.
    private static bool IsLeylineDevice(AudioDeviceInfo d) =>
        d.Name.Contains($"({LeylineDriverService.DeviceName})", StringComparison.OrdinalIgnoreCase) ||
        d.Name.Contains("Leyline", StringComparison.OrdinalIgnoreCase) ||
        d.Name.Contains("VoidPatch", StringComparison.OrdinalIgnoreCase) ||
        OtherVirtualAudio.Any(v => d.Name.Contains(v, StringComparison.OrdinalIgnoreCase));

    /// <summary>Other apps' virtual devices: not something you plug in or listen on.</summary>
    private static readonly string[] OtherVirtualAudio = ["Patchd", "Voicemod", "NVIDIA Broadcast", "Elgato", "SteelSeries Sonar", "Wave Link"];

    /// <summary>The channel a setup tile stands for, when it exists already.</summary>
    private ChannelStripModel? SetupChannelFor(string key) =>
        SetupChoices.IsInputKey(key)
            ? Config.Channels.FirstOrDefault(c => c.SourceType == ChannelSourceType.MicrophoneInput &&
                                                  c.DeviceId.Equals(key["input:".Length..], StringComparison.OrdinalIgnoreCase))
            : FindCableChannel(key);

    /// <summary>A tile's channel volume (0..1), or null when the channel isn't made yet.</summary>
    public float? SetupChannelVolume(string key) => SetupChannelFor(key)?.InputVolume;

    /// <summary>True when the tile's channel is on the mixer now, so sound sent to it is heard through it.</summary>
    public bool SetupChannelIsLive(string key) => SetupChannelFor(key) is { IsHidden: false };

    /// <summary>
    /// A tick in the setup's hearing table, right away for a channel that exists and the device you listen on now
    /// (the rest, like device mixes, happens when setup finishes).
    /// </summary>
    public void ApplySetupHearingLive(string key, bool primaryDevice, bool heard)
    {
        // The first place you listen is the Personal Mix; other places become device mixes when setup finishes
        if (!primaryDevice || SetupChannelFor(key) is not { IsHidden: false } channel)
            return;
        channel.PersonalMix.IsEnabled = heard;
        if (heard)
            channel.PersonalMix.IsMuted = false;
        Engine.AddOrRestartChannel(channel);
    }

    /// <summary>A tile's fader: the channel's volume, now when it exists and when setup makes it otherwise.</summary>
    public void SetSetupChannelVolume(string key, float volume, SetupChoices choices)
    {
        choices.Volumes[key] = volume;
        if (SetupChannelFor(key) is { } channel)
            channel.InputVolume = volume;
    }

    /// <summary>
    /// The app groups, with every app Leyline finds sorted into its category: apps playing sound now, apps it has
    /// seen before, and apps already on a channel. Apps that fit no group (tools, launchers) are left out.
    /// </summary>
    public List<SetupAppChannel> SetupAppChannelChoices()
    {
        var groups = new List<SetupAppChannel>
        {
            new() { PresetKey = "voice chat", CableId = "VoiceChat", Name = "Communications", GroupLabel = "Voice chat", GroupHint = "always on", Category = AppCategory.Voice },
            new() { PresetKey = "game", CableId = "Game", Name = "Game", GroupLabel = "Games", GroupHint = "its own", Category = AppCategory.Game },
            new() { PresetKey = "music", CableId = "Music", Name = "Music", GroupLabel = "Music", GroupHint = "its own", Category = AppCategory.Music },
            new() { PresetKey = "browser", CableId = "Browser", Name = "Browser", GroupLabel = "Browser", GroupHint = "its own", Category = AppCategory.Browser },
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(SetupAppChannel group, KnownAppInfo info, bool open, bool isChecked)
        {
            if (!seen.Add(info.ProcessName))
                return;
            group.Apps.Add(new SetupApp
            {
                ProcessName = info.ProcessName,
                DisplayName = string.IsNullOrWhiteSpace(info.DisplayName) ? info.ProcessName : info.DisplayName,
                ExePath = info.ExePath,
                IsOpen = open,
                IsChecked = isChecked
            });
        }

        // 1. Apps already on a channel stay there, ticked
        foreach (var group in groups)
        {
            var channel = FindCableChannel(group.CableId);
            if (channel == null)
                continue;
            foreach (var app in channel.AssignedApps)
            {
                var info = KnownApp(app.ProcessName, app.ActiveProcessId);
                // Not running: the name it was given on the channel beats its exe name
                if (app.ActiveProcessId == 0 && IsBareName(info) && !string.IsNullOrWhiteSpace(app.AppName) &&
                    !app.AppName.Equals(info.ProcessName, StringComparison.OrdinalIgnoreCase))
                    info = new KnownAppInfo { ProcessName = info.ProcessName, DisplayName = app.AppName, ExePath = info.ExePath, Category = group.Category };
                if (app.ActiveProcessId == 0 && !IsInstalled(info))
                    continue;   // neither running nor installed
                Add(group, info, app.IsAvailable, true);
            }
        }

        // 2. Apps playing sound now, ticked when they fit a group
        RefreshActiveAppSessions();
        foreach (var session in ActiveAppSessions.Where(s => s.ProcessId != 0 && !string.IsNullOrWhiteSpace(s.ProcessName)))
        {
            var info = KnownApp(session.ProcessName, session.ProcessId);
            var group = groups.FirstOrDefault(g => g.Category == info.Category);
            if (group != null)
                Add(group, info, open: true, isChecked: true);
        }

        // 3. Installed apps (Steam and Epic games, voice / music / browser programs), not ticked. Apps that are
        //    neither running nor installed are left out.
        foreach (var info in InstalledApps.All())
        {
            var group = groups.FirstOrDefault(g => g.Category == info.Category);
            if (group != null)
                Add(group, info, open: false, isChecked: false);
        }

        foreach (var group in groups)
        {
            group.Apps.Sort((a, b) => a.IsOpen != b.IsOpen ? (a.IsOpen ? -1 : 1) : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            group.IsSelected = group.Apps.Any(a => a.IsChecked);
        }
        return groups;
    }

    /// <summary>
    /// Apps for "Add another app": open apps and apps seen before that are in none of the groups yet (tools and
    /// apps Leyline could not sort included).
    /// </summary>
    public List<SetupApp> SetupOtherApps(IEnumerable<SetupAppChannel> groups)
    {
        var inGroups = new HashSet<string>(groups.SelectMany(g => g.Apps).Select(a => a.ProcessName), StringComparer.OrdinalIgnoreCase);
        var list = new List<SetupApp>();
        RefreshActiveAppSessions();
        foreach (var session in ActiveAppSessions.Where(s => s.ProcessId != 0 && !string.IsNullOrWhiteSpace(s.ProcessName)))
        {
            var info = KnownApp(session.ProcessName, session.ProcessId);
            if (inGroups.Add(info.ProcessName))
                list.Add(new SetupApp { ProcessName = info.ProcessName, DisplayName = info.DisplayName, ExePath = info.ExePath, IsOpen = true });
        }
        foreach (var info in Config.KnownApps.Values.Where(IsInstalled).Concat(InstalledApps.All()).ToList())
        {
            if (inGroups.Add(info.ProcessName))
                list.Add(new SetupApp { ProcessName = info.ProcessName, DisplayName = info.DisplayName, ExePath = info.ExePath });
        }
        return list.OrderBy(a => !a.IsOpen).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>What Leyline knows about an app, learning (and saving) its name, program and category when it runs.</summary>
    private KnownAppInfo KnownApp(string processName, uint processId)
    {
        string key = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
        Config.KnownApps.TryGetValue(key, out var known);

        if (processId != 0)
        {
            var described = AppCatalog.Describe(processId, processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim());
            // Keep a category the person chose before (the channel it is on) over the guess
            if (known != null && known.Category != AppCategory.Other && described.Category == AppCategory.Other)
                described.Category = known.Category;
            // The process playing the sound can be a helper whose program Leyline can't read (Chrome-based browsers
            // play from a sandboxed one): keep the program and name learned before instead of its bare process name
            if (string.IsNullOrEmpty(described.ExePath) && known != null && !string.IsNullOrEmpty(known.ExePath))
            {
                described.ExePath = known.ExePath;
                described.DisplayName = AppCatalog.FriendlyName(0, described.ProcessName, known.ExePath, described.Category);
            }
            else if (string.IsNullOrEmpty(described.ExePath) && InstalledApps.Find(processName) is { } installedApp)
            {
                described.ExePath = installedApp.ExePath;
                described.DisplayName = installedApp.DisplayName;
            }
            if (known != null && IsBareName(described) && !IsBareName(known))
                described.DisplayName = known.DisplayName;
            Config.KnownApps[key] = described;
            return described;
        }

        if (known != null && File.Exists(known.ExePath))
        {
            if (IsBareName(known))
                known.DisplayName = AppCatalog.FriendlyName(0, known.ProcessName, known.ExePath, known.Category);
            return known;
        }
        if (InstalledApps.Find(processName) is { } installed)
            return installed;
        // Known only by the process name a channel saved: find its program in the installed games, for its real name
        if (InstalledApps.FindExe(processName) is { } exe)
        {
            var gameCategory = known?.Category is { } c && c != AppCategory.Other ? c : AppCategory.Game;
            return new KnownAppInfo
            {
                ProcessName = processName, ExePath = exe, Category = gameCategory,
                DisplayName = AppCatalog.FriendlyName(0, processName, exe, gameCategory)
            };
        }
        if (known != null)
            return known;

        // Seen before Leyline kept names (an old "suggested apps" entry): a game unless it is a known kind of app
        var category = AppCatalog.Categorize(processName, null);
        if (category == AppCategory.Other && !AppCatalog.IsTool(processName))
            category = AppCategory.Game;
        return new KnownAppInfo { ProcessName = processName, DisplayName = AppCatalog.Readable(processName), Category = category };
    }

    /// <summary>Named only by its program ("chrome", "BlueArchive"), not a real name.</summary>
    private static bool IsBareName(KnownAppInfo info) =>
        string.IsNullOrWhiteSpace(info.DisplayName) ||
        info.DisplayName.Equals(info.ProcessName, StringComparison.OrdinalIgnoreCase) ||
        info.DisplayName.Equals(AppCatalog.Readable(info.ProcessName), StringComparison.OrdinalIgnoreCase);

    private static bool IsInstalled(KnownAppInfo info) =>
        (!string.IsNullOrEmpty(info.ExePath) && File.Exists(info.ExePath)) || InstalledApps.Find(info.ProcessName) != null;

    private ChannelStripModel? FindCableChannel(string cableId) =>
        Config.Channels.FirstOrDefault(c => c.CableId.Equals(cableId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The channel key the setup's hearing table uses: "System" or the channel's cable ID.</summary>
    public static string SetupChannelKey(string cableId) => cableId;

    /// <summary>Applies the first-start setup: channels, apps, where each is heard, and Windows defaults.</summary>
    public void ApplyFirstStartSetup(SetupChoices choices)
    {
        // Microphones and instruments: each its own channel, named after the device
        foreach (var input in choices.Inputs)
        {
            if (Config.Channels.Any(c => c.SourceType == ChannelSourceType.MicrophoneInput &&
                                         c.DeviceId.Equals(input.Id, StringComparison.OrdinalIgnoreCase)))
                continue;

            // A microphone channel without a device yet (or named after this one) takes it instead of a new channel
            var unset = Config.Channels.FirstOrDefault(c => c.SourceType == ChannelSourceType.MicrophoneInput &&
                                                            string.IsNullOrWhiteSpace(c.DeviceId));
            if (unset != null)
            {
                unset.Name = input.Name;
                ShowChannel(unset);
                ChangeChannelDevice(unset, input.Id);
                continue;
            }

            var strip = ConfigService.CreatePresetChannel("microphone", AllDevices);
            strip.Name = input.Name;
            AddChannel(strip);
            ChangeChannelDevice(strip, input.Id);
        }

        // Inputs you didn't tick, second channels on the same input and microphone channels without a device leave
        // the mixer (they keep their settings). Channels on devices that aren't plugged in now are left alone.
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mic in Config.Channels.Where(c => c.SourceType == ChannelSourceType.MicrophoneInput && !c.IsHidden).ToList())
        {
            bool offered = string.IsNullOrWhiteSpace(mic.DeviceId) || SetupInputChoices().Any(d => d.Id.Equals(mic.DeviceId, StringComparison.OrdinalIgnoreCase));
            bool wanted = choices.Inputs.Any(d => d.Id.Equals(mic.DeviceId, StringComparison.OrdinalIgnoreCase)) && kept.Add(mic.DeviceId);
            if (offered && !wanted)
                HideChannel(mic);
        }

        // Everything without a channel of its own plays on Desktop; voice apps on Communications
        if (FindCableChannel("System") is { Name: "System" } desktop)
            desktop.Name = "Desktop";
        if (FindCableChannel("VoiceChat") is { Name: "Voice Chat" } comms)
            comms.Name = "Communications";

        // App channels: ticked apps play there; a channel with nothing ticked stays off the mixer until it gets an app
        foreach (var group in choices.AppChannels)
        {
            var channel = FindCableChannel(group.CableId);
            var ticked = group.IsSelected ? group.CheckedApps.ToList() : [];

            if (channel != null)
            {
                foreach (var app in channel.AssignedApps.ToList())
                {
                    if (ticked.Any(t => t.ProcessName.Equals(app.ProcessName, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (app.ActiveProcessId != 0)
                        PolicyConfigClient.SetApplicationOutputEndpoint(app.ActiveProcessId, null);
                    Config.SavedAppRoutes.Remove(app.ProcessName);
                    channel.AssignedApps.Remove(app);
                }
                channel.NotifyAppsChanged();
            }

            if (ticked.Count == 0)
            {
                if (channel != null)
                    HideChannel(channel);
                continue;
            }

            if (channel == null)
            {
                channel = ConfigService.CreatePresetChannel(group.PresetKey, AllDevices);
                channel.AssignedApps.Clear();
                AddChannel(channel);
            }
            else if (channel.IsHidden)
            {
                ShowChannel(channel);
            }

            foreach (var app in ticked)
            {
                uint pid = ActiveAppSessions.FirstOrDefault(s =>
                    s.ProcessName.Equals(app.ProcessName, StringComparison.OrdinalIgnoreCase))?.ProcessId ?? 0;
                AddAppToChannel(channel, app.DisplayName, app.ProcessName, pid);
            }
        }

        ApplySetupHearing(choices);

        foreach (var (key, volume) in choices.Volumes)
            if (SetupChannelFor(key) is { } channel)
                channel.InputVolume = volume;

        // Windows defaults: everything plays through System, and voice apps can use Leyline's Microphone
        if (choices.MakeSystemDefault && LeylineCableService.FindEndpointId("System") is { } systemId)
            EndpointNames.SetDefault(systemId, communications: false);
        if (choices.MakeMicrophoneDefaultForVoice)
        {
            var mic = AllDevices.FirstOrDefault(d => d.Kind == AudioEndpointKind.CaptureInput &&
                d.Name.StartsWith("Microphone (" + LeylineDriverService.DeviceName, StringComparison.OrdinalIgnoreCase));
            // The default microphone for everything (Windows' default device and its default for calls)
            if (mic != null)
            {
                EndpointNames.SetDefault(mic.Id, communications: false);
                EndpointNames.SetDefault(mic.Id, communications: true);
            }
        }

        Config.SetupCompleted = true;
        UpdateChannelRoutedAppCounts();
        SaveConfig();
        RefreshAudioDevices();
        StatusBannerText = "Setup finished. Leyline is routing your sound.";
    }

    /// <summary>
    /// Where each channel is heard. The first listening device plays the Personal mix; every other one gets a
    /// mix of its own (a device mix), and each channel sends to the devices ticked for it.
    /// </summary>
    private void ApplySetupHearing(SetupChoices choices)
    {
        // Places you listen with nothing ticked are dropped (the first one stays: it plays the Personal mix)
        var listening = choices.ListenDevices
            .Where((d, i) => i == 0 || choices.Hearing.Where(h => !h.Key.EndsWith("#set")).Any(h => h.Value.Contains(d.Id)))
            .ToList();
        if (listening.Count == 0)
            return;

        var first = listening[0];
        SelectedMonitorDevice = RenderDevicesWithNone.FirstOrDefault(d => d.Id == first.Id) ?? first;

        // One device mix per other listening device; device mixes for devices no longer listened on go
        var others = listening.Skip(1).ToList();
        foreach (var stale in MixBuses.Where(m => m.IsDeviceMix && !others.Any(o => o.Id == m.OutputDeviceId)).ToList())
        {
            MixBuses.Remove(stale);
            Config.MixBuses.Remove(stale);
            foreach (var ch in Config.Channels)
                ch.ExtraMixSends.Remove(stale.Id);
        }
        var deviceMixes = others.Select(device =>
        {
            var mix = MixBuses.FirstOrDefault(m => m.IsDeviceMix && m.OutputDeviceId == device.Id);
            if (mix == null)
            {
                mix = new OutputMixBusModel { Name = ShortDeviceName(device.Name), Icon = "", IsDeviceMix = true, OutputDeviceId = device.Id };
                MixBuses.Add(mix);
                Config.MixBuses.Add(mix);
            }
            return (Device: device, Mix: mix);
        }).ToList();

        foreach (var channel in Config.Channels)
        {
            string key = channel.SourceType == ChannelSourceType.MicrophoneInput
                ? SetupChoices.InputKey(channel.DeviceId)
                : channel.CableId;
            if (string.IsNullOrEmpty(key) || channel.IsHidden || !choices.Hearing.TryGetValue(key, out var heardOn))
                continue;   // not in the table (hidden): leave it as it is

            channel.PersonalMix.IsEnabled = heardOn.Contains(first.Id);
            if (channel.PersonalMix.IsEnabled)
                channel.PersonalMix.IsMuted = false;
            foreach (var (device, mix) in deviceMixes)
            {
                var sends = new Dictionary<string, MixSendState>(channel.ExtraMixSends);
                if (!sends.TryGetValue(mix.Id, out var send))
                    sends[mix.Id] = send = new MixSendState { Volume = 0.85f };
                send.IsEnabled = heardOn.Contains(device.Id);
                send.IsMuted = false;
                channel.ExtraMixSends = sends;
            }
            if (!channel.IsHidden)
                Engine.AddOrRestartChannel(channel);
        }

        ApplyDeviceMixes();
    }

    /// <summary>Starts the device mixes (each plays its channels to its own listening device).</summary>
    private void ApplyDeviceMixes()
    {
        Engine.SetDeviceMixes(MixBuses
            .Where(m => m.IsDeviceMix && !string.IsNullOrWhiteSpace(m.OutputDeviceId))
            .Select(m => new AudioEngine.DeviceMixSpec(m.Id, m.OutputDeviceId, () => m.IsMuted ? 0f : m.MasterVolume))
            .ToList());
    }

    /// <summary>"Headphones" from "Headphones (Arctis Nova Pro)".</summary>
    public static string ShortDeviceName(string name)
    {
        int paren = name.IndexOf(" (", StringComparison.Ordinal);
        return paren > 0 ? name[..paren] : name;
    }

    /// <summary>Takes a channel off the mixer (it keeps its settings) until an app is assigned to it.</summary>
    private void HideChannel(ChannelStripModel channel)
    {
        channel.IsHidden = true;
        Channels.Remove(channel);
        Engine.RemoveChannel(channel.Id);
    }

    /// <summary>Puts a hidden channel back on the mixer, where it sits in the saved order.</summary>
    private void ShowChannel(ChannelStripModel channel)
    {
        if (!channel.IsHidden)
            return;
        channel.IsHidden = false;
        int index = Config.Channels.Where(c => !c.IsHidden).ToList().IndexOf(channel);
        Channels.Insert(Math.Clamp(index, 0, Channels.Count), channel);
        EnsureChannelBoundToCable(channel);
        Engine.AddOrRestartChannel(channel);
    }

    /// <summary>"Finish later": show the setup again on the next start.</summary>
    public void PostponeFirstStartSetup()
    {
        Config.SetupPostponed = true;
        SaveConfig();
    }

    /// <summary>"Skip setup for good": don't show the setup again.</summary>
    public void SkipFirstStartSetup()
    {
        Config.SetupCompleted = true;
        SaveConfig();
    }
}
