using System.Diagnostics;
using Leyline.Models;
using Leyline.Services;
using Leyline.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace Leyline.Views;

/// <summary>
/// Audio Flow: the routing as a wiring diagram. Channels on the left, the places they can go (what you listen on, then
/// the buses) on the right, and a dashed line in the place's colour for each send that is on. A line moves while sound
/// goes through it. Sends are switched with a channel's buttons, by dragging from its dot to a place, or by clicking a
/// line to take it away. It shows and changes the same sends, volumes and apps as the mixer.
/// </summary>
public sealed partial class MainWindow
{
    private sealed class FlowPlace
    {
        public required OutputMixBusModel Mix { get; init; }
        public required string Name { get; init; }
        public required Color Color { get; init; }
        public required Border Card { get; init; }
        public required ScaleTransform Meter { get; init; }
        public required TextBlock Hears { get; init; }
        /// <summary>On a bus: "You're listening to this mix". On the headphones: the way back to their own mix.</summary>
        public required FrameworkElement Listening { get; init; }
        public required Func<float> Level { get; init; }
        public ComboBox? Device { get; init; }
        public Func<AudioDeviceInfo?>? CurrentDevice { get; init; }
        public Ellipse Port { get; } = new() { Width = 12, Height = 12, IsHitTestVisible = false };
    }

    /// <summary>
    /// A device list that leaves the mouse wheel to the page. A closed list that was just used takes the wheel to step
    /// through its items, so scrolling the page over it would move your sound to another device.
    /// </summary>
    private sealed partial class FlowDeviceBox : ComboBox
    {
        protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
        {
            if (IsDropDownOpen)
                base.OnPointerWheelChanged(e);
        }
    }

    private enum FlowSendState { Off, On, Muted }

    private sealed class FlowSend
    {
        public required FlowPlace Place { get; init; }
        public required Button Chip { get; init; }
        public ShapePath Line { get; } = new() { StrokeThickness = 2, StrokeDashArray = [4, 3], IsHitTestVisible = false };
        /// <summary>An invisible, wider copy of the line, so it can be pointed at.</summary>
        public ShapePath Hit { get; } = new() { StrokeThickness = 14, Stroke = new SolidColorBrush(Colors.Transparent) };
        public FlowSendState? Shown { get; set; }
        public double ShownOpacity { get; set; } = -1;
        public bool Hovered { get; set; }
    }

    private sealed class FlowChannel
    {
        public required ChannelStripModel Channel { get; init; }
        public required Border Card { get; init; }
        public required ScaleTransform Meter { get; init; }
        public required Slider Fader { get; init; }
        public required TextBlock Db { get; init; }
        public required StackPanel Detail { get; init; }
        public string? DetailKey { get; set; }
        public List<FlowSend> Sends { get; } = new();
        public Border Port { get; } = new()
        {
            Width = 28, Height = 28, Background = new SolidColorBrush(Colors.Transparent), ManipulationMode = ManipulationModes.None
        };
    }

    // Headphones are green and speakers blue, like in the mixer; other listening devices and the buses get colours of their own
    private static readonly Color[] FlowDeviceColors =
        [Color.FromArgb(255, 0xF5, 0xA5, 0x24), Color.FromArgb(255, 0xFF, 0x8A, 0x65), Color.FromArgb(255, 0xE8, 0xD3, 0x4A)];
    private static readonly Color[] FlowBusColors =
    [
        Color.FromArgb(255, 0xB6, 0xA8, 0xFF), Color.FromArgb(255, 0x4C, 0xC9, 0xF0), Color.FromArgb(255, 0xF0, 0x7B, 0xB5),
        Color.FromArgb(255, 0xA3, 0xD9, 0x5B), Color.FromArgb(255, 0x8D, 0xB5, 0x96),
        Color.FromArgb(255, 0xFF, 0x7A, 0x7A), Color.FromArgb(255, 0x35, 0xC7, 0xBA), Color.FromArgb(255, 0xCF, 0xA8, 0x82)
    ];
    private const double FlowMinWidth = 820;
    private const double FlowPlaceWidth = 260;
    private const double FlowDashLength = 7;   // one dash and gap, in line widths
    private const int FlowEngineMixes = 4;     // the built-in mixes; buses added after them don't play anywhere yet

    private readonly List<FlowChannel> _flowChannels = new();
    private readonly List<FlowPlace> _flowPlaces = new();
    private readonly Stopwatch _flowClock = Stopwatch.StartNew();
    private Canvas? _flowCanvas;
    private StackPanel? _flowLooseApps;
    private string? _flowLooseKey;
    private string? _flowKey;
    private string? _flowNextKey;
    private bool _flowStale;
    private bool _flowRunning;
    private bool _flowSyncing;
    private bool _flowAnimate = true;
    private double _flowDash;
    private long _flowLastFrameMs;
    private DispatcherQueueTimer? _flowSyncTimer;
    private readonly Dictionary<string, KnownAppInfo> _flowApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flowAppsLoading = new(StringComparer.OrdinalIgnoreCase);
    private FlowChannel? _flowDragFrom;
    private FlowPlace? _flowDragOver;
    private ShapePath? _flowDragLine;

