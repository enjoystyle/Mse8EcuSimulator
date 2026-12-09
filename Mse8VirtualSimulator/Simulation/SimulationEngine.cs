using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Simulation.Ecu;
using Mse8EcuSimulator.Simulation.Plant;

namespace Mse8EcuSimulator.Simulation;

public sealed class SimulationEngine : IDisposable
{
    private const double PlantDtSec = 0.001; // 1 ms
    private const int EcuDivider = 10;       // 10 ms ECU 週期
    private const int SnapshotDivider = 40;  // 25 Hz UI 推播

    private readonly object _syncLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _stepCounter;

    public CalibrationData Calibration { get; }
    public EcuState State { get; } = new();
    public SimulationBypassConfig Bypass { get; } = new();

    public StepperActuatorModel StepperModel { get; } = new();
    public ExhaustO2SensorModel O2SensorModel { get; } = new();
    public EnginePlantModel PlantModel { get; } = new();

    public StateMachineModule StateMachine { get; } = new();
    public AirChargeModule AirCharge { get; } = new();
    public TorqueIdleModule TorqueIdle { get; } = new();
    public IgnitionModule Ignition { get; } = new();
    public FuelLambdaModule FuelLambda { get; } = new();

    public bool IsRunning => _loopTask is { IsCompleted: false };
    public double TimeScale { get; set; } = 1.0;

    public event Action<SimulationSnapshot>? SnapshotUpdated;
    public event Action<EcuState>? StateSampled;

    public SimulationEngine(CalibrationData calibration)
    {
        Calibration = calibration ?? throw new ArgumentNullException(nameof(calibration));
        Reset();
    }

    /// <summary>重置為熱車 90°C 穩定怠速狀態。</summary>
    public void Reset()
    {
        lock (_syncLock)
        {
            _stepCounter = 0;
            State.SimTimeSeconds = 0.0;
            State.EngDa_tEng = 90.0;
            State.EngDa_tStrt = 90.0;
            State.wdkba_w = 0.0;
            State.ExternalLoadTorquePct = 0.0;
            State.CvtRatio = PlantModel.CvtLowRatio;
            State.VehV_v = 0.0;
            State.B_kuppl = true;
            State.StarterActive = false;

            double initTargetRpm = Calibration.NLL_Tmot.Lookup1D(State.EngDa_tEng);
            State.nmot_w = initTargetRpm;
            State.nsol_stat_w = initTargetRpm;
            State.nsol_dyn_w = initTargetRpm;
            State.anzesw_w = 1500;
            State.iwmatm_w = 100.0;
            State.taikrm = 420.0;

            State.osllst_w = 28.0;
            State.fr_w = 1.0;
            State.frp = 0.0;
            State.fri = 0.0;
            State.B_st = false;
            State.B_stend = true;
            State.B_ll = true;
            State.B_vl = false;
            State.B_sa = false;
            State.B_atmtpa = true;
            State.B_hsve = true;
            State.b_lr = true;
            State.PlantWallFilmEquivPct = 22.0;
            State.dzw_kr = 0.0;
            State.dzw_iat = 0.0;
            State.rkukg_w = 0.0;

            StepperModel.Reset(State.osllst_w);
            O2SensorModel.Reset(1.0);
            PlantModel.Reset(initTargetRpm, 22.0);
            StateMachine.Reset();
            TorqueIdle.Reset(State.osllst_w);
            Ignition.Reset();
            FuelLambda.Reset(22.0);
        }

        SnapshotUpdated?.Invoke(GetSnapshot());
    }

