using System;
using System.Windows;
using System.Windows.Media;

namespace FanPilot.UI;

/// <summary>Last 90 seconds of a reading as a small line.</summary>
public sealed class Sparkline : FrameworkElement
{
    readonly double[] buffer = new double[90];
    int count, head;

    public double Min { get; set; }
    public double Max { get; set; } = 100;
    public Color Color { get; set; } = Color.FromRgb(0xF5, 0xA5, 0x24);

    public void Push(double value)
    {
        buffer[head] = value;
        head = (head + 1) % buffer.Length;
        if (count < buffer.Length) count++;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (count < 2 || w < 4 || h < 4) return;

        double step = w / (buffer.Length - 1);
        double x0 = w - (count - 1) * step;
        int start = (head - count + buffer.Length) % buffer.Length;

        Point At(int i)
        {
            double v = buffer[(start + i) % buffer.Length];
            double f = Math.Clamp((v - Min) / (Max - Min), 0, 1);
            return new Point(x0 + i * step, 2 + (1 - f) * (h - 4));
        }

        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(At(0), false, false);
            for (int i = 1; i < count; i++) g.LineTo(At(i), true, true);
        }
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(x0, h), true, true);
            for (int i = 0; i < count; i++) g.LineTo(At(i), false, false);
            g.LineTo(new Point(w, h), false, false);
        }
        line.Freeze();
        area.Freeze();

        var fill = new LinearGradientBrush(Color.FromArgb(0x30, Color.R, Color.G, Color.B), Color.FromArgb(0x00, Color.R, Color.G, Color.B), 90);
        fill.Freeze();
        var pen = new Pen(new SolidColorBrush(Color), 1.5) { LineJoin = PenLineJoin.Round };
        pen.Freeze();

        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, pen, line);
    }
}
