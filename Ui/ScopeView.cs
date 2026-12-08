using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace PilotEars.Ui;

// Scrolling level history: what arrives (grey) vs. what you hear (cyan→violet),
// the target loudness as a dashed line and Discord ducking as a warm band.
// Makes the effect of the normalizer immediately visible.
public sealed class ScopeView : FrameworkElement
{
    private const int Points = 150;            // 5 s at 30 fps
    private const double MinDb = -60, MaxDb = 0;

    private readonly double[] _in = new double[Points];
    private readonly double[] _out = new double[Points];
    private readonly double[] _duck = new double[Points];
    private int _head;
    private bool _hasData;

    private static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromArgb(0x38, 0x05, 0x08, 0x12)));
    private static readonly Pen GridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x14, 0xff, 0xff, 0xff))), 1));
    private static readonly Brush InFill = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0x7c, 0x86, 0xa6)));
    private static readonly Pen InPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xb0, 0x7c, 0x86, 0xa6))), 1.2));
    private static readonly Pen OutPen = Freeze(new Pen(Freeze(new LinearGradientBrush(
        new GradientStopCollection { new(Color.FromRgb(0x22, 0xd3, 0xee), 0), new(Color.FromRgb(0x81, 0x8c, 0xf8), 0.6), new(Color.FromRgb(0xc0, 0x84, 0xfc), 1) },
        new Point(0, 0), new Point(1, 0))), 2.2) { LineJoin = PenLineJoin.Round });
    private static readonly Pen GlowPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0x81, 0x8c, 0xf8))), 7) { LineJoin = PenLineJoin.Round });
    private static readonly Brush OutFill = Freeze(new LinearGradientBrush(
        Color.FromArgb(0x55, 0x22, 0xd3, 0xee), Color.FromArgb(0x00, 0xc0, 0x84, 0xfc), 90));
    private static readonly Brush DuckBrush = Freeze(new LinearGradientBrush(
        Color.FromArgb(0xcc, 0xfb, 0xbf, 0x24), Color.FromArgb(0xcc, 0xfb, 0x71, 0x85), 0));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0xf4, 0xf6, 0xfb)));
    private static readonly Pen TargetPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x90, 0x34, 0xd3, 0x99))), 1)
        { DashStyle = new DashStyle(new double[] { 3, 4 }, 0) });

    public ScopeView()
    {
        Array.Fill(_in, MinDb);
        Array.Fill(_out, MinDb);
    }

    public double TargetDb { get; set; } = -18;
    public string TargetLabel { get; set; } = "target";
    public string EmptyText { get; set; } = "";
    /// <summary>Small version for the compact window: no labels, no grid.</summary>
    public bool Compact { get; set; }

    public void Push(double inDb, double outDb, double duck)
    {
        _in[_head] = Clamp(inDb);
        _out[_head] = Clamp(outDb);
        _duck[_head] = Math.Clamp(duck, 0, 1);
        _head = (_head + 1) % Points;
        _hasData = true;
        InvalidateVisual();
    }

    public void Clear()
    {
        Array.Fill(_in, MinDb);
        Array.Fill(_out, MinDb);
        Array.Clear(_duck);
        _hasData = false;
        InvalidateVisual();
    }

    private static double Clamp(double db) => double.IsFinite(db) ? Math.Clamp(db, MinDb, MaxDb) : MinDb;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 10 || h < 10) return;
        double radius = Compact ? 8 : 14;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h), radius, radius));
        dc.DrawRectangle(Bg, null, new Rect(0, 0, w, h));

        double pad = Compact ? 2 : 6;
        double Y(double db) => h - pad - (db - MinDb) / (MaxDb - MinDb) * (h - 2 * pad);
        double X(int i) => i * w / (Points - 1);

        if (!Compact)
            foreach (var g in new[] { -12.0, -24, -36, -48 })
                dc.DrawLine(GridPen, new Point(0, Y(g)), new Point(w, Y(g)));

        for (int i = 0; i < Points; i++)
        {
            double d = _duck[(_head + i) % Points];
            double bh = Compact ? 3 : 5;
            if (d > 0.02) dc.DrawRectangle(DuckBrush, null, new Rect(X(i), h - bh * d - 1, w / (Points - 1) + 0.5, bh * d + 1));
        }

        if (_hasData)
        {
            dc.DrawGeometry(InFill, Compact ? null : InPen, Trace(_in, X, Y, h, closed: true));
            dc.DrawGeometry(OutFill, null, Trace(_out, X, Y, h, closed: true));
            var line = Trace(_out, X, Y, h, closed: false);
            dc.DrawGeometry(null, GlowPen, line);
            dc.DrawGeometry(null, OutPen, line);
        }

        double ty = Y(TargetDb);
        dc.DrawLine(TargetPen, new Point(0, ty), new Point(w, ty));
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!Compact)
        {
            var ft = new FormattedText($"{TargetLabel} {TargetDb:0} dB", CultureInfo.CurrentUICulture,
                                       System.Windows.FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, LabelBrush, dpi);
            dc.DrawText(ft, new Point(w - ft.Width - 10, Math.Max(2, ty - ft.Height - 1)));
            if (!_hasData && EmptyText.Length > 0)
            {
                var hint = new FormattedText(EmptyText, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                                             new Typeface("Segoe UI"), 12, LabelBrush, dpi);
                dc.DrawText(hint, new Point((w - hint.Width) / 2, (h - hint.Height) / 2 + 14));
            }
        }
        dc.Pop();
    }

    // Smooth curve: quadratic segments through the midpoints of the samples.
    private StreamGeometry Trace(double[] data, Func<int, double> x, Func<double, double> y, double h, bool closed)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            Point P(int i) => new(x(i), y(data[(_head + i) % Points]));
            var p0 = P(0);
            if (closed)
            {
                ctx.BeginFigure(new Point(p0.X, h), true, true);
                ctx.LineTo(p0, true, false);
            }
            else ctx.BeginFigure(p0, false, false);
            for (int i = 1; i < Points - 1; i++)
            {
                var c = P(i);
                var n = P(i + 1);
                ctx.QuadraticBezierTo(c, new Point((c.X + n.X) / 2, (c.Y + n.Y) / 2), true, true);
            }
            ctx.LineTo(P(Points - 1), true, true);
            if (closed) ctx.LineTo(new Point(x(Points - 1), h), true, false);
        }
        g.Freeze();
        return g;
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
