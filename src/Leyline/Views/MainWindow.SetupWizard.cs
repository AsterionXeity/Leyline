using Leyline.Models;
using Leyline.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Leyline.Views;

/// <summary>
/// First-start setup: Leyline's sound card, what you plug in, which apps get their own channel, where you hear each,
/// and Windows' default devices. Shown until it is finished; "Finish later" hides it for this session.
/// </summary>
public sealed partial class MainWindow
{
    private enum SetupStep { SoundCard, Devices, Apps, Hearing, Finish }

    private readonly List<SetupStep> _setupSteps = new();
    private int _setupIndex;
    private SetupChoices _setup = new();
    private List<AudioDeviceInfo> _setupInputChoices = new();
    private List<AudioDeviceInfo> _setupListenChoices = new();
    private SetupAppChannel? _setupPickerChannel;
    private bool _setupLaterOnce;

    private void ShowSetupWizardIfNeeded()
    {
        if (!_vm.NeedsFirstStartSetup)
            return;

        _setup = new SetupChoices();
        _setup.AppChannels.AddRange(_vm.SetupAppChannelChoices());
        _setupInputChoices = _vm.SetupInputChoices();
        _setupListenChoices = _vm.SetupListenChoices();

        // Start from what is set up already: the monitor device, else Windows' default playback device
        var listening = _setupListenChoices.FirstOrDefault(d => d.Id == _vm.Config.MonitorOutputDeviceId)
                        ?? _setupListenChoices.FirstOrDefault(d => d.IsDefault);
        if (listening != null)
            _setup.ListenDevices.Add(listening);
        _setup.Inputs.AddRange(_setupInputChoices.Where(d =>
            _vm.Channels.Any(c => c.SourceType == ChannelSourceType.MicrophoneInput && c.DeviceId == d.Id)));

        _setupSteps.Clear();
        if (_vm.DriverNeedsAttention)
            _setupSteps.Add(SetupStep.SoundCard);
        _setupSteps.AddRange([SetupStep.Devices, SetupStep.Apps, SetupStep.Hearing, SetupStep.Finish]);
        _setupIndex = 0;
        _setupLaterOnce = _vm.FirstStartSetupWasPostponed;

        StartupDriverPromptOverlay.Visibility = Visibility.Collapsed;
        FullModeRootGrid.Visibility = Visibility.Visible;
        SetupWizardOverlay.Visibility = Visibility.Visible;
        RenderSetupStep();
    }

    private void RenderSetupStep()
    {
        var step = _setupSteps[_setupIndex];
        SetupWizardBody.Children.Clear();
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
        var card = Card(new StackPanel { Children = { status, install } });
        SetupWizardBody.Children.Add(card);
        install.Visibility = _vm.DriverNeedsAttention ? Visibility.Visible : Visibility.Collapsed;
        SetupWizardBody.Children.Add(Text("You can also do this later in Settings → Leyline Virtual Audio.", 12, "TextMutedBrush", margin: new Thickness(0, 10, 0, 0)));
    }

    private void RenderDevicesStep()
    {
        SetupWizardTitle.Text = "What do you plug in?";
        SetupWizardSubtitle.Text = "Leyline gives each microphone or instrument its own channel, and plays your mix where you listen.";

        SetupWizardBody.Children.Add(SectionHeader("Microphones and instruments", "each its own channel"));
        if (_setupInputChoices.Count == 0)
            SetupWizardBody.Children.Add(Text("No microphones or instruments found.", 13, "TextMutedBrush"));
        foreach (var device in _setupInputChoices)
            SetupWizardBody.Children.Add(DeviceCheck(device, _setup.Inputs));

        SetupWizardBody.Children.Add(SectionHeader("Where you listen", "tick each one you use", top: 22));
        if (_setupListenChoices.Count == 0)
            SetupWizardBody.Children.Add(Text("No headphones or speakers found.", 13, "TextMutedBrush"));
        foreach (var device in _setupListenChoices)
            SetupWizardBody.Children.Add(DeviceCheck(device, _setup.ListenDevices));
    }