    /// <summary>執行 20°C 冷車發動：轉速從 0 rpm 開始，啟動馬達帶動曲軸、啟用冷啟動/暖車加濃與過露點延遲。</summary>
    public void TriggerColdStart(double startTempC = 20.0)
    {
        lock (_syncLock)
        {
            _stepCounter = 0;
            State.SimTimeSeconds = 0.0;
            State.EngDa_tEng = startTempC;
            State.EngDa_tStrt = startTempC;
            State.wdkba_w = 0.0;
            State.ExternalLoadTorquePct = 0.0;
            State.CvtRatio = PlantModel.CvtLowRatio;
            State.VehV_v = 0.0;
            State.B_kuppl = true;

            State.nmot_w = 0.0;
            State.StarterActive = true;
            State.anzesw_w = 0;
            State.iwmatm_w = 0.0;
            State.taikrm = startTempC;

            double coldTargetRpm = Calibration.NLL_Tmot.Lookup1D(startTempC);
            State.nsol_stat_w = coldTargetRpm;
            State.nsol_dyn_w = coldTargetRpm + 350.0;
            State.osllst_w = 50.0;

            State.B_st = true;
            State.B_stend = false;
            State.B_ll = true;
            State.B_vl = false;
            State.B_sa = false;
            State.B_atmtpa = false; // 冷車尚未過露點，前氧維持 Open-Loop
            State.B_hsve = false;
            State.b_lr = false;
            State.fr_w = 1.0;
            State.frp = 0.0;
            State.fri = 0.0;
            State.PlantWallFilmEquivPct = 22.0;
            State.dzw_kr = 0.0;
            State.dzw_iat = 0.0;
            State.rkukg_w = 0.0;

            StepperModel.Reset(50.0);
            O2SensorModel.Reset(1.0);
            PlantModel.Reset(0.0, 85.0);
            StateMachine.Reset();
            TorqueIdle.Reset(50.0);
            Ignition.Reset();
            FuelLambda.Reset(22.0);
        }

        SnapshotUpdated?.Invoke(GetSnapshot());
    }

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoop(token), token);
    }

    public void Stop()
    {
        if (_cts == null) return;
        _cts.Cancel();
        try { _loopTask?.Wait(500); } catch { }
        _cts.Dispose();
        _cts = null;
    }

    public void StepOnce10Ms()
    {
        lock (_syncLock)
        {
            for (int i = 0; i < EcuDivider; i++)
                StepInternal1Ms();
        }
        SnapshotUpdated?.Invoke(GetSnapshot());
    }

    public void SetThrottlePct(double throttlePct)
    {
        lock (_syncLock)
        {
            State.wdkba_w = Math.Clamp(throttlePct, 0.0, 100.0);
            State.uwdk_w = Calibration.UWDKUAMN.ScalarValue + (State.wdkba_w / 100.0) * 3.3;
        }
    }

    public void SetExternalLoadTorquePct(double loadPct)
    {
        lock (_syncLock) { State.ExternalLoadTorquePct = Math.Clamp(loadPct, 0.0, 40.0); }
    }

    public void SetEngineTempC(double tempC)
    {
        lock (_syncLock) { State.EngDa_tEng = Math.Clamp(tempC, -20.0, 130.0); }
    }

    public void SetAtvGearRange(AtvGearRange gear)
    {
        lock (_syncLock) { State.GearRange = gear; }
    }

    public void SetCvtParameters(double clutchEngageRpm, double wotShiftRpm)
    {
        lock (_syncLock)
        {
            PlantModel.ClutchEngageRpm = Math.Clamp(clutchEngageRpm, 1800.0, 5000.0);
            PlantModel.ClutchFullLockRpm = PlantModel.ClutchEngageRpm + 1000.0;
            PlantModel.CvtWotShiftRpm = Math.Clamp(wotShiftRpm, 4500.0, 9500.0);
            PlantModel.CvtBaseShiftRpm = Math.Max(PlantModel.ClutchFullLockRpm + 400.0, PlantModel.CvtWotShiftRpm - 1600.0);
        }
    }

    public void SetThermalTimeScale(double scale)
    {
        lock (_syncLock) { PlantModel.ThermalTimeScale = Math.Clamp(scale, 1.0, 60.0); }
    }

    public void SetIntakeAirTempC(double iatC)
    {
        lock (_syncLock) { State.tans = Math.Clamp(iatC, -10.0, 90.0); }
    }

    public void InjectKnockBurst(double durationSec = 0.45)
    {
        lock (_syncLock) { Ignition.TriggerKnockEvent(durationSec); }
    }

    public SimulationSnapshot GetSnapshot()
    {
        lock (_syncLock) { return SimulationSnapshot.FromState(State); }
    }

    private void RunLoop(CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        double accumulatorSec = 0.0;
        double lastElapsed = 0.0;

        while (!token.IsCancellationRequested)
        {
            double now = sw.Elapsed.TotalSeconds;
            double realDt = Math.Min(0.1, now - lastElapsed);
            lastElapsed = now;

            accumulatorSec += realDt * Math.Clamp(TimeScale, 0.1, 10.0);
            SimulationSnapshot? pendingSnapshot = null;
            EcuState? pendingState = null;

            lock (_syncLock)
            {
                while (accumulatorSec >= PlantDtSec)
                {
                    StepInternal1Ms();
                    accumulatorSec -= PlantDtSec;

                    if (_stepCounter % SnapshotDivider == 0)
                    {
                        pendingSnapshot = SimulationSnapshot.FromState(State);
                        pendingState = State.Clone();
                    }
                }
            }

            if (pendingState != null)
                StateSampled?.Invoke(pendingState);

            if (pendingSnapshot.HasValue)
                SnapshotUpdated?.Invoke(pendingSnapshot.Value);

            Thread.Sleep(5);
        }
    }

    private void StepInternal1Ms()
    {
        _stepCounter++;
        State.SimTimeSeconds += PlantDtSec;

        StepperModel.Step(State.osllst_w, Calibration, PlantDtSec);
        PlantModel.Step(State, Calibration, StepperModel, O2SensorModel, PlantDtSec);

        if (_stepCounter % EcuDivider == 0)
        {
            const double ecuDt = PlantDtSec * EcuDivider;
            StateMachine.Update(State, Calibration, Bypass, ecuDt);
            AirCharge.Update(State, Calibration, ecuDt);
            TorqueIdle.Update(State, Calibration, Bypass, ecuDt);
            Ignition.Update(State, Calibration, Bypass, ecuDt);
            FuelLambda.Update(State, Calibration, Bypass, ecuDt);
        }
    }

    public void Dispose() => Stop();
}
