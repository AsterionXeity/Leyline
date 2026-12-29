using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Leyline.Audio.Fx;
using Leyline.Models;

namespace Leyline.Views;

/// <summary>
/// The effects page's plugin lists, in the rack's style: what comes with Leyline (with presets for every channel), the
/// plugins it found on this PC, instruments, and the ones it blocked because they crashed.
/// </summary>
public sealed partial class FxRackView
{
    private static readonly (string Name, string Key)[] Presets =
        [("BROADCAST", "broadcast"), ("WARM MIC", "warmmic"), ("GAMING", "gaming"), ("MUSIC EQ", "music"), ("RESET ALL", "reset")];

    private bool _pluginsShown;
    private bool _pluginsQueued;

    public void ShowPlugins(bool show)
    {
        _pluginsShown = show;
        CloseGallery();
        RackBody.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        PluginsBody.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ChannelPicker.Visibility = RackBody.Visibility;
        BypassAllButton.Visibility = RackBody.Visibility;
        ScanButton.Visibility = PluginsBody.Visibility;
        PluginsButton.Content = show ? "EFFECTS RACK" : "PLUGINS";
        ToolTipService.SetToolTip(PluginsButton, show ? "Back to the channel's effects" : "Your plugins, blocked plugins and presets");
        UpdateTitle();
        if (!show)
        {
            AllowAllButton.Visibility = Visibility.Collapsed;
            return;
        }
        if (PluginTabs.SelectedItem == null)
            PluginTabs.SelectedIndex = 0;   // builds the list
        else
            BuildPlugins();
    }

    private void Plugins_Click(object sender, RoutedEventArgs e) => ShowPlugins(!_pluginsShown);

    private void Scan_Click(object sender, RoutedEventArgs e) => _vm.RescanVstCommand.Execute(null);

    private void AddFolder_Click(object sender, RoutedEventArgs e) => AddFolderRequested?.Invoke();

    private void AllowAll_Click(object sender, RoutedEventArgs e)
    {
        _vm.UnblockAllPluginsCommand.Execute(null);
        BuildPlugins();
    }

    private void PluginTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_pluginsShown)
            return;
        BuildPlugins();
        PluginsScroller.ChangeView(null, 0, null, true);
    }

    /// <summary>A scan empties and fills the lists one plugin at a time: build them once, when it is done.</summary>
    private void WatchPlugins()
    {
        NotifyCollectionChangedEventHandler changed = (_, _) =>
        {
            if (_pluginsQueued)
                return;
            _pluginsQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _pluginsQueued = false;
                if (_running && _pluginsShown)
                    BuildPlugins();
            });
        };
        _vm.ScannedEffectPlugins.CollectionChanged += changed;
        _vm.VirtualInstrumentPlugins.CollectionChanged += changed;
        _vm.BrokenPlugins.CollectionChanged += changed;
    }

    private void BuildPlugins()
    {
        // The plugin host itself isn't an effect
        var builtIn = FxCatalog.All.Where(fx => fx.Available && fx.Type != FxCatalog.Vst).ToList();
        BuiltInCount.Text = builtIn.Count.ToString();
        YoursCount.Text = _vm.ScannedEffectPlugins.Count.ToString();
        InstrumentsCount.Text = _vm.VirtualInstrumentPlugins.Count.ToString();
        BlockedCount.Text = _vm.BrokenPlugins.Count.ToString();

        string tab = (PluginTabs.SelectedItem as FrameworkElement)?.Tag as string ?? "BuiltIn";
        var list = tab switch { "Instruments" => _vm.VirtualInstrumentPlugins, "Blocked" => _vm.BrokenPlugins, _ => null };
        AllowAllButton.Visibility = list is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        PluginsHost.Children.Clear();

        if (tab == "BuiltIn")
        {
            PluginsTitleText.Text = "BUILT-IN EFFECTS";
            Say("They come with Leyline and work on every channel and on the Personal and Stream masters. Add them in the effects rack.");
            PluginsHost.Children.Add(CategoryText("Presets for every channel"));
            Say("A preset replaces the built-in effects on all your channels at once. Your own plugins stay.");
            var presets = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6, Margin = new Thickness(0, 2, 0, 8) };
            foreach (var (name, key) in Presets)
            {
                var button = PillButton(name);
                button.Click += (_, _) => ApplyPreset(key);
                presets.Children.Add(button);
            }
            PluginsHost.Children.Add(presets);
            foreach (var category in FxCatalog.Categories)
            {
                var effects = builtIn.Where(fx => fx.Category == category).ToList();
                if (effects.Count == 0)
                    continue;
                PluginsHost.Children.Add(CategoryText(category));
                PluginsHost.Children.Add(CardGrid(effects.Select(fx => PlainCard(fx.Name, fx.Description, null))));
            }
        }
        else if (list == null)
        {
            PluginsTitleText.Text = "YOUR PLUGINS";
            Say("VST effects Leyline found on this PC. Add them in the effects rack, under Plugins.");
            foreach (var plugin in _vm.ScannedEffectPlugins)
                PluginsHost.Children.Add(PlainCard(plugin.Name, plugin.FilePath, plugin.Format));
            if (_vm.ScannedEffectPlugins.Count == 0)
                Say("None found yet. Add the folder they are in, or scan again after you install one.");
        }
        else
        {
            bool instruments = tab == "Instruments";
            PluginsTitleText.Text = instruments ? "INSTRUMENTS" : "BLOCKED PLUGINS";
            Say(instruments
                ? "These make sound instead of changing it, so Leyline leaves them out of the effects rack. Allow one to use it anyway."
                : "These crashed while Leyline checked them. Plugins run inside Leyline, so one that crashes can take the app down with it.");
            foreach (var plugin in list)
                PluginsHost.Children.Add(BlockedCard(plugin));
            if (list.Count == 0)
                Say(instruments ? "None found." : "None. Every plugin Leyline checked is fine.");
        }

        void Say(string text) => PluginsHost.Children.Add(Text(text, 12, TextDim, wrap: true, margin: new Thickness(2, 0, 0, 6)));
    }

    /// <summary>A plugin that is only used if you allow it.</summary>
    private Border BlockedCard(VstPluginInfo plugin)
    {
        var card = PlainCard(plugin.Name, plugin.FilePath, null);
        var text = (UIElement)card.Child;
        card.Child = null;
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(text);
        var button = PillButton("");
        button.VerticalAlignment = VerticalAlignment.Center;
        void Paint()
        {
            button.Content = plugin.IsUserAllowedOverride ? "ALLOWED" : "ALLOW";
            ToolTipService.SetToolTip(button, plugin.IsUserAllowedOverride ? "Block it again" : "Use it in the effects rack anyway");
            StylePill(button, plugin.IsUserAllowedOverride, GreenC);
        }
        button.Click += (_, _) =>
        {
            _vm.ToggleAllowBlockedPluginCommand.Execute(plugin);
            Paint();
        };
        Paint();
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        card.Child = row;
        return card;
    }

    private Button PillButton(string text) => new() { Content = text, Style = (Style)RootGrid.Resources["RackPillButton"] };

    private void ApplyPreset(string key)
    {
        foreach (var channel in _vm.Channels)
        {
            channel.Fx.ApplyPreset(key);
            channel.NotifyFxChanged();
        }
        UpdateToggleButtons();   // a preset turns the bypass off
        _vm.SaveConfig();
        _vm.StatusBannerText = key == "reset"
            ? "Removed the built-in effects from every channel."
            : "Applied the preset to every channel.";
    }
}
