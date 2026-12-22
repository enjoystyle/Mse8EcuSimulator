using System;
using System.Collections.Generic;
using System.Linq;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.Services;

public enum CellCalState
{
    None = 0,
    Stabilizing = 1, // 進入條件範圍，計時穩定中 (淡黃)
    Adjusting = 2,   // 符合條件且誤差超標，寫入修正中 (亮黃)
    Completed = 3    // 誤差落入目標死區內，修正完成 (亮綠)
}

public enum FuelCalSourceMode
{
    ExternalAfr = 0,      // 使用外部寬域 AFR/Lambda 感測器 vs 目標 Lambda
    ClosedLoopO2Trim = 1, // 使用 ECU 內部 O2 閉迴路修正量
    VariableAlign = 2,    // 目標變數對齊（副表對齊主表輸出）
    Hybrid = 3            // 混合模式（O2 閉迴路 + 外部 AFR，依閉迴路旗標即時切換）
}

public enum TargetLambdaSourceMode
{
    LiveSignal = 0,       // 模式 1：ECU 即時計算輸出目標 Lambda 訊號 (預設)
    MapTable2D = 1        // 模式 2：2D 目標 Lambda 表 (備援)
}

public enum AxisToleranceMode
{
    Absolute = 0,         // 絕對數值
    Percentage = 1        // 百分比 (%)
}

public static class AxisToleranceHelper
{
    public static bool IsWithinTolerance(double current, double reference, double tolerance, AxisToleranceMode mode)
    {
        double diff = Math.Abs(current - reference);
        double tol = Math.Max(0.0, Math.Abs(tolerance));
        if (mode == AxisToleranceMode.Percentage)
        {
            if (Math.Abs(reference) < 1e-6)
                return diff <= tol;
            return diff <= Math.Abs(reference) * (tol / 100.0);
        }
        return diff <= tol;
    }
}

public sealed class AutoFuelConfig
{
    public bool IsRunning { get; set; } = false;
    public FuelCalSourceMode SourceMode { get; set; } = FuelCalSourceMode.ExternalAfr;
    public TargetLambdaSourceMode TargetLambdaMode { get; set; } = TargetLambdaSourceMode.LiveSignal;

    // 1. 目標基礎油量 MAP 與 目標 Lambda 設定
    public string TargetFuelMapName { get; set; } = "KFRLSN";     // 預設油量表
    public string TargetLambdaSignalName { get; set; } = "lamsol"; // 即時目標 Lambda 訊號
    public string TargetLambdaMapName { get; set; } = "KFLBTS";   // 備援 2D 目標 Lambda 表
    public double StoichAfr { get; set; } = 14.7;                 // 化學計量比 (純汽油 14.7 / E10 14.1)
    public double FallbackTargetLambda { get; set; } = 1.0;       // 找不到 Lambda Map 時的預設目標 Lambda

    // 2. 外部 AFR / Lambda / 誤差來源通道設定
    public string MeasuredAfrChannel { get; set; } = "AFR_NTK_415";
    public bool WidebandUnitIsLambda { get; set; } = false;
    public O2CalcMode O2Mode { get; set; } = O2CalcMode.Ratio;
    public double O2TargetRef { get; set; } = 1.000;

    // 3. 穩態進入條件 (格點鎖定窗口)
    public double RpmTolerance { get; set; } = 100.0;             // X 軸容許波動 (±)
    public AxisToleranceMode XAxisToleranceMode { get; set; } = AxisToleranceMode.Absolute;
    public double TpsTolerancePct { get; set; } = 1.5;            // Y 軸容許波動 (±)
    public AxisToleranceMode YAxisToleranceMode { get; set; } = AxisToleranceMode.Absolute;
    public double HoldTimeSec { get; set; } = 1.5;                // 需維持穩定幾秒才開始修正
    public double MinEngineTempC { get; set; } = 65.0;            // 最低水溫保護 (°C)

    // 4. 調整邊界條件 (正負獨立死區、最大異常過濾、單次步進限制)
    public double PositiveDeadbandPct { get; set; } = 0.0;        // 預設 +上限為 0%
    public double NegativeDeadbandPct { get; set; } = -1.5;       // 負誤差下限 (-%，偏濃容許)
    public double MaxValidErrorPct { get; set; } = 25.0;          // 誤差超過 ±25% 視為感測器異常/斷油，不調整
    public double LearningGain { get; set; } = 0.65;              // 每次修正比例 (0.65 = 每次修 65% 誤差，避免過衝)
    public double MaxStepChangePct { get; set; } = 5.0;           // 單次寫入最大增減幅限制 (±%)
    public double TotalMaxTrimPct { get; set; } = 25.0;           // 相對於原始基準的最大累計調整上限 (±%)

