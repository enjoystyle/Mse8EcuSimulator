using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Mse8EcuSimulator.Services;

public enum DrivingAidMode
{
    RouteAssist = 0,
    FreeMeter = 1
}

public enum DrivingAidRunState
{
    Idle,
    Countdown,
    Running,
    Finished,
    Stopped
}

public enum SpeedFilterMode
{
    Off = 0,
    Sma = 1,
    Ema = 2
}

/// <summary>
/// 輔助騎乘輸入車速平滑濾波器（純記憶體運算，無配置環形緩衝區）。
/// </summary>
public sealed class DrivingSpeedFilter
{
    private const int MaxWindow = 10;
    private readonly double[] _ring = new double[MaxWindow];
    private int _ringHead;
    private int _ringCount;
    private double _ringSum;

    private bool _hasEma;
    private double _emaValue;

    public void Reset()
    {
        Array.Clear(_ring, 0, _ring.Length);
        _ringHead = 0;
        _ringCount = 0;
        _ringSum = 0.0;
        _hasEma = false;
        _emaValue = 0.0;
    }

    public double Filter(double rawValue, SpeedFilterMode mode, int smaWindow, double emaAlpha)
    {
        double v = Math.Max(0.0, rawValue);
        if (mode == SpeedFilterMode.Off)
            return v;

        if (mode == SpeedFilterMode.Sma)
        {
            int win = Math.Clamp(smaWindow, 2, MaxWindow);
            if (_ringCount >= win)
            {
                // 若視窗縮小過，安全重算總和
                if (_ringCount > win)
                {
                    double sum = 0.0;
                    for (int i = 0; i < win - 1; i++)
                    {
                        int idx = (_ringHead - 1 - i + MaxWindow) % MaxWindow;
                        sum += _ring[idx];
                    }
                    _ringSum = sum;
                    _ringCount = win - 1;
                }
                else
                {
                    int oldestIdx = (_ringHead - win + MaxWindow) % MaxWindow;
                    _ringSum -= _ring[oldestIdx];
                    _ringCount--;
                }
            }

            _ring[_ringHead] = v;
            _ringHead = (_ringHead + 1) % MaxWindow;
            _ringCount++;
            _ringSum += v;
            return _ringCount > 0 ? Math.Max(0.0, _ringSum / _ringCount) : v;
        }

        // EMA
        double alpha = Math.Clamp(emaAlpha, 0.10, 1.00);
        if (!_hasEma)
        {
            _emaValue = v;
            _hasEma = true;
        }
        else
        {
            _emaValue = alpha * v + (1.0 - alpha) * _emaValue;
        }
        return Math.Max(0.0, _emaValue);
    }
}

/// <summary>
/// 輔助騎乘圖表外觀與訊號取樣／平滑濾波設定（預設值與現況完全一致）。
/// </summary>
public sealed class DrivingAidStyleSettings
{
    public const string DefaultPanelBgColor = "#111B2E";
    public const string DefaultGridColor = "#5564748B";
    public const double DefaultGridWidth = 1.0;
    public const string DefaultTargetColor = "#FFFFFF";
    public const double DefaultTargetWidth = 2.5;
    public const string DefaultToleranceColor = "#EF4444";
    public const double DefaultToleranceWidth = 2.0;
    public const string DefaultTrailInColor = "#38BDF8";
    public const double DefaultTrailInWidth = 2.2;
    public const string DefaultBaselineColor = "#FACC15";
    public const double DefaultBaselineWidth = 1.8;
    public const string DefaultOverviewFillColor = "#6622C55E";
    public const string DefaultOverviewWindowColor = "#38BDF8";

    // 圖表外觀
    public string PanelBgColor { get; set; } = DefaultPanelBgColor;
    public string GridColor { get; set; } = DefaultGridColor;
    public double GridWidth { get; set; } = DefaultGridWidth;
    public string TargetColor { get; set; } = DefaultTargetColor;
    public double TargetWidth { get; set; } = DefaultTargetWidth;
    public string ToleranceColor { get; set; } = DefaultToleranceColor;
    public double ToleranceWidth { get; set; } = DefaultToleranceWidth;
    public string TrailInColor { get; set; } = DefaultTrailInColor;
    public double TrailInWidth { get; set; } = DefaultTrailInWidth;
    public string BaselineColor { get; set; } = DefaultBaselineColor;
    public double BaselineWidth { get; set; } = DefaultBaselineWidth;
    public string OverviewFillColor { get; set; } = DefaultOverviewFillColor;
    public string OverviewWindowColor { get; set; } = DefaultOverviewWindowColor;

