using Leyline.Audio;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Leyline.Views;

/// <summary>
/// The STATS panel on every input and bus: loudness in LUFS (big: the last 3 seconds), its last five minutes as a
/// graph, and Input (the last 0.4 s), Peak, Last 10 min and Session, with Reset.
/// </summary>
public sealed partial class MainWindow
{
    private const double StatsGraphWidth = 280, StatsGraphHeight = 90;
    private const double StatsFloor = -60, StatsCeiling = 0;   // graph range in LUFS

    private Button StatsButton(string name, Func<LoudnessMeter?> meter)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Height = 24, MinHeight = 0, Padding = new Thickness(6, 0, 6, 0), CornerRadius = new CornerRadius(6),
            Background = Brush("BgPillBrush"), BorderBrush = new SolidColorBrush(MixerButtonBorder), BorderThickness = new Thickness(1),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "", FontSize = 11, Foreground = Brush("TextSecondaryBrush") },
                    new TextBlock { Text = "STATS", FontSize = 10, FontWeight = FontWeights.SemiBold, CharacterSpacing = 140, Foreground = Brush("TextSecondaryBrush") }
                }
            }
        };
        ToolTipService.SetToolTip(button, $"Loudness of {name} (LUFS)");
        AutomationName(button, $"{name} loudness stats");
        button.Click += (_, _) =>
        {
            if (meter() is { } m)
                ShowStats(button, name, m);
        };
        return button;
    }

    private void ShowStats(FrameworkElement anchor, string name, LoudnessMeter meter)
    {
        var big = new TextBlock { FontSize = 40, FontWeight = FontWeights.Bold, Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Bottom };
        var unit = new TextBlock { Text = "LUFS", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextMutedBrush"), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6, 0, 0, 8) };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = name.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.Bold, CharacterSpacing = 60,
            Foreground = Brush("TextPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis
        });
        var tag = Caps("STATS", "TextMutedBrush", bold: true);
        Grid.SetColumn(tag, 1);
        header.Children.Add(tag);

        // Graph: grid lines every 12 LU, the last five minutes of short-term loudness
        var canvas = new Canvas { Width = StatsGraphWidth, Height = StatsGraphHeight };
        foreach (double level in new[] { -12.0, -24.0, -36.0, -48.0 })
        {
            double y = GraphY(level);
            canvas.Children.Add(new Line
            {
                X1 = 0, X2 = StatsGraphWidth, Y1 = y, Y2 = y, StrokeThickness = 1,
                Stroke = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF))
            });
            var label = new TextBlock { Text = level.ToString("0"), FontSize = 9, Foreground = Brush("TextMutedBrush") };
            Canvas.SetLeft(label, 2);
            Canvas.SetTop(label, y - 12);
            canvas.Children.Add(label);
        }
        var fill = new Polygon { Fill = new SolidColorBrush(Color.FromArgb(0x40, MixerGreen.R, MixerGreen.G, MixerGreen.B)) };
        var line = new Polyline { Stroke = new SolidColorBrush(MixerGreen), StrokeThickness = 1.5 };
        canvas.Children.Add(fill);
        canvas.Children.Add(line);
        var graph = new Border
        {
            Background = Brush("BgPillBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(0, 4, 0, 4),
            Child = canvas
        };
        var axis = new Grid();
        axis.Children.Add(new TextBlock { Text = "5 min ago", FontSize = 9.5, Foreground = Brush("TextMutedBrush") });
        axis.Children.Add(new TextBlock { Text = "now", FontSize = 9.5, Foreground = Brush("TextMutedBrush"), HorizontalAlignment = HorizontalAlignment.Right });

        var input = StatValue();
        var peak = StatValue();
        var tenMin = StatValue();
        var session = StatValue();
        var rows = new StackPanel { Spacing = 6 };
        rows.Children.Add(StatRow("Input", "Loudness right now (last 0.4 s)", input));
        rows.Children.Add(StatRow("Peak", "Loudest sample since reset", peak));
        rows.Children.Add(StatRow("Last 10 min", "Average loudness of the last 10 minutes", tenMin));
        rows.Children.Add(StatRow("Session", "Average loudness since reset", session));

        var reset = new Button { Content = "Reset", HorizontalAlignment = HorizontalAlignment.Stretch, Style = Style("MatBtn") };
        ToolTipService.SetToolTip(reset, "Start Peak, Last 10 min, Session and the graph again");

        var panel = new StackPanel
        {
            Width = StatsGraphWidth + 8, Spacing = 10,
            Children =
            {
                header,
                new StackPanel { Orientation = Orientation.Horizontal, Children = { big, unit } },
                new StackPanel { Spacing = 3, Children = { graph, axis } },
                rows,
                reset
            }
        };

        void Refresh()
        {
            var r = meter.Snapshot();
            big.Text = Lufs(r.ShortTerm);
            input.Text = Lufs(r.Momentary);
            peak.Text = double.IsNegativeInfinity(r.PeakDb) ? "–" : $"{r.PeakDb:0.0} dB";
            peak.Foreground = r.PeakDb > -1 ? new SolidColorBrush(MixerRed) : Brush("TextPrimaryBrush");
            tenMin.Text = Lufs(r.LastTenMinutes);
            session.Text = Lufs(r.Session);
            DrawHistory(r.History, line, fill);
        }
        reset.Click += (_, _) => { meter.Reset(); Refresh(); };

        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.RightEdgeAlignedTop };
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(100);
        timer.Tick += (_, _) => Refresh();
        flyout.Opened += (_, _) => timer.Start();
        flyout.Closed += (_, _) => timer.Stop();
        Refresh();
        flyout.ShowAt(anchor);
    }

    private static double GraphY(double lufs)
    {
        double v = double.IsNegativeInfinity(lufs) ? StatsFloor : Math.Clamp(lufs, StatsFloor, StatsCeiling);
        return (StatsCeiling - v) / (StatsCeiling - StatsFloor) * StatsGraphHeight;
    }

    private static void DrawHistory(float[] history, Polyline line, Polygon fill)
    {
        var points = new PointCollection();
        var area = new PointCollection();
        double step = StatsGraphWidth / (LoudnessMeter.HistorySeconds - 1);
        // Newest at the right edge
        double x0 = StatsGraphWidth - (history.Length - 1) * step;
        for (int i = 0; i < history.Length; i++)
            points.Add(new Point(x0 + i * step, GraphY(history[i])));
        if (history.Length > 0)
        {
            area.Add(new Point(x0, StatsGraphHeight));
            foreach (var p in points)
                area.Add(p);
            area.Add(new Point(StatsGraphWidth, StatsGraphHeight));
        }
        line.Points = points;
        fill.Points = area;
    }

    private static string Lufs(double value) => double.IsNegativeInfinity(value) || value < -70 ? "–" : value.ToString("0.0");

    private static TextBlock StatValue() => new()
    {
        FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush"),
        HorizontalAlignment = HorizontalAlignment.Right, FontFamily = new FontFamily("Consolas")
    };

    private static Grid StatRow(string label, string tip, TextBlock value)
    {
        var row = new Grid();
        var text = new TextBlock { Text = label, FontSize = 12.5, Foreground = Brush("TextSecondaryBrush") };
        ToolTipService.SetToolTip(text, tip);
        row.Children.Add(text);
        row.Children.Add(value);
        return row;
    }
}
