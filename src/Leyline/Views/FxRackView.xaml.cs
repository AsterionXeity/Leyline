using System.ComponentModel;
using System.IO;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Leyline.Audio;
using Leyline.Audio.Fx;
using Leyline.Models;
using Leyline.Services;
using Leyline.ViewModels;
using Leyline.Vst;
using Windows.UI;

namespace Leyline.Views;

/// <summary>A chain the rack can show: a channel or a master bus.</summary>
public sealed record FxRackTarget(
    string Name,
    FxChainModel Chain,
    Func<FxChainProcessor?> Processor,
    ChannelStripModel? Channel = null);

/// <summary>
/// The effects rack: the chain of effect nodes on the left, the selected node's controls in the middle (grouped by
/// level), and the output meter with pan and polarity on the right. "+ ADD NODE" opens the gallery. A page of the main
/// window; its other half, the plugin lists, is in FxRackView.Plugins.cs.
/// </summary>
public sealed partial class FxRackView : UserControl
{
    // Leyline's own theme decides these, so they are looked up each time something is built (see ApplyTheme)
    private static Color GreenC => ThemeColor("RackGreenBrush");
    private static Color AmberC => ThemeColor("RackAmberBrush");
    private static Color LavenderC => ThemeColor("RackLavenderBrush");
    private static Brush TextBright => ThemeService.Brush("RackTextBrush")!;
    private static Brush TextDim => ThemeService.Brush("RackDimBrush")!;
    private static Brush TextLabel => ThemeService.Brush("RackLabelBrush")!;
    private static Brush Line => ThemeService.Brush("RackLineBrush")!;
    private static Brush CardBg => ThemeService.Brush("RackCardBrush")!;
    private static Brush CardBgHover => ThemeService.Brush("RackCardHoverBrush")!;
    private static Brush CardBorder => ThemeService.Brush("RackCardBorderBrush")!;
    private static Brush LavenderBorder => ThemeService.Brush("RackPillBorderBrush")!;
    private static Color ThemeColor(string key) => ((SolidColorBrush)ThemeService.Brush(key)!).Color;
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    private readonly DispatcherQueueTimer _meterTimer;
    private readonly DispatcherQueueTimer _saveTimer;
    private readonly HashSet<FxLevel> _collapsed = new();

    private MainViewModel _vm = null!;
    private IntPtr _hwnd;
    private Func<bool> _isSeen = () => true;
    private IReadOnlyList<FxRackTarget> _targets = [];
    private FxRackTarget _target = null!;   // set by the first Show; nothing here can be used before that
    private FxNodeModel? _selected;
    private bool _running;
    private bool _syncing;
    private bool _pickingPlugin;

    /// <summary>The X in the header.</summary>
    public event Action? CloseRequested;

    /// <summary>"+ ADD FOLDER" in the plugin lists.</summary>
    public event Action? AddFolderRequested;

    public static double BypassOpacity(bool bypassed) => bypassed ? 0.45 : 1.0;

    public FxRackView()
    {
        InitializeComponent();
        _meterTimer = DispatcherQueue.CreateTimer();
        _meterTimer.Interval = TimeSpan.FromMilliseconds(33);
        _meterTimer.Tick += (_, _) => { if (_isSeen()) UpdateMeter(); };
        _saveTimer = DispatcherQueue.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(800);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += (_, _) => _vm.SaveConfig();
    }

    /// <summary>Once, before the first Show. <paramref name="isSeen"/>: whether the window is on screen at all.</summary>
    public void Attach(MainViewModel vm, IntPtr hwnd, Func<bool> isSeen)
    {
        _vm = vm;
        _hwnd = hwnd;
        _isSeen = isSeen;
        WatchPlugins();
    }