    // 訊號與取樣
    public bool PriorityPollEnabled { get; set; } = false;
    public int PriorityPollIntervalMs { get; set; } = 0; // 0=預設, 50/30/20
    public SpeedFilterMode SpeedFilterMode { get; set; } = SpeedFilterMode.Off;
    public int SmaWindow { get; set; } = 4;
    public double EmaAlpha { get; set; } = 0.50;
    public bool ApplyFilterToStats { get; set; } = false;

    public void ResetToDefaults()
    {
        PanelBgColor = DefaultPanelBgColor;
        GridColor = DefaultGridColor;
        GridWidth = DefaultGridWidth;
        TargetColor = DefaultTargetColor;
        TargetWidth = DefaultTargetWidth;
        ToleranceColor = DefaultToleranceColor;
        ToleranceWidth = DefaultToleranceWidth;
        TrailInColor = DefaultTrailInColor;
        TrailInWidth = DefaultTrailInWidth;
        BaselineColor = DefaultBaselineColor;
        BaselineWidth = DefaultBaselineWidth;
        OverviewFillColor = DefaultOverviewFillColor;
        OverviewWindowColor = DefaultOverviewWindowColor;
        PriorityPollEnabled = false;
        PriorityPollIntervalMs = 0;
        SpeedFilterMode = SpeedFilterMode.Off;
        SmaWindow = 4;
        EmaAlpha = 0.50;
        ApplyFilterToStats = false;
    }

    public void Normalize()
    {
        PanelBgColor = string.IsNullOrWhiteSpace(PanelBgColor) ? DefaultPanelBgColor : PanelBgColor.Trim();
        GridColor = string.IsNullOrWhiteSpace(GridColor) ? DefaultGridColor : GridColor.Trim();
        TargetColor = string.IsNullOrWhiteSpace(TargetColor) ? DefaultTargetColor : TargetColor.Trim();
        ToleranceColor = string.IsNullOrWhiteSpace(ToleranceColor) ? DefaultToleranceColor : ToleranceColor.Trim();
        TrailInColor = string.IsNullOrWhiteSpace(TrailInColor) ? DefaultTrailInColor : TrailInColor.Trim();
        BaselineColor = string.IsNullOrWhiteSpace(BaselineColor) ? DefaultBaselineColor : BaselineColor.Trim();
        OverviewFillColor = string.IsNullOrWhiteSpace(OverviewFillColor) ? DefaultOverviewFillColor : OverviewFillColor.Trim();
        OverviewWindowColor = string.IsNullOrWhiteSpace(OverviewWindowColor) ? DefaultOverviewWindowColor : OverviewWindowColor.Trim();

        GridWidth = ClampWidth(GridWidth, DefaultGridWidth);
        TargetWidth = ClampWidth(TargetWidth, DefaultTargetWidth);
        ToleranceWidth = ClampWidth(ToleranceWidth, DefaultToleranceWidth);
        TrailInWidth = ClampWidth(TrailInWidth, DefaultTrailInWidth);
        BaselineWidth = ClampWidth(BaselineWidth, DefaultBaselineWidth);

        PriorityPollIntervalMs = PriorityPollIntervalMs switch
        {
            20 or 30 or 50 => PriorityPollIntervalMs,
            _ => 0
        };
        if (!Enum.IsDefined(typeof(SpeedFilterMode), SpeedFilterMode))
            SpeedFilterMode = SpeedFilterMode.Off;
        SmaWindow = Math.Clamp(SmaWindow, 2, 10);
        EmaAlpha = double.IsFinite(EmaAlpha) ? Math.Round(Math.Clamp(EmaAlpha, 0.10, 1.00), 2) : 0.50;
    }

    private static double ClampWidth(double w, double fallback) =>
        double.IsFinite(w) && w > 0 ? Math.Round(Math.Clamp(w, 0.5, 6.0), 1) : fallback;

    public DrivingAidStyleSettings Clone() => (DrivingAidStyleSettings)MemberwiseClone();

    public void CopyFrom(DrivingAidStyleSettings other)
    {
        PanelBgColor = other.PanelBgColor;
        GridColor = other.GridColor;
        GridWidth = other.GridWidth;
        TargetColor = other.TargetColor;
        TargetWidth = other.TargetWidth;
        ToleranceColor = other.ToleranceColor;
        ToleranceWidth = other.ToleranceWidth;
        TrailInColor = other.TrailInColor;
        TrailInWidth = other.TrailInWidth;
        BaselineColor = other.BaselineColor;
        BaselineWidth = other.BaselineWidth;
        OverviewFillColor = other.OverviewFillColor;
        OverviewWindowColor = other.OverviewWindowColor;
        PriorityPollEnabled = other.PriorityPollEnabled;
        PriorityPollIntervalMs = other.PriorityPollIntervalMs;
        SpeedFilterMode = other.SpeedFilterMode;
        SmaWindow = other.SmaWindow;
        EmaAlpha = other.EmaAlpha;
        ApplyFilterToStats = other.ApplyFilterToStats;
        Normalize();
    }
}

