using System;
using System.Collections.Generic;
using System.Globalization;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Services;

public sealed record CalibrationDiffEntry(
    string ParameterName,
    string ChineseName,
    string Location,
    double OriginalValue,
    double CurrentValue,
    double Delta,
    string Unit)
{
    public string DeltaText => $"{Delta:+0.######;-0.######;0}";
}

/// <summary>
/// 標定版本基線與差異比對服務 (Diff & Undo)。
/// </summary>
public sealed class CalibrationDiffService
{
    private const double Epsilon = 1e-4;

    private readonly Dictionary<string, BaselineSnapshot> _baselines = new(StringComparer.OrdinalIgnoreCase);

    private sealed class BaselineSnapshot
    {
        public double Scalar { get; init; }
        public double[]? Values1D { get; init; }
        public double[,]? Values2D { get; init; }
    }

    public void Clear() => _baselines.Clear();

    /// <summary>
    /// 擷取目前整份 CalibrationData 作為「原始載入基準」。
    /// </summary>
    public void CaptureBaseline(CalibrationData cal)
    {
        _baselines.Clear();
        foreach (var kv in cal.Document.Parameters)
        {
            var p = kv.Value;
            _baselines[kv.Key] = new BaselineSnapshot
            {
                Scalar = p.ScalarValue,
                Values1D = p.Values1D.Length > 0 ? (double[])p.Values1D.Clone() : null,
                Values2D = p.Values2D.Length > 0 ? (double[,])p.Values2D.Clone() : null
            };
        }
    }

    /// <summary>
    /// 更新單一參數的比對基準 (例如從 INCA Online 首次讀回實車數值時)。
    /// </summary>
    public void UpdateParameterBaseline(CalibrationParameter p)
    {
        _baselines[p.Name] = new BaselineSnapshot
        {
            Scalar = p.ScalarValue,
            Values1D = p.Values1D.Length > 0 ? (double[])p.Values1D.Clone() : null,
            Values2D = p.Values2D.Length > 0 ? (double[,])p.Values2D.Clone() : null
        };
    }

