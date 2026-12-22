using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;

namespace Mse8EcuSimulator.Services;

public enum SteadyCalMode
{
    MultiPointRidgeSolve = 0, // 模式 A：多點定速聯立求解（推薦）
    SinglePointAutoWrite = 1, // 模式 B：單點即時自動寫入
    ManualPointConfirm = 2    // 模式 C：手動逐點確認寫入
}

public enum SinglePointWeightRule
{
    Proportional = 0,         // 比例分配 (w_i * E * Gain)
    NormalizedProjection = 1  // 權重正規化投影 (w_i / Σw^2 * E * Gain)
}

public enum SteadyMapPreviewMode
{
    SuggestedDeltaPct = 0,    // 建議修正 %
    AccumulatedWeight = 1,    // 累積權重
    PredictedNewValue = 2     // 套用後預估數值
}

public sealed record BilinearNeighbor(
    int Row,
    int Col,
    double Weight,
    double AxisXVal,
    double AxisYVal);

public sealed class SteadyPointRecord : INotifyPropertyChanged
{
    private bool _isEnabled = true;
    private double? _predictedResidualPct;
    private bool _isInTargetBand;
    private bool _isDualTableDiffExceeded;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
        }
    }

    public bool IsInTargetBand
    {
        get => _isInTargetBand;
        set
        {
            if (_isInTargetBand == value) return;
            _isInTargetBand = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsInTargetBand)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TargetBandStatusText)));
        }
    }

    public bool IsDualTableDiffExceeded
    {
        get => _isDualTableDiffExceeded;
        set
        {
            if (_isDualTableDiffExceeded == value) return;
            _isDualTableDiffExceeded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDualTableDiffExceeded)));
        }
    }

    public string TargetBandStatusText => _isInTargetBand ? "✔ 已達標" : "● 未達標";

    public void UpdateTargetBandStatus(double lowerPct, double upperPct)
    {
        double checkVal = PredictedResidualPct ?? ErrorPct;
        IsInTargetBand = BilinearLeastSquaresCalibrator.IsWithinTargetBand(checkVal, lowerPct, upperPct);
    }

    public void UpdateDualTableDiffStatus(double lowerPct, double upperPct)
    {
        IsDualTableDiffExceeded = DualTableDiffPct.HasValue &&
                                  !BilinearLeastSquaresCalibrator.IsWithinTargetBand(DualTableDiffPct.Value, lowerPct, upperPct);
    }

    public string Timestamp { get; init; } = string.Empty;
    public double X { get; init; }
    public double Y { get; init; }
    public double? SecondaryY { get; init; }
    public double MeasuredValue { get; init; }
    public double TargetValue { get; init; }
    public double ErrorPct { get; init; }
    public double? MapFuelOutput { get; init; }
    public double? TpsFuelOutput { get; init; }
    public double? DualTableDiffPct { get; init; }
    public string DualTableDiffDisplay => DualTableDiffPct.HasValue
        ? $"{DualTableDiffPct.Value:+0.00;-0.00;0.00}%"
        : "—";
    public IReadOnlyList<BilinearNeighbor> Neighbors { get; init; } = Array.Empty<BilinearNeighbor>();

    public double? PredictedResidualPct
    {
        get => _predictedResidualPct;
        set
        {
            if (_predictedResidualPct == value) return;
            _predictedResidualPct = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PredictedResidualPct)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PredictedResidualDisplay)));
        }
    }

    public string PredictedResidualDisplay => _predictedResidualPct.HasValue
        ? $"{_predictedResidualPct.Value:+0.00;-0.00;0.00}"
        : "—";

    public string NeighborsSummary => Neighbors.Count == 0
        ? "—"
        : string.Join(" | ", Neighbors
            .OrderByDescending(n => n.Weight)
            .Select(n => $"[R{n.Row},C{n.Col}]={n.Weight:F2}"));

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class BilinearLeastSquaresCalibrator
{
    public static bool IsWithinTargetBand(double valuePct, double lowerPct, double upperPct)
    {
        double lo = Math.Min(lowerPct, upperPct);
        double hi = Math.Max(lowerPct, upperPct);
        return valuePct >= lo && valuePct <= hi;
    }

    public ObservableCollection<SteadyPointRecord> Records { get; } = new();

    private double _anchorX;
    private double _anchorY;
    private double _holdElapsedSec;
    private double _valSum;
    private double _auxSum;
    private int _valCount;
    private bool _capturedInCurrentHold;

    public double[,]? LastSolvedDeltaPct { get; private set; }
    public double[,]? LastAccumulatedWeight { get; private set; }
    public double[,]? LastProjectedValueMap { get; private set; }
    public bool[,]? LastSaturatedClampMask { get; private set; }
    public double[,]? InitialMapSnapshot { get; private set; }
    public string SnapshotMapName { get; private set; } = string.Empty;

    public bool IsCellSaturatedClamped(int row, int col) =>
        LastSaturatedClampMask != null &&
        row >= 0 && row < LastSaturatedClampMask.GetLength(0) &&
        col >= 0 && col < LastSaturatedClampMask.GetLength(1) &&
        LastSaturatedClampMask[row, col];

    public double GetCellAccumulatedWeight(int row, int col) =>
        LastAccumulatedWeight != null &&
        row >= 0 && row < LastAccumulatedWeight.GetLength(0) &&
        col >= 0 && col < LastAccumulatedWeight.GetLength(1)
            ? LastAccumulatedWeight[row, col]
            : 0.0;

    public void ResetSnapshot()
    {
        InitialMapSnapshot = null;
        SnapshotMapName = string.Empty;
        LastSolvedDeltaPct = null;
        LastAccumulatedWeight = null;
        LastProjectedValueMap = null;
        LastSaturatedClampMask = null;
    }

    public void EnsureSnapshot(string mapName, double[,] currentMap)
    {
        if (InitialMapSnapshot != null &&
            string.Equals(SnapshotMapName, mapName, StringComparison.OrdinalIgnoreCase) &&
            InitialMapSnapshot.GetLength(0) == currentMap.GetLength(0) &&
            InitialMapSnapshot.GetLength(1) == currentMap.GetLength(1))
        {
            return;
        }

        int r = currentMap.GetLength(0);
        int c = currentMap.GetLength(1);
        InitialMapSnapshot = new double[r, c];
        Array.Copy(currentMap, InitialMapSnapshot, currentMap.Length);
        SnapshotMapName = mapName;
    }

    public void ResetSteadyBuffer()
    {
        _holdElapsedSec = 0;
        _valSum = 0;
        _auxSum = 0;
        _valCount = 0;
        _capturedInCurrentHold = false;
    }

    /// <summary>
    /// 計算 (x, y) 在 2D MAP 軸上的雙線性內插相鄰格點索引與權重（總和為 1；落在軸上或邊界時自動退化為 2 點或 1 點）。
    /// </summary>
    public static List<BilinearNeighbor> ComputeBilinearNeighbors(double[] axisX, double[] axisY, double x, double y)
    {
        var result = new List<BilinearNeighbor>(4);
        if (axisX.Length == 0 || axisY.Length == 0)
            return result;

        FindBracket(axisX, x, out int c0, out int c1, out double tx);
        FindBracket(axisY, y, out int r0, out int r1, out double ty);

        var merged = new Dictionary<(int Row, int Col), double>();
        void AddWeight(int r, int c, double w)
        {
            if (w <= 1e-6) return;
            var key = (r, c);
            merged[key] = merged.TryGetValue(key, out double cur) ? cur + w : w;
        }

        AddWeight(r0, c0, (1.0 - ty) * (1.0 - tx));
        AddWeight(r0, c1, (1.0 - ty) * tx);
        AddWeight(r1, c0, ty * (1.0 - tx));
        AddWeight(r1, c1, ty * tx);

        double sum = merged.Values.Sum();
        if (sum <= 1e-9)
        {
            merged.Clear();
            merged[(r0, c0)] = 1.0;
            sum = 1.0;
        }

        foreach (var kv in merged)
        {
            result.Add(new BilinearNeighbor(
                kv.Key.Row,
                kv.Key.Col,
                kv.Value / sum,
                axisX[kv.Key.Col],
                axisY[kv.Key.Row]));
        }

        return result;
    }

    private static void FindBracket(double[] axis, double val, out int i0, out int i1, out double t)
    {
        int n = axis.Length;
        if (n == 1)
        {
            i0 = 0; i1 = 0; t = 0.0;
            return;
        }

        bool ascending = axis[^1] >= axis[0];
        if (ascending)
        {
            if (val <= axis[0]) { i0 = 0; i1 = 0; t = 0.0; return; }
            if (val >= axis[^1]) { i0 = n - 1; i1 = n - 1; t = 0.0; return; }
            for (int i = 0; i < n - 1; i++)
            {
                if (val >= axis[i] && val <= axis[i + 1])
                {
                    double span = axis[i + 1] - axis[i];
                    if (Math.Abs(span) <= 1e-12) { i0 = i; i1 = i; t = 0.0; return; }
                    i0 = i; i1 = i + 1; t = (val - axis[i]) / span;
                    return;
                }
            }
        }
        else
        {
            if (val >= axis[0]) { i0 = 0; i1 = 0; t = 0.0; return; }
            if (val <= axis[^1]) { i0 = n - 1; i1 = n - 1; t = 0.0; return; }
            for (int i = 0; i < n - 1; i++)
            {
                if (val <= axis[i] && val >= axis[i + 1])
                {
                    double span = axis[i + 1] - axis[i];
                    if (Math.Abs(span) <= 1e-12) { i0 = i; i1 = i; t = 0.0; return; }
                    i0 = i; i1 = i + 1; t = (val - axis[i]) / span;
                    return;
                }
            }
        }

        i0 = 0; i1 = 0; t = 0.0;
    }

    /// <summary>
    /// 累計穩態視窗；若達到穩態時間則回傳新建立的 SteadyPointRecord。
    /// </summary>
    public bool TickSteadyMonitor(
        double x,
        double y,
        double measuredVal,
        double xTol,
        double yTol,
        double holdSec,
        double dtSec,
        out double avgMeasured,
        out double progressSec) =>
        TickSteadyMonitor(x, y, measuredVal, 0.0, xTol, yTol, holdSec, dtSec, out avgMeasured, out _, out progressSec);

    public bool TickSteadyMonitor(
        double x,
        double y,
        double measuredVal,
        double auxVal,
        double xTol,
        double yTol,
        double holdSec,
        double dtSec,
        out double avgMeasured,
        out double avgAuxVal,
        out double progressSec,
        AxisToleranceMode xTolMode = AxisToleranceMode.Absolute,
        AxisToleranceMode yTolMode = AxisToleranceMode.Absolute)
    {
        avgMeasured = measuredVal;
        avgAuxVal = auxVal;
        if (_valCount == 0 ||
            !AxisToleranceHelper.IsWithinTolerance(x, _anchorX, xTol, xTolMode) ||
            !AxisToleranceHelper.IsWithinTolerance(y, _anchorY, yTol, yTolMode))
        {
            _anchorX = x;
            _anchorY = y;
            _holdElapsedSec = 0;
            _valSum = 0;
            _auxSum = 0;
            _valCount = 0;
            _capturedInCurrentHold = false;
        }

        _valSum += measuredVal;
        _auxSum += auxVal;
        _valCount++;
        _holdElapsedSec += dtSec;
        avgMeasured = _valSum / _valCount;
        avgAuxVal = _auxSum / _valCount;
        progressSec = _holdElapsedSec;

        if (!_capturedInCurrentHold && _holdElapsedSec >= Math.Max(0.3, holdSec))
        {
            _capturedInCurrentHold = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 模式 A：阻尼最小二乘法聯立求解 min Σ(W_k * Δc - E_k)^2 + λ * Σ(Δc_i)^2。
    /// </summary>
    public (double[,] DeltaPct, double[,] AccumWeight) SolveRidgeLeastSquares(
        int rows,
        int cols,
        double lambda,
        double maxTotalTrimPct)
    {
        var deltaPct = new double[rows, cols];
        var accumWeight = new double[rows, cols];
        var enabled = Records.Where(r => r.IsEnabled && r.Neighbors.Count > 0).ToList();
        if (enabled.Count == 0)
        {
            foreach (var r in Records)
                r.PredictedResidualPct = null;
            LastSolvedDeltaPct = deltaPct;
            LastAccumulatedWeight = accumWeight;
            return (deltaPct, accumWeight);
        }

        // 只針對有參與計算的格點建立稠密小矩陣 (通常數十格以內)
        var cellToIdx = new Dictionary<(int Row, int Col), int>();
        var idxToCell = new List<(int Row, int Col)>();
        foreach (var rec in enabled)
        {
            foreach (var n in rec.Neighbors)
            {
                if (n.Row < 0 || n.Row >= rows || n.Col < 0 || n.Col >= cols) continue;
                accumWeight[n.Row, n.Col] += n.Weight;
                var key = (n.Row, n.Col);
                if (!cellToIdx.ContainsKey(key))
                {
                    cellToIdx[key] = idxToCell.Count;
                    idxToCell.Add(key);
                }
            }
        }

        int m = idxToCell.Count;
        if (m == 0)
        {
            LastSolvedDeltaPct = deltaPct;
            LastAccumulatedWeight = accumWeight;
            return (deltaPct, accumWeight);
        }

        double[,] a = new double[m, m];
        double[] b = new double[m];
        double reg = Math.Max(1e-6, lambda);

        for (int i = 0; i < m; i++)
            a[i, i] = reg;

        foreach (var rec in enabled)
        {
            foreach (var ni in rec.Neighbors)
            {
                if (!cellToIdx.TryGetValue((ni.Row, ni.Col), out int i)) continue;
                b[i] += ni.Weight * rec.ErrorPct;
                foreach (var nj in rec.Neighbors)
                {
                    if (!cellToIdx.TryGetValue((nj.Row, nj.Col), out int j)) continue;
                    a[i, j] += ni.Weight * nj.Weight;
                }
            }
        }

        double[] sol = SolveLinearSystemGaussian(a, b, m);
        double clampMax = Math.Max(0.1, Math.Abs(maxTotalTrimPct));
        for (int i = 0; i < m; i++)
        {
            var (r, c) = idxToCell[i];
            deltaPct[r, c] = Math.Clamp(sol[i], -clampMax, clampMax);
        }

        // 回算每筆定速點套用 Δc 後的預估殘差 %
        foreach (var rec in Records)
        {
            if (!rec.IsEnabled || rec.Neighbors.Count == 0)
            {
                rec.PredictedResidualPct = null;
                continue;
            }
            double appliedEffect = 0;
            foreach (var n in rec.Neighbors)
            {
                if (n.Row >= 0 && n.Row < rows && n.Col >= 0 && n.Col < cols)
                    appliedEffect += n.Weight * deltaPct[n.Row, n.Col];
            }
            rec.PredictedResidualPct = Math.Round(rec.ErrorPct - appliedEffect, 2);
        }

        LastSolvedDeltaPct = deltaPct;
        LastAccumulatedWeight = accumWeight;
        LastProjectedValueMap = null;
        LastSaturatedClampMask = null;
        return (deltaPct, accumWeight);
    }

    /// <summary>
    /// 由實測點投影產生副表預覽（以 (X, SecondaryY) 對主表輸出值進行 Ridge 聯立求解，
    /// 飽和區橫向平推 Clamp 並標記 SaturatedMask，避免不合理外推放大）。
    /// </summary>
    public (double[,] DeltaPct, double[,] AccumWeight, double[,] ProjectedMap, bool[,] SaturatedMask, int UsedPointCount, int ClampedCellCount) ProjectSecondaryTable(
        double[,] currentTargetMap,
        double[] axisX,
        double[] axisY,
        double lambda,
        double maxTotalTrimPct,
        double? baroRefValue,
        double[,]? mainReferenceMap = null,
        double[]? mainAxisX = null)
    {
        int rows = currentTargetMap.GetLength(0);
        int cols = currentTargetMap.GetLength(1);
        var deltaPct = new double[rows, cols];
        var accumWeight = new double[rows, cols];
        var projectedMap = (double[,])currentTargetMap.Clone();
        var saturatedMask = new bool[rows, cols];

        var samples = new List<(SteadyPointRecord Rec, double MainOut, List<BilinearNeighbor> Neighbors)>();
        foreach (var rec in Records)
        {
            if (!rec.IsEnabled) continue;
            double? mainOut = rec.MapFuelOutput ?? (rec.TargetValue > 0 ? rec.TargetValue : null);
            if (!mainOut.HasValue || mainOut.Value <= 1e-6) continue;

            double secY = rec.SecondaryY ?? rec.Y;
            var nb = ComputeBilinearNeighbors(axisX, axisY, rec.X, secY);
            if (nb.Count == 0) continue;
            samples.Add((rec, mainOut.Value, nb));
        }

        if (samples.Count == 0)
        {
            LastSolvedDeltaPct = deltaPct;
            LastAccumulatedWeight = accumWeight;
            LastProjectedValueMap = null;
            LastSaturatedClampMask = null;
            return (deltaPct, accumWeight, projectedMap, saturatedMask, 0, 0);
        }

        var cellToIdx = new Dictionary<(int Row, int Col), int>();
        var idxToCell = new List<(int Row, int Col)>();
        foreach (var s in samples)
        {
            foreach (var n in s.Neighbors)
            {
                if (n.Row < 0 || n.Row >= rows || n.Col < 0 || n.Col >= cols) continue;
                accumWeight[n.Row, n.Col] += n.Weight;
                var key = (n.Row, n.Col);
                if (!cellToIdx.ContainsKey(key))
                {
                    cellToIdx[key] = idxToCell.Count;
                    idxToCell.Add(key);
                }
            }
        }

        int m = idxToCell.Count;
        if (m > 0)
        {
            double[,] a = new double[m, m];
            double[] b = new double[m];
            double reg = Math.Max(1e-6, lambda);
            for (int i = 0; i < m; i++)
                a[i, i] = reg;

            foreach (var s in samples)
            {
                double basePred = 0.0;
                foreach (var n in s.Neighbors)
                {
                    if (n.Row >= 0 && n.Row < rows && n.Col >= 0 && n.Col < cols)
                        basePred += n.Weight * currentTargetMap[n.Row, n.Col];
                }
                double residual = s.MainOut - basePred;

                foreach (var ni in s.Neighbors)
                {
                    if (!cellToIdx.TryGetValue((ni.Row, ni.Col), out int i)) continue;
                    b[i] += ni.Weight * residual;
                    foreach (var nj in s.Neighbors)
                    {
                        if (!cellToIdx.TryGetValue((nj.Row, nj.Col), out int j)) continue;
                        a[i, j] += ni.Weight * nj.Weight;
                    }
                }
            }

            double[] dv = SolveLinearSystemGaussian(a, b, m);
            for (int i = 0; i < m; i++)
            {
                var (r, c) = idxToCell[i];
                projectedMap[r, c] = Math.Round(currentTargetMap[r, c] + dv[i], 4);
            }
        }

        // 飽和區平推 (Clamp)：由低開度往高開度掃描，高開度未涵蓋或達氣壓飽和區直接平推，不做向上外推放大
        bool yAscending = axisY.Length < 2 || axisY[^1] >= axisY[0];
        int[] rowOrder = yAscending
            ? Enumerable.Range(0, rows).ToArray()
            : Enumerable.Range(0, rows).Reverse().ToArray();

        int clampedCount = 0;
        for (int c = 0; c < cols; c++)
        {
            int satOrderIdx = -1;
            for (int oi = 0; oi < rowOrder.Length; oi++)
            {
                if (accumWeight[rowOrder[oi], c] >= 0.05)
                    satOrderIdx = oi;
            }

            double? satRefVal = null;
            if (baroRefValue.HasValue && baroRefValue.Value > 10.0)
            {
                var satSamples = samples
                    .Where(s => s.Rec.Y >= 0.95 * baroRefValue.Value && s.Neighbors.Any(n => n.Col == c && n.Weight >= 0.05))
                    .ToList();
                if (satSamples.Count > 0)
                    satRefVal = satSamples.Average(s => s.MainOut);
            }

            double plateauVal = 0.0;
            if (satRefVal.HasValue && satRefVal.Value > 0)
            {
                plateauVal = satRefVal.Value;
            }
            else if (satOrderIdx >= 0)
            {
                plateauVal = projectedMap[rowOrder[satOrderIdx], c];
            }
            else if (mainReferenceMap != null && mainAxisX != null && mainAxisX.Length > 0 && c < axisX.Length)
            {
                int mainRows = mainReferenceMap.GetLength(0);
                int mainCols = mainReferenceMap.GetLength(1);
                if (mainRows > 0 && mainCols > 0)
                {
                    int nearestMainCol = 0;
                    double bestDiff = Math.Abs(axisX[c] - mainAxisX[0]);
                    for (int mc = 1; mc < Math.Min(mainCols, mainAxisX.Length); mc++)
                    {
                        double d = Math.Abs(axisX[c] - mainAxisX[mc]);
                        if (d < bestDiff) { bestDiff = d; nearestMainCol = mc; }
                    }
                    double baroScale = (baroRefValue is >= 0.5 and <= 1.2) ? baroRefValue.Value : 1.0;
                    plateauVal = mainReferenceMap[mainRows - 1, nearestMainCol] * baroScale;
                }
            }

            if (satOrderIdx >= 0 && plateauVal > 0)
            {
                for (int oi = satOrderIdx + 1; oi < rowOrder.Length; oi++)
                {
                    int r = rowOrder[oi];
                    bool unmeasured = accumWeight[r, c] < 0.05;
                    bool overSat = satRefVal.HasValue && projectedMap[r, c] > plateauVal;
                    if (unmeasured || overSat)
                    {
                        projectedMap[r, c] = Math.Round(plateauVal, 4);
                        saturatedMask[r, c] = true;
                        clampedCount++;
                    }
                }
            }
        }

        double clampMax = Math.Max(0.1, Math.Abs(maxTotalTrimPct));
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                double baseVal = currentTargetMap[r, c];
                if (Math.Abs(baseVal) > 1e-9)
                {
                    double rawPct = ((projectedMap[r, c] - baseVal) / baseVal) * 100.0;
                    double clampedPct = Math.Clamp(rawPct, -clampMax, clampMax);
                    deltaPct[r, c] = clampedPct;
                    if (Math.Abs(rawPct - clampedPct) > 1e-6)
                        projectedMap[r, c] = Math.Round(baseVal * (1.0 + clampedPct / 100.0), 4);
                }
                else
                {
                    deltaPct[r, c] = 0.0;
                }
            }
        }

        LastSolvedDeltaPct = deltaPct;
        LastAccumulatedWeight = accumWeight;
        LastProjectedValueMap = projectedMap;
        LastSaturatedClampMask = saturatedMask;
        return (deltaPct, accumWeight, projectedMap, saturatedMask, samples.Count, clampedCount);
    }

    /// <summary>
    /// 模式 B：單點穩態權重即時修正（支援比例分配與權重正規化投影）。
    /// </summary>
    public static double[,] ComputeSinglePointDelta(
        int rows,
        int cols,
        SteadyPointRecord point,
        SinglePointWeightRule rule,
        double gain,
        double maxStepPct)
    {
        var delta = new double[rows, cols];
        if (point.Neighbors.Count == 0)
            return delta;

        double wSqSum = point.Neighbors.Sum(n => n.Weight * n.Weight);
        if (wSqSum < 1e-6) wSqSum = 1.0;

        double stepLimit = Math.Max(0.1, Math.Abs(maxStepPct));
        foreach (var n in point.Neighbors)
        {
            if (n.Row < 0 || n.Row >= rows || n.Col < 0 || n.Col >= cols) continue;
            double factor = rule == SinglePointWeightRule.NormalizedProjection
                ? (n.Weight / wSqSum)
                : n.Weight;
            double d = factor * point.ErrorPct * gain;
            delta[n.Row, n.Col] = Math.Clamp(d, -stepLimit, stepLimit);
        }
        return delta;
    }

    private static double[] SolveLinearSystemGaussian(double[,] a, double[] b, int n)
    {
        double[] x = new double[n];
        for (int k = 0; k < n; k++)
        {
            int maxRow = k;
            double maxVal = Math.Abs(a[k, k]);
            for (int i = k + 1; i < n; i++)
            {
                double v = Math.Abs(a[i, k]);
                if (v > maxVal) { maxVal = v; maxRow = i; }
            }

            if (maxRow != k)
            {
                for (int j = k; j < n; j++)
                    (a[k, j], a[maxRow, j]) = (a[maxRow, j], a[k, j]);
                (b[k], b[maxRow]) = (b[maxRow], b[k]);
            }

            double pivot = a[k, k];
            if (Math.Abs(pivot) < 1e-12) continue;

            for (int i = k + 1; i < n; i++)
            {
                double factor = a[i, k] / pivot;
                if (Math.Abs(factor) < 1e-15) continue;
                for (int j = k; j < n; j++)
                    a[i, j] -= factor * a[k, j];
                b[i] -= factor * b[k];
            }
        }

        for (int i = n - 1; i >= 0; i--)
        {
            double sum = b[i];
            for (int j = i + 1; j < n; j++)
                sum -= a[i, j] * x[j];
            x[i] = Math.Abs(a[i, i]) > 1e-12 ? sum / a[i, i] : 0.0;
        }
        return x;
    }
}