public sealed partial class DrivingRoutePoint : ObservableObject
{
    [ObservableProperty] private double _timeSec;
    [ObservableProperty] private double _targetSpeedKmh;

    public DrivingRoutePoint() { }

    public DrivingRoutePoint(double timeSec, double targetSpeedKmh)
    {
        _timeSec = timeSec;
        _targetSpeedKmh = targetSpeedKmh;
    }
}

public readonly record struct DrivingTrailSample(double TimeSec, double SpeedKmh, bool IsOutOfBounds);

public sealed record RouteFileInspection(
    string FilePath,
    string[] Headers,
    List<string[]> PreviewRows,
    int ColumnCount,
    bool HasHeaderRow,
    bool RequiresMapping);

public enum RouteSegmentAction
{
    StopZero = 0,   // 停止 (0 km/h)
    HoldSpeed = 1,  // 定速維持
    RampTo = 2      // 加減速至
}

public sealed partial class RouteSegmentItem : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionIndex))]
    [NotifyPropertyChangedFor(nameof(IsTargetSpeedEditable))]
    private RouteSegmentAction _action = RouteSegmentAction.HoldSpeed;

    [ObservableProperty] private double _durationSec = 10.0;
    [ObservableProperty] private double _targetSpeedKmh = 40.0;

    public int ActionIndex
    {
        get => (int)Action;
        set
        {
            Action = (RouteSegmentAction)Math.Clamp(value, 0, 2);
            if (Action == RouteSegmentAction.StopZero)
                TargetSpeedKmh = 0.0;
        }
    }

    public bool IsTargetSpeedEditable => Action != RouteSegmentAction.StopZero;
}

/// <summary>
/// 路線檔存取、解析（支援 .csv / .txt / .asc / .ascii；自動辨識逗號/Tab/空白與標題列）與線性內插。
/// </summary>
public static class DrivingRouteStore
{
    public static string RoutesDirectory => Path.Combine(AppContext.BaseDirectory, "Routes");

    public static void EnsureDirectory()
    {
        if (!Directory.Exists(RoutesDirectory))
            Directory.CreateDirectory(RoutesDirectory);
    }

    private static string[] SplitRouteTokens(string line) =>
        line.Split(new[] { ',', ';', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);

    public static RouteFileInspection InspectFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        var rawLines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("//") && !l.StartsWith(';'))
            .ToList();

        if (rawLines.Count == 0)
            return new RouteFileInspection(filePath, Array.Empty<string>(), new List<string[]>(), 0, false, false);

        var firstTokens = SplitRouteTokens(rawLines[0]);
        bool firstIsNumeric = firstTokens.Length >= 2 &&
                              double.TryParse(firstTokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
                              double.TryParse(firstTokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _);

        bool hasHeader = !firstIsNumeric;
        int colCount = firstTokens.Length;
        int dataStartIdx = hasHeader ? 1 : 0;

        var previewRows = new List<string[]>(5);
        for (int i = dataStartIdx; i < rawLines.Count && previewRows.Count < 5; i++)
        {
            var tokens = SplitRouteTokens(rawLines[i]);
            if (tokens.Length > colCount) colCount = tokens.Length;
            previewRows.Add(tokens);
        }

        string[] headers = new string[colCount];
        for (int c = 0; c < colCount; c++)
        {
            headers[c] = (hasHeader && c < firstTokens.Length && !string.IsNullOrWhiteSpace(firstTokens[c]))
                ? firstTokens[c].Trim().Trim('"')
                : $"Column {c + 1}";
        }

        bool requiresMapping = colCount > 2 || !firstIsNumeric;
        return new RouteFileInspection(filePath, headers, previewRows, colCount, hasHeader, requiresMapping);
    }

    public static List<DrivingRoutePoint> ParseFileWithColumns(string filePath, int timeColIndex, int speedColIndex)
    {
        var points = new List<DrivingRoutePoint>();
        if (timeColIndex < 0 || speedColIndex < 0)
            return points;

        string text = File.ReadAllText(filePath, Encoding.UTF8);
        var lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//") || line.StartsWith(';'))
                continue;

            string[] tokens = SplitRouteTokens(line);
            if (timeColIndex >= tokens.Length || speedColIndex >= tokens.Length)
                continue;

            if (!double.TryParse(tokens[timeColIndex].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double t) ||
                !double.TryParse(tokens[speedColIndex].Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                continue;
            }

            if (double.IsNaN(t) || double.IsInfinity(t) || double.IsNaN(v) || double.IsInfinity(v))
                continue;

            points.Add(new DrivingRoutePoint(Math.Max(0.0, t), Math.Max(0.0, v)));
        }

        return NormalizeSorted(points);
    }

