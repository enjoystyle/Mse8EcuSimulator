using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator.Views;

/// <summary>
/// 仿 HORIBA CRSD-7000 的直向捲動式駕駛輔助圖表：
/// - 左側細長「全路線縮圖」（縱軸為完整時間，綠色填滿曲線 + 23 秒視窗高亮框 + 黃色進度線）
/// - 右側主騎乘視窗（橫軸車速 km/h、縱軸時間固定約 23 秒由上往下捲動接近目前基準線；白線目標、紅線上下誤差帶、即時車速游標）
/// </summary>
public sealed class HoribaDrivingAidControl : FrameworkElement
{
    private const double WindowSpanSec = 23.0;
    private const double PastLookbackSec = 3.0;
    private const double FutureLookaheadSec = WindowSpanSec - PastLookbackSec;
    private const double OverviewWidth = 108.0;
    private const double PanelGap = 10.0;

    private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x0B, 0x12, 0x20)));
    private static readonly Brush InBoundsDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)));
    private static readonly Brush OutOfBoundsDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));
    private static readonly Brush CountdownOverlayBg = Freeze(new SolidColorBrush(Color.FromArgb(0xAA, 0x0B, 0x12, 0x20)));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)));
    private static readonly Brush MutedLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)));
    private static readonly Brush WhiteBrush = Freeze(Brushes.White);
    private static readonly Brush WarnBadgeBg = Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)));

    private static readonly Pen BorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)), 1.0));
    private static readonly Pen OverviewLinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), 1.5));
    private static readonly Pen TrailOobPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xF9, 0x73, 0x16)), 2.4) { LineJoin = PenLineJoin.Round });
    private static readonly Pen DotRingPen = Freeze(new Pen(Brushes.White, 2.0));

    // 可自訂外觀的實例化 Brush / Pen（僅於啟動或 ApplyStyle 時重建並 Freeze，嚴禁在 OnRender 配置）
    private Brush _panelBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x1B, 0x2E)));
    private Brush _overviewFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0x22, 0xC5, 0x5E)));
    private Brush _windowHighlightFill = Freeze(new SolidColorBrush(Color.FromArgb(0x33, 0x38, 0xBD, 0xF8)));
    private Pen _gridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0x64, 0x74, 0x8B)), 1.0) { DashStyle = DashStyles.Dot });
    private Pen _targetPen = Freeze(new Pen(Brushes.White, 2.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private Pen _tolerancePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), 2.0) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private Pen _progressLinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)), 2.0));
    private Pen _windowRectPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 1.4));
    private Pen _nowBaselinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)), 1.8));
    private Pen _trailInPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 2.2) { LineJoin = PenLineJoin.Round });

    private static readonly Typeface MonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoBoldTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private WorkstationViewModel? _vm;
    private Rect _lastOverviewRect;
    private Rect _lastMainRect;
    private double _lastWinSpanSec = WindowSpanSec;
    private bool _isScrubbingOverview;
    private bool _isScrubbingMain;
    private Point _dragStartPos;
    private double _dragStartTimeSec;

    // 左側全路線縮圖快取（僅在路線變更、maxSpeed 變更或 OnRenderSizeChanged 時重建）
    private DrawingGroup? _overviewCache;
    private List<DrivingRoutePoint>? _cachedRouteRef;
    private int _cachedRouteCount = -1;
    private Rect _cachedOverviewRect;
    private double _cachedMaxSpeed = -1.0;

    private readonly record struct EnvelopePoint(double TimeSec, double SpeedKmh);

    // 右側主視窗裁剪幾何快取（避免每幀 new RectangleGeometry）
    private RectangleGeometry? _mainClipGeo;
    private Rect _cachedMainClipRect;

    // 固定時間軸 2D 誤差包絡線快取（避免每幀依視窗捲動重新取樣造成折角抖動）
    private EnvelopePoint[] _upperEnvelope = Array.Empty<EnvelopePoint>();
    private EnvelopePoint[] _lowerEnvelope = Array.Empty<EnvelopePoint>();
    private List<DrivingRoutePoint>? _envRouteRef;
    private int _envRouteCount = -1;
    private double _envUpperTol = double.NaN;
    private double _envLowerTol = double.NaN;
    private double _envTimeTol = double.NaN;

    public HoribaDrivingAidControl()
    {
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
        MouseLeftButtonDown += OnControlMouseLeftButtonDown;
        MouseMove += OnControlMouseMove;
        MouseLeftButtonUp += OnControlMouseLeftButtonUp;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _overviewCache = null;
        _mainClipGeo = null;
    }

    public void ApplyStyle(DrivingAidStyleSettings? style)
    {
        var s = style ?? new DrivingAidStyleSettings();
        s.Normalize();

        _panelBgBrush = Freeze(new SolidColorBrush(ParseColor(s.PanelBgColor, Color.FromRgb(0x11, 0x1B, 0x2E))));
        _overviewFillBrush = Freeze(new SolidColorBrush(ParseColor(s.OverviewFillColor, Color.FromArgb(0x66, 0x22, 0xC5, 0x5E))));

        Color winColor = ParseColor(s.OverviewWindowColor, Color.FromRgb(0x38, 0xBD, 0xF8));
        _windowRectPen = Freeze(new Pen(Freeze(new SolidColorBrush(winColor)), 1.4));
        _windowHighlightFill = Freeze(new SolidColorBrush(Color.FromArgb(0x33, winColor.R, winColor.G, winColor.B)));

        _gridPen = Freeze(new Pen(Freeze(new SolidColorBrush(ParseColor(s.GridColor, Color.FromArgb(0x55, 0x64, 0x74, 0x8B)))), s.GridWidth)
        {
            DashStyle = DashStyles.Dot
        });
        _targetPen = Freeze(new Pen(Freeze(new SolidColorBrush(ParseColor(s.TargetColor, Colors.White))), s.TargetWidth)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        });
        _tolerancePen = Freeze(new Pen(Freeze(new SolidColorBrush(ParseColor(s.ToleranceColor, Color.FromRgb(0xEF, 0x44, 0x44)))), s.ToleranceWidth)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        });
        _trailInPen = Freeze(new Pen(Freeze(new SolidColorBrush(ParseColor(s.TrailInColor, Color.FromRgb(0x38, 0xBD, 0xF8)))), s.TrailInWidth)
        {
            LineJoin = PenLineJoin.Round
        });
        Color baseColor = ParseColor(s.BaselineColor, Color.FromRgb(0xFA, 0xCC, 0x15));
        _nowBaselinePen = Freeze(new Pen(Freeze(new SolidColorBrush(baseColor)), s.BaselineWidth));
        _progressLinePen = Freeze(new Pen(Freeze(new SolidColorBrush(baseColor)), Math.Max(1.0, s.BaselineWidth)));

        _overviewCache = null;
        InvalidateVisual();
    }

    public static Color ParseColor(string? text, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        try
        {
            object? obj = ColorConverter.ConvertFromString(text.Trim());
            if (obj is Color c) return c;
        }
        catch { }
        return fallback;
    }

    private void EnsureOverviewCache(List<DrivingRoutePoint> points, double totalSec, double maxSpeed, Rect overviewRect)
    {
        if (_overviewCache != null &&
            ReferenceEquals(_cachedRouteRef, points) &&
            _cachedRouteCount == points.Count &&
            _cachedOverviewRect == overviewRect &&
            Math.Abs(_cachedMaxSpeed - maxSpeed) < 1e-6)
        {
            return;
        }

        var dg = new DrawingGroup();
        using (var dc = dg.Open())
        {
            dc.DrawRectangle(_panelBgBrush, BorderPen, overviewRect);
            if (points.Count >= 2 && totalSec > 0.0)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(overviewRect.Left, overviewRect.Bottom), true, true);
                    foreach (var p in points)
                    {
                        double px = overviewRect.Left + Math.Clamp(p.TargetSpeedKmh / maxSpeed, 0.0, 1.0) * overviewRect.Width;
                        double py = overviewRect.Bottom - Math.Clamp(p.TimeSec / totalSec, 0.0, 1.0) * overviewRect.Height;
                        ctx.LineTo(new Point(px, py), true, false);
                    }
                    ctx.LineTo(new Point(overviewRect.Left, overviewRect.Top), true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(_overviewFillBrush, OverviewLinePen, geo);
            }
        }
        dg.Freeze();

        _overviewCache = dg;
        _cachedRouteRef = points;
        _cachedRouteCount = points.Count;
        _cachedOverviewRect = overviewRect;
        _cachedMaxSpeed = maxSpeed;
    }

    private void EnsureEnvelopeCache(List<DrivingRoutePoint> points, double upperTol, double lowerTol, double timeTol)
    {
        if (ReferenceEquals(_envRouteRef, points) &&
            _envRouteCount == points.Count &&
            Math.Abs(_envUpperTol - upperTol) < 1e-6 &&
            Math.Abs(_envLowerTol - lowerTol) < 1e-6 &&
            Math.Abs(_envTimeTol - timeTol) < 1e-6)
        {
            return;
        }

        _envRouteRef = points;
        _envRouteCount = points.Count;
        _envUpperTol = upperTol;
        _envLowerTol = lowerTol;
        _envTimeTol = timeTol;

        if (points.Count < 2)
        {
            _upperEnvelope = Array.Empty<EnvelopePoint>();
            _lowerEnvelope = Array.Empty<EnvelopePoint>();
            return;
        }

        double routeMin = points[0].TimeSec;
        double routeMax = points[^1].TimeSec;
        double totalSec = Math.Max(0.0, routeMax - routeMin);
        double step = totalSec > 1800.0 ? Math.Max(0.1, totalSec / 18000.0) : 0.1;

        var rawTimes = new List<double>(points.Count * (timeTol > 1e-6 ? 3 : 1) + (int)(totalSec / step) + 2);

        for (int i = 0; i < points.Count; i++)
        {
            double pt = points[i].TimeSec;
            rawTimes.Add(pt);
            if (timeTol > 1e-6)
            {
                rawTimes.Add(Math.Clamp(pt - timeTol, routeMin, routeMax));
                rawTimes.Add(Math.Clamp(pt + timeTol, routeMin, routeMax));
            }
        }

        for (double t = routeMin; t < routeMax; t += step)
            rawTimes.Add(t);
        rawTimes.Add(routeMax);

        rawTimes.Sort();

        // 去重（間距小於 1e-4 秒視為同一時間點）
        const double eps = 1e-4;
        var times = new List<double>(rawTimes.Count);
        double prev = double.NegativeInfinity;
        for (int i = 0; i < rawTimes.Count; i++)
        {
            double cur = rawTimes[i];
            if (cur - prev > eps)
            {
                times.Add(cur);
                prev = cur;
            }
        }

        var upper = new EnvelopePoint[times.Count];
        var lower = new EnvelopePoint[times.Count];
        for (int i = 0; i < times.Count; i++)
        {
            double t = times[i];
            DrivingRouteStore.GetSpeedEnvelope(points, t, upperTol, lowerTol, timeTol, out double uv, out double lv);
            upper[i] = new EnvelopePoint(t, uv);
            lower[i] = new EnvelopePoint(t, lv);
        }

        _upperEnvelope = upper;
        _lowerEnvelope = lower;
    }

    private static int FindRouteStartIndex(IReadOnlyList<DrivingRoutePoint> list, double targetTime)
    {
        int n = list.Count;
        if (n <= 1) return 0;
        int lo = 0;
        int hi = n - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (list[mid].TimeSec < targetTime)
                lo = mid + 1;
            else
                hi = mid;
        }
        return Math.Max(0, lo - 1);
    }

    private static int FindEnvelopeStartIndex(EnvelopePoint[] list, double targetTime)
    {
        int n = list.Length;
        if (n <= 1) return 0;
        int lo = 0;
        int hi = n - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (list[mid].TimeSec < targetTime)
                lo = mid + 1;
            else
                hi = mid;
        }
        return Math.Max(0, lo - 1);
    }

    private static int FindTrailStartIndex(IReadOnlyList<DrivingTrailSample> trail, double targetTime)
    {
        int n = trail.Count;
        if (n <= 1) return 0;
        int lo = 0;
        int hi = n - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (trail[mid].TimeSec < targetTime)
                lo = mid + 1;
            else
                hi = mid;
        }
        // 多保留前 1 點確保跨視窗邊界線段連續
        return Math.Max(0, lo - 1);
    }

    private bool CanScrub =>
        _vm != null && !_vm.IsRideDragLocked && !_vm.IsRideRunningOrCountdown && _vm.RideEngine.TotalRouteSec > 0;

    private void OnControlMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!CanScrub || _vm == null) return;
        Point pos = e.GetPosition(this);
        if (_lastOverviewRect.Contains(pos))
        {
            _isScrubbingOverview = true;
            CaptureMouse();
            SeekFromOverviewY(pos.Y);
            e.Handled = true;
        }
        else if (_lastMainRect.Contains(pos))
        {
            _isScrubbingMain = true;
            _dragStartPos = pos;
            _dragStartTimeSec = _vm.RideEngine.ElapsedSec;
            CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnControlMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm == null || (!_isScrubbingOverview && !_isScrubbingMain)) return;
        Point pos = e.GetPosition(this);
        if (_isScrubbingOverview)
        {
            SeekFromOverviewY(pos.Y);
            e.Handled = true;
        }
        else if (_isScrubbingMain && _lastMainRect.Height > 0)
        {
            double deltaY = pos.Y - _dragStartPos.Y;
            double deltaT = (deltaY / _lastMainRect.Height) * _lastWinSpanSec;
            _vm.SeekRideToTime(_dragStartTimeSec + deltaT);
            e.Handled = true;
        }
    }

    private void OnControlMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isScrubbingOverview && !_isScrubbingMain) return;
        _isScrubbingOverview = false;
        _isScrubbingMain = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SeekFromOverviewY(double y)
    {
        if (_vm == null || _lastOverviewRect.Height <= 0) return;
        double ratio = Math.Clamp((_lastOverviewRect.Bottom - y) / _lastOverviewRect.Height, 0.0, 1.0);
        _vm.SeekRideToTime(ratio * _vm.RideEngine.TotalRouteSec);
    }

    private static SolidColorBrush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    private static Pen Freeze(Pen p)
    {
        p.Freeze();
        return p;
    }

    public void UpdateFromViewModel(WorkstationViewModel? vm)
    {
        _vm = vm;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 20 || h <= 20) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        double pad = 8.0;
        var overviewRect = new Rect(pad, pad + 18, OverviewWidth, Math.Max(40, h - pad * 2 - 42));
        double mainX = overviewRect.Right + PanelGap + 36;
        var mainRect = new Rect(mainX, pad + 18, Math.Max(60, w - mainX - pad - 8), Math.Max(40, h - pad * 2 - 42));
        _lastOverviewRect = overviewRect;
        _lastMainRect = mainRect;

        var engine = _vm?.RideEngine;
        var points = engine?.RoutePoints ?? new List<DrivingRoutePoint>();
        double totalSec = engine?.TotalRouteSec ?? 0.0;
        double elapsedSec = engine?.ElapsedSec ?? 0.0;
        double upperTol = Math.Max(0.0, _vm?.RideUpperTolKmh ?? 2.0);
        double lowerTol = Math.Max(0.0, _vm?.RideLowerTolKmh ?? 2.0);
        double timeTol = Math.Clamp(_vm?.RideTimeTolSec ?? 1.0, 0.0, 5.0);
        double manualMax = _vm?.RideSpeedMaxManual ?? 0.0;
        double maxRouteSpeed = engine?.MaxRouteSpeedKmh ?? 60.0;
        double maxSpeed = manualMax > 0
            ? Math.Max(20.0, manualMax)
            : Math.Max(60.0, Math.Ceiling((maxRouteSpeed + upperTol + 5.0) / 20.0) * 20.0);
        bool fullRouteMode = _vm?.RideShowFullRouteView ?? false;

        // 標題列
        DrawText(dc, "全路線", new Point(overviewRect.Left + 30, pad), 11, LabelBrush, dpi, MonoBoldTypeface);
        string mainTitle = fullRouteMode ? "主視窗：全路線檢視" : "主視窗：跟車捲動 (23 秒)";
        DrawText(dc, mainTitle, new Point(mainRect.Left, pad), 11, LabelBrush, dpi, MonoBoldTypeface);

        // 繪製主視窗外框與底色
        dc.DrawRectangle(_panelBgBrush, BorderPen, mainRect);

        // === 左側：全路線縮圖（使用凍結 DrawingGroup 快取） ===
        double winMinT = fullRouteMode ? 0.0 : elapsedSec - PastLookbackSec;
        double winMaxT = fullRouteMode ? Math.Max(WindowSpanSec, totalSec) : elapsedSec + FutureLookaheadSec;

        EnsureOverviewCache(points, totalSec, maxSpeed, overviewRect);
        if (_overviewCache != null)
            dc.DrawDrawing(_overviewCache);

        if (points.Count >= 2 && totalSec > 0.0)
        {
            // 23s 視窗高亮框
            double hBot = overviewRect.Bottom - Math.Clamp(winMinT / totalSec, 0.0, 1.0) * overviewRect.Height;
            double hTop = overviewRect.Bottom - Math.Clamp(winMaxT / totalSec, 0.0, 1.0) * overviewRect.Height;
            var hlRect = new Rect(overviewRect.Left, Math.Min(hTop, hBot), overviewRect.Width, Math.Max(2.0, Math.Abs(hBot - hTop)));
            dc.DrawRectangle(_windowHighlightFill, _windowRectPen, hlRect);

            // 當前進度黃色水平線
            double progY = overviewRect.Bottom - Math.Clamp(elapsedSec / totalSec, 0.0, 1.0) * overviewRect.Height;
            dc.DrawLine(_progressLinePen, new Point(overviewRect.Left, progY), new Point(overviewRect.Right, progY));
        }
        else
        {
            DrawText(dc, "無路線", new Point(overviewRect.Left + 28, overviewRect.Top + overviewRect.Height * 0.45), 11, MutedLabelBrush, dpi, MonoTypeface);
        }

        // === 右側：主騎乘視窗 ===
        // 垂直車速網格線 (X 軸 = km/h)
        double speedStep = maxSpeed <= 80 ? 10.0 : (maxSpeed <= 160 ? 20.0 : 40.0);
        for (double s = 0; s <= maxSpeed + 0.01; s += speedStep)
        {
            double x = mainRect.Left + (s / maxSpeed) * mainRect.Width;
            dc.DrawLine(_gridPen, new Point(x, mainRect.Top), new Point(x, mainRect.Bottom));
            DrawText(dc, s.ToString("F0", CultureInfo.InvariantCulture), new Point(x - 10, mainRect.Bottom + 4), 10.5, LabelBrush, dpi, MonoTypeface);
        }
        DrawText(dc, "km/h", new Point(mainRect.Right - 28, mainRect.Bottom + 18), 10, MutedLabelBrush, dpi, MonoTypeface);

        // 水平時間網格線 (Y 軸 = 秒)
        double tSpan = Math.Max(1.0, winMaxT - winMinT);
        _lastWinSpanSec = tSpan;
        double tStep = fullRouteMode ? Math.Max(5.0, Math.Ceiling(tSpan / 8.0 / 5.0) * 5.0) : 5.0;
        double firstT = Math.Ceiling(winMinT / tStep) * tStep;
        for (double t = firstT; t <= winMaxT + 0.01; t += tStep)
        {
            if (t < 0) continue;
            double y = mainRect.Bottom - ((t - winMinT) / tSpan) * mainRect.Height;
            dc.DrawLine(_gridPen, new Point(mainRect.Left, y), new Point(mainRect.Right, y));
            DrawText(dc, $"{t:F0}s", new Point(mainRect.Left - 33, y - 6), 10, LabelBrush, dpi, MonoTypeface);
        }

        if (points.Count >= 2 && totalSec > 0.0)
        {
            if (_mainClipGeo == null || _cachedMainClipRect != mainRect)
            {
                _mainClipGeo = new RectangleGeometry(mainRect);
                _mainClipGeo.Freeze();
                _cachedMainClipRect = mainRect;
            }
            dc.PushClip(_mainClipGeo);

            // 僅繪製可見視窗範圍（使用固定時間軸預計算包絡線與二分搜尋，前後各保留 1 點確保連續且不抖動）
            EnsureEnvelopeCache(points, upperTol, lowerTol, timeTol);

            if (_upperEnvelope.Length >= 2)
            {
                int startIdx = FindEnvelopeStartIndex(_upperEnvelope, winMinT);
                var upperGeo = new StreamGeometry();
                var lowerGeo = new StreamGeometry();

                using (var uCtx = upperGeo.Open())
                using (var lCtx = lowerGeo.Open())
                {
                    bool first = true;
                    for (int i = startIdx; i < _upperEnvelope.Length; i++)
                    {
                        var up = _upperEnvelope[i];
                        var lp = _lowerEnvelope[i];
                        double py = mainRect.Bottom - ((up.TimeSec - winMinT) / tSpan) * mainRect.Height;
                        double pxu = mainRect.Left + Math.Clamp(up.SpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
                        double pxl = mainRect.Left + Math.Clamp(lp.SpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;

                        if (first)
                        {
                            uCtx.BeginFigure(new Point(pxu, py), false, false);
                            lCtx.BeginFigure(new Point(pxl, py), false, false);
                            first = false;
                        }
                        else
                        {
                            uCtx.LineTo(new Point(pxu, py), true, false);
                            lCtx.LineTo(new Point(pxl, py), true, false);
                        }

                        if (up.TimeSec > winMaxT) break;
                    }
                }
                upperGeo.Freeze();
                lowerGeo.Freeze();
                dc.DrawGeometry(null, _tolerancePen, upperGeo);
                dc.DrawGeometry(null, _tolerancePen, lowerGeo);
            }

            {
                int startIdx = FindRouteStartIndex(points, winMinT);
                var targetGeo = new StreamGeometry();
                using (var tCtx = targetGeo.Open())
                {
                    bool first = true;
                    for (int i = startIdx; i < points.Count; i++)
                    {
                        var pt = points[i];
                        double py = mainRect.Bottom - ((pt.TimeSec - winMinT) / tSpan) * mainRect.Height;
                        double pxt = mainRect.Left + Math.Clamp(pt.TargetSpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;

                        if (first)
                        {
                            tCtx.BeginFigure(new Point(pxt, py), false, false);
                            first = false;
                        }
                        else
                        {
                            tCtx.LineTo(new Point(pxt, py), true, false);
                        }

                        if (pt.TimeSec > winMaxT) break;
                    }
                }
                targetGeo.Freeze();
                dc.DrawGeometry(null, _targetPen, targetGeo);
            }

            // 繪製實際車速軌跡線（二分搜尋定位可見視窗起點，前後各留 1 點保持線段連續）
            var trail = engine!.ActualTrail;
            if (trail.Count >= 2)
            {
                int startIdx = Math.Max(1, FindTrailStartIndex(trail, winMinT) + 1);
                for (int i = startIdx; i < trail.Count; i++)
                {
                    var s0 = trail[i - 1];
                    var s1 = trail[i];
                    if (s0.TimeSec > winMaxT) break;
                    if (s1.TimeSec < winMinT) continue;

                    double x0 = mainRect.Left + Math.Clamp(s0.SpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
                    double y0 = mainRect.Bottom - ((s0.TimeSec - winMinT) / tSpan) * mainRect.Height;
                    double x1 = mainRect.Left + Math.Clamp(s1.SpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
                    double y1 = mainRect.Bottom - ((s1.TimeSec - winMinT) / tSpan) * mainRect.Height;
                    dc.DrawLine(s1.IsOutOfBounds ? TrailOobPen : _trailInPen, new Point(x0, y0), new Point(x1, y1));
                }
            }

            // 繪製當前時間基準線 (NOW) 與實際車速游標圓點
            double nowY = mainRect.Bottom - ((elapsedSec - winMinT) / tSpan) * mainRect.Height;
            if (nowY >= mainRect.Top - 1 && nowY <= mainRect.Bottom + 1)
            {
                dc.DrawLine(_nowBaselinePen, new Point(mainRect.Left, nowY), new Point(mainRect.Right, nowY));
                double curX = mainRect.Left + Math.Clamp(engine.CurrentDisplaySpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
                bool oob = engine.IsOutOfBounds;
                dc.DrawEllipse(oob ? OutOfBoundsDotBrush : InBoundsDotBrush, DotRingPen, new Point(curX, nowY), 7.5, 7.5);

                if (oob)
                {
                    var badgeRect = new Rect(mainRect.Right - 96, mainRect.Top + 6, 90, 22);
                    dc.DrawRoundedRectangle(WarnBadgeBg, null, badgeRect, 4, 4);
                    DrawText(dc, "⚠ 超出範圍", new Point(badgeRect.Left + 8, badgeRect.Top + 3), 11, WhiteBrush, dpi, MonoBoldTypeface);
                }
            }

            dc.Pop();
        }
        else
        {
            DrawText(dc, "請匯入路線檔 (.csv / .txt / .asc) 或點擊「編輯路線」建立測試路線",
                new Point(mainRect.Left + 24, mainRect.Top + mainRect.Height * 0.46), 13, MutedLabelBrush, dpi, MonoBoldTypeface);
        }

        // 解鎖拖拉狀態提示（即時顯示基準線秒數與目標車速）
        if (engine != null && _vm != null && !_vm.IsRideDragLocked && !_vm.IsRideRunningOrCountdown && engine.TotalRouteSec > 0)
        {
            string scrubText = $"🔓 拖拉預覽｜t = {engine.ElapsedSec:F1} s｜目標 = {engine.CurrentTargetSpeedKmh:F1} km/h";
            DrawText(dc, scrubText, new Point(mainRect.Left + 8, mainRect.Top + 6), 11, _progressLinePen.Brush, dpi, MonoBoldTypeface);
        }

        // 倒數大字覆蓋層
        if (engine != null && engine.RunState == DrivingAidRunState.Countdown)
        {
            dc.DrawRectangle(CountdownOverlayBg, null, mainRect);
            string cdText = Math.Ceiling(engine.CountdownRemainingSec).ToString("F0", CultureInfo.InvariantCulture);
            var ft = new FormattedText(cdText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoBoldTypeface, 72, _progressLinePen.Brush, dpi);
            dc.DrawText(ft, new Point(mainRect.Left + (mainRect.Width - ft.Width) * 0.5, mainRect.Top + (mainRect.Height - ft.Height) * 0.5 - 10));
            DrawText(dc, "準備開始...", new Point(mainRect.Left + mainRect.Width * 0.5 - 38, mainRect.Top + mainRect.Height * 0.5 + 36), 13, WhiteBrush, dpi, MonoBoldTypeface);
        }
    }

    private static void DrawText(DrawingContext dc, string text, Point origin, double size, Brush brush, double dpi, Typeface typeface)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush, dpi);
        dc.DrawText(ft, origin);
    }
}