    // 5. 自動調整過程錄製存檔設定
    public bool EnableAutoLogSave { get; set; } = false;
    public double LogDurationSec { get; set; } = 3.0;
    public IncaRecordFormat LogFormat { get; set; } = IncaRecordFormat.MDF4_MF4;
    public string LogFileNamePattern { get; set; } = "{Date}_{X}_{Y}";
    public string LogOutputDirectory { get; set; } =
        System.IO.Path.Combine(AppContext.BaseDirectory, "AutoCalLogs");
}

public sealed class MapAutoCalibrator
{
    private readonly Dictionary<(string MapName, int Row, int Col), CellCalState> _cellStates = new();
    private double[,]? _initialMapSnapshot;
    private string _snapshotMapName = string.Empty;

    private int _lockedRow = -1;
    private int _lockedCol = -1;
    private double _holdTimerSec;
    private double _afrSum;
    private int _afrSamples;
    private bool? _lastEffectiveUseO2;

    private bool _isCapturingSegment;
    private bool _usingIncaRecorder;
    private double _segmentElapsedSec;
    private string _pendingDir = string.Empty;
    private string _pendingBaseFileName = string.Empty;
    private string _pendingSegmentFilePath = string.Empty;
    private readonly List<string> _segmentCsvLines = new();

    public AutoFuelConfig Config { get; } = new();

    // 即時 UI 狀態回饋
    public string StatusBanner { get; private set; } = "待命中（設定邊界條件後按「啟動自動標定」）";
    public double CurrentTargetAfr { get; private set; } = 14.7;
    public double CurrentMeasuredAfr { get; private set; }
    public double CurrentErrorPct { get; private set; }
    public string LastEffectiveSourceTag { get; private set; } = "AFR";
    public string LastStepActionNote { get; private set; } = string.Empty;
    public (int Row, int Col) ActiveCell => (_lockedRow, _lockedCol);
    public (int Row, int Col) CurrentCursorCell { get; private set; } = (-1, -1);
    public int CompletedCellCount => _cellStates.Values.Count(s => s == CellCalState.Completed);

    public CellCalState GetCellState(string mapName, int row, int col)
    {
        return _cellStates.TryGetValue((mapName, row, col), out var st) ? st : CellCalState.None;
    }

    public void ResetProgress()
    {
        _cellStates.Clear();
        _initialMapSnapshot = null;
        _snapshotMapName = string.Empty;
        ResetLockTimer();
        StatusBanner = "已清除自動標定格點狀態紀錄";
    }

    private void ResetLockTimer()
    {
        _lockedRow = -1;
        _lockedCol = -1;
        _holdTimerSec = 0.0;
        _afrSum = 0.0;
        _afrSamples = 0;
    }

    /// <summary>相容離線模擬器呼叫。</summary>
    public bool Step(
        EcuState state,
        double measuredAfr,
        ICalibrationTarget target,
        out string? updatedMapName,
        IReadOnlyList<DaqChannelItem>? channels = null)
    {
        double srcVal = Config.SourceMode == FuelCalSourceMode.ClosedLoopO2Trim ? state.fr_w : measuredAfr;
        return Step(state.nmot_w, state.rl_w, srcVal, state.lamsol, state.b_lr, state.B_sa, state.EngDa_tEng, target, out updatedMapName, channels);
    }

