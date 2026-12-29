using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Mse8EcuSimulator.Services;

public enum SteadySamplingState
{
    Off,
    Monitor,
    Ready,
    Run,
    Finish
}

public enum SteadySamplingMode
{
    Manual,
    Auto
}

public enum SamplingConditionType
{
    Numeric = 0,
    Flag = 1
}

public enum NumericCompareOperator
{
    GreaterThan = 0,     // >
    GreaterOrEqual = 1,  // >=
    Equal = 2,           // =
    LessOrEqual = 3,     // <=
    LessThan = 4,        // <
    PlusMinus = 5        // ± (相對於進入穩定時基準值)
}

public sealed class SamplingConditionProfile
{
    public bool Enabled { get; set; } = true;
    public string Type { get; set; } = "Numeric"; // "Numeric" | "Flag"
    public string CustomName { get; set; } = string.Empty;
    public string VariableName { get; set; } = string.Empty;
    public string Operator { get; set; } = ">=";    // ">" | ">=" | "=" | "<=" | "<" | "±"
    public double Value { get; set; }
    public string ToleranceUnit { get; set; } = "Absolute"; // "Absolute" | "Percent"
    public bool ExpectedFlagTrue { get; set; }
}

public sealed partial class SamplingConditionItem : ObservableObject
{
    [ObservableProperty] private bool _enabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeIndex))]
    [NotifyPropertyChangedFor(nameof(IsNumericType))]
    [NotifyPropertyChangedFor(nameof(IsFlagType))]
    [NotifyPropertyChangedFor(nameof(ShowToleranceUnit))]
    private SamplingConditionType _type = SamplingConditionType.Numeric;

    [ObservableProperty] private string _customName = string.Empty;
    [ObservableProperty] private string _variableName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OperatorIndex))]
    [NotifyPropertyChangedFor(nameof(ShowToleranceUnit))]
    private NumericCompareOperator _operator = NumericCompareOperator.GreaterOrEqual;

    [ObservableProperty] private double _value;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToleranceUnitIndex))]
    private AxisToleranceMode _toleranceUnit = AxisToleranceMode.Absolute;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpectedFlagIndex))]
    private bool _expectedFlagTrue;

    public bool IsNumericType => Type == SamplingConditionType.Numeric;
    public bool IsFlagType => Type == SamplingConditionType.Flag;
    public bool ShowToleranceUnit => IsNumericType && Operator == NumericCompareOperator.PlusMinus;

    public int TypeIndex
    {
        get => (int)Type;
        set => Type = value == 1 ? SamplingConditionType.Flag : SamplingConditionType.Numeric;
    }

    public int OperatorIndex
    {
        get => (int)Operator;
        set => Operator = (NumericCompareOperator)Math.Clamp(value, 0, 5);
    }

    public int ToleranceUnitIndex
    {
        get => ToleranceUnit == AxisToleranceMode.Percentage ? 1 : 0;
        set => ToleranceUnit = value == 1 ? AxisToleranceMode.Percentage : AxisToleranceMode.Absolute;
    }

    public int ExpectedFlagIndex
    {
        get => ExpectedFlagTrue ? 0 : 1; // 0=True(1), 1=False(0)
        set => ExpectedFlagTrue = value == 0;
    }

    public SamplingConditionProfile ToProfile() => new()
    {
        Enabled = Enabled,
        Type = Type == SamplingConditionType.Flag ? "Flag" : "Numeric",
        CustomName = CustomName ?? string.Empty,
        VariableName = VariableName,
        Operator = FormatOperator(Operator),
        Value = Value,
        ToleranceUnit = ToleranceUnit == AxisToleranceMode.Percentage ? "Percent" : "Absolute",
        ExpectedFlagTrue = ExpectedFlagTrue
    };

    public static SamplingConditionItem FromProfile(SamplingConditionProfile p)
    {
        bool isFlag = string.Equals(p.Type, "Flag", StringComparison.OrdinalIgnoreCase);
        var op = (p.Operator ?? ">=").Trim() switch
        {
            ">" => NumericCompareOperator.GreaterThan,
            ">=" => NumericCompareOperator.GreaterOrEqual,
            "=" or "==" => NumericCompareOperator.Equal,
            "<=" => NumericCompareOperator.LessOrEqual,
            "<" => NumericCompareOperator.LessThan,
            "±" or "+/-" => NumericCompareOperator.PlusMinus,
            _ => NumericCompareOperator.GreaterOrEqual
        };
        var unit = string.Equals(p.ToleranceUnit, "Percent", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p.ToleranceUnit, "Percentage", StringComparison.OrdinalIgnoreCase) ||
                   p.ToleranceUnit == "%"
            ? AxisToleranceMode.Percentage
            : AxisToleranceMode.Absolute;

        return new SamplingConditionItem
        {
            Enabled = p.Enabled,
            Type = isFlag ? SamplingConditionType.Flag : SamplingConditionType.Numeric,
            CustomName = p.CustomName ?? string.Empty,
            VariableName = p.VariableName ?? string.Empty,
            Operator = op,
            Value = p.Value,
            ToleranceUnit = unit,
            ExpectedFlagTrue = p.ExpectedFlagTrue
        };
    }

    public static List<SamplingConditionItem> CreateDefaults() => new()
    {
        new SamplingConditionItem
        {
            Enabled = true,
            Type = SamplingConditionType.Numeric,
            CustomName = "水溫",
            VariableName = "tmot",
            Operator = NumericCompareOperator.GreaterOrEqual,
            Value = 80.0,
            ToleranceUnit = AxisToleranceMode.Absolute
        },
        new SamplingConditionItem
        {
            Enabled = true,
            Type = SamplingConditionType.Numeric,
            CustomName = "轉速",
            VariableName = "nmot_w",
            Operator = NumericCompareOperator.PlusMinus,
            Value = 50.0,
            ToleranceUnit = AxisToleranceMode.Absolute
        },
        new SamplingConditionItem
        {
            Enabled = true,
            Type = SamplingConditionType.Numeric,
            CustomName = "節氣門",
            VariableName = "wdkba_w",
            Operator = NumericCompareOperator.PlusMinus,
            Value = 2.0,
            ToleranceUnit = AxisToleranceMode.Percentage
        },
        new SamplingConditionItem
        {
            Enabled = true,
            Type = SamplingConditionType.Flag,
            CustomName = "斷油旗標",
            VariableName = "B_sa",
            ExpectedFlagTrue = false
        }
    };

    public static string FormatOperator(NumericCompareOperator op) => op switch
    {
        NumericCompareOperator.GreaterThan => ">",
        NumericCompareOperator.GreaterOrEqual => ">=",
        NumericCompareOperator.Equal => "=",
        NumericCompareOperator.LessOrEqual => "<=",
        NumericCompareOperator.LessThan => "<",
        NumericCompareOperator.PlusMinus => "±",
        _ => ">="
    };
}

