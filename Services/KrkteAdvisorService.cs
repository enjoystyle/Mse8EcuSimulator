using System;
using System.Collections.ObjectModel;
using System.Linq;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Services;

public enum KrkteRefMode
{
    ExternalAfr = 0,     // 模式 1：外部寬域 AFR vs 目標 AFR
    ClosedLoopO2 = 1     // 模式 2：內部 O2 閉迴路修正 (fr_w) vs O2 修正量目標
}

public sealed record KrkteSamplePoint(
    string Timestamp,
    double Rpm,
    double LoadPct,
    double MeasuredValue,
    double TargetValue,
    double RatioPct,
    double SuggestedKrkte);

public sealed class KrkteAdvisorService
{
    public KrkteRefMode Mode { get; set; } = KrkteRefMode.ExternalAfr;
    public bool IsSampling { get; set; }

    // 目標與穩定條件設定
    public double TargetAfr { get; set; } = 14.1;          // 目標 AFR (如 E10 可填 14.1, 純汽油 14.7)
    public double TargetO2Trim { get; set; } = 1.000;      // O2 修正量目標 (預設 1.000，即 0% 修正)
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

    public string StatusText { get; private set; } = "待命中：設定目標與穩定時間後按「開始採樣計算」";
    public double LatestSuggestedKrkte { get; private set; }
    public double AverageSuggestedKrkte => RecordedPoints.Count > 0
        ? Math.Round(RecordedPoints.Average(p => p.SuggestedKrkte), 6)
        : LatestSuggestedKrkte;

    public void ClearSamples()
    {
        RecordedPoints.Clear();
        ResetBuffer();
        LatestSuggestedKrkte = 0;
        StatusText = "已清除採樣紀錄";
    }

    private void ResetBuffer()
    {
        _elapsedSec = 0;
        _valSum = 0;
        _valCount = 0;
    }

    /// <summary>
    /// 每次輪詢週期呼叫 (dtSec = 0.2s)：檢查穩態維持時間 -> 達標後計算建議 KRKTE 並加入參考清單 (不自動寫入)。
    /// </summary>
    public bool Tick(EcuState state, double currentKrkte, double measuredAfr, double dtSec = 0.2)
    {
        if (!IsSampling)
        {
            StatusText = "已暫停採樣";
            return false;
        }

        if (state.B_sa || state.EngDa_tEng < 60.0)
        {
            ResetBuffer();
            StatusText = "暫停積分（斷油中或引擎水溫 < 60°C）";
            return false;
        }

        if (Mode == KrkteRefMode.ClosedLoopO2 && !state.b_lr)
        {
            ResetBuffer();
            StatusText = "⏸ 目前為開迴路區域 (b_lr = False)，等待進入 O2 閉迴路...";
            return false;
        }

        double sampleVal = Mode == KrkteRefMode.ExternalAfr ? measuredAfr : state.fr_w;
        if (Mode == KrkteRefMode.ExternalAfr && (sampleVal < 8.5 || sampleVal > 22.0))
        {
            ResetBuffer();
            StatusText = "等待外部 AFR 感測器數值就緒...";
            return false;
        }

        if (_valCount == 0 ||
            Math.Abs(state.nmot_w - _anchorRpm) > RpmMaxJitter ||
            Math.Abs(state.rl_w - _anchorLoad) > LoadMaxJitter)
        {
            _anchorRpm = state.nmot_w;
            _anchorLoad = state.rl_w;
            _elapsedSec = 0;
            _valSum = 0;
            _valCount = 0;
        }

        _valSum += sampleVal;
        _valCount++;
        _elapsedSec += dtSec;

        if (_elapsedSec < Math.Max(0.5, HoldTimeSec))
        {
            StatusText = $"🟡 穩態積分中 ({_elapsedSec:F1} / {HoldTimeSec:F1} 秒) | 基準 {Math.Round(_anchorRpm)} rpm, {_anchorLoad:F1}% | 當前均值 {(_valSum / _valCount):F3}";
            return false;
        }

        double avgMeasured = _valSum / _valCount;
        double targetRef = Mode == KrkteRefMode.ExternalAfr ? TargetAfr : TargetO2Trim;
        double ratio = avgMeasured / Math.Max(0.001, targetRef);
        double suggested = Math.Round(currentKrkte * ratio, 6);
        LatestSuggestedKrkte = suggested;

        RecordedPoints.Insert(0, new KrkteSamplePoint(
            DateTime.Now.ToString("HH:mm:ss"),
            Math.Round(_anchorRpm, 0),
            Math.Round(_anchorLoad, 1),
            Math.Round(avgMeasured, 3),
            Math.Round(targetRef, 3),
            Math.Round((ratio - 1.0) * 100.0, 2),
            suggested));

        ResetBuffer();
        StatusText = $"🟢 採樣完成！建議 KRKTE = {suggested:F6}（偏差 {(ratio - 1.0) * 100.0:+0.00;-0.00;0.00}%），請參考下方數值手動填入";
        return true;
    }
}