    private void RenderAppsStep()
    {
        SetupWizardTitle.Text = "Which apps do you want to separate?";
        SetupWizardSubtitle.Text = "Each one gets its own channel and fader. Everything else stays on System.";

        foreach (var choice in _setup.AppChannels)
        {
            var check = new CheckBox { IsChecked = choice.IsSelected, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
            var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            title.Children.Add(Text(choice.Name, 15, "TextPrimaryBrush", semiBold: true));
            title.Children.Add(Text(AppSummary(choice), 12, "TextMutedBrush"));

            var pick = new Button { Content = "Choose apps", Style = Style("MatBtn"), VerticalAlignment = VerticalAlignment.Center, IsEnabled = choice.IsSelected };
            pick.Click += (_, _) => OpenSetupAppPicker(choice);
            check.Checked += (_, _) => { choice.IsSelected = true; pick.IsEnabled = true; };
            check.Unchecked += (_, _) => { choice.IsSelected = false; pick.IsEnabled = false; };

            var row = new Grid { ColumnSpacing = 14 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon { Glyph = choice.Icon, FontSize = 20, Foreground = Brush("AccentPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(icon, 1);
            Grid.SetColumn(title, 2);
            Grid.SetColumn(pick, 3);
            row.Children.Add(check);
            row.Children.Add(icon);
            row.Children.Add(title);
            row.Children.Add(pick);
            SetupWizardBody.Children.Add(Card(row));
        }
    }

    private void RenderHearingStep()
    {
        SetupWizardTitle.Text = "Where do you want to hear each?";
        string listen = _setup.ListenDevices.Count == 0 ? "your headphones"
            : _setup.ListenDevices.Count == 1 ? _setup.ListenDevices[0].Name
            : $"{_setup.ListenDevices[0].Name} and {_setup.ListenDevices.Count - 1} more";
        SetupWizardSubtitle.Text = $"\"You\" plays in {listen}. \"Stream\" goes to Stream Mix, which OBS records.";

        SetupWizardBody.Children.Add(HearingRow("System", "Everything else your computer plays",
            () => _setup.SystemHearInHeadphones, v => _setup.SystemHearInHeadphones = v,
            () => _setup.SystemSendToStream, v => _setup.SystemSendToStream = v));
        foreach (var choice in _setup.AppChannels.Where(c => c.IsSelected))
        {
            SetupWizardBody.Children.Add(HearingRow(choice.Name, AppSummary(choice),
                () => choice.HearInHeadphones, v => choice.HearInHeadphones = v,
                () => choice.SendToStream, v => choice.SendToStream = v));
        }
        if (_setup.Inputs.Count > 0)
        {
            SetupWizardBody.Children.Add(Text(
                "Microphones go to Stream Mix and to Leyline's Microphone (for Discord), not to your headphones, so you don't hear yourself. Change that any time on the mixer.",
                12, "TextMutedBrush", margin: new Thickness(0, 10, 0, 0)));
        }
    }

    private void RenderFinishStep()
    {
        SetupWizardTitle.Text = "Send your computer's sound through Leyline";
        SetupWizardSubtitle.Text =
            "Leyline can make its devices Windows' defaults, so everything you haven't given a channel plays on System " +
            "instead of going straight to your headphones.";

        var systemDefault = new CheckBox { IsChecked = _setup.MakeSystemDefault, Content = "Make System (Leyline Virtual Audio) the default playback device (recommended)" };
        systemDefault.Checked += (_, _) => _setup.MakeSystemDefault = true;
        systemDefault.Unchecked += (_, _) => _setup.MakeSystemDefault = false;
        var micDefault = new CheckBox { IsChecked = _setup.MakeMicrophoneDefaultForVoice, Content = "Make Microphone (Leyline Virtual Audio) the microphone for calls, so Discord and Teams hear your processed voice" };
        micDefault.Checked += (_, _) => _setup.MakeMicrophoneDefaultForVoice = true;
        micDefault.Unchecked += (_, _) => _setup.MakeMicrophoneDefaultForVoice = false;
        SetupWizardBody.Children.Add(Card(new StackPanel { Spacing = 8, Children = { systemDefault, micDefault } }));

        var summary = new List<string>();
        if (_setup.Inputs.Count > 0) summary.Add($"{_setup.Inputs.Count} microphone/instrument channel(s)");
        int apps = _setup.AppChannels.Count(c => c.IsSelected);
        if (apps > 0) summary.Add($"{apps} app channel(s)");
        if (_setup.ListenDevices.Count > 0) summary.Add($"your mix plays in {string.Join(", ", _setup.ListenDevices.Select(d => d.Name))}");
        if (summary.Count > 0)
            SetupWizardBody.Children.Add(Text("Leyline will set up: " + string.Join("; ", summary) + ".", 13, "TextSecondaryBrush", margin: new Thickness(0, 14, 0, 0)));
        SetupWizardBody.Children.Add(Text("You can change all of this later on the mixer and in Settings.", 12, "TextMutedBrush", margin: new Thickness(0, 6, 0, 0)));
    }

    // ---- App picker ------------------------------------------------------------------------------------------

    private void OpenSetupAppPicker(SetupAppChannel choice)
    {
        _setupPickerChannel = choice;
        SetupAppPickerTitle.Text = $"Which apps go to {choice.Name}?";
        SetupAppPickerList.Children.Clear();

        var (open, notOpen) = _vm.SetupAppPickerChoices();
        SetupAppPickerList.Children.Add(SectionHeader("Open right now", null));
        if (open.Count == 0)
            SetupAppPickerList.Children.Add(Text("No apps are playing sound right now.", 12.5, "TextMutedBrush"));
        foreach (var app in open)
            SetupAppPickerList.Children.Add(AppCheck(choice, string.IsNullOrWhiteSpace(app.DisplayName) ? app.ProcessName : app.DisplayName, app.ProcessName));

        if (notOpen.Count > 0)
        {
            SetupAppPickerList.Children.Add(SectionHeader("Not open", null, top: 14));
            foreach (string name in notOpen)
                SetupAppPickerList.Children.Add(AppCheck(choice, name, name));
        }

        SetupAppPickerOverlay.Visibility = Visibility.Visible;
    }

    private CheckBox AppCheck(SetupAppChannel choice, string appName, string processName)
    {
        // An app plays to one channel: picking it here takes it off the others
        var other = _setup.AppChannels.FirstOrDefault(c => c != choice &&
            c.Apps.Any(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)));
        var check = new CheckBox
        {
            Content = other != null ? $"{appName}   (now on {other.Name})" : appName,
            IsChecked = choice.Apps.Any(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase))
        };
        check.Checked += (_, _) =>
        {
            foreach (var c in _setup.AppChannels)
                c.Apps.RemoveAll(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
            choice.Apps.Add((appName, processName));
        };
        check.Unchecked += (_, _) =>
            choice.Apps.RemoveAll(a => a.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase));
        return check;
    }

    private void SetupAppPickerDone_Click(object sender, RoutedEventArgs e)
    {
        SetupAppPickerOverlay.Visibility = Visibility.Collapsed;
        if (_setupPickerChannel != null && _setupPickerChannel.Apps.Count > 0)
            _setupPickerChannel.IsSelected = true;
        _setupPickerChannel = null;
        RenderSetupStep();
    }

    // ---- Navigation ------------------------------------------------------------------------------------------

    private void SetupWizardNext_Click(object sender, RoutedEventArgs e)
    {
        if (_setupSteps[_setupIndex] == SetupStep.Finish)
        {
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
        // First click: hide it until next start. "Skip setup for good" (shown on a later start): never again.
        if (_setupLaterOnce)
            _vm.SkipFirstStartSetup();
        else
            _vm.PostponeFirstStartSetup();
        SetupWizardOverlay.Visibility = Visibility.Collapsed;
    }

    // ---- Building blocks -------------------------------------------------------------------------------------

    private static string AppSummary(SetupAppChannel choice) => choice.Apps.Count switch
    {
        0 => choice.Description,
        <= 3 => string.Join(", ", choice.Apps.Select(a => a.AppName)),
        _ => $"{string.Join(", ", choice.Apps.Take(3).Select(a => a.AppName))} and {choice.Apps.Count - 3} more"
    };

    private CheckBox DeviceCheck(AudioDeviceInfo device, List<AudioDeviceInfo> chosen)
    {
        var check = new CheckBox { Content = device.Name, IsChecked = chosen.Any(d => d.Id == device.Id) };
        check.Checked += (_, _) => { if (!chosen.Any(d => d.Id == device.Id)) chosen.Add(device); };
        check.Unchecked += (_, _) => chosen.RemoveAll(d => d.Id == device.Id);
        return check;
    }

    private Border HearingRow(string name, string description,
        Func<bool> getYou, Action<bool> setYou, Func<bool> getStream, Action<bool> setStream)
    {
        var you = new ToggleButton(this, "You", getYou(), setYou);
        var stream = new ToggleButton(this, "Stream", getStream(), setStream);

        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        title.Children.Add(Text(name, 15, "TextPrimaryBrush", semiBold: true));
        title.Children.Add(Text(description, 12, "TextMutedBrush"));

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(you.Button, 1);
        Grid.SetColumn(stream.Button, 2);
        row.Children.Add(title);
        row.Children.Add(you.Button);
        row.Children.Add(stream.Button);
        return Card(row);
    }

    /// <summary>A pill that lights up when on (the setup's "You" / "Stream" choices).</summary>
    private sealed class ToggleButton
    {
        public Button Button { get; }
        private bool _on;

        public ToggleButton(MainWindow window, string label, bool on, Action<bool> changed)
        {
            _on = on;
            Button = new Button { Content = label, MinWidth = 86, Padding = new Thickness(14, 8, 14, 8), VerticalAlignment = VerticalAlignment.Center };
            void Paint() => Button.Style = window.Style(_on ? "MatPrimaryBtn" : "MatBtn");
            Paint();
            Button.Click += (_, _) => { _on = !_on; changed(_on); Paint(); };
        }
    }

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
