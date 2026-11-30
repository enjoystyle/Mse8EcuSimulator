using System;
using System.Data;
using System.Globalization;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Services;

/// <summary>
/// 穩態含氧閉環誤差統計與自動調參輔助 (Auto-Tune)。
/// 統計各 [轉速 x 負荷] 區塊的平均 O2 Trim % = (fr_w - 1.0) * 100%。
/// </summary>
public sealed class AutoTuneAnalyzer
{
    private readonly object _lock = new();

    public double[] RpmBins { get; } = { 1400, 1800, 2500, 3500, 4500, 5500, 6500, 7500 };
    public double[] LoadBins { get; } = { 20, 30, 40, 50, 60, 70, 80 };

    private readonly double[,] _trimSumPct;
    private readonly int[,] _sampleCounts;

    private double _prevRpm;
    private double _prevLoad;
    private bool _hasPrev;

    public bool IsEnabled { get; set; } = true;
    public int TotalValidSamples { get; private set; }
    public bool UseExternalAfrMode { get; set; } = false;
    public string ExternalAfrChannelName { get; set; } = "AFR_NTK_415";
    public double TargetAfr { get; set; } = 14.7;

    public AutoTuneAnalyzer()
    {
        _trimSumPct = new double[LoadBins.Length, RpmBins.Length];
        _sampleCounts = new int[LoadBins.Length, RpmBins.Length];
    }

    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_trimSumPct);
            Array.Clear(_sampleCounts);
            TotalValidSamples = 0;
            _hasPrev = false;
        }
    }

    /// <summary>
    /// 每 40ms 餵入一筆 ECU 狀態；僅在熱車穩態 O2 閉環時納入統計，自動過濾急加減速雜訊。
    /// </summary>
    public void RecordSample(EcuState s)
    {
        if (!IsEnabled) return;

        // 過濾條件：必須在熱車、正常運轉、O2 閉環作用中，且非斷油/非WOT/非過渡補油
        bool isClosedLoopValid = s.B_stend && s.b_lr && !s.B_sa && !s.B_vl && !s.B_ukg && s.EngDa_tEng >= 65.0;
        if (!isClosedLoopValid)
        {
            _hasPrev = false;
            return;
        }

        if (!_hasPrev)
        {
            _prevRpm = s.nmot_w;
            _prevLoad = s.rl_w;
            _hasPrev = true;
            return;
        }

        // 穩態判別：40ms 內轉速變化 < 35 rpm 且負荷變化 < 1.2%
        double dRpm = Math.Abs(s.nmot_w - _prevRpm);
        double dLoad = Math.Abs(s.rl_w - _prevLoad);
        _prevRpm = s.nmot_w;
        _prevLoad = s.rl_w;

        if (dRpm > 35.0 || dLoad > 1.2)
            return;

        int rIdx = FindNearestBin(LoadBins, s.rl_w);
        int cIdx = FindNearestBin(RpmBins, s.nmot_w);
        double trimPct = (s.fr_w - 1.0) * 100.0;

        lock (_lock)
        {
            _trimSumPct[rIdx, cIdx] += trimPct;
            _sampleCounts[rIdx, cIdx]++;
            TotalValidSamples++;
        }
    }

    /// <summary>
    /// 支援雙模式自動基礎油量誤差統計：
    /// 1) 閉環模式：統計 ECU 內部 fr_w 修正量；
    /// 2) 外部寬域 AFR 模式 (ES415)：比對外部實測 AFR 與 TargetAfr 的偏差百分比。
    /// </summary>
    public void RecordSampleWithExternalAfr(EcuState s, double? externalAfrValue)
    {
        if (!IsEnabled) return;

        if (!UseExternalAfrMode)
        {
            RecordSample(s);
            return;
        }

        if (!externalAfrValue.HasValue || externalAfrValue.Value < 8.0 || externalAfrValue.Value > 22.0)
            return;
        if (s.B_sa || s.nmot_w < 1000.0)
            return;

        if (!_hasPrev) { _prevRpm = s.nmot_w; _prevLoad = s.rl_w; _hasPrev = true; return; }
        double dRpm = Math.Abs(s.nmot_w - _prevRpm);
        double dLoad = Math.Abs(s.rl_w - _prevLoad);
        _prevRpm = s.nmot_w;
        _prevLoad = s.rl_w;
        if (dRpm > 40.0 || dLoad > 1.5) return;

        int rIdx = FindNearestBin(LoadBins, s.rl_w);
        int cIdx = FindNearestBin(RpmBins, s.nmot_w);
        double errPct = ((externalAfrValue.Value / Math.Max(10.0, TargetAfr)) - 1.0) * 100.0;

        lock (_lock)
        {
            _trimSumPct[rIdx, cIdx] += errPct;
            _sampleCounts[rIdx, cIdx]++;
            TotalValidSamples++;
        }
    }

    /// <summary>
    /// 產生供 WPF DataGrid 顯示的「平均 O2 Trim % 與建議油量修正」矩陣。
    /// </summary>
    public DataTable BuildSuggestionTable()
    {
        var dt = new DataTable();
        dt.Columns.Add("Load% \\ RPM", typeof(string));
        foreach (var rpm in RpmBins)
            dt.Columns.Add($"{rpm:F0}", typeof(string));

        lock (_lock)
        {
            for (int r = 0; r < LoadBins.Length; r++)
            {
                var row = dt.NewRow();
                row[0] = $"{LoadBins[r]:F0}%";
                for (int c = 0; c < RpmBins.Length; c++)
                {
                    int cnt = _sampleCounts[r, c];
                    if (cnt == 0)
                    {
                        row[c + 1] = "-";
                    }
                    else
                    {
                        double avgPct = _trimSumPct[r, c] / cnt;
                        row[c + 1] = $"{avgPct:+0.0;-0.0;0.0}% ({cnt})";
                    }
                }
                dt.Rows.Add(row);
            }
        }
        return dt;
    }

    /// <summary>
    /// 計算整體加權平均 O2 Trim 倍率，可直接套用修正基礎噴油係數 (KRKTE 或 FKKVS)。
    /// </summary>
    public (bool HasEnoughData, double AvgTrimPct, double SuggestedMultiplier) GetOverallSuggestion(int minSamples = 20)
    {
        lock (_lock)
        {
            if (TotalValidSamples < minSamples)
                return (false, 0.0, 1.0);

            double sum = 0.0;
            for (int r = 0; r < LoadBins.Length; r++)
                for (int c = 0; c < RpmBins.Length; c++)
                    sum += _trimSumPct[r, c];

            double avgPct = sum / TotalValidSamples;
            return (true, avgPct, 1.0 + avgPct / 100.0);
        }
    }

    private static int FindNearestBin(double[] bins, double val)
    {
        int best = 0;
        double bestDist = Math.Abs(val - bins[0]);
        for (int i = 1; i < bins.Length; i++)
        {
            double d = Math.Abs(val - bins[i]);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }
}