    /// <summary>
    /// 檢查該參數是否已有對應維度的有效比對基準（避免首次從 INCA 讀入實車數值前誤判為已修改）。
    /// </summary>
    public bool HasPopulatedBaseline(CalibrationParameter p)
    {
        if (!_baselines.TryGetValue(p.Name, out var b))
            return false;

        if (p.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
            return b.Values2D != null && b.Values2D.GetLength(0) == p.Values2D.GetLength(0) && b.Values2D.GetLength(1) == p.Values2D.GetLength(1);

        if (p.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie or DcmBlockKind.Festwerteblock)
            return b.Values1D != null && b.Values1D.Length == p.Values1D.Length;

        return !double.IsNaN(b.Scalar);
    }

    public bool IsScalarModified(CalibrationParameter p)
    {
        if (!_baselines.TryGetValue(p.Name, out var b)) return false;
        return Math.Abs(p.ScalarValue - b.Scalar) > Epsilon;
    }

    /// <summary>
    /// 判斷 1D/2D 表格中特定 (rowIdx, colIdx) 儲存格是否已被修改 (供 WPF DataGrid 黃底標示用)。
    /// 注意：DataGrid 第 0 欄為座標軸，數值欄從 colIdx = 1 開始。
    /// </summary>
    public bool IsTableCellModified(CalibrationParameter p, int rowIdx, int dataGridColIdx)
    {
        if (dataGridColIdx <= 0 || !_baselines.TryGetValue(p.Name, out var b))
            return false;

        if (p.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
        {
            if (b.Values1D == null || rowIdx < 0 || rowIdx >= p.Values1D.Length || rowIdx >= b.Values1D.Length)
                return false;
            return Math.Abs(p.Values1D[rowIdx] - b.Values1D[rowIdx]) > Epsilon;
        }

        if (p.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
        {
            int xIdx = dataGridColIdx - 1;
            if (b.Values2D == null) return false;
            int rows = p.Values2D.GetLength(0);
            int cols = p.Values2D.GetLength(1);
            if (rowIdx < 0 || rowIdx >= rows || xIdx < 0 || xIdx >= cols) return false;
            if (rowIdx >= b.Values2D.GetLength(0) || xIdx >= b.Values2D.GetLength(1)) return false;

            return Math.Abs(p.Values2D[rowIdx, xIdx] - b.Values2D[rowIdx, xIdx]) > Epsilon;
        }

        return false;
    }

    /// <summary>
    /// 掃描全部參數，回傳與原始 .dcm 有差異的所有項目清單。
    /// </summary>
    public List<CalibrationDiffEntry> ComputeAllDiffs(CalibrationData cal)
    {
        var diffs = new List<CalibrationDiffEntry>();

        foreach (var p in cal.Document.OrderedParameters)
        {
            if (!_baselines.TryGetValue(p.Name, out var b)) continue;
            string cn = ParameterCatalog.TryGet(p.Name, out var doc) ? doc.ChineseName : p.LongName;

            if (p.Kind == DcmBlockKind.Festwert && !p.IsTextValue)
            {
                double delta = p.ScalarValue - b.Scalar;
                if (Math.Abs(delta) > Epsilon)
                    diffs.Add(new(p.Name, cn, "Scalar", b.Scalar, p.ScalarValue, delta, p.UnitW));
            }
            else if (p.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie
                     && b.Values1D != null)
            {
                int n = Math.Min(p.Values1D.Length, b.Values1D.Length);
                for (int i = 0; i < n; i++)
                {
                    double delta = p.Values1D[i] - b.Values1D[i];
                    if (Math.Abs(delta) > Epsilon)
                    {
                        string xLbl = i < p.AxisX.Length ? p.AxisX[i].ToString("G5", CultureInfo.InvariantCulture) : i.ToString();
                        diffs.Add(new(p.Name, cn, $"X={xLbl}", b.Values1D[i], p.Values1D[i], delta, p.UnitW));
                    }
                }
            }
            else if (p.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld
                     && b.Values2D != null)
            {
                int rows = Math.Min(p.Values2D.GetLength(0), b.Values2D.GetLength(0));
                int cols = Math.Min(p.Values2D.GetLength(1), b.Values2D.GetLength(1));
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        double delta = p.Values2D[r, c] - b.Values2D[r, c];
                        if (Math.Abs(delta) > Epsilon)
                        {
                            string xLbl = c < p.AxisX.Length ? p.AxisX[c].ToString("G5", CultureInfo.InvariantCulture) : $"X{c}";
                            string yLbl = r < p.AxisY.Length ? p.AxisY[r].ToString("G5", CultureInfo.InvariantCulture) : $"Y{r}";
                            diffs.Add(new(p.Name, cn, $"Y={yLbl}, X={xLbl}", b.Values2D[r, c], p.Values2D[r, c], delta, p.UnitW));
                        }
                    }
                }
            }
        }

        return diffs;
    }

    /// <summary>還原單一參數回原始載入值。</summary>
    public bool RevertParameter(CalibrationData cal, string name)
    {
        if (!cal.Document.Parameters.TryGetValue(name, out var p) || !_baselines.TryGetValue(name, out var b))
            return false;

        p.ScalarValue = b.Scalar;
        if (b.Values1D != null && p.Values1D.Length == b.Values1D.Length)
            Array.Copy(b.Values1D, p.Values1D, b.Values1D.Length);
        if (b.Values2D != null && p.Values2D.Length == b.Values2D.Length)
            Array.Copy(b.Values2D, p.Values2D, b.Values2D.Length);

        return true;
    }

    /// <summary>一鍵還原所有已修改參數回原始載入值。</summary>
    public int RevertAll(CalibrationData cal)
    {
        int count = 0;
        foreach (var name in _baselines.Keys)
        {
            if (RevertParameter(cal, name))
                count++;
        }
        return count;
    }
}
