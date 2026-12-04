using Leyline.Audio;
using Leyline.Models;
using Leyline.Services;
using Leyline.ViewModels;
using Microsoft.UI;
using Windows.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Leyline.Views;

/// <summary>
/// First-start setup: Leyline's sound card, what you plug in, which apps get their own channel (sorted by kind),
/// where you hear each channel, and Windows' default devices. Shown until it is finished; "Finish later" hides it
/// until the next start.
/// </summary>
public sealed partial class MainWindow
{
    private enum SetupStep { SoundCard, Devices, Apps, Hearing, Finish }

    private readonly List<SetupStep> _setupSteps = new();
    private int _setupIndex;
    private SetupChoices _setup = new();
    private List<AudioDeviceInfo> _setupInputChoices = new();
    private List<AudioDeviceInfo> _setupListenChoices = new();
    private SetupAppChannel? _setupPickerGroup;
    private bool _setupLaterOnce;
    private bool _micDefaultTouched;

    private static readonly Color MeterGreen = Color.FromArgb(255, 0x3D, 0xDC, 0x97);

    // Sound check: live levels on the tiles, "hear yourself" on inputs, a test chime on the rest
    private SetupSoundCheck? _soundCheck;
    private DispatcherTimer? _meterTimer;
    private readonly List<(FaderMeter Fader, Func<float> Level)> _tileMeters = new();
    private readonly Dictionary<string, double> _tileVolume = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Border Tile, TextBlock Note, ToggleButton? Hear)> _tileViews = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>On the hearing step a tile follows its ticks: no tick, nothing heard (dimmed, silent meter, no test).</summary>
    private bool OnHearingStep => _setupSteps.Count > 0 && _setupSteps[_setupIndex] == SetupStep.Hearing;

    private bool TileIsHeard(string key) =>
        !OnHearingStep || (_setup.Hearing.TryGetValue(key, out var heard) && heard.Count > 0);

    private void UpdateTileHearing(string key)
    {
        if (!_tileViews.TryGetValue(key, out var view))
            return;
        bool heard = TileIsHeard(key);
        view.Tile.Opacity = heard ? 1 : 0.45;
        view.Note.Visibility = heard ? Visibility.Collapsed : Visibility.Visible;
        // Hearing yourself follows the ticks too: off when unticked, on the ticked device when it was on
        if (view.Hear is { IsChecked: true } hear)
        {
            string inputId = key["input:".Length..];
            if (heard)
                _soundCheck?.HearYourself(inputId, TileListenDevices(key).FirstOrDefault() ?? string.Empty, (float)_tileVolume[key]);
            else
                _soundCheck?.HearYourself(inputId, null, 0);
        }
    }

    private void ShowSetupWizardIfNeeded()
    {
        if (!_vm.NeedsFirstStartSetup)
            return;

        _setup = new SetupChoices();
        _ = Task.Run(InstalledApps.All);   // ready by the time the apps step needs it
        _setupInputChoices = _vm.SetupInputChoices();
        _setupListenChoices = _vm.SetupListenChoices();

        // Start from what is set up already: the monitor device, else Windows' default playback device
        var listening = _setupListenChoices.FirstOrDefault(d => d.Id == _vm.Config.MonitorOutputDeviceId)
                        ?? _setupListenChoices.FirstOrDefault(d => d.IsDefault);
        if (listening != null)
            _setup.ListenDevices.Add(listening);
        _setup.Inputs.AddRange(_setupInputChoices.Where(d =>
            _vm.Config.Channels.Any(c => c.SourceType == ChannelSourceType.MicrophoneInput && c.DeviceId == d.Id)));

        _setupSteps.Clear();
        if (_vm.DriverNeedsAttention)
            _setupSteps.Add(SetupStep.SoundCard);
        _setupSteps.AddRange([SetupStep.Devices, SetupStep.Apps, SetupStep.Hearing, SetupStep.Finish]);
        _setupIndex = 0;
        _setupLaterOnce = _vm.FirstStartSetupWasPostponed;
        _micDefaultTouched = false;

        StartupDriverPromptOverlay.Visibility = Visibility.Collapsed;
        FullModeRootGrid.Visibility = Visibility.Visible;
        // The window brush is see-through (Mica): the setup covers the mixer completely
        if (Brush("BgWindowBrush") is SolidColorBrush bg)
            SetupWizardOverlay.Background = new SolidColorBrush(Color.FromArgb(255, bg.Color.R, bg.Color.G, bg.Color.B));
        SetupWizardOverlay.Visibility = Visibility.Visible;
        StartSoundCheck();
        RenderSetupStep();
    }

    private void StartSoundCheck()
    {
        _soundCheck ??= new SetupSoundCheck();
        _meterTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _meterTimer.Tick -= UpdateTileMeters;
        _meterTimer.Tick += UpdateTileMeters;
        _meterTimer.Start();
    }

    private void StopSoundCheck()
    {
        _meterTimer?.Stop();
        _tileMeters.Clear();
        var check = _soundCheck;
        _soundCheck = null;
        if (check != null)
            _ = Task.Run(check.Dispose);
    }

    private void UpdateTileMeters(object? sender, object e)
    {
        foreach (var (fader, level) in _tileMeters)
            fader.SetLevel(level());
    }

    private void RenderSetupStep()
    {
        var step = _setupSteps[_setupIndex];
        SetupWizardBody.Children.Clear();
        SetupWizardTiles.Children.Clear();
        SetupWizardSubtitle.Text = string.Empty;
        SetupWizardStepText.Text = $"{_setupIndex + 1} OF {_setupSteps.Count}";
        SetupWizardBackButton.Visibility = _setupIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetupWizardNextButton.Content = step == SetupStep.Finish ? "Finish" : "Next";
        SetupWizardLaterButton.Content = _setupLaterOnce ? "Skip setup for good" : "Finish later";

        switch (step)
        {
            case SetupStep.SoundCard: RenderSoundCardStep(); break;
            case SetupStep.Devices: RenderDevicesStep(); break;
            case SetupStep.Apps: RenderAppsStep(); break;
            case SetupStep.Hearing: RenderHearingStep(); break;
            case SetupStep.Finish: RenderFinishStep(); break;
        }
        SetupWizardTiles.Visibility = SetupWizardTiles.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- Steps -----------------------------------------------------------------------------------------------

    private void RenderSoundCardStep()
    {
        SetupWizardTitle.Text = "Set up Leyline's sound card";
        SetupWizardSubtitle.Text =
            "Leyline adds a virtual sound card with a device per channel (System, Game, Browser, Music, Voice Chat), " +
            "plus Stream Mix for OBS and Microphone for Discord. It runs on usbip-win2, a free Microsoft-signed driver. " +
            "Setup takes one administrator approval.";

        var status = Text(_vm.DriverStatusText, 13.5, "AccentPrimaryBrush", semiBold: true);
        var install = new Button { Content = _vm.DriverActionText, Style = Style("MatPrimaryBtn"), Padding = new Thickness(18, 9, 18, 9), Margin = new Thickness(0, 12, 0, 0) };
        install.Click += (_, _) =>
        {
            _vm.ProvisionDriverCommand.Execute(null);
            RenderSetupStep();
        };
        install.Visibility = _vm.DriverNeedsAttention ? Visibility.Visible : Visibility.Collapsed;
        SetupWizardBody.Children.Add(Card(new StackPanel { Children = { status, install } }));
        SetupWizardBody.Children.Add(Text("You can also do this later in Settings → Leyline Virtual Audio.", 12, "TextMutedBrush", margin: new Thickness(0, 10, 0, 0)));
    }

    private void RenderDevicesStep()
    {
        SetupWizardTitle.Text = "What do you plug in?";
        AddTiles();

        SetupWizardBody.Children.Add(SectionHeader("Microphones and instruments", "each its own channel"));
        if (_setupInputChoices.Count == 0)
            SetupWizardBody.Children.Add(Text("No microphones or instruments found.", 13, "TextMutedBrush"));
        foreach (var device in _setupInputChoices)
            SetupWizardBody.Children.Add(DeviceCheck(device, _setup.Inputs, RefreshTiles));

        SetupWizardBody.Children.Add(SectionHeader("Where you listen", "tick each one you use", top: 18));
        if (_setupListenChoices.Count == 0)
            SetupWizardBody.Children.Add(Text("No headphones or speakers found.", 13, "TextMutedBrush"));
        foreach (var device in _setupListenChoices)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(DeviceCheck(device, _setup.ListenDevices, null));
            var test = new HyperlinkButton { Content = "Test", FontSize = 12.5, Padding = new Thickness(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center };
            AutomationName(test, $"Test {device.Name}");
            test.Click += (_, _) => _soundCheck?.PlayChime("device:" + device.Id, [device.Id], 0.6f);
            row.Children.Add(test);
            SetupWizardBody.Children.Add(row);
        }
    }

    private void RenderAppsStep()
    {
        SetupWizardTitle.Text = "Which apps do you want to separate?";
        if (_setup.AppChannels.Count == 0)
            _setup.AppChannels.AddRange(_vm.SetupAppChannelChoices());
        AddTiles();

        foreach (var group in _setup.AppChannels)
        {
            // [x] Games  its own Game channel
            var groupCheck = new CheckBox { IsChecked = group.IsSelected, MinWidth = 0, Padding = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
            var label = new TextBlock { FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextPrimaryBrush") };
            label.Inlines.Add(new Run { Text = group.GroupLabel, FontWeight = FontWeights.SemiBold });
            label.Inlines.Add(new Run { Text = $"  {group.GroupHint} ", Foreground = Brush("TextMutedBrush") });
            label.Inlines.Add(new Run { Text = group.Name, FontWeight = FontWeights.SemiBold });
            if (group.GroupHint == "its own")
                label.Inlines.Add(new Run { Text = " channel", Foreground = Brush("TextMutedBrush") });
            groupCheck.Content = label;

            var apps = new StackPanel { Margin = new Thickness(28, 2, 0, 0), Spacing = 0 };
            foreach (var app in group.Apps)
                apps.Children.Add(AppRow(group, app));

            var addApp = new HyperlinkButton { Content = "+ Add another app", FontSize = 12.5, Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0) };
            addApp.Click += (_, _) => OpenSetupAppPicker(group);
            apps.Children.Add(addApp);
            // Unticked group: its apps stay listed but dimmed, and none of them is routed
            apps.Opacity = group.IsSelected ? 1 : 0.45;
            apps.IsHitTestVisible = group.IsSelected;

            groupCheck.Checked += (_, _) =>
            {
                group.IsSelected = true;
                if (!group.Apps.Any(a => a.IsChecked))
                    foreach (var app in group.Apps.Where(a => a.IsOpen)) app.IsChecked = true;
                RenderSetupStep();
            };
            groupCheck.Unchecked += (_, _) => { group.IsSelected = false; apps.Opacity = 0.45; apps.IsHitTestVisible = false; RefreshTiles(); };

            SetupWizardBody.Children.Add(new StackPanel { Margin = new Thickness(0, 6, 0, 8), Children = { groupCheck, apps } });
        }

        var rest = new TextBlock { FontSize = 13.5, Margin = new Thickness(0, 6, 0, 0), Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap };
        rest.Inlines.Add(new Run { Text = "Everything you don't tick stays on " });
        rest.Inlines.Add(new Run { Text = "Desktop", FontWeight = FontWeights.SemiBold });
        rest.Inlines.Add(new Run { Text = ". A channel with no apps stays off the mixer until you give it one." });
        SetupWizardBody.Children.Add(rest);
    }

    private UIElement AppRow(SetupAppChannel group, SetupApp app)
    {
        var check = new CheckBox { IsChecked = app.IsChecked, MinWidth = 0, Padding = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(AppIcon(app.ExePath, 18));
        content.Children.Add(new TextBlock { Text = app.DisplayName, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextPrimaryBrush") });
        if (!app.IsOpen)
            content.Children.Add(new TextBlock { Text = "not open", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextMutedBrush") });
        check.Content = content;
        check.Checked += (_, _) => { app.IsChecked = true; RefreshTiles(); };
        check.Unchecked += (_, _) => { app.IsChecked = false; RefreshTiles(); };
        return check;
    }

    private void RenderHearingStep()
    {
        SetupWizardTitle.Text = "Where do you want to hear each?";
        AddTiles();

        if (_setup.ListenDevices.Count == 0)
        {
            SetupWizardBody.Children.Add(Text("Go back and tick where you listen (headphones, speakers) first.", 13.5, "TextMutedBrush"));
            return;
        }

        // Rows: the channels (your inputs first); columns: where you listen
        var rows = _setup.Inputs.Select(d => (Key: SetupChoices.InputKey(d.Id), Name: MainViewModel.ShortDeviceName(d.Name))).ToList();
        rows.AddRange(_setup.AppChannels.Where(g => g.IsSelected && g.CheckedApps.Any() && g.CableId != "VoiceChat")
            .Select(g => (Key: g.CableId, Name: g.Name)));
        rows.Add(("System", "Desktop"));
        var voice = _setup.AppChannels.FirstOrDefault(g => g.CableId == "VoiceChat");
        if (voice != null && voice.IsSelected && voice.CheckedApps.Any())
            rows.Add((voice.CableId, voice.Name));

        var table = new Grid { ColumnSpacing = 0, HorizontalAlignment = Stretch(), MaxWidth = 620, Margin = new Thickness(0, 6, 0, 0) };
        table.HorizontalAlignment = HorizontalAlignment.Left;
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        foreach (var _ in _setup.ListenDevices)
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });

        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < _setup.ListenDevices.Count; c++)
        {
            var header = new TextBlock
            {
                Text = MainViewModel.ShortDeviceName(_setup.ListenDevices[c].Name),
                FontSize = 14, Foreground = Brush("TextMutedBrush"), HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 4, 10)
            };
            ToolTipService.SetToolTip(header, _setup.ListenDevices[c].Name);
            Grid.SetColumn(header, c + 1);
            table.Children.Add(header);
        }

        for (int r = 0; r < rows.Count; r++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
            var (key, name) = rows[r];
            var heard = _setup.HearingFor(key);   // nothing is ticked until you tick it

            var line = new Border { BorderBrush = Brush("BorderSubtleBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
            Grid.SetRow(line, r + 1);
            Grid.SetColumnSpan(line, _setup.ListenDevices.Count + 1);
            table.Children.Add(line);

            var label = new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextPrimaryBrush") };
            Grid.SetRow(label, r + 1);
            table.Children.Add(label);

            for (int c = 0; c < _setup.ListenDevices.Count; c++)
            {
                string deviceId = _setup.ListenDevices[c].Id;
                var check = new CheckBox { IsChecked = heard.Contains(deviceId), MinWidth = 0, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                AutomationName(check, $"{name} on {_setup.ListenDevices[c].Name}");
                bool primary = c == 0;   // the first place you listen plays the Personal Mix
                check.Checked += (_, _) => { heard.Add(deviceId); _vm.ApplySetupHearingLive(key, primary, true); UpdateTileHearing(key); };
                check.Unchecked += (_, _) => { heard.Remove(deviceId); _vm.ApplySetupHearingLive(key, primary, false); UpdateTileHearing(key); };
                Grid.SetRow(check, r + 1);
                Grid.SetColumn(check, c + 1);
                table.Children.Add(check);
            }
        }
        SetupWizardBody.Children.Add(table);

        // Other places you could listen (speakers, a second headset): a click adds a column
        var more = _setupListenChoices.Where(d => !_setup.ListenDevices.Any(l => l.Id == d.Id)).ToList();
        if (more.Count > 0)
        {
            var addPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 14, 0, 0) };
            addPanel.Children.Add(Text("Also listen on", 13, "TextMutedBrush"));
            foreach (var device in more)
            {
                var add = new Button { Content = "+ " + MainViewModel.ShortDeviceName(device.Name), Style = Style("MatBtn"), Padding = new Thickness(10, 4, 10, 4), FontSize = 12.5 };
                ToolTipService.SetToolTip(add, device.Name);
                add.Click += (_, _) => { _setup.ListenDevices.Add(device); RenderSetupStep(); };
                addPanel.Children.Add(add);
            }
            SetupWizardBody.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, Content = addPanel });
        }

        if (_setup.ListenDevices.Count > 1)
            SetupWizardBody.Children.Add(Text($"Each place you listen gets a mix of its own. {MainViewModel.ShortDeviceName(_setup.ListenDevices[0].Name)} plays the Personal Mix.",
                12, "TextMutedBrush", margin: new Thickness(0, 12, 0, 0)));
    }

    private static HorizontalAlignment Stretch() => HorizontalAlignment.Stretch;

    private void RenderFinishStep()
    {
        // With an input picked, Leyline's Microphone is what apps should hear (ticked unless you unticked it)
        if (!_micDefaultTouched)
            _setup.MakeMicrophoneDefaultForVoice = _setup.Inputs.Count > 0;
        SetupWizardTitle.Text = "Send your computer's sound through Leyline";
        SetupWizardSubtitle.Text =
            "Leyline can make its devices Windows' defaults, so everything you haven't given a channel plays on Desktop " +
            "instead of going straight to your headphones.";

        var systemDefault = new CheckBox { IsChecked = _setup.MakeSystemDefault, Content = "Make Desktop (System, Leyline Virtual Audio) the default playback device (recommended)" };
        systemDefault.Checked += (_, _) => _setup.MakeSystemDefault = true;
        systemDefault.Unchecked += (_, _) => _setup.MakeSystemDefault = false;
        var micDefault = new CheckBox { IsChecked = _setup.MakeMicrophoneDefaultForVoice, Content = "Make Microphone (Leyline Virtual Audio) the default microphone, so Discord, Teams and games hear your processed voice" };
        micDefault.Checked += (_, _) => { _setup.MakeMicrophoneDefaultForVoice = true; _micDefaultTouched = true; };
        micDefault.Unchecked += (_, _) => { _setup.MakeMicrophoneDefaultForVoice = false; _micDefaultTouched = true; };
        SetupWizardBody.Children.Add(Card(new StackPanel { Spacing = 8, Children = { systemDefault, micDefault } }));
        SetupWizardBody.Children.Add(Text("You can change all of this later on the mixer and in Settings.", 12, "TextMutedBrush", margin: new Thickness(0, 8, 0, 0)));
    }

    // ---- Channel tiles ---------------------------------------------------------------------------------------

    private void RefreshTiles()
    {
        SetupWizardTiles.Children.Clear();
        AddTiles();
        SetupWizardTiles.Visibility = SetupWizardTiles.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private enum TileKind { Input, Apps }

    /// <summary>Where a tile's test sound plays: the places ticked for it, else where you listen first.</summary>
    private List<string> TileListenDevices(string key)
    {
        if (_setup.Hearing.TryGetValue(key, out var heard) && heard.Count > 0)
            // In the order of the columns, so the first one is where you listen first
            return _setup.ListenDevices.Select(d => d.Id).Where(heard.Contains).ToList();
        return _setup.ListenDevices.Take(1).Select(d => d.Id).ToList();
    }

    /// <summary>The channels the setup is making, as small strips: name, app icons, fader, meter.</summary>
    private void AddTiles()
    {
        _tileMeters.Clear();
        _tileViews.Clear();
        _soundCheck?.SetInputs(_setup.Inputs.Select(d => d.Id));

        // Each input you plug in is a channel of its own
        foreach (var input in _setup.Inputs)
        {
            string name = MainViewModel.ShortDeviceName(input.Name);
            string id = input.Id;
            SetupWizardTiles.Children.Add(Tile(SetupChoices.InputKey(id),
                name.Equals("Microphone", StringComparison.OrdinalIgnoreCase) ? "MIC" : name.ToUpperInvariant(), [],
                TileKind.Input, () => _soundCheck?.InputPeak(id) ?? 0f, input.Name));
        }

        // App channels: their apps' levels. Desktop gets every app no channel takes.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _setup.AppChannels.Where(g => g.CableId != "VoiceChat" && g.IsSelected && g.CheckedApps.Any()))
        {
            var names = new HashSet<string>(group.CheckedApps.Select(a => a.ProcessName), StringComparer.OrdinalIgnoreCase);
            taken.UnionWith(names);
            SetupWizardTiles.Children.Add(Tile(group.CableId, group.Name.ToUpperInvariant(), group.CheckedApps.ToList(),
                TileKind.Apps, () => _soundCheck?.AppsPeak(names.Contains) ?? 0f, group.Name));
        }
        var voice = _setup.AppChannels.FirstOrDefault(g => g.CableId == "VoiceChat");
        var voiceApps = voice != null && voice.IsSelected ? voice.CheckedApps.ToList() : [];
        var voiceNames = new HashSet<string>(voiceApps.Select(a => a.ProcessName), StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(voiceNames);
        // Desktop is Leyline's System device: its meter shows what plays there
        string? systemId = LeylineCableService.FindEndpointId("System");
        SetupWizardTiles.Children.Add(Tile("System", "DESKTOP", [], TileKind.Apps,
            () => Math.Max(systemId != null ? _soundCheck?.EndpointPeak(systemId) ?? 0f : 0f, _soundCheck?.AppsPeak(n => !taken.Contains(n)) ?? 0f),
            "Desktop"));
        SetupWizardTiles.Children.Add(Tile("VoiceChat", "COMMUNICATIONS", voiceApps, TileKind.Apps,
            () => _soundCheck?.AppsPeak(voiceNames.Contains) ?? 0f, "Communications"));
    }

    private Border Tile(string key, string name, List<SetupApp> apps, TileKind kind, Func<float> level, string fullName)
    {
        var panel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        var title = new TextBlock { Text = name, FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextPrimaryBrush") };
        ToolTipService.SetToolTip(title, fullName);
        panel.Children.Add(title);

        var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Height = 18 };
        foreach (var app in apps.Take(3))
            icons.Children.Add(AppIcon(app.ExePath, 16));
        if (apps.Count > 3)
            icons.Children.Add(new TextBlock { Text = $"+{apps.Count - 3}", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextMutedBrush") });
        panel.Children.Add(icons);

        // Fader: the channel's volume (live when the channel exists; set when setup makes it). On an input it is
        // also how loud you hear yourself.
        if (!_tileVolume.TryGetValue(key, out double volume))
            _tileVolume[key] = volume = _vm.SetupChannelVolume(key) ?? 1.0;
        var fader = new FaderMeter { Value = volume, Height = 170, HorizontalAlignment = HorizontalAlignment.Center };
        AutomationName(fader, $"{fullName} volume");
        fader.ValueChanged += gain =>
        {
            _tileVolume[key] = gain;
            _vm.SetSetupChannelVolume(key, (float)gain, _setup);
            if (kind == TileKind.Input)
                _soundCheck?.SetHearYourselfVolume(key["input:".Length..], (float)gain);
        };
        panel.Children.Add(fader);
        _tileMeters.Add((fader, () => TileIsHeard(key) ? Math.Max(level(), _soundCheck?.ChimePeak(key) ?? 0f) : 0f));

        // Test: hear yourself on an input, a chime where the channel is heard on the rest
        var note = new TextBlock { Text = "Not heard", FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brush("TextMutedBrush"), Visibility = Visibility.Collapsed };
        ToolTipService.SetToolTip(note, "Tick where you want to hear it below");
        panel.Children.Add(note);
        ToggleButton? hearButton = null;
        var testIcon = new FontIcon { Glyph = kind == TileKind.Input ? "\uE7F6" : "\uE768", FontSize = 13 };
        if (kind == TileKind.Input)
        {
            string inputId = key["input:".Length..];
            var hear = new ToggleButton { Content = testIcon, Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Center, IsChecked = _soundCheck?.IsHearingYourself(inputId) == true };
            ToolTipService.SetToolTip(hear, "Hear yourself");
            AutomationName(hear, $"Hear {fullName}");
            hear.Checked += (_, _) => _soundCheck?.HearYourself(inputId, TileListenDevices(key).FirstOrDefault() ?? string.Empty, (float)_tileVolume[key]);
            hear.Unchecked += (_, _) => _soundCheck?.HearYourself(inputId, null, 0);
            hear.Checked += (_, _) => { if (!TileIsHeard(key)) _soundCheck?.HearYourself(inputId, null, 0); };
            hearButton = hear;
            panel.Children.Add(hear);
        }
        else
        {
            var test = new Button { Content = testIcon, Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Center };
            ToolTipService.SetToolTip(test, "Play a test sound");
            AutomationName(test, $"Test {fullName}");
            test.Click += (_, _) =>
            {
                if (!TileIsHeard(key))
                    return;   // not ticked anywhere: you wouldn't hear it
                // A channel that exists gets the test through its Leyline device (Desktop: System), so you hear the
                // real route and its fader. One that setup hasn't made yet plays straight where it will be heard.
                var direct = TileListenDevices(key);
                string? endpoint = _vm.SetupChannelIsLive(key) ? LeylineCableService.FindEndpointId(key) : null;
                if (endpoint != null)
                    _soundCheck?.PlayChime(key, [endpoint], 0.7f, direct);
                else
                    _soundCheck?.PlayChime(key, direct, (float)_tileVolume[key]);
            };
            panel.Children.Add(test);
        }

        var tile = new Border
        {
            Width = 112,
            Background = new SolidColorBrush(Color.FromArgb(255, 0x1C, 0x1C, 0x1F)),
            BorderBrush = Brush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 12, 12, 10),
            Child = panel
        };
        _tileViews[key] = (tile, note, hearButton);
        UpdateTileHearing(key);
        return tile;
    }

    private static FrameworkElement AppIcon(string? exePath, double size)
    {
        var source = AppCatalog.Icon(exePath);
        if (source != null)
            return new Image { Source = source, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        return new FontIcon { Glyph = "", FontSize = size - 4, Width = size, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextMutedBrush") };
    }

    // ---- "Add another app" picker ----------------------------------------------------------------------------

    private void OpenSetupAppPicker(SetupAppChannel group)
    {
        _setupPickerGroup = group;
        SetupAppPickerTitle.Text = $"Which other apps go to {group.Name}?";
        SetupAppPickerList.Children.Clear();

        var others = _vm.SetupOtherApps(_setup.AppChannels);
        var open = others.Where(a => a.IsOpen).ToList();
        var notOpen = others.Where(a => !a.IsOpen).ToList();

        SetupAppPickerList.Children.Add(SectionHeader("Open right now", null));
        if (open.Count == 0)
            SetupAppPickerList.Children.Add(Text("No other apps are playing sound right now.", 12.5, "TextMutedBrush"));
        foreach (var app in open)
            SetupAppPickerList.Children.Add(PickerCheck(group, app));
        if (notOpen.Count > 0)
        {
            SetupAppPickerList.Children.Add(SectionHeader("Not open", null, top: 14));
            foreach (var app in notOpen)
                SetupAppPickerList.Children.Add(PickerCheck(group, app));
        }
        SetupAppPickerOverlay.Visibility = Visibility.Visible;
    }

    private CheckBox PickerCheck(SetupAppChannel group, SetupApp app)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(AppIcon(app.ExePath, 18));
        content.Children.Add(new TextBlock { Text = app.DisplayName, VerticalAlignment = VerticalAlignment.Center });
        var check = new CheckBox { Content = content };
        check.Checked += (_, _) =>
        {
            app.IsChecked = true;
            if (!group.Apps.Contains(app)) group.Apps.Add(app);
        };
        check.Unchecked += (_, _) => group.Apps.Remove(app);
        return check;
    }

    private void SetupAppPickerDone_Click(object sender, RoutedEventArgs e)
    {
        SetupAppPickerOverlay.Visibility = Visibility.Collapsed;
        if (_setupPickerGroup != null && _setupPickerGroup.Apps.Any(a => a.IsChecked))
            _setupPickerGroup.IsSelected = true;
        _setupPickerGroup = null;
        RenderSetupStep();
    }

    // ---- Navigation ------------------------------------------------------------------------------------------

    private void SetupWizardNext_Click(object sender, RoutedEventArgs e)
    {
        if (_setupSteps[_setupIndex] == SetupStep.Finish)
        {
            foreach (var key in _setup.Hearing.Keys.Where(k => k.EndsWith("#set")).ToList())
                _setup.Hearing.Remove(key);
            StopSoundCheck();
            _vm.ApplyFirstStartSetup(_setup);
            SetupWizardOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        _setupIndex++;
        RenderSetupStep();
    }

    private void SetupWizardBack_Click(object sender, RoutedEventArgs e)
    {
        if (_setupIndex == 0)
            return;
        _setupIndex--;
        RenderSetupStep();
    }

    private void SetupWizardLater_Click(object sender, RoutedEventArgs e)
    {
        // First time: hide it until the next start. "Skip setup for good" (shown from then on): never again.
        if (_setupLaterOnce)
            _vm.SkipFirstStartSetup();
        else
            _vm.PostponeFirstStartSetup();
        StopSoundCheck();
        SetupWizardOverlay.Visibility = Visibility.Collapsed;
    }

    // ---- Building blocks -------------------------------------------------------------------------------------

    private CheckBox DeviceCheck(AudioDeviceInfo device, List<AudioDeviceInfo> chosen, Action? changed)
    {
        var name = new TextBlock { FontSize = 14, Foreground = Brush("TextPrimaryBrush") };
        int paren = device.Name.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0 && device.Name.EndsWith(')'))
        {
            name.Inlines.Add(new Run { Text = device.Name[..paren] });
            name.Inlines.Add(new Run { Text = "    " + device.Name[(paren + 2)..^1], Foreground = Brush("TextMutedBrush") });
        }
        else
        {
            name.Text = device.Name;
        }
        var check = new CheckBox { Content = name, IsChecked = chosen.Any(d => d.Id == device.Id), Padding = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationName(check, device.Name);
        check.Checked += (_, _) => { if (!chosen.Any(d => d.Id == device.Id)) chosen.Add(device); changed?.Invoke(); };
        check.Unchecked += (_, _) => { chosen.RemoveAll(d => d.Id == device.Id); changed?.Invoke(); };
        return check;
    }

    private static void AutomationName(UIElement element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    private StackPanel SectionHeader(string title, string? hint, double top = 0)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, top, 0, 4) };
        panel.Children.Add(Text(title, 14, "TextPrimaryBrush", semiBold: true));
        if (hint != null)
            panel.Children.Add(Text(hint, 13, "TextMutedBrush"));
        return panel;
    }

    private Border Card(UIElement child) => new()
    {
        Background = Brush("BgCardBrush"),
        BorderBrush = Brush("BorderSubtleBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(16, 12, 16, 12),
        Margin = new Thickness(0, 0, 0, 4),
        Child = child
    };

    private TextBlock Text(string text, double size, string brush, bool semiBold = false, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        Foreground = Brush(brush),
        FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
        Margin = margin ?? new Thickness(0)
    };

    private Style Style(string key) => (Style)RootGrid.Resources[key];

    private static Brush? Brush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;
}
