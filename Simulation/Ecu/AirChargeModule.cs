using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Ecu;

/// <summary>
/// 進氣與充氣模型模組 (BGRLDK / BGRLFG / FUELLS)。
/// 計算流經節氣門與步進馬達的空氣量並換算引擎相對負荷 rl_w。
/// </summary>
public sealed class AirChargeModule
{
    public double DisplacementCc { get; set; } = 150.0;

    public void Update(EcuState state, CalibrationData cal, double dtSec)
    {
        double rpm = Math.Max(250.0, state.nmot_w);

        state.msdkrohq_w = cal.KFMSWDKQ.Lookup2D(state.wdkba_w, rpm);
        state.msolls_w = rpm < 800.0
            ? cal.KFMSOLLS.Lookup2D(state.osllst_w, 800.0) * (rpm / 800.0)
            : cal.KFMSOLLS.Lookup2D(state.osllst_w, rpm);

        double baseIdleScrewAir = 0.85 * Math.Sqrt(rpm / 1700.0);
        state.ml_w = Math.Max(0.25, state.msdkrohq_w + state.msolls_w + baseIdleScrewAir);

        // 進氣量積分
        state.iwl_w += (state.ml_w / 3600.0) * dtSec;

        // 進氣溫度修正係數 ftbr_w = 273 / (273 + evtmod) * 參考基準
        state.evtmod = state.tans + 0.3 * (state.EngDa_tEng - state.tans);
        state.ftbr_w = 298.15 / (273.15 + state.evtmod);

        // TPS/ISC 空氣模型計算負荷 rldkfil_w
        double dispM3 = DisplacementCc * 1e-6;
        double maxAirKgH = 30.0 * rpm * dispM3 * 1.204;
        state.rldkfil_w = Math.Clamp((state.ml_w / Math.Max(0.1, maxAirKgH)) * 100.0 * state.ftbr_w * state.fho, 5.0, 115.0);

        // MAP 壓力充氣模型計算負荷 rlfgdss_w
        state.rlfgdss_w = Math.Clamp((state.psrgwind_w / 1013.25) * 100.0 / 1.15, 5.0, 115.0);

        // V1 融合負荷輸出
        state.rl_w = 0.5 * (state.rldkfil_w + state.rlfgdss_w);
        state.rlp_w = state.rl_w;
    }
}