    public static string GetSegmentsSidecarPath(string routeFilePath)
    {
        string dir = Path.GetDirectoryName(routeFilePath) ?? RoutesDirectory;
        string name = Path.GetFileNameWithoutExtension(routeFilePath);
        return Path.Combine(dir, $"{name}.segments.json");
    }

    public static void SaveSegmentsSidecar(string routeFilePath, IEnumerable<RouteSegmentItem> segments)
    {
        var list = segments
            .Select(s => new SegmentSidecarDto
            {
                Action = s.Action.ToString(),
                DurationSec = s.DurationSec,
                TargetSpeedKmh = s.TargetSpeedKmh
            })
            .ToList();

        string sidecarPath = GetSegmentsSidecarPath(routeFilePath);
        string? dir = Path.GetDirectoryName(sidecarPath);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string json = System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(sidecarPath, json, new UTF8Encoding(false));
    }

    public static bool TryLoadSegmentsSidecar(string routeFilePath, out List<RouteSegmentItem> segments)
    {
        segments = new List<RouteSegmentItem>();
        try
        {
            string sidecarPath = GetSegmentsSidecarPath(routeFilePath);
            if (!File.Exists(sidecarPath))
                return false;

            string json = File.ReadAllText(sidecarPath, Encoding.UTF8);
            var list = System.Text.Json.JsonSerializer.Deserialize<List<SegmentSidecarDto>>(json);
            if (list == null || list.Count == 0)
                return false;

            foreach (var dto in list)
            {
                if (!Enum.TryParse<RouteSegmentAction>(dto.Action, ignoreCase: true, out var action))
                    action = RouteSegmentAction.HoldSpeed;
                segments.Add(new RouteSegmentItem
                {
                    Action = action,
                    DurationSec = Math.Max(0.0, dto.DurationSec),
                    TargetSpeedKmh = action == RouteSegmentAction.StopZero ? 0.0 : Math.Max(0.0, dto.TargetSpeedKmh)
                });
            }
            return segments.Count > 0;
        }
        catch
        {
            segments.Clear();
            return false;
        }
    }

    private sealed class SegmentSidecarDto
    {
        public string Action { get; set; } = nameof(RouteSegmentAction.HoldSpeed);
        public double DurationSec { get; set; }
        public double TargetSpeedKmh { get; set; }
    }

    /// <summary>
    /// 由逐秒明細反推分段指令（合併連續停止、等速與相近斜率的線性加減速段）。
    /// </summary>
    public static List<RouteSegmentItem> InferSegmentsFromPoints(IReadOnlyList<DrivingRoutePoint> rawPoints, double slopeTolerance = 0.08)
    {
        var sorted = NormalizeSorted(rawPoints);
        var result = new List<RouteSegmentItem>();
        if (sorted.Count < 2)
            return result;

        RouteSegmentAction? curAction = null;
        double curDuration = 0.0;
        double curSlope = 0.0;
        double curEndSpeed = 0.0;

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            double dt = sorted[i + 1].TimeSec - sorted[i].TimeSec;
            if (dt <= 1e-6) continue;

            double v0 = sorted[i].TargetSpeedKmh;
            double v1 = sorted[i + 1].TargetSpeedKmh;
            double slope = (v1 - v0) / dt;

            RouteSegmentAction action;
            if (v0 <= 0.05 && v1 <= 0.05)
                action = RouteSegmentAction.StopZero;
            else if (Math.Abs(slope) <= slopeTolerance)
                action = RouteSegmentAction.HoldSpeed;
            else
                action = RouteSegmentAction.RampTo;

            bool canMerge = curAction.HasValue && curAction.Value == action &&
                            (action != RouteSegmentAction.RampTo || Math.Abs(slope - curSlope) <= slopeTolerance);

            if (canMerge)
            {
                curDuration += dt;
                curEndSpeed = action == RouteSegmentAction.StopZero ? 0.0 : v1;
                if (action == RouteSegmentAction.RampTo)
                    curSlope = (curSlope + slope) * 0.5;
            }
            else
            {
                if (curAction.HasValue && curDuration > 0)
                {
                    result.Add(new RouteSegmentItem
                    {
                        Action = curAction.Value,
                        DurationSec = Math.Round(curDuration, 2),
                        TargetSpeedKmh = curAction.Value == RouteSegmentAction.StopZero ? 0.0 : Math.Round(curEndSpeed, 2)
                    });
                }

                curAction = action;
                curDuration = dt;
                curSlope = slope;
                curEndSpeed = action == RouteSegmentAction.StopZero ? 0.0 : v1;
            }
        }

