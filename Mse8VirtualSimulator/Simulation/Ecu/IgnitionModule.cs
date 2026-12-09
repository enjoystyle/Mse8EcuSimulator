using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Ecu;

/// <summary>
/// 點火控制模組 (MDBAS / MDZW / IGC2W)。
/// 依目標指示扭力 misol_w 計算所需點火效率，反查 DZWETA 得到退角量，並受限於 KFZWMN 燃燒極限。
/// </summary>
public sealed class IgnitionModule
{
    private double _knockRetardDeg;
    private double _knockHoldTimerSec;

    public void Reset()
    {
        _knockRetardDeg = 0.0;
        _knockHoldTimerSec = 0.0;
    }

    /// <summary>注入一次爆震事件 (模擬高負荷爆震感測器檢出爆震脈衝)。</summary>
    public void TriggerKnockEvent(double durationSec = 0.45)
    {
        _knockHoldTimerSec = Math.Max(_knockHoldTimerSec, durationSec);
    }

    public void Update(EcuState state, CalibrationData cal, SimulationBypassConfig bypass, double dtSec)
    {
        double rpm = state.nmot_w;
        double rl = state.rl_w;

        // 1. 查表取得最佳點火角 (KFZWOP)、基準點火角 (KFZW) 與最晚燃燒極限 (KFZWMN)
        state.zwopt = cal.KFZWOP.Lookup2D(rpm, rl);
        state.zwbas = cal.KFZW.Lookup2D(rpm, rl) + cal.DZWAPP.ScalarValue;
        state.zwmn = cal.KFZWMN.Lookup2D(rpm, rl);

        // 確保 MBT 不低於基準點火角
        if (state.zwopt < state.zwbas)
            state.zwopt = state.zwbas;

        // 2. 起動作動階段 (Cranking, !B_stend)：直接使用起動作動點火角 KFZWSTTM，不進入怠速扭力退角
        if (!state.B_stend)
        {
            double crankZw = 10.0;
            if (cal.Document.Parameters.TryGetValue("KFZWSTTM", out var kfzwsttm))
            {
                crankZw = kfzwsttm.Values2D.Length > 0
                    ? kfzwsttm.Lookup2D(state.nmot_w, state.EngDa_tEng)
                    : (kfzwsttm.Values1D.Length > 0 ? kfzwsttm.Lookup1D(state.EngDa_tEng) : 10.0);
            }
            state.zwout = Math.Clamp(crankZw, state.zwmn, state.zwopt);
            state.etazwsol = 1.0;
            double crankRetard = Math.Max(0.0, state.zwopt - state.zwout);
            state.etazwist = LookupEfficiencyFromDeltaZw(cal, crankRetard) / 100.0;
            return;
        }

        // 3. MDZW：正常運轉階段計算目標點火效率 etazwsol = misol_w / miopt_w
        double zwsol;
        if (state.B_ll && bypass.EnableIdleIgnitionClosedLoop && state.miopt_w > 0.5)
        {
            double etaRatio = Math.Clamp(state.misol_w / state.miopt_w, 0.25, 1.0);
            state.etazwsol = etaRatio;

            double deltaZw = LookupDeltaZwFromEfficiency(cal, etaRatio * 100.0);
            zwsol = state.zwopt - deltaZw;
        }
        else
        {
            state.etazwsol = 1.0;
            zwsol = state.zwbas;
        }

        // 4. 爆震退角 (Knock Retard) 與 高進氣溫熱保護 (IAT Trim)
        if (bypass.BypassKnockRetard || !state.B_stend)
        {
            _knockRetardDeg = 0.0;
            _knockHoldTimerSec = 0.0;
            state.dzw_kr = 0.0;
            state.dzw_iat = 0.0;
            state.B_kr = false;
            state.KnockSensorEvent = false;
        }
        else
        {
            // (a) 爆震快退角 (每 10ms 退 0.65°，最高退 15°) 與 慢恢復 (每秒回升 2.5°)
            if (_knockHoldTimerSec > 0.0)
            {
                _knockHoldTimerSec = Math.Max(0.0, _knockHoldTimerSec - dtSec);
                state.KnockSensorEvent = true;
                _knockRetardDeg = Math.Min(15.0, _knockRetardDeg + 65.0 * dtSec);
            }
            else
            {
                state.KnockSensorEvent = false;
                _knockRetardDeg = Math.Max(0.0, _knockRetardDeg - 2.5 * dtSec);
            }
            state.dzw_kr = _knockRetardDeg;
            state.B_kr = state.dzw_kr > 0.05;

            // (b) 高進氣溫 (IAT > 40°C) 保護退角：每超過 1°C 退 0.25° (例如 65°C 時退 6.25°)
            state.dzw_iat = state.tans > 40.0
                ? Math.Clamp((state.tans - 40.0) * 0.25, 0.0, 12.0)
                : 0.0;
        }

        // 5. IGC2W：套用保護退角並受限於最晚燃燒極限 KFZWMN
        double upperLimit = (state.B_ll && bypass.EnableIdleIgnitionClosedLoop) ? state.zwopt : state.zwbas;
        double protectedZw = zwsol - state.dzw_kr - state.dzw_iat;
        state.zwout = Math.Clamp(protectedZw, state.zwmn, upperLimit);

        // 6. MDIST：計算實際點火角效率 etazwist = ETADZW(zwopt - zwout)
        double actualRetardDeg = Math.Max(0.0, state.zwopt - state.zwout);
        state.etazwist = LookupEfficiencyFromDeltaZw(cal, actualRetardDeg) / 100.0;
    }

    private static double LookupDeltaZwFromEfficiency(CalibrationData cal, double efficiencyPct)
    {
        if (cal.Document.Parameters.TryGetValue("DZWETA", out var dzweta) && dzweta.AxisX.Length > 1)
            return dzweta.Lookup1D(efficiencyPct);

        // 無 DCM 時的物理近似：每退 1 度約損失 1.8%~2.2% 效率
        double lossPct = Math.Clamp(100.0 - efficiencyPct, 0.0, 75.0);
        return lossPct * 0.55;
    }

    private static double LookupEfficiencyFromDeltaZw(CalibrationData cal, double deltaZwDeg)
    {
        if (cal.Document.Parameters.TryGetValue("ETADZW", out var etadzw) && etadzw.AxisX.Length > 1)
            return Math.Clamp(etadzw.Lookup1D(deltaZwDeg), 1.0, 100.0);

        // 對照 BOSCH.DCM.txt ETADZW 曲線斜率近似
        return Math.Clamp(100.0 - deltaZwDeg * 1.85, 5.0, 100.0);
    }
}
