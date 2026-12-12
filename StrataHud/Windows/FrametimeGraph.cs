using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace StrataHud.Windows;

/// <summary>
/// Lightweight frametime area graph (MangoHud / RTSS style). Taller = slower frame.
/// Auto-scales to the slowest recent frame unless MaxMs is set.
/// </summary>
public class FrametimeGraph : FrameworkElement
{
    private double[] _times = Array.Empty<double>();

    public Brush Line { get; set; } = Brushes.White;
    public Brush Fill { get; set; } = Brushes.Transparent;

    /// <summary>Optional fixed vertical ceiling in ms. 0 = autoscale to the slowest sample.</summary>
    public double MaxMs { get; set; }

    public void SetTimes(double[] times)
    {
        _times = times ?? Array.Empty<double>();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        int n = _times.Length;
        if (w <= 2 || h <= 2 || n < 2) return;

        double max = MaxMs;
        if (max <= 0)
        {
            max = 0;
            foreach (var t in _times) if (t > max) max = t;
            if (max <= 0) max = 4; // floor so an all-zero buffer can't divide by zero
        }

        var area = new StreamGeometry();
        using (var ac = area.Open())
        {
            ac.BeginFigure(new Point(0, h), true, true);
            for (int i = 0; i < n; i++)
                ac.LineTo(PointAt(i, n, w, h, max), false, true);
            ac.LineTo(new Point(w, h), false, true);
        }
        area.Freeze();
        dc.DrawGeometry(Fill, null, area);

        var line = new StreamGeometry();
        using (var lc = line.Open())
        {
            lc.BeginFigure(PointAt(0, n, w, h, max), false, false);
            for (int i = 1; i < n; i++)
                lc.LineTo(PointAt(i, n, w, h, max), false, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(Line, 1.2), line);
    }

    private Point PointAt(int i, int n, double w, double h, double max)
    {
        double x = w * i / (n - 1);
        double t = Math.Clamp(_times[i], 0, max);
        return new Point(x, h - h * (t / max));
    }
}