        if (curAction.HasValue && curDuration > 0)
        {
            result.Add(new RouteSegmentItem
            {
                Action = curAction.Value,
                DurationSec = Math.Round(curDuration, 2),
                TargetSpeedKmh = curAction.Value == RouteSegmentAction.StopZero ? 0.0 : Math.Round(curEndSpeed, 2)
            });
        }

        return result;
    }

    public static List<DrivingRoutePoint> ExpandSegmentsToPerSecond(IEnumerable<RouteSegmentItem> segments)
    {
        var points = new List<DrivingRoutePoint>();
        double t = 0.0;
        double currentSpeed = 0.0;
        points.Add(new DrivingRoutePoint(0.0, 0.0));

        foreach (var seg in segments)
        {
            double dur = Math.Max(0.0, seg.DurationSec);
            if (dur <= 0.0) continue;

            double startSpeed = currentSpeed;
            double endSpeed = seg.Action switch
            {
                RouteSegmentAction.StopZero => 0.0,
                RouteSegmentAction.HoldSpeed => Math.Max(0.0, seg.TargetSpeedKmh),
                RouteSegmentAction.RampTo => Math.Max(0.0, seg.TargetSpeedKmh),
                _ => currentSpeed
            };

            if (seg.Action == RouteSegmentAction.HoldSpeed)
                startSpeed = endSpeed;

            int wholeSteps = (int)Math.Floor(dur);
            for (int s = 1; s <= wholeSteps; s++)
            {
                double frac = s / dur;
                double v = seg.Action == RouteSegmentAction.RampTo
                    ? startSpeed + (endSpeed - startSpeed) * frac
                    : endSpeed;
                points.Add(new DrivingRoutePoint(Math.Round(t + s, 3), Math.Round(Math.Max(0.0, v), 3)));
            }

            double finalT = Math.Round(t + dur, 3);
            if (points.Count == 0 || Math.Abs(points[^1].TimeSec - finalT) > 1e-6)
                points.Add(new DrivingRoutePoint(finalT, Math.Round(Math.Max(0.0, endSpeed), 3)));
            else
                points[^1].TargetSpeedKmh = Math.Round(Math.Max(0.0, endSpeed), 3);

            t = finalT;
            currentSpeed = endSpeed;
        }

        return NormalizeSorted(points);
    }

    public static List<DrivingRoutePoint> ParseFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseText(text);
    }

    public static List<DrivingRoutePoint> ParseText(string text)
    {
        var points = new List<DrivingRoutePoint>();
        if (string.IsNullOrWhiteSpace(text))
            return points;

        var lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//") || line.StartsWith(';'))
                continue;

            string[] tokens = line.Split(new[] { ',', ';', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
                continue;

            if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double t) ||
                !double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                continue; // 略過標題列或非數值列
            }

            if (double.IsNaN(t) || double.IsInfinity(t) || double.IsNaN(v) || double.IsInfinity(v))
                continue;

            points.Add(new DrivingRoutePoint(Math.Max(0.0, t), Math.Max(0.0, v)));
        }

        return NormalizeSorted(points);
    }

    public static List<DrivingRoutePoint> NormalizeSorted(IEnumerable<DrivingRoutePoint> points)
    {
        var byTime = new SortedDictionary<double, double>();
        foreach (var p in points)
        {
            double t = Math.Max(0.0, p.TimeSec);
            double v = Math.Max(0.0, p.TargetSpeedKmh);
            byTime[t] = v; // 相同時間點保留最後一筆
        }
        return byTime.Select(kv => new DrivingRoutePoint(kv.Key, kv.Value)).ToList();
    }

    public static void SaveToFile(string filePath, IEnumerable<DrivingRoutePoint> points)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var sorted = NormalizeSorted(points);
        bool isTab = string.Equals(Path.GetExtension(filePath), ".txt", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetExtension(filePath), ".asc", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetExtension(filePath), ".ascii", StringComparison.OrdinalIgnoreCase);
        string sep = isTab ? "\t" : ",";

        var sb = new StringBuilder();
        sb.AppendLine($"Time_s{sep}TargetSpeed_kmh");
        foreach (var p in sorted)
        {
            sb.AppendLine($"{p.TimeSec.ToString("G9", CultureInfo.InvariantCulture)}{sep}{p.TargetSpeedKmh.ToString("G9", CultureInfo.InvariantCulture)}");
        }
        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(false));
    }

    public static double ComputeTheoreticalDistanceMeters(IReadOnlyList<DrivingRoutePoint> sortedPoints)
    {
        if (sortedPoints.Count < 2)
            return 0.0;

        double totalMeters = 0.0;
        for (int i = 0; i < sortedPoints.Count - 1; i++)
        {
            double dt = sortedPoints[i + 1].TimeSec - sortedPoints[i].TimeSec;
            if (dt <= 0) continue;
            double avgSpeedMs = (sortedPoints[i].TargetSpeedKmh + sortedPoints[i + 1].TargetSpeedKmh) * 0.5 / 3.6;
            totalMeters += avgSpeedMs * dt;
        }
        return totalMeters;
    }

    public static double InterpolateTargetSpeed(IReadOnlyList<DrivingRoutePoint> sortedPoints, double timeSec)
    {
        int n = sortedPoints.Count;
        if (n == 0) return 0.0;
        if (n == 1) return sortedPoints[0].TargetSpeedKmh;
        if (timeSec <= sortedPoints[0].TimeSec) return sortedPoints[0].TargetSpeedKmh;
        if (timeSec >= sortedPoints[n - 1].TimeSec) return sortedPoints[n - 1].TargetSpeedKmh;

        int lo = 0;
        int hi = n - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            double tm = sortedPoints[mid].TimeSec;
            if (tm < timeSec)
                lo = mid + 1;
            else if (tm > timeSec)
                hi = mid - 1;
            else
                return sortedPoints[mid].TargetSpeedKmh;
        }

        int i0 = Math.Max(0, hi);
        int i1 = Math.Min(n - 1, lo);
        double t0 = sortedPoints[i0].TimeSec;
        double t1 = sortedPoints[i1].TimeSec;
        double span = t1 - t0;
        if (span <= 1e-9) return sortedPoints[i0].TargetSpeedKmh;

        double ratio = (timeSec - t0) / span;
        return sortedPoints[i0].TargetSpeedKmh + (sortedPoints[i1].TargetSpeedKmh - sortedPoints[i0].TargetSpeedKmh) * ratio;
    }

    /// <summary>
    /// 計算含時間容許誤差 (± timeTolSec) 的 2D 誤差包絡線（仿 HORIBA CRSD-7000）。
    /// 在 [t - timeTolSec, t + timeTolSec] 夾限於路線範圍內以約 0.1s 步長取樣：
    /// upper = max(target(τ)) + upperSpeedTolKmh；lower = max(0, min(target(τ)) - lowerSpeedTolKmh)。
    /// </summary>
    public static void GetSpeedEnvelope(
        IReadOnlyList<DrivingRoutePoint> sortedPoints,
        double timeSec,
        double upperSpeedTolKmh,
        double lowerSpeedTolKmh,
        double timeTolSec,
        out double upperKmh,
        out double lowerKmh)
    {
        double uTol = Math.Max(0.0, upperSpeedTolKmh);
        double lTol = Math.Max(0.0, lowerSpeedTolKmh);
        double tTol = Math.Max(0.0, timeTolSec);

        if (sortedPoints.Count == 0)
        {
            upperKmh = uTol;
            lowerKmh = 0.0;
            return;
        }

        if (tTol <= 1e-6 || sortedPoints.Count == 1)
        {
            double tv = InterpolateTargetSpeed(sortedPoints, timeSec);
            upperKmh = tv + uTol;
            lowerKmh = Math.Max(0.0, tv - lTol);
            return;
        }

        double routeMin = sortedPoints[0].TimeSec;
        double routeMax = sortedPoints[^1].TimeSec;
        double tStart = Math.Clamp(timeSec - tTol, routeMin, routeMax);
        double tEnd = Math.Clamp(timeSec + tTol, routeMin, routeMax);

        double minV = InterpolateTargetSpeed(sortedPoints, Math.Clamp(timeSec, routeMin, routeMax));
        double maxV = minV;

        const double step = 0.1;
        for (double tau = tStart; tau <= tEnd; tau += step)
        {
            double v = InterpolateTargetSpeed(sortedPoints, tau);
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        double vEnd = InterpolateTargetSpeed(sortedPoints, tEnd);
        if (vEnd < minV) minV = vEnd;
        if (vEnd > maxV) maxV = vEnd;

        upperKmh = maxV + uTol;
        lowerKmh = Math.Max(0.0, minV - lTol);
    }
}

