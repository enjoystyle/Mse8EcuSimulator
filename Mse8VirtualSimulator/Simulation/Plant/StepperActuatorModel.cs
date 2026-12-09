using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Plant;

/// <summary>
/// 怠速步進馬達 (ISC) 實體致動器動態模型。
/// 將 ECU 目標占空比 (osllst_w) 轉換為具速率限制的實際開度與步數 (stpstepi_w)。
/// </summary>
public sealed class StepperActuatorModel
{
    public int MaxSteps { get; set; } = 160;
    public double MaxStepsPerSecond { get; set; } = 180.0; // 典型步進馬達驅動速率

    public double ActualDutyPct { get; private set; } = 25.0;
    public double ActualSteps => ActualDutyPct / 100.0 * MaxSteps;

    public void Reset(double initialDutyPct)
    {
        ActualDutyPct = Math.Clamp(initialDutyPct, 0.0, 100.0);
    }

    public void Step(double targetDutyPct, CalibrationData cal, double dtSec)
    {
        double minDuty = cal.OLLSSMN.ScalarValue;
        double maxDuty = cal.OLLSSMX.ScalarValue;
        double clampedTarget = Math.Clamp(targetDutyPct, minDuty, maxDuty);

        double maxDutyDelta = (MaxStepsPerSecond / MaxSteps) * 100.0 * dtSec;
        double error = clampedTarget - ActualDutyPct;

        if (Math.Abs(error) <= maxDutyDelta)
            ActualDutyPct = clampedTarget;
        else
            ActualDutyPct += Math.Sign(error) * maxDutyDelta;
    }
}
