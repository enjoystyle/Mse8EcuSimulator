using System;
using System.Collections.ObjectModel;
using System.Linq;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Services;

public enum KrkteRefMode
{
    ExternalAfr = 0,     // 模式 1：外部寬域 AFR vs 目標 AFR
    ClosedLoopO2 = 1     // 模式 2：內部 O2 閉迴路修正 vs O2 修正量目標
}

public enum O2CalcMode
{
    Ratio = 0,           // 比值類 (如 1.00 / 0.95 / 1.03)
    Percentage = 1       // 百分比 % 類 (如 0 / -5 / 3)
}

public sealed record KrkteSamplePoint(
    string Timestamp,
    double Rpm,
    double LoadPct,
    double MeasuredValue,
    double TargetValue,
    double RatioPct,
    double SuggestedKrkte,
    string SuggestedDisplay = "");

public sealed class KrkteAdvisorService
{
    public KrkteRefMode Mode { get; set; } = KrkteRefMode.ExternalAfr;
    public O2CalcMode O2Mode { get; set; } = O2CalcMode.Ratio;
    public bool IsSampling { get; set; }

    // 目標與穩定條件設定
    public double TargetAfr { get; set; } = 14.1;          // 目標 AFR (如 E10 可填 14.1, 純汽油 14.7)
    public double TargetO2Trim { get; set; } = 1.000;      // O2 修正量目標 (比值預設 1.000 / 百分比預設 0.0)
    public double HoldTimeSec { get; set; } = 3.0;         // 穩定時間 (秒)
    public double RpmMaxJitter { get; set; } = 80.0;       // 穩定期間轉速最大允許波動 (±rpm)
    public double LoadMaxJitter { get; set; } = 2.0;       // 穩定期間負荷最大允許波動 (±%)

    // 穩態積分緩衝
    private double _anchorRpm;
    private double _anchorLoad;
    private double _elapsedSec;
    private double _valSum;
    private int _valCount;

    public ObservableCollection<KrkteSamplePoint> RecordedPoints { get; } = new();

    public string StatusText { get; private set; } = "待命中：設定目標與穩定時間後按「開始 / 暫停採樣」";
    public double LatestSuggestedKrkte { get; private set; }
    public string LatestSuggestedDisplay { get; private set; } = "—";
    public double AverageSuggestedKrkte => RecordedPoints.Count > 0
        ? Math.Round(RecordedPoints.Average(p => p.SuggestedKrkte), 6)
        : LatestSuggestedKrkte;

    public void ClearSamples()
    {
        RecordedPoints.Clear();
        ResetBuffer();
        LatestSuggestedKrkte = 0;
        LatestSuggestedDisplay = "—";
        StatusText = "已清除採樣紀錄";
    }

    private void ResetBuffer()
    {
        _elapsedSec = 0;
        _valSum = 0;
        _valCount = 0;
    }

    /// <summary>相容離線模擬器呼叫。</summary>
    public bool Tick(EcuState state, double currentKrkte, double measuredAfr, double dtSec = 0.2)
    {
        double sourceVal = Mode == KrkteRefMode.ExternalAfr ? measuredAfr : state.fr_w;
        return Tick(state.nmot_w, state.rl_w, sourceVal, state.b_lr, state.B_sa, state.EngDa_tEng, currentKrkte, isNonScalar: false, dtSec: dtSec);
    }

    /// <summary>
    /// 通用穩態積分計算 (不綁定特定 ECU 欄位；未設定之可選保護條件傳 null 即略過)。
    /// </summary>
    public bool Tick(
        double rpm,
        double loadVal,
        double measuredSourceVal,
        bool? isClosedLoopActive,
        bool? isFuelCutActive,
        double? coolantTempC,
        double currentParamVal,
        bool isNonScalar,
        double dtSec = 0.2)
    {
        if (!IsSampling)
        {
            StatusText = "已暫停採樣";
            return false;
        }

        if (isFuelCutActive == true || (coolantTempC.HasValue && coolantTempC.Value < 60.0))
        {
            ResetBuffer();
            StatusText = "暫停積分（斷油中或引擎水溫 < 60°C）";
            return false;
        }

        if (Mode == KrkteRefMode.ClosedLoopO2 && isClosedLoopActive == false)
        {
            ResetBuffer();
            StatusText = "⏸ 目前為開迴路區域，等待進入 O2 閉迴路...";
            return false;
        }

        if (Mode == KrkteRefMode.ExternalAfr && (measuredSourceVal < 8.5 || measuredSourceVal > 22.0))
        {
            ResetBuffer();
            StatusText = "等待外部 AFR 感測器數值就緒...";
            return false;
        }

        if (_valCount == 0 ||
            Math.Abs(rpm - _anchorRpm) > RpmMaxJitter ||
            Math.Abs(loadVal - _anchorLoad) > LoadMaxJitter)
        {
            _anchorRpm = rpm;
            _anchorLoad = loadVal;
            _elapsedSec = 0;
            _valSum = 0;
            _valCount = 0;
        }

        _valSum += measuredSourceVal;
        _valCount++;
        _elapsedSec += dtSec;

        if (_elapsedSec < Math.Max(0.5, HoldTimeSec))
        {
            StatusText = $"🟡 穩態積分中 ({_elapsedSec:F1} / {HoldTimeSec:F1} 秒) | 基準 {Math.Round(_anchorRpm)} rpm, {_anchorLoad:F1}% | 當前均值 {(_valSum / _valCount):F3}";
            return false;
        }

        double avgMeasured = _valSum / _valCount;
        double targetRef = Mode == KrkteRefMode.ExternalAfr ? TargetAfr : TargetO2Trim;
        double ratio;
        double errPct;
        if (Mode == KrkteRefMode.ClosedLoopO2 && O2Mode == O2CalcMode.Percentage)
        {
            errPct = avgMeasured - targetRef;
            ratio = 1.0 + errPct / 100.0;
        }
        else
        {
            ratio = avgMeasured / Math.Max(0.001, targetRef);
            errPct = (ratio - 1.0) * 100.0;
        }

        double suggestedVal = isNonScalar ? Math.Round(ratio, 4) : Math.Round(currentParamVal * ratio, 6);
        string disp = isNonScalar
            ? $"×{ratio:F4} ({errPct:+0.00;-0.00;0.00}%)"
            : $"{suggestedVal:F6}";

        LatestSuggestedKrkte = suggestedVal;
        LatestSuggestedDisplay = disp;

        RecordedPoints.Insert(0, new KrkteSamplePoint(
            DateTime.Now.ToString("HH:mm:ss"),
            Math.Round(_anchorRpm, 0),
            Math.Round(_anchorLoad, 1),
            Math.Round(avgMeasured, 3),
            Math.Round(targetRef, 3),
            Math.Round(errPct, 2),
            suggestedVal,
            disp));

        ResetBuffer();
        StatusText = isNonScalar
            ? $"🟢 採樣完成！建議倍率 ×{ratio:F4}（偏差 {errPct:+0.00;-0.00;0.00}%），請參考下方紀錄"
            : $"🟢 採樣完成！建議數值 = {suggestedVal:F6}（偏差 {errPct:+0.00;-0.00;0.00}%），請參考下方數值手動填入";
        return true;
    }
}
