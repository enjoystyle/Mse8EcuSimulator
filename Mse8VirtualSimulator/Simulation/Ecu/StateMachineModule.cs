using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Ecu;

public sealed class StateMachineModule
{
    private double _dfcoDelayTimerSec;

    public void Reset()
    {
        _dfcoDelayTimerSec = 0.0;
    }

    public void Update(EcuState state, CalibrationData cal, SimulationBypassConfig bypass, double dtSec)
    {
        // 1. 起動作動 / 運轉狀態判定 (B_st / B_stend)
        const double startEndRpm = 650.0;
        const double stallRpm = 220.0;

        if (!state.B_stend)
        {
            if (state.nmot_w >= startEndRpm)
            {
                state.B_st = false;
                state.B_stend = true;
            }
            else
            {
                state.B_st = state.nmot_w >= 40.0 || state.StarterActive;
            }
        }
        else if (state.nmot_w < stallRpm)
        {
            // 熄火重置
            state.B_stend = false;
            state.B_st = state.StarterActive;
        }

        // 2. 怠速狀態判定 B_ll (含滯回 WDKSLNHY)
        double hyst = cal.WDKSLNHY.ScalarValue;
        if (state.B_ll)
            state.B_ll = state.wdkba_w <= (0.8 + hyst);
        else
            state.B_ll = state.wdkba_w <= 0.8;

        // 3. 全負荷 / 全油門加濃判定 B_vl (WOT Enrichment)
        if (bypass.BypassWotEnrichment || !state.B_stend)
        {
            state.B_vl = false;
        }
        else
        {
            if (state.B_vl)
                state.B_vl = state.wdkba_w >= 70.0 || state.rl_w >= 72.0;
            else
                state.B_vl = state.wdkba_w >= 75.0 || state.rl_w >= 78.0;
        }

        // 4. ATV/UTV 減速斷油 (DFCO)、倒車限速斷油 (R檔) 與超轉保護
        state.nwe_w = state.nsol_stat_w + 1050.0;
        state.nsawe_w = state.nsol_stat_w + 1750.0;

        if (bypass.BypassFuelCutoff || !state.B_stend)
        {
            state.B_sa = false;
            state.B_nmax = false;
            _dfcoDelayTimerSec = 0.0;
        }
        else
        {
            state.B_nmax = state.B_nmax ? state.nmot_w >= 8900.0 : state.nmot_w >= 9200.0;

            // 倒車檔 (R) 安全限速保護 (車速超過 18 km/h 或轉速超過 4600 rpm 切油，低於 15 km/h / 4300 rpm 恢復)
            bool reverseOverSpeed = state.B_revgear &&
                (Math.Abs(state.VehV_v) >= 18.0 || state.nmot_w >= 4600.0);

            // 空檔 (N) 駐車場保護 (空檔原地轟油門限制在 5500 rpm)
            bool neutralOverRev = state.B_neutgear && state.nmot_w >= 5500.0;

            bool dfcoAllowed = state.B_ll && state.EngDa_tEng >= 40.0;
            if (state.B_nmax || reverseOverSpeed || neutralOverRev)
            {
                state.B_sa = true;
            }
            else if (!state.B_sa)
            {
                if (dfcoAllowed && state.nmot_w >= state.nsawe_w)
                {
                    _dfcoDelayTimerSec += dtSec;
                    if (_dfcoDelayTimerSec >= 0.15)
                        state.B_sa = true;
                }
                else
                {
                    _dfcoDelayTimerSec = 0.0;
                }
            }
            else
            {
                // 恢復供油條件
                bool reverseSafe = !state.B_revgear || (Math.Abs(state.VehV_v) <= 15.0 && state.nmot_w <= 4300.0);
                bool neutralSafe = !state.B_neutgear || state.nmot_w <= 5200.0;

                if (reverseSafe && neutralSafe && (!state.B_ll || state.nmot_w <= state.nwe_w))
                {
                    state.B_sa = false;
                    _dfcoDelayTimerSec = 0.0;
                }
            }
        }

        // 5. 前氧過露點 (B_atmtpa) 與加熱就緒 (B_hsve)
        // 冷車發動需累積排氣熱量積分 iwmatm_w >= 18 kJ 才過露點啟動加熱
        if (!state.B_atmtpa && state.iwmatm_w >= 18.0)
            state.B_atmtpa = true;

        state.B_hsve = state.B_atmtpa && state.EngDa_tEng >= 40.0;

        // 6. 含氧閉環啟用條件 b_lr (水溫 >= 50°C + 過露點 + 非起動作動 + 非斷油 + 非全油門加濃)
        state.b_lr = bypass.EnableO2ClosedLoop
                     && state.B_stend
                     && state.B_atmtpa
                     && state.B_hsve
                     && state.EngDa_tEng >= 50.0
                     && !state.B_sa
                     && !state.B_vl
                     && !state.B_ukg;

        // 7. 其餘輔助旗標
        state.B_kh = !bypass.BypassCatalystHeating && state.EngDa_tEng < 50.0;
        state.B_uk1 = !bypass.BypassTransientWallFilm;
        state.B_ukg = false;
        state.b_lra = !bypass.BypassSelfLearningLra && state.b_lr;
    }
}
