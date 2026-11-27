using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Targets;

/// <summary>
/// 統一標定參數讀寫介面。
/// 前期由 SimulatorTarget 讀寫記憶體，後期可實作 IncaComTarget 透過 ETAS INCA 7.2.4 COM-API 無痛切換。
/// </summary>
public interface ICalibrationTarget
{
    string TargetName { get; }
    bool IsConnected { get; }

    event EventHandler<string>? ParameterChanged;

    double ReadScalar(string name);
    void WriteScalar(string name, double value);

    double[] ReadCurve1D(string name);
    void WriteCurve1D(string name, double[] values);

    double[,] ReadMap2D(string name);
    void WriteMap2D(string name, double[,] values);

    /// <summary>
    /// 直接寫入 2D Map 單一儲存格 (供 UI 表格微調使用)
    /// </summary>
    void WriteMap2DCell(string name, int yIndex, int xIndex, double value);

    CalibrationParameter? GetParameterMetadata(string name);

    void ExportDcm(string filePath);
}
