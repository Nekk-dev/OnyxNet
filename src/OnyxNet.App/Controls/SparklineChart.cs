using System.Globalization;
using System.Windows;
using System.Windows.Media;
using OnyxNet.Core.Common;

namespace OnyxNet.App.Controls;

/// <summary>
/// Minimal white-on-black line chart for live series. Draws only what it is given: an empty series
/// renders an explicit empty state instead of a fake line.
/// </summary>
public enum ChartValueKind { Count, BytesPerSecond, Bytes }

public sealed class SparklineChart : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(SparklineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(SparklineChart),
        new FrameworkPropertyMetadata("Collecting data…", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(ChartValueKind), typeof(SparklineChart),
        new FrameworkPropertyMetadata(ChartValueKind.Count, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>How axis values are written: plain numbers, bytes per second, or bytes.</summary>
    public ChartValueKind Kind
    {
        get => (ChartValueKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F)), 1));
    private static readonly Pen LinePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)), 1.5) { LineJoin = PenLineJoin.Round });
    private static readonly Brush FillBrush = Frozen(new LinearGradientBrush(
        Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90));
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x62, 0x62, 0x62)));

    private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 10 || h < 10) return;

        var padLeft = Kind == ChartValueKind.Count ? 34.0 : 72.0;
        const double padBottom = 4, padTop = 6;
        var plotW = w - padLeft;
        var plotH = h - padBottom - padTop;

        for (var i = 0; i <= 2; i++)
        {
            var y = padTop + plotH * i / 2.0;
            dc.DrawLine(GridPen, new Point(padLeft, y), new Point(w, y));
        }

        var values = Values;
        if (values is null || values.Count < 2)
        {
            DrawText(dc, EmptyText, new Point(padLeft + 8, h / 2 - 8), 11);
            return;
        }

        var max = Math.Max(values.Max(), 1);
        double axisMax;
        string topLabel, zeroLabel;
        if (Kind == ChartValueKind.Count)
        {
            // Round the axis maximum up so the label is stable (e.g. 12 -> 15).
            var step = max <= 10 ? 5 : max <= 100 ? 10 : 50;
            axisMax = Math.Ceiling(max / step) * step;
            topLabel = axisMax.ToString("0", CultureInfo.CurrentCulture);
            zeroLabel = "0";
        }
        else
        {
            axisMax = NiceBinaryCeiling(max);
            topLabel = Kind == ChartValueKind.BytesPerSecond ? ByteFormat.Rate(axisMax) : ByteFormat.Size((long)axisMax);
            zeroLabel = Kind == ChartValueKind.BytesPerSecond ? "0 B/s" : "0 B";
        }

        DrawText(dc, topLabel, new Point(0, padTop - 6), 10);
        DrawText(dc, zeroLabel, new Point(0, padTop + plotH - 8), 10);

        var points = new Point[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var x = padLeft + plotW * i / (values.Count - 1);
            var y = padTop + plotH - plotH * (values[i] / axisMax);
            points[i] = new Point(x, y);
        }

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(points[0], false, false);
            ctx.PolyLineTo(points.Skip(1).ToList(), true, true);
        }
        line.Freeze();

        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(points[0].X, padTop + plotH), true, true);
            ctx.PolyLineTo(points.ToList(), false, false);
            ctx.LineTo(new Point(points[^1].X, padTop + plotH), false, false);
        }
        area.Freeze();

        dc.DrawGeometry(FillBrush, null, area);
        dc.DrawGeometry(null, LinePen, line);
    }

    /// <summary>Rounds up to 1, 2 or 5 times a power of ten within the current binary unit (e.g. 1.3 MB -> 2 MB).</summary>
    private static double NiceBinaryCeiling(double value)
    {
        var unit = 1.0;
        while (value / unit >= 1024) unit *= 1024;
        var scaled = value / unit;
        var pow = Math.Pow(10, Math.Floor(Math.Log10(scaled)));
        var m = scaled / pow;
        var nice = m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10;
        return nice * pow * unit;
    }

    private void DrawText(DrawingContext dc, string text, Point origin, double size)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size, LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, origin);
    }
}
