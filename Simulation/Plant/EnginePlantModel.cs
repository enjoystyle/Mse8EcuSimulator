using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Plant;

public sealed class EnginePlantModel
{
    public double DisplacementCc { get; set; } = 150.0;
    public double CrankInertiaKgM2 { get; set; } = 0.0085;
    public double ReferenceTorqueNm { get; set; } = 16.0;
    public double ManifoldTimeConstantSec { get; set; } = 0.065;
    public double PlantFuelBiasFactor { get; set; } = 1.0;
    public double ThermalTimeScale { get; set; } = 15.0;
    public double ThermostatTempC { get; set; } = 85.0;

    // --- CVT 傳動參數 (可依 125/150cc 或 575cc 雙缸大羊專案調整) ---
    public double ClutchEngageRpm { get; set; } = 2800.0;     // 離心離合器開始接合轉速 [rpm]
    public double ClutchFullLockRpm { get; set; } = 3800.0;   // 離心離合器完全鎖定轉速 [rpm]
    public double CvtLowRatio { get; set; } = 2.60;           // 普利盤最重低速減速比
    public double CvtHighRatio { get; set; } = 0.82;          // 普利盤最輕超比減速比
    public double CvtBaseShiftRpm { get; set; } = 5600.0;     // 輕油門普利盤開始變速轉速 [rpm]
    public double CvtWotShiftRpm { get; set; } = 7200.0;      // 全油門普利盤變速高原轉速 [rpm]
    public double VehicleInertiaFactor { get; set; } = 7.5;   // 整車與騎士等效轉動慣量倍數
    public double LowGearSubRatio { get; set; } = 1.85;       // L 檔相對於 H 檔的減速放大倍率
    public double ReverseGearSubRatio { get; set; } = 1.65;   // R 檔相對於 H 檔的減速放大倍率

    private double _actualLoadRlPct = 22.0;
    private double _angularVelocityRadS;
    private double _crankAngleAccumDeg;
    private double _currentCvtRatio = 2.60;

    public void Reset(double initialRpm, double initialLoadPct)
    {
        _angularVelocityRadS = initialRpm * (2.0 * Math.PI / 60.0);
        _actualLoadRlPct = initialLoadPct;
        _crankAngleAccumDeg = 0.0;
        _currentCvtRatio = CvtLowRatio;
    }