    /// <summary>
    /// 通用輪詢呼叫 (不綁定特定 ECU 欄位；未設定之可選保護條件傳 null 即略過)。
    /// </summary>
    public bool Step(
        double axisXVal,
        double axisYVal,
        double measuredSourceVal,
        double? liveTargetLambda,
        bool? isClosedLoopActive,
        bool? isFuelCutActive,
        double? coolantTempC,
        ICalibrationTarget target,
        out string? updatedMapName,
        IReadOnlyList<DaqChannelItem>? channels = null,
        double? alignTargetRefVal = null,
        double? hybridO2MeasuredVal = null)
    {
        updatedMapName = null;
        LastStepActionNote = string.Empty;

        bool isHybrid = Config.SourceMode == FuelCalSourceMode.Hybrid;
        bool useO2Now = Config.SourceMode == FuelCalSourceMode.ClosedLoopO2Trim || (isHybrid && isClosedLoopActive == true);
        double effectiveMeasuredVal = (isHybrid && useO2Now) ? (hybridO2MeasuredVal ?? measuredSourceVal) : measuredSourceVal;
        CurrentMeasuredAfr = effectiveMeasuredVal;
        LastEffectiveSourceTag = Config.SourceMode switch
        {
            FuelCalSourceMode.ClosedLoopO2Trim => "O2",
            FuelCalSourceMode.VariableAlign => "目標對齊",
            FuelCalSourceMode.Hybrid => useO2Now ? "O2" : "AFR",
            _ => "AFR"
        };

        // 混合模式切換防呆：偵測到閉迴路旗標改變 (0 ↔ 1) 立即重置穩態計時與緩衝
        if (isHybrid && _lastEffectiveUseO2.HasValue && _lastEffectiveUseO2.Value != useO2Now)
        {
            _holdTimerSec = 0.0;
            _afrSum = 0.0;
            _afrSamples = 0;
        }
        _lastEffectiveUseO2 = isHybrid ? useO2Now : null;

        var fuelMeta = target.GetParameterMetadata(Config.TargetFuelMapName);
        if (fuelMeta == null || fuelMeta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            CurrentCursorCell = (-1, -1);
            StatusBanner = $"找不到 2D 基礎油量表：{Config.TargetFuelMapName}";
            return false;
        }

        // 即時計算目前 X/Y 軸所在的最近格點，方便介面隨時用藍框追蹤工況游標
        int nearestCol = FindNearestAxisIndex(fuelMeta.AxisX, axisXVal, out double xDiff);
        int nearestRow = FindNearestAxisIndex(fuelMeta.AxisY, axisYVal, out double yDiff);
        CurrentCursorCell = (nearestRow, nearestCol);

        double gridX = nearestCol < fuelMeta.AxisX.Length ? fuelMeta.AxisX[nearestCol] : nearestCol;
        double gridY = nearestRow < fuelMeta.AxisY.Length ? fuelMeta.AxisY[nearestRow] : nearestRow;
        TickSegmentRecording(0.2, gridX, gridY, target, channels ?? Array.Empty<DaqChannelItem>());

        // 1. 依據目標 Lambda 模式換算當下目標 AFR (優先使用 ECU 即時計算目標 Lambda 訊號)
        double targetLambda = Config.FallbackTargetLambda;
        if (Config.TargetLambdaMode == TargetLambdaSourceMode.LiveSignal)
        {
            if (liveTargetLambda.HasValue && liveTargetLambda.Value > 0.3 && liveTargetLambda.Value < 3.0)
                targetLambda = liveTargetLambda.Value;
        }
        else
        {
            var lamMeta = target.GetParameterMetadata(Config.TargetLambdaMapName);
            if (lamMeta != null)
                targetLambda = lamMeta.Lookup2D(axisXVal, axisYVal);
        }
        CurrentTargetAfr = Config.SourceMode == FuelCalSourceMode.VariableAlign
            ? (alignTargetRefVal ?? 0.0)
            : useO2Now
                ? Config.O2TargetRef
                : (Config.WidebandUnitIsLambda ? targetLambda : (targetLambda * Config.StoichAfr));
        CurrentErrorPct = ComputeErrorPct(effectiveMeasuredVal, CurrentTargetAfr, useO2Now);

        if (!Config.IsRunning)
        {
            if (isHybrid)
            {
                string activeTag = useO2Now ? "O2 閉迴路" : (Config.WidebandUnitIsLambda ? "外部 Lambda" : "外部 AFR");
                StatusBanner = $"待命中 [混合：{activeTag}] | 游標格點 [Y={fuelMeta.AxisY[nearestRow]:G4}, X={fuelMeta.AxisX[nearestCol]:G5}] | 當前={effectiveMeasuredVal:F3}";
            }
            else if (Config.SourceMode == FuelCalSourceMode.ClosedLoopO2Trim)
            {
                StatusBanner = $"待命中 [內部 O2] | 游標格點 [Y={fuelMeta.AxisY[nearestRow]:G4}, X={fuelMeta.AxisX[nearestCol]:G5}] | 當前={effectiveMeasuredVal:F3}";
            }
            else if (Config.SourceMode == FuelCalSourceMode.VariableAlign)
            {
                StatusBanner = $"待命中 [變數對齊] | 游標格點 [Y={fuelMeta.AxisY[nearestRow]:G4}, X={fuelMeta.AxisX[nearestCol]:G5}] | 目標={CurrentTargetAfr:F4} / 目前={effectiveMeasuredVal:F4}";
            }
            else if (Config.WidebandUnitIsLambda)
            {
                StatusBanner = $"待命中 [外部λ] | 游標格點 [Y={fuelMeta.AxisY[nearestRow]:G4}, X={fuelMeta.AxisX[nearestCol]:G5}] | 目標 λ: {targetLambda:F3}";
            }
            else
            {
                StatusBanner = $"待命中 [外部AFR] | 游標格點 [Y={fuelMeta.AxisY[nearestRow]:G4}, X={fuelMeta.AxisX[nearestCol]:G5}] | 目標 AFR: {CurrentTargetAfr:F2} (λ={targetLambda:F3})";
            }
            return false;
        }

        // 2. 依據來源模式進行安全與感測器有效範圍檢查（未設定的可選保護條件為 null 時自動略過）
        if (isFuelCutActive == true || (coolantTempC.HasValue && coolantTempC.Value < Config.MinEngineTempC))
        {
            ResetLockTimer();
            StatusBanner = $"暫停採樣（斷油中或水溫 < {Config.MinEngineTempC:F0}°C）";
            return false;
        }

        if (isHybrid && !isClosedLoopActive.HasValue)
        {
            ResetLockTimer();
            StatusBanner = "⚠️ 混合模式需填寫並讀取「閉迴路旗標變數」，暫停採樣／積分";
            return false;
        }
        else if (Config.SourceMode == FuelCalSourceMode.ClosedLoopO2Trim)
        {
            if (isClosedLoopActive == false)
            {
                ResetLockTimer();
                StatusBanner = "⏸ 非閉迴路區域，暫停修正";
                return false;
            }
        }
        else if (Config.SourceMode == FuelCalSourceMode.VariableAlign)
        {
            if (Math.Abs(effectiveMeasuredVal) <= 1e-6 || !alignTargetRefVal.HasValue || Math.Abs(alignTargetRefVal.Value) <= 1e-6)
            {
                ResetLockTimer();
                StatusBanner = "⏸ 等待目標基準／目前計算變數數值就緒...";
                return false;
            }
        }
        else if (!useO2Now && Config.WidebandUnitIsLambda)
        {
            if (effectiveMeasuredVal < 0.4 || effectiveMeasuredVal > 2.0)
            {
                ResetLockTimer();
                StatusBanner = "暫停採樣（Lambda 感測器未就緒）";
                return false;
            }
        }
        else if (!useO2Now && (effectiveMeasuredVal < 8.5 || effectiveMeasuredVal > 22.0))
        {
            ResetLockTimer();
            StatusBanner = "暫停採樣（AFR 感測器未就緒）";
            return false;
        }

        // 3. 檢查是否在設定的 X/Y 軸容許範圍內（完全依使用者手動選擇之「數值 / %」模式判定，不猜測單位）
        double refX = nearestCol < fuelMeta.AxisX.Length ? fuelMeta.AxisX[nearestCol] : 0.0;
        double refY = nearestRow < fuelMeta.AxisY.Length ? fuelMeta.AxisY[nearestRow] : 0.0;
        bool xOk = AxisToleranceHelper.IsWithinTolerance(axisXVal, refX, Config.RpmTolerance, Config.XAxisToleranceMode);
        bool yOk = AxisToleranceHelper.IsWithinTolerance(axisYVal, refY, Config.TpsTolerancePct, Config.YAxisToleranceMode);
        if (!xOk || !yOk)
        {
            if (_lockedRow >= 0 && _lockedCol >= 0 &&
                GetCellState(fuelMeta.Name, _lockedRow, _lockedCol) != CellCalState.Completed)
            {
                _cellStates.Remove((fuelMeta.Name, _lockedRow, _lockedCol));
            }
            ResetLockTimer();
            StatusBanner = $"搜尋格點中... 距最近格點 [Y={fuelMeta.AxisY[nearestRow]:G4}, X={fuelMeta.AxisX[nearestCol]:G5}] 差 ΔX={xDiff:F1}, ΔY={yDiff:F1}";
            return false;
        }

        // 4. 若移動到新格點，重置維持計時器
        if (nearestRow != _lockedRow || nearestCol != _lockedCol)
        {
            if (_lockedRow >= 0 && _lockedCol >= 0 &&
                GetCellState(fuelMeta.Name, _lockedRow, _lockedCol) != CellCalState.Completed)
            {
                _cellStates.Remove((fuelMeta.Name, _lockedRow, _lockedCol));
            }
            _lockedRow = nearestRow;
            _lockedCol = nearestCol;
            _holdTimerSec = 0.0;
            _afrSum = 0.0;
            _afrSamples = 0;
        }

        // 5. 累計穩態維持時間與誤差樣本
        _holdTimerSec += 0.2;
        if (useO2Now || Config.SourceMode == FuelCalSourceMode.VariableAlign)
        {
            _afrSum += ComputeErrorPct(effectiveMeasuredVal, CurrentTargetAfr, useO2Now);
            _afrSamples++;
            CurrentErrorPct = _afrSum / _afrSamples;
        }
        else
        {
            _afrSum += effectiveMeasuredVal;
            _afrSamples++;
            double avgVal = _afrSum / _afrSamples;
            double minRef = Config.WidebandUnitIsLambda ? 0.3 : 9.0;
            CurrentErrorPct = ((avgVal / Math.Max(minRef, CurrentTargetAfr)) - 1.0) * 100.0;
        }

        string cellCoord = $"[Y={fuelMeta.AxisY[_lockedRow]:G4}, X={fuelMeta.AxisX[_lockedCol]:G5}]";

        // 尚未達到維持時間 -> 標註淡黃色 Stabilizing
        if (_holdTimerSec < Config.HoldTimeSec)
        {
            if (GetCellState(fuelMeta.Name, _lockedRow, _lockedCol) != CellCalState.Completed)
                _cellStates[(fuelMeta.Name, _lockedRow, _lockedCol)] = CellCalState.Stabilizing;

            StatusBanner = $"🟡 進入格點 {cellCoord} 穩態計時中 ({_holdTimerSec:F1}/{Config.HoldTimeSec:F1}s) | 誤差 {CurrentErrorPct:+0.0;-0.0;0.0}%";
            return false;
        }

        // 6. 已達到維持時間：判斷誤差是否落入正負獨立死區 [NegativeDeadbandPct, PositiveDeadbandPct]
        double posDeadband = Math.Abs(Config.PositiveDeadbandPct);
        double negDeadband = -Math.Abs(Config.NegativeDeadbandPct);

        if (CurrentErrorPct <= posDeadband && CurrentErrorPct >= negDeadband)
        {
            _cellStates[(fuelMeta.Name, _lockedRow, _lockedCol)] = CellCalState.Completed;
            TryStartSegmentRecording(fuelMeta, _lockedRow, _lockedCol, target, channels ?? Array.Empty<DaqChannelItem>());
            string detail = useO2Now
                ? $"平均 O2 Trim={CurrentErrorPct:+0.00;-0.00;0.00}%"
                : Config.SourceMode == FuelCalSourceMode.VariableAlign
                    ? $"變數對齊 目標={CurrentTargetAfr:F4} / 目前={effectiveMeasuredVal:F4}"
                    : Config.WidebandUnitIsLambda
                        ? $"實測 λ={(_afrSum / _afrSamples):F3} / 目標={CurrentTargetAfr:F3}"
                        : $"實測 AFR={(_afrSum / _afrSamples):F2} / 目標={CurrentTargetAfr:F2}";
            LastStepActionNote = "已達標（不調整）";
            StatusBanner = $"🟢 格點 {cellCoord} 修正完成！{detail} (誤差 {CurrentErrorPct:+0.00;-0.00;0.00}% 落入 {negDeadband:+0.0;-0.0}% ~ +{posDeadband:0.0}%)";
            _holdTimerSec = 0.0;
            _afrSum = 0.0;
            _afrSamples = 0;
            return true;
        }

        // 檢查是否超出最大合法誤差 (超過 25% 可能是斷油或異常，拒絕調整)
        if (Math.Abs(CurrentErrorPct) > Config.MaxValidErrorPct)
        {
            StatusBanner = $"⚠️ 格點 {cellCoord} 誤差 {CurrentErrorPct:+0.0;-0.0}% 超過上限 ±{Config.MaxValidErrorPct}%，略過不調整";
            _holdTimerSec = 0.0;
            _afrSum = 0.0;
            _afrSamples = 0;
            return false;
        }

        // 7. 符合調整範圍：標註亮黃色 Adjusting -> 計算修正量並直接寫入 INCA MAP
        _cellStates[(fuelMeta.Name, _lockedRow, _lockedCol)] = CellCalState.Adjusting;
        TryStartSegmentRecording(fuelMeta, _lockedRow, _lockedCol, target, channels ?? Array.Empty<DaqChannelItem>());

        double[,] map = target.ReadMap2D(fuelMeta.Name);
        if (_initialMapSnapshot == null || !string.Equals(_snapshotMapName, fuelMeta.Name, StringComparison.OrdinalIgnoreCase))
        {
            _initialMapSnapshot = (double[,])map.Clone();
            _snapshotMapName = fuelMeta.Name;
        }

        double currentVal = map[_lockedRow, _lockedCol];
        double baseVal = _initialMapSnapshot[_lockedRow, _lockedCol];

        double stepPct = Math.Clamp(CurrentErrorPct * Config.LearningGain, -Config.MaxStepChangePct, Config.MaxStepChangePct);
        double candidateVal = currentVal * (1.0 + stepPct / 100.0);

        double minAllowed = baseVal * (1.0 - Config.TotalMaxTrimPct / 100.0);
        double maxAllowed = baseVal * (1.0 + Config.TotalMaxTrimPct / 100.0);
        double newVal = Math.Round(Math.Clamp(candidateVal, minAllowed, maxAllowed), 6);

        map[_lockedRow, _lockedCol] = newVal;
        target.WriteMap2D(fuelMeta.Name, map);

        _holdTimerSec = 0.0;
        _afrSum = 0.0;
        _afrSamples = 0;

        LastStepActionNote = $"寫入 {stepPct:+0.00;-0.00;0.00}%";
        StatusBanner = $"🟡 格點 {cellCoord} 符合範圍修正中：{currentVal:G5} → {newVal:G5} ({stepPct:+0.00;-0.00}%)，等待排氣穩定複驗...";
        updatedMapName = fuelMeta.Name;
        return true;
    }

