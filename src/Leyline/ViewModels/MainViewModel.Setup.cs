using Leyline.Audio;
using Leyline.Models;
using Leyline.Services;
using Leyline.VirtualAudio;

namespace Leyline.ViewModels;

/// <summary>An app channel the first-start setup can create: its preset, and the apps routed to it.</summary>
public sealed class SetupAppChannel
{
    public required string PresetKey { get; init; }
    public required string CableId { get; init; }
    public required string Name { get; init; }
    public required string Icon { get; init; }
    public required string Description { get; init; }
    public bool IsSelected { get; set; }
    public List<(string AppName, string ProcessName)> Apps { get; } = new();

    // Where its sound goes
    public bool HearInHeadphones { get; set; } = true;
    public bool SendToStream { get; set; } = true;
}

/// <summary>What the person chose in the first-start setup.</summary>
public sealed class SetupChoices
{
    public List<AudioDeviceInfo> Inputs { get; } = new();
    public List<AudioDeviceInfo> ListenDevices { get; } = new();
    public List<SetupAppChannel> AppChannels { get; } = new();
    public bool SystemHearInHeadphones { get; set; } = true;
    public bool SystemSendToStream { get; set; }
    public bool MakeSystemDefault { get; set; } = true;
    public bool MakeMicrophoneDefaultForVoice { get; set; }
}

public sealed partial class MainViewModel
{
    /// <summary>The first-start setup runs until it is finished (or skipped for good).</summary>
    public bool NeedsFirstStartSetup => !Config.SetupCompleted;

    /// <summary>Microphones and instruments the setup offers: active recording devices that are not Leyline's.</summary>
    public List<AudioDeviceInfo> SetupInputChoices() =>
        CaptureDevices.Where(d => !d.IsNone && !IsLeylineDevice(d)).ToList();

    /// <summary>Where the person listens: active playback devices that are not Leyline's.</summary>
    public List<AudioDeviceInfo> SetupListenChoices() =>
        RenderDevices.Where(d => !d.IsNone && !IsLeylineDevice(d)).ToList();

    private static bool IsLeylineDevice(AudioDeviceInfo d) =>
        d.IsVirtual || d.Name.Contains($"({LeylineDriverService.DeviceName})", StringComparison.OrdinalIgnoreCase);

    /// <summary>The app channels the setup offers, with what is already set up ticked.</summary>
    public List<SetupAppChannel> SetupAppChannelChoices()
    {
        var list = new List<SetupAppChannel>
        {
            new() { PresetKey = "game", CableId = "Game", Name = "Game", Icon = "", Description = "Your games" },
            new() { PresetKey = "browser", CableId = "Browser", Name = "Browser", Icon = "", Description = "Chrome, Edge, Firefox and other browsers" },
            new() { PresetKey = "music", CableId = "Music", Name = "Music", Icon = "", Description = "Spotify and other music players" },
            new() { PresetKey = "voice chat", CableId = "VoiceChat", Name = "Voice Chat", Icon = "", Description = "Discord, Teams and other calls" },
        };
        foreach (var choice in list)
        {
            var existing = FindCableChannel(choice.CableId);
            if (existing == null)
                continue;
            choice.IsSelected = true;
            choice.HearInHeadphones = existing.PersonalMix.IsEnabled && !existing.PersonalMix.IsMuted;
            choice.SendToStream = existing.StreamMix.IsEnabled && !existing.StreamMix.IsMuted;
            foreach (var app in existing.AssignedApps)
                choice.Apps.Add((app.AppName, app.ProcessName));
        }
        return list;
    }