/// <summary>
/// 輔助騎乘核心計算引擎：
/// - 路線輔助模式：線性內插目標車速、梯形積分距離、絕對軌跡誤差（純偏離總量不互抵）、超限時間與超限距離
/// - 自由計量模式：梯形積分累積距離、經過時間、平均車速
/// </summary>
public sealed class DrivingAidEngine
{
    public List<DrivingRoutePoint> RoutePoints { get; private set; } = new();
    public List<DrivingTrailSample> ActualTrail { get; } = new();

    public DrivingAidMode Mode { get; private set; } = DrivingAidMode.RouteAssist;
    public DrivingAidRunState RunState { get; private set; } = DrivingAidRunState.Idle;

    public double CountdownRemainingSec { get; private set; }
    public double TotalRouteSec { get; private set; }
    public double MaxRouteSpeedKmh { get; private set; }
    public double TheoreticalDistanceMeters { get; private set; }

    public double ElapsedSec { get; private set; }
    public double RemainingSec => Math.Max(0.0, TotalRouteSec - ElapsedSec);

    public double CurrentActualSpeedKmh { get; private set; }
    public double CurrentDisplaySpeedKmh { get; private set; }
    public double CurrentTargetSpeedKmh { get; private set; }
    public bool IsOutOfBounds { get; private set; }