    // ---- Start / stop ---------------------------------------------------------------------------------------------

    /// <summary>The diagram is built when its page opens, and only updates while the page shows.</summary>
    private void ShowFlow(bool show)
    {
        if (show)
        {
            _flowAnimate = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
            BuildFlow();
        }
        else
            EndFlowDrag();
        if (show == _flowRunning)
            return;
        _flowRunning = show;
        if (_flowSyncTimer == null)
        {
            _flowSyncTimer = DispatcherQueue.CreateTimer();
            _flowSyncTimer.Interval = TimeSpan.FromMilliseconds(250);
            _flowSyncTimer.Tick += (_, _) => { if (FlowIsSeen()) SyncFlow(); };
        }
        // Each frame only moves the lines and meters. Everything else (texts, icons, building the diagram again) is on
        // the timer: slow work or a call into Windows inside the frame handler can bring the app down.
        if (show)
        {
            CompositionTarget.Rendering += FlowTick;
            _flowSyncTimer.Start();
        }
        else
        {
            CompositionTarget.Rendering -= FlowTick;
            _flowSyncTimer.Stop();
        }
    }

    private bool FlowIsSeen() => _flowRunning && _appWindow?.IsVisible == true && FullModeRootGrid.Visibility == Visibility.Visible;

    /// <summary>
    /// Channels or mixes were added, removed or replaced (importing a backup makes new ones with the same names and
    /// ids): the diagram holds the old ones, so it must not be used until it is built again.
    /// </summary>
    private void FlowRoutesChanged()
    {
        if (_flowStale)
            return;
        _flowStale = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_flowStale && _flowRunning)
                BuildFlow();
        });
    }

    private void FlowScroller_SizeChanged(object sender, SizeChangedEventArgs e) =>
        FlowHost.Width = Math.Max(FlowMinWidth, e.NewSize.Width - 16);   // 16: room for the scroll bar

    // ---- Layout ---------------------------------------------------------------------------------------------------

    /// <summary>Everything the diagram is drawn from except live values: when it changes, the diagram is built again.</summary>
    private string FlowKey() => string.Join("|",
        _vm.Channels.Select(c => $"{c.Id}:{c.Name}:{c.AccentHex}:{c.IsHardwareInput}")
            .Concat(FlowMixes().Select(m => $"{m.Id}:{FlowName(m)}:{_vm.PlaysOnSpeakers(m)}"))
            .Append(_vm.ListenDevicesKey())
            .Append(ThemeService.CurrentIsLightMode ? "light" : "dark"));

    private IEnumerable<OutputMixBusModel> FlowMixes() => ListeningMixes().Concat(BusMixes());

    private string FlowName(OutputMixBusModel mix) =>
        mix == _vm.MixBuses[0] || mix.IsDeviceMix ? HardwareName(mix) : mix.Name;

    private void BuildFlow()
    {
        EndFlowDrag();
        // Picking a device renames its card, which builds the diagram again: stay on the list that was being used
        var focused = FlowHost.XamlRoot == null ? null : FocusManager.GetFocusedElement(FlowHost.XamlRoot);
        var focusedMix = _flowPlaces.FirstOrDefault(p => p.Device != null && ReferenceEquals(p.Device, focused))?.Mix;
        _flowStale = false;
        _flowNextKey = null;
        _flowChannels.Clear();
        _flowPlaces.Clear();
        FlowHost.Children.Clear();
        FlowHost.ColumnDefinitions.Clear();
        _flowLooseKey = null;
        _flowKey = FlowKey();

        FlowHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        FlowHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });
        FlowHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FlowPlaceWidth) });

        int devices = 0, buses = 0;
        var places = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        foreach (var mix in FlowMixes())
        {
            var color = _vm.PlaysOnSpeakers(mix) && (mix == _vm.MixBuses[0] || mix.IsDeviceMix) ? MixerBlue
                : mix == _vm.MixBuses[0] ? MixerGreen
                : mix.IsDeviceMix ? FlowDeviceColors[devices++ % FlowDeviceColors.Length]
                : FlowBusColors[buses++ % FlowBusColors.Length];
            var place = FlowPlaceCard(mix, color);
            _flowPlaces.Add(place);
            places.Children.Add(place.Card);
        }

        var channels = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        // Microphones first, as in the mixer
        foreach (var channel in _vm.Channels.OrderBy(c => c.IsHardwareInput ? 0 : 1))
        {
            var row = FlowChannelCard(channel);
            _flowChannels.Add(row);
            channels.Children.Add(row.Card);
        }
        _flowLooseApps = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        channels.Children.Add(_flowLooseApps);

        // The lines lie over the gap; the canvas itself takes no pointer, only the lines and dots on it do
        _flowCanvas = new Canvas();
        Grid.SetColumnSpan(_flowCanvas, 3);
        foreach (var row in _flowChannels)
            foreach (var send in row.Sends)
            {
                _flowCanvas.Children.Add(send.Line);
                _flowCanvas.Children.Add(send.Hit);
            }
        foreach (var place in _flowPlaces)
        {
            place.Port.Fill = Solid(FlowLineColor(place.Color));
            _flowCanvas.Children.Add(place.Port);
        }
        foreach (var row in _flowChannels)
            _flowCanvas.Children.Add(row.Port);

        Grid.SetColumn(places, 2);
        FlowHost.Children.Add(channels);
        FlowHost.Children.Add(places);
        FlowHost.Children.Add(_flowCanvas);

        channels.SizeChanged += (_, _) => LayoutFlow();
        places.SizeChanged += (_, _) => LayoutFlow();
        _flowCanvas.SizeChanged += (_, _) => LayoutFlow();
        if (_flowPlaces.FirstOrDefault(p => p.Mix == focusedMix)?.Device is { } device)
            device.Loaded += (_, _) => device.Focus(FocusState.Programmatic);
        SyncFlow();
    }

    /// <summary>A channel: its name and apps, fader and meter, dB, the app picker, and a button per place it can go.</summary>
    private FlowChannel FlowChannelCard(ChannelStripModel channel)
    {
        var name = new TextBlock
        {
            Text = channel.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brush("TextPrimaryBrush")
        };
        ToolTipService.SetToolTip(name, $"{channel.Name} • double-click for channel settings");
        name.DoubleTapped += (_, _) =>
        {
            SelectModalTab(0);
            _vm.OpenChannelConfig(channel, 0);
            SyncModalDeviceCombos(channel);
        };
        var detail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Height = 17 };

        var fader = new Slider
        {
            Minimum = FlowMinDb, Maximum = VolumeLimits.MaxDb, StepFrequency = 0.5, SmallChange = 1, LargeChange = 6,
            IsThumbToolTipEnabled = false, Margin = new Thickness(0, -6, 0, -8), Value = FlowDb(channel.InputVolume)
        };
        FlowFaderColors(fader);
        AutomationName(fader, $"{channel.Name} volume in dB");
        var db = new TextBlock
        {
            FontSize = 11.5, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextMutedBrush")
        };
        fader.ValueChanged += (_, e) =>
        {
            if (_flowSyncing)
                return;
            channel.InputVolume = e.NewValue <= FlowMinDb ? 0f : (float)Math.Pow(10, e.NewValue / 20);
            db.Text = FlowDbText(channel);
        };
        fader.DoubleTapped += (_, _) => fader.Value = 0;
        ToolTipService.SetToolTip(fader, "Volume • double-click for 0 dB");
        var (meterBar, meter) = FlowMeter();

        var top = new Grid { ColumnSpacing = 12 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        top.Children.Add(new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { name, detail } });
        var level = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { fader, meterBar } };
        Grid.SetColumn(level, 1);
        top.Children.Add(level);
        Grid.SetColumn(db, 2);
        top.Children.Add(db);
        if (!channel.IsHardwareInput)
        {
            var apps = IconButton("\uE72A", $"Send apps to {channel.Name}");
            apps.VerticalAlignment = VerticalAlignment.Center;
            apps.Click += (_, _) => OpenLasso(channel);
            Grid.SetColumn(apps, 3);
            top.Children.Add(apps);
        }

        var chips = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        var body = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var accent = new Border { Width = 3, CornerRadius = new CornerRadius(2), Background = HexBrush(channel.AccentHex) };
        Grid.SetRowSpan(accent, 2);
        body.Children.Add(accent);
        Grid.SetColumn(top, 1);
        body.Children.Add(top);
        Grid.SetColumn(chips, 1);
        Grid.SetRow(chips, 1);
        body.Children.Add(chips);

        var row = new FlowChannel
        {
            Channel = channel, Meter = meter, Fader = fader, Db = db, Detail = detail,
            Card = new Border { Padding = new Thickness(10, 10, 20, 10), CornerRadius = new CornerRadius(10), Background = Brush("BgCardBrush"), Child = body }
        };

        foreach (var place in _flowPlaces)
        {
            var chip = new Button
            {
                Content = new TextBlock { Text = place.Name, FontSize = 11.5, FontWeight = FontWeights.SemiBold, MaxWidth = 130, TextTrimming = TextTrimming.CharacterEllipsis },
                Height = 26, MinHeight = 0, MinWidth = 0, Padding = new Thickness(10, 0, 10, 1), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1)
            };
            var send = new FlowSend { Place = place, Chip = chip };
            // A muted send is switched on by its button. During solo it stays muted, so there the button only connects.
            chip.Click += (_, _) => SetFlowSend(row, place,
                !_vm.SendFor(channel, place.Mix).IsEnabled || (_vm.SendFor(channel, place.Mix).IsMuted && !_vm.IsSoloActive));
            chips.Children.Add(chip);
            row.Sends.Add(send);

            send.Line.Stroke = Solid(FlowLineColor(place.Color));
            ToolTipService.SetToolTip(send.Hit, $"{channel.Name} to {place.Name} • click to disconnect");
            send.Hit.PointerEntered += (_, _) => { send.Hovered = true; send.Line.StrokeThickness = 3; };
            send.Hit.PointerExited += (_, _) => { send.Hovered = false; send.Line.StrokeThickness = 2; };
            send.Hit.Tapped += (_, _) => SetFlowSend(row, place, false);
        }

        row.Port.Child = new Ellipse { Width = 12, Height = 12, StrokeThickness = 2, Stroke = Brush("TextSecondaryBrush"), Fill = Brush("BgCardBrush") };
        ToolTipService.SetToolTip(row.Port, $"Drag to where {channel.Name} should go");
        row.Port.PointerPressed += (_, e) => StartFlowDrag(row, e);
        row.Port.PointerMoved += (_, e) => MoveFlowDrag(row, e);
        row.Port.PointerReleased += (_, e) => DropFlowDrag(row, e);
        row.Port.PointerCaptureLost += (_, _) => EndFlowDrag();
        return row;
    }

    /// <summary>A place channels can go: its name and Leyline device, its meter, and who it hears.</summary>
    private FlowPlace FlowPlaceCard(OutputMixBusModel mix, Color color)
    {
        int index = _vm.MixBuses.IndexOf(mix);
        string name = FlowName(mix);
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextPrimaryBrush") });

        ComboBox? device = null;
        Func<AudioDeviceInfo?>? current = null;
        if (index == 0)
        {
            var choices = _vm.MainListenChoices;
            current = () => choices.FirstOrDefault(d => d.Id == _vm.SelectedMonitorDevice?.Id);
            device = FlowDevicePicker(choices, "Where you listen", picked =>
            {
                _vm.ListenOn(picked);
                BuildStripMixer();   // the mixer's HW buttons carry its name
            });
        }
        else if (index == 1)
        {
            current = () => _vm.SelectedStreamDevice;
            device = FlowDevicePicker(_vm.RenderDevicesWithNone, "Where this mix plays. None: Leyline's Stream Mix device, for OBS to record",
                picked => _vm.SelectedStreamDevice = picked);
        }
        else if (mix.IsDeviceMix)
        {
            var choices = _vm.ListenChoicesFor(mix);
            current = () => choices.FirstOrDefault(d => d.Id == mix.OutputDeviceId);
            device = FlowDevicePicker(choices, $"Where {mix.Name} plays", picked => MoveDeviceMix(mix, picked));
        }
        else if (index is 2 or 3)
        {
            panel.Children.Add(new TextBlock
            {
                Text = index == 2 ? "Apps record it from Discord Record (Leyline)" : "Apps record it from Microphone (Leyline)",
                FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextMutedBrush"), Margin = new Thickness(0, 1, 0, 0)
            });
        }
        else if (index >= FlowEngineMixes && !mix.IsDeviceMix)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Buses you add don't play anywhere yet", FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                Foreground = Brush("TextMutedBrush"), Margin = new Thickness(0, 1, 0, 0)
            });
        }
        if (device != null)
            panel.Children.Add(device);

        var (meterBar, meter) = FlowMeter();
        meterBar.Margin = new Thickness(0, 9, 0, 8);
        panel.Children.Add(meterBar);
        var hears = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextSecondaryBrush") };
        panel.Children.Add(hears);
        FrameworkElement listening;
        if (index == 0)
        {
            var back = new HyperlinkButton { Content = "Listen to these channels again", FontSize = 12, Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0) };
            back.Click += (_, _) => { _vm.ListeningMixIndex = 0; BuildStripMixer(); SyncFlow(); };
            listening = back;
        }
        else
            listening = new TextBlock { Text = "You're listening to this mix", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Solid(FlowLineColor(MixerGreen)), Margin = new Thickness(0, 4, 0, 0) };
        listening.Visibility = Visibility.Collapsed;
        panel.Children.Add(listening);

        float SendsLevel(OutputMixBusModel from) => _vm.Channels.Count == 0 ? 0f : _vm.Channels.Max(c => FlowSendLevel(c, from));
        return new FlowPlace
        {
            Mix = mix, Name = name, Color = color, Meter = meter, Hears = hears, Listening = listening, Device = device, CurrentDevice = current,
            Level = index == 0
                ? () => FlowHeardMix() is { } other ? SendsLevel(other) : Math.Max(_vm.Engine.MonitorPeakLeft, _vm.Engine.MonitorPeakRight)
                : () => SendsLevel(mix),
            Card = new Border
            {
                Padding = new Thickness(14, 11, 14, 12), CornerRadius = new CornerRadius(10), Background = Brush("BgCardBrush"),
                BorderBrush = Solid(FlowLineColor(color)), BorderThickness = new Thickness(1.5), Child = panel
            }
        };
    }

    private ComboBox FlowDevicePicker(object items, string tip, Action<AudioDeviceInfo> pick)
    {
        var box = new FlowDeviceBox
        {
            ItemsSource = items, DisplayMemberPath = "Name", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = SourceHeight, MinHeight = 0, Padding = new Thickness(8, 2, 4, 2), Margin = new Thickness(0, 6, 0, 0)
        };
        ToolTipService.SetToolTip(box, tip);
        AutomationName(box, tip);
        box.SelectionChanged += (_, _) =>
        {
            if (!_flowSyncing && box.SelectedItem is AudioDeviceInfo picked)
                pick(picked);
        };
        return box;
    }

    private static (Border Bar, ScaleTransform Fill) FlowMeter()
    {
        var scale = new ScaleTransform { ScaleX = 0 };
        var fill = new Border { CornerRadius = new CornerRadius(2), Background = Solid(MixerGreen), RenderTransform = scale };
        return (new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Brush("SliderTrackBrush"), Child = fill }, scale);
    }

    // The slider's own colours follow Windows' accent colour: use the mixer's white knob on a grey track instead
    private static void FlowFaderColors(Slider fader)
    {
        var track = Brush("SliderTrackBrush");
        var knob = Brush("TextPrimaryBrush");
        foreach (string state in new[] { "", "PointerOver", "Pressed" })
        {
            fader.Resources["SliderTrackFill" + state] = track;
            fader.Resources["SliderTrackValueFill" + state] = Brush("TextMutedBrush");
            fader.Resources["SliderThumbBackground" + state] = knob;
        }
    }

    /// <summary>The lines are pastel on dark; on the light theme they are darker, so they stay readable.</summary>
    private static Color FlowLineColor(Color color) => ThemeService.CurrentIsLightMode
        ? Color.FromArgb(255, (byte)(color.R * 0.62), (byte)(color.G * 0.62), (byte)(color.B * 0.62))
        : color;

    /// <summary>Puts the dots on the cards' edges and draws every line between them.</summary>
    private void LayoutFlow()
    {
        if (_flowCanvas == null || _flowCanvas.ActualWidth <= 0)
            return;
        foreach (var place in _flowPlaces)
        {
            var end = FlowPlacePoint(place);
            Canvas.SetLeft(place.Port, end.X - place.Port.Width / 2);
            Canvas.SetTop(place.Port, end.Y - place.Port.Height / 2);
        }
        foreach (var row in _flowChannels)
        {
            var start = FlowChannelPoint(row);
            Canvas.SetLeft(row.Port, start.X - row.Port.Width / 2);
            Canvas.SetTop(row.Port, start.Y - row.Port.Height / 2);
            foreach (var send in row.Sends)
            {
                var end = FlowPlacePoint(send.Place);
                send.Line.Data = FlowCurve(start, end);
                send.Hit.Data = FlowCurve(new Point(start.X + 16, start.Y), new Point(end.X - 10, end.Y));
            }
        }
    }

    private Point FlowChannelPoint(FlowChannel row) =>
        row.Card.TransformToVisual(_flowCanvas).TransformPoint(new Point(row.Card.ActualWidth, row.Card.ActualHeight / 2));

    private Point FlowPlacePoint(FlowPlace place) =>
        place.Card.TransformToVisual(_flowCanvas).TransformPoint(new Point(-14, place.Card.ActualHeight / 2));

    private static PathGeometry FlowCurve(Point from, Point to)
    {
        double bend = (to.X - from.X) / 2;
        var figure = new PathFigure { StartPoint = from, IsFilled = false };
        figure.Segments.Add(new BezierSegment { Point1 = new Point(from.X + bend, from.Y), Point2 = new Point(to.X - bend, to.Y), Point3 = to });
        return new PathGeometry { Figures = { figure } };
    }

    // ---- Connecting by dragging -----------------------------------------------------------------------------------

    private void StartFlowDrag(FlowChannel row, PointerRoutedEventArgs e)
    {
        if (_flowCanvas == null || !row.Port.CapturePointer(e.Pointer))
            return;
        EndFlowDrag();
        _flowDragFrom = row;
        _flowDragLine = new ShapePath { StrokeThickness = 2, StrokeDashArray = [4, 3], Stroke = Brush("TextSecondaryBrush"), IsHitTestVisible = false };
        _flowCanvas.Children.Add(_flowDragLine);
        e.Handled = true;
    }

    private void MoveFlowDrag(FlowChannel row, PointerRoutedEventArgs e)
    {
        if (_flowDragFrom != row || _flowDragLine == null || _flowCanvas == null)
            return;
        var at = e.GetCurrentPoint(_flowCanvas).Position;
        _flowDragOver = FlowPlaceAt(at);
        _flowDragLine.Data = FlowCurve(FlowChannelPoint(row), _flowDragOver != null ? FlowPlacePoint(_flowDragOver) : at);
        _flowDragLine.Stroke = _flowDragOver != null ? Solid(FlowLineColor(_flowDragOver.Color)) : Brush("TextSecondaryBrush");
        e.Handled = true;
    }

    private void DropFlowDrag(FlowChannel row, PointerRoutedEventArgs e)
    {
        var place = _flowDragFrom == row && _flowCanvas != null ? FlowPlaceAt(e.GetCurrentPoint(_flowCanvas).Position) : null;
        EndFlowDrag();
        row.Port.ReleasePointerCapture(e.Pointer);
        if (place != null)
            SetFlowSend(row, place, true);
        e.Handled = true;
    }

    private void EndFlowDrag()
    {
        if (_flowDragLine != null)
            _flowCanvas?.Children.Remove(_flowDragLine);
        _flowDragLine = null;
        _flowDragFrom = null;
        _flowDragOver = null;
    }

    /// <summary>The place under a point: its card, its dot, or the space just around them.</summary>
    private FlowPlace? FlowPlaceAt(Point point) => _flowPlaces.FirstOrDefault(place =>
    {
        var corner = place.Card.TransformToVisual(_flowCanvas).TransformPoint(new Point(0, 0));
        return point.X >= corner.X - 34 && point.X <= corner.X + place.Card.ActualWidth
            && point.Y >= corner.Y - 5 && point.Y <= corner.Y + place.Card.ActualHeight + 5;
    });

    private void SetFlowSend(FlowChannel row, FlowPlace place, bool on)
    {
        if (_flowStale)
            return;
        var send = _vm.SendFor(row.Channel, place.Mix);
        if (send.IsEnabled != on || (on && send.IsMuted && !_vm.IsSoloActive))
            _vm.SetSend(row.Channel, place.Mix, on);
        SyncFlow();
    }

    // ---- Live state -----------------------------------------------------------------------------------------------

    private void FlowTick(object? sender, object e)
    {
        long now = _flowClock.ElapsedMilliseconds;
        long elapsed = now - _flowLastFrameMs;
        // About 30 a second is enough here. The levels stand still while a list or menu is open, so the lines do too.
        if (elapsed < 30 || _flowStale || !FlowIsSeen() || _vm.IsAnyPopupOpen?.Invoke() == true)
            return;
        _flowLastFrameMs = now;
        _flowDash = (_flowDash - Math.Min(elapsed, 100) * 0.011) % FlowDashLength;

        bool hearsOther = FlowHeardMix() != null;
        foreach (var row in _flowChannels)
        {
            var ch = row.Channel;
            SetFlowMeter(row.Meter, ch.IsInputMuted ? 0f : Math.Max(ch.PeakLeft, ch.PeakRight));
            foreach (var send in row.Sends)
            {
                if (send.Shown is null or FlowSendState.Off)
                    continue;
                double level = hearsOther && send.Place == _flowPlaces[0] ? 0 : FlowScale(FlowSendLevel(ch, send.Place.Mix));
                // Bright and moving while sound goes through, dim and still while it's quiet, faint when muted
                double opacity = send.Hovered ? 1 : Math.Round(level > 0 ? 0.55 + 0.45 * level : send.Shown == FlowSendState.Muted ? 0.15 : 0.35, 2);
                if (opacity != send.ShownOpacity)
                    send.Line.Opacity = send.ShownOpacity = opacity;
                if (level > 0 && _flowAnimate)
                    send.Line.StrokeDashOffset = _flowDash;
            }
        }
        foreach (var place in _flowPlaces)
            SetFlowMeter(place.Meter, place.Level());
    }

    private void SyncFlow()
    {
        if (_flowStale)
            return;   // about to be built again
        string key = FlowKey();
        if (key != _flowKey && _flowDragFrom == null && !_flowPlaces.Any(p => p.Device?.IsDropDownOpen == true))
        {
            // The same change seen twice: a name being typed has settled
            if (key == _flowNextKey)
            {
                BuildFlow();
                return;
            }
            _flowNextKey = key;
        }

        _flowSyncing = true;
        try
        {
            var heard = FlowHeardMix();
            foreach (var row in _flowChannels)
                SyncFlowChannel(row);
            foreach (var place in _flowPlaces)
            {
                var sends = _flowChannels.Select(r => (r.Channel, Send: _vm.SendFor(r.Channel, place.Mix))).Where(s => s.Send.IsEnabled).ToList();
                var names = sends.Where(s => !s.Send.IsMuted && !s.Channel.IsInputMuted).Select(s => s.Channel.Name).ToList();
                var muted = sends.Where(s => s.Send.IsMuted || s.Channel.IsInputMuted).Select(s => s.Channel.Name).ToList();
                string hears = names.Count > 0 ? $"Hears {FlowList(names)}" : muted.Count > 0 ? "Hears nothing right now" : "Hears nothing yet";
                if (muted.Count > 0)
                    hears += $". Muted: {FlowList(muted)}";
                bool main = place == _flowPlaces[0];
                if (main && heard != null)
                    hears = $"Playing {FlowName(heard)} instead of the channels connected here";
                if (FlowMasterGain(place.Mix) <= 0.001f)
                    hears = "Silent: its volume is muted or all the way down in the mixer";
                if (place.Hears.Text != hears)
                    place.Hears.Text = hears;
                place.Listening.Visibility = heard != null && (main || place.Mix == heard) ? Visibility.Visible : Visibility.Collapsed;
                if (place.Device is { IsDropDownOpen: false } box && place.CurrentDevice?.Invoke() is { } current && box.SelectedItem != current)
                    box.SelectedItem = current;
            }
            SyncFlowLooseApps();
        }
        finally
        {
            _flowSyncing = false;
        }
    }

    private void SyncFlowChannel(FlowChannel row)
    {
        var ch = row.Channel;
        double db = FlowDb(ch.InputVolume);
        if (Math.Abs(row.Fader.Value - db) > 0.3)
            row.Fader.Value = db;
        string text = FlowDbText(ch);
        if (row.Db.Text != text)
            row.Db.Text = text;

        foreach (var send in row.Sends)
        {
            var state = _vm.SendFor(ch, send.Place.Mix) switch
            {
                { IsEnabled: false } => FlowSendState.Off,
                { IsMuted: true } => FlowSendState.Muted,
                _ => FlowSendState.On
            };
            if (send.Shown == state)
                continue;
            send.Shown = state;
            bool on = state == FlowSendState.On;
            bool off = state == FlowSendState.Off;
            if (off)
            {
                send.Hovered = false;   // a line that goes away under the pointer doesn't always say the pointer left
                send.Line.StrokeThickness = 2;
            }
            send.Line.Visibility = send.Hit.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
            // On: filled. Muted: only outlined in the place's colour. Off: plain.
            send.Chip.Background = on ? Solid(send.Place.Color) : Brush("BgPillBrush");
            send.Chip.BorderBrush = Solid(on ? send.Place.Color : off ? MixerButtonBorder : FlowLineColor(send.Place.Color));
            SetToggleText(send.Chip, on ? Solid(MixerDarkText) : Brush(off ? "TextSecondaryBrush" : "TextMutedBrush"));
            ToolTipService.SetToolTip(send.Chip, on ? $"Stop sending {ch.Name} to {send.Place.Name}"
                : off ? $"Send {ch.Name} to {send.Place.Name}" : $"{ch.Name} is connected to {send.Place.Name}, but muted there");
            AutomationName(send.Chip, $"{ch.Name} to {send.Place.Name}, {(on ? "on" : off ? "off" : "muted")}");
        }

        // The channel's own apps, then the ones that play here because it is Windows' default device
        var apps = ch.AssignedApps.Select(a => (Process: a.ProcessName, Id: 0u, Exe: a.ExecutablePath, Own: true))
            .Concat(FlowLooseApps().Where(s => FlowPlaysOn(s, ch)).Select(s => (Process: s.ProcessName, Id: s.ProcessId, Exe: s.ExecutablePath, Own: false)))
            .ToList();
        string key = ch.IsHardwareInput ? ch.DeviceName : string.Join("|",
            apps.Select((a, i) => i < FlowAppsNamed && FlowApp(a.Process, a.Id) != null ? a.Process + "+" : a.Process));
        if (key == row.DetailKey)
            return;
        row.DetailKey = key;
        row.Detail.Children.Clear();
        ToolTipService.SetToolTip(row.Detail, null);
        if (ch.IsHardwareInput || apps.Count == 0)
        {
            row.Detail.Children.Add(new TextBlock
            {
                Text = ch.IsHardwareInput ? MainViewModel.ShortDeviceName(ch.DeviceName) : "No apps yet",
                FontSize = 11.5, MaxWidth = 130, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextMutedBrush")
            });
            return;
        }
        foreach (var app in apps.Take(4))
            row.Detail.Children.Add(AppIcon(!string.IsNullOrEmpty(app.Exe) ? app.Exe : FlowApp(app.Process, app.Id)?.ExePath, 15));
        if (apps.Count > 4)
            row.Detail.Children.Add(new TextBlock { Text = $"+{apps.Count - 4}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextMutedBrush") });
        ToolTipService.SetToolTip(row.Detail, string.Join("\n", apps.Take(FlowAppsNamed).Select(a =>
                (FlowApp(a.Process, a.Id)?.DisplayName ?? AppCatalog.Readable(a.Process)) + (a.Own ? "" : " (through Windows' default device)")))
            + (apps.Count > FlowAppsNamed ? $"\nand {apps.Count - FlowAppsNamed} more" : ""));
    }

    private const int FlowAppsNamed = 12;   // apps named in a channel's tip

    /// <summary>
    /// An app's name and program, or null while they are looked up in the background; the diagram picks them up on its
    /// next look.
    /// </summary>
    private KnownAppInfo? FlowApp(string processName, uint processId)
    {
        string key = $"{processName}:{processId}";
        if (_flowApps.TryGetValue(key, out var info))
            return info;
        if (_flowAppsLoading.Add(key))
            _ = LookUpAsync();
        return null;

        async Task LookUpAsync()
        {
            try
            {
                _flowApps[key] = await _vm.AppInfoAsync(processName, processId);
            }
            catch (Exception ex)
            {
                // Stays under its process name
                LeylineDriverService.Log($"app lookup for {processName} failed: {ex.Message}");
            }
        }
    }

    private static string FlowList(List<string> names) =>
        names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

    /// <summary>Open apps that haven't been put on a channel, one for each program.</summary>
    private List<AudioSessionItem> FlowLooseApps() => _vm.ActiveAppSessions
        .Where(s => s.ProcessId != 0 && !string.IsNullOrWhiteSpace(s.ProcessName) && _vm.ChannelForApp(s.ProcessName) == null)
        .GroupBy(s => s.ProcessName, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First())
        .ToList();

    private static bool FlowPlaysOn(AudioSessionItem app, ChannelStripModel channel) =>
        !channel.IsHardwareInput && !string.IsNullOrWhiteSpace(channel.DeviceId)
        && channel.DeviceId.Equals(app.CurrentEndpointId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Open apps without a channel of their own, each with a menu to put it on one.</summary>
    private void SyncFlowLooseApps()
    {
        if (_flowLooseApps == null)
            return;
        var loose = FlowLooseApps();
        string key = string.Join("|", loose.Select(s => $"{s.ProcessName}:{s.ProcessId}:{s.CurrentEndpointId}:{FlowApp(s.ProcessName, s.ProcessId) != null}"));
        if (key == _flowLooseKey)
            return;
        _flowLooseKey = key;
        _flowLooseApps.Children.Clear();
        if (loose.Count == 0)
            return;

        _flowLooseApps.Children.Add(Text("Open apps without a channel of their own", 12.5, "TextMutedBrush"));
        var list = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var (session, name, path) in loose
            .Select(s => (Session: s, Info: FlowApp(s.ProcessName, s.ProcessId)))
            .Select(a => (a.Session, Name: a.Info?.DisplayName ?? AppCatalog.Readable(a.Session.ProcessName), Path: a.Info?.ExePath))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            string exe = !string.IsNullOrEmpty(path) ? path : session.ExecutablePath;
            var button = new Button
            {
                Height = 30, MinHeight = 0, Padding = new Thickness(8, 0, 10, 0), Style = Style("MatBtn"),
                BorderBrush = Solid(MixerButtonBorder), BorderThickness = new Thickness(1),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 7,
                    Children =
                    {
                        AppIcon(exe, 16),
                        new TextBlock { Text = name, FontSize = 12, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
                        new FontIcon { Glyph = "\uE70D", FontSize = 8, Foreground = Brush("TextMutedBrush") }
                    }
                }
            };
            var through = _vm.Channels.FirstOrDefault(c => FlowPlaysOn(session, c));
            ToolTipService.SetToolTip(button, through != null
                ? $"{name} plays through {through.Name}, Windows' default. Click to choose a channel."
                : $"{name} doesn't go through Leyline. Click to choose a channel.");
            AutomationName(button, $"Put {name} on a channel");
            button.Click += (_, _) =>
            {
                var menu = new MenuFlyout();
                foreach (var channel in _vm.Channels.Where(c => !c.IsHardwareInput))
                {
                    var target = channel;
                    var item = new MenuFlyoutItem { Text = target.Name };
                    item.Click += (_, _) =>
                    {
                        _vm.LassoApp(target, name, session.ProcessName, session.ProcessId);
                        SyncFlow();
                    };
                    menu.Items.Add(item);
                }
                if (menu.Items.Count == 0)
                    menu.Items.Add(new MenuFlyoutItem { Text = "Add an app channel in the mixer first", IsEnabled = false });
                menu.ShowAt(button);
            };
            list.Children.Add(button);
        }
        _flowLooseApps.Children.Add(list);
    }

    // ---- Levels ---------------------------------------------------------------------------------------------------

    private const double FlowMinDb = -60;

    /// <summary>The mix playing on your headphones when that isn't their own (index 0) but a bus you listen to.</summary>
    private OutputMixBusModel? FlowHeardMix() =>
        _vm.ListeningMixIndex > 0 && _vm.ListeningMixIndex < _vm.MixBuses.Count ? _vm.MixBuses[_vm.ListeningMixIndex] : null;

    /// <summary>A mix's own volume, 0 when it is muted. Discord Record and Mic Rec have none in the engine.</summary>
    private float FlowMasterGain(OutputMixBusModel mix) => _vm.MixBuses.IndexOf(mix) switch
    {
        0 => _vm.IsMonitorMasterMuted ? 0f : _vm.MonitorMasterVolume,
        1 => _vm.IsStreamMasterMuted ? 0f : _vm.StreamMasterVolume,
        _ => !mix.IsDeviceMix ? 1f : mix.IsMuted ? 0f : mix.MasterVolume
    };

    /// <summary>How loud a channel comes out of a mix. The channel's peaks already have its fader in them.</summary>
    private float FlowSendLevel(ChannelStripModel channel, OutputMixBusModel mix)
    {
        if (!mix.IsDeviceMix && _vm.MixBuses.IndexOf(mix) >= FlowEngineMixes)
            return 0f;
        var send = _vm.SendFor(channel, mix);
        return send.IsEnabled && !send.IsMuted && !channel.IsInputMuted ? Math.Max(channel.PeakLeft, channel.PeakRight) * send.Volume * FlowMasterGain(mix) : 0f;
    }

    private static double FlowDb(double gain) => gain <= 0.001 ? FlowMinDb : Math.Min(VolumeLimits.MaxDb, 20 * Math.Log10(gain));

    /// <summary>A level from 0 (−60 dB or quieter) to 1 (full scale).</summary>
    private static double FlowScale(double level) => Math.Clamp(1 - FlowDb(level) / FlowMinDb, 0, 1);

    private static void SetFlowMeter(ScaleTransform meter, float level)
    {
        double scale = Math.Round(FlowScale(level), 3);
        if (meter.ScaleX != scale)
            meter.ScaleX = scale;
    }

    private static string FlowDbText(ChannelStripModel channel)
    {
        if (channel.IsInputMuted)
            return "Muted";
        double db = Math.Round(FlowDb(channel.InputVolume), 0);
        return db <= FlowMinDb ? "Silent" : db > 0 ? $"+{db:0} dB" : db < 0 ? $"−{-db:0} dB" : "0 dB";
    }
}