    public void Step(
        EcuState state,
        CalibrationData cal,
        StepperActuatorModel stepper,
        ExhaustO2SensorModel o2Sensor,
        double dtSec)
    {
        double rpm = Math.Max(0.0, _angularVelocityRadS * (60.0 / (2.0 * Math.PI)));

        // 0. 曲軸轉角與噴油計數
        if (rpm > 30.0 && !state.B_sa)
        {
            _crankAngleAccumDeg += (rpm / 60.0) * 360.0 * dtSec;
            if (_crankAngleAccumDeg >= 720.0)
            {
                int cycles = (int)(_crankAngleAccumDeg / 720.0);
                _crankAngleAccumDeg -= cycles * 720.0;
                state.anzesw_w += cycles;
            }
        }

        // 1. 進氣質量流
        double rpmForAir = Math.Max(250.0, rpm);
        double airThrottle = cal.KFMSWDKQ.Lookup2D(state.wdkba_w, rpmForAir);
        double airIsc = rpmForAir < 800.0
            ? cal.KFMSOLLS.Lookup2D(stepper.ActualDutyPct, 800.0) * (rpmForAir / 800.0)
            : cal.KFMSOLLS.Lookup2D(stepper.ActualDutyPct, rpmForAir);
        double baseIdleScrewAir = 0.85 * Math.Sqrt(rpmForAir / 1700.0);
        double totalAirMassKgH = rpm < 20.0 ? 0.0 : Math.Max(0.25, airThrottle + airIsc + baseIdleScrewAir);

        // 2. 進氣歧管充氣延遲 -> 實際相對負荷 rl
        double dispM3 = DisplacementCc * 1e-6;
        double maxAirKgH = 30.0 * rpmForAir * dispM3 * 1.204;
        double targetLoadPct = rpm < 20.0
            ? 85.0
            : Math.Clamp((totalAirMassKgH / Math.Max(0.1, maxAirKgH)) * 100.0, 5.0, 115.0);

        double alphaManifold = dtSec / (ManifoldTimeConstantSec + dtSec);
        _actualLoadRlPct += alphaManifold * (targetLoadPct - _actualLoadRlPct);

        double manifoldPressureHpa = Math.Clamp(1013.25 * (_actualLoadRlPct / 100.0) * 1.15, 180.0, 1020.0);
        state.psxzs_w = manifoldPressureHpa;
        state.psrgwind_w = manifoldPressureHpa;
        state.udss_w = 0.4 + (manifoldPressureHpa / 1013.25) * 3.8;
        state.stpstepi_w = stepper.ActualSteps;

        // 3. X-Tau 進氣歧管壁面油膜動態與燃燒空燃比 Lambda
        double krkte = Math.Max(0.001, cal.KRKTE.ScalarValue);
        double coldWallMultiplier = Math.Clamp(1.0 + (75.0 - state.EngDa_tEng) * 0.014, 1.0, 2.2);
        double targetWallFilmEquivPct = cal.WFRL.Lookup1D(_actualLoadRlPct) * 0.35 * coldWallMultiplier;

        double tauWallSec = Math.Clamp(0.22 + (75.0 - state.EngDa_tEng) * 0.004, 0.18, 0.55);
        double dWallFilmDtPctPerSec = (targetWallFilmEquivPct - state.PlantWallFilmEquivPct) / tauWallSec;
        state.PlantWallFilmEquivPct = Math.Max(0.0, state.PlantWallFilmEquivPct + dWallFilmDtPctPerSec * dtSec);

        double cycleDurationSec = 120.0 / Math.Max(300.0, rpm);
        double wallFilmNetAdsorbedPct = dWallFilmDtPctPerSec * cycleDurationSec;

        double injectedFuelEquivRl = Math.Max(0.0, state.tieff_w / krkte);
        double coldEvapEff = Math.Clamp(0.75 + (state.EngDa_tEng - 20.0) * (0.25 / 55.0), 0.72, 1.0);
        double filmBuildRatio = Math.Clamp(state.anzesw_w / 180.0, 0.0, 1.0);
        double coldStartFilmEff = 1.0 - (1.0 - coldEvapEff) * 1.45 * (1.0 - filmBuildRatio);

        double cylinderCombustedFuelRl = Math.Max(0.05,
            (injectedFuelEquivRl - wallFilmNetAdsorbedPct) * coldEvapEff * coldStartFilmEff);

        double stoichFuelRl = _actualLoadRlPct * PlantFuelBiasFactor;
        double rawLambda = (state.B_sa || state.tieff_w <= 0.05 || rpm < 80.0)
            ? 2.20
            : Math.Clamp(stoichFuelRl / cylinderCombustedFuelRl, 0.65, 2.20);

        var (delayedLambda, o2Voltage, delaySec) = o2Sensor.Step(rawLambda, Math.Max(400.0, rpm), _actualLoadRlPct, cal, dtSec);
        state.lambda_ist = delayedLambda;
        state.usvkl_w = state.B_hsve ? o2Voltage : 0.45;
        state.tlrs = delaySec;

        // 4. 引擎指示扭力
        double miOptPct = Math.Max(0.0, _actualLoadRlPct * 0.78 - 2.5);
        double lambdaEff = ComputeLambdaEfficiency(rawLambda);
        double etaSpark = Math.Clamp(state.etazwist, 0.05, 1.0);
        bool canCombust = rpm >= 150.0 && !state.B_sa && state.tieff_w > 0.1;
        double miActualPct = canCombust ? miOptPct * etaSpark * lambdaEff : 0.0;

        state.miopt_w = miOptPct;
        state.miist_w = miActualPct;

        // 5. 摩擦損失
        double coldFrictionAddPct = Math.Max(0.0, (75.0 - state.EngDa_tEng) * 0.07);
        double dragTorquePct = rpm < 10.0 ? 0.0 : cal.KFMDS.Lookup2D(Math.Max(800.0, rpm), manifoldPressureHpa) + coldFrictionAddPct;

        // 6. 啟動馬達扭力
        double starterTorquePct = 0.0;
        if (state.StarterActive)
        {
            if (rpm >= 700.0)
                state.StarterActive = false;
            else
                starterTorquePct = Math.Clamp((380.0 - rpm) * 0.08 + 14.0, 0.0, 28.0);
        }

        // 7. ATV / UTV 傳動系統：前置 CVT (離心離合器 + 普利盤) ＋ 後置副變速箱 (H / L / N / R)
        state.B_neutgear = state.GearRange == AtvGearRange.Neutral;
        state.B_revgear = state.GearRange == AtvGearRange.Reverse;

        double subGearRatio = state.GearRange switch
        {
            AtvGearRange.Neutral => 0.0,
            AtvGearRange.High => 1.0,
            AtvGearRange.Low => LowGearSubRatio,
            AtvGearRange.Reverse => ReverseGearSubRatio,
            _ => 1.0
        };
        state.SubGearMultiplier = subGearRatio;

        // 離心離合器接合度 (僅取決於引擎轉速，即使在 N 檔離合器仍會甩開，只是副變速箱未入檔)
        double engagement = Math.Clamp((rpm - ClutchEngageRpm) / Math.Max(100.0, ClutchFullLockRpm - ClutchEngageRpm), 0.0, 1.0);
        state.B_kuppl = state.B_neutgear || engagement < 0.15;

        // 普利盤無段變速比計算 (2.60 -> 0.82)
        double targetShiftRpm = CvtBaseShiftRpm + (state.wdkba_w / 100.0) * (CvtWotShiftRpm - CvtBaseShiftRpm);
        double shiftProgress = Math.Clamp((rpm - targetShiftRpm) / 1400.0, 0.0, 1.0);
        double desiredRatio = CvtLowRatio - shiftProgress * (CvtLowRatio - CvtHighRatio);

        _currentCvtRatio += (dtSec / (0.25 + dtSec)) * (desiredRatio - _currentCvtRatio);
        state.CvtRatio = _currentCvtRatio;

        double roadLoadPct = 0.0;
        double effectiveInertiaFactor = 1.0;

        if (!state.B_neutgear && engagement > 0.01)
        {
            // 總減速比 = CVT 變速比 * 副變速箱倍率 (L 檔總齒比更大，相同轉速下輪速較低、輪端扭力放大)
            double totalRatio = _currentCvtRatio * subGearRatio;
            double speedPer1000Rpm = 14.6 / totalRatio;
            double absSpeedKmh = (rpm / 1000.0) * speedPer1000Rpm * engagement;
            state.VehV_v = state.B_revgear ? -absSpeedKmh : absSpeedKmh;

            // 輪端行駛阻力 (滾動阻力 + 空氣阻力 v^2)，除以 subGearRatio 折算回曲軸負荷
            // L 檔因齒比放大 1.85 倍，折算回曲軸的負載扭力明顯較輕，爬坡/起步不易拉低轉速
            double wheelResistance = 2.5 + 0.05 * absSpeedKmh + 0.006 * absSpeedKmh * absSpeedKmh;
            double ratioTorqueScale = (CvtLowRatio / totalRatio) * 0.45;
            roadLoadPct = wheelResistance * ratioTorqueScale * engagement;

            // 等效慣量 (L 檔總減速比大，曲軸感受到的車重慣量比 H 檔小，起步拉轉更輕快)
            double ratioInertiaScale = CvtLowRatio / totalRatio;
            effectiveInertiaFactor = 1.0 + engagement * (VehicleInertiaFactor - 1.0) * Math.Sqrt(ratioInertiaScale);
        }
        else
        {
            state.VehV_v = 0.0;
            // N 檔空轉或離合器尚未咬合：僅有普利盤空轉與風扇阻尼
            roadLoadPct = Math.Max(0.0, (rpm - 2200.0) * 0.0025);
        }
        state.RoadLoadTorquePct = roadLoadPct;

        // 8. 淨扭力與曲軸角加速度積分
        double netTorquePct = miActualPct + starterTorquePct - dragTorquePct - roadLoadPct - state.ExternalLoadTorquePct;
        double netTorqueNm = (netTorquePct / 100.0) * ReferenceTorqueNm;
        double effectiveInertia = CrankInertiaKgM2 * effectiveInertiaFactor;

        double angularAccel = netTorqueNm / effectiveInertia;
        _angularVelocityRadS = Math.Max(0.0, _angularVelocityRadS + angularAccel * dtSec);
        state.nmot_w = _angularVelocityRadS * (60.0 / (2.0 * Math.PI));

        // 9. 水溫與排氣熱量積分
        if (canCombust)
        {
            double thermalDt = dtSec * Math.Clamp(ThermalTimeScale, 1.0, 60.0);
            double heatInputCPerSec = 0.04 + 0.000045 * rpm * (_actualLoadRlPct / 25.0);
            double coolingCoeff = state.EngDa_tEng >= ThermostatTempC ? 0.08 : 0.0022;
            double heatLossCPerSec = coolingCoeff * (state.EngDa_tEng - state.tans);

            state.EngDa_tEng = Math.Clamp(state.EngDa_tEng + (heatInputCPerSec - heatLossCPerSec) * thermalDt, state.tans, 115.0);
            state.iwmatm_w += (0.35 + (rpm / 1700.0) * (_actualLoadRlPct / 22.0) * 0.8) * thermalDt;
            double targetExhTemp = 260.0 + (_actualLoadRlPct * 3.8) + (rpm * 0.025);
            state.taikrm += (thermalDt / (18.0 + thermalDt)) * (targetExhTemp - state.taikrm);
        }
    }

    private static double ComputeLambdaEfficiency(double lambda)
    {
        if (lambda <= 0.55 || lambda >= 1.55) return 0.25;
        double diff = lambda - 0.92;
        return Math.Clamp(1.0 - 1.35 * diff * diff, 0.45, 1.0);
    }
}
