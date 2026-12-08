using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using FontFamily = System.Windows.Media.FontFamily;

namespace PilotEars.Ui;

// Scrolling level history: what arrives (grey) vs. what you hear (accent),
// the target loudness as a dashed line, and Discord ducking as an amber band.
// Makes the effect of the normalizer immediately visible.
public sealed class ScopeView : FrameworkElement
{
    private const int Points = 150;            // 5 s at 30 fps
    private const double MinDb = -60, MaxDb = 0;

    private readonly double[] _in = new double[Points];
    private readonly double[] _out = new double[Points];
    private readonly double[] _duck = new double[Points];
    private int _head;

    private static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x15, 0x1c)));
    private static readonly Pen GridPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xff, 0xff, 0xff))), 1));
    private static readonly Brush InFill = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0x6b, 0x74, 0x86)));
    private static readonly Pen InPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x6b, 0x74, 0x86))), 1.2));
    private static readonly Pen OutPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x38, 0xbd, 0xf8))), 2) { LineJoin = PenLineJoin.Round });
    private static readonly Brush OutFill = Freeze(new LinearGradientBrush(
        Color.FromArgb(0x66, 0x38, 0xbd, 0xf8), Color.FromArgb(0x00, 0x38, 0xbd, 0xf8), 90));
    private static readonly Brush DuckBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xaa, 0xfb, 0xbf, 0x24)));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x88, 0xee, 0xf1, 0xf6)));
    private static readonly Pen TargetPen;

    static ScopeView()
    {
        TargetPen = new Pen(new SolidColorBrush(Color.FromArgb(0x99, 0x34, 0xd3, 0x99)), 1) { DashStyle = new DashStyle(new double[] { 4, 4 }, 0) };
        TargetPen.Freeze();
    }

    public ScopeView()
    {
        Array.Fill(_in, MinDb);
        Array.Fill(_out, MinDb);
    }

    public double TargetDb { get; set; } = -18;
    public string TargetLabel { get; set; } = "target";
    public string EmptyText { get; set; } = "";
    private bool _hasData;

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
        var clip = new RectangleGeometry(new Rect(0, 0, w, h), 10, 10);
        dc.PushClip(clip);
        dc.DrawRectangle(Bg, null, new Rect(0, 0, w, h));

        double Y(double db) => h - 4 - (db - MinDb) / (MaxDb - MinDb) * (h - 8);
        double X(int i) => i * w / (Points - 1);

        foreach (var g in new[] { -12.0, -24, -36, -48 })
            dc.DrawLine(GridPen, new Point(0, Y(g)), new Point(w, Y(g)));

        // Discord ducking band along the bottom edge
        for (int i = 0; i < Points; i++)
        {
            double d = _duck[(_head + i) % Points];
            if (d > 0.02) dc.DrawRectangle(DuckBrush, null, new Rect(X(i), h - 4 * d - 1, w / (Points - 1) + 0.5, 4 * d + 1));
        }

        if (_hasData)
        {
            dc.DrawGeometry(InFill, InPen, Trace(_in, X, Y, h, closed: true));
            dc.DrawGeometry(OutFill, null, Trace(_out, X, Y, h, closed: true));
            dc.DrawGeometry(null, OutPen, Trace(_out, X, Y, h, closed: false));
        }

        double ty = Y(TargetDb);
        dc.DrawLine(TargetPen, new Point(0, ty), new Point(w, ty));
        var ft = new FormattedText($"{TargetLabel} {TargetDb:0} dB", CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                                   new Typeface("Segoe UI"), 10, LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, new Point(w - ft.Width - 8, Math.Max(2, ty - ft.Height - 1)));

        if (!_hasData && EmptyText.Length > 0)
        {
            var hint = new FormattedText(EmptyText, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
                                         new Typeface("Segoe UI"), 12, LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(hint, new Point((w - hint.Width) / 2, (h - hint.Height) / 2 + 14));
        }
        dc.Pop();
    }

    private StreamGeometry Trace(double[] data, Func<int, double> x, Func<double, double> y, double h, bool closed)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            int first = _head;
            if (closed)
            {
                ctx.BeginFigure(new Point(x(0), h), true, true);
                ctx.LineTo(new Point(x(0), y(data[first])), true, false);
            }
            else ctx.BeginFigure(new Point(x(0), y(data[first])), false, false);
            for (int i = 1; i < Points; i++)
                ctx.LineTo(new Point(x(i), y(data[(first + i) % Points])), true, true);
            if (closed) ctx.LineTo(new Point(x(Points - 1), h), true, false);
        }
        g.Freeze();
        return g;
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
