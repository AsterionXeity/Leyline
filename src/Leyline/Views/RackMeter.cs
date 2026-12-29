using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Leyline.Services;

namespace Leyline.Views;

/// <summary>
/// The effects rack's tall L/R output meter with a dB scale (0 to -60). The top 20 dB take the upper half, where
/// speech and music live, and -20 to -60 share the lower half. Feed it linear peaks with <see cref="SetLevels"/>.
/// </summary>
public sealed class RackMeter : Grid
{
    private static readonly float[] Marks = [0f, -3f, -6f, -12f, -20f, -30f, -40f, -50f, -60f];

    private Brush? _green, _amber, _red;
    private readonly Canvas _scale = new() { Width = 26 };
    private readonly Border _trackL, _trackR;
    private readonly Rectangle _fillL = new() { VerticalAlignment = VerticalAlignment.Bottom, RadiusX = 1, RadiusY = 1 };
    private readonly Rectangle _fillR = new() { VerticalAlignment = VerticalAlignment.Bottom, RadiusX = 1, RadiusY = 1 };
    private readonly TextBlock[] _markText;
    private readonly TextBlock _nameL = Label("L", 1), _nameR = Label("R", 3);
    private float _shownL, _shownR;

    public RackMeter()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _trackL = MakeTrack(_fillL);
        _trackR = MakeTrack(_fillR);
        SetColumn(_scale, 0);
        SetColumn(_trackL, 1);
        SetColumn(_trackR, 3);
        Children.Add(_scale);
        Children.Add(_trackL);
        Children.Add(_trackR);
        Children.Add(_nameL);
        Children.Add(_nameR);

        _markText = new TextBlock[Marks.Length];
        for (int i = 0; i < Marks.Length; i++)
        {
            _markText[i] = new TextBlock
            {
                Text = Marks[i] == 0f ? "0" : Marks[i].ToString("0"),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 9,
            };
            _scale.Children.Add(_markText[i]);
        }

        ApplyTheme();
        SizeChanged += (_, _) => Relayout();
    }

    /// <summary>Takes the colours of Leyline's current theme.</summary>
    public void ApplyTheme()
    {
        _green = ThemeService.Brush("RackGreenBrush");
        _amber = ThemeService.Brush("RackAmberBrush");
        _red = ThemeService.Brush("RackRedBrush");
        foreach (var track in new[] { _trackL, _trackR })
        {
            track.Background = ThemeService.Brush("RackCardBrush");
            track.BorderBrush = ThemeService.Brush("RackCardBorderBrush");
        }
        foreach (var mark in _markText)
            mark.Foreground = ThemeService.Brush("RackFaintBrush");
        _nameL.Foreground = _nameR.Foreground = ThemeService.Brush("RackLabelBrush");
        Update();
    }

    private static Border MakeTrack(Rectangle fill)
    {
        var g = new Grid();
        g.Children.Add(fill);
        return new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(1),
            Child = g,
        };
    }

    private static TextBlock Label(string text, int column)
    {
        var t = new TextBlock
        {
            Text = text,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        };
        SetColumn(t, column);
        SetRow(t, 1);
        return t;
    }

    /// <summary>0 at the bottom (-60 dB or less) to 1 at the top (0 dB).</summary>
    public static double Fraction(float db)
    {
        if (db >= 0f) return 1.0;
        if (db >= -20f) return 0.5 + (db + 20f) / 40.0;
        if (db >= -60f) return 0.5 * (db + 60f) / 40.0;
        return 0.0;
    }

    private void Relayout()
    {
        double h = _trackL.ActualHeight;
        if (h <= 0) return;
        double inner = h - 4;
        for (int i = 0; i < Marks.Length; i++)
        {
            double y = 2 + inner * (1 - Fraction(Marks[i])) - 6;
            Canvas.SetTop(_markText[i], Math.Clamp(y, -2, Math.Max(-2, h - 10)));
            Canvas.SetLeft(_markText[i], 0);
        }
        Update();
    }

    /// <summary>Linear peaks (1.0 = 0 dBFS). Falls back slowly so short peaks stay visible.</summary>
    public void SetLevels(float left, float right)
    {
        _shownL = Math.Max(left, _shownL * 0.82f);
        _shownR = Math.Max(right, _shownR * 0.82f);
        Update();
    }

    private void Update()
    {
        Fill(_fillL, _trackL, _shownL);
        Fill(_fillR, _trackR, _shownR);
    }

    private void Fill(Rectangle fill, Border track, float peak)
    {
        double inner = Math.Max(0, track.ActualHeight - 4);
        float db = peak > 1e-6f ? 20f * MathF.Log10(peak) : -120f;
        fill.Height = inner * Fraction(db);
        fill.Fill = db > -1f ? _red : db > -6f ? _amber : _green;
    }
}
