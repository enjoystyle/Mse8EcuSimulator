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
    private static readonly Brush PanelBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x11, 0x1B, 0x2E)));
    private static readonly Brush OverviewFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0x22, 0xC5, 0x5E)));
    private static readonly Brush WindowHighlightFill = Freeze(new SolidColorBrush(Color.FromArgb(0x33, 0x38, 0xBD, 0xF8)));
    private static readonly Brush InBoundsDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)));
    private static readonly Brush OutOfBoundsDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));
    private static readonly Brush CountdownOverlayBg = Freeze(new SolidColorBrush(Color.FromArgb(0xAA, 0x0B, 0x12, 0x20)));
    private static readonly Brush LabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)));
    private static readonly Brush MutedLabelBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)));
    private static readonly Brush WhiteBrush = Freeze(Brushes.White);
    private static readonly Brush WarnBadgeBg = Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)));

    private static readonly Pen BorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)), 1.0));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0x64, 0x74, 0x8B)), 1.0) { DashStyle = DashStyles.Dot });
    private static readonly Pen TargetPen = Freeze(new Pen(Brushes.White, 2.8) { LineJoin = PenLineJoin.Round });
    private static readonly Pen TolerancePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), 1.8) { LineJoin = PenLineJoin.Round });
    private static readonly Pen OverviewLinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), 1.5));
    private static readonly Pen ProgressLinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)), 2.0));
    private static readonly Pen WindowRectPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 1.4));
    private static readonly Pen NowBaselinePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)), 1.8));
    private static readonly Pen TrailInPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)), 2.2) { LineJoin = PenLineJoin.Round });
    private static readonly Pen TrailOobPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xF9, 0x73, 0x16)), 2.4) { LineJoin = PenLineJoin.Round });
    private static readonly Pen DotRingPen = Freeze(new Pen(Brushes.White, 2.0));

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

    public HoribaDrivingAidControl()
    {
        MouseLeftButtonDown += OnControlMouseLeftButtonDown;
        MouseMove += OnControlMouseMove;
        MouseLeftButtonUp += OnControlMouseLeftButtonUp;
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

        // 繪製外框與底色
        dc.DrawRectangle(PanelBgBrush, BorderPen, overviewRect);
        dc.DrawRectangle(PanelBgBrush, BorderPen, mainRect);

        // === 左側：全路線縮圖 ===
        double winMinT = fullRouteMode ? 0.0 : elapsedSec - PastLookbackSec;
        double winMaxT = fullRouteMode ? Math.Max(WindowSpanSec, totalSec) : elapsedSec + FutureLookaheadSec;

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
            dc.DrawGeometry(OverviewFillBrush, OverviewLinePen, geo);

            // 23s 視窗高亮框
            double hBot = overviewRect.Bottom - Math.Clamp(winMinT / totalSec, 0.0, 1.0) * overviewRect.Height;
            double hTop = overviewRect.Bottom - Math.Clamp(winMaxT / totalSec, 0.0, 1.0) * overviewRect.Height;
            var hlRect = new Rect(overviewRect.Left, Math.Min(hTop, hBot), overviewRect.Width, Math.Max(2.0, Math.Abs(hBot - hTop)));
            dc.DrawRectangle(WindowHighlightFill, WindowRectPen, hlRect);

            // 當前進度黃色水平線
            double progY = overviewRect.Bottom - Math.Clamp(elapsedSec / totalSec, 0.0, 1.0) * overviewRect.Height;
            dc.DrawLine(ProgressLinePen, new Point(overviewRect.Left, progY), new Point(overviewRect.Right, progY));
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
            dc.DrawLine(GridPen, new Point(x, mainRect.Top), new Point(x, mainRect.Bottom));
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
            dc.DrawLine(GridPen, new Point(mainRect.Left, y), new Point(mainRect.Right, y));
            DrawText(dc, $"{t:F0}s", new Point(mainRect.Left - 33, y - 6), 10, LabelBrush, dpi, MonoTypeface);
        }

        if (points.Count >= 2 && totalSec > 0.0)
        {
            dc.PushClip(new RectangleGeometry(mainRect));

            // 以固定時間步長取樣繪製目標線與上下紅線誤差帶（確保內插曲線精準平順）
            double sampleDt = Math.Max(0.2, tSpan / 180.0);
            double drawStart = Math.Max(0.0, winMinT);
            double drawEnd = Math.Min(totalSec, winMaxT);

            if (drawEnd > drawStart)
            {
                var targetGeo = new StreamGeometry();
                var upperGeo = new StreamGeometry();
                var lowerGeo = new StreamGeometry();

                using (var tCtx = targetGeo.Open())
                using (var uCtx = upperGeo.Open())
                using (var lCtx = lowerGeo.Open())
                {
                    bool first = true;
                    for (double t = drawStart; ; t += sampleDt)
                    {
                        double clampedT = Math.Min(t, drawEnd);
                        double tv = DrivingRouteStore.InterpolateTargetSpeed(points, clampedT);
                        DrivingRouteStore.GetSpeedEnvelope(points, clampedT, upperTol, lowerTol, timeTol, out double uv, out double lv);

                        double py = mainRect.Bottom - ((clampedT - winMinT) / tSpan) * mainRect.Height;
                        double pxt = mainRect.Left + Math.Clamp(tv / maxSpeed, 0.0, 1.0) * mainRect.Width;
                        double pxu = mainRect.Left + Math.Clamp(uv / maxSpeed, 0.0, 1.0) * mainRect.Width;
                        double pxl = mainRect.Left + Math.Clamp(lv / maxSpeed, 0.0, 1.0) * mainRect.Width;

                        if (first)
                        {
                            tCtx.BeginFigure(new Point(pxt, py), false, false);
                            uCtx.BeginFigure(new Point(pxu, py), false, false);
                            lCtx.BeginFigure(new Point(pxl, py), false, false);
                            first = false;
                        }
                        else
                        {
                            tCtx.LineTo(new Point(pxt, py), true, false);
                            uCtx.LineTo(new Point(pxu, py), true, false);
                            lCtx.LineTo(new Point(pxl, py), true, false);
                        }

                        if (clampedT >= drawEnd) break;
                    }
                }
                targetGeo.Freeze();
                upperGeo.Freeze();
                lowerGeo.Freeze();

                dc.DrawGeometry(null, TolerancePen, upperGeo);
                dc.DrawGeometry(null, TolerancePen, lowerGeo);
                dc.DrawGeometry(null, TargetPen, targetGeo);
            }

            // 繪製實際車速軌跡線
            var trail = engine!.ActualTrail;
            if (trail.Count >= 2)
            {
                for (int i = 1; i < trail.Count; i++)
                {
                    var s0 = trail[i - 1];
                    var s1 = trail[i];
                    if (s1.TimeSec < winMinT || s0.TimeSec > winMaxT) continue;

                    double x0 = mainRect.Left + Math.Clamp(s0.SpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
                    double y0 = mainRect.Bottom - ((s0.TimeSec - winMinT) / tSpan) * mainRect.Height;
                    double x1 = mainRect.Left + Math.Clamp(s1.SpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
                    double y1 = mainRect.Bottom - ((s1.TimeSec - winMinT) / tSpan) * mainRect.Height;
                    dc.DrawLine(s1.IsOutOfBounds ? TrailOobPen : TrailInPen, new Point(x0, y0), new Point(x1, y1));
                }
            }

            // 繪製當前時間基準線 (NOW) 與實際車速游標圓點
            double nowY = mainRect.Bottom - ((elapsedSec - winMinT) / tSpan) * mainRect.Height;
            if (nowY >= mainRect.Top - 1 && nowY <= mainRect.Bottom + 1)
            {
                dc.DrawLine(NowBaselinePen, new Point(mainRect.Left, nowY), new Point(mainRect.Right, nowY));
                double curX = mainRect.Left + Math.Clamp(engine.CurrentActualSpeedKmh / maxSpeed, 0.0, 1.0) * mainRect.Width;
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
            DrawText(dc, scrubText, new Point(mainRect.Left + 8, mainRect.Top + 6), 11, ProgressLinePen.Brush, dpi, MonoBoldTypeface);
        }

        // 倒數大字覆蓋層
        if (engine != null && engine.RunState == DrivingAidRunState.Countdown)
        {
            dc.DrawRectangle(CountdownOverlayBg, null, mainRect);
            string cdText = Math.Ceiling(engine.CountdownRemainingSec).ToString("F0", CultureInfo.InvariantCulture);
            var ft = new FormattedText(cdText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MonoBoldTypeface, 72, ProgressLinePen.Brush, dpi);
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