    private void TryStartSegmentRecording(
        CalibrationParameter fuelMeta, int row, int col,
        ICalibrationTarget target, IReadOnlyList<DaqChannelItem> channels)
    {
        if (!Config.EnableAutoLogSave || _isCapturingSegment) return;

        string dir = string.IsNullOrWhiteSpace(Config.LogOutputDirectory)
            ? System.IO.Path.Combine(AppContext.BaseDirectory, "AutoCalLogs")
            : Config.LogOutputDirectory.Trim();
        System.IO.Directory.CreateDirectory(dir);

        string dateStr = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string xValStr = col < fuelMeta.AxisX.Length ? fuelMeta.AxisX[col].ToString("G5", System.Globalization.CultureInfo.InvariantCulture) : $"X{col}";
        string yValStr = row < fuelMeta.AxisY.Length ? fuelMeta.AxisY[row].ToString("G5", System.Globalization.CultureInfo.InvariantCulture) : $"Y{row}";

        string pattern = string.IsNullOrWhiteSpace(Config.LogFileNamePattern) ? "{Date}_{X}_{Y}" : Config.LogFileNamePattern.Trim();
        string rawBase = pattern
            .Replace("{Date}", dateStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{X}", xValStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{Y}", yValStr, StringComparison.OrdinalIgnoreCase)
            .Replace("{Map}", fuelMeta.Name, StringComparison.OrdinalIgnoreCase);

        foreach (char invalid in System.IO.Path.GetInvalidFileNameChars())
            rawBase = rawBase.Replace(invalid, '_');

        _pendingDir = dir;
        _pendingBaseFileName = rawBase;
        _segmentElapsedSec = 0.0;

        // 若已連線至 INCA，優先調用 INCA 內建硬體時間戳 Recorder (MDF3 / MDF4)
        if (target is IIncaRecorderTarget inca && inca.IsConnected && inca.StartIncaRecorder())
        {
            _usingIncaRecorder = true;
            _isCapturingSegment = true;
            return;
        }

        // 離線模擬或 INCA Recorder 無法啟動時，退回本機 CSV 區段錄製
        _usingIncaRecorder = false;
        string csvName = rawBase.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? rawBase : rawBase + ".csv";
        _pendingSegmentFilePath = System.IO.Path.Combine(dir, csvName);
        _segmentCsvLines.Clear();

        var activeChs = channels.Where(c => c.IsSelected).ToList();
        var header = new List<string> { "Elapsed_s", "Grid_X", "Grid_Y", "Target_AFR", "Meas_AFR", "Error_Pct" };
        header.AddRange(activeChs.Select(c => c.Name));
        _segmentCsvLines.Add(string.Join(",", header));

        _isCapturingSegment = true;
    }

