using System.Collections.Specialized;
using System.Diagnostics;
using Leyline.Models;
using Leyline.Services;
using Leyline.ViewModels;
using Leyline.VirtualAudio;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Leyline.Views;

/// <summary>
/// The mixer as channel strips: a status bar (Leyline · Mixer, the clock device, sample rate, online), the inputs
/// (one strip per channel: source, a fader that is its own meter, where you hear it, which buses it feeds, M / S / FX),
/// the outputs (where you listen) and the buses. Apps are lassoed onto a channel in a picker over the mixer, and a
/// channel that isn't set up yet shows a guide beside it.
/// </summary>
public sealed partial class MainWindow
{
    private sealed class StripView
    {
        public required ChannelStripModel Channel { get; init; }
        public Border Root { get; set; } = null!;
        public required FaderMeter Fader { get; init; }
        public required StackPanel Icons { get; init; }
        public required Button SetupChip { get; init; }
        public ComboBox? Device { get; init; }
        /// <summary>What the setup chip covers (the device picker or the Leyline device pill).</summary>
        public FrameworkElement? SourceLabel { get; init; }
        public string IconsKey { get; set; } = string.Empty;
        public List<(Button Button, Func<bool> IsOn, ToggleKind Kind)> Toggles { get; } = new();
    }

    private sealed class BusView
    {
        public required OutputMixBusModel Mix { get; init; }
        public required FaderMeter Fader { get; init; }
        public required Func<float> Level { get; init; }
        public required Func<double> Volume { get; init; }
        public List<(Button Button, Func<bool> IsOn, ToggleKind Kind)> Toggles { get; } = new();
        public Border? Dot { get; init; }
        public TextBlock? Sources { get; init; }
    }

    private enum ToggleKind { Hardware, Speakers, Bus, Mute, Solo, Effects }

    private static readonly Color MixerGreen = Color.FromArgb(255, 0x3D, 0xDC, 0x97);
    private static readonly Color MixerBlue = Color.FromArgb(255, 0x3B, 0x8C, 0xFF);   // speakers
    private static readonly Color MixerRed = Color.FromArgb(255, 0xE5, 0x48, 0x4D);
    private static readonly Color MixerAmber = Color.FromArgb(255, 0xF2, 0xC1, 0x4E);
    private static readonly Color MixerMuted = Color.FromArgb(255, 0x8A, 0x8F, 0x98);
    private static readonly Color MixerDarkText = Color.FromArgb(255, 0x10, 0x12, 0x14);
    // A faint lavender outline on every button, so an off button still reads as a button
    private static readonly Color MixerButtonBorder = Color.FromArgb(0x66, 0x91, 0x91, 0xED);
    private const double HeaderHeight = 58;
    private const double SourceHeight = 30;

    private readonly List<StripView> _strips = new();
    private readonly List<BusView> _busViews = new();
    private bool _mixerRunning;
    private int _mixerTick;
    private readonly Stopwatch _mixerClock = Stopwatch.StartNew();
    private long _lastMixerSyncMs;
    private long _lastSetupCheckMs;
    private ChannelStripModel? _selectedStripChannel;
    private bool _mixerSyncing;
    private TextBlock? _statusClock;
    private TextBlock? _statusRate;
    private string _hardwareKey = "";
    private bool _hardwareCheckQueued;

    // Per channel: the mixes a HW button that stands for two of them switched off
    private readonly Dictionary<string, List<string>> _switchedOffTogether = new();
    private TextBlock? _statusOnline;
    private Border? _statusDot;
    private ComboBox? _outputDeviceCombo;
    private Grid? _lassoOverlay;
    private ChannelStripModel? _lassoChannel;
    private StackPanel? _lassoList;
    private Flyout? _setupGuide;

    // ---- Start / switch ---------------------------------------------------------------------------------------

