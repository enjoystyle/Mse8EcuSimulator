using System;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Parsers;

namespace Mse8EcuSimulator.Targets;

/// <summary>
/// 記憶體內標定目標實作，與模擬引擎共用同一份 CalibrationData 實體。
/// </summary>
public sealed class SimulatorTarget : ICalibrationTarget
{
    private readonly CalibrationData _calibration;

    public string TargetName => "In-Memory MSE8.0 Simulator";
    public bool IsConnected => true;

    public event EventHandler<string>? ParameterChanged;

    public SimulatorTarget(CalibrationData calibration)
    {
        _calibration = calibration ?? throw new ArgumentNullException(nameof(calibration));
    }

    public double ReadScalar(string name)
    {
        var param = RequireParameter(name);
        return param.ScalarValue;
    }

    public void WriteScalar(string name, double value)
    {
        var param = RequireParameter(name);
        param.ScalarValue = value;
        param.IsTextValue = false;
        ParameterChanged?.Invoke(this, name);
    }

    public double[] ReadCurve1D(string name)
    {
        var param = RequireParameter(name);
        return (double[])param.Values1D.Clone();
    }

    public void WriteCurve1D(string name, double[] values)
    {
        var param = RequireParameter(name);
        if (values.Length != param.Values1D.Length)
            throw new ArgumentException($"曲線 {name} 長度不符：預期 {param.Values1D.Length}，傳入 {values.Length}。");

        Array.Copy(values, param.Values1D, values.Length);
        ParameterChanged?.Invoke(this, name);
    }

    public double[,] ReadMap2D(string name)
    {
        var param = RequireParameter(name);
        return (double[,])param.Values2D.Clone();
    }

    public void WriteMap2D(string name, double[,] values)
    {
        var param = RequireParameter(name);
        int rows = param.Values2D.GetLength(0);
        int cols = param.Values2D.GetLength(1);
        if (values.GetLength(0) != rows || values.GetLength(1) != cols)
            throw new ArgumentException($"Map {name} 維度不符：預期 [{rows}x{cols}]，傳入 [{values.GetLength(0)}x{values.GetLength(1)}]。");

        Array.Copy(values, param.Values2D, values.Length);
        ParameterChanged?.Invoke(this, name);
    }

    public void WriteMap2DCell(string name, int yIndex, int xIndex, double value)
    {
        var param = RequireParameter(name);
        param.Values2D[yIndex, xIndex] = value;
        ParameterChanged?.Invoke(this, name);
    }

    public CalibrationParameter? GetParameterMetadata(string name) =>
        _calibration.Document.Parameters.TryGetValue(name, out var param) ? param : null;

    public void ExportDcm(string filePath)
    {
        DcmParser.Export(_calibration.Document, filePath);
    }

    private CalibrationParameter RequireParameter(string name)
    {
        if (!_calibration.Document.Parameters.TryGetValue(name, out var param))
            throw new KeyNotFoundException($"在目前標定資料庫中找不到參數：{name}");
        return param;
    }
}
