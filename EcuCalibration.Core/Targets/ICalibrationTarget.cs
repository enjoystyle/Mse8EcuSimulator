using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Targets;

public enum IncaRecordFormat
{
    MDF3_DAT, // *.dat
    MDF4_MF4  // *.mf4
}

public sealed record DiscoveredMeasureInfo(string Name, string DeviceName, string Unit);

public readonly record struct CalibrationLimitsInfo(
    double HardMin,
    double HardMax,
    double WeakMin,
    double WeakMax,
    double MinIncrement);

/// <summary>
/// 供共用核心 (如 MapAutoCalibrator) 透過介面觸發 INCA 硬體 Recorder 錄製與匯出，
/// 避免 EcuCalibration.Core 直接相依具體 IncaComTarget 類別。
/// </summary>
public interface IIncaRecorderTarget : ICalibrationTarget
{
    bool StartIncaRecorder();
    bool StopAndSaveIncaRecorder(string folderPath, string baseFileName, IncaRecordFormat format, out string savedPath);
}

/// <summary>
/// 統一標定參數讀寫介面。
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
