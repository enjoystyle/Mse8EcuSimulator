using System;
using System.Collections.Generic;

namespace Mse8EcuSimulator.Models;

public enum DcmBlockKind
{
    Festwert,                 // 單一數值或文字標量 (FESTWERT)
    Festwerteblock,           // 1D 陣列 (FESTWERTEBLOCK)
    Kennlinie,                // 1D 曲線 (KENNLINIE)
    Festkennlinie,            // 固定軸 1D 曲線 (FESTKENNLINIE)
    Gruppenkennlinie,         // 共用軸 1D 曲線 (GRUPPENKENNLINIE)
    Kennfeld,                 // 2D Map (KENNFELD)
    Festkennfeld,             // 固定軸 2D Map (FESTKENNFELD)
    Gruppenkennfeld,          // 共用軸 2D Map (GRUPPENKENNFELD)
    Stuetzstellenverteilung,  // 共用軸定義 (STUETZSTELLENVERTEILUNG)
    Textstring                // 字串參數 (TEXTSTRING)
}

/// <summary>
/// 對應 DCM 檔案內單一標定物件的完整中繼資料與數值，確保解析與匯出 100% 無損。
/// </summary>
public sealed class CalibrationParameter
{
    public string Name { get; set; } = string.Empty;
    public DcmBlockKind Kind { get; set; }
    public string LongName { get; set; } = string.Empty;
    public string Function { get; set; } = string.Empty;

    public string UnitX { get; set; } = string.Empty;
    public string UnitY { get; set; } = string.Empty;
    public string UnitW { get; set; } = string.Empty;

    // 共用軸註記 (例如 *SSTX SNM06LLUB / *SSTY SMI04LLUB)
    public bool IsSharedAxisDef { get; set; } // STUETZSTELLENVERTEILUNG 的 *SST 標記
    public string? SharedAxisX { get; set; }
    public string? SharedAxisY { get; set; }

    public int SizeX { get; set; }
    public int SizeY { get; set; }

    // 數值資料
    public bool IsTextValue { get; set; }
    public double ScalarValue { get; set; }
    public string TextValue { get; set; } = string.Empty;
    public string[] TextArray { get; set; } = Array.Empty<string>();

    public double[] AxisX { get; set; } = Array.Empty<double>();
    public double[] AxisY { get; set; } = Array.Empty<double>();

    /// <summary>
    /// 1D 曲線或 FESTWERTEBLOCK 的數值陣列 (長度 = SizeX)
    /// </summary>
    public double[] Values1D { get; set; } = Array.Empty<double>();

    /// <summary>
    /// 2D Map 數值矩陣 [yIndex, xIndex] (Row = ST/Y, Col = ST/X)
    /// 嚴格對應 BOSCH.DCM.txt 排列方式：每個 ST/Y 對應一列長度為 SizeX 的 WERT。
    /// </summary>
    public double[,] Values2D { get; set; } = new double[0, 0];

    /// <summary>
    /// 1D 線性內插查表 (含邊界夾擠)
    /// </summary>
    public double Lookup1D(double x)
    {
        if (AxisX.Length == 0 || Values1D.Length == 0)
            return ScalarValue;

        int n = Math.Min(AxisX.Length, Values1D.Length);
        if (n == 1 || x <= AxisX[0]) return Values1D[0];
        if (x >= AxisX[n - 1]) return Values1D[n - 1];

        int hi = Array.BinarySearch(AxisX, 0, n, x);
        if (hi >= 0) return Values1D[hi];

        int idxHi = ~hi;
        int idxLo = idxHi - 1;
        double denom = AxisX[idxHi] - AxisX[idxLo];
        if (Math.Abs(denom) < 1e-12) return Values1D[idxLo];

        double t = (x - AxisX[idxLo]) / denom;
        return Values1D[idxLo] + t * (Values1D[idxHi] - Values1D[idxLo]);
    }