    public double ActualDistanceMeters { get; private set; }
    public double AbsTrajectoryErrorMeters { get; private set; }
    public double OutOfBoundsSec { get; private set; }
    public double OutOfBoundsDistanceMeters { get; private set; }

    public double FreeElapsedSec { get; private set; }
    public double FreeDistanceMeters { get; private set; }
    public double FreeAverageSpeedKmh => FreeElapsedSec > 1e-6 ? (FreeDistanceMeters / FreeElapsedSec) * 3.6 : 0.0;

    private bool _hasPrevRouteSample;
    private double _prevActualSpeedKmh;
    private double _lastTrailTimeSec = -1.0;

    private bool _hasPrevFreeSample;
    private double _prevFreeSpeedKmh;

    public void LoadRoute(IEnumerable<DrivingRoutePoint> points)
    {
        RoutePoints = DrivingRouteStore.NormalizeSorted(points);
        TotalRouteSec = RoutePoints.Count > 0 ? RoutePoints[^1].TimeSec : 0.0;
        MaxRouteSpeedKmh = RoutePoints.Count > 0 ? RoutePoints.Max(p => p.TargetSpeedKmh) : 60.0;
        TheoreticalDistanceMeters = DrivingRouteStore.ComputeTheoreticalDistanceMeters(RoutePoints);
        ResetRoute();
    }

    public void SeekToTime(double timeSec)
    {
        double clamped = TotalRouteSec > 0.0 ? Math.Clamp(timeSec, 0.0, TotalRouteSec) : 0.0;
        ElapsedSec = clamped;
        CurrentTargetSpeedKmh = RoutePoints.Count > 0
            ? DrivingRouteStore.InterpolateTargetSpeed(RoutePoints, clamped)
            : 0.0;
        IsOutOfBounds = false;
    }

    public void Start(DrivingAidMode mode, int countdownSec)
    {
        Mode = mode;
        if (mode == DrivingAidMode.RouteAssist)
        {
            double resumeTime = (RunState == DrivingAidRunState.Finished && ElapsedSec >= TotalRouteSec - 1e-6)
                ? 0.0
                : Math.Clamp(ElapsedSec, 0.0, TotalRouteSec);
            ResetRoute();
            ElapsedSec = resumeTime;
            CurrentTargetSpeedKmh = RoutePoints.Count > 0
                ? DrivingRouteStore.InterpolateTargetSpeed(RoutePoints, resumeTime)
                : 0.0;
        }
        else
        {
            FreeElapsedSec = 0.0;
            FreeDistanceMeters = 0.0;
            _hasPrevFreeSample = false;
        }

        int clamped = Math.Clamp(countdownSec, 0, 30);
        if (clamped > 0)
        {
            CountdownRemainingSec = clamped;
            RunState = DrivingAidRunState.Countdown;
        }
        else
        {
            CountdownRemainingSec = 0.0;
            RunState = DrivingAidRunState.Running;
        }
    }

    public void Stop()
    {
        if (RunState is DrivingAidRunState.Countdown or DrivingAidRunState.Running)
            RunState = DrivingAidRunState.Stopped;
    }

