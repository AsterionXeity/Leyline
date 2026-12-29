using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Leyline.Views;

/// <summary>
/// A channel fader with its meter beside it: the track fills up to the knob (the volume, up to +12 dB), and a left/right
/// meter next to it shows how loud the sound is after the fader, with a peak hold. Beside the scale a readout follows the
/// peak and shows its dB, and a light above the meter turns red when the sound reaches full scale (clipping). The knob
/// shows its own dB value only while you point at it or drag it. Drag (or scroll) to set the volume; double-click goes
/// back to 0 dB.
/// </summary>
public sealed class FaderMeter : Grid
{
    private const double MinDb = -60;
    // The meter runs inside the fader's track, under the knob: a thin line with the left and right bars on it
    private const double TrackWidth = 2;
    private const double KnobWidth = 16;
    private const double KnobHeight = 24;
    private const double LabelWidth = 28;
    private const double MeterWidth = 5;
    private const double MeterSpacing = 2;
    private const double MetersWidth = MeterWidth * 2 + MeterSpacing;
    private const double ScaleGap = 10;
    private const double TrackCenter = LabelWidth + KnobWidth / 2;
    private const double MeterX = TrackCenter - MetersWidth / 2;
    private const double ScaleX = LabelWidth + KnobWidth + ScaleGap;
    private const double Inset = KnobHeight / 2;
    private const double ClipHeight = 5;
    private const double ClipSpace = 12;           // room above the scale for the clip light
    private const double ReadoutX = ScaleX + 22;    // the live peak readout, right of the scale
    private const double ReadoutWidth = 30;
    private static readonly TimeSpan ClipHold = TimeSpan.FromSeconds(1.5);

    private static readonly Color TrackColor = Color.FromArgb(255, 0x3A, 0x40, 0x3D);
    private static readonly Color MeterColor = Color.FromArgb(255, 0x3D, 0xDC, 0x97);
    private static readonly Color HotColor = Color.FromArgb(255, 0xF2, 0xC1, 0x4E);