    /// <summary>
    /// 2D 雙線性內插查表 (x 對應 ST/X，y 對應 ST/Y)
    /// </summary>
    public double Lookup2D(double x, double y)
    {
        int rows = Values2D.GetLength(0); // Y 軸長度
        int cols = Values2D.GetLength(1); // X 軸長度
        if (rows == 0 || cols == 0) return 0.0;

        (int x0, int x1, double tx) = FindBracket(AxisX, cols, x);
        (int y0, int y1, double ty) = FindBracket(AxisY, rows, y);

        double v00 = Values2D[y0, x0];
        double v10 = Values2D[y0, x1];
        double v01 = Values2D[y1, x0];
        double v11 = Values2D[y1, x1];

        double top = v00 + tx * (v10 - v00);
        double bot = v01 + tx * (v11 - v01);
        return top + ty * (bot - top);
    }

    private static (int i0, int i1, double t) FindBracket(double[] axis, int len, double val)
    {
        if (len <= 1 || axis.Length == 0 || val <= axis[0])
            return (0, 0, 0.0);
        int last = Math.Min(len, axis.Length) - 1;
        if (val >= axis[last])
            return (last, last, 0.0);

        int idx = Array.BinarySearch(axis, 0, last + 1, val);
        if (idx >= 0) return (idx, idx, 0.0);

        int i1 = ~idx;
        int i0 = i1 - 1;
        double denom = axis[i1] - axis[i0];
        double t = Math.Abs(denom) < 1e-12 ? 0.0 : (val - axis[i0]) / denom;
        return (i0, i1, t);
    }

    public static CalibrationParameter CreateScalar(string name, double value, string unitW = "-", string function = "") =>
        new()
        {
            Name = name,
            Kind = DcmBlockKind.Festwert,
            ScalarValue = value,
            UnitW = unitW,
            Function = function
        };

    public static CalibrationParameter CreateCurve1D(
        string name, double[] axisX, double[] values,
        string unitX = "", string unitW = "", string function = "",
        DcmBlockKind kind = DcmBlockKind.Kennlinie) =>
        new()
        {
            Name = name,
            Kind = kind,
            SizeX = axisX.Length,
            AxisX = axisX,
            Values1D = values,
            UnitX = unitX,
            UnitW = unitW,
            Function = function
        };

    public static CalibrationParameter CreateMap2D(
        string name, double[] axisX, double[] axisY, double[,] values,
        string unitX = "", string unitY = "", string unitW = "", string function = "",
        DcmBlockKind kind = DcmBlockKind.Kennfeld) =>
        new()
        {
            Name = name,
            Kind = kind,
            SizeX = axisX.Length,
            SizeY = axisY.Length,
            AxisX = axisX,
            AxisY = axisY,
            Values2D = values,
            UnitX = unitX,
            UnitY = unitY,
            UnitW = unitW,
            Function = function
        };
}

/// <summary>
/// 對應 DCM 檔頭的 FUNKTIONEN 區段項目
/// </summary>
public sealed record DcmFunctionEntry(string Name, string Version, string Description);

/// <summary>
/// 完整的 DCM 檔案記憶體表示，保留原始註解與參數順序以便無損匯出。
/// </summary>
public sealed class DcmDocument
{
    public List<string> HeaderComments { get; } = new();
    public string FormatVersion { get; set; } = "2.0";
    public List<string> PostFormatComments { get; } = new();
    public List<DcmFunctionEntry> Functions { get; } = new();

    /// <summary>依出現順序保存所有參數，確保匯出 Diff 最小化。</summary>
    public List<CalibrationParameter> OrderedParameters { get; } = new();

    /// <summary>大小寫不敏感的快速查詢索引。</summary>
    public Dictionary<string, CalibrationParameter> Parameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void AddOrReplace(CalibrationParameter param)
    {
        if (Parameters.TryGetValue(param.Name, out var existing))
        {
            int idx = OrderedParameters.IndexOf(existing);
            if (idx >= 0) OrderedParameters[idx] = param;
            Parameters[param.Name] = param;
        }
        else
        {
            OrderedParameters.Add(param);
            Parameters[param.Name] = param;
        }
    }
}
