using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Plant;

/// <summary>
/// 排氣傳輸延遲 (tlrs) 與二元前氧感測器 (usvkl_w) 物理模型。
/// 延遲公式依 HB-NE-186：tlrs = TKRFLR + 120/n + (KTZLR * KLKTZLR) / (rl * n)
/// </summary>
public sealed class ExhaustO2SensorModel
{
    private const int BufferSize = 2048; // 支援最長 2.048 秒 (1ms 步長)
    private readonly double[] _lambdaBuffer = new double[BufferSize];
    private int _writeIndex;
    private double _filteredLambda = 1.0;

    /// <summary>氧感測器陶瓷體一階響應時間常數 [s]</summary>
    public double SensorTimeConstantSec { get; set; } = 0.035;

    public void Reset(double initialLambda = 1.0)
    {
        Array.Fill(_lambdaBuffer, initialLambda);
        _writeIndex = 0;
        _filteredLambda = initialLambda;
    }

    public (double DelayedLambda, double SensorVoltageV, double DelaySec) Step(
        double rawEngineLambda,
        double rpm,
        double loadRlPct,
        CalibrationData cal,
        double dtSec)
    {
        // 寫入當前氣缸排出的原始 Lambda
        _lambdaBuffer[_writeIndex] = rawEngineLambda;

        // 依 HB-NE-186 計算總傳輸延遲 tlrs
        double tkrflr = cal.TKRFLR.ScalarValue;
        if (tkrflr <= 0.001) tkrflr = 0.05;

        double ktzlr = 4500.0;
        if (cal.Document.Parameters.TryGetValue("KTZLR", out var ktzlrParam) && ktzlrParam.ScalarValue > 0)
            ktzlr = ktzlrParam.ScalarValue;

        double safeRpm = Math.Max(rpm, 500.0);
        double safeRl = Math.Max(loadRlPct, 10.0);

        double cycleDelay = 120.0 / safeRpm;
        double gasFlowDelay = ktzlr / (safeRl * safeRpm);
        double totalDelaySec = Math.Clamp(tkrflr + cycleDelay + gasFlowDelay, 0.04, 1.5);

        // 自環形緩衝區取出延遲後的 Lambda
        int delaySteps = Math.Clamp((int)Math.Round(totalDelaySec / dtSec), 1, BufferSize - 1);
        int readIndex = (_writeIndex - delaySteps + BufferSize) % BufferSize;
        double delayedLambda = _lambdaBuffer[readIndex];

        _writeIndex = (_writeIndex + 1) % BufferSize;

        // 感測器一階慣性濾波
        double alpha = dtSec / (SensorTimeConstantSec + dtSec);
        _filteredLambda += alpha * (delayedLambda - _filteredLambda);

        // 二元窄域氧感測器電壓曲線 (Rich < 1.0 -> ~0.82V, Lean > 1.0 -> ~0.12V, 切換點 0.45V)
        double voltage = ComputeNarrowbandVoltage(_filteredLambda);

        return (_filteredLambda, voltage, totalDelaySec);
    }

    private static double ComputeNarrowbandVoltage(double lambda)
    {
        // 使用陡峭 tanh 模擬氧化鋯能斯特 (Nernst) 階躍特性
        const double vLean = 0.12;
        const double vRich = 0.82;
        const double steepness = 90.0;

        double x = (1.0 - lambda) * steepness;
        double sigmoid = 0.5 * (Math.Tanh(x) + 1.0);
        return vLean + (vRich - vLean) * sigmoid;
    }
}
