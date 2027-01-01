using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using McrFanControl.Models;

namespace McrFanControl.Controls;

/// <summary>
/// Theme-aware interactive WPF fan curve editor:
/// - Drag control points to adjust (Temperature °C vs Fan Duty %)
/// - Left-click empty area to add a new point
/// - Right-click a point to remove it (minimum 2 points)
/// - Displays live temperature & target duty marker, start temp line, and safety temp line
/// </summary>
public class FanCurveEditor : FrameworkElement
{
    public const double MinTemp = 30;
    public const double MaxTemp = 100;
    public const double MinDuty = 0;
    public const double MaxDuty = 100;

    private const double PadLeft = 44;
    private const double PadRight = 18;
    private const double PadTop = 18;
    private const double PadBottom = 28;
    private const double HitRadius = 11;

    private int _dragIndex = -1;
    private int _hoverIndex = -1;

    public static readonly DependencyProperty CurvePointsProperty =
        DependencyProperty.Register(nameof(CurvePoints), typeof(List<CurvePoint>), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentTempProperty =
        DependencyProperty.Register(nameof(CurrentTemp), typeof(double), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(45.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentDutyProperty =
        DependencyProperty.Register(nameof(CurrentDuty), typeof(double), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StartTempProperty =
        DependencyProperty.Register(nameof(StartTemp), typeof(double), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(45.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SafetyTempProperty =
        DependencyProperty.Register(nameof(SafetyTemp), typeof(double), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(90.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowStartTempProperty =
        DependencyProperty.Register(nameof(ShowStartTemp), typeof(bool), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(Color.FromRgb(20, 184, 166), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PreviewPointsProperty =
        DependencyProperty.Register(nameof(PreviewPoints), typeof(List<CurvePoint>), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PreviewColorProperty =
        DependencyProperty.Register(nameof(PreviewColor), typeof(Color), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(Color.FromRgb(168, 85, 247), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsReadOnlyProperty =
        DependencyProperty.Register(nameof(IsReadOnly), typeof(bool), typeof(FanCurveEditor),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public List<CurvePoint>? PreviewPoints
    {
        get => (List<CurvePoint>?)GetValue(PreviewPointsProperty);
        set => SetValue(PreviewPointsProperty, value);
    }

    public Color PreviewColor
    {
        get => (Color)GetValue(PreviewColorProperty);
        set => SetValue(PreviewColorProperty, value);
    }

    public bool IsReadOnly
    {
        get => (bool)GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    public List<CurvePoint>? CurvePoints
    {
        get => (List<CurvePoint>?)GetValue(CurvePointsProperty);
        set => SetValue(CurvePointsProperty, value);
    }

    public double CurrentTemp
    {
        get => (double)GetValue(CurrentTempProperty);
        set => SetValue(CurrentTempProperty, value);
    }

    public double CurrentDuty
    {
        get => (double)GetValue(CurrentDutyProperty);
        set => SetValue(CurrentDutyProperty, value);
    }

    public double StartTemp
    {
        get => (double)GetValue(StartTempProperty);
        set => SetValue(StartTempProperty, value);
    }

    public double SafetyTemp
    {
        get => (double)GetValue(SafetyTempProperty);
        set => SetValue(SafetyTempProperty, value);
    }

    public bool ShowStartTemp
    {
        get => (bool)GetValue(ShowStartTempProperty);
        set => SetValue(ShowStartTempProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public event Action? CurveChanged;

    public FanCurveEditor()
    {
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        Focusable = true;
    }

    private static Color GetThemeColor(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Color c)
            return c;
        return fallback;
    }

    private Rect PlotRect => new(
        PadLeft,
        PadTop,
        Math.Max(10, ActualWidth - PadLeft - PadRight),
        Math.Max(10, ActualHeight - PadTop - PadBottom));

    private Point ToCanvas(double temp, double duty)
    {
        var r = PlotRect;
        double x = r.Left + ((temp - MinTemp) / (MaxTemp - MinTemp)) * r.Width;
        double y = r.Bottom - ((duty - MinDuty) / (MaxDuty - MinDuty)) * r.Height;
        return new Point(x, y);
    }

    private (double Temp, double Duty) FromCanvas(Point pt)
    {
        var r = PlotRect;
        double temp = MinTemp + ((pt.X - r.Left) / r.Width) * (MaxTemp - MinTemp);
        double duty = MinDuty + ((r.Bottom - pt.Y) / r.Height) * (MaxDuty - MinDuty);
        temp = Math.Round(Math.Clamp(temp, MinTemp, MaxTemp));
        duty = Math.Round(Math.Clamp(duty, MinDuty, MaxDuty));
        return (temp, duty);
    }

    private int FindPointIndex(Point mouse)
    {
        if (CurvePoints == null) return -1;
        for (int i = 0; i < CurvePoints.Count; i++)
        {
            var cp = ToCanvas(CurvePoints[i].Temperature, CurvePoints[i].SpeedPercent);
            if ((cp - mouse).Length <= HitRadius)
                return i;
        }
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (IsReadOnly || CurvePoints == null) return;

        var pos = e.GetPosition(this);
        var idx = FindPointIndex(pos);
        if (idx >= 0)
        {
            _dragIndex = idx;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (PlotRect.Contains(pos) && CurvePoints.Count < 12)
        {
            var (temp, duty) = FromCanvas(pos);
            if (!CurvePoints.Any(p => Math.Abs(p.Temperature - temp) < 2))
            {
                CurvePoints.Add(new CurvePoint(temp, duty));
                SortCurve();
                _dragIndex = CurvePoints.FindIndex(p => Math.Abs(p.Temperature - temp) < 0.1 && Math.Abs(p.SpeedPercent - duty) < 0.1);
                CaptureMouse();
                InvalidateVisual();
                CurveChanged?.Invoke();
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);

        if (IsReadOnly)
        {
            if (_dragIndex >= 0)
            {
                _dragIndex = -1;
                ReleaseMouseCapture();
                InvalidateVisual();
            }
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                InvalidateVisual();
            }
            if (Cursor != Cursors.Arrow) Cursor = Cursors.Arrow;
            return;
        }

        if (_dragIndex >= 0 && CurvePoints != null && _dragIndex < CurvePoints.Count)
        {
            var (temp, duty) = FromCanvas(pos);
            var pt = CurvePoints[_dragIndex];

            double minT = _dragIndex > 0 ? CurvePoints[_dragIndex - 1].Temperature + 2 : MinTemp;
            double maxT = _dragIndex < CurvePoints.Count - 1 ? CurvePoints[_dragIndex + 1].Temperature - 2 : MaxTemp;
            pt.Temperature = Math.Clamp(temp, minT, maxT);
            pt.SpeedPercent = duty;

            InvalidateVisual();
            CurveChanged?.Invoke();
            return;
        }

        int newHover = FindPointIndex(pos);
        if (newHover != _hoverIndex)
        {
            _hoverIndex = newHover;
            Cursor = _hoverIndex >= 0 ? Cursors.Hand : Cursors.Cross;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragIndex >= 0)
        {
            _dragIndex = -1;
            ReleaseMouseCapture();
            InvalidateVisual();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (IsReadOnly || CurvePoints == null || CurvePoints.Count <= 2) return;

        var pos = e.GetPosition(this);
        var idx = FindPointIndex(pos);
        if (idx >= 0)
        {
            CurvePoints.RemoveAt(idx);
            _hoverIndex = -1;
            InvalidateVisual();
            CurveChanged?.Invoke();
        }
    }

    private void SortCurve()
    {
        CurvePoints?.Sort((a, b) => a.Temperature.CompareTo(b.Temperature));
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var r = PlotRect;

        var bgColor = GetThemeColor("CurveBgColor", Color.FromRgb(19, 19, 22));
        var borderColor = GetThemeColor("CurveBorderColor", Color.FromRgb(42, 42, 47));
        var gridColor = GetThemeColor("CurveGridColor", Color.FromArgb(40, 161, 161, 170));
        var labelColor = GetThemeColor("CurveLabelColor", Color.FromRgb(113, 113, 122));
        var startLineColor = GetThemeColor("CurveStartLineColor", Color.FromRgb(16, 185, 129));
        var safetyLineColor = GetThemeColor("CurveSafetyLineColor", Color.FromRgb(239, 68, 68));
        var liveColor = GetThemeColor("CurveLiveColor", Color.FromRgb(250, 204, 21));
        var tipBg = GetThemeColor("CurveTooltipBg", Color.FromArgb(230, 24, 24, 27));
        var tipText = GetThemeColor("CurveTooltipText", Colors.White);
        var pointRing = GetThemeColor("CurvePointRing", Color.FromRgb(24, 24, 27));

        dc.DrawRoundedRectangle(
            new SolidColorBrush(bgColor),
            new Pen(new SolidColorBrush(borderColor), 1),
            new Rect(0, 0, ActualWidth, ActualHeight),
            8, 8);

        var gridPen = new Pen(new SolidColorBrush(gridColor), 1);
        var labelBrush = new SolidColorBrush(labelColor);
        var typeface = new Typeface("Segoe UI");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (int duty = 0; duty <= 100; duty += 20)
        {
            var y = ToCanvas(MinTemp, duty).Y;
            dc.DrawLine(gridPen, new Point(r.Left, y), new Point(r.Right, y));

            var text = new FormattedText($"{duty}%", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, 11, labelBrush, dpi);
            dc.DrawText(text, new Point(r.Left - text.Width - 6, y - text.Height / 2));
        }

        for (int temp = 30; temp <= 100; temp += 10)
        {
            var x = ToCanvas(temp, 0).X;
            dc.DrawLine(gridPen, new Point(x, r.Top), new Point(x, r.Bottom));

            var text = new FormattedText($"{temp}°C", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, 11, labelBrush, dpi);
            dc.DrawText(text, new Point(x - text.Width / 2, r.Bottom + 5));
        }

        if (ShowStartTemp && StartTemp is >= MinTemp and <= MaxTemp)
        {
            double sx = ToCanvas(StartTemp, 0).X;
            var startPen = new Pen(new SolidColorBrush(Color.FromArgb(165, startLineColor.R, startLineColor.G, startLineColor.B)), 1.2)
            {
                DashStyle = DashStyles.Dash
            };
            dc.DrawLine(startPen, new Point(sx, r.Top), new Point(sx, r.Bottom));
            var stText = new FormattedText($"启转 {StartTemp:F0}°C", CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, 10, new SolidColorBrush(startLineColor), dpi);
            dc.DrawText(stText, new Point(Math.Min(sx + 4, r.Right - stText.Width), r.Top + 2));
        }

        if (SafetyTemp is >= MinTemp and <= MaxTemp)
        {
            double cx = ToCanvas(SafetyTemp, 0).X;
            var safePen = new Pen(new SolidColorBrush(Color.FromArgb(175, safetyLineColor.R, safetyLineColor.G, safetyLineColor.B)), 1.2)
            {
                DashStyle = DashStyles.Dash
            };
            dc.DrawLine(safePen, new Point(cx, r.Top), new Point(cx, r.Bottom));
            var sfText = new FormattedText($"保护 {SafetyTemp:F0}°C", CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, 10, new SolidColorBrush(safetyLineColor), dpi);
            dc.DrawText(sfText, new Point(Math.Max(r.Left + 2, cx - sfText.Width - 4), r.Top + 2));
        }

        if (CurvePoints == null || CurvePoints.Count == 0) return;

        // Preview (ghost) curve drawn underneath the active curve as a dashed translucent line
        if (PreviewPoints is { Count: > 0 } preview)
        {
            var preSorted = PreviewPoints.OrderBy(p => p.Temperature).ToList();
            var prePts = new List<Point> { ToCanvas(MinTemp, preSorted[0].SpeedPercent) };
            foreach (var p in preSorted)
                prePts.Add(ToCanvas(p.Temperature, p.SpeedPercent));
            prePts.Add(ToCanvas(MaxTemp, preSorted[^1].SpeedPercent));

            var preGeo = new StreamGeometry();
            using (var ctx = preGeo.Open())
            {
                ctx.BeginFigure(prePts[0], false, false);
                for (int i = 1; i < prePts.Count; i++)
                    ctx.LineTo(prePts[i], true, false);
            }
            var prePen = new Pen(new SolidColorBrush(Color.FromArgb(210, PreviewColor.R, PreviewColor.G, PreviewColor.B)), 2)
            {
                DashStyle = new DashStyle([5.0, 3.0], 0)
            };
            dc.DrawGeometry(null, prePen, preGeo);

            var preBrush = new SolidColorBrush(PreviewColor);
            foreach (var p in preSorted)
            {
                var cp = ToCanvas(p.Temperature, p.SpeedPercent);
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(230, bgColor.R, bgColor.G, bgColor.B)),
                    new Pen(preBrush, 1.8), cp, 4.2, 4.2);
            }

            var preText = new FormattedText("预览曲线", CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, 10.5, preBrush, dpi);
            dc.DrawText(preText, new Point(r.Right - preText.Width - 6, r.Top + 2));
        }

        var sorted = CurvePoints.OrderBy(p => p.Temperature).ToList();
        var pts = new List<Point> { ToCanvas(MinTemp, sorted[0].SpeedPercent) };
        foreach (var p in sorted)
            pts.Add(ToCanvas(p.Temperature, p.SpeedPercent));
        pts.Add(ToCanvas(MaxTemp, sorted[^1].SpeedPercent));

        var areaGeo = new StreamGeometry();
        using (var ctx = areaGeo.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, r.Bottom), true, true);
            foreach (var pt in pts)
                ctx.LineTo(pt, true, false);
            ctx.LineTo(new Point(pts[^1].X, r.Bottom), true, false);
        }
        var fillBrush = new LinearGradientBrush(
            Color.FromArgb(72, AccentColor.R, AccentColor.G, AccentColor.B),
            Color.FromArgb(6, AccentColor.R, AccentColor.G, AccentColor.B),
            90);
        dc.DrawGeometry(fillBrush, null, areaGeo);

        var lineGeo = new StreamGeometry();
        using (var ctx = lineGeo.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            for (int i = 1; i < pts.Count; i++)
                ctx.LineTo(pts[i], true, false);
        }
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(AccentColor), 2.3), lineGeo);

        // Live marker
        var livePt = ToCanvas(Math.Clamp(CurrentTemp, MinTemp, MaxTemp), Math.Clamp(CurrentDuty, MinDuty, MaxDuty));
        var livePen = new Pen(new SolidColorBrush(Color.FromArgb(140, liveColor.R, liveColor.G, liveColor.B)), 1)
        {
            DashStyle = DashStyles.Dot
        };
        dc.DrawLine(livePen, new Point(livePt.X, r.Top), new Point(livePt.X, r.Bottom));
        dc.DrawLine(livePen, new Point(r.Left, livePt.Y), new Point(r.Right, livePt.Y));
        dc.DrawEllipse(new SolidColorBrush(liveColor),
            new Pen(new SolidColorBrush(pointRing), 2),
            livePt, 5.2, 5.2);

        // Control points
        for (int i = 0; i < CurvePoints.Count; i++)
        {
            var p = CurvePoints[i];
            var cp = ToCanvas(p.Temperature, p.SpeedPercent);
            bool active = i == _dragIndex || i == _hoverIndex;
            double radius = active ? 7.2 : 5.2;

            dc.DrawEllipse(
                active ? new SolidColorBrush(pointRing) : new SolidColorBrush(AccentColor),
                new Pen(new SolidColorBrush(active ? AccentColor : pointRing), active ? 2.4 : 2),
                cp, radius, radius);

            if (active)
            {
                var tip = new FormattedText($"{p.Temperature:F0}°C → {p.SpeedPercent:F0}%",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11, new SolidColorBrush(tipText), dpi);
                double tx = Math.Clamp(cp.X - tip.Width / 2, r.Left, r.Right - tip.Width);
                double ty = cp.Y - tip.Height - 12;
                if (ty < r.Top) ty = cp.Y + 12;

                dc.DrawRoundedRectangle(
                    new SolidColorBrush(tipBg),
                    new Pen(new SolidColorBrush(AccentColor), 1),
                    new Rect(tx - 6, ty - 2, tip.Width + 12, tip.Height + 4),
                    5, 5);
                dc.DrawText(tip, new Point(tx, ty));
            }
        }
    }
}
