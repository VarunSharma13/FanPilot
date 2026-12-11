using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FanPilot.Core;

namespace FanPilot.UI;

/// <summary>Temperature → fan speed graph with draggable points.</summary>
public sealed class CurveEditor : FrameworkElement
{
    const double TMin = AppConfig.TempMin, TMax = AppConfig.TempMax;
    const double HitRadius = 12;
    const int MinGap = 2;

    readonly List<CurvePoint> pts = new();
    int hover = -1, drag = -1;

    public event EventHandler? CurveChanged;

    /// <summary>Temperature the fan is following right now, drawn as a marker.</summary>
    public double? LiveTemp { get; set; }
    /// <summary>Duty applied right now, or null under firmware control.</summary>
    public int? LiveDuty { get; set; }

    static readonly Color AccentColor = Color.FromRgb(0xF5, 0xA5, 0x24);
    static readonly Brush AccentBrush = Frozen(new SolidColorBrush(AccentColor));
    static readonly Brush SurfaceBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x15, 0x18, 0x20)));
    static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x5B, 0x62, 0x71)));
    static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE9, 0xEB, 0xEF)));
    static readonly Brush TipBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x27, 0x2C, 0x38)));
    static readonly Brush FloorBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x14, 0xF0, 0x54, 0x4C)));
    static readonly Pen GridPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x22, 0x26, 0x31))), 1));
    static readonly Pen AxisPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x2E, 0x33, 0x40))), 1));
    static readonly Pen CurvePen = Frozen(new Pen(AccentBrush, 2.25) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    static readonly Pen PointPen = Frozen(new Pen(AccentBrush, 2));
    static readonly Pen LivePen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x80, 0xE9, 0xEB, 0xEF))), 1) { DashStyle = Frozen(new DashStyle(new double[] { 3, 3 }, 0)) });
    static readonly Brush FillBrush = Frozen(new LinearGradientBrush(
        new GradientStopCollection { new(Color.FromArgb(0x48, 0xF5, 0xA5, 0x24), 0), new(Color.FromArgb(0x05, 0xF5, 0xA5, 0x24), 1) },
        new Point(0, 0), new Point(0, 1)));
    static readonly Typeface Face = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface FaceBold = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public CurveEditor()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    public void SetPoints(IEnumerable<CurvePoint> points)
    {
        pts.Clear();
        pts.AddRange(points.Select(p => new CurvePoint(p.Temp, p.Duty)));
        hover = drag = -1;
        InvalidateVisual();
    }

    public List<CurvePoint> GetPoints() => pts.Select(p => new CurvePoint(p.Temp, p.Duty)).ToList();

    Rect Plot => new(46, 12, Math.Max(0, ActualWidth - 46 - 12), Math.Max(0, ActualHeight - 12 - 28));

    Point ToScreen(double t, double d)
    {
        var r = Plot;
        return new Point(r.X + (t - TMin) / (TMax - TMin) * r.Width, r.Bottom - d / 100.0 * r.Height);
    }

    (double t, double d) FromScreen(Point p)
    {
        var r = Plot;
        return (TMin + (p.X - r.X) / r.Width * (TMax - TMin), (r.Bottom - p.Y) / r.Height * 100.0);
    }

    int Evaluate(double t) => new FanCurve { Points = pts }.Evaluate(t);

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));   // lets the whole area receive mouse clicks
        if (r.Width < 20 || r.Height < 20) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Below the 20% floor: tinted, since the service never goes there
        double floorY = ToScreen(TMin, AppConfig.MinDuty).Y;
        dc.DrawRectangle(FloorBrush, null, new Rect(r.X, floorY, r.Width, r.Bottom - floorY));

        for (int t = (int)TMin; t <= TMax; t += 10)
        {
            double x = Math.Round(ToScreen(t, 0).X) + 0.5;
            dc.DrawLine(t == TMin ? AxisPen : GridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var ft = Text($"{t}°", 11, LabelBrush, dpi);
            dc.DrawText(ft, new Point(x - ft.Width / 2, r.Bottom + 8));
        }
        for (int d = 0; d <= 100; d += 20)
        {
            double y = Math.Round(ToScreen(TMin, d).Y) + 0.5;
            dc.DrawLine(d == 0 ? AxisPen : GridPen, new Point(r.X, y), new Point(r.Right, y));
            var ft = Text($"{d}%", 11, LabelBrush, dpi);
            dc.DrawText(ft, new Point(r.X - ft.Width - 10, y - ft.Height / 2));
        }

        if (pts.Count == 0) return;

        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(ToScreen(TMin, pts[0].Duty), false, false);
            foreach (var p in pts) g.LineTo(ToScreen(p.Temp, p.Duty), true, true);
            g.LineTo(ToScreen(TMax, pts[^1].Duty), true, true);
        }
        line.Freeze();

        var area = new StreamGeometry();
        using (var g = area.Open())
        {
            g.BeginFigure(new Point(r.X, r.Bottom), true, true);
            g.LineTo(ToScreen(TMin, pts[0].Duty), false, false);
            foreach (var p in pts) g.LineTo(ToScreen(p.Temp, p.Duty), false, false);
            g.LineTo(ToScreen(TMax, pts[^1].Duty), false, false);
            g.LineTo(new Point(r.Right, r.Bottom), false, false);
        }
        area.Freeze();

        dc.DrawGeometry(IsEnabled ? FillBrush : null, null, area);
        dc.DrawGeometry(null, CurvePen, line);

        // Where the fan is right now
        if (LiveTemp is double live)
        {
            double t = Math.Clamp(live, TMin, TMax);
            double x = ToScreen(t, 0).X;
            dc.DrawLine(LivePen, new Point(x, r.Top), new Point(x, r.Bottom));
            int duty = LiveDuty ?? Evaluate(t);
            var dot = ToScreen(t, duty);
            dc.DrawEllipse(TextBrush, null, dot, 4.5, 4.5);
            var label = Text($"{Math.Round(live)}° now", 11, TextBrush, dpi);
            double lx = Math.Min(Math.Max(x + 6, r.X), r.Right - label.Width - 4);
            dc.DrawText(label, new Point(lx, r.Top + 2));
        }

        for (int i = 0; i < pts.Count; i++)
        {
            var c = ToScreen(pts[i].Temp, pts[i].Duty);
            bool active = i == hover || i == drag;
            dc.DrawEllipse(active ? AccentBrush : SurfaceBrush, PointPen, c, active ? 7 : 5.5, active ? 7 : 5.5);
        }

        int tip = drag >= 0 ? drag : hover;
        if (tip >= 0) DrawTip(dc, pts[tip], dpi);
    }

    void DrawTip(DrawingContext dc, CurvePoint p, double dpi)
    {
        var r = Plot;
        var c = ToScreen(p.Temp, p.Duty);
        var ft = Text($"{p.Temp} °C   →   {p.Duty}%", 12, TextBrush, dpi, bold: true);
        double w = ft.Width + 20, h = ft.Height + 10;
        double x = Math.Clamp(c.X - w / 2, r.X, r.Right - w);
        double y = c.Y - h - 14;
        if (y < r.Top) y = c.Y + 14;
        dc.DrawRoundedRectangle(TipBrush, null, new Rect(x, y, w, h), 6, 6);
        dc.DrawText(ft, new Point(x + 10, y + 5));
    }

    static FormattedText Text(string s, double size, Brush brush, double dpi, bool bold = false) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? FaceBold : Face, size, brush, dpi);

    int HitTest(Point pos)
    {
        int best = -1;
        double bestDist = HitRadius;
        for (int i = 0; i < pts.Count; i++)
        {
            var c = ToScreen(pts[i].Temp, pts[i].Duty);
            double dist = (c - pos).Length;
            if (dist <= bestDist) { best = i; bestDist = dist; }
        }
        return best;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (drag >= 0)
        {
            var (t, d) = FromScreen(pos);
            int lo = drag == 0 ? (int)TMin : pts[drag - 1].Temp + MinGap;
            int hi = drag == pts.Count - 1 ? (int)TMax : pts[drag + 1].Temp - MinGap;
            int nt = (int)Math.Round(Math.Clamp(t, lo, hi));
            int nd = (int)Math.Round(Math.Clamp(d, AppConfig.MinDuty, 100));
            if (nt != pts[drag].Temp || nd != pts[drag].Duty)
            {
                pts[drag].Temp = nt;
                pts[drag].Duty = nd;
                CurveChanged?.Invoke(this, EventArgs.Empty);
            }
            InvalidateVisual();
            return;
        }
        int h = IsEnabled ? HitTest(pos) : -1;
        if (h != hover)
        {
            hover = h;
            Cursor = h >= 0 ? Cursors.SizeAll : null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!IsEnabled) return;
        var pos = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            AddPointAt(pos);
            e.Handled = true;
            return;
        }
        int h = HitTest(pos);
        if (h >= 0)
        {
            drag = h;
            CaptureMouse();
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (drag < 0) return;
        drag = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        drag = -1;
        InvalidateVisual();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (!IsEnabled) return;
        int h = HitTest(e.GetPosition(this));
        if (h < 0 || pts.Count <= AppConfig.MinPoints) return;
        pts.RemoveAt(h);
        hover = -1;
        Cursor = null;
        CurveChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (drag >= 0 || hover < 0) return;
        hover = -1;
        InvalidateVisual();
    }

    void AddPointAt(Point pos)
    {
        if (pts.Count >= AppConfig.MaxPoints || !Plot.Contains(pos)) return;
        var (t, d) = FromScreen(pos);
        int nt = (int)Math.Round(t);
        int idx = pts.FindIndex(p => p.Temp > nt);
        if (idx < 0) idx = pts.Count;
        if (idx > 0 && nt - pts[idx - 1].Temp < MinGap) return;
        if (idx < pts.Count && pts[idx].Temp - nt < MinGap) return;
        pts.Insert(idx, new CurvePoint(nt, (int)Math.Round(Math.Clamp(d, AppConfig.MinDuty, 100))));
        hover = idx;
        CurveChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }
}
