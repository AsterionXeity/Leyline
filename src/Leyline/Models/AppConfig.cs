namespace Leyline.Models;

public sealed class AppConfig
{
    public bool IsLightMode { get; set; } = false;
    /// <summary>The first-start setup wizard ran to the end (or was skipped for good).</summary>
    /// <summary>Show the mixer as the old matrix (channels × mixes) instead of channel strips.</summary>
    public bool UseMatrixMixer { get; set; }

    /// <summary>Whether the side menu is open. Closed at first, then as you leave it.</summary>
    public bool SidebarOpen { get; set; }

    public bool SetupCompleted { get; set; }

    /// <summary>"Finish later" was picked once: next time the setup also offers to skip it for good.</summary>
    public bool SetupPostponed { get; set; }

    public int ListeningMixIndex { get; set; } = 0; // 0: Personal Mix, 1: Stream Mix, 2: Discord Record Mix, 3: Mic Rec Mix

    // Default to empty ("None") so no hardware device is auto-assigned without user consent
    public string MonitorOutputDeviceId { get; set; } = string.Empty;

    /// <summary>What that device is: while it's unplugged, others of its kind take its place.</summary>
    public ListenKind? MonitorListenKind { get; set; }

    public string StreamOutputDeviceId { get; set; } = string.Empty;
    public string DiscordOutputDeviceId { get; set; } = string.Empty;
    public string MicRecOutputDeviceId { get; set; } = string.Empty;

    public float MonitorMasterVolume { get; set; } = 0.95f;
    public float StreamMasterVolume { get; set; } = 0.95f;
    public bool IsMonitorMasterMuted { get; set; }
    public bool IsStreamMasterMuted { get; set; }

    public DspChainModel MonitorMasterDsp { get; set; } = new();
    public DspChainModel StreamMasterDsp { get; set; } = new();

    private FxChainModel? _monitorMasterFx, _streamMasterFx;

    /// <summary>The Personal Mix master's effect chain (built from <see cref="MonitorMasterDsp"/> on first read).</summary>
    public FxChainModel MonitorMasterFx
    {
        get => _monitorMasterFx ??= FxChainModel.FromLegacy(MonitorMasterDsp, null);
        set => _monitorMasterFx = value;
    }

    /// <summary>The Stream mix master's effect chain (built from <see cref="StreamMasterDsp"/> on first read).</summary>
    public FxChainModel StreamMasterFx
    {
        get => _streamMasterFx ??= FxChainModel.FromLegacy(StreamMasterDsp, null);
        set => _streamMasterFx = value;
    }

    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool StartMinimized { get; set; } = false;

    public List<string> CustomVstDirectories { get; set; } = new();
    public List<string> AllowedBlockedVstPaths { get; set; } = new();
    public List<string> KnownSuggestedApps { get; set; } =
    [
        "osu!",
        "OblivionRemastered-Win64-Shipping",
        "Risk of Rain 2",
        "NTE: Neverness to Everness",
        "AION2",
        "Endfield",
        "AFK Journey",
        "Arknights",
        "Euro Truck Simulator 2",
        "Spotify",
        "Discord",
        "chrome",
        "obs64"
    ];
    public Dictionary<string, string> SavedAppRoutes { get; set; } = new();

    /// <summary>Apps Leyline has seen (real name, program path, category), by lower-case process name.</summary>
    public Dictionary<string, Leyline.Services.KnownAppInfo> KnownApps { get; set; } = new();

    public List<OutputMixBusModel> MixBuses { get; set; } = new();
    public List<ChannelStripModel> Channels { get; set; } = new();
}