    private void TickSegmentRecording(
        double dtSec, double gridX, double gridY,
        ICalibrationTarget target, IReadOnlyList<DaqChannelItem> channels)
    {
        if (!_isCapturingSegment) return;

        if (!_usingIncaRecorder)
        {
            var activeChs = channels.Where(c => c.IsSelected).ToList();
            var rowVals = new List<string>
            {
                _segmentElapsedSec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                gridX.ToString("G5", System.Globalization.CultureInfo.InvariantCulture),
                gridY.ToString("G5", System.Globalization.CultureInfo.InvariantCulture),
                CurrentTargetAfr.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                CurrentMeasuredAfr.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                CurrentErrorPct.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)
            };
            rowVals.AddRange(activeChs.Select(c => c.CurrentValue.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)));
            _segmentCsvLines.Add(string.Join(",", rowVals));
        }

        _segmentElapsedSec += dtSec;
        if (_segmentElapsedSec >= Math.Max(0.5, Config.LogDurationSec))
        {
            try
            {
                if (_usingIncaRecorder && target is IIncaRecorderTarget inca && inca.IsConnected)
                {
                    inca.StopAndSaveIncaRecorder(_pendingDir, _pendingBaseFileName, Config.LogFormat, out _);
                }
                else
                {
                    System.IO.File.WriteAllLines(_pendingSegmentFilePath, _segmentCsvLines, System.Text.Encoding.UTF8);
                }
            }
            catch { }
            finally
            {
                _isCapturingSegment = false;
                _usingIncaRecorder = false;
                _segmentCsvLines.Clear();
            }
        }
    }

    /// <summary>
    /// 錨定已達標 (Completed) 格點不變，對全表未調校格點執行加權鄰域平滑，消除台階落差。
    /// </summary>
    public int SmoothAroundCompletedCells(ICalibrationTarget target, int iterations = 2, double blendStrength = 0.7)
    {
        var meta = target.GetParameterMetadata(Config.TargetFuelMapName);
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
            return 0;

        double[,] map = target.ReadMap2D(meta.Name);
        return SmoothMapRegion(target, 0, map.GetLength(0) - 1, 0, map.GetLength(1) - 1, lockCompletedAnchors: true, iterations, blendStrength);
    }

    /// <summary>
    /// 2D MAP 區域平滑處理：
    /// - lockCompletedAnchors = true  (方式 A)：鎖定已達標綠格 (Completed) 不動，平滑範圍內其餘未調格點。
    /// - lockCompletedAnchors = false (方式 B)：不鎖定綠格 (適合手動修改後平滑)，鎖定圈選矩形外框邊界，內部做高斯鄰域平滑 (單列/單欄則做 1D 三點移動平均)。
    /// </summary>
    public int SmoothMapRegion(
        ICalibrationTarget target,
        int minRow, int maxRow,
        int minCol, int maxCol,
        bool lockCompletedAnchors,
        int iterations = 2,
        double blendStrength = 0.7)
    {
        var meta = target.GetParameterMetadata(Config.TargetFuelMapName);
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
            return 0;

        double[,] map = target.ReadMap2D(meta.Name);
        int rows = map.GetLength(0);
        int cols = map.GetLength(1);

        minRow = Math.Clamp(minRow, 0, rows - 1);
        maxRow = Math.Clamp(maxRow, minRow, rows - 1);
        minCol = Math.Clamp(minCol, 0, cols - 1);
        maxCol = Math.Clamp(maxCol, minCol, cols - 1);

        bool isSubSelection = (minRow > 0 || maxRow < rows - 1 || minCol > 0 || maxCol < cols - 1);
        int selHeight = maxRow - minRow + 1;
        int selWidth = maxCol - minCol + 1;
        bool isSingleRow1D = !lockCompletedAnchors && selHeight == 1 && selWidth >= 3;
        bool isSingleCol1D = !lockCompletedAnchors && selWidth == 1 && selHeight >= 3;

        double[,] original = (double[,])map.Clone();
        double[,] kernel =
        {
            { 1, 2, 1 },
            { 2, 4, 2 },
            { 1, 2, 1 }
        };

        for (int iter = 0; iter < iterations; iter++)
        {
            double[,] next = (double[,])map.Clone();
            for (int r = minRow; r <= maxRow; r++)
            {
                for (int c = minCol; c <= maxCol; c++)
                {
                    if (lockCompletedAnchors && GetCellState(meta.Name, r, c) == CellCalState.Completed)
                        continue;

                    if (!lockCompletedAnchors && isSubSelection)
                    {
                        if (selHeight >= 3 && selWidth >= 3 && (r == minRow || r == maxRow || c == minCol || c == maxCol))
                            continue;
                        if (isSingleRow1D && (c == minCol || c == maxCol))
                            continue;
                        if (isSingleCol1D && (r == minRow || r == maxRow))
                            continue;
                    }

                    double weightedSum = 0.0;
                    double weightTotal = 0.0;

                    int drStart = isSingleRow1D ? 0 : -1;
                    int drEnd = isSingleRow1D ? 0 : 1;
                    int dcStart = isSingleCol1D ? 0 : -1;
                    int dcEnd = isSingleCol1D ? 0 : 1;

                    for (int dr = drStart; dr <= drEnd; dr++)
                    {
                        int nr = r + dr;
                        if (nr < 0 || nr >= rows) continue;

                        for (int dc = dcStart; dc <= dcEnd; dc++)
                        {
                            int nc = c + dc;
                            if (nc < 0 || nc >= cols) continue;

                            double w = (isSingleRow1D || isSingleCol1D)
                                ? (dr == 0 && dc == 0 ? 2.0 : 1.0)
                                : kernel[dr + 1, dc + 1];

                            if (lockCompletedAnchors && GetCellState(meta.Name, nr, nc) == CellCalState.Completed)
                                w *= 2.5;

                            weightedSum += map[nr, nc] * w;
                            weightTotal += w;
                        }
                    }

                    if (weightTotal > 0)
                    {
                        double smoothed = weightedSum / weightTotal;
                        next[r, c] = Math.Round(map[r, c] * (1.0 - blendStrength) + smoothed * blendStrength, 6);
                    }
                }
            }
            map = next;
        }

        int changedCells = 0;
        for (int r = minRow; r <= maxRow; r++)
        {
            for (int c = minCol; c <= maxCol; c++)
            {
                if (Math.Abs(map[r, c] - original[r, c]) > 1e-5)
                    changedCells++;
            }
        }

        if (changedCells > 0)
            target.WriteMap2D(meta.Name, map);

        return changedCells;
    }

    private double ComputeErrorPct(double measuredSourceVal, double targetAfr, bool useO2Mode)
    {
        if (useO2Mode)
        {
            return Config.O2Mode == O2CalcMode.Percentage
                ? measuredSourceVal - Config.O2TargetRef
                : ((measuredSourceVal / Math.Max(0.001, Config.O2TargetRef)) - 1.0) * 100.0;
        }
        if (Config.SourceMode == FuelCalSourceMode.VariableAlign)
        {
            return (Math.Abs(measuredSourceVal) > 1e-6 && Math.Abs(targetAfr) > 1e-6)
                ? ((targetAfr / measuredSourceVal) - 1.0) * 100.0
                : 0.0;
        }
        double minRef = Config.WidebandUnitIsLambda ? 0.3 : 9.0;
        return ((measuredSourceVal / Math.Max(minRef, targetAfr)) - 1.0) * 100.0;
    }

    private static int FindNearestAxisIndex(double[] axis, double value, out double absDiff)
    {
        if (axis.Length == 0)
        {
            absDiff = double.MaxValue;
            return 0;
        }

        int bestIdx = 0;
        absDiff = Math.Abs(value - axis[0]);
        for (int i = 1; i < axis.Length; i++)
        {
            double d = Math.Abs(value - axis[i]);
            if (d < absDiff)
            {
                absDiff = d;
                bestIdx = i;
            }
        }
        return bestIdx;
    }
}