    public void ResetRoute()
    {
        ElapsedSec = 0.0;
        ActualDistanceMeters = 0.0;
        AbsTrajectoryErrorMeters = 0.0;
        OutOfBoundsSec = 0.0;
        OutOfBoundsDistanceMeters = 0.0;
        ActualTrail.Clear();
        _hasPrevRouteSample = false;
        _lastTrailTimeSec = -1.0;
        IsOutOfBounds = false;
        CountdownRemainingSec = 0.0;
        CurrentTargetSpeedKmh = RoutePoints.Count > 0 ? DrivingRouteStore.InterpolateTargetSpeed(RoutePoints, 0.0) : 0.0;
        RunState = DrivingAidRunState.Idle;
    }

    public void ResetFreeCalculation()
    {
        FreeElapsedSec = 0.0;
        FreeDistanceMeters = 0.0;
        _hasPrevFreeSample = false;
        CountdownRemainingSec = 0.0;
        if (RunState != DrivingAidRunState.Running || Mode != DrivingAidMode.FreeMeter)
            RunState = DrivingAidRunState.Idle;
    }

    public void UpdateIdlePreviewSpeed(double actualSpeedKmh, double? displaySpeedKmh = null)
    {
        CurrentActualSpeedKmh = Math.Max(0.0, actualSpeedKmh);
        CurrentDisplaySpeedKmh = Math.Max(0.0, displaySpeedKmh ?? actualSpeedKmh);
    }

    public void Tick(double dtSec, double actualSpeedKmh, double upperTolKmh, double lowerTolKmh, double timeTolSec = 1.0, double? displaySpeedKmh = null)
    {
        double clampedSpeed = Math.Max(0.0, actualSpeedKmh);
        double displayClamped = Math.Max(0.0, displaySpeedKmh ?? clampedSpeed);
        CurrentActualSpeedKmh = clampedSpeed;
        CurrentDisplaySpeedKmh = displayClamped;

        if (dtSec <= 0.0)
            return;

        if (RunState == DrivingAidRunState.Countdown)
        {
            CountdownRemainingSec -= dtSec;
            if (CountdownRemainingSec <= 0.0)
            {
                CountdownRemainingSec = 0.0;
                RunState = DrivingAidRunState.Running;
            }
            return;
        }

        if (RunState != DrivingAidRunState.Running)
            return;

        if (Mode == DrivingAidMode.FreeMeter)
        {
            double prevFree = _hasPrevFreeSample ? _prevFreeSpeedKmh : clampedSpeed;
            FreeDistanceMeters += ((prevFree + clampedSpeed) * 0.5 / 3.6) * dtSec;
            FreeElapsedSec += dtSec;
            _prevFreeSpeedKmh = clampedSpeed;
            _hasPrevFreeSample = true;
            return;
        }

        if (RoutePoints.Count < 2 || TotalRouteSec <= 0.0)
        {
            RunState = DrivingAidRunState.Finished;
            return;
        }

        double stepDt = Math.Min(dtSec, Math.Max(0.0, TotalRouteSec - ElapsedSec));
        if (stepDt <= 0.0)
        {
            RunState = DrivingAidRunState.Finished;
            return;
        }

        double newElapsed = ElapsedSec + stepDt;
        double targetSpeed = DrivingRouteStore.InterpolateTargetSpeed(RoutePoints, newElapsed);
        CurrentTargetSpeedKmh = targetSpeed;

        double prevActual = _hasPrevRouteSample ? _prevActualSpeedKmh : clampedSpeed;
        double stepDistMeters = ((prevActual + clampedSpeed) * 0.5 / 3.6) * stepDt;
        ActualDistanceMeters += stepDistMeters;

        // 純絕對值偏離總量積分（不互相抵消）
        AbsTrajectoryErrorMeters += (Math.Abs(clampedSpeed - targetSpeed) / 3.6) * stepDt;

        DrivingRouteStore.GetSpeedEnvelope(RoutePoints, newElapsed, upperTolKmh, lowerTolKmh, timeTolSec, out double upper, out double lower);
        bool oob = clampedSpeed > upper || clampedSpeed < lower;
        IsOutOfBounds = oob;

        if (oob)
        {
            OutOfBoundsSec += stepDt;
            OutOfBoundsDistanceMeters += stepDistMeters;
        }

        ElapsedSec = newElapsed;
        _prevActualSpeedKmh = clampedSpeed;
        _hasPrevRouteSample = true;

        if (_lastTrailTimeSec < 0 || newElapsed - _lastTrailTimeSec >= 0.08 || newElapsed >= TotalRouteSec)
        {
            ActualTrail.Add(new DrivingTrailSample(newElapsed, displayClamped, oob));
            _lastTrailTimeSec = newElapsed;
        }

        if (ElapsedSec >= TotalRouteSec - 1e-6)
        {
            ElapsedSec = TotalRouteSec;
            RunState = DrivingAidRunState.Finished;
        }
    }
}
