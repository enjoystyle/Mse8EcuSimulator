using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Ecu;

public sealed class TorqueIdleModule
{
    private double _integratorTorquePct;
    private double _iscDutyCmd = 25.0;

    public double IntegralGainFactor { get; set; } = 0.0025;

    public void Reset(double initialIscDutyPct = 25.0)
    {
        _integratorTorquePct = 0.0;
        _iscDutyCmd = initialIscDutyPct;
    }

    public void Update(EcuState state, CalibrationData cal, SimulationBypassConfig bypass, double dtSec)
    {
        double rpm = state.nmot_w;

        // 1. LLRNS：靜態目標怠速 (冷車較高，隨水溫升高降至熱車怠速)
        state.nsol_stat_w = cal.NLL_Tmot.Lookup1D(state.EngDa_tEng);

        // 起動作動階段 (Cranking)：給定冷車預控步進馬達開度
        if (!state.B_stend)
        {
            double coldPreControlDuty = Math.Clamp(30.0 + (80.0 - state.EngDa_tEng) * 0.40, 28.0, 60.0);
            _iscDutyCmd = coldPreControlDuty;
            state.osllst_w = _iscDutyCmd;
            state.nsol_dyn_w = state.nsol_stat_w + 350.0; // 起動作動上沖緩衝目標
            state.mdver_w = cal.KFMDS.Lookup2D(Math.Max(800.0, rpm), state.psxzs_w);
            state.mres_w = 0.0;
            state.mibas_w = state.mdver_w + 5.0;
            state.misol_w = state.mibas_w;
            _integratorTorquePct = 0.0;
            return;
        }

        // 動態目標怠速濾波 (KFTFNSOL)：踩油門時先拉高追蹤，收油後依 KFTFNSOL 緩降接住轉速
        if (!state.B_ll || state.B_sa)
        {
            state.nsol_dyn_w = Math.Clamp(rpm, state.nsol_stat_w, state.nsol_stat_w + 1000.0);
        }
        else
        {
            double dnFilterInput = Math.Min(0.0, state.nsol_stat_w - state.nsol_dyn_w);
            double tauNsol = Math.Max(0.05, cal.KFTFNSOL.Lookup2D(dnFilterInput, state.EngDa_tEng));
            double alphaNsol = dtSec / (tauNsol + dtSec);
            state.nsol_dyn_w += alphaNsol * (state.nsol_stat_w - state.nsol_dyn_w);
        }

        // 2. MDVER & LLRMR：摩擦損失與 CVT 扭力儲備 (依車速門檻 VANF=5 km/h 與離合器狀態 B_kuppl 切換)
        state.mdver_w = cal.KFMDS.Lookup2D(Math.Max(800.0, rpm), state.psxzs_w);
        double vanf = 5.0; // 退出預留扭力車速門檻 5 km/h
        if (state.VehV_v >= vanf && !state.B_kuppl)
        {
            // 正常行車且離合器已接合：退出預留扭力控制
            state.mres_w = 0.0;
        }
        else if (state.B_ll)
        {
            // 低車速怠速：離合器分離用 KFMRESK，接合用 KFMRES
            state.mres_w = state.B_kuppl
                ? cal.KFMRESK.Lookup2D(Math.Max(1000.0, rpm), Math.Max(10.0, state.mdver_w))
                : cal.KFMRES.Lookup2D(Math.Max(1000.0, rpm), Math.Max(10.0, state.mdver_w));
        }
        else
        {
            // 低速拉油門起步瞬間：用 KFMRESNL 改善小油門起步駕駛性
            state.mres_w = cal.KFMRESNL.Lookup2D(Math.Max(1000.0, rpm), Math.Max(10.0, state.mdver_w));
        }

        // 3. LLRRM：怠速閉環 PI 扭力調節 (DFCO 期間凍結 I 項避免積分飽和負值導致恢復供油掉轉)
        state.dn_llr_w = state.nsol_dyn_w - rpm;

        if (state.B_ll && !state.B_sa && (bypass.EnableIdleAirClosedLoop || bypass.EnableIdleIgnitionClosedLoop))
        {
            double kpFast = cal.PVDN.Lookup1D(state.dn_llr_w);
            double kpAir = cal.PVLDN.Lookup1D(state.dn_llr_w);

            double dmFastP = state.dn_llr_w * kpFast;
            double dmAirP = state.dn_llr_w * kpAir;

            double maxDm = cal.DMLLRMXN.Lookup1D(Math.Max(1000.0, rpm));
            double minDm = cal.DMLLRMNN.Lookup1D(Math.Max(1000.0, rpm));

            // 依 HB-NE-187 B_llri 邏輯：轉速降至恢復門檻附近以下才允許 I 項積分
            if (rpm < state.nwe_w + 150.0)
            {
                _integratorTorquePct += state.dn_llr_w * IntegralGainFactor * dtSec;
                _integratorTorquePct = Math.Clamp(_integratorTorquePct, minDm * 0.7, maxDm * 0.7);
            }

            state.dmllrp_w = dmFastP;
            state.dmllri_w = _integratorTorquePct;
            state.dmllr_w = Math.Clamp(dmFastP + _integratorTorquePct, minDm, maxDm);

            state.mibas_w = Math.Max(2.0, state.mdver_w + state.mres_w + _integratorTorquePct + dmAirP);
            state.misol_w = bypass.EnableIdleIgnitionClosedLoop
                ? Math.Max(1.0, state.mdver_w + _integratorTorquePct + dmFastP)
                : state.mibas_w;
        }
        else
        {
            state.dmllrp_w = 0.0;
            state.dmllr_w = 0.0;
            state.mibas_w = state.miopt_w;
            state.misol_w = state.miopt_w;
        }

        // 4. FUELLS：慢速空氣路徑步進馬達占空比更新
        if (bypass.EnableIdleAirClosedLoop && state.B_ll && !state.B_sa)
        {
            if (cal.OLLSAPP.ScalarValue > 0.01)
            {
                _iscDutyCmd = cal.OLLSAPP.ScalarValue;
            }
            else
            {
                double desiredRlPct = (state.mibas_w + 2.5) / 0.78;
                double maxAirKgH = 30.0 * Math.Max(500.0, rpm) * (150.0 * 1e-6) * 1.204;
                double desiredTotalAirKgH = (desiredRlPct / 100.0) * maxAirKgH;
                double baseIdleScrewAir = 0.85 * Math.Sqrt(Math.Max(500.0, rpm) / 1700.0);
                double desiredIscAirKgH = Math.Max(0.0, desiredTotalAirKgH - state.msdkrohq_w - baseIdleScrewAir);

                double targetDuty = InverseLookupIscDuty(cal.KFMSOLLS, desiredIscAirKgH, Math.Max(500.0, rpm));

                double maxDelta = Math.Max(0.5, cal.DOLLSABGE.ScalarValue) * (dtSec / 0.01);
                double diff = targetDuty - _iscDutyCmd;
                if (Math.Abs(diff) > maxDelta)
                    _iscDutyCmd += Math.Sign(diff) * maxDelta;
                else
                    _iscDutyCmd = targetDuty;
            }

            _iscDutyCmd = Math.Clamp(_iscDutyCmd, cal.OLLSSMN.ScalarValue, cal.OLLSSMX.ScalarValue);
            state.osllst_w = _iscDutyCmd;
        }
    }

    private static double InverseLookupIscDuty(CalibrationParameter kfmSolls, double targetAirKgH, double rpm)
    {
        double lo = 0.0, hi = 100.0;
        for (int i = 0; i < 12; i++)
        {
            double mid = 0.5 * (lo + hi);
            double air = kfmSolls.Lookup2D(mid, rpm);
            if (air < targetAirKgH)
                lo = mid;
            else
                hi = mid;
        }
        return 0.5 * (lo + hi);
    }
}
