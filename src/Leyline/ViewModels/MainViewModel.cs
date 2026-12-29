using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Leyline.Audio;
using Leyline.Models;
using Leyline.Services;
using Leyline.Vst;

namespace Leyline.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherQueue? _dispatcherQueue;
    private readonly ConfigAutoSaver? _autoSaver;

    // View-model settings that write straight to Config without saving it
    private static readonly HashSet<string> AutoSavedViewModelProperties =
    [
        nameof(MonitorMasterVolume), nameof(StreamMasterVolume),
        nameof(IsMonitorMasterMuted), nameof(IsStreamMasterMuted)
    ];
    // Meters update on the UI's frame callback, at most this often (120 per second)
    private const double MinMeterIntervalMs = 8.0;
    private TimeSpan _lastMeterFrame;
    private readonly DispatcherTimer _sessionPollTimer;

    private AudioDeviceInfo? _selectedMonitorDevice;
    private AudioDeviceInfo? _selectedStreamDevice;
    private float _monitorMasterPeakL;
    private float _monitorMasterPeakR;
    private float _streamMasterPeakL;
    private float _streamMasterPeakR;
    private string _statusBannerText = "Leyline Audio Engine Active • 48kHz / 32-bit Float";
    private bool _isRecordingStream;
    private bool _isDriverBranded;
    private bool _driverNeedsAttention;
    private string _driverActionText = "Install Leyline Virtual Audio (UAC)";
    private string _driverStatusText = "Checking Leyline Virtual Audio...";
    private int _selectedTabIndex;
    private int _listeningMixIndex;
    private bool _isSettingsOpen;
    private int _selectedSettingsTabIndex = 2;

    // Create Channel Popover State (Screenshot 3)
    private bool _isCreateChannelPopoverOpen;
    private string _createChannelSearchQuery = string.Empty;

    // Channel Configuration Modal State (Screenshot 2)
    private bool _isChannelConfigModalOpen;
    private ChannelStripModel? _selectedConfigChannel;
    private bool _isMixConfigModalOpen;
    private OutputMixBusModel? _selectedConfigMix;
    private int _selectedConfigMixIndex = -1;
    private string _selectedMixMainOutputText = string.Empty;

    // The engine has four mixes (Personal, Stream, Discord Record, Mic Rec); custom mixes have no outputs yet
    private const int EngineMixCount = 4;
    private int _selectedChannelConfigTabIndex; // 0: Apps, 1: Audio effects
    private bool _isAddAppPickerOpen;

    // Compact Mini-Mixer Mode (Screenshot 5)
    private bool _isCompactMode;

    public AudioEngine Engine { get; }
    public AppConfig Config { get; private set; }
    public TrayIconService Tray { get; }
    public Func<bool>? IsAnyPopupOpen { get; set; }
    private bool _isPollingSessions;

    public ObservableCollection<OutputMixBusModel> MixBuses { get; } = new();
    public ObservableCollection<ChannelStripModel> Channels { get; } = new();

    // Strictly separated device lists (with "None" at index 0)
    public ObservableCollection<AudioDeviceInfo> AllDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> CaptureDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> CaptureDevicesWithNone { get; } = new();
    public ObservableCollection<AudioDeviceInfo> RenderDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> RenderDevicesWithNone { get; } = new();

    /// <summary>Where you listen: real playback devices (headphones, speakers), never "None" and never Leyline's own.</summary>
    public ObservableCollection<AudioDeviceInfo> ListenDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> VirtualDevices { get; } = new();
    public ObservableCollection<AudioDeviceInfo> VirtualDevicesWithNone { get; } = new();

    public ObservableCollection<AudioSessionItem> ActiveAppSessions { get; } = new();

    // Filtered collections for "+ Create channel" Popover (Screenshot 3)
    public ObservableCollection<AudioDeviceInfo> FilteredPopoverInputDevices { get; } = new();
    public ObservableCollection<AudioSessionItem> FilteredPopoverActiveApps { get; } = new();
    public ObservableCollection<string> FilteredPopoverSuggestedApps { get; } = new();

    // VST Collections for FX Rack & Settings -> Manage plugins
    public ObservableCollection<VstPluginInfo> DiscoveredVstPlugins { get; } = new();
    public ObservableCollection<VstPluginInfo> ScannedEffectPlugins { get; } = new();
    public ObservableCollection<VstPluginInfo> BrokenPlugins { get; } = new();
    public ObservableCollection<VstPluginInfo> VirtualInstrumentPlugins { get; } = new();

    public bool IsLightMode
    {
        get => Config.IsLightMode;
        set
        {
            if (Config.IsLightMode != value)
            {
                Config.IsLightMode = value;
                ThemeService.ApplyTheme(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThemeButtonText));
                OnPropertyChanged(nameof(ThemeModeBadgeText));
                SaveConfig();
            }
        }
    }

    public string ThemeButtonText => IsLightMode ? "🌙  Switch to Material Dark" : "☀️  Switch to Material Light";
    public string ThemeModeBadgeText => IsLightMode ? "Material 3 Light" : "Material 3 Dark";

    public int ListeningMixIndex
    {
        get => _listeningMixIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, Math.Max(0, MixBuses.Count - 1));
            if (SetProperty(ref _listeningMixIndex, clamped))
            {
                Config.ListeningMixIndex = _listeningMixIndex;
                for (int i = 0; i < MixBuses.Count; i++)
                    MixBuses[i].IsListeningTarget = (i == _listeningMixIndex);

                Engine.SetListeningMixIndex(_listeningMixIndex);
                UpdateMixOutputCounts();
                SaveConfig();
            }
        }
    }

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set => SetProperty(ref _isSettingsOpen, value);
    }

    public int SelectedSettingsTabIndex
    {
        get => _selectedSettingsTabIndex;
        set => SetProperty(ref _selectedSettingsTabIndex, value);
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set => SetProperty(ref _selectedTabIndex, value);
    }

    public bool IsCreateChannelPopoverOpen
    {
        get => _isCreateChannelPopoverOpen;
        set
        {
            if (SetProperty(ref _isCreateChannelPopoverOpen, value) && value)
            {
                CreateChannelSearchQuery = string.Empty;
                RefreshActiveAppSessions();
                UpdatePopoverFilteredItems();
            }
        }
    }

    public string CreateChannelSearchQuery
    {
        get => _createChannelSearchQuery;
        set
        {
            if (SetProperty(ref _createChannelSearchQuery, value))
                UpdatePopoverFilteredItems();
        }
    }

    public bool IsChannelConfigModalOpen
    {
        get => _isChannelConfigModalOpen;
        set
        {
            if (SetProperty(ref _isChannelConfigModalOpen, value) && !value)
                IsAddAppPickerOpen = false;
        }
    }

    public ChannelStripModel? SelectedConfigChannel
    {
        get => _selectedConfigChannel;
        set => SetProperty(ref _selectedConfigChannel, value);
    }

    // ---- Mix settings window (pencil on a mix header): name, icon, extra outputs ----

    public bool IsMixConfigModalOpen
    {
        get => _isMixConfigModalOpen;
        set => SetProperty(ref _isMixConfigModalOpen, value);
    }

    public OutputMixBusModel? SelectedConfigMix
    {
        get => _selectedConfigMix;
        private set => SetProperty(ref _selectedConfigMix, value);
    }

    /// <summary>Where the selected mix plays without extra outputs (listening device, its cable).</summary>
    public string SelectedMixMainOutputText
    {
        get => _selectedMixMainOutputText;
        private set => SetProperty(ref _selectedMixMainOutputText, value);
    }

    public ObservableCollection<AudioDeviceInfo> SelectedMixExtraOutputs { get; } = new();

    /// <summary>Output devices that can be added to the selected mix.</summary>
    public ObservableCollection<AudioDeviceInfo> MixOutputChoices { get; } = new();

    public bool SelectedMixHasNoExtraOutputs => SelectedMixExtraOutputs.Count == 0;

    public void OpenMixConfig(int mixIndex)
    {
        if (mixIndex < 0 || mixIndex >= MixBuses.Count)
            return;
        _selectedConfigMixIndex = mixIndex;
        SelectedConfigMix = MixBuses[mixIndex];
        RefreshMixConfigLists();
        IsMixConfigModalOpen = true;
    }

    public void CloseMixConfig()
    {
        IsMixConfigModalOpen = false;
        SaveConfig();
    }

    public void AddMixExtraOutput(string deviceId)
    {
        if (SelectedConfigMix is not { } mix || string.IsNullOrWhiteSpace(deviceId) ||
            mix.ExtraOutputDeviceIds.Contains(deviceId, StringComparer.OrdinalIgnoreCase))
            return;
        mix.ExtraOutputDeviceIds.Add(deviceId);
        ApplyMixExtraOutputs(_selectedConfigMixIndex);
        RefreshMixConfigLists();
    }

    public void RemoveMixExtraOutput(string deviceId)
    {
        if (SelectedConfigMix is not { } mix)
            return;
        var existing = mix.ExtraOutputDeviceIds.FirstOrDefault(id => id.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
            return;
        mix.ExtraOutputDeviceIds.Remove(existing);
        ApplyMixExtraOutputs(_selectedConfigMixIndex);
        RefreshMixConfigLists();
    }

    // Saved extra outputs of every mix (startup, configuration import)
    private void ApplyAllMixExtraOutputs()
    {
        for (int i = 0; i < EngineMixCount; i++)
            Engine.SetMixExtraOutputs(i, i < MixBuses.Count ? MixBuses[i].ExtraOutputDeviceIds : []);
        UpdateMixOutputCounts();
    }

    private void ApplyMixExtraOutputs(int mixIndex)
    {
        if (mixIndex >= 0 && mixIndex < Math.Min(EngineMixCount, MixBuses.Count))
            Engine.SetMixExtraOutputs(mixIndex, MixBuses[mixIndex].ExtraOutputDeviceIds);
        UpdateMixOutputCounts();
    }

    /// <summary>Refreshes each mix header's "N outputs" from what the engine is playing to.</summary>
    public void UpdateMixOutputCounts()
    {
        for (int i = 0; i < MixBuses.Count; i++)
            MixBuses[i].OutputCount = i < EngineMixCount ? Engine.GetMixOutputCount(i) : 0;
    }

    private void RefreshMixConfigLists()
    {
        if (SelectedConfigMix is not { } mix)
            return;
        int index = _selectedConfigMixIndex;

        // Physical outputs only: playing a mix into a Leyline cable would feed it back into a channel
        var outputs = AudioEngine.EnumerateDevices().Where(d => d.Kind == AudioEndpointKind.RenderOutput).ToList();

        SelectedMixExtraOutputs.Clear();
        foreach (string id in mix.ExtraOutputDeviceIds)
        {
            SelectedMixExtraOutputs.Add(outputs.FirstOrDefault(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                                        ?? new AudioDeviceInfo { Id = id, Name = "Disconnected device", Kind = AudioEndpointKind.RenderOutput });
        }
        OnPropertyChanged(nameof(SelectedMixHasNoExtraOutputs));

        string listeningId = index == ListeningMixIndex ? Config.MonitorOutputDeviceId : string.Empty;
        MixOutputChoices.Clear();
        foreach (var device in outputs)
        {
            if (!mix.ExtraOutputDeviceIds.Contains(device.Id, StringComparer.OrdinalIgnoreCase) &&
                !device.Id.Equals(listeningId, StringComparison.OrdinalIgnoreCase))
                MixOutputChoices.Add(device);
        }

        var lines = new List<string>();
        if (index == ListeningMixIndex)
        {
            lines.Add(_selectedMonitorDevice is { IsNone: false } monitor
                ? $"You're listening to this mix on {monitor.Name}."
                : "You're listening to this mix, but no listening device is selected (top right).");
        }
        if (index == 1)
        {
            lines.Add(_selectedStreamDevice is { IsNone: false } stream
                ? $"Plays to {stream.Name}."
                : $"Plays to Stream Mix ({LeylineDriverService.DeviceName}) for OBS and other recording apps.");
        }
        if (index == 3)
            lines.Add($"Plays to Microphone ({LeylineDriverService.DeviceName}), the microphone for Discord and other voice apps.");
        if (index >= EngineMixCount)
            lines.Add("Custom mixes don't play anywhere yet.");
        if (lines.Count == 0)
            lines.Add("Click the mix to listen to it, or add an output below.");
        SelectedMixMainOutputText = string.Join("\n", lines);
    }

    public int SelectedChannelConfigTabIndex
    {
        get => _selectedChannelConfigTabIndex;
        set => SetProperty(ref _selectedChannelConfigTabIndex, value);
    }

    public bool IsAddAppPickerOpen
    {
        get => _isAddAppPickerOpen;
        set => SetProperty(ref _isAddAppPickerOpen, value);
    }

    public bool IsCompactMode
    {
        get => _isCompactMode;
        set => SetProperty(ref _isCompactMode, value);
    }

    public AudioDeviceInfo? SelectedMonitorDevice
    {
        get => _selectedMonitorDevice;
        set
        {
            if (value == null)
                return;   // the list is being refilled
            if (SetProperty(ref _selectedMonitorDevice, value))
            {
                string id = value?.Id ?? string.Empty;
                Config.MonitorOutputDeviceId = id;
                if (value is { IsNone: false })
                    Config.MonitorListenKind = value.ListenKind;
                Engine.SetMonitorOutputDevice(id);
                RefreshMainListenChoices();
                OnPropertyChanged();   // again, now that the list has it
                RefreshListeningRate();
                UpdateMixOutputCounts();
                SaveConfig();
            }
        }
    }

    public AudioDeviceInfo? SelectedStreamDevice
    {
        get => _selectedStreamDevice;
        set
        {
            if (SetProperty(ref _selectedStreamDevice, value))
            {
                string id = value?.Id ?? string.Empty;
                Config.StreamOutputDeviceId = id;
                Engine.SetStreamOutputDevice(id);
                UpdateMixOutputCounts();
                SaveConfig();
            }
        }
    }

    public float MonitorMasterVolume
    {
        get => Engine.MonitorMasterVolume;
        set
        {
            float clamped = Math.Clamp(value, 0f, Models.VolumeLimits.MaxGain);
            Engine.MonitorMasterVolume = clamped;
            Config.MonitorMasterVolume = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MonitorMasterPercent));
        }
    }

    public int MonitorMasterPercent => (int)Math.Round(MonitorMasterVolume * 100f);

    public float StreamMasterVolume
    {
        get => Engine.StreamMasterVolume;
        set
        {
            float clamped = Math.Clamp(value, 0f, Models.VolumeLimits.MaxGain);
            Engine.StreamMasterVolume = clamped;
            Config.StreamMasterVolume = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StreamMasterPercent));
        }
    }

    public int StreamMasterPercent => (int)Math.Round(StreamMasterVolume * 100f);

    public bool IsMonitorMasterMuted
    {
        get => Engine.IsMonitorMasterMuted;
        set
        {
            Engine.IsMonitorMasterMuted = value;
            Config.IsMonitorMasterMuted = value;
            OnPropertyChanged();
        }
    }

    public bool IsStreamMasterMuted
    {
        get => Engine.IsStreamMasterMuted;
        set
        {
            Engine.IsStreamMasterMuted = value;
            Config.IsStreamMasterMuted = value;
            OnPropertyChanged();
        }
    }

    public float MonitorMasterPeakL
    {
        get => _monitorMasterPeakL;
        set
        {
            if (SetProperty(ref _monitorMasterPeakL, value))
                OnPropertyChanged(nameof(MonitorMasterPeakLDouble));
        }
    }

    public double MonitorMasterPeakLDouble => _monitorMasterPeakL;

    public float MonitorMasterPeakR
    {
        get => _monitorMasterPeakR;
        set
        {
            if (SetProperty(ref _monitorMasterPeakR, value))
                OnPropertyChanged(nameof(MonitorMasterPeakRDouble));
        }
    }

    public double MonitorMasterPeakRDouble => _monitorMasterPeakR;

    public float StreamMasterPeakL
    {
        get => _streamMasterPeakL;
        set
        {
            if (SetProperty(ref _streamMasterPeakL, value))
                OnPropertyChanged(nameof(StreamMasterPeakLDouble));
        }
    }

    public double StreamMasterPeakLDouble => _streamMasterPeakL;

    public float StreamMasterPeakR
    {
        get => _streamMasterPeakR;
        set
        {
            if (SetProperty(ref _streamMasterPeakR, value))
                OnPropertyChanged(nameof(StreamMasterPeakRDouble));
        }
    }

    public double StreamMasterPeakRDouble => _streamMasterPeakR;

    public string StatusBannerText
    {
        get => _statusBannerText;
        set => SetProperty(ref _statusBannerText, value);
    }

    public bool IsRecordingStream
    {
        get => _isRecordingStream;
        set => SetProperty(ref _isRecordingStream, value);
    }

    public bool IsDriverBranded
    {
        get => _isDriverBranded;
        set => SetProperty(ref _isDriverBranded, value);
    }

    public string DriverStatusText
    {
        get => _driverStatusText;
        set => SetProperty(ref _driverStatusText, value);
    }

    /// <summary>True when the driver is missing, outdated or not running: the startup prompt is shown.</summary>
    public bool DriverNeedsAttention
    {
        get => _driverNeedsAttention;
        set => SetProperty(ref _driverNeedsAttention, value);
    }

    public string DriverActionText
    {
        get => _driverActionText;
        set => SetProperty(ref _driverActionText, value);
    }

    public bool MinimizeToTrayOnClose
    {
        get => Config.MinimizeToTrayOnClose;
        set
        {
            Config.MinimizeToTrayOnClose = value;
            OnPropertyChanged();
            SaveConfig();
        }
    }

    public bool ShowNotifications
    {
        get => Config.ShowNotifications;
        set
        {
            Config.ShowNotifications = value;
            OnPropertyChanged();
            SaveConfig();
        }
    }

    public bool StartWithWindows
    {
        get => Config.StartWithWindows;
        set
        {
            Config.StartWithWindows = value;
            StartupService.SetStartupEnabled(value, Config.StartMinimized);
            OnPropertyChanged();
            SaveConfig();
        }
    }

    // Commands
    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand ToggleCompactModeCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand CloseSettingsCommand { get; }
    public RelayCommand RefreshDevicesCommand { get; }
    public RelayCommand RefreshAppsCommand { get; }
    public RelayCommand ToggleMonitorMuteCommand { get; }
    public RelayCommand ToggleStreamMuteCommand { get; }
    public RelayCommand ToggleChannelInputMuteCommand { get; }
    public RelayCommand ToggleMixSendMuteCommand { get; }
    public RelayCommand ToggleMixSendEnabledCommand { get; }
    public RelayCommand RemoveChannelCommand { get; }
    public RelayCommand RemoveSelectedChannelCommand { get; }
    public RelayCommand CloseChannelConfigModalCommand { get; }
    public RelayCommand RemoveAssignedAppFromChannelCommand { get; }
    public RelayCommand ToggleRecordStreamCommand { get; }
    public RelayCommand RescanVstCommand { get; }
    public RelayCommand ToggleAllowBlockedPluginCommand { get; }
    public RelayCommand UnblockAllPluginsCommand { get; }
    public RelayCommand ProvisionDriverCommand { get; }
    public RelayCommand RestoreDriverCommand { get; }
    public RelayCommand CreateAppCaptureChannelCommand { get; }
    public RelayCommand ResetAppRouteCommand { get; }
    public RelayCommand RestoreDefaultChannelsCommand { get; }
    public RelayCommand OpenWindowsSoundSettingsCommand { get; }

    // Create Channel Popover Commands (Screenshot 3)
    public RelayCommand ToggleCreateChannelPopoverCommand { get; }
    public RelayCommand CreateChannelFromInputDeviceCommand { get; }
    public RelayCommand CreateChannelFromActiveAppCommand { get; }
    public RelayCommand CreateChannelFromSuggestedAppCommand { get; }
    public RelayCommand CreateEmptyChannelCommand { get; }
    public RelayCommand AddNewMixBusCommand { get; }

    public MainViewModel()
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        Config = ConfigService.LoadOrCreateDefault();
        Config.StartWithWindows = StartupService.IsStartupEnabled();
        _listeningMixIndex = Config.ListeningMixIndex;

        ThemeService.ApplyTheme(Config.IsLightMode);

        Engine = new AudioEngine
        {
            MonitorMasterVolume = Config.MonitorMasterVolume,
            StreamMasterVolume = Config.StreamMasterVolume,
            IsMonitorMasterMuted = Config.IsMonitorMasterMuted,
            IsStreamMasterMuted = Config.IsStreamMasterMuted
        };
        Engine.AttachMasterFx(Config.MonitorMasterFx, Config.StreamMasterFx);
        Engine.SetListeningMixIndex(_listeningMixIndex);

        Tray = new TrayIconService();

        ToggleThemeCommand = new RelayCommand(() => IsLightMode = !IsLightMode);
        ToggleCompactModeCommand = new RelayCommand(() => IsCompactMode = !IsCompactMode);
        OpenSettingsCommand = new RelayCommand(() => IsSettingsOpen = true);
        CloseSettingsCommand = new RelayCommand(() => IsSettingsOpen = false);

        RefreshDevicesCommand = new RelayCommand(RefreshAudioDevices);
        RefreshAppsCommand = new RelayCommand(RefreshActiveAppSessions);
        ToggleMonitorMuteCommand = new RelayCommand(() => IsMonitorMasterMuted = !IsMonitorMasterMuted);
        ToggleStreamMuteCommand = new RelayCommand(() => IsStreamMasterMuted = !IsStreamMasterMuted);

        ToggleChannelInputMuteCommand = new RelayCommand(p =>
        {
            if (p is ChannelStripModel ch)
            {
                ch.IsInputMuted = !ch.IsInputMuted;
                SaveConfig();
            }
        });

        ToggleMixSendMuteCommand = new RelayCommand(p =>
        {
            if (p is MixSendState send)
            {
                send.IsMuted = !send.IsMuted;
                SaveConfig();
            }
        });

        ToggleMixSendEnabledCommand = new RelayCommand(p =>
        {
            if (p is MixSendState send)
            {
                send.IsEnabled = !send.IsEnabled;
                SaveConfig();
            }
        });

        RemoveChannelCommand = new RelayCommand(p =>
        {
            if (p is ChannelStripModel ch)
            {
                ResetChannelAppsToWindowsDefault(ch);
                Engine.RemoveChannel(ch.Id);
                Channels.Remove(ch);
                Config.Channels.Remove(ch);
                if (SelectedConfigChannel == ch)
                    IsChannelConfigModalOpen = false;
                SaveConfig();
            }
        });

        RemoveSelectedChannelCommand = new RelayCommand(() =>
        {
            if (SelectedConfigChannel != null)
            {
                var ch = SelectedConfigChannel;
                IsChannelConfigModalOpen = false;
                SelectedConfigChannel = null;
                ResetChannelAppsToWindowsDefault(ch);
                Engine.RemoveChannel(ch.Id);
                Channels.Remove(ch);
                Config.Channels.Remove(ch);
                SaveConfig();
                StatusBannerText = $"Removed channel '{ch.Name}'.";
            }
        });

        CloseChannelConfigModalCommand = new RelayCommand(() => IsChannelConfigModalOpen = false);

        RemoveAssignedAppFromChannelCommand = new RelayCommand(p =>
        {
            if (p is AssignedAppModel app && SelectedConfigChannel != null)
            {
                if (app.ActiveProcessId != 0)
                    PolicyConfigClient.SetApplicationOutputEndpoint(app.ActiveProcessId, null);
                Config.SavedAppRoutes.Remove(app.ProcessName);
                SelectedConfigChannel.AssignedApps.Remove(app);
                SelectedConfigChannel.NotifyAppsChanged();
                Engine.AddOrRestartChannel(SelectedConfigChannel);
                SaveConfig();
            }
        });

        ToggleRecordStreamCommand = new RelayCommand(() =>
        {
            string path = Engine.ToggleStreamRecording();
            IsRecordingStream = Engine.IsRecordingStream;
            StatusBannerText = IsRecordingStream
                ? $"Recording Stream Mix to: {path}"
                : $"Saved Stream Mix recording: {path}";
        });

        RescanVstCommand = new RelayCommand(() => ScanVstPlugins(forceDeepProbe: true));

        ToggleAllowBlockedPluginCommand = new RelayCommand(p =>
        {
            if (p is VstPluginInfo plugin)
            {
                plugin.IsUserAllowedOverride = !plugin.IsUserAllowedOverride;
                if (plugin.IsUserAllowedOverride)
                {
                    if (!Config.AllowedBlockedVstPaths.Contains(plugin.FilePath, StringComparer.OrdinalIgnoreCase))
                        Config.AllowedBlockedVstPaths.Add(plugin.FilePath);
                }
                else
                {
                    Config.AllowedBlockedVstPaths.RemoveAll(x => x.Equals(plugin.FilePath, StringComparison.OrdinalIgnoreCase));
                }
                RebuildUsableVstList();
                SaveConfig();
                StatusBannerText = plugin.IsUserAllowedOverride
                    ? $"Allowed '{plugin.Name}' for use in channel FX chains."
                    : $"Blocked '{plugin.Name}'.";
            }
        });

        UnblockAllPluginsCommand = new RelayCommand(() =>
        {
            foreach (var p in BrokenPlugins.Concat(VirtualInstrumentPlugins))
            {
                p.IsUserAllowedOverride = true;
                if (!Config.AllowedBlockedVstPaths.Contains(p.FilePath, StringComparer.OrdinalIgnoreCase))
                    Config.AllowedBlockedVstPaths.Add(p.FilePath);
            }
            RebuildUsableVstList();
            SaveConfig();
            StatusBannerText = "Unblocked all broken & virtual instrument plugins for FX chain use.";
        });

        ProvisionDriverCommand = new RelayCommand(() => ExecuteDriverAction(true));
        RestoreDriverCommand = new RelayCommand(() => ExecuteDriverAction(false));

        CreateAppCaptureChannelCommand = new RelayCommand(p =>
        {
            if (p is AudioSessionItem app)
                AddDirectAppChannel(app);
        });

        ResetAppRouteCommand = new RelayCommand(p =>
        {
            if (p is AudioSessionItem app)
            {
                if (PolicyConfigClient.SetApplicationOutputEndpoint(app.ProcessId, null))
                {
                    StatusBannerText = $"Reset {app.DisplayName} to Windows Default Output";
                    RefreshActiveAppSessions();
                }
            }
        });

        RestoreDefaultChannelsCommand = new RelayCommand(() =>
        {
            var fresh = ConfigService.CreateDefaultConfig();
            foreach (var old in Channels.ToList())
                Engine.RemoveChannel(old.Id);

            Config.Channels = fresh.Channels;
            InitializeChannels();
            SaveConfig();
            StatusBannerText = "Restored default System channel configuration.";
        });

        OpenWindowsSoundSettingsCommand = new RelayCommand(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });
            }
            catch { }
        });

        // Create Channel Popover Commands (Screenshot 3)
        ToggleCreateChannelPopoverCommand = new RelayCommand(() => IsCreateChannelPopoverOpen = !IsCreateChannelPopoverOpen);

        CreateChannelFromInputDeviceCommand = new RelayCommand(p =>
        {
            if (p is AudioDeviceInfo dev && dev.Kind == AudioEndpointKind.CaptureInput)
            {
                var strip = new ChannelStripModel
                {
                    Name = dev.Name,
                    Icon = "🎙️",
                    AccentHex = "#448AFF",
                    SourceType = ChannelSourceType.MicrophoneInput,
                    DeviceId = dev.Id,
                    DeviceName = dev.Name,
                    InputVolume = 0.90f,
                    // Muted in Personal Mix by default so user doesn't hear mic bleed
                    PersonalMix = new MixSendState { IsEnabled = true, Volume = 0.85f, IsMuted = true },
                    StreamMix = new MixSendState { IsEnabled = true, Volume = 0.90f, IsMuted = false },
                    DiscordMix = new MixSendState { IsEnabled = false, Volume = 0.85f, IsMuted = false },
                    MicRecMix = new MixSendState { IsEnabled = true, Volume = 0.90f, IsMuted = false }
                };
                strip.Dsp.GateEnabled = true;
                AddChannel(strip);
                IsCreateChannelPopoverOpen = false;
                StatusBannerText = $"Added Input Device channel: {dev.Name}";
            }
        });

        CreateChannelFromActiveAppCommand = new RelayCommand(p =>
        {
            if (p is AudioSessionItem app)
            {
                IsCreateChannelPopoverOpen = false;
                AddDirectAppChannel(app);
            }
        });

        CreateChannelFromSuggestedAppCommand = new RelayCommand(p =>
        {
            if (p is string appName && !string.IsNullOrWhiteSpace(appName))
            {
                IsCreateChannelPopoverOpen = false;
                var strip = new ChannelStripModel
                {
                    Name = appName,
                    Icon = "🎮",
                    AccentHex = "#8D3B3B",
                    SourceType = ChannelSourceType.AppGroupChannel,
                    DeviceId = string.Empty,
                    DeviceName = "Direct App Capture",
                    InputVolume = 0.90f
                };
                strip.AssignedApps.Add(new AssignedAppModel
                {
                    AppName = appName,
                    ProcessName = appName,
                    IconEmoji = "🎮"
                });
                strip.NotifyAppsChanged();
                AddChannel(strip);
                OpenChannelConfig(strip, 0);
            }
        });

        CreateEmptyChannelCommand = new RelayCommand(() =>
        {
            IsCreateChannelPopoverOpen = false;
            var strip = new ChannelStripModel
            {
                Name = $"Custom Channel {Channels.Count + 1}",
                Icon = "🎚️",
                AccentHex = "#7C4DFF",
                SourceType = ChannelSourceType.AppGroupChannel,
                DeviceId = string.Empty,
                DeviceName = "None",
                InputVolume = 0.90f
            };
            AddChannel(strip);
            OpenChannelConfig(strip, 0);
        });

        AddNewMixBusCommand = new RelayCommand(() =>
        {
            var newBus = new OutputMixBusModel
            {
                Name = $"Bus {BusCount() + 1}",
                Icon = "🔊"
            };
            MixBuses.Add(newBus);
            Config.MixBuses.Add(newBus);
            SaveConfig();
            StatusBannerText = $"Created output mix bus: {newBus.Name}";
        });

        RefreshAudioDevices();
        LeylineCableService.Host.EndpointsChanged += OnCableEndpointsChanged;
        ConnectMixOutputCables();
        InitializeChannels();
        ApplyAllMixExtraOutputs();
        ApplyDeviceMixes();
        NumberBuses();

        if (_dispatcherQueue != null)
        {
            _autoSaver = new ConfigAutoSaver(_dispatcherQueue, SaveConfig);
            PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != null && AutoSavedViewModelProperties.Contains(e.PropertyName))
                    _autoSaver.ScheduleSave();
            };
        }
        SaveConfig();   // record the channels' cable bindings; also starts the auto-save watch
        RefreshDriverStatus();
        RefreshActiveAppSessions();
        ScanVstPlugins(forceDeepProbe: false);

        CompositionTarget.Rendering += OnRenderingMeters;

        _sessionPollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4.0)
        };
        _sessionPollTimer.Tick += (_, _) =>
        {
            if (IsAnyPopupOpen?.Invoke() == true)
                return;
            RefreshActiveAppSessionsBackground();
            RefreshListeningRate();
        };
        _sessionPollTimer.Start();
    }

    public void OpenChannelConfig(ChannelStripModel channel, int tabIndex = 0)
    {
        SelectedConfigChannel = channel;
        SelectedChannelConfigTabIndex = tabIndex;
        RefreshChannelAppAvailabilities(channel);
        IsChannelConfigModalOpen = true;
    }

    public void MoveChannel(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || oldIndex >= Channels.Count || newIndex < 0 || newIndex >= Channels.Count || oldIndex == newIndex)
            return;

        // Config.Channels also holds hidden channels: move by item, next to the channel it now sits before/after
        var item = Channels[oldIndex];
        var target = Channels[newIndex];
        Channels.Move(oldIndex, newIndex);
        Config.Channels.Remove(item);
        int at = Config.Channels.IndexOf(target);
        Config.Channels.Insert(newIndex > oldIndex ? at + 1 : at, item);
        SaveConfig();
    }

    public void RefreshAudioDevices() => RefreshAudioDevices(AudioEngine.EnumerateDevices());

    /// <summary>Fills the device lists from devices already looked up (the lookup can wait on Windows' audio service).</summary>
    private void RefreshAudioDevices(List<AudioDeviceInfo> devices)
    {
        AllDevices.Clear();
        CaptureDevices.Clear();
        CaptureDevicesWithNone.Clear();
        RenderDevices.Clear();
        RenderDevicesWithNone.Clear();
        ListenDevices.Clear();
        VirtualDevices.Clear();
        VirtualDevicesWithNone.Clear();

        var noneCapture = AudioDeviceInfo.CreateNone("None");
        var noneRender = AudioDeviceInfo.CreateNone("None (Monitoring Off)");
        var noneVirtual = AudioDeviceInfo.CreateNone("None (Direct App Capture Only)");

        CaptureDevicesWithNone.Add(noneCapture);
        RenderDevicesWithNone.Add(noneRender);
        VirtualDevicesWithNone.Add(noneVirtual);

        foreach (var d in devices)
        {
            AllDevices.Add(d);
            if (d.Kind == AudioEndpointKind.CaptureInput)
            {
                // Leyline's own recording devices carry its mixes, so they are never an input (sound would come back)
                if (!IsLeylineDevice(d))
                {
                    CaptureDevices.Add(d);
                    CaptureDevicesWithNone.Add(d);
                }
            }
            else
            {
                RenderDevices.Add(d);
                RenderDevicesWithNone.Add(d);
                if (!d.IsNone && !IsLeylineDevice(d))
                    ListenDevices.Add(d);
            }

            if (d.IsVirtual && d.Kind != AudioEndpointKind.CaptureInput)
            {
                VirtualDevices.Add(d);
                VirtualDevicesWithNone.Add(d);
            }
        }

        // You always hear the mix somewhere: the device you picked, else Windows' default playback device (when that
        // is one of Leyline's own, the first real one). A picked device that is unplugged stays saved for when it's back.
        var picked = ListenDevices.FirstOrDefault(d => d.Id == Config.MonitorOutputDeviceId);
        if (picked != null)
            Config.MonitorListenKind = picked.ListenKind;
        _selectedMonitorDevice = picked
            ?? ListenDevices.FirstOrDefault(d => d.ListenKind == Config.MonitorListenKind && d.ListenKind != ListenKind.Other && !d.IsVirtual)
            ?? ListenDevices.FirstOrDefault(d => d.IsDefault)
            ?? ListenDevices.FirstOrDefault(d => d.ListenKind != ListenKind.Other && !d.IsVirtual)
            ?? ListenDevices.FirstOrDefault(d => !d.IsVirtual)
            ?? ListenDevices.FirstOrDefault()
            ?? noneRender;
        if (string.IsNullOrWhiteSpace(Config.MonitorOutputDeviceId) && !_selectedMonitorDevice.IsNone)
        {
            Config.MonitorOutputDeviceId = _selectedMonitorDevice.Id;
            Config.MonitorListenKind = _selectedMonitorDevice.ListenKind;
        }
        RememberListenKinds();
        RefreshMainListenChoices();
        OnPropertyChanged(nameof(SelectedMonitorDevice));
        RefreshListeningRate();

        _selectedStreamDevice = string.IsNullOrWhiteSpace(Config.StreamOutputDeviceId)
            ? noneRender
            : (RenderDevicesWithNone.FirstOrDefault(d => d.Id == Config.StreamOutputDeviceId) ?? noneRender);
        OnPropertyChanged(nameof(SelectedStreamDevice));

        Engine.SetMonitorOutputDevice(_selectedMonitorDevice?.Id);
        Engine.SetStreamOutputDevice(_selectedStreamDevice?.Id);
        UpdateMixOutputCounts();
        UpdatePopoverFilteredItems();
    }

    private void UpdatePopoverFilteredItems()
    {
        string q = (_createChannelSearchQuery ?? string.Empty).Trim();

        FilteredPopoverInputDevices.Clear();
        foreach (var d in CaptureDevices)
        {
            if (string.IsNullOrEmpty(q) || d.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                FilteredPopoverInputDevices.Add(d);
        }

        FilteredPopoverActiveApps.Clear();
        foreach (var a in ActiveAppSessions)
        {
            if (string.IsNullOrEmpty(q) ||
                a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPopoverActiveApps.Add(a);
            }
        }

        FilteredPopoverSuggestedApps.Clear();
        foreach (var s in Config.KnownSuggestedApps)
        {
            if (string.IsNullOrEmpty(q) || s.Contains(q, StringComparison.OrdinalIgnoreCase))
                FilteredPopoverSuggestedApps.Add(s);
        }
    }

    private void InitializeChannels()
    {
        MixBuses.Clear();
        if (Config.MixBuses.Count == 0)
            Config.MixBuses = ConfigService.CreateDefaultMixBuses();
        for (int i = 0; i < Config.MixBuses.Count; i++)
        {
            Config.MixBuses[i].IsListeningTarget = (i == _listeningMixIndex);
            MixBuses.Add(Config.MixBuses[i]);
        }

        Channels.Clear();
        foreach (var ch in Config.Channels)
        {
            if (ch.IsHidden)
                continue;   // off the mixer until an app is assigned to it
            EnsureChannelBoundToCable(ch);
            ch.NotifyAppsChanged();
            ch.NotifyFxChanged();
            Channels.Add(ch);
            Engine.AddOrRestartChannel(ch);
        }
    }

    private void ResetChannelAppsToWindowsDefault(ChannelStripModel channel)
    {
        if (channel.TargetProcessId != 0)
            PolicyConfigClient.SetApplicationOutputEndpoint(channel.TargetProcessId, null);

        foreach (var app in channel.AssignedApps)
        {
            if (app.ActiveProcessId != 0)
                PolicyConfigClient.SetApplicationOutputEndpoint(app.ActiveProcessId, null);
            Config.SavedAppRoutes.Remove(app.ProcessName);
        }
    }

    /// <summary>
    /// Binds a channel to its Leyline cable: the channel reads the cable, and DeviceId is the cable's playback
    /// device, where the channel's apps are routed. Channels without a cable fall back to per-app capture.
    /// </summary>
    private void EnsureChannelBoundToCable(ChannelStripModel channel)
    {
        if (channel.IsHardwareInput)
            return;

        // Channels from older configs (and app channels) get a cable from their name.
        if (string.IsNullOrWhiteSpace(channel.CableId))
        {
            string? guess = GuessCableForChannel(channel.Name);
            // Stream Apps came later: only one channel can read it, so a second streaming channel stays without
            if (guess == "StreamApps" && Config.Channels.Any(c => c != channel && c.CableId == guess))
                guess = null;
            channel.CableId = guess ?? string.Empty;
        }

        var cable = LeylineCableService.Find(channel.CableId);
        if (cable == null || cable.IsMixOutput)
        {
            channel.CableId = string.Empty;
            // Drop a device left over from Leyline's former virtual devices.
            if (!string.IsNullOrWhiteSpace(channel.DeviceId) && !RenderDevices.Any(d => d.Id == channel.DeviceId))
            {
                channel.DeviceId = string.Empty;
                channel.DeviceName = "None (Direct App Capture)";
            }
            return;
        }

        // The channel reads the cable itself; DeviceId (its playback device, where its apps are routed) appears once
        // Windows has created the cable's device (OnCableEndpointsChanged binds again then)
        channel.DeviceId = LeylineCableService.FindEndpointId(cable.Id) ?? string.Empty;
        channel.DeviceName = $"{cable.DisplayName} ({LeylineDriverService.DeviceName})";
    }

    private static string? GuessCableForChannel(string name)
    {
        bool Has(string word) => name.Contains(word, StringComparison.OrdinalIgnoreCase);

        if (Has("System")) return "System";
        if (Has("Game")) return "Game";
        if (Has("Browser") || Has("Chrome") || Has("Firefox") || Has("Edge")) return "Browser";
        if (Has("Music") || Has("Spotify")) return "Music";
        if (Has("Voice") || Has("Discord")) return "VoiceChat";
        if (Has("OBS") || name.Trim().Equals("Stream", StringComparison.OrdinalIgnoreCase)) return "StreamApps";
        return null;
    }

    /// <summary>
    /// Points the mixes at their cables: the Stream Mix plays into "Stream Mix" (for OBS) unless another Stream
    /// output is chosen, and the Mic Rec mix plays into "Microphone" (for Discord and other voice apps).
    /// </summary>
    private void ConnectMixOutputCables()
    {
        Engine.SetStreamMixCableDevice(LeylineCableService.CableDeviceId(LeylineCableService.StreamMixCableId));
        Engine.SetMicRecOutputDevice(LeylineCableService.CableDeviceId(LeylineCableService.MicrophoneCableId));
        Engine.SetDiscordOutputDevice(LeylineCableService.CableDeviceId(LeylineCableService.DiscordRecordCableId));
    }

    // Windows created (or removed) the cables' devices: route each channel's apps to its cable again
    // Windows' audio service can take many seconds to answer while it adds the sound card's devices, so the lookup
    // runs here in the background and the window only fills its lists once the answer is in (it froze otherwise).
    private int _endpointRefreshVersion;

    private void OnCableEndpointsChanged()
    {
        int version = Interlocked.Increment(ref _endpointRefreshVersion);
        Task.Run(() =>
        {
            var devices = AudioEngine.EnumerateDevices();
            if (version != Volatile.Read(ref _endpointRefreshVersion))
                return;   // a newer change is already being looked up
            _dispatcherQueue?.TryEnqueue(() => ApplyCableEndpoints(devices, version));
        });
    }

    private void ApplyCableEndpoints(List<AudioDeviceInfo> devices, int version)
    {
        if (version != Volatile.Read(ref _endpointRefreshVersion))
            return;
        RefreshAudioDevices(devices);
        lock (_routeLock)
            _routeRetryAfter.Clear();   // devices just appeared: try the apps that failed again now
        BindAllChannelsToCables();
        RefreshDriverStatus();
        SaveConfig();
        if (_renderWatcher != null)
            CheckSavedDevices();
    }

    public void ChangeChannelDevice(ChannelStripModel channel, string? newDeviceId)
    {
        if (string.IsNullOrWhiteSpace(newDeviceId))
        {
            channel.DeviceId = string.Empty;
            channel.DeviceName = "None";
            if (channel.IsHardwareInput && channel.Name.StartsWith("Microphone", StringComparison.OrdinalIgnoreCase))
                channel.Name = "Microphone";
            Engine.AddOrRestartChannel(channel);
            SaveConfig();
            StatusBannerText = $"Unselected input device on '{channel.Name}'.";
            return;
        }

        var dev = AllDevices.FirstOrDefault(d => d.Id == newDeviceId);
        if (dev == null) return;

        // Enforce strict eCapture filtering on MicrophoneInput channels
        if (channel.SourceType == ChannelSourceType.MicrophoneInput && dev.Kind != AudioEndpointKind.CaptureInput)
        {
            StatusBannerText = "Microphone channels can only use Input Capture devices.";
            return;
        }

        channel.DeviceId = dev.Id;
        channel.DeviceName = dev.Name;
        if (channel.IsHardwareInput && channel.Name.StartsWith("Microphone", StringComparison.OrdinalIgnoreCase))
        {
            channel.Name = dev.Name;
        }

        Engine.AddOrRestartChannel(channel);
        UpdateChannelRoutedAppCounts();
        SaveConfig();
        StatusBannerText = $"Selected input device: {dev.Name}";
    }

    public void AddAppToChannel(ChannelStripModel channel, string appName, string processName, uint processId = 0)
    {
        string cleanProc = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (channel.AssignedApps.Any(a => a.ProcessName.Equals(cleanProc, StringComparison.OrdinalIgnoreCase)))
            return;

        EnsureChannelBoundToCable(channel);

        ShowChannel(channel);   // a hidden channel comes back once it has an app

        var item = new AssignedAppModel
        {
            AppName = appName,
            ProcessName = cleanProc,
            IsAvailable = processId != 0,
            ActiveProcessId = processId
        };
        channel.AssignedApps.Add(item);
        channel.NotifyAppsChanged();

        if (!Config.KnownSuggestedApps.Contains(cleanProc, StringComparer.OrdinalIgnoreCase))
            Config.KnownSuggestedApps.Add(cleanProc);

        // Route the chosen application directly to the channel's Leyline Virtual Audio playback device
        if (!string.IsNullOrWhiteSpace(channel.DeviceId))
        {
            Config.SavedAppRoutes[cleanProc] = channel.DeviceId;
            if (processId != 0)
            {
                PolicyConfigClient.SetApplicationOutputEndpoint(processId, channel.DeviceId);
            }
        }

        RefreshChannelAppAvailabilities(channel);
        Engine.AddOrRestartChannel(channel);
        SaveConfig();
        StatusBannerText = !string.IsNullOrWhiteSpace(channel.DeviceId)
            ? $"Routed '{appName}' → {channel.DeviceName} ({channel.Name})"
            : $"Added '{appName}' to channel '{channel.Name}'.";
    }

    private void RefreshChannelAppAvailabilities(ChannelStripModel channel)
    {
        foreach (var app in channel.AssignedApps)
        {
            var running = ActiveAppSessions.FirstOrDefault(s =>
                s.ProcessName.Equals(app.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayName.Contains(app.AppName, StringComparison.OrdinalIgnoreCase));

            if (running != null)
            {
                bool wasOffline = !app.IsAvailable || app.ActiveProcessId != running.ProcessId;
                app.IsAvailable = true;
                app.ActiveProcessId = running.ProcessId;

                // Automatically route newly launched or unassigned running apps to the channel's Leyline Virtual Audio device
                if (!string.IsNullOrWhiteSpace(channel.DeviceId) &&
                    (wasOffline || !string.Equals(running.CurrentEndpointId, channel.DeviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    QueueAppRoute(running, channel.DeviceId, channel.DeviceName, appRestarted: wasOffline);
                }
            }
            else
            {
                app.IsAvailable = false;
                app.ActiveProcessId = 0;
            }
        }
        channel.NotifyAppsChanged();
    }

    // ---- Routing apps without blocking the window ----------------------------------------------------------------

    private const int RouteRetrySeconds = 5;
    // A route that keeps failing (an anti-cheat game refusing the move, a device Windows hasn't finished) waits longer
    // after each try, up to this. Every try is a call into Windows' audio service, and a stream of them every few
    // seconds slowed Windows' own device setup 3 to 6 times (measured: 8 devices in 61 s without, 3.5 to 6.5 min with).
    private const int RouteRetryMaxSeconds = 300;
    private readonly Dictionary<(uint Pid, string Device), int> _routeFailures = new();
    private readonly object _routeLock = new();
    private readonly Dictionary<(uint Pid, string Device), DateTime> _routeRetryAfter = new();
    private readonly HashSet<(uint Pid, string Device)> _routesPending = new();
    private readonly HashSet<(uint Pid, string Device)> _routesDone = new();
    private readonly Dictionary<string, (string Device, string State, DateTime At)> _routeStatus = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each app Leyline moved (or is moving) to a channel's device, for the status popup.</summary>
    public List<(string App, string Device, string State)> AppRouteStatus()
    {
        lock (_routeLock)
            return _routeStatus.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value.Device, kv.Value.State)).ToList();
    }

    /// <summary>
    /// Sends a running app to a device on a background thread. Windows can take seconds to answer (longer when the
    /// device is going away), so this never runs on the UI thread. A device that isn't there is skipped, and a
    /// route that failed waits a few seconds before it is tried again (at once when Leyline's devices change).
    /// </summary>
    private void QueueAppRoute(AudioSessionItem session, string deviceId, string deviceName, bool appRestarted)
    {
        if (!AllDevices.Any(d => d.Id.Equals(deviceId, StringComparison.OrdinalIgnoreCase)))
            return;
        var key = (session.ProcessId, deviceId.ToLowerInvariant());
        lock (_routeLock)
        {
            // Windows keeps reporting an app's old device after a move that worked, so a move is done once per
            // running app: moving it again every poll restarted its sound each time (a crack every few seconds)
            if (appRestarted)
                _routesDone.Remove(key);
            if (_routesDone.Contains(key) ||
                _routesPending.Contains(key) ||
                (_routeRetryAfter.TryGetValue(key, out var after) && DateTime.UtcNow < after))
                return;
            _routesPending.Add(key);
            _routeStatus[session.ProcessName] = (deviceName, "Moving", DateTime.Now);
        }
        Task.Run(() =>
        {
            bool ok = false;
            // Already playing there (Chrome plays from a helper process, so moving the main one fails): leave it
            if (IsAppPlayingOn(session.ProcessName, deviceId))
            {
                ok = true;
            }
            else
            {
                try
                {
                    ok = PolicyConfigClient.SetApplicationOutputEndpoint(session.ProcessId, deviceId);
                }
                catch
                {
                }
                // Moving a playing app to another device can click: note each move to find repeats
                LeylineDriverService.Log($"moved {session.ProcessName} ({session.ProcessId}) from '{session.CurrentEndpointId}' to {deviceName} '{deviceId}': {(ok ? "ok" : "failed")}");
            }
            lock (_routeLock)
            {
                _routesPending.Remove(key);
                int failures = ok ? 0 : _routeFailures.GetValueOrDefault(key) + 1;
                // 5, 10, 20, 40 ... seconds, then every 5 minutes
                int wait = (int)Math.Min(RouteRetryMaxSeconds, RouteRetrySeconds * Math.Pow(2, Math.Max(0, failures - 1)));
                _routeStatus[session.ProcessName] = (deviceName, ok ? "On it" : $"Couldn't move it yet (tries again in {wait} s)", DateTime.Now);
                if (ok)
                {
                    _routeRetryAfter.Remove(key);
                    _routeFailures.Remove(key);
                    _routesDone.Add(key);
                }
                else
                {
                    _routeFailures[key] = failures;
                    _routeRetryAfter[key] = DateTime.UtcNow.AddSeconds(wait);
                }
            }
            if (ok)
                _dispatcherQueue?.TryEnqueue(() =>
                {
                    session.CurrentEndpointId = deviceId;
                    session.CurrentEndpointName = deviceName;
                });
        });
    }

    /// <summary>True when any process of this app has an audio session on the device (its sound already goes there).</summary>
    private static bool IsAppPlayingOn(string processName, string deviceId)
    {
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var device = enumerator.GetDevice(deviceId);
            var manager = device.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                uint pid = sessions[i].GetProcessID;
                if (pid == 0)
                    continue;
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                    if (process.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    // The process ended meanwhile
                }
            }
        }
        catch
        {
        }
        return false;
    }

    public void AddChannel(ChannelStripModel model)
    {
        EnsureChannelBoundToCable(model);
        Config.Channels.Add(model);
        Channels.Add(model);
        Engine.AddOrRestartChannel(model);
        SaveConfig();
    }

    public void CreatePresetChannel(string presetKey)
    {
        // A hidden channel for the same cable comes back instead of a second one
        var preset = ConfigService.CreatePresetChannel(presetKey, AllDevices);
        var hidden = Config.Channels.FirstOrDefault(c => c.IsHidden && !string.IsNullOrEmpty(preset.CableId) &&
                                                         c.CableId.Equals(preset.CableId, StringComparison.OrdinalIgnoreCase));
        if (hidden != null)
        {
            ShowChannel(hidden);
            UpdateChannelRoutedAppCounts();
            SaveConfig();
            StatusBannerText = $"Added '{hidden.Name}' channel ({hidden.DeviceName}).";
            return;
        }
        var strip = preset;
        AddChannel(strip);
        UpdateChannelRoutedAppCounts();
        StatusBannerText = $"Added '{strip.Name}' channel ({strip.DeviceName}).";
    }

    public void AddDirectAppChannel(AudioSessionItem app)
    {
        var existing = Channels.FirstOrDefault(c =>
            c.AssignedApps.Any(a => a.ProcessName.Equals(app.ProcessName, StringComparison.OrdinalIgnoreCase)) ||
            (c.SourceType == ChannelSourceType.ProcessCapture && c.TargetProcessId == app.ProcessId));

        if (existing != null)
        {
            existing.TargetProcessId = app.ProcessId;
            EnsureChannelBoundToCable(existing);
            if (!string.IsNullOrWhiteSpace(existing.DeviceId))
                PolicyConfigClient.SetApplicationOutputEndpoint(app.ProcessId, existing.DeviceId);
            Engine.AddOrRestartChannel(existing);
            OpenChannelConfig(existing, 0);
            return;
        }

        var strip = new ChannelStripModel
        {
            Name = app.DisplayName,
            Icon = "📦",
            AccentHex = "#42A5F5",
            SourceType = ChannelSourceType.AppGroupChannel,
            TargetProcessId = app.ProcessId,
            TargetProcessName = app.ProcessName,
            DeviceId = string.Empty,
            DeviceName = $"App: {app.ProcessName}",
            PersonalMix = new MixSendState { IsEnabled = true, Volume = 0.85f, IsMuted = false },
            StreamMix = new MixSendState { IsEnabled = true, Volume = 0.90f, IsMuted = false }
        };
        EnsureChannelBoundToCable(strip);
        if (string.IsNullOrWhiteSpace(strip.DeviceId))
        {
            // Fallback: only mute PersonalMix if no Leyline Virtual Audio playback device is installed
            strip.PersonalMix.IsMuted = true;
        }
        else
        {
            PolicyConfigClient.SetApplicationOutputEndpoint(app.ProcessId, strip.DeviceId);
            Config.SavedAppRoutes[app.ProcessName] = strip.DeviceId;
        }

        strip.AssignedApps.Add(new AssignedAppModel
        {
            AppName = app.DisplayName,
            ProcessName = app.ProcessName,
            IsAvailable = true,
            ActiveProcessId = app.ProcessId
        });
        strip.NotifyAppsChanged();

        AddChannel(strip);
        SelectedTabIndex = 0;
        StatusBannerText = !string.IsNullOrWhiteSpace(strip.DeviceId)
            ? $"Created channel for '{app.DisplayName}' routed to {strip.DeviceName}."
            : $"Created channel for '{app.DisplayName}'.";
    }

    public void RouteApplicationToDevice(AudioSessionItem app, string targetDeviceId)
    {
        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            PolicyConfigClient.SetApplicationOutputEndpoint(app.ProcessId, null);
            StatusBannerText = $"Reset '{app.DisplayName}' to Windows Default Output.";
            RefreshActiveAppSessions();
            return;
        }

        bool ok = PolicyConfigClient.SetApplicationOutputEndpoint(app.ProcessId, targetDeviceId);
        var dev = RenderDevices.FirstOrDefault(d => d.Id == targetDeviceId);
        string devName = dev?.Name ?? "Selected Endpoint";

        if (ok)
        {
            app.CurrentEndpointId = targetDeviceId;
            app.CurrentEndpointName = devName;
            Config.SavedAppRoutes[app.ProcessName] = targetDeviceId;
            UpdateChannelRoutedAppCounts();
            SaveConfig();
            StatusBannerText = $"Routed '{app.DisplayName}' → {devName}";
        }
        else
        {
            StatusBannerText = $"Assigned '{app.DisplayName}' via direct process capture.";
        }
    }

    public void RouteApplicationToChannel(AudioSessionItem app, ChannelStripModel channel)
    {
        AddAppToChannel(channel, app.DisplayName, app.ProcessName, app.ProcessId);
        if (!string.IsNullOrWhiteSpace(channel.DeviceId))
        {
            PolicyConfigClient.SetApplicationOutputEndpoint(app.ProcessId, channel.DeviceId);
        }
    }

    public void RefreshActiveAppSessions()
    {
        var sessions = PolicyConfigClient.GetActiveApplicationSessions();
        ApplyActiveAppSessionsDiff(sessions);
    }

    private void RefreshActiveAppSessionsBackground()
    {
        if (_isPollingSessions || IsAnyPopupOpen?.Invoke() == true)
            return;

        _isPollingSessions = true;
        Task.Run(() =>
        {
            try
            {
                var sessions = PolicyConfigClient.GetActiveApplicationSessions();
                _dispatcherQueue?.TryEnqueue(() =>
                {
                    try
                    {
                        if (IsAnyPopupOpen?.Invoke() != true)
                            ApplyActiveAppSessionsDiff(sessions);
                    }
                    finally
                    {
                        _isPollingSessions = false;
                    }
                });
            }
            catch
            {
                _isPollingSessions = false;
            }
        });
    }

    private void ApplyActiveAppSessionsDiff(List<AudioSessionItem> sessions)
    {
        var incomingByProc = sessions.ToDictionary(s => s.ProcessName, StringComparer.OrdinalIgnoreCase);

        // Remove closed apps in-place without clearing the collection
        for (int i = ActiveAppSessions.Count - 1; i >= 0; i--)
        {
            if (!incomingByProc.ContainsKey(ActiveAppSessions[i].ProcessName))
            {
                ActiveAppSessions.RemoveAt(i);
            }
        }

        // Update existing apps in-place or add new foreground apps
        foreach (var s in sessions)
        {
            var existing = ActiveAppSessions.FirstOrDefault(a =>
                a.ProcessName.Equals(s.ProcessName, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.ProcessId = s.ProcessId;
                existing.DisplayName = s.DisplayName;
                existing.CurrentEndpointId = s.CurrentEndpointId;
                existing.CurrentEndpointName = s.CurrentEndpointName;
                existing.PeakLevel = s.PeakLevel;
            }
            else
            {
                ActiveAppSessions.Add(s);
            }
        }

        UpdateChannelRoutedAppCounts();
        if (SelectedConfigChannel != null)
            RefreshChannelAppAvailabilities(SelectedConfigChannel);
    }

    private void UpdateChannelRoutedAppCounts()
    {
        foreach (var ch in Channels)
        {
            RefreshChannelAppAvailabilities(ch);

            var routedByEndpoint = ActiveAppSessions
                .Where(a => !string.IsNullOrWhiteSpace(ch.DeviceId) && a.CurrentEndpointId == ch.DeviceId)
                .Select(a => a.ProcessName)
                .ToList();

            var assignedNames = ch.AssignedApps.Select(a => a.AppName).ToList();
            var allNames = assignedNames.Union(routedByEndpoint, StringComparer.OrdinalIgnoreCase).ToList();

            ch.RoutedAppCount = allNames.Count;
            ch.RoutedAppsSummary = allNames.Count > 0
                ? string.Join(", ", allNames)
                : (ch.IsHardwareInput ? ch.DeviceName : "No apps assigned");
        }
    }

    private bool _isScanningVst;

    // Probing new plugins loads each one in a child process, so the scan runs off the UI thread.
    public async void ScanVstPlugins(bool forceDeepProbe = false)
    {
        if (_isScanningVst)
            return;
        _isScanningVst = true;

        List<VstPluginInfo> all;
        try
        {
            var directories = Config.CustomVstDirectories.ToList();
            var allowed = Config.AllowedBlockedVstPaths.ToList();
            if (forceDeepProbe)
                StatusBannerText = "Scanning plugins...";
            all = await Task.Run(() => VstScanner.ScanPlugins(directories, allowed, forceDeepProbe, NotificationService.ReportScanProgress));
        }
        finally
        {
            _isScanningVst = false;
        }

        ScannedEffectPlugins.Clear();
        BrokenPlugins.Clear();
        VirtualInstrumentPlugins.Clear();

        foreach (var p in all)
        {
            switch (p.Status)
            {
                case VstPluginStatus.ScannedOk:
                    ScannedEffectPlugins.Add(p);
                    break;
                case VstPluginStatus.BrokenCrashed:
                    BrokenPlugins.Add(p);
                    break;
                case VstPluginStatus.VirtualInstrument:
                    VirtualInstrumentPlugins.Add(p);
                    break;
            }
        }

        RebuildUsableVstList();
        NotificationService.CompleteScan(ScannedEffectPlugins.Count, VirtualInstrumentPlugins.Count, BrokenPlugins.Count);
        if (forceDeepProbe)
            StatusBannerText = $"Found {ScannedEffectPlugins.Count} effects and {VirtualInstrumentPlugins.Count} instruments.";
    }

    private void RebuildUsableVstList()
    {
        DiscoveredVstPlugins.Clear();
        foreach (var p in ScannedEffectPlugins)
            DiscoveredVstPlugins.Add(p);
        foreach (var p in VirtualInstrumentPlugins.Where(x => x.IsUserAllowedOverride))
            DiscoveredVstPlugins.Add(p);
        foreach (var p in BrokenPlugins.Where(x => x.IsUserAllowedOverride))
            DiscoveredVstPlugins.Add(p);
    }

    public void RefreshDriverStatus()
    {
        var state = LeylineDriverService.GetState();
        bool running = LeylineCableService.IsDriverRunning();

        IsDriverBranded = running;
        DriverNeedsAttention = state != LeylineDriverState.Installed;

        DriverActionText = state == LeylineDriverState.OldDriverPresent
            ? "Remove the old driver and set up Leyline Virtual Audio (UAC)"
            : "Install Leyline Virtual Audio (UAC)";

        DriverStatusText = state switch
        {
            LeylineDriverState.NotBundled =>
                "usbip-win2 is not installed • Install it from github.com/vadimgrn/usbip-win2 for Leyline's audio devices",
            LeylineDriverState.NotInstalled =>
                "Not installed • Installs usbip-win2 (Microsoft-signed), which Leyline's audio devices run on",
            LeylineDriverState.OldDriverPresent =>
                "Leyline's old test-signed driver is still installed • Remove it before Leyline sets up its new devices",
            _ when !running && LeylineCableService.Host.MissingCables.Count is var missing && missing > 0 &&
                   missing < LeylineCableService.Cables.Count =>
                $"{LeylineCableService.Cables.Count - missing} of {LeylineCableService.Cables.Count} devices are up • " +
                $"Windows didn't create {string.Join(" and ", LeylineCableService.Host.MissingCables.Select(c => c.Name))}. " +
                "Reconnect devices to try again.",
            _ when !running =>
                "Starting Leyline's audio devices...",
            _ =>
                $"{LeylineDriverService.DeviceName} active • {LeylineCableService.Cables.Count} cables"
        };
    }

    /// <summary>Unplugs Leyline's sound card and plugs it in again (off the UI thread: usbip takes seconds).</summary>
    public void ReconnectDevices()
    {
        StatusBannerText = "Reconnecting Leyline's audio devices...";
        Task.Run(() =>
        {
            LeylineCableService.Host.Reconnect();
            _dispatcherQueue?.TryEnqueue(RefreshDriverStatus);
        });
    }

    private void ExecuteDriverAction(bool install)
    {
        if (!install)
        {
            // "Reconnect": unplug and plug in Leyline's sound card again
            ReconnectDevices();
            return;
        }

        StatusBannerText = "Setting up Leyline Virtual Audio (accept the administrator prompt)...";
        if (LeylineDriverService.RunElevatedSetup(out string msg))
            LeylineCableService.Host.Start();

        RefreshDriverStatus();
        StatusBannerText = msg;
    }

    /// <summary>Re-binds every channel to its cable (after the driver was installed or updated).</summary>
    public void BindAllChannelsToCables()
    {
        foreach (var ch in Channels)
        {
            if (ch.IsHardwareInput)
                continue;

            EnsureChannelBoundToCable(ch);
            Engine.AddOrRestartChannel(ch);
        }
    }

    public string ConfigFilePathText => ConfigService.GetConfigFilePath();

    public bool ExportConfigurationBackup(string destinationFilePath, out string error)
    {
        SaveConfig();
        bool ok = ConfigService.ExportBackup(Config, destinationFilePath, out error);
        if (ok)
        {
            StatusBannerText = $"Backed up configuration to: {destinationFilePath}";
        }
        return ok;
    }

    public bool ImportConfigurationBackup(string sourceFilePath, out string error)
    {
        if (!ConfigService.ImportBackup(sourceFilePath, out var imported, out error) || imported == null)
            return false;

        foreach (var old in Channels.ToList())
            Engine.RemoveChannel(old.Id);

        Config = imported;
        _listeningMixIndex = Math.Clamp(Config.ListeningMixIndex, 0, Math.Max(0, Config.MixBuses.Count - 1));
        Engine.SetListeningMixIndex(_listeningMixIndex);
        OnPropertyChanged(nameof(ListeningMixIndex));

        ThemeService.ApplyTheme(Config.IsLightMode);
        OnPropertyChanged(nameof(IsLightMode));
        OnPropertyChanged(nameof(ThemeButtonText));
        OnPropertyChanged(nameof(MinimizeToTrayOnClose));
        OnPropertyChanged(nameof(StartWithWindows));
        OnPropertyChanged(nameof(ShowNotifications));

        Engine.MonitorMasterVolume = Config.MonitorMasterVolume;
        Engine.StreamMasterVolume = Config.StreamMasterVolume;
        Engine.IsMonitorMasterMuted = Config.IsMonitorMasterMuted;
        Engine.IsStreamMasterMuted = Config.IsStreamMasterMuted;
        Engine.AttachMasterFx(Config.MonitorMasterFx, Config.StreamMasterFx);

        RefreshAudioDevices();
        InitializeChannels();
        ApplyAllMixExtraOutputs();
        ApplyDeviceMixes();
        ScanVstPlugins(forceDeepProbe: false);
        UpdateChannelRoutedAppCounts();
        SaveConfig();

        StatusBannerText = $"Imported configuration from: {sourceFilePath}";
        return true;
    }

    public void SaveConfig()
    {
        ConfigService.Save(Config);
        _autoSaver?.Watch(Config);   // channels and mixes added since the last save
    }

    // Runs once per rendered frame (not while the window is hidden), so meters move at the display's frame rate
    private void OnRenderingMeters(object? sender, object e)
    {
        TimeSpan now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        double elapsedMs = (now - _lastMeterFrame).TotalMilliseconds;
        if (elapsedMs < MinMeterIntervalMs && elapsedMs >= 0)
            return;
        _lastMeterFrame = now;

        if (IsAnyPopupOpen?.Invoke() == true)
            return;

        Engine.UpdateAllMeters(Math.Clamp(elapsedMs, 0.0, 100.0));
        MonitorMasterPeakL = Engine.MonitorPeakLeft;
        MonitorMasterPeakR = Engine.MonitorPeakRight;
        StreamMasterPeakL = Engine.StreamPeakLeft;
        StreamMasterPeakR = Engine.StreamPeakRight;
    }

    public void Dispose()
    {
        CompositionTarget.Rendering -= OnRenderingMeters;
        _sessionPollTimer.Stop();
        SaveConfig();
        Tray.Dispose();
        Engine.Dispose();
        LeylineCableService.Host.EndpointsChanged -= OnCableEndpointsChanged;
        // Leyline hosting the card itself unplugs it; with the Leyline Audio service it stays plugged in
        LeylineCableService.Host.Close();
    }
}