public sealed class SamplingListDefinition
{
    public string Name { get; set; } = string.Empty;
    public List<string> Variables { get; set; } = new();
}

public sealed record SteadySamplingConfig(
    double ReadyDurationSec,
    double RunDurationSec,
    int MaxRepeatsPerCondition,
    string PointVarA,
    double PointTolA,
    AxisToleranceMode PointTolModeA,
    string PointVarB,
    double PointTolB,
    AxisToleranceMode PointTolModeB,
    bool EnablePointA = true,
    bool EnablePointB = true,
    bool EnablePointSpeed = false,
    string PointVarSpeed = "",
    double PointTolSpeed = 2.0,
    AxisToleranceMode PointTolModeSpeed = AxisToleranceMode.Absolute)
{
    public bool HasAnyPointAnchorEnabled => EnablePointA || EnablePointB || EnablePointSpeed;
}

public sealed class SteadySamplingRecord
{
    public int Sequence { get; init; }
    public string Timestamp { get; init; } = string.Empty;
    public string ModeLabel { get; init; } = string.Empty;
    public string ListName { get; init; } = string.Empty;
    public double XValue { get; init; }
    public double YValue { get; init; }
    public double? CoolantTemp { get; init; }
    public int SampleCount { get; init; }
    public double DurationSec { get; init; }
    public Dictionary<string, double> Averages { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 獨立管理執行目錄下 SamplingLists\*.json 的取值清單檔（不與主配置檔混合）。
/// </summary>
public static class SamplingListStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ListsDirectory => Path.Combine(AppContext.BaseDirectory, "SamplingLists");

    public static void EnsureDirectory()
    {
        if (!Directory.Exists(ListsDirectory))
            Directory.CreateDirectory(ListsDirectory);
    }

    public static string SanitizeName(string? name)
    {
        string raw = (name ?? string.Empty).Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
            raw = raw.Replace(c, '_');
        return raw.Trim();
    }

    public static List<string> ListAvailableNames()
    {
        try
        {
            EnsureDirectory();
            return Directory.EnumerateFiles(ListsDirectory, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    public static bool TryLoad(string? name, out SamplingListDefinition? definition, out string? error)
    {
        definition = null;
        error = null;

        string safeName = SanitizeName(name);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            error = "清單名稱為空";
            return false;
        }

        string path = Path.Combine(ListsDirectory, $"{safeName}.json");
        if (!File.Exists(path))
        {
            error = $"找不到清單檔案：{safeName}.json";
            return false;
        }

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<SamplingListDefinition>(json);
            if (parsed == null)
            {
                error = $"清單檔案內容為空：{safeName}.json";
                return false;
            }

            parsed.Name = string.IsNullOrWhiteSpace(parsed.Name) ? safeName : parsed.Name.Trim();
            parsed.Variables = (parsed.Variables ?? new List<string>())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            definition = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = $"讀取清單失敗 ({safeName}.json)：{ex.Message}";
            return false;
        }
    }

    public static string Save(SamplingListDefinition definition)
    {
        EnsureDirectory();
        string safeName = SanitizeName(definition.Name);
        if (string.IsNullOrWhiteSpace(safeName))
            throw new ArgumentException("清單名稱不可為空白。", nameof(definition));

        var cleanDef = new SamplingListDefinition
        {
            Name = safeName,
            Variables = (definition.Variables ?? new List<string>())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        string path = Path.Combine(ListsDirectory, $"{safeName}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(cleanDef, JsonOptions), new UTF8Encoding(false));
        return safeName;
    }

    public static bool Delete(string? name)
    {
        string safeName = SanitizeName(name);
        if (string.IsNullOrWhiteSpace(safeName))
            return false;

        string path = Path.Combine(ListsDirectory, $"{safeName}.json");
        if (!File.Exists(path))
            return false;

        File.Delete(path);
        return true;
    }
}

/// <summary>
/// 定速取值 4 狀態機（Off / Monitor / Ready / Run / Finish）：
/// - Monitor -> Ready（工況就緒）-> Run（連續取樣平均）-> Finish（完成）
/// - Ready 或 Run 期間若超出容許範圍、斷油或水溫不足，立刻退回 Monitor 並捨棄未完成取樣。
/// - 手動模式完成後停在 Finish 等待下次手動觸發；自動模式支援同工況上限保護，離開工況後才重置計數。
/// </summary>
public sealed class SteadySamplingEngine
{
    public SteadySamplingState State { get; private set; } = SteadySamplingState.Off;
    public SteadySamplingMode Mode { get; private set; } = SteadySamplingMode.Manual;
    public double ElapsedInPhaseSec { get; private set; }
    public double TargetPhaseSec { get; private set; }
    public double RemainingSec { get; private set; }
    public double ProgressPct { get; private set; }
    public bool IsConditionLimitReached { get; private set; }
    public int CompletedCountInCurrentCondition => _condCompletedCount;
    public string StatusDetail { get; private set; } = "待機中（定速取值 OFF）";

    private bool _manualCycleArmed;
    private readonly Dictionary<int, double> _pmAnchors = new();
    private bool _hasPointAnchor;
    private double _pointAnchorA;
    private double _pointAnchorB;
    private double _pointAnchorSpeed;
    private int _condCompletedCount;

    private readonly Dictionary<string, (double Sum, int Count)> _varAccum = new(StringComparer.OrdinalIgnoreCase);
    private double _xSum;
    private double _ySum;
    private double _tempSum;
    private int _xyCount;
    private int _tempCount;

    public void SetEnabled(bool enabled, SteadySamplingMode mode)
    {
        Mode = mode;
        ClearAccumulators();
        _pmAnchors.Clear();
        _manualCycleArmed = false;
        IsConditionLimitReached = false;
        ElapsedInPhaseSec = 0;
        TargetPhaseSec = 0;
        RemainingSec = 0;
        ProgressPct = 0;

        if (!enabled)
        {
            _hasPointAnchor = false;
            _condCompletedCount = 0;
            State = SteadySamplingState.Off;
            StatusDetail = "待機中（定速取值 OFF）";
            return;
        }

        State = SteadySamplingState.Monitor;
        StatusDetail = mode == SteadySamplingMode.Manual
            ? "手動待機：點擊「▶ 開始當下工況取值」執行單次循環"
            : "Monitor：等待工況進入穩定範圍...";
    }

    public void SetMode(SteadySamplingMode mode)
    {
        Mode = mode;
        if (State == SteadySamplingState.Off)
            return;

        ClearAccumulators();
        _pmAnchors.Clear();
        _manualCycleArmed = false;
        _hasPointAnchor = false;
        _condCompletedCount = 0;
        IsConditionLimitReached = false;
        ElapsedInPhaseSec = 0;
        TargetPhaseSec = 0;
        RemainingSec = 0;
        ProgressPct = 0;
        State = SteadySamplingState.Monitor;
        StatusDetail = mode == SteadySamplingMode.Manual
            ? "已切換為手動模式：點擊「▶ 開始當下工況取值」執行單次循環"
            : "已切換為自動模式：持續偵測並自動循環取值";
    }

    public void StartManualSingleCycle()
    {
        if (State == SteadySamplingState.Off || Mode != SteadySamplingMode.Manual)
            return;

        ClearAccumulators();
        _pmAnchors.Clear();
        IsConditionLimitReached = false;
        _manualCycleArmed = true;
        ElapsedInPhaseSec = 0;
        TargetPhaseSec = 0;
        RemainingSec = 0;
        ProgressPct = 0;
        State = SteadySamplingState.Monitor;
        StatusDetail = "Monitor（手動單次）：等待工況進入穩定範圍...";
    }

    public void StopCurrentCycle()
    {
        ClearAccumulators();
        _pmAnchors.Clear();
        _manualCycleArmed = false;
        IsConditionLimitReached = false;
        ElapsedInPhaseSec = 0;
        TargetPhaseSec = 0;
        RemainingSec = 0;
        ProgressPct = 0;

        if (State != SteadySamplingState.Off)
        {
            State = SteadySamplingState.Monitor;
            StatusDetail = Mode == SteadySamplingMode.Manual
                ? "已停止／重置（手動待機中）"
                : "已停止／重置（Monitor 等待穩定）";
        }
    }

    public void Tick(
        double dtSec,
        IReadOnlyList<SamplingConditionItem> conditions,
        IReadOnlyList<string> variables,
        Func<string, double?> readVar,
        string listName,
        SteadySamplingConfig cfg,
        int nextSequence,
        out SteadySamplingRecord? completedRecord)
    {
        completedRecord = null;
        if (State == SteadySamplingState.Off)
            return;

        if (Mode == SteadySamplingMode.Manual && !_manualCycleArmed)
            return;

        var activeConditions = conditions.Where(c => c.Enabled).ToList();
        if (activeConditions.Count == 0)
        {
            AbortToMonitor("至少需勾選 1 項穩定條件");
            return;
        }

        // 1. 檢查所有已勾選的離散條件（數值比較 / 旗標）以及確認 ± 條件有讀值
        string? abortReason = EvaluateConditions(activeConditions, readVar, requirePmAnchor: false);
        if (abortReason != null)
        {
            AbortToMonitor(abortReason);
            return;
        }

        double? ptA = !string.IsNullOrWhiteSpace(cfg.PointVarA) ? readVar(cfg.PointVarA.Trim()) : null;
        double? ptB = !string.IsNullOrWhiteSpace(cfg.PointVarB) ? readVar(cfg.PointVarB.Trim()) : null;
        double? ptSpeed = !string.IsNullOrWhiteSpace(cfg.PointVarSpeed) ? readVar(cfg.PointVarSpeed.Trim()) : null;
        double? tempVal = readVar("tmot");
        int maxRepeats = Math.Max(1, cfg.MaxRepeatsPerCondition);

        // 2. 自動模式：檢查獨立工況點座標的「同工況點最多取幾次」上限（3 項全未勾選時略過限制）
        if (Mode == SteadySamplingMode.Auto && cfg.HasAnyPointAnchorEnabled && _hasPointAnchor && _condCompletedCount >= maxRepeats)
        {
            bool stillSamePoint = IsWithinPointAnchor(ptA, ptB, ptSpeed, _pointAnchorA, _pointAnchorB, _pointAnchorSpeed, cfg);
            if (stillSamePoint)
            {
                State = SteadySamplingState.Finish;
                IsConditionLimitReached = true;
                ProgressPct = 100.0;
                RemainingSec = 0.0;
                StatusDetail = $"已達上限，等待切換工況（本工況已完成 {_condCompletedCount}/{maxRepeats} 次）";
                return;
            }

            _hasPointAnchor = false;
            _condCompletedCount = 0;
            IsConditionLimitReached = false;
            _pmAnchors.Clear();
            State = SteadySamplingState.Monitor;
        }

        if (State == SteadySamplingState.Monitor || (Mode == SteadySamplingMode.Auto && State == SteadySamplingState.Finish))
        {
            _pmAnchors.Clear();
            for (int i = 0; i < activeConditions.Count; i++)
            {
                var c = activeConditions[i];
                if (c.IsNumericType && c.Operator == NumericCompareOperator.PlusMinus)
                {
                    double? v = readVar(c.VariableName.Trim());
                    if (v.HasValue)
                        _pmAnchors[i] = v.Value;
                }
            }
            ElapsedInPhaseSec = 0.0;
            TargetPhaseSec = Math.Max(0.1, cfg.ReadyDurationSec);
            RemainingSec = TargetPhaseSec;
            ProgressPct = 0.0;
            State = SteadySamplingState.Ready;
            StatusDetail = $"Ready：已進入穩定範圍（共 {activeConditions.Count} 項條件），維持倒數中...";
            return;
        }

        if (State == SteadySamplingState.Ready)
        {
            string? driftReason = EvaluateConditions(activeConditions, readVar, requirePmAnchor: true);
            if (driftReason != null)
            {
                AbortToMonitor(driftReason);
                return;
            }

            double readyTarget = Math.Max(0.1, cfg.ReadyDurationSec);
            ElapsedInPhaseSec += dtSec;
            TargetPhaseSec = readyTarget;
            RemainingSec = Math.Max(0.0, readyTarget - ElapsedInPhaseSec);
            ProgressPct = Math.Clamp(ElapsedInPhaseSec / readyTarget * 100.0, 0.0, 100.0);
            StatusDetail = $"Ready：穩定維持中 {ElapsedInPhaseSec:F1} / {readyTarget:F1} s";

            if (ElapsedInPhaseSec >= readyTarget)
            {
                ClearAccumulators();
                ElapsedInPhaseSec = 0.0;
                TargetPhaseSec = Math.Max(0.1, cfg.RunDurationSec);
                RemainingSec = TargetPhaseSec;
                ProgressPct = 0.0;
                State = SteadySamplingState.Run;
                AccumulateSample(ptA ?? 0.0, ptB ?? 0.0, tempVal, variables, readVar);
                StatusDetail = $"Run：開始連續取樣（0.0 / {TargetPhaseSec:F1} s，已採 {_xyCount} 筆）";
            }
            return;
        }

        if (State == SteadySamplingState.Run)
        {
            string? driftReason = EvaluateConditions(activeConditions, readVar, requirePmAnchor: true);
            if (driftReason != null)
            {
                AbortToMonitor(driftReason);
                return;
            }

            AccumulateSample(ptA ?? 0.0, ptB ?? 0.0, tempVal, variables, readVar);
            double runTarget = Math.Max(0.1, cfg.RunDurationSec);
            ElapsedInPhaseSec += dtSec;
            TargetPhaseSec = runTarget;
            RemainingSec = Math.Max(0.0, runTarget - ElapsedInPhaseSec);
            ProgressPct = Math.Clamp(ElapsedInPhaseSec / runTarget * 100.0, 0.0, 100.0);
            StatusDetail = $"Run：連續取值平均中 {ElapsedInPhaseSec:F1} / {runTarget:F1} s（已採 {_xyCount} 筆）";

            if (ElapsedInPhaseSec >= runTarget && _xyCount > 0)
            {
                var averages = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _varAccum)
                {
                    if (kv.Value.Count > 0)
                        averages[kv.Key] = kv.Value.Sum / kv.Value.Count;
                }

                double avgA = _xSum / _xyCount;
                double avgB = _ySum / _xyCount;
                double? avgTemp = _tempCount > 0 ? _tempSum / _tempCount : null;
                int sampleCount = _xyCount;

                completedRecord = new SteadySamplingRecord
                {
                    Sequence = nextSequence,
                    Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                    ModeLabel = Mode == SteadySamplingMode.Manual ? "手動" : "自動",
                    ListName = string.IsNullOrWhiteSpace(listName) ? "（未命名）" : listName,
                    XValue = avgA,
                    YValue = avgB,
                    CoolantTemp = avgTemp,
                    SampleCount = sampleCount,
                    DurationSec = runTarget,
                    Averages = averages
                };

                ClearAccumulators();
                _pmAnchors.Clear();

                if (Mode == SteadySamplingMode.Manual)
                {
                    _manualCycleArmed = false;
                    State = SteadySamplingState.Finish;
                    ElapsedInPhaseSec = runTarget;
                    RemainingSec = 0.0;
                    ProgressPct = 100.0;
                    StatusDetail = $"Finish：手動取值完成（#{completedRecord.Sequence}，樣本 {sampleCount} 筆），等待下次手動啟動";
                }
                else if (!cfg.HasAnyPointAnchorEnabled)
                {
                    _hasPointAnchor = false;
                    _condCompletedCount = 0;
                    State = SteadySamplingState.Monitor;
                    IsConditionLimitReached = false;
                    ElapsedInPhaseSec = 0.0;
                    TargetPhaseSec = 0.0;
                    RemainingSec = 0.0;
                    ProgressPct = 0.0;
                    StatusDetail = $"完成 #{completedRecord.Sequence}（未啟用工況點去重），自動返回 Monitor 等待下一輪...";
                }
                else
                {
                    if (_hasPointAnchor && IsWithinPointAnchor(avgA, avgB, ptSpeed, _pointAnchorA, _pointAnchorB, _pointAnchorSpeed, cfg))
                    {
                        _condCompletedCount++;
                    }
                    else
                    {
                        _hasPointAnchor = true;
                        _pointAnchorA = avgA;
                        _pointAnchorB = avgB;
                        _pointAnchorSpeed = ptSpeed ?? 0.0;
                        _condCompletedCount = 1;
                    }

                    if (_condCompletedCount >= maxRepeats)
                    {
                        State = SteadySamplingState.Finish;
                        IsConditionLimitReached = true;
                        ElapsedInPhaseSec = runTarget;
                        RemainingSec = 0.0;
                        ProgressPct = 100.0;
                        StatusDetail = $"已達上限，等待切換工況（本工況已完成 {_condCompletedCount}/{maxRepeats} 次）";
                    }
                    else
                    {
                        State = SteadySamplingState.Monitor;
                        IsConditionLimitReached = false;
                        ElapsedInPhaseSec = 0.0;
                        TargetPhaseSec = 0.0;
                        RemainingSec = 0.0;
                        ProgressPct = 0.0;
                        StatusDetail = $"完成 #{completedRecord.Sequence}（本工況 {_condCompletedCount}/{maxRepeats} 次），自動返回 Monitor 等待下一輪...";
                    }
                }
            }
        }
    }

    private void AbortToMonitor(string reason)
    {
        bool discarded = State is SteadySamplingState.Run;
        if (State is SteadySamplingState.Ready or SteadySamplingState.Run)
        {
            ClearAccumulators();
            _pmAnchors.Clear();
            ElapsedInPhaseSec = 0;
            TargetPhaseSec = 0;
            RemainingSec = 0;
            ProgressPct = 0;
            State = SteadySamplingState.Monitor;
            StatusDetail = discarded
                ? $"{reason}，已退回 Monitor 並捨棄未完成取樣"
                : $"{reason}，已退回 Monitor 重置穩定計時";
        }
        else
        {
            StatusDetail = $"Monitor：{reason}，等待條件恢復...";
        }
    }

    private string? EvaluateConditions(
        IReadOnlyList<SamplingConditionItem> activeConditions,
        Func<string, double?> readVar,
        bool requirePmAnchor)
    {
        for (int i = 0; i < activeConditions.Count; i++)
        {
            var c = activeConditions[i];
            string varName = (c.VariableName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(varName))
                return "有已啟用條件未指定變數名稱";

            double? val = readVar(varName);
            if (!val.HasValue)
                return $"缺少 {varName} 讀值";

            if (c.IsFlagType)
            {
                bool isTrue = Math.Abs(val.Value) >= 0.5;
                if (isTrue != c.ExpectedFlagTrue)
                    return $"{varName} 狀態不符（期望 {(c.ExpectedFlagTrue ? "True(1)" : "False(0)")}）";
            }
            else if (c.Operator == NumericCompareOperator.PlusMinus)
            {
                if (requirePmAnchor)
                {
                    if (!_pmAnchors.TryGetValue(i, out double anchor))
                        return $"{varName} 缺少基準值";
                    if (!IsWithinTolerance(val.Value, anchor, c.Value, c.ToleranceUnit))
                    {
                        string unit = c.ToleranceUnit == AxisToleranceMode.Percentage ? "%" : "";
                        return $"{varName} 超出容許範圍（{val.Value:F2} vs 基準 {anchor:F2} ±{c.Value:G4}{unit}）";
                    }
                }
            }
            else
            {
                if (!CompareNumeric(val.Value, c.Operator, c.Value))
                    return $"{varName} 不符條件（目前 {val.Value:F2}，需 {SamplingConditionItem.FormatOperator(c.Operator)} {c.Value:G5}）";
            }
        }
        return null;
    }

    private static bool IsWithinPointAnchor(
        double? ptA, double? ptB, double? ptSpeed,
        double anchorA, double anchorB, double anchorSpeed,
        SteadySamplingConfig cfg)
    {
        if (!cfg.HasAnyPointAnchorEnabled)
            return false;

        bool checkedAny = false;
        if (cfg.EnablePointA && !string.IsNullOrWhiteSpace(cfg.PointVarA) && ptA.HasValue)
        {
            checkedAny = true;
            if (!IsWithinTolerance(ptA.Value, anchorA, cfg.PointTolA, cfg.PointTolModeA))
                return false;
        }
        if (cfg.EnablePointB && !string.IsNullOrWhiteSpace(cfg.PointVarB) && ptB.HasValue)
        {
            checkedAny = true;
            if (!IsWithinTolerance(ptB.Value, anchorB, cfg.PointTolB, cfg.PointTolModeB))
                return false;
        }
        if (cfg.EnablePointSpeed && !string.IsNullOrWhiteSpace(cfg.PointVarSpeed) && ptSpeed.HasValue)
        {
            checkedAny = true;
            if (!IsWithinTolerance(ptSpeed.Value, anchorSpeed, cfg.PointTolSpeed, cfg.PointTolModeSpeed))
                return false;
        }
        return checkedAny;
    }

    public static bool CompareNumeric(double value, NumericCompareOperator op, double target) => op switch
    {
        NumericCompareOperator.GreaterThan => value > target,
        NumericCompareOperator.GreaterOrEqual => value >= target,
        NumericCompareOperator.Equal => Math.Abs(value - target) <= 1e-6,
        NumericCompareOperator.LessOrEqual => value <= target,
        NumericCompareOperator.LessThan => value < target,
        _ => true
    };

    private void AccumulateSample(double x, double y, double? tempVal, IReadOnlyList<string> variables, Func<string, double?> readVar)
    {
        _xSum += x;
        _ySum += y;
        _xyCount++;
        if (tempVal.HasValue)
        {
            _tempSum += tempVal.Value;
            _tempCount++;
        }

        foreach (string v in variables)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            string key = v.Trim();
            double? val = readVar(key);
            if (!val.HasValue) continue;

            if (_varAccum.TryGetValue(key, out var acc))
                _varAccum[key] = (acc.Sum + val.Value, acc.Count + 1);
            else
                _varAccum[key] = (val.Value, 1);
        }
    }

    private void ClearAccumulators()
    {
        _varAccum.Clear();
        _xSum = 0;
        _ySum = 0;
        _tempSum = 0;
        _xyCount = 0;
        _tempCount = 0;
    }

    public static bool IsWithinTolerance(double current, double reference, double tol, AxisToleranceMode mode) =>
        AxisToleranceHelper.IsWithinTolerance(current, reference, tol, mode);
}

public static class SteadySamplingExportHelper
{
    public static List<string> CollectOrderedVariables(IReadOnlyList<SteadySamplingRecord> records, IReadOnlyList<string> preferredVars)
    {
        var cols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string v in preferredVars)
        {
            if (!string.IsNullOrWhiteSpace(v) && seen.Add(v.Trim()))
                cols.Add(v.Trim());
        }
        foreach (var rec in records)
        {
            foreach (string key in rec.Averages.Keys)
            {
                if (!string.IsNullOrWhiteSpace(key) && seen.Add(key))
                    cols.Add(key);
            }
        }
        return cols;
    }

    public static string FormatAsTsv(IReadOnlyList<SteadySamplingRecord> records, IReadOnlyList<string> preferredVars) =>
        FormatDelimited(records, preferredVars, "\t", escapeCsv: false);

    public static string FormatAsCsv(IReadOnlyList<SteadySamplingRecord> records, IReadOnlyList<string> preferredVars) =>
        FormatDelimited(records, preferredVars, ",", escapeCsv: true);

    private static string FormatDelimited(IReadOnlyList<SteadySamplingRecord> records, IReadOnlyList<string> preferredVars, string sep, bool escapeCsv)
    {
        string Esc(string s)
        {
            if (!escapeCsv) return s;
            if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
                return $"\"{s.Replace("\"", "\"\"")}\"";
            return s;
        }

        var varCols = CollectOrderedVariables(records, preferredVars);
        var header = new List<string> { "序號", "時間", "模式", "清單", "X軸", "Y軸", "水溫", "樣本數", "時長(s)" };
        header.AddRange(varCols);

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(sep, header.Select(Esc)));

        foreach (var r in records)
        {
            var row = new List<string>
            {
                r.Sequence.ToString(CultureInfo.InvariantCulture),
                r.Timestamp,
                r.ModeLabel,
                r.ListName,
                r.XValue.ToString("F2", CultureInfo.InvariantCulture),
                r.YValue.ToString("F2", CultureInfo.InvariantCulture),
                r.CoolantTemp.HasValue ? r.CoolantTemp.Value.ToString("F1", CultureInfo.InvariantCulture) : "",
                r.SampleCount.ToString(CultureInfo.InvariantCulture),
                r.DurationSec.ToString("F1", CultureInfo.InvariantCulture)
            };
            foreach (string col in varCols)
            {
                row.Add(r.Averages.TryGetValue(col, out double val)
                    ? val.ToString("F4", CultureInfo.InvariantCulture)
                    : "");
            }
            sb.AppendLine(string.Join(sep, row.Select(Esc)));
        }

        return sb.ToString();
    }
}