    /// <summary>
    /// Shows the rack on a chain, or without one on the chain it showed last (at first, one that has effects). Also
    /// called with new targets while it is open: importing a backup replaces every channel and chain.
    /// </summary>
    public void Show(IReadOnlyList<FxRackTarget> targets, FxChainModel? chain)
    {
        var before = _target;
        _targets = targets;
        var next = targets.FirstOrDefault(t => ReferenceEquals(t.Chain, chain))
                   ?? targets.FirstOrDefault(t => before != null && ReferenceEquals(t.Chain, before.Chain))
                   ?? targets.FirstOrDefault(t => before != null && Key(t) == Key(before))
                   ?? targets.FirstOrDefault(t => t.Chain.Nodes.Count > 0)
                   ?? targets[0];

        _syncing = true;
        ChannelPicker.ItemsSource = targets.Select(t => t.Name.ToUpperInvariant()).ToList();
        ChannelPicker.SelectedIndex = targets.ToList().IndexOf(next);
        _syncing = false;

        if (_running && ReferenceEquals(before?.Chain, next.Chain))
        {
            _target = next;
            UpdateTitle();
        }
        else
        {
            _running = true;
            LoadTarget(next);
            _meterTimer.Start();
            if (_pluginsShown && chain == null)
                BuildPlugins();
        }
        if (chain != null)
            ShowPlugins(false);

        static string Key(FxRackTarget t) => t.Channel?.Id ?? t.Name;
    }

    /// <summary>Another page is on: stop the meter and save what was changed.</summary>
    public void Hide()
    {
        if (!_running)
            return;
        _running = false;
        _meterTimer.Stop();
        _saveTimer.Stop();
        CloseGallery();
        Unhook(_target.Chain);
        _target.Channel?.NotifyFxChanged();
        _vm.SaveConfig();
    }

    /// <summary>Leyline switched between light and dark: what is built in code has the old colours.</summary>
    public void ApplyTheme()
    {
        OutputMeter.ApplyTheme();
        if (!_running)
            return;   // Show builds everything again
        UpdateToggleButtons();
        ShowControls(_selected);
        if (GalleryOverlay.Visibility == Visibility.Visible)
            BuildGallery();
        if (_pluginsShown)
            BuildPlugins();
    }

    // ---------------------------------------------------------------- chain

    private void LoadTarget(FxRackTarget target)
    {
        if (_target != null)
            Unhook(_target.Chain);
        _target = target;
        var chain = target.Chain;
        CloseGallery();
        UpdateTitle();
        NodeList.ItemsSource = chain.Nodes;
        Hook(chain);

        _syncing = true;
        OutputPanSlider.Value = Math.Round(chain.OutputPan * 100);
        _syncing = false;
        UpdateOutputPanText();
        UpdateToggleButtons();

        // Built here and not only when the selection changes: on the same chain as last time it doesn't, and the theme or
        // the running plugin may have
        var first = chain.Nodes.FirstOrDefault();
        NodeList.SelectedItem = first;
        ShowControls(first);
    }

    private void UpdateTitle() => ChannelTitleText.Text = _pluginsShown ? "PLUGINS" : _target.Name.ToUpperInvariant();

    private void Hook(FxChainModel chain)
    {
        chain.Nodes.CollectionChanged += Nodes_CollectionChanged;
        foreach (var n in chain.Nodes) n.PropertyChanged += Node_PropertyChanged;
    }

    private void Unhook(FxChainModel chain)
    {
        chain.Nodes.CollectionChanged -= Nodes_CollectionChanged;
        foreach (var n in chain.Nodes) n.PropertyChanged -= Node_PropertyChanged;
    }

    private void Nodes_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (FxNodeModel n in e.OldItems) n.PropertyChanged -= Node_PropertyChanged;
        if (e.NewItems != null)
            foreach (FxNodeModel n in e.NewItems) { n.PropertyChanged -= Node_PropertyChanged; n.PropertyChanged += Node_PropertyChanged; }
        Changed();

