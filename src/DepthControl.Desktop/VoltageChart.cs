using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DepthControl.Core;

namespace DepthControl.Desktop;

/// <summary>Bounded voltage history drawn directly with WPF; no filtering or depth conversion.</summary>
public sealed class VoltageChart : FrameworkElement
{
    private IReadOnlyList<DepthVoltageSample> _samples = [];
    private long _now;
    internal int SampleCount => _samples.Count;

    internal void SetSamples(IReadOnlyList<DepthVoltageSample> samples, long now)
    {
        _samples = samples;
        _now = now;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var plot = new Rect(54, 12, Math.Max(1, ActualWidth - 74), Math.Max(1, ActualHeight - 39));
        drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(247, 250, 248)), null, plot);
        var values = _samples.SelectMany(sample => new[] { sample.LatestMv, sample.MeanMv }).Where(value => value.HasValue && double.IsFinite(value.Value)).Select(value => value!.Value).ToArray();
        var low = values.Length == 0 ? 0 : Math.Max(0, values.Min() - Math.Max(10, (values.Max() - values.Min()) * .1));
        var high = values.Length == 0 ? 5000 : Math.Max(low + 20, values.Max() + Math.Max(10, (values.Max() - values.Min()) * .1));
        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(215, 228, 219)), 1);
        for (var line = 0; line <= 4; line++)
        {
            var y = plot.Top + plot.Height * line / 4;
            drawing.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            Text(drawing, (high - (high - low) * line / 4).ToString("F0", CultureInfo.CurrentCulture), 0, y - 8);
        }
        for (var seconds = 0; seconds <= 60; seconds += 15)
        {
            var x = plot.Right - plot.Width * seconds / 60;
            drawing.DrawLine(gridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            Text(drawing, seconds == 0 ? "现在" : $"−{seconds}s", x - 16, plot.Bottom + 8);
        }
        drawing.PushClip(new RectangleGeometry(plot));
        DrawSeries(drawing, plot, low, high, sample => sample.LatestMv, Color.FromRgb(8, 125, 103));
        DrawSeries(drawing, plot, low, high, sample => sample.MeanMv, Color.FromRgb(194, 120, 24));
        drawing.Pop();
        if (_samples.Count == 0) Text(drawing, "等待有效电压数据…", plot.Left + 18, plot.Top + plot.Height / 2);
    }

    private void DrawSeries(DrawingContext drawing, Rect plot, double low, double high, Func<DepthVoltageSample, double?> valueAt, Color color)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var started = false;
            foreach (var sample in _samples)
            {
                var value = valueAt(sample);
                if (sample.BreakBefore) started = false;
                if (!value.HasValue || !double.IsFinite(value.Value) || _now - sample.TimestampMs > 60_000) { started = false; continue; }
                var point = new Point(plot.Right - (_now - sample.TimestampMs) / 60_000d * plot.Width,
                    plot.Bottom - (value.Value - low) / (high - low) * plot.Height);
                if (started) context.LineTo(point, true, false);
                else { context.BeginFigure(point, false, false); started = true; }
            }
        }
        geometry.Freeze();
        drawing.DrawGeometry(null, new Pen(new SolidColorBrush(color), 1.8), geometry);
    }

    private void Text(DrawingContext drawing, string value, double x, double y) => drawing.DrawText(
        new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), 12, new SolidColorBrush(Color.FromRgb(88, 114, 105)), VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));
}