    /// <summary>Apps the picker offers: the ones playing sound right now, then ones Leyline has seen before.</summary>
    public (List<AudioSessionItem> Open, List<string> NotOpen) SetupAppPickerChoices()
    {
        RefreshActiveAppSessions();
        var open = ActiveAppSessions
            .Where(s => s.ProcessId != 0 && !string.IsNullOrWhiteSpace(s.ProcessName))
            .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var notOpen = Config.KnownSuggestedApps
            .Where(name => !open.Any(o => o.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (open, notOpen);
    }

    private ChannelStripModel? FindCableChannel(string cableId) =>
        Channels.FirstOrDefault(c => c.CableId.Equals(cableId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Applies the first-start setup: channels, apps, listening devices and Windows defaults.</summary>
    public void ApplyFirstStartSetup(SetupChoices choices)
    {
        // Microphones and instruments: each its own channel, named after the device
        foreach (var input in choices.Inputs)
        {
            if (Channels.Any(c => c.SourceType == ChannelSourceType.MicrophoneInput &&
                                  c.DeviceId.Equals(input.Id, StringComparison.OrdinalIgnoreCase)))
                continue;
            var strip = ConfigService.CreatePresetChannel("microphone", AllDevices);
            strip.Name = input.Name;
            AddChannel(strip);
            ChangeChannelDevice(strip, input.Id);
        }

        // Where you listen: the first device plays the Personal mix, the others play it too
        if (choices.ListenDevices.Count > 0)
        {
            SelectedMonitorDevice = RenderDevicesWithNone.FirstOrDefault(d => d.Id == choices.ListenDevices[0].Id)
                                    ?? choices.ListenDevices[0];
            if (MixBuses.Count > 0)
            {
                var personal = MixBuses[0];
                foreach (var extra in choices.ListenDevices.Skip(1))
                {
                    if (!personal.ExtraOutputDeviceIds.Contains(extra.Id, StringComparer.OrdinalIgnoreCase))
                        personal.ExtraOutputDeviceIds.Add(extra.Id);
                }
                ApplyMixExtraOutputs(0);
            }
        }

        // System: everything not sent to another channel
        var system = FindCableChannel("System");
        if (system != null)
            ApplyHearing(system, choices.SystemHearInHeadphones, choices.SystemSendToStream);

        // App channels and their apps
        foreach (var choice in choices.AppChannels.Where(c => c.IsSelected))
        {
            var channel = FindCableChannel(choice.CableId);
            if (channel == null)
            {
                channel = ConfigService.CreatePresetChannel(choice.PresetKey, AllDevices);
                channel.AssignedApps.Clear();
                AddChannel(channel);
            }

            foreach (var (appName, processName) in choice.Apps)
            {
                uint pid = ActiveAppSessions.FirstOrDefault(s =>
                    s.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))?.ProcessId ?? 0;
                AddAppToChannel(channel, appName, processName, pid);
            }

            ApplyHearing(channel, choice.HearInHeadphones, choice.SendToStream);
        }

        // Windows defaults: everything plays through System, and voice apps can use Leyline's Microphone
        if (choices.MakeSystemDefault && LeylineCableService.FindEndpointId("System") is { } systemId)
            EndpointNames.SetDefault(systemId, communications: false);
        if (choices.MakeMicrophoneDefaultForVoice)
        {
            var mic = AllDevices.FirstOrDefault(d => d.Kind == AudioEndpointKind.CaptureInput &&
                d.Name.StartsWith("Microphone (" + LeylineDriverService.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (mic != null)
                EndpointNames.SetDefault(mic.Id, communications: true);
        }

        Config.SetupCompleted = true;
        UpdateChannelRoutedAppCounts();
        SaveConfig();
        RefreshAudioDevices();
        StatusBannerText = "Setup finished. Leyline is routing your sound.";
    }

    public bool FirstStartSetupWasPostponed => Config.SetupPostponed;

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

    private void ApplyHearing(ChannelStripModel channel, bool headphones, bool stream)
    {
        channel.PersonalMix.IsEnabled = headphones;
        if (headphones) channel.PersonalMix.IsMuted = false;
        channel.StreamMix.IsEnabled = stream;
        if (stream) channel.StreamMix.IsMuted = false;
        Engine.AddOrRestartChannel(channel);
    }
}
