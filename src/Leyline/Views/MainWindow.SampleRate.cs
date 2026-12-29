using Leyline.Audio;
using Leyline.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Leyline.Views;

/// <summary>Settings, Audio devices: the sample rate (kHz) of each device you listen on.</summary>
public sealed partial class MainWindow
{
    private int _rateFill;   // a newer fill makes the lookups of an older one worthless

    private async void FillPlaybackRates()
    {
        int fill = ++_rateFill;
        PlaybackRateHost.Children.Clear();
        var devices = new List<(string Id, string Name)>();
        if (_vm.SelectedMonitorDevice is { IsNone: false } main)
            devices.Add((main.Id, main.Name));
        devices.AddRange(_vm.MixBuses.Where(m => m.IsDeviceMix && !string.IsNullOrWhiteSpace(m.OutputDeviceId))
            .Select(m => (m.OutputDeviceId, _vm.ListenDevices.FirstOrDefault(d => d.Id == m.OutputDeviceId)?.Name ?? m.Name)));
        if (devices.Count == 0)
        {
            PlaybackRateHost.Children.Add(Text("Pick a device to listen on first.", 12.5, "TextMutedBrush"));
            return;
        }
        foreach (var (id, name) in devices.DistinctBy(d => d.Id))
        {
            var state = await Task.Run(() => DeviceSampleRate.Read(id));
            if (fill != _rateFill)
                return;
            PlaybackRateHost.Children.Add(RateRow(id, name, state));
        }
    }

    private FrameworkElement RateRow(string deviceId, string name, DeviceSampleRate.State? state)
    {
        var note = Text("", 12, "TextMutedBrush");
        note.TextWrapping = TextWrapping.Wrap;
        note.Visibility = Visibility.Collapsed;
        void Say(string text)
        {
            note.Text = text;
            note.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        var row = new Grid { ColumnSpacing = 14 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 2,
            Children = { Text(name, 13.5, "TextPrimaryBrush", semiBold: true), note }
        });
        if (state == null)
        {
            Say("Windows doesn't say what rate it runs at. It may be unplugged.");
            return row;
        }

        var picker = new FlowDeviceBox { MinWidth = 130, VerticalAlignment = VerticalAlignment.Center };
        AutomationName(picker, $"Sample rate of {name}");
        foreach (int rate in state.Supported)
            picker.Items.Add(new ComboBoxItem { Content = $"{MainViewModel.RateKhz(rate)} kHz", Tag = rate });
        int current = state.Current;
        void Show(int rate) => picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == rate);
        Show(current);
        if (state.Problem != null)
            Say(state.Problem);
        else if (state.Supported.Count == 1)
            Say("This is the only rate it offers.");

        picker.SelectionChanged += async (_, _) =>
        {
            if (picker.SelectedItem is not ComboBoxItem { Tag: int wanted } || wanted == current)
                return;
            picker.IsEnabled = false;
            Say("Changing…");
            bool changed = false;
            string? error;
            try { (changed, error) = await _vm.SetDeviceRateAsync(deviceId, wanted); }
            catch (Exception ex) { error = ex.Message; }
            if (changed)
                current = wanted;
            else
                Show(current);
            Say($"{(changed ? "Now running" : "Still")} at {MainViewModel.RateKhz(current)} kHz. {error}".Trim());
            picker.IsEnabled = true;
        };
        Grid.SetColumn(picker, 1);
        row.Children.Add(picker);
        return row;
    }
}