        // A preset replaces every node, and a drag takes one out and puts it back: both leave nothing selected
        if (sender is System.Collections.ObjectModel.ObservableCollection<FxNodeModel> nodes)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_running || !ReferenceEquals(nodes, _target.Chain.Nodes) || NodeList.SelectedItem != null)
                    return;
                var node = _selected != null && nodes.Contains(_selected) ? _selected : nodes.FirstOrDefault();
                NodeList.SelectedItem = node;
                if (node == null && _selected != null)
                    ShowControls(null);
            });
    }

    private void Node_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Changed();

    /// <summary>Something in the chain changed: refresh the mixer's FX badge and save shortly.</summary>
    private void Changed()
    {
        _target.Channel?.NotifyFxChanged();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void NodeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var node = NodeList.SelectedItem as FxNodeModel;
        if (node == null && _target.Chain.Nodes.Count > 0)
            return;   // a drag reorder removes and re-inserts the item, clearing the selection on the way
        ShowControls(node);
    }

    private void RemoveNode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FxNodeModel node })
        {
            var nodes = _target.Chain.Nodes;
            int i = nodes.IndexOf(node);
            if (i < 0) return;
            nodes.RemoveAt(i);
            if (ReferenceEquals(_selected, node))
            {
                var next = nodes.Count == 0 ? null : nodes[Math.Min(i, nodes.Count - 1)];
                NodeList.SelectedItem = next;
                if (next == null) ShowControls(null);
            }
        }
    }

    private void ChannelPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || ChannelPicker.SelectedIndex < 0) return;
        var t = _targets[ChannelPicker.SelectedIndex];
        if (!ReferenceEquals(t, _target))
        {
            _target.Channel?.NotifyFxChanged();
            LoadTarget(t);
        }
    }

    private void BypassAll_Click(object sender, RoutedEventArgs e)
    {
        _target.Chain.Bypassed = !_target.Chain.Bypassed;
        UpdateToggleButtons();
        Changed();
    }

    private void Invert_Click(object sender, RoutedEventArgs e)
    {
        _target.Chain.OutputInvert = !_target.Chain.OutputInvert;
        UpdateToggleButtons();
        Changed();
    }

    private void OutputPan_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncing) return;
        _target.Chain.OutputPan = (float)(e.NewValue / 100.0);
        UpdateOutputPanText();
        Changed();
    }

    private void OutputPan_RightTapped(object sender, RightTappedRoutedEventArgs e) => OutputPanSlider.Value = 0;

    private void UpdateOutputPanText()
    {
        int p = (int)Math.Round(_target.Chain.OutputPan * 100);
        OutputPanText.Text = p == 0 ? "Center" : p < 0 ? $"L {-p}" : $"R {p}";
    }

    private void UpdateToggleButtons()
    {
        StylePill(BypassAllButton, _target.Chain.Bypassed, AmberC);
        StylePill(InvertButton, _target.Chain.OutputInvert, LavenderC);
    }

    private static void StylePill(Button b, bool on, Color c)
    {
        b.Background = on ? new SolidColorBrush(Color.FromArgb(0x30, c.R, c.G, c.B)) : new SolidColorBrush(Colors.Transparent);
        b.BorderBrush = on ? new SolidColorBrush(c) : LavenderBorder;
        b.Foreground = on ? new SolidColorBrush(c) : TextLabel;
    }

    private void UpdateMeter()
    {
        var p = _target.Processor();
        float l = p?.PeakLeft ?? 0f, r = p?.PeakRight ?? 0f;
        OutputMeter.SetLevels(l, r);
        float peak = MathF.Max(l, r);
        MeterValueText.Text = peak > 3e-5f ? $"{20f * MathF.Log10(peak):0.0} dB" : "-∞ dB";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && GalleryOverlay.Visibility == Visibility.Visible)
        {
            CloseGallery();
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- controls

    private void ShowControls(FxNodeModel? node)
    {
        _selected = node;
        ControlsHost.Children.Clear();

        if (node == null)
        {
            NodeTitleText.Text = "NO EFFECTS YET";
            ControlsHost.Children.Add(Text("Use + ADD NODE to put an effect on this channel. Effects run top to bottom; drag them to change the order.", 12, TextDim, wrap: true));
            return;
        }

        var info = node.Info;
        NodeTitleText.Text = node.DisplayName.ToUpperInvariant();
        if (info == null || !info.Available)
        {
            ControlsHost.Children.Add(Text("This effect isn't built yet. It stays in the chain but leaves the sound alone.", 12, TextDim, wrap: true));
            return;
        }

        ControlsHost.Children.Add(Text(info.Description, 12, TextDim, wrap: true, margin: new Thickness(0, -4, 0, 10)));

        if (info.Type == FxCatalog.Vst)
            ControlsHost.Children.Add(BuildVstPanel(node));

        if (_target.Processor()?.FindNode(node) is NoiseSuppressionNode { IsLoaded: false } denoiser)
            ControlsHost.Children.Add(Text($"Not working: {denoiser.Error}", 12, TextDim, wrap: true, margin: new Thickness(0, 0, 0, 10)));

        if (info.Params.Length == 0)
        {
            ControlsHost.Children.Add(Text("No settings: this one is on or off.", 12, TextDim));
            return;
        }

        foreach (var level in new[] { FxLevel.Beginner, FxLevel.Intermediate, FxLevel.Advanced })
        {
            var defs = info.Params.Select((p, i) => (p, i)).Where(x => x.p.Level == level).ToList();
            if (defs.Count == 0) continue;
            ControlsHost.Children.Add(BuildLevel(node, level, defs));
        }
    }

    private UIElement BuildLevel(FxNodeModel node, FxLevel level, List<(FxParam p, int i)> defs)
    {
        var (name, sub, color) = level switch
        {
            FxLevel.Beginner => ("BEGINNER", "the essentials", GreenC),
            FxLevel.Intermediate => ("INTERMEDIATE", "more control", AmberC),
            _ => ("ADVANCED", "fine-tuning", LavenderC),
        };
        bool collapsed = _collapsed.Contains(level);

        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
        var chevron = new FontIcon { Glyph = collapsed ? "" : "", FontSize = 9, Foreground = TextLabel };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(chevron);
        head.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new TextBlock { Text = name, FontFamily = Mono, FontSize = 12.5, FontWeight = FontWeights.Bold, CharacterSpacing = 100, Foreground = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new TextBlock { Text = sub, FontSize = 13, Foreground = TextDim, VerticalAlignment = VerticalAlignment.Center });
        var headBtn = new Button
        {
            Content = head,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(headBtn);
        panel.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(0, 2, 0, 10) });

        var grid = new Grid { ColumnSpacing = 28, RowSpacing = 14, Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int k = 0; k < defs.Count; k++)
        {
            if (k % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cell = BuildParam(node, defs[k].p, defs[k].i);
            Grid.SetRow(cell, k / 2);
            Grid.SetColumn(cell, k % 2);
            grid.Children.Add(cell);
        }
        panel.Children.Add(grid);

        headBtn.Click += (_, _) =>
        {
            bool nowCollapsed = grid.Visibility == Visibility.Visible;
            grid.Visibility = nowCollapsed ? Visibility.Collapsed : Visibility.Visible;
            chevron.Glyph = nowCollapsed ? "" : "";
            if (nowCollapsed) _collapsed.Add(level); else _collapsed.Remove(level);
        };
        return panel;
    }

    private FrameworkElement BuildParam(FxNodeModel node, FxParam def, int index)
    {
        var cell = new StackPanel { Spacing = 4 };

        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        label.ColumnDefinitions.Add(new ColumnDefinition());
        label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        label.Children.Add(new TextBlock { Text = def.Name.ToUpperInvariant(), FontFamily = Mono, FontSize = 12.5, CharacterSpacing = 60, Foreground = TextLabel, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var info = new Border
        {
            Width = 16, Height = 16, CornerRadius = new CornerRadius(8),
            BorderBrush = ThemeService.Brush("RackOutlineBrush"), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "i", FontSize = 10.5, FontStyle = Windows.UI.Text.FontStyle.Italic, Foreground = TextLabel, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 0) },
        };
        ToolTipService.SetToolTip(info, def.Tip);
        Grid.SetColumn(info, 1);
        label.Children.Add(info);
        top.Children.Add(label);
        var value = new TextBlock { Text = def.Format(node.Values[index]), FontFamily = Mono, FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = TextBright, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(value, 1);
        top.Children.Add(value);
        cell.Children.Add(top);

        void Apply(float v)
        {
            node.Set(def.Key, v);
            value.Text = def.Format(node.Values[index]);
        }

        if (def.Unit == FxUnit.Toggle)
        {
            var sw = new ToggleSwitch { IsOn = node.Values[index] > 0.5f, OnContent = null, OffContent = null, MinWidth = 0, Margin = new Thickness(0, -4, 0, 0) };
            sw.Toggled += (_, _) => Apply(sw.IsOn ? 1f : 0f);
            cell.Children.Add(sw);
        }
        else if (def.Unit == FxUnit.Choice && def.Choices != null)
        {
            var row = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6, Margin = new Thickness(0, 2, 0, 0) };
            var buttons = new List<Button>();
            void Paint()
            {
                int cur = (int)MathF.Round(node.Values[index]);
                for (int b = 0; b < buttons.Count; b++)
                    StylePill(buttons[b], b == cur, GreenC);
            }
            for (int c = 0; c < def.Choices.Length; c++)
            {
                int choice = c;
                var b = new Button { Content = def.Choices[c].ToUpperInvariant(), Style = (Style)RootGrid.Resources["RackPillButton"] };
                b.Click += (_, _) => { Apply(choice); Paint(); };
                buttons.Add(b);
                row.Children.Add(b);
            }
            Paint();
            cell.Children.Add(row);
        }
        else
        {
            var slider = new Slider
            {
                Minimum = 0, Maximum = 1000, StepFrequency = 1,
                IsThumbToolTipEnabled = false,
                Value = ToSlider(def, node.Values[index]),
                // The thumb (larger on hover) reaches past the track's ends: room for it at 0 and 100 %
                Margin = new Thickness(6, 0, 6, 0),
            };
            ToolTipService.SetToolTip(slider, "Right-click or double-click to reset");
            slider.ValueChanged += (_, e) => Apply(FromSlider(def, e.NewValue));
            void ResetToDefault() => slider.Value = ToSlider(def, def.Default);
            slider.RightTapped += (_, _) => ResetToDefault();
            slider.DoubleTapped += (_, _) => ResetToDefault();
            cell.Children.Add(slider);
        }
        return cell;
    }

    private static double ToSlider(FxParam def, float v)
    {
        double t = def.LogScale && def.Min > 0
            ? Math.Log(v / def.Min) / Math.Log(def.Max / def.Min)
            : (v - def.Min) / (def.Max - def.Min);
        return Math.Clamp(t, 0, 1) * 1000;
    }

    private static float FromSlider(FxParam def, double s)
    {
        double t = s / 1000.0;
        return def.LogScale && def.Min > 0
            ? (float)(def.Min * Math.Pow(def.Max / def.Min, t))
            : (float)(def.Min + t * (def.Max - def.Min));
    }

    private UIElement BuildVstPanel(FxNodeModel node)
    {
        var row = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 0, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var vstNode = _target.Processor()?.FindNode(node) as VstNode;
        string status = node.Vst == null ? "No plugin chosen."
            : vstNode == null ? $"{node.Vst.Format} · {node.Vst.PluginPath}\nLoads when this channel is running."
            : vstNode.Host == null ? $"Could not load: {vstNode.Error}"
            : $"{node.Vst.Format} · {node.Vst.PluginPath}";
        row.Children.Add(Text(status, 11, TextDim, wrap: true));

        var open = new Button { Content = "PLUGIN WINDOW", Style = (Style)RootGrid.Resources["RackPillButton"], IsEnabled = vstNode?.Host != null, VerticalAlignment = VerticalAlignment.Top };
        open.Click += (_, _) =>
        {
            // Looked up again: the channel may have been restarted since
            if ((_target.Processor()?.FindNode(node) as VstNode)?.Host is { IsLoaded: true } host && node.Vst != null)
            {
                var editor = new VstEditorWindow(host, node.Vst);
                editor.Closed += (_, _) => Changed();
                editor.Activate();
            }
        };
        Grid.SetColumn(open, 1);
        row.Children.Add(open);
        return row;
    }

    private static TextBlock Text(string text, double size, Brush brush, bool wrap = false, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brush,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        Margin = margin ?? new Thickness(0),
    };

    // ---------------------------------------------------------------- gallery

    private void AddNode_Click(object sender, RoutedEventArgs e)
    {
        _pickingPlugin = false;
        GallerySearchBox.Text = string.Empty;
        BuildGallery();
        GalleryOverlay.Visibility = Visibility.Visible;
        GallerySearchBox.Focus(FocusState.Programmatic);
    }

    private void CloseGallery() => GalleryOverlay.Visibility = Visibility.Collapsed;

    private void GalleryOverlay_Tapped(object sender, TappedRoutedEventArgs e) => CloseGallery();

    private void GalleryCard_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void GallerySearch_TextChanged(object sender, TextChangedEventArgs e) => BuildGallery();

    private void GalleryBack_Click(object sender, RoutedEventArgs e)
    {
        _pickingPlugin = false;
        GallerySearchBox.Text = string.Empty;
        BuildGallery();
    }

    private void BuildGallery()
    {
        GalleryHost.Children.Clear();
        string q = GallerySearchBox.Text.Trim();
        GalleryTitleText.Text = _pickingPlugin ? "CHOOSE A PLUGIN" : "ADD DSP NODE";
        GalleryBackButton.Visibility = _pickingPlugin ? Visibility.Visible : Visibility.Collapsed;
        GallerySearchBox.PlaceholderText = _pickingPlugin ? "Search your plugins" : "Search effects (try reverb, telephone, robot)";

        if (_pickingPlugin)
        {
            BuildPluginPicker(q);
            return;
        }

        bool any = false;
        foreach (var category in FxCatalog.Categories)
        {
            var effects = FxCatalog.All.Where(fx => fx.Category == category && fx.Matches(q)).ToList();
            if (effects.Count == 0) continue;
            any = true;
            GalleryHost.Children.Add(CategoryText(category));
            GalleryHost.Children.Add(CardGrid(effects.Select(fx => Card(fx.Name, fx.Description, fx.Available ? null : "LATER",
                fx.Available ? () => OnEffectPicked(fx) : null))));
        }
        if (!any)
            GalleryHost.Children.Add(Text($"Nothing matches \"{q}\".", 12, TextDim, margin: new Thickness(2, 10, 0, 0)));
    }

    private void BuildPluginPicker(string q)
    {
        GalleryHost.Children.Add(Text("Plugins Leyline found on this PC. They run inside Leyline, so a plugin that crashes can take the app down with it.", 11.5, TextDim, wrap: true, margin: new Thickness(2, 0, 0, 6)));
        foreach (var p in _vm.DiscoveredVstPlugins.Where(p => string.IsNullOrWhiteSpace(q)
                     || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || p.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase)))
        {
            var plugin = p;
            GalleryHost.Children.Add(Card(p.Name, p.FilePath, p.Format, () => AddVst(plugin.Name, plugin.FilePath, plugin.Format)));
        }
        if (_vm.DiscoveredVstPlugins.Count == 0)
            GalleryHost.Children.Add(Text("No plugins found yet. Add a plugin folder under PLUGINS, or browse for one.", 12, TextDim, wrap: true, margin: new Thickness(2, 4, 0, 4)));
        GalleryHost.Children.Add(Card("Browse for a plugin file…", "Pick a .vst3 or VST2 .dll yourself.", null, BrowseVst));
    }

    private static TextBlock CategoryText(string category) => new()
    {
        Text = category.ToUpperInvariant(), FontFamily = Mono, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
        CharacterSpacing = 140, Foreground = TextDim, Margin = new Thickness(2, 10, 0, 2),
    };

    /// <summary>Cards two to a row.</summary>
    private static Grid CardGrid(IEnumerable<Border> cards)
    {
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        int i = 0;
        foreach (var card in cards)
        {
            if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            grid.Children.Add(card);
            i++;
        }
        return grid;
    }

    /// <summary>A card you can pick, or without <paramref name="onPick"/> one that isn't there to be used yet.</summary>
    private static Border Card(string title, string description, string? tag, Action? onPick)
    {
        var card = PlainCard(title, description, tag);
        if (onPick == null)
        {
            card.Opacity = 0.45;
            ToolTipService.SetToolTip(card, "Not built yet");
            return card;
        }
        card.PointerEntered += (_, _) => card.Background = CardBgHover;
        card.PointerExited += (_, _) => card.Background = CardBg;
        card.Tapped += (_, e) => { e.Handled = true; onPick(); };
        return card;
    }

    private static Border PlainCard(string title, string description, string? tag)
    {
        var stack = new StackPanel { Spacing = 4 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBright, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, tag == null ? 0 : 56, 0) });
        if (tag != null)
        {
            head.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                BorderBrush = LavenderBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Child = new TextBlock { Text = tag, FontFamily = Mono, FontSize = 10, FontWeight = FontWeights.Bold, CharacterSpacing = 80, Foreground = new SolidColorBrush(LavenderC) },
            });
        }
        stack.Children.Add(head);
        stack.Children.Add(new TextBlock { Text = description, FontSize = 12.5, Foreground = TextDim, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });

        return new Border
        {
            Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(11, 9, 11, 10), Child = stack, MinHeight = 62,
        };
    }

    private void OnEffectPicked(FxEffectInfo fx)
    {
        if (fx.Type == FxCatalog.Vst)
        {
            _pickingPlugin = true;
            GallerySearchBox.Text = string.Empty;
            BuildGallery();
            return;
        }
        AddNode(new FxNodeModel { Type = fx.Type });
    }

    private void BrowseVst()
    {
        string? path = Win32DialogService.ShowOpenFileDialog(
            _hwnd,
            "Select a 64-bit VST3 or VST2 plugin",
            "VST Plugins (*.vst3;*.dll)\0*.vst3;*.dll\0VST3 Plugins (*.vst3)\0*.vst3\0VST2 Plugins (*.dll)\0*.dll\0\0");
        if (string.IsNullOrWhiteSpace(path)) return;
        string format = System.IO.Path.GetExtension(path).Equals(".vst3", StringComparison.OrdinalIgnoreCase) ? "VST3" : "VST2";
        AddVst(System.IO.Path.GetFileNameWithoutExtension(path), path, format);
    }

    private void AddVst(string name, string path, string format)
    {
        var node = new FxNodeModel
        {
            Type = FxCatalog.Vst,
            Vst = new VstSlotModel { PluginName = name, PluginPath = path, Format = format, IsEnabled = true, WetMix = 1f },
        };
        AddNode(node);

        // The plugin loads when the chain picks the node up. If it failed, say so and take it back out.
        if (_target.Processor()?.FindNode(node) is VstNode { Host: null } failed)
        {
            _target.Chain.Nodes.Remove(node);
            Win32DialogService.ShowMessage(_hwnd, $"Could not load '{name}':\n{failed.Error}", "VST plugin",
                Win32DialogService.MB_OK | Win32DialogService.MB_ICONWARNING);
        }
    }

    private void AddNode(FxNodeModel node)
    {
        var nodes = _target.Chain.Nodes;
        int at = _selected == null ? nodes.Count : nodes.IndexOf(_selected) + 1;
        if (at <= 0 || at > nodes.Count) at = nodes.Count;
        nodes.Insert(at, node);
        CloseGallery();
        NodeList.SelectedItem = node;
        ShowControls(node);
    }
}