    private void InitStripMixer()
    {
        _vm.Channels.CollectionChanged += (_, e) =>
        {
            foreach (var channel in e.NewItems?.OfType<ChannelStripModel>() ?? [])
                channel.PropertyChanged += OnChannelRenamed;
            DispatcherQueue.TryEnqueue(BuildStripMixer);
            FlowRoutesChanged();
            // An open app picker must not go on filling a channel that was removed or replaced
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_lassoChannel != null && !_vm.Channels.Contains(_lassoChannel))
                    CloseLasso();
            });
        };
        foreach (var channel in _vm.Channels)
            channel.PropertyChanged += OnChannelRenamed;
        _vm.MixBuses.CollectionChanged += (_, e) =>
        {
            foreach (var mix in e.NewItems?.OfType<OutputMixBusModel>() ?? [])
                mix.PropertyChanged += OnMixRenamed;
            DispatcherQueue.TryEnqueue(BuildStripMixer);
            FlowRoutesChanged();
        };
        foreach (var mix in _vm.MixBuses)
            mix.PropertyChanged += OnMixRenamed;
        // Devices plugged in or out (the list is emptied and filled again), or another one picked to listen on
        _vm.ListenDevices.CollectionChanged += (_, _) => CheckHardwareButtons();
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedMonitorDevice))
                CheckHardwareButtons();
        };
        ShowMixerLayout(!_vm.Config.UseMatrixMixer);
        _vm.SavedDevicesMissing += ShowMissingDevicesPopup;
        _vm.StartDeviceWatch();
    }

    // ---- Saved devices missing popup ------------------------------------------------------------------------------

    private Border? _missingPopup;
    private DispatcherQueueTimer? _missingPopupTimer;

    /// <summary>A card at the bottom right of the window: how many saved devices are missing, and which.</summary>
    private void ShowMissingDevicesPopup(IReadOnlyList<string> devices)
    {
        if (_missingPopup != null)
            RootGrid.Children.Remove(_missingPopup);

        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(MixerAmber), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0) };
        var text = new StackPanel { Spacing = 3 };
        text.Children.Add(new TextBlock
        {
            Text = devices.Count == 1 ? "A saved device is missing" : $"{devices.Count} saved devices are missing",
            FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush")
        });
        text.Children.Add(new TextBlock
        {
            Text = string.Join("\n", devices.Take(4)) + (devices.Count > 4 ? $"\nand {devices.Count - 4} more" : ""),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextSecondaryBrush")
        });
        text.Children.Add(new TextBlock
        {
            Text = "Plug them back in, or pick a replacement on their channels.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextMutedBrush"), Margin = new Thickness(0, 2, 0, 0)
        });
        var close = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 10 }, Width = 24, Height = 24, Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top, Foreground = Brush("TextMutedBrush")
        };
        ToolTipService.SetToolTip(close, "Close");
        AutomationName(close, "Close");

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(dot);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);

        var popup = new Border
        {
            Width = 340, Padding = new Thickness(14, 12, 8, 14), Margin = new Thickness(0, 0, 20, 20), CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Background = Brush("BgCardBrush"), BorderBrush = new SolidColorBrush(MixerButtonBorder), BorderThickness = new Thickness(1),
            Child = grid
        };
        Grid.SetRow(popup, 1);
        Canvas.SetZIndex(popup, 100);
        _missingPopup = popup;
        RootGrid.Children.Add(popup);

        void Hide()
        {
            _missingPopupTimer?.Stop();
            RootGrid.Children.Remove(popup);
            if (_missingPopup == popup)
                _missingPopup = null;
        }
        close.Click += (_, _) => Hide();

        _missingPopupTimer?.Stop();
        _missingPopupTimer = DispatcherQueue.CreateTimer();
        _missingPopupTimer.Interval = TimeSpan.FromSeconds(12);
        _missingPopupTimer.IsRepeating = false;
        _missingPopupTimer.Tick += (_, _) => Hide();
        _missingPopupTimer.Start();
    }

    private DispatcherQueueTimer? _mixRenameTimer;

    // A channel renamed (or recoloured) in its settings: rebuild once typing pauses
    private void OnChannelRenamed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChannelStripModel.Name) or nameof(ChannelStripModel.IsHidden))
            DispatcherQueue.TryEnqueue(RebuildMixerSoon);
    }

    // A bus renamed (or given a new icon) in its settings: rebuild once typing pauses
    private void OnMixRenamed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OutputMixBusModel.Name) or nameof(OutputMixBusModel.Icon))
            DispatcherQueue.TryEnqueue(RebuildMixerSoon);
    }

    private void RebuildMixerSoon()
    {
        if (_mixRenameTimer == null)
        {
            _mixRenameTimer = DispatcherQueue.CreateTimer();
            _mixRenameTimer.Interval = TimeSpan.FromMilliseconds(300);
            _mixRenameTimer.IsRepeating = false;
            _mixRenameTimer.Tick += (_, _) => BuildStripMixer();
        }
        _mixRenameTimer.Stop();
        _mixRenameTimer.Start();
    }

    private void ShowMixerLayout(bool strips)
    {
        _vm.Config.UseMatrixMixer = !strips;
        StripMixerHost.Visibility = strips ? Visibility.Visible : Visibility.Collapsed;
        MatrixHeaderGrid.Visibility = strips ? Visibility.Collapsed : Visibility.Visible;
        MatrixScroller.Visibility = strips ? Visibility.Collapsed : Visibility.Visible;
        if (strips)
        {
            BuildStripMixer();
            // Meters move on every frame the screen draws (60 fps or more), not on a slower timer
            if (!_mixerRunning)
                CompositionTarget.Rendering += MixerTick;
            _mixerRunning = true;
        }
        else
        {
            if (_mixerRunning)
                CompositionTarget.Rendering -= MixerTick;
            _mixerRunning = false;
        }
    }

    private void ShowStripMixer_Click(object sender, RoutedEventArgs e)
    {
        ShowMixerLayout(true);
        _vm.SaveConfig();
    }

    // ---- Layout -----------------------------------------------------------------------------------------------

    private void BuildStripMixer()
    {
        if (StripMixerHost.Visibility != Visibility.Visible)
            return;
        _strips.Clear();
        _busViews.Clear();
        StripMixerHost.Children.Clear();
        _hardwareKey = HardwareKey();

        var root = new Grid { RowSpacing = 12 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(StatusBar());

        var sections = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, Padding = new Thickness(0, 0, 0, 8) };
        sections.Children.Add(InputsSection());
        sections.Children.Add(Divider());
        sections.Children.Add(OutputsSection());
        sections.Children.Add(Divider());
        sections.Children.Add(BusesSection());
        var scroller = new ScrollViewer
        {
            Content = sections,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled
        };
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);

        StripMixerHost.Children.Add(root);
        if (!ReferenceEquals(_lassoOverlay?.Parent, AudioFlowView))   // open over Audio Flow: it stays
            _lassoOverlay = null;
        SyncMixer();
    }

    private UIElement Divider() => new Border { Width = 1, Margin = new Thickness(0, 34, 0, 0), Background = Brush("BorderSubtleBrush") };

    /// <summary>LEYLINE · MIXER on the left; the clock device, sample rate and online state on the right.</summary>
    private UIElement StatusBar()
    {
        var bar = new Grid
        {
            Padding = new Thickness(14, 8, 8, 8),
            CornerRadius = new CornerRadius(8),
            Background = Brush("BgCardBrush"),
            BorderBrush = Brush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1)
        };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Caps("LEYLINE", "TextPrimaryBrush", bold: true));
        left.Children.Add(Caps("·", "TextMutedBrush"));
        left.Children.Add(Caps("MIXER", "TextSecondaryBrush"));
        bar.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        right.Children.Add(Caps("MASTER CLOCK", "TextMutedBrush"));
        right.Children.Add(_statusClock = Caps("", "TextPrimaryBrush"));
        right.Children.Add(Caps("·", "TextMutedBrush"));
        right.Children.Add(_statusRate = Caps($"{_vm.ListeningRateKhz} KHZ", "TextPrimaryBrush"));
        right.Children.Add(Caps("·", "TextMutedBrush"));
        // The online state opens what Leyline is doing and what is still loading
        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        state.Children.Add(_statusDot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center });
        state.Children.Add(_statusOnline = Caps("", "TextPrimaryBrush"));
        state.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 9, Foreground = Brush("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Center });
        var stateButton = new Button
        {
            Content = state, Padding = new Thickness(8, 3, 8, 3), Background = new SolidColorBrush(Colors.Transparent),
            BorderBrush = new SolidColorBrush(MixerButtonBorder), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(stateButton, "What Leyline is doing, and what's still loading");
        stateButton.Click += (_, _) => ShowStatusPopup(stateButton);
        right.Children.Add(stateButton);
        Grid.SetColumn(right, 2);
        bar.Children.Add(right);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var matrix = IconButton("", "Show the mixer as a grid of channels and mixes");
        matrix.Click += (_, _) => { ShowMixerLayout(false); _vm.SaveConfig(); };
        var record = IconButton("", "Record Stream Mix to a WAV file");
        record.Command = _vm.ToggleRecordStreamCommand;
        var compact = IconButton("", "Switch to the compact mini-mixer");
        compact.Click += ToggleCompactWindow_Click;
        buttons.Children.Add(matrix);
        buttons.Children.Add(record);
        buttons.Children.Add(compact);
        Grid.SetColumn(buttons, 3);
        bar.Children.Add(buttons);
        return bar;
    }

    /// <summary>A section's title, and on the right: − (remove one), how many there are, + (add one).</summary>
    private Grid Section(string title, string count, Action<FrameworkElement>? add, string addTip,
        Action<FrameworkElement>? remove, string removeTip, UIElement content)
    {
        var grid = new Grid { RowSpacing = 10 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid { MinHeight = 22 };
        var titleText = Caps(title, "TextMutedBrush");
        titleText.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(titleText);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 0, 0) };
        right.Children.Add(CountButton("−", removeTip, remove));
        var number = Caps(count, "TextPrimaryBrush", bold: true);
        number.VerticalAlignment = VerticalAlignment.Center;
        number.MinWidth = 12;
        number.TextAlignment = TextAlignment.Center;
        right.Children.Add(number);
        right.Children.Add(CountButton("+", addTip, add));
        header.Children.Add(right);
        grid.Children.Add(header);
        Grid.SetRow((FrameworkElement)content, 1);
        grid.Children.Add(content);
        return grid;
    }

    // ---- Inputs -----------------------------------------------------------------------------------------------

    private UIElement InputsSection()
    {
        var strips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        // Microphones first, then the rest in their own order
        foreach (var channel in _vm.Channels.OrderBy(c => c.IsHardwareInput ? 0 : 1))
            strips.Children.Add(InputStrip(channel));
        return Section("INPUTS", _vm.Channels.Count.ToString(),
            anchor => CreateChannelFlyout.ShowAt(anchor), "Add a channel",
            _vm.Channels.Count == 0 ? null : anchor =>
            {
                var channel = _selectedStripChannel is { } picked && _vm.Channels.Contains(picked)
                    ? picked
                    : _vm.Channels.OrderBy(c => c.IsHardwareInput ? 0 : 1).Last();
                ConfirmRemove(anchor, $"Remove the {channel.Name} channel? Its apps go back to the Windows default device.",
                    () => _vm.RemoveChannelCommand.Execute(channel));
            },
            "Remove the selected channel (or the last one)",
            strips);
    }

    private Button CountButton(string label, string tip, Action<FrameworkElement>? click)
    {
        var button = new Button
        {
            Content = label, Width = 22, Height = 20, Padding = new Thickness(0, 0, 0, 1), MinHeight = 0, MinWidth = 0, FontSize = 12,
            Style = Style("MatBtn"), BorderBrush = new SolidColorBrush(MixerButtonBorder), BorderThickness = new Thickness(1),
            IsEnabled = click != null
        };
        if (!string.IsNullOrEmpty(tip))
            ToolTipService.SetToolTip(button, tip);
        AutomationName(button, string.IsNullOrEmpty(tip) ? label : tip);
        if (click != null)
            button.Click += (_, _) => click(button);
        return button;
    }

    /// <summary>Asks before removing something: a small flyout with what goes and a Remove button.</summary>
    private void ConfirmRemove(FrameworkElement anchor, string text, Action remove)
    {
        var flyout = new Flyout();
        var yes = new Button { Content = "Remove", Style = Style("MatDangerBtn"), HorizontalAlignment = HorizontalAlignment.Right };
        yes.Click += (_, _) => { flyout.Hide(); remove(); };
        flyout.Content = new StackPanel
        {
            Spacing = 10, MaxWidth = 260,
            Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 }, yes }
        };
        flyout.ShowAt(anchor);
    }

    private Border InputStrip(ChannelStripModel channel)
    {
        var grid = new Grid { RowSpacing = 8 };
        for (int i = 0; i < 6; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        // Name (double-click: channel settings) and its apps
        var name = new TextBlock
        {
            Text = channel.Name.ToUpperInvariant(), FontSize = 13, FontWeight = FontWeights.Bold, CharacterSpacing = 40,
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brush("TextPrimaryBrush")
        };
        ToolTipService.SetToolTip(name, $"{channel.Name} • double-click for channel settings");
        var accent = new Border { Height = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(36, 0, 36, 6), Background = HexBrush(channel.AccentHex) };
        var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Height = 16, Margin = new Thickness(0, 4, 0, 0) };
        // Fixed heights, so every strip's fader starts at the same height whatever sits above it
        grid.Children.Add(new StackPanel { Height = HeaderHeight, Children = { accent, name, icons } });

        // Source: the microphone it listens to, or its Leyline device plus the lasso for apps
        var source = new Grid { ColumnSpacing = 6, Height = SourceHeight };
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ComboBox? device = null;
        FrameworkElement sourceLabel;
        if (channel.IsHardwareInput)
        {
            device = new ComboBox
            {
                ItemsSource = _vm.CaptureDevicesWithNone, DisplayMemberPath = "Name", FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Stretch, Height = SourceHeight, MinHeight = 0, Padding = new Thickness(8, 2, 4, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            device.SelectedItem = _vm.CaptureDevicesWithNone.FirstOrDefault(d => d.Id == channel.DeviceId) ?? _vm.CaptureDevicesWithNone.FirstOrDefault();
            device.SelectionChanged += (_, _) =>
            {
                if (_mixerSyncing || device.SelectedItem is not AudioDeviceInfo picked)
                    return;
                _vm.ChangeChannelDevice(channel, picked.IsNone ? null : picked.Id);
            };
            Grid.SetColumnSpan(device, 2);
            source.Children.Add(device);
            sourceLabel = device;
        }
        else
        {
            var cable = LeylineCableService.Find(channel.CableId);
            var pill = new Border
            {
                Background = Brush("BgPillBrush"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 0, 8, 0),
                Child = new TextBlock
                {
                    Text = cable != null ? $"{cable.DisplayName} · Leyline" : "Not on a Leyline device",
                    FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            ToolTipService.SetToolTip(pill, cable != null
                ? $"Apps on this channel play on {cable.DisplayName} ({LeylineDriverService.DeviceName})"
                : "This channel listens to its own device");
            source.Children.Add(pill);
            sourceLabel = pill;
            var lasso = IconButton("\uE72A", $"Send apps to {channel.Name}");
            lasso.Click += (_, _) => OpenLasso(channel);
            Grid.SetColumn(lasso, 1);
            source.Children.Add(lasso);
        }
        Grid.SetRow(source, 1);
        grid.Children.Add(source);

        // Not set up yet: a chip that opens the guide beside the strip
        var setup = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(6, 3, 6, 3), MinHeight = 0,
            Background = new SolidColorBrush(Color.FromArgb(40, MixerAmber.R, MixerAmber.G, MixerAmber.B)),
            BorderBrush = new SolidColorBrush(MixerAmber), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Content = new TextBlock { Text = "SET UP", FontSize = 10.5, FontWeight = FontWeights.SemiBold, CharacterSpacing = 120, Foreground = new SolidColorBrush(MixerAmber) },
            Visibility = Visibility.Collapsed, Height = SourceHeight, VerticalAlignment = VerticalAlignment.Center
        };
        // It covers the source line (the lasso stays beside it) instead of pushing the fader down
        source.Children.Add(setup);

        // The fader is its own meter
        var fader = new FaderMeter { Value = channel.InputVolume, MinHeight = 170, HorizontalAlignment = HorizontalAlignment.Center };
        AutomationName(fader, $"{channel.Name} volume");
        fader.ValueChanged += gain => channel.InputVolume = (float)gain;
        Grid.SetRow(fader, 2);
        grid.Children.Add(fader);

        var view = new StripView { Channel = channel, Fader = fader, Icons = icons, SetupChip = setup, Device = device, SourceLabel = sourceLabel };

        // HW: where you hear it (what you listen on, then each other listening device's mix)
        var hw = new StackPanel { Spacing = 4 };
        hw.Children.Add(SmallLabel("HW"));
        var sameDevice = _vm.MixesOnMainDevice();   // the main button stands for these too
        foreach (var mix in ListeningMixes().Except(sameDevice))
        {
            var m = mix;
            var all = m == _vm.MixBuses[0] ? sameDevice.Prepend(m).ToList() : [m];
            bool IsOn() => all.Any(x => _vm.SendFor(channel, x).IsEnabled);
            var kind = _vm.PlaysOnSpeakers(m) ? ToggleKind.Speakers : ToggleKind.Hardware;
            var button = Toggle(HardwareLabel(m), kind);
            ToolTipService.SetToolTip(button, $"Hear {channel.Name} on {HardwareName(m)}");
            button.Click += (_, _) =>
            {
                if (IsOn())
                {
                    var on = all.Where(x => _vm.SendFor(channel, x).IsEnabled).ToList();
                    if (all.Count > 1)
                        _switchedOffTogether[channel.Id] = on.Select(x => x.Id).ToList();
                    foreach (var x in on)
                        _vm.SetSend(channel, x, false);
                }
                else
                {
                    // One button for two mixes: what it switched off comes back, not just the main one
                    var back = _switchedOffTogether.Remove(channel.Id, out var ids) ? all.Where(x => ids.Contains(x.Id)).ToList() : [];
                    // Listening to another mix there, Personal isn't heard: the device's own mix is
                    foreach (var x in back.Count > 0 ? back : _vm.ListeningMixIndex == 0 ? [m] : all)
                        _vm.SetSend(channel, x, true);
                }
                SyncStrip(view);
            };
            view.Toggles.Add((button, IsOn, kind));
            hw.Children.Add(button);
        }
        if (_vm.SpeakersToOffer() is { Count: > 0 } speakers)
            hw.Children.Add(OfferSpeakersButton(channel, speakers, view));
        Grid.SetRow(hw, 3);
        grid.Children.Add(hw);

        // BUS: which mixes it feeds
        var buses = new StackPanel { Spacing = 4 };
        buses.Children.Add(SmallLabel("BUS"));
        foreach (var mix in BusMixes())
        {
            var m = mix;
            var button = Toggle(m.Name.ToUpperInvariant(), ToggleKind.Bus);
            ToolTipService.SetToolTip(button, $"Send {channel.Name} to {m.Name}");
            button.Click += (_, _) => { _vm.SetSend(channel, m, !_vm.SendFor(channel, m).IsEnabled); SyncStrip(view); };
            view.Toggles.Add((button, () => _vm.SendFor(channel, m).IsEnabled, ToggleKind.Bus));
            buses.Children.Add(button);
        }
        Grid.SetRow(buses, 4);
        grid.Children.Add(buses);

        // M / S / FX
        var row = new Grid { ColumnSpacing = 6 };
        for (int i = 0; i < 3; i++)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var mute = Toggle("M", ToggleKind.Mute, round: true);
        ToolTipService.SetToolTip(mute, "Mute");
        mute.Click += (_, _) => { channel.IsInputMuted = !channel.IsInputMuted; SyncStrip(view); };
        view.Toggles.Add((mute, () => channel.IsInputMuted, ToggleKind.Mute));
        var solo = Toggle("S", ToggleKind.Solo, round: true);
        ToolTipService.SetToolTip(solo, "Solo: hear only this channel (and other soloed ones)");
        solo.Click += (_, _) => { _vm.ToggleSolo(channel); SyncMixer(); };
        view.Toggles.Add((solo, () => _vm.IsSoloed(channel), ToggleKind.Solo));
        var fx = Toggle("FX", ToggleKind.Effects, round: true);
        fx.Tag = channel;
        ToolTipService.SetToolTip(fx, channel.FxSummaryText);
        fx.Click += OpenChannelEffects_Click;
        view.Toggles.Add((fx, () => channel.HasActiveFx, ToggleKind.Effects));
        Grid.SetColumn(solo, 1);
        Grid.SetColumn(fx, 2);
        row.Children.Add(mute);
        row.Children.Add(solo);
        row.Children.Add(fx);
        Grid.SetRow(row, 5);
        grid.Children.Add(row);

        var border = new Border
        {
            Width = 150,
            Padding = new Thickness(10, 10, 10, 12),
            CornerRadius = new CornerRadius(12),
            Background = Brush("BgCardBrush"),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            Child = grid
        };
        border.PointerPressed += (_, _) => SelectStrip(channel);
        name.DoubleTapped += (_, _) =>
        {
            SelectModalTab(0);
            _vm.OpenChannelConfig(channel, 0);
            SyncModalDeviceCombos(channel);
        };
        setup.Click += (_, _) => ShowSetupGuide(view);

        view.Root = border;
        if (_selectedStripChannel == channel)
            border.BorderBrush = Brush("AccentPrimaryBrush");
        _strips.Add(view);
        return border;
    }

    private void SelectStrip(ChannelStripModel channel)
    {
        _selectedStripChannel = channel;
        foreach (var strip in _strips)
            strip.Root.BorderBrush = strip.Channel == channel ? Brush("AccentPrimaryBrush") : new SolidColorBrush(Colors.Transparent);
    }

    /// <summary>What you listen on (the Personal mix plays there) and each other listening device's mix.</summary>
    private IEnumerable<OutputMixBusModel> ListeningMixes() =>
        _vm.MixBuses.Take(1).Concat(_vm.MixBuses.Where(m => m.IsDeviceMix));

    /// <summary>The buses: every mix except Personal and the listening devices' mixes.</summary>
    private IEnumerable<OutputMixBusModel> BusMixes() =>
        _vm.MixBuses.Skip(1).Where(m => !m.IsDeviceMix);

    private string HardwareName(OutputMixBusModel mix) =>
        mix.IsDeviceMix ? mix.Name : MainViewModel.ShortDeviceName(_vm.SelectedMonitorDevice?.Name ?? "Headphones");

    private string HardwareLabel(OutputMixBusModel mix) => HardwareName(mix).ToUpperInvariant();

    // ---- Outputs and buses --------------------------------------------------------------------------------------

    private UIElement OutputsSection()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(OutputStrip());
        foreach (var mix in _vm.MixBuses.Where(m => m.IsDeviceMix))
            panel.Children.Add(BusCard(mix, wide: true));
        var lastDevice = _vm.MixBuses.LastOrDefault(m => m.IsDeviceMix);
        return Section("OUTPUTS", (1 + _vm.MixBuses.Count(m => m.IsDeviceMix)).ToString(),
            AddOutputMenu, "Listen on another device too",
            lastDevice == null ? null : anchor => ConfirmRemove(anchor,
                $"Stop listening on {lastDevice.Name}? Its mix and the channels' sends to it go.", () => _vm.RemoveMix(lastDevice)),
            lastDevice == null ? "Your main listening device stays; pick another one in its list" : $"Stop listening on {lastDevice.Name}",
            panel);
    }

    /// <summary>
    /// The speakers' button while you don't listen on them yet: the first click adds them as an output (a list to pick
    /// from if the PC has more than one pair) and plays this channel there.
    /// </summary>
    private Button OfferSpeakersButton(ChannelStripModel channel, List<AudioDeviceInfo> speakers, StripView view)
    {
        var button = Toggle("SPEAKERS", ToggleKind.Speakers);
        ToolTipService.SetToolTip(button, $"Hear {channel.Name} on {(speakers.Count == 1 ? speakers[0].Name : "your speakers")} too");
        void Use(AudioDeviceInfo device)
        {
            _vm.AddDeviceMix(device);   // builds the strips again, with a button of its own for this device
            if (_vm.MixBuses.FirstOrDefault(m => m.IsDeviceMix && m.OutputDeviceId == device.Id) is { } mix)
                _vm.SetSend(channel, mix, true);
        }
        button.Click += (_, _) =>
        {
            if (speakers.Count == 1)
            {
                Use(speakers[0]);
                return;
            }
            var menu = new MenuFlyout();
            foreach (var device in speakers)
            {
                var item = new MenuFlyoutItem { Text = device.Name };
                item.Click += (_, _) => Use(device);
                menu.Items.Add(item);
            }
            menu.ShowAt(button);
        };
        view.Toggles.Add((button, () => false, ToggleKind.Speakers));
        return button;
    }

    /// <summary>Builds the strips again if the HW buttons would be different now, once the change is done.</summary>
    private void CheckHardwareButtons()
    {
        if (_hardwareCheckQueued)
            return;
        _hardwareCheckQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _hardwareCheckQueued = false;
            if (HardwareKey() == _hardwareKey)
                return;
            BuildStripMixer();
            FlowRoutesChanged();
        });
    }

    /// <summary>What the HW buttons were built from: which devices you listen on or could, and which are speakers.</summary>
    private string HardwareKey() => string.Join("|", ListeningMixes().Select(m => $"{HardwareName(m)}:{_vm.PlaysOnSpeakers(m)}")
        .Append(string.Join(",", _vm.MixesOnMainDevice().Select(m => m.Id)))
        .Append(_vm.ListenDevicesKey())
        .Concat(_vm.SpeakersToOffer().Select(d => d.Id)));

    private void MoveDeviceMix(OutputMixBusModel mix, AudioDeviceInfo device)
    {
        _vm.MoveDeviceMix(mix, device);
        CheckHardwareButtons();   // the other cards' lists leave this device out now
    }

    private Color HardwareColor(OutputMixBusModel mix) => _vm.PlaysOnSpeakers(mix) ? MixerBlue : MixerGreen;

    private void AddOutputMenu(FrameworkElement anchor)
    {
        var menu = new MenuFlyout();
        var devices = _vm.UnusedListenDevices();
        foreach (var device in devices)
        {
            var d = device;
            var item = new MenuFlyoutItem { Text = d.Name };
            item.Click += (_, _) => _vm.AddDeviceMix(d);
            menu.Items.Add(item);
        }
        if (devices.Count == 0)
            menu.Items.Add(new MenuFlyoutItem { Text = "Every listening device already has a mix", IsEnabled = false });
        menu.ShowAt(anchor);
    }

    /// <summary>Where you listen: the device, what you hear there (the listening mix) and its master volume.</summary>
    private Border OutputStrip()
    {
        var accent = HardwareColor(_vm.MixBuses[0]);
        var grid = new Grid { RowSpacing = 8 };
        for (int i = 0; i < 5; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        var title = new TextBlock
        {
            FontSize = 13, FontWeight = FontWeights.Bold, CharacterSpacing = 40, HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = new SolidColorBrush(accent),
            Text = MainViewModel.ShortDeviceName(_vm.SelectedMonitorDevice?.Name ?? "Output").ToUpperInvariant()
        };
        var sources = Caps("", "TextMutedBrush");
        sources.HorizontalAlignment = HorizontalAlignment.Center;
        sources.Foreground = new SolidColorBrush(accent);
        var icon = new FontIcon { Glyph = "", FontSize = 15, Foreground = new SolidColorBrush(accent), Margin = new Thickness(0, 2, 0, 0) };
        grid.Children.Add(new StackPanel { Spacing = 2, Height = HeaderHeight, Children = { title, sources, icon } });

        var choices = _vm.MainListenChoices;   // built again when it changes (HardwareKey)
        var combo = _outputDeviceCombo = new FlowDeviceBox
        {
            ItemsSource = choices, DisplayMemberPath = "Name", SelectedItem = choices.FirstOrDefault(d => d.Id == _vm.SelectedMonitorDevice?.Id),
            FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch, Height = SourceHeight, MinHeight = 0, Padding = new Thickness(8, 2, 4, 2)
        };
        ToolTipService.SetToolTip(combo, "Where you listen");
        AutomationName(combo, "Where you listen");
        combo.SelectionChanged += (_, _) =>
        {
            if (!_mixerSyncing && combo == _outputDeviceCombo && combo.SelectedItem is AudioDeviceInfo picked)
            {
                _vm.ListenOn(picked);
                title.Text = MainViewModel.ShortDeviceName(picked.Name).ToUpperInvariant();
                BuildStripMixer();   // the HW buttons carry its name
            }
        };
        Grid.SetRow(combo, 1);
        grid.Children.Add(combo);

        var fader = new FaderMeter { Value = _vm.MonitorMasterVolume, MinHeight = 170, HorizontalAlignment = HorizontalAlignment.Center };
        AutomationName(fader, "Listening volume");
        fader.ValueChanged += gain => _vm.MonitorMasterVolume = (float)gain;
        Grid.SetRow(fader, 2);
        grid.Children.Add(fader);

        var view = new BusView
        {
            Mix = _vm.MixBuses[0], Fader = fader, Sources = sources,
            Level = () =>
            {
                float master = Math.Max(0.001f, _vm.MonitorMasterVolume);
                return Math.Max(_vm.Engine.MonitorPeakLeft, _vm.Engine.MonitorPeakRight) / master;
            },
            Volume = () => _vm.MonitorMasterVolume
        };
        var mute = Toggle("M", ToggleKind.Mute, round: true);
        mute.HorizontalAlignment = HorizontalAlignment.Stretch;
        mute.Click += (_, _) => { _vm.IsMonitorMasterMuted = !_vm.IsMonitorMasterMuted; SyncBus(view); };
        view.Toggles.Add((mute, () => _vm.IsMonitorMasterMuted, ToggleKind.Mute));
        Grid.SetRow(mute, 3);
        grid.Children.Add(mute);

        var dot = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(accent), HorizontalAlignment = HorizontalAlignment.Center };
        ToolTipService.SetToolTip(dot, "You're listening here");
        Grid.SetRow(dot, 4);
        grid.Children.Add(dot);

        _busViews.Add(view);
        return new Border
        {
            Width = 140, Padding = new Thickness(10, 10, 10, 12), CornerRadius = new CornerRadius(12),
            Background = Brush("BgCardBrush"), BorderThickness = new Thickness(1.5), BorderBrush = new SolidColorBrush(accent),
            Child = grid
        };
    }

    private UIElement BusesSection()
    {
        var mixes = BusMixes().ToList();
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        int columns = Math.Min(3, Math.Max(1, mixes.Count));
        int rows = (mixes.Count + columns - 1) / columns;
        for (int c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < mixes.Count; i++)
        {
            var card = BusCard(mixes[i], wide: false);
            Grid.SetColumn(card, i % columns);
            Grid.SetRow(card, i / columns);
            grid.Children.Add(card);
        }
        var lastCustom = mixes.LastOrDefault(_vm.CanRemoveMix);
        return Section("BUSES", mixes.Count.ToString(), _ => _vm.AddNewMixBusCommand.Execute(null), "Add a bus",
            lastCustom == null ? null : anchor => ConfirmRemove(anchor,
                $"Remove the {lastCustom.Name} bus? The channels' sends to it go.", () => _vm.RemoveMix(lastCustom)),
            lastCustom == null ? "The first three buses are built in and stay" : $"Remove {lastCustom.Name}",
            grid);
    }

    /// <summary>A box under a bus's name to rename it: Enter or clicking away keeps the name, Esc leaves it.</summary>
    private void RenameMixFlyout(FrameworkElement anchor, OutputMixBusModel mix)
    {
        var box = new TextBox { Text = mix.Name, Width = 200, MaxLength = 40, PlaceholderText = "Bus name" };
        AutomationName(box, $"Rename {mix.Name}");
        var flyout = new Flyout { Content = box };
        bool cancelled = false;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { flyout.Hide(); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape) { cancelled = true; flyout.Hide(); e.Handled = true; }
        };
        flyout.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        flyout.Closed += (_, _) => { if (!cancelled) _vm.RenameMix(mix, box.Text); };
        flyout.ShowAt(anchor);
    }

    /// <summary>A bus (or another listening device's mix): its name, how many channels feed it, master, mute.</summary>
    private Border BusCard(OutputMixBusModel mix, bool wide)
    {
        int index = _vm.MixBuses.IndexOf(mix);
        // An output has its device list under the name, in line with the main output's
        int row = wide ? 2 : 1;
        var grid = new Grid { RowSpacing = wide ? 8 : 6 };
        for (int i = 0; i < row + 3; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = i == row ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        var name = new TextBlock
        {
            Text = mix.Name.ToUpperInvariant(), FontSize = 12.5, FontWeight = FontWeights.Bold, CharacterSpacing = 30,
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = mix.IsListeningTarget ? Brush("AccentPrimaryBrush") : Brush("TextPrimaryBrush")
        };
        ToolTipService.SetToolTip(name, $"{mix.Name} • double-click to rename, right-click for more");
        name.DoubleTapped += (_, _) => RenameMixFlyout(name, mix);
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "Rename", Icon = new FontIcon { Glyph = "" } };
        rename.Click += (_, _) => RenameMixFlyout(name, mix);
        var settings = new MenuFlyoutItem { Text = "Settings", Icon = new FontIcon { Glyph = "" } };
        settings.Click += (_, _) => _vm.OpenMixConfig(index);
        menu.Items.Add(rename);
        menu.Items.Add(settings);
        name.ContextFlyout = menu;
        var sources = Caps("", "TextMutedBrush");
        sources.HorizontalAlignment = HorizontalAlignment.Center;
        var glyph = new FontIcon { Glyph = mix.GlyphIcon, FontSize = 14, Foreground = Brush("TextSecondaryBrush") };
        grid.Children.Add(new StackPanel { Spacing = 3, Height = wide ? HeaderHeight : double.NaN, Children = { name, sources, glyph } });

        if (wide)
        {
            var choices = _vm.ListenChoicesFor(mix);
            var device = new FlowDeviceBox
            {
                ItemsSource = choices, DisplayMemberPath = "Name", SelectedItem = choices.FirstOrDefault(d => d.Id == mix.OutputDeviceId),
                PlaceholderText = "Unplugged", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = SourceHeight, MinHeight = 0, Padding = new Thickness(8, 2, 4, 2)
            };
            ToolTipService.SetToolTip(device, $"Where {mix.Name} plays");
            AutomationName(device, $"Where {mix.Name} plays");
            device.SelectionChanged += (_, _) =>
            {
                if (device.SelectedItem is not AudioDeviceInfo picked)
                    return;
                MoveDeviceMix(mix, picked);
                if (mix.OutputDeviceId != picked.Id)   // it's in use by now
                    device.SelectedItem = choices.FirstOrDefault(d => d.Id == mix.OutputDeviceId);
            };
            Grid.SetRow(device, 1);
            grid.Children.Add(device);
        }

        // Master volume: Personal and Stream have one in the engine, as do the listening devices' mixes
        bool hasMaster = index is 0 or 1 || mix.IsDeviceMix;
        var fader = new FaderMeter
        {
            MinHeight = wide ? 170 : 120, HorizontalAlignment = HorizontalAlignment.Center,
            Value = index switch { 0 => _vm.MonitorMasterVolume, 1 => _vm.StreamMasterVolume, _ => mix.MasterVolume },
            IsHitTestVisible = hasMaster, Opacity = hasMaster ? 1 : 0.55
        };
        ToolTipService.SetToolTip(fader, hasMaster ? $"{mix.Name} volume" : $"{mix.Name} has no master volume yet: set each channel's send");
        fader.ValueChanged += gain =>
        {
            if (index == 0) _vm.MonitorMasterVolume = (float)gain;
            else if (index == 1) _vm.StreamMasterVolume = (float)gain;
            else mix.MasterVolume = (float)gain;
        };
        Grid.SetRow(fader, row);
        grid.Children.Add(fader);

        var view = new BusView
        {
            Mix = mix, Fader = fader, Sources = sources,
            // A listening device shows what it plays, like the main output: the fader puts its volume back on
            Level = mix.IsDeviceMix
                ? () => _vm.Engine.DeviceMixPeak(mix.Id) / Math.Max(0.001f, mix.MasterVolume)
                : () => _vm.Channels.Count == 0 ? 0f : _vm.Channels.Max(c =>
                {
                    var send = _vm.SendFor(c, mix);
                    return send.IsEnabled ? (float)Math.Max(send.CurrentMeterL, send.CurrentMeterR) : 0f;
                }),
            Volume = () => index switch { 0 => _vm.MonitorMasterVolume, 1 => _vm.StreamMasterVolume, _ => mix.MasterVolume }
        };

        var mute = Toggle("M", ToggleKind.Mute, round: true);
        mute.HorizontalAlignment = HorizontalAlignment.Stretch;
        mute.Click += (_, _) =>
        {
            if (index == 0) _vm.IsMonitorMasterMuted = !_vm.IsMonitorMasterMuted;
            else if (index == 1) _vm.IsStreamMasterMuted = !_vm.IsStreamMasterMuted;
            else mix.IsMuted = !mix.IsMuted;
            SyncBus(view);
        };
        view.Toggles.Add((mute, () => index switch { 0 => _vm.IsMonitorMasterMuted, 1 => _vm.IsStreamMasterMuted, _ => mix.IsMuted }, ToggleKind.Mute));
        Grid.SetRow(mute, row + 1);
        grid.Children.Add(mute);

        // Dot: listen to this mix (on the device you listen on)
        // Like the headphones' dot: filled green while you hear this mix, an outline otherwise
        bool heard = mix.IsDeviceMix || mix.IsListeningTarget;
        var heardColor = mix.IsDeviceMix ? HardwareColor(mix) : MixerGreen;
        var dot = new Border
        {
            Width = 12, Height = 12, CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Center,
            Background = heard ? new SolidColorBrush(heardColor) : new SolidColorBrush(Colors.Transparent),
            BorderBrush = heard ? new SolidColorBrush(heardColor) : new SolidColorBrush(MixerButtonBorder),
            BorderThickness = new Thickness(1.5)
        };
        if (mix.IsDeviceMix)
            ToolTipService.SetToolTip(dot, $"You're listening on {mix.Name}");
        else if (index < 4)
        {
            ToolTipService.SetToolTip(dot, heard ? "You're listening to this mix" : "Listen to this mix on your headphones");
            dot.PointerPressed += (_, _) => { _vm.ListeningMixIndex = heard ? 0 : index; BuildStripMixer(); };
        }
        else
            ToolTipService.SetToolTip(dot, "This bus can't be listened to yet");
        Grid.SetRow(dot, row + 2);
        grid.Children.Add(dot);

        _busViews.Add(view);
        return new Border
        {
            Width = wide ? 140 : 124, Padding = wide ? new Thickness(10, 10, 10, 12) : new Thickness(8, 10, 8, 10), CornerRadius = new CornerRadius(12),
            Background = Brush("BgCardBrush"), BorderThickness = new Thickness(1.5),
            BorderBrush = mix.IsListeningTarget ? Brush("AccentPrimaryBrush") : new SolidColorBrush(Colors.Transparent),
            Child = grid
        };
    }

    // ---- Live state -----------------------------------------------------------------------------------------------

    private void MixerTick(object? sender, object e)
    {
        foreach (var strip in _strips)
        {
            var ch = strip.Channel;
            float gain = Math.Max(0.001f, ch.InputVolume);
            if (ch.IsInputMuted)
                strip.Fader.SetLevel(0f);
            else
                strip.Fader.SetLevel(ch.PeakLeft / gain, ch.PeakRight / gain);
        }
        foreach (var bus in _busViews)
            bus.Fader.SetLevel(bus.Level());

        // The buttons and names only need checking a few times a second
        _mixerTick++;
        long now = _mixerClock.ElapsedMilliseconds;
        if (now - _lastMixerSyncMs >= 250)
        {
            _lastMixerSyncMs = now;
            bool checkSetup = now - _lastSetupCheckMs >= 2000;
            if (checkSetup)
                _lastSetupCheckMs = now;
            SyncMixer(checkSetup);
            if (checkSetup)
                MaybeAskToStartService();
        }
    }

    private void SyncMixer() => SyncMixer(checkSetup: true);

    private void SyncMixer(bool checkSetup)
    {
        _mixerSyncing = true;
        try
        {
            foreach (var strip in _strips)
                SyncStrip(strip, checkSetup);
            foreach (var bus in _busViews)
                SyncBus(bus);

            if (_statusRate != null)
                _statusRate.Text = $"{_vm.ListeningRateKhz} KHZ";
            if (_statusClock != null)
                _statusClock.Text = (_vm.SelectedMonitorDevice is { IsNone: false } d ? MainViewModel.ShortDeviceName(d.Name) : "NO DEVICE").ToUpperInvariant();
            if (_statusOnline != null && _statusDot != null)
            {
                int missing = LeylineCableService.Host.MissingCables.Count;
                var (text, color) = LeylineCableService.IsDriverRunning() ? ("ONLINE", MixerGreen)
                    : missing < LeylineCableService.Cables.Count ? ($"PARTLY ONLINE ({LeylineCableService.Cables.Count - missing}/{LeylineCableService.Cables.Count})", MixerAmber)
                    : ("OFFLINE", MixerRed);
                _statusOnline.Text = text;
                _statusDot.Background = new SolidColorBrush(color);
                ToolTipService.SetToolTip(_statusOnline, _vm.DriverStatusText);
            }
            if (_outputDeviceCombo is { IsDropDownOpen: false, ItemsSource: List<AudioDeviceInfo> choices } &&
                choices.FirstOrDefault(d => d.Id == _vm.SelectedMonitorDevice?.Id) is { } current && _outputDeviceCombo.SelectedItem != current)
                _outputDeviceCombo.SelectedItem = current;
            if (checkSetup)
                CheckHardwareButtons();
        }
        finally
        {
            _mixerSyncing = false;
        }
    }

    private void SyncStrip(StripView strip) => SyncStrip(strip, checkSetup: false);

    private void SyncStrip(StripView strip, bool checkSetup)
    {
        var ch = strip.Channel;
        if (!strip.Fader.IsDragging && Math.Abs(strip.Fader.Value - ch.InputVolume) > 0.0005)
            strip.Fader.Value = ch.InputVolume;
        foreach (var (button, isOn, kind) in strip.Toggles)
            PaintToggle(button, isOn(), kind);

        string key = string.Join("|", ch.AssignedApps.Select(a => a.ProcessName));
        if (key != strip.IconsKey)
        {
            strip.IconsKey = key;
            strip.Icons.Children.Clear();
            var apps = ch.AssignedApps.ToList();
            foreach (var app in apps.Take(3))
                strip.Icons.Children.Add(AppIcon(AppPath(app), 15));
            if (apps.Count > 3)
                strip.Icons.Children.Add(new TextBlock { Text = $"+{apps.Count - 3}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextMutedBrush") });
        }

        if (strip.Device != null && !strip.Device.IsDropDownOpen)
        {
            var current = _vm.CaptureDevicesWithNone.FirstOrDefault(d => d.Id == ch.DeviceId) ?? _vm.CaptureDevicesWithNone.FirstOrDefault();
            if (strip.Device.SelectedItem != current)
                strip.Device.SelectedItem = current;
        }

        if (checkSetup)
            ShowSetupChip(strip, _vm.ChannelSetupNeeded(ch) != null);
    }

    private void SyncBus(BusView bus)
    {
        double volume = bus.Volume();
        if (!bus.Fader.IsDragging && Math.Abs(bus.Fader.Value - volume) > 0.0005)
            bus.Fader.Value = volume;
        foreach (var (button, isOn, kind) in bus.Toggles)
            PaintToggle(button, isOn(), kind);
        if (bus.Sources != null)
        {
            int count = _vm.Channels.Count(c => _vm.SendFor(c, bus.Mix).IsEnabled);
            bus.Sources.Text = $"{count} SRC";
        }
    }

    private string? AppPath(AssignedAppModel app)
    {
        if (!string.IsNullOrEmpty(app.ExecutablePath))
            return app.ExecutablePath;
        string key = app.ProcessName.ToLowerInvariant();
        if (_vm.Config.KnownApps.TryGetValue(key, out var known) && !string.IsNullOrEmpty(known.ExePath))
            return known.ExePath;
        return InstalledApps.Find(app.ProcessName)?.ExePath;
    }

    // ---- Lasso apps onto a channel --------------------------------------------------------------------------------

    private void OpenLasso(ChannelStripModel channel)
    {
        _lassoChannel = channel;
        if (_lassoOverlay == null)
        {
            _lassoList = new StackPanel { Spacing = 8 };
            var close = IconButton("", "Close");
            close.Click += (_, _) => CloseLasso();

            var title = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush") };
            var header = new Grid { Padding = new Thickness(22, 18, 16, 14) };
            header.Children.Add(new StackPanel { Spacing = 4, Children = { Caps("SEND APPS TO", "TextMutedBrush"), title } });
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.VerticalAlignment = VerticalAlignment.Top;
            header.Children.Add(close);

            var footer = new Border
            {
                Padding = new Thickness(22, 12, 22, 14), BorderBrush = Brush("BorderSubtleBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
                Child = new TextBlock
                {
                    Text = "Leyline remembers these apps and sends them to this channel each time they open.",
                    FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextMutedBrush")
                }
            };
            var body = new ScrollViewer { Content = _lassoList, Padding = new Thickness(18, 4, 18, 12), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var card = new Grid();
            card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            card.Children.Add(header);
            Grid.SetRow(body, 1);
            card.Children.Add(body);
            Grid.SetRow(footer, 2);
            card.Children.Add(footer);

            var panel = new Border
            {
                Width = 560, Margin = new Thickness(0, 30, 0, 30), CornerRadius = new CornerRadius(14),
                Background = Brush("BgCardBrush"), BorderBrush = Brush("BorderSubtleBrush"), BorderThickness = new Thickness(1),
                Child = card, Tag = title
            };
            _lassoOverlay = new Grid { Background = Brush("ModalOverlayBrush") ?? new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), Children = { panel } };
            // A press on the backdrop itself (not the card in front of it) closes the lasso
            _lassoOverlay.PointerPressed += (s, e) => { if (ReferenceEquals(e.OriginalSource, _lassoOverlay)) CloseLasso(); };
            Grid.SetRowSpan(_lassoOverlay, 2);
        }
        // It covers the page it was opened from: Audio Flow or the mixer
        var page = AudioFlowView.Visibility == Visibility.Visible ? AudioFlowView : (Grid)StripMixerHost.Children[0];
        if (!ReferenceEquals(_lassoOverlay.Parent, page))
        {
            (_lassoOverlay.Parent as Panel)?.Children.Remove(_lassoOverlay);
            page.Children.Add(_lassoOverlay);
        }

        var titleBlock = (TextBlock)((Border)_lassoOverlay.Children[0]).Tag;
        titleBlock.Inlines.Clear();
        titleBlock.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = channel.Name + "  " });
        var cable = LeylineCableService.Find(channel.CableId);
        if (cable != null)
            titleBlock.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $"{cable.DisplayName} (Leyline)", FontSize = 14, FontWeight = FontWeights.Normal, Foreground = Brush("TextMutedBrush") });

        RenderLassoList();
        _lassoOverlay.Visibility = Visibility.Visible;
    }

    private void CloseLasso()
    {
        if (_lassoOverlay != null)
            _lassoOverlay.Visibility = Visibility.Collapsed;
        _lassoChannel = null;
    }

    private void RenderLassoList()
    {
        if (_lassoList == null || _lassoChannel == null)
            return;
        var channel = _lassoChannel;
        _lassoList.Children.Clear();

        _vm.RefreshActiveAppSessions();
        // Windows' sound sessions often carry only a process name ("FL64") and no program: name each one, and find
        // its program for the icon, the way the setup does
        var open = _vm.ActiveAppSessions
            .Where(s => s.ProcessId != 0 && !string.IsNullOrWhiteSpace(s.ProcessName))
            .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Session: g.First(), Info: _vm.AppInfo(g.First().ProcessName, g.First().ProcessId)))
            .OrderBy(o => o.Info.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var openNames = new HashSet<string>(open.Select(o => o.Session.ProcessName), StringComparer.OrdinalIgnoreCase);

        _lassoList.Children.Add(Text("Open right now", 13.5, "TextMutedBrush", margin: new Thickness(4, 6, 0, 2)));
        if (open.Count == 0)
            _lassoList.Children.Add(Text("No apps are playing sound right now.", 12.5, "TextMutedBrush", margin: new Thickness(4, 0, 0, 6)));
        foreach (var (session, info) in open)
        {
            var on = _vm.ChannelForApp(session.ProcessName);
            string where = on != null ? $"On {on.Name}"
                : !string.IsNullOrWhiteSpace(session.CurrentEndpointName) ? $"On {session.CurrentEndpointName}" : "System default";
            string exe = !string.IsNullOrEmpty(info.ExePath) ? info.ExePath : session.ExecutablePath;
            _lassoList.Children.Add(LassoRow(channel, info.DisplayName, session.ProcessName, exe, where, session.ProcessId, dim: false));
        }

        var notOpen = channel.AssignedApps
            .Where(a => !openNames.Contains(a.ProcessName))
            .Select(a => _vm.AppInfo(a.ProcessName, 0))
            .Concat(_vm.KnownInstalledApps())
            .Where(a => !openNames.Contains(a.ProcessName))
            .GroupBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(a => _vm.ChannelForApp(a.ProcessName) == channel ? 0 : 1)
            .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (notOpen.Count > 0)
        {
            _lassoList.Children.Add(Text("Not open", 13.5, "TextMutedBrush", margin: new Thickness(4, 12, 0, 2)));
            foreach (var app in notOpen)
            {
                var on = _vm.ChannelForApp(app.ProcessName);
                _lassoList.Children.Add(LassoRow(channel, app.DisplayName, app.ProcessName, app.ExePath,
                    on != null ? $"On {on.Name} • not playing right now" : "Not playing right now", 0, dim: true));
            }
        }
    }

    private Border LassoRow(ChannelStripModel channel, string name, string processName, string? exePath, string where, uint pid, bool dim)
    {
        bool here = _vm.ChannelForApp(processName) == channel;
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(AppIcon(exePath, 34));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        text.Children.Add(new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextPrimaryBrush") });
        text.Children.Add(new TextBlock { Text = where, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextMutedBrush") });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var lasso = new Button
        {
            Width = 34, Height = 34, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
            Content = new FontIcon { Glyph = here ? "" : "\uE72A", FontSize = 14 },
            Background = here ? Brush("AccentPrimaryBrush") : Brush("BgPillBrush"),
            Foreground = Brush(here ? "AccentTextOnPrimary" : "TextSecondaryBrush"),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(MixerButtonBorder)
        };
        ToolTipService.SetToolTip(lasso, here ? $"Take {name} off {channel.Name}" : $"Send {name} to {channel.Name}");
        AutomationName(lasso, here ? $"Remove {name}" : $"Add {name}");
        lasso.Click += (_, _) =>
        {
            if (here)
                _vm.RemoveAppFromChannel(channel, processName);
            else
                _vm.LassoApp(channel, name, processName, pid);
            RenderLassoList();
            SyncMixer(checkSetup: false);
        };
        Grid.SetColumn(lasso, 2);
        grid.Children.Add(lasso);

        return new Border
        {
            Padding = new Thickness(14, 10, 12, 10), CornerRadius = new CornerRadius(10),
            Background = Brush("BgPillBrush"), Opacity = dim && !here ? 0.7 : 1,
            BorderThickness = new Thickness(1.5),
            BorderBrush = here ? Brush("AccentPrimaryBrush") : new SolidColorBrush(MixerButtonBorder),
            Child = grid
        };
    }

    /// <summary>
    /// Shows or hides a strip's "SET UP" chip. The chip sits over the source line and its amber fill is see-through,
    /// so whatever is underneath is hidden while it shows (otherwise the two texts overlap).
    /// </summary>
    private static void ShowSetupChip(StripView strip, bool show)
    {
        strip.SetupChip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (strip.SourceLabel != null)
            strip.SourceLabel.Opacity = show ? 0 : 1;
    }

    // ---- Setup guide beside a strip -------------------------------------------------------------------------------

    private void ShowSetupGuide(StripView strip)
    {
        var ch = strip.Channel;
        string? need = _vm.ChannelSetupNeeded(ch);
        if (need == null)
        {
            ShowSetupChip(strip, false);
            return;
        }

        var panel = new StackPanel { Spacing = 10, Width = 340, Padding = new Thickness(6) };
        var status = Text("", 12.5, "TextMutedBrush");
        DispatcherTimer? demoTimer = null;
        if (need == "input")
        {
            panel.Children.Add(Text($"Pick what {ch.Name} listens to", 18, "TextPrimaryBrush", semiBold: true));
            panel.Children.Add(Text("Choose the microphone or instrument this channel carries. You hear it and route it like every other channel.", 13, "TextSecondaryBrush"));
            var pick = new ComboBox { ItemsSource = _vm.SetupInputChoices(), DisplayMemberPath = "Name", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose an input" };
            pick.SelectionChanged += (_, _) =>
            {
                if (pick.SelectedItem is AudioDeviceInfo d)
                {
                    _vm.ChangeChannelDevice(ch, d.Id);
                    _setupGuide?.Hide();
                    SyncMixer();
                }
            };
            panel.Children.Add(pick);
        }
        else
        {
            bool calls = need == "communications";
            string device = calls ? "Voice Chat" : "System";
            panel.Children.Add(Text(calls ? "Send your calls through Leyline" : "Send your computer's sound through Leyline", 18, "TextPrimaryBrush", semiBold: true));
            panel.Children.Add(Text(calls
                    ? $"{ch.Name} carries voice chat. Windows sends calls to its default communications device: make it {device} ({LeylineDriverService.DeviceName})."
                    : $"{ch.Name} carries everything your computer plays that has no channel of its own. Make {device} ({LeylineDriverService.DeviceName}) Windows' default playback device.",
                13, "TextSecondaryBrush"));
            var demo = SoundDialogDemo(device, calls, out demoTimer);
            panel.Children.Add(demo);
            var make = new Button { Content = calls ? "Make it the communications device" : "Make it the default", Style = Style("MatPrimaryBtn"), Padding = new Thickness(16, 8, 16, 8) };
            make.Click += (_, _) =>
            {
                status.Text = _vm.MakeChannelWindowsDefault(ch) ? "Done." : "Windows didn't take it. Use the Sound settings below.";
                SyncMixer();
            };
            panel.Children.Add(make);
            var steps = Text($"Or in Windows: open Sound, then on the Playback tab right-click {device} ({LeylineDriverService.DeviceName}) and choose {(calls ? "Set as Default Communication Device" : "Set as Default Device")}.", 12.5, "TextMutedBrush");
            panel.Children.Add(steps);
            var open = new HyperlinkButton { Content = "Open Windows sound settings", Padding = new Thickness(0) };
            open.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("control.exe", "mmsys.cpl") { UseShellExecute = true }); } catch { }
            };
            panel.Children.Add(open);
            status.Text = "Waiting for Windows. This updates on its own once you switch.";
        }
        panel.Children.Add(status);

        _setupGuide = new Flyout { Content = panel, Placement = FlyoutPlacementMode.RightEdgeAlignedTop };
        if (demoTimer != null)
        {
            _setupGuide.Opened += (_, _) => demoTimer.Start();
            _setupGuide.Closed += (_, _) => demoTimer.Stop();
        }
        var watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        watch.Tick += (_, _) =>
        {
            if (_vm.ChannelSetupNeeded(ch) == null)
            {
                status.Text = "All set. You can close this.";
                ShowSetupChip(strip, false);
                watch.Stop();
            }
        };
        _setupGuide.Closed += (_, _) => watch.Stop();
        watch.Start();
        _setupGuide.ShowAt(strip.Root);
    }

    /// <summary>
    /// A small looping animation of Windows' Sound window: the pointer goes to Leyline's device, right-clicks it,
    /// picks "Set as Default (Communication) Device", and the device shows as the default. Runs while shown.
    /// </summary>
    private FrameworkElement SoundDialogDemo(string device, bool calls, out DispatcherTimer timer)
    {
        const double W = 328, RowH = 40, ListTop = 30;
        string[] names = ["Music", "System", "Voice Chat"];
        int target = Array.IndexOf(names, device);
        string menuPick = calls ? "Set as Default Communication Device" : "Set as Default Device";
        string doneText = calls ? "Default Communication Device" : "Default Device";

        var canvas = new Canvas { Width = W, Height = ListTop + RowH * names.Length + 10 };
        var dialogBrush = new SolidColorBrush(Color.FromArgb(255, 0xF3, 0xF3, 0xF3));
        var ink = new SolidColorBrush(Color.FromArgb(255, 0x1F, 0x1F, 0x1F));
        var grey = new SolidColorBrush(Color.FromArgb(255, 0x6B, 0x6B, 0x6B));
        var select = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xE8, 0xFF));

        // The window: a tab strip and the device list
        canvas.Children.Add(new Border { Width = W, Height = canvas.Height, Background = dialogBrush, CornerRadius = new CornerRadius(6) });
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (tab, on) in new[] { ("Playback", true), ("Recording", false), ("Sounds", false), ("Communications", false) })
            tabs.Children.Add(new Border
            {
                Padding = new Thickness(7, 3, 7, 3), Background = on ? new SolidColorBrush(Colors.White) : null,
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xC8, 0xC8, 0xC8)), BorderThickness = new Thickness(1, 1, 1, on ? 0 : 1),
                Child = new TextBlock { Text = tab, FontSize = 10.5, Foreground = ink }
            });
        Canvas.SetLeft(tabs, 8);
        Canvas.SetTop(tabs, 6);
        canvas.Children.Add(tabs);
        var list = new Border
        {
            Width = W - 16, Height = RowH * names.Length + 4, Background = new SolidColorBrush(Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xC8, 0xC8, 0xC8)), BorderThickness = new Thickness(1)
        };
        Canvas.SetLeft(list, 8);
        Canvas.SetTop(list, ListTop - 2);
        canvas.Children.Add(list);

        Border? targetRow = null;
        TextBlock? targetState = null;
        Border? check = null;
        for (int i = 0; i < names.Length; i++)
        {
            var row = new Border { Width = W - 20, Height = RowH - 2 };
            var g = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 2, 6, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var icon = new Grid { Width = 30, Height = 30 };
            icon.Children.Add(new Border { CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x3A)) });
            icon.Children.Add(new FontIcon { Glyph = "\uE7F5", FontSize = 15, Foreground = new SolidColorBrush(Colors.White) });
            var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(new TextBlock { Text = names[i], FontSize = 11.5, Foreground = ink });
            lines.Children.Add(new TextBlock { Text = LeylineDriverService.DeviceName, FontSize = 10, Foreground = grey });
            var state = new TextBlock { Text = "Ready", FontSize = 10, Foreground = grey };
            lines.Children.Add(state);
            Grid.SetColumn(lines, 1);
            g.Children.Add(icon);
            g.Children.Add(lines);
            row.Child = g;
            Canvas.SetLeft(row, 10);
            Canvas.SetTop(row, ListTop + i * RowH);
            canvas.Children.Add(row);
            if (i == target)
            {
                targetRow = row;
                targetState = state;
                check = new Border
                {
                    Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Color.FromArgb(255, 0x2E, 0xA0, 0x43)),
                    Child = new FontIcon { Glyph = "\uE73E", FontSize = 8, Foreground = new SolidColorBrush(Colors.White) },
                    Visibility = Visibility.Collapsed
                };
                Canvas.SetLeft(check, 10 + 6 + 20);
                Canvas.SetTop(check, ListTop + i * RowH + 22);
            }
        }
        if (check != null)
            canvas.Children.Add(check);

        // The right-click menu
        var menu = new StackPanel { Padding = new Thickness(2) };
        Border? pickItem = null;
        foreach (var item in new[] { "Test", "Disable", "Set as Default Device", "Set as Default Communication Device", "Properties" })
        {
            var b = new Border { Padding = new Thickness(10, 3, 14, 3), Child = new TextBlock { Text = item, FontSize = 10.5, Foreground = ink } };
            if (item == menuPick)
                pickItem = b;
            menu.Children.Add(b);
        }
        var menuBox = new Border
        {
            Child = menu, Background = new SolidColorBrush(Colors.White), Visibility = Visibility.Collapsed,
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0xA0, 0xA0, 0xA0)), BorderThickness = new Thickness(1)
        };
        double rowY = ListTop + target * RowH;
        double clickX = 120, clickY = rowY + 16;
        Canvas.SetLeft(menuBox, clickX + 4);
        Canvas.SetTop(menuBox, Math.Min(clickY + 2, canvas.Height - 104));
        canvas.Children.Add(menuBox);

        // The pointer
        var pointer = new Microsoft.UI.Xaml.Shapes.Polygon
        {
            Points = { new(0, 0), new(0, 15), new(4, 11), new(7, 17), new(9, 16), new(6, 10), new(11, 10) },
            Fill = new SolidColorBrush(Colors.White), Stroke = new SolidColorBrush(Colors.Black), StrokeThickness = 1
        };
        canvas.Children.Add(pointer);

        // Pick item position (relative to the canvas) once the menu is laid out: about 2 rows of 20 px down
        int pickIndex = menuPick.Contains("Communication") ? 3 : 2;
        double pickX = clickX + 40, pickY = Canvas.GetTop(menuBox) + 4 + pickIndex * 20 + 9;
        (double X, double Y) start = (W - 40, canvas.Height - 14);

        const double Loop = 6.0;
        var clock = Stopwatch.StartNew();
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            double t = clock.Elapsed.TotalSeconds % Loop;
            static double Ease(double x) => x < 0 ? 0 : x > 1 ? 1 : x * x * (3 - 2 * x);
            (double X, double Y) at;
            if (t < 1.2) at = Lerp(start, (clickX, clickY), Ease(t / 1.2));
            else if (t < 1.9) at = (clickX, clickY);
            else if (t < 2.7) at = Lerp((clickX, clickY), (pickX, pickY), Ease((t - 1.9) / 0.8));
            else if (t < 3.2) at = (pickX, pickY);
            else at = Lerp((pickX, pickY), start, Ease((t - 4.4) / 1.0));
            Canvas.SetLeft(pointer, at.X);
            Canvas.SetTop(pointer, at.Y);

            bool selected = t >= 1.2 && t < 5.6;
            if (targetRow != null)
                targetRow.Background = selected ? select : null;
            menuBox.Visibility = t >= 1.4 && t < 3.3 ? Visibility.Visible : Visibility.Collapsed;
            if (pickItem != null)
                pickItem.Background = t >= 2.5 && t < 3.3 ? select : null;
            bool done = t >= 3.3 && t < 5.8;
            if (check != null)
                check.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
            if (targetState != null)
                targetState.Text = done ? doneText : "Ready";
        };
        return new Border { CornerRadius = new CornerRadius(6), Child = canvas, HorizontalAlignment = HorizontalAlignment.Left };

        static (double, double) Lerp((double X, double Y) a, (double X, double Y) b, double k) => (a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k);
    }

    // ---- Status popup ----------------------------------------------------------------------------------------------

    /// <summary>
    /// What Leyline is doing and what is still loading: its sound card's stage, each device (ready, waiting,
    /// missing), the apps it moved to channels, where you listen, and the latest events. Updates every second.
    /// </summary>
    private void ShowStatusPopup(FrameworkElement anchor)
    {
        var panel = new StackPanel { Spacing = 12, Width = 380, Padding = new Thickness(4) };
        var flyout = new Flyout { Content = new ScrollViewer { Content = panel, MaxHeight = 560 }, Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        // Now: built once and only updated, because taking the spinner out of the window restarts its animation
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition());
        var spinner = new ProgressRing { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Top };
        var mark = new FontIcon { FontSize = 16, VerticalAlignment = VerticalAlignment.Top };
        head.Children.Add(spinner);
        head.Children.Add(mark);
        var stage = Text("", 14, "TextPrimaryBrush", semiBold: true);
        var since = Text("", 11.5, "TextMutedBrush");
        var runBy = Text("", 11.5, "TextMutedBrush");
        var now = new StackPanel { Spacing = 2 };
        now.Children.Add(stage);
        now.Children.Add(since);
        now.Children.Add(runBy);
        Grid.SetColumn(now, 1);
        head.Children.Add(now);
        panel.Children.Add(head);

        // Everything below it is filled in again each second
        var body = new StackPanel { Spacing = panel.Spacing };
        panel.Children.Add(body);

        void Fill()
        {
            body.Children.Clear();
            var host = LeylineCableService.Host;

            bool busy = host.IsBusy;
            spinner.IsActive = busy;
            spinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            mark.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            mark.Glyph = host.IsReady ? "\uE73E" : "\uE7BA";
            mark.Foreground = new SolidColorBrush(host.IsReady ? MixerGreen : MixerAmber);
            stage.Text = host.Stage;
            since.Text = $"Since {host.StageSince:HH:mm:ss} ({Ago(host.StageSince)})";
            runBy.Text = host is Leyline.Service.ServiceCableHost
                ? "Run by the Leyline Audio service: the devices stay while Leyline is closed"
                : "Run by Leyline: the devices go away when it closes (the Leyline Audio service isn't installed)";

            // Devices
            body.Children.Add(SmallLabel("LEYLINE DEVICES"));
            for (int i = 0; i < LeylineCableService.Cables.Count; i++)
            {
                var cable = LeylineCableService.Cables[i];
                var cableState = host.GetState(i);
                var (state, color) = cableState switch
                {
                    CableState.Ready => ("Ready", MixerGreen),
                    CableState.Waiting => ("Waiting for Windows", MixerAmber),
                    CableState.Off => ("Off", MixerMuted),
                    _ => ("Missing", MixerRed),
                };
                // Turns the device on or off in Windows (the sound card stays plugged in)
                int index = i;
                bool on = cableState != CableState.Off;
                var toggle = new HyperlinkButton { Content = on ? "Turn off" : "Turn on", Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
                toggle.Click += (_, _) =>
                {
                    Task.Run(() => host.SetEnabled(index, !on));
                    Fill();
                };
                body.Children.Add(StatusRow(cable.DisplayName, cable.IsMixOutput ? "Recording device: apps can record it" : "Playback device: apps play into it", state, color, toggle));
            }

            // Apps
            var routes = _vm.AppRouteStatus();
            if (routes.Count > 0)
            {
                body.Children.Add(SmallLabel("APPS ON CHANNELS"));
                foreach (var (app, device, state) in routes)
                    body.Children.Add(StatusRow(app, MainViewModel.ShortDeviceName(device), state,
                        state == "On it" ? MixerGreen : state == "Moving" ? MixerAmber : MixerRed));
            }

            // Listening
            body.Children.Add(SmallLabel("LISTENING"));
            var listen = _vm.SelectedMonitorDevice;
            body.Children.Add(StatusRow(listen is { IsNone: false } d ? MainViewModel.ShortDeviceName(d.Name) : "No device",
                $"{_vm.ListeningRateKhz} kHz", listen is { IsNone: false } ? "Playing" : "Pick one", listen is { IsNone: false } ? MixerGreen : MixerAmber));

            // Latest events
            var recent = host.Recent.TakeLast(6).Reverse().ToList();
            if (recent.Count > 0)
            {
                body.Children.Add(SmallLabel("LATEST"));
                foreach (var (at, text) in recent)
                    body.Children.Add(Text($"{at:HH:mm:ss}  {text}", 11.5, "TextSecondaryBrush"));
            }

            // Actions
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (_serviceActionMessage != null)
                body.Children.Add(Text(_serviceActionMessage, 11.5, "TextSecondaryBrush"));
            if (host is Leyline.Service.ServiceCableHost { IsOutOfReach: true }
                && Leyline.Service.LeylineAudioService.QueryState() is var serviceState
                && serviceState != Leyline.Service.ServiceRunState.NotInstalled)
            {
                // Talking to the service can't help when it isn't there: start (or restart) it in Windows
                bool restart = serviceState is Leyline.Service.ServiceRunState.Running or Leyline.Service.ServiceRunState.Stopping;
                var start = new Button
                {
                    Content = _serviceActionRunning ? "Waiting for Windows…" : restart ? "Restart the service" : "Start the service",
                    Style = Style("MatPrimaryBtn"),
                    Padding = new Thickness(12, 6, 12, 6),
                    IsEnabled = !_serviceActionRunning,
                };
                ToolTipService.SetToolTip(start, restart
                    ? "Replugs Leyline's devices and resets Windows Audio (all sound pauses for a few seconds). Windows asks for administrator permission."
                    : "Windows asks for administrator permission");
                start.Click += (_, _) => StartLeylineService(restart, Fill);
                actions.Children.Add(start);
            }
            else if (!host.IsReady && !host.IsBusy)
            {
                var reconnect = new Button { Content = "Reconnect devices", Style = Style("MatPrimaryBtn"), Padding = new Thickness(12, 6, 12, 6) };
                reconnect.Click += (_, _) => { _vm.ReconnectDevices(); Fill(); };
                actions.Children.Add(reconnect);
            }
            var log = new HyperlinkButton { Content = "Open the log", Padding = new Thickness(0) };
            log.Click += (_, _) =>
            {
                try
                {
                    string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Leyline", "driver.log");
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch { }
            };
            log.VerticalAlignment = VerticalAlignment.Center;
            actions.Children.Add(log);
            if (host is Leyline.Service.ServiceCableHost { IsOutOfReach: false } && !_serviceActionRunning)
            {
                // Connected: a restart is still at hand for when Windows' side of the devices gets stuck
                var restartLink = new HyperlinkButton { Content = "Restart the service", Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(restartLink, "For when apps play into Leyline's devices but nothing is heard. Replugs Leyline's devices and resets Windows Audio (all sound pauses for a few seconds). Windows asks for administrator permission.");
                restartLink.Click += (_, _) => StartLeylineService(restart: true, Fill);
                actions.Children.Add(restartLink);
            }
            if (host is Leyline.Service.ServiceCableHost)
            {
                var serviceLog = new HyperlinkButton { Content = "Open the service log", Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                serviceLog.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(Leyline.Service.LeylineAudioService.LogPath) { UseShellExecute = true }); }
                    catch { }
                };
                actions.Children.Add(serviceLog);
            }
            body.Children.Add(actions);
        }
        timer.Tick += (_, _) => Fill();
        flyout.Opened += (_, _) => timer.Start();
        flyout.Closed += (_, _) => timer.Stop();
        Fill();
        flyout.ShowAt(anchor);
    }

    // ---- Starting the Leyline Audio service -----------------------------------------------------------------------

    private bool _serviceActionRunning;
    private string? _serviceActionMessage;
    private bool _serviceAsked;
    private bool _serviceAskOpen;

    /// <summary>Starts or restarts the service (Windows asks for administrator permission), off the UI thread.</summary>
    private void StartLeylineService(bool restart, Action? refresh = null)
    {
        if (_serviceActionRunning)
            return;
        _serviceActionRunning = true;
        _serviceActionMessage = null;
        refresh?.Invoke();
        Task.Run(() =>
        {
            bool ok = Leyline.Service.LeylineAudioService.StartElevated(restart, out string message);
            LeylineDriverService.Log($"{(restart ? "restart" : "start")} the Leyline Audio service: {(ok ? "ok" : "failed")} - {message}");
            DispatcherQueue.TryEnqueue(() =>
            {
                _serviceActionRunning = false;
                _serviceActionMessage = $"{DateTime.Now:HH:mm:ss}  {message}";
                refresh?.Invoke();
            });
        });
    }

    /// <summary>
    /// Once per outage, while the window is open: the service has been out of reach for 15 s, so ask whether to
    /// start (or restart) it. Saying no is remembered until the service comes back.
    /// </summary>
    private void MaybeAskToStartService()
    {
        if (LeylineCableService.Host is not Leyline.Service.ServiceCableHost host)
            return;
        if (!host.IsOutOfReach)
        {
            _serviceAsked = false;
            return;
        }
        if (_serviceAsked || _serviceAskOpen || _serviceActionRunning || RootGrid.XamlRoot == null || _appWindow?.IsVisible != true)
            return;
        var state = Leyline.Service.LeylineAudioService.QueryState();
        if (state is Leyline.Service.ServiceRunState.NotInstalled or Leyline.Service.ServiceRunState.Starting)
            return;
        _serviceAsked = true;
        _ = AskToStartServiceAsync(restart: state is Leyline.Service.ServiceRunState.Running or Leyline.Service.ServiceRunState.Stopping);
    }

    private async Task AskToStartServiceAsync(bool restart)
    {
        _serviceAskOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.ActualTheme,
                Title = restart ? "The Leyline Audio service isn't answering" : "The Leyline Audio service isn't running",
                Content = new TextBlock
                {
                    Text = "Leyline's devices (System, Game, Browser and the rest) run through this service, so apps " +
                           "playing into them can't be heard right now.\n\n" +
                           (restart ? "Restart it? All sound pauses for a few seconds while Windows Audio resets. " : "Start it? ") + "Windows will ask for administrator permission.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = restart ? "Restart the service" : "Start the service",
                CloseButtonText = "Not now",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                StartLeylineService(restart);
        }
        catch (Exception ex)
        {
            // Another dialog was open: ask again on the next check
            _serviceAsked = false;
            LeylineDriverService.Log($"service prompt not shown: {ex.Message}");
        }
        finally
        {
            _serviceAskOpen = false;
        }
    }

    private static string Ago(DateTime at)
    {
        var span = DateTime.Now - at;
        return span.TotalSeconds < 60 ? $"{(int)span.TotalSeconds} s ago"
             : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} min ago"
             : $"{(int)span.TotalHours} h ago";
    }

    private Grid StatusRow(string name, string detail, string state, Color color, FrameworkElement? action = null)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (action != null)
        {
            Grid.SetColumn(action, 3);
            row.Children.Add(action);
        }
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(dot);
        var lines = new StackPanel();
        lines.Children.Add(Text(name, 13, "TextPrimaryBrush"));
        lines.Children.Add(Text(detail, 11, "TextMutedBrush"));
        Grid.SetColumn(lines, 1);
        row.Children.Add(lines);
        var label = Text(state, 12, "TextSecondaryBrush");
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextAlignment = TextAlignment.Right;
        label.MaxWidth = 170;
        Grid.SetColumn(label, 2);
        row.Children.Add(label);
        return row;
    }

    // ---- Building blocks -------------------------------------------------------------------------------------------

    private static TextBlock Caps(string text, string brush, bool bold = false) => new()
    {
        Text = text, FontSize = 11, CharacterSpacing = 140, VerticalAlignment = VerticalAlignment.Center,
        FontWeight = bold ? FontWeights.Bold : FontWeights.SemiBold, Foreground = Brush(brush)
    };

    private static TextBlock SmallLabel(string text) => new()
    {
        Text = text, FontSize = 9.5, CharacterSpacing = 120, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextMutedBrush")
    };

    private Button IconButton(string glyph, string tip)
    {
        var button = new Button
        {
            Width = 30, Height = 28, Padding = new Thickness(0), Style = Style("MatBtn"),
            BorderBrush = new SolidColorBrush(MixerButtonBorder), BorderThickness = new Thickness(1),
            Content = new FontIcon { Glyph = glyph, FontSize = 12.5 }
        };
        ToolTipService.SetToolTip(button, tip);
        AutomationName(button, tip);
        return button;
    }

    private static Button Toggle(string label, ToggleKind kind, bool round = false) => new()
    {
        Content = new TextBlock { Text = label, FontSize = 10.5, FontWeight = FontWeights.SemiBold, CharacterSpacing = 140, TextTrimming = TextTrimming.CharacterEllipsis },
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        Height = round ? 30 : 26,
        Padding = new Thickness(6, 0, 6, 0),
        CornerRadius = new CornerRadius(round ? 15 : 6),
        BorderThickness = new Thickness(1),
        Tag = kind
    };

    private static void PaintToggle(Button button, bool on, ToggleKind kind)
    {
        Color? fill = !on ? null : kind switch
        {
            ToggleKind.Hardware => MixerGreen,
            ToggleKind.Speakers => MixerBlue,
            ToggleKind.Mute => MixerRed,
            ToggleKind.Solo => MixerAmber,
            _ => null
        };
        if (kind == ToggleKind.Bus && on)
        {
            button.Background = Brush("AccentPrimaryBrush");
            button.BorderBrush = Brush("AccentPrimaryBrush");
            SetToggleText(button, Brush("AccentTextOnPrimary"));
        }
        else if (fill is { } color)
        {
            button.Background = Solid(color);
            button.BorderBrush = Solid(color);
            SetToggleText(button, Solid(MixerDarkText));
        }
        else
        {
            button.Background = Brush("BgPillBrush");
            button.BorderBrush = Solid(MixerButtonBorder);
            SetToggleText(button, kind == ToggleKind.Effects && on ? Solid(MixerGreen) : Brush("TextSecondaryBrush"));
        }
    }

    // The toggles are repainted a few times a second: a new brush each time made the button's background animate
    // (its template eases brush changes), so the green HW buttons flashed. One brush per colour, reused, is a no-op.
    private static readonly Dictionary<Color, SolidColorBrush> SolidBrushes = new();

    private static SolidColorBrush Solid(Color color)
    {
        if (!SolidBrushes.TryGetValue(color, out var brush))
            SolidBrushes[color] = brush = new SolidColorBrush(color);
        return brush;
    }

    private static void SetToggleText(Button button, Brush? brush)
    {
        if (button.Content is TextBlock text)
            text.Foreground = brush;
    }

    private static Brush HexBrush(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 6)
                hex = "FF" + hex;
            uint v = Convert.ToUInt32(hex, 16);
            return new SolidColorBrush(Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v));
        }
        catch
        {
            return new SolidColorBrush(Colors.Gray);
        }
    }
}