    private readonly Canvas _canvas = new();
    private readonly Border _track = new() { Width = TrackWidth, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(TrackColor) };
    private static readonly SolidColorBrush MeterBrush = new(MeterColor);
    private static readonly SolidColorBrush HotBrush = new(HotColor);
    private static readonly SolidColorBrush ClipBrush = new(Color.FromArgb(255, 0xF2, 0x5C, 0x5C));
    private static readonly SolidColorBrush WhiteBrush = new(Colors.White);
    private readonly Meter[] _meters = [new(), new()];
    private readonly Border _knob = new()
    {
        Width = KnobWidth, Height = KnobHeight, CornerRadius = new CornerRadius(6),
        Background = new SolidColorBrush(Colors.White),
        BorderBrush = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)), BorderThickness = new Thickness(1)
    };
    private readonly TextBlock _valueText = new() { FontSize = 10.5, Width = LabelWidth - 4, TextAlignment = TextAlignment.Right };
    private readonly List<(double Db, TextBlock Text)> _marks = new();
    private readonly TextBlock _readout = new() { FontSize = 10, Width = ReadoutWidth, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Visibility = Visibility.Collapsed };
    private readonly TranslateTransform _readoutMove = new();
    private readonly Border _clip = new()
    {
        Width = MetersWidth + 4, Height = ClipHeight, CornerRadius = new CornerRadius(2),
        Background = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x22, 0x24))
    };
    private static readonly SolidColorBrush ClipOffBrush = new(Color.FromArgb(255, 0x3A, 0x22, 0x24));
    private int _shownReadout = int.MinValue;
    private Brush? _shownReadoutBrush;
    private readonly Brush _readoutBrush = Leyline.Services.ThemeService.CurrentIsLightMode
        ? Leyline.Services.ThemeService.Brush("TextPrimaryBrush") ?? WhiteBrush : WhiteBrush;
    private DateTime _clipAt = DateTime.MinValue;
    private bool _clipShown;
    private bool _pointerOver;

    private double _gain = 1;
    private bool _dragging;

    /// <summary>One side of the meter: its background, the bar, and the peak hold line.</summary>
    private sealed class Meter
    {
        public readonly Border Back = new() { Width = MeterWidth, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Color.FromArgb(255, 0x1A, 0x22, 0x1F)), Opacity = 0.6 };
        // The bar and peak line move by transforms only, so a meter update needs no layout pass
        public readonly ScaleTransform BarScale = new() { ScaleY = 0 };
        public readonly TranslateTransform PeakMove = new();
        public readonly Border Bar = new() { Width = MeterWidth, CornerRadius = new CornerRadius(2), Background = MeterBrush, RenderTransformOrigin = new Windows.Foundation.Point(0.5, 1) };
        public readonly Border Peak = new() { Width = MeterWidth, Height = 2, Background = WhiteBrush, Opacity = 0.85, Visibility = Visibility.Collapsed };
        public double ShownScale = -1;
        public double ShownPeakY = double.NaN;
        public Brush? ShownBrush;
        public Brush? ShownPeakBrush;
        public double Level;
        public double PeakDb = MinDb;
        public DateTime PeakAt;
        public DateTime PeakLastFall;
    }

    public FaderMeter(double maxDb = Leyline.Models.VolumeLimits.MaxDb)
    {
        MaxDb = maxDb;
        Background = new SolidColorBrush(Colors.Transparent);   // the whole area takes the pointer
        Width = ReadoutX + ReadoutWidth;
        Children.Add(_canvas);
        foreach (var meter in _meters)
            _canvas.Children.Add(meter.Back);
        _canvas.Children.Add(_track);
        foreach (var meter in _meters)
        {
            _canvas.Children.Add(meter.Bar);
            _canvas.Children.Add(meter.Peak);
        }
        _canvas.Children.Add(_valueText);
        _canvas.Children.Add(_knob);
        _canvas.Children.Add(_clip);
        _readout.RenderTransform = _readoutMove;
        _canvas.Children.Add(_readout);
        ToolTipService.SetToolTip(_clip, "Turns red when the sound reaches full scale (clipping)");
        _valueText.Visibility = Visibility.Collapsed;

        foreach (double db in maxDb >= 12 ? new double[] { 12, 6, 0, -6, -20, -40, -60 } : [0, -6, -12, -20, -40, -60])
        {
            var text = new TextBlock { Text = db > 0 ? $"+{db:0}" : $"{db:0}", FontSize = 9.5, Opacity = 0.55 };
            _marks.Add((db, text));
            _canvas.Children.Add(text);
        }

        if (Leyline.Services.ThemeService.Brush("TextMutedBrush") is { } mutedBrush)
        {
            _valueText.Foreground = mutedBrush;
            foreach (var (_, text) in _marks)
                text.Foreground = mutedBrush;
        }

        SizeChanged += (_, _) => Arrange();
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += (_, e) => { _dragging = false; ReleasePointerCapture(e.Pointer); ShowValue(); };
        PointerCaptureLost += (_, _) => { _dragging = false; ShowValue(); };
        PointerEntered += (_, _) => { _pointerOver = true; ShowValue(); };
        PointerExited += (_, _) => { _pointerOver = false; ShowValue(); };
        PointerWheelChanged += OnWheel;
        DoubleTapped += (_, _) => SetFromUser(1);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    }

    /// <summary>True while the person drags the knob (don't move it from code then).</summary>
    public bool IsDragging => _dragging;

    /// <summary>The highest setting in dB (0: unity is the top).</summary>
    public double MaxDb { get; }

    /// <summary>The volume as a gain (1 = 0 dB, 0 = off).</summary>
    public double Value
    {
        get => _gain;
        set
        {
            double gain = Math.Clamp(value, 0, DbToGain(MaxDb));
            if (gain == _gain)
                return;
            // The meter shows the level after the fader: move the bar and the held peak with it now,
            // instead of waiting for the next level and for the peak to fall
            double oldGain = _gain;
            _gain = gain;
            foreach (var meter in _meters)
            {
                if (oldGain > 0.001)
                    meter.Level = Math.Clamp(meter.Level / oldGain * gain, 0, DbToGain(MaxDb));
                else
                    meter.Level = 0;
                if (meter.PeakDb > MinDb)
                    meter.PeakDb = gain <= 0.001 || oldGain <= 0.001
                        ? MinDb
                        : Math.Max(MinDb, meter.PeakDb + GainToDb(gain) - GainToDb(oldGain));
                meter.PeakAt = DateTime.UtcNow;
            }
            Arrange();
        }
    }

    /// <summary>Raised when the person moves the fader (not when Value is set from code).</summary>
    public event Action<double>? ValueChanged;

    /// <summary>The level coming in (peak, 0..1), the same on both sides. The meter shows it after the fader.</summary>
    public void SetLevel(float peak) => SetLevel(peak, peak);

    /// <summary>The left and right levels coming in (peak, 0..1). The meter shows them after the fader, as a mixer does.</summary>
    public void SetLevel(float left, float right)
    {
        Feed(_meters[0], left);
        Feed(_meters[1], right);
        ArrangeMeters();
    }

    private void Feed(Meter meter, float peak)
    {
        // The engine already smooths its levels, so show them as they come: no second fall-off here
        meter.Level = Math.Max(0, peak) * _gain;
        if (meter.Level >= 0.999)
            _clipAt = DateTime.UtcNow;   // full scale: the clip light holds a moment
        double db = GainToDb(meter.Level);
        var now = DateTime.UtcNow;
        if (db >= meter.PeakDb)
        {
            meter.PeakDb = db;
            meter.PeakAt = now;
        }
        else if (now - meter.PeakAt > TimeSpan.FromMilliseconds(400))
        {
            // After a short hold the peak line falls quickly (about 30 dB a second) until it meets the level
            meter.PeakDb = Math.Max(db, meter.PeakDb - 30 * (now - meter.PeakLastFall).TotalSeconds);
        }
        meter.PeakLastFall = now;
    }

    // ---- Scale -----------------------------------------------------------------------------------------------

    private static double DbToGain(double db) => db <= MinDb ? 0 : Math.Pow(10, db / 20);
    private static double GainToDb(double gain) => gain <= 0.001 ? MinDb : Math.Max(MinDb, 20 * Math.Log10(gain));

    /// <summary>Where a dB value sits, from the bottom (0) to the top (1): more room near 0 dB, where you set levels.</summary>
    private double Position(double db)
    {
        var points = MaxDb >= 12
            ? new (double Db, double At)[] { (-60, 0), (-40, 0.2), (-20, 0.45), (-6, 0.68), (0, 0.8), (6, 0.9), (12, 1) }
            : [(-60, 0), (-40, 0.22), (-20, 0.5), (-12, 0.66), (-6, 0.82), (0, 1)];
        db = Math.Clamp(db, MinDb, MaxDb);
        for (int i = 1; i < points.Length; i++)
        {
            if (db <= points[i].Db)
            {
                var (d0, a0) = points[i - 1];
                var (d1, a1) = points[i];
                return a0 + (db - d0) / (d1 - d0) * (a1 - a0);
            }
        }
        return 1;
    }

    private double DbAt(double position)
    {
        position = Math.Clamp(position, 0, 1);
        double low = MinDb, high = MaxDb;
        for (int i = 0; i < 30; i++)
        {
            double mid = (low + high) / 2;
            if (Position(mid) < position) low = mid; else high = mid;
        }
        return (low + high) / 2;
    }

    // ---- Layout ------------------------------------------------------------------------------------------------

    private double Top => Inset + ClipSpace;
    private double Bottom => Math.Max(Top + 1, ActualHeight - Inset);
    private double Y(double db) => Bottom - Position(db) * (Bottom - Top);

    private void Arrange()
    {
        if (ActualHeight <= 0)
            return;
        double trackX = TrackCenter - TrackWidth / 2;

        // A thin line from the top of the scale to the bottom; the meter bars light up on it
        _track.Height = Bottom - Top;
        Canvas.SetLeft(_track, trackX);
        Canvas.SetTop(_track, Top);

        double knobY = Y(GainToDb(_gain));

        for (int i = 0; i < _meters.Length; i++)
        {
            var meter = _meters[i];
            double x = MeterX + i * (MeterWidth + MeterSpacing);
            meter.Back.Height = Bottom - Top;
            Canvas.SetLeft(meter.Back, x);
            Canvas.SetTop(meter.Back, Top);

            meter.Bar.Height = Bottom - Top;
            meter.Bar.RenderTransform = meter.BarScale;
            Canvas.SetLeft(meter.Bar, x);
            Canvas.SetTop(meter.Bar, Top);

            meter.Peak.RenderTransform = meter.PeakMove;
            Canvas.SetLeft(meter.Peak, x);
            Canvas.SetTop(meter.Peak, 0);
            meter.ShownScale = -1;
            meter.ShownPeakY = double.NaN;
        }
        ArrangeMeters();

        Canvas.SetLeft(_clip, MeterX - 2);
        Canvas.SetTop(_clip, 2);
        Canvas.SetLeft(_readout, ReadoutX);
        Canvas.SetTop(_readout, 0);
        _shownReadout = int.MinValue;

        Canvas.SetLeft(_knob, LabelWidth);
        Canvas.SetTop(_knob, knobY - KnobHeight / 2);

        double db = GainToDb(_gain);
        _valueText.Text = _gain <= 0.001 ? "-∞ –" : db > 0.05 ? $"+{Math.Round(db):0} –" : $"{Math.Round(db):0} –";
        Canvas.SetLeft(_valueText, 0);
        Canvas.SetTop(_valueText, knobY - 8);

        foreach (var (markDb, text) in _marks)
        {
            Canvas.SetLeft(text, ScaleX);
            Canvas.SetTop(text, Y(markDb) - 7);
        }
    }

    /// <summary>Moves only the meter bars and peak lines, and only when they changed by a visible amount.</summary>
    private void ArrangeMeters()
    {
        if (ActualHeight <= 0)
            return;
        double span = Bottom - Top;
        foreach (var meter in _meters)
        {
            double levelDb = GainToDb(meter.Level);
            double scale = meter.Level <= 0.001 ? 0 : Position(levelDb);
            if (Math.Abs(scale - meter.ShownScale) * span >= 0.5)
            {
                meter.BarScale.ScaleY = scale;
                meter.ShownScale = scale;
            }
            var brush = levelDb > -1 ? ClipBrush : levelDb > -6 ? HotBrush : MeterBrush;
            if (!ReferenceEquals(brush, meter.ShownBrush))
            {
                meter.Bar.Background = brush;
                meter.ShownBrush = brush;
            }

            bool peakShown = meter.PeakDb > MinDb + 1;
            var peakVisibility = peakShown ? Visibility.Visible : Visibility.Collapsed;
            if (meter.Peak.Visibility != peakVisibility)
                meter.Peak.Visibility = peakVisibility;
            if (!peakShown)
                continue;
            double peakY = Math.Round(Y(meter.PeakDb) - 1);
            if (peakY != meter.ShownPeakY)
            {
                meter.PeakMove.Y = peakY;
                meter.ShownPeakY = peakY;
            }
            var peakBrush = meter.PeakDb > -1 ? ClipBrush : WhiteBrush;
            if (!ReferenceEquals(peakBrush, meter.ShownPeakBrush))
            {
                meter.Peak.Background = peakBrush;
                meter.ShownPeakBrush = peakBrush;
            }
        }
        ArrangeReadout();
    }

    /// <summary>The peak's dB beside the scale, at the height of the peak line; and the clip light.</summary>
    private void ArrangeReadout()
    {
        double peakDb = Math.Max(_meters[0].PeakDb, _meters[1].PeakDb);
        bool shown = peakDb > MinDb + 1;
        var visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (_readout.Visibility != visibility)
            _readout.Visibility = visibility;
        if (shown)
        {
            int rounded = (int)Math.Round(peakDb);
            if (rounded != _shownReadout)
            {
                _readout.Text = rounded > 0 ? $"– +{rounded}" : $"– {rounded}";
                _readoutMove.Y = Math.Round(Y(peakDb) - 7);
                _shownReadout = rounded;
            }
            var brush = peakDb >= -0.05 ? ClipBrush : peakDb > -6 ? HotBrush : _readoutBrush;
            if (!ReferenceEquals(brush, _shownReadoutBrush))
            {
                _readout.Foreground = brush;
                _shownReadoutBrush = brush;
            }
        }

        bool clip = DateTime.UtcNow - _clipAt < ClipHold;
        if (clip != _clipShown)
        {
            _clip.Background = clip ? ClipBrush : ClipOffBrush;
            _clipShown = clip;
        }
    }

    private void ShowValue()
    {
        var visibility = _dragging || _pointerOver ? Visibility.Visible : Visibility.Collapsed;
        if (_valueText.Visibility != visibility)
            _valueText.Visibility = visibility;
    }

    // ---- Input -------------------------------------------------------------------------------------------------

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _dragging = CapturePointer(e.Pointer);
        SetFromPointer(e);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging)
            SetFromPointer(e);
    }

    private void SetFromPointer(PointerRoutedEventArgs e)
    {
        double y = e.GetCurrentPoint(this).Position.Y;
        double db = DbAt((Bottom - y) / (Bottom - Top));
        // Snap to 0 dB near it, and off at the bottom
        if (Math.Abs(db) < 0.6) db = 0;
        SetFromUser(db <= MinDb + 0.5 ? 0 : DbToGain(Math.Round(db, 1)));
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        double db = GainToDb(_gain) + Math.Sign(delta);
        SetFromUser(db <= MinDb ? 0 : DbToGain(db));
        e.Handled = true;
    }

    private void SetFromUser(double gain)
    {
        Value = gain;
        ValueChanged?.Invoke(_gain);
    }
}
