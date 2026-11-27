using System;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Simulation.Ecu;

public sealed class FuelLambdaModule
{
    private const double O2SwitchThresholdV = 0.45;
    private bool _wasRich = true;
    private double _estimatedWallFilmPct = 7.7;
    private double _filmShortState = 7.7;
    private double _filmLongState = 7.7;

    public void Reset(double initialLoadRlPct = 22.0)
    {
        _wasRich = true;
        double initFilm = initialLoadRlPct * 0.35;
        _estimatedWallFilmPct = initFilm;
        _filmShortState = initFilm;
        _filmLongState = initFilm;
    }

    private static double GetDcmScalarOrDefault(CalibrationData cal, string name, double fallback)
    {
        if (cal.Document.Parameters.TryGetValue(name, out var p))
        {
            if (p.Values2D.Length > 0) return p.Values2D[0, 0];
            if (p.Values1D.Length > 0) return p.Values1D[0];
            if (p.ScalarValue > 1e-6) return p.ScalarValue;
        }
        return fallback;
    }

    public void Update(EcuState state, CalibrationData cal, SimulationBypassConfig bypass, double dtSec)
    {
        // 1. 目標 Lambda 計算 (全油門加濃 B_vl -> KFLBTS；其餘維持 1.0)
        if (state.B_vl && !bypass.BypassWotEnrichment)
        {
            double wotLam = EvaluateMapOrFallback(cal.KFLBTS, state.nmot_w, state.rl_w,
                (_, _) => 0.85);
            state.lamsol = Math.Clamp(wotLam, 0.72, 0.96);
        }
        else
        {
            state.lamsol = cal.LAMSOLAPP.ScalarValue > 0.5 ? cal.LAMSOLAPP.ScalarValue : 1.0;
        }

        // 2. O2 二元 PI 閉環控制器 (僅在 b_lr == true 時作用，冷車/WOT/DFCO 期間凍結回 1.0)
        if (state.b_lr && bypass.EnableO2ClosedLoop)
        {
            bool isRich = state.usvkl_w >= O2SwitchThresholdV;

            double kfrpRaw = cal.KFRP.Lookup2D(state.nmot_w, state.rl_w);
            double pJump = kfrpRaw > 0.2 ? kfrpRaw / 100.0 : kfrpRaw;
            if (pJump < 0.002) pJump = 0.015;

            double kfrap = Math.Max(0.2, cal.KFRAP.Lookup2D(state.nmot_w, state.rl_w));
            double delayRef = Math.Max(0.08, state.tlrs);
            double iSlopePerSec = (pJump * kfrap) / delayRef;

            if (isRich != _wasRich)
            {
                state.frp = isRich ? -pJump : +pJump;
                _wasRich = isRich;
            }

            double direction = isRich ? -1.0 : +1.0;
            state.fri = Math.Clamp(state.fri + direction * iSlopePerSec * dtSec, -0.25, 0.25);

            double dlav = cal.KFDLAV.Lookup2D(state.nmot_w, state.rl_w);
            state.fr_w = Math.Clamp(1.0 + state.frp + state.fri + dlav, 0.75, 1.25);
        }
        else
        {
            state.frp = 0.0;
            state.fri = 0.0;
            state.fr_w = 1.0;
        }

        // 3. 起動作動 / 起動作動後加濃 fstns (依噴油次數 anzesw_w 與起動作動水溫 EngDa_tStrt 衰減)
        if (bypass.BypassColdStartEnrichment)
        {
            state.fstns = 1.0;
        }
        else
        {
            double rawFstns = EvaluateMapOrFallback(cal.KFFSTNS, state.anzesw_w, state.EngDa_tStrt,
                ComputeDefaultColdStartFactor);
            state.fstns = Math.Clamp(rawFstns, 1.0, 3.5);
        }

        // 4. 水溫暖車加濃 fwl (依目前水溫 EngDa_tEng 與起動作動水溫 EngDa_tStrt)
        if (bypass.BypassWarmupEnrichment)
        {
            state.fwl = 1.0;
        }
        else
        {
            double rawFwl = EvaluateMapOrFallback(cal.KFFWL, state.EngDa_tEng, state.EngDa_tStrt,
                ComputeDefaultWarmupFactor);
            state.fwl = Math.Clamp(rawFwl, 1.0, 1.8);
        }

        // 5. 加減速過渡油膜補償 (%ESUK 雙油膜模型：短時 rkukk + 長時 rkukl)
        if (bypass.BypassTransientWallFilm || !state.B_stend || state.B_sa)
        {
            state.rkukk = 0.0;
            state.rkukl = 0.0;
            state.rkukg_w = 0.0;
            state.B_ukg = false;
        }
        else
        {
            // 計算穩態油膜目標量 WFRL(rl_w)
            double wfrlTarget = cal.WFRL.Lookup1D(state.rl_w) * 0.35;
            bool isAccel = wfrlTarget >= _estimatedWallFilmPct;

            // 從實車 DCM 讀取長短油膜分配比例與時間常數 (若缺漏則給合理預設值)
            double shortRatio = GetDcmScalarOrDefault(cal, isAccel ? "KFABAK" : "KFAVAK", 0.65);
            double tauShort = Math.Max(0.03, GetDcmScalarOrDefault(cal, isAccel ? "ZBAKM" : "ZVAKM", 0.08));
            double tauLong = Math.Max(0.10, GetDcmScalarOrDefault(cal, isAccel ? "ZBALM" : "ZVALM", 0.45));

            // 雙一階濾波器追蹤目標油膜量，兩者與目標油膜的差值即為瞬態補償需求
            _filmShortState += (dtSec / (tauShort + dtSec)) * (wfrlTarget - _filmShortState);
            _filmLongState += (dtSec / (tauLong + dtSec)) * (wfrlTarget - _filmLongState);
            _estimatedWallFilmPct = wfrlTarget;

            double cycleSec = 120.0 / Math.Max(400.0, state.nmot_w);
            double dShortDt = (wfrlTarget - _filmShortState) / tauShort;
            double dLongDt = (wfrlTarget - _filmLongState) / tauLong;

            state.rkukk = shortRatio * dShortDt * cycleSec;
            state.rkukl = (1.0 - shortRatio) * dLongDt * cycleSec;
            state.rkukg_w = Math.Clamp(state.rkukk + state.rkukl, -18.0, 35.0);

            // 過渡油膜補償量超過門檻時立起 B_ukg 旗標 (並暫時凍結 O2 閉環避免誤積分)
            state.B_ukg = Math.Abs(state.rkukg_w) >= 0.6;
        }

        state.rkte_w = bypass.BypassCanisterPurge ? 0.0 : state.rkte_w;
        state.fra_w = bypass.BypassSelfLearningLra ? 1.0 : state.fra_w;
        state.rka_w = bypass.BypassSelfLearningLra ? 0.0 : state.rka_w;

        // 6. 斷油 (DFCO / 超轉) 或 熄火不噴油
        if (state.B_sa || state.nmot_w < 50.0)
        {
            state.rk_w = 0.0;
            state.tieff_w = 0.0;
            state.ti_total_w = 0.0;
            return;
        }

        // 7. 計算最終有效噴油脈寬 tieff_w 與總脈寬 ti_total_w
        double frkap = cal.FRKAP.ScalarValue > 0.1 ? cal.FRKAP.ScalarValue : 1.0;
        state.rk_w = Math.Max(0.0,
            (state.rl_w + state.rka_w) * state.fra_w * state.fr_w * state.fstns * state.fwl * frkap / state.lamsol
            + state.rkukg_w);

        double krkte = Math.Max(0.001, cal.KRKTE.ScalarValue);
        double fkkvs = EvaluateMapOrFallback(cal.FKKVS, state.nmot_w, state.tieff_w, (_, _) => 1.0);
        if (fkkvs < 0.2) fkkvs = 1.0;

        double rawTieff = state.rk_w * krkte * fkkvs;
        state.tieff_w = Math.Max(cal.TEMIN.ScalarValue, rawTieff);

        double tvubMs = cal.TVUB.Lookup1D(state.ub);
        state.ti_total_w = state.tieff_w + tvubMs;
    }

    private static double EvaluateMapOrFallback(
        CalibrationParameter p, double x, double y, Func<double, double, double> fallback)
    {
        if (p.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld
            && p.Values2D.Length > 0)
            return p.Lookup2D(x, y);

        if (p.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie
            && p.Values1D.Length > 0)
            return p.Lookup1D(x);

        return fallback(x, y);
    }

    /// <summary>
    /// 內建 MSE8.0 物理冷啟動加濃曲線 (20°C 初始約 1.65x，500 次噴油後平滑衰減至 1.0)。
    /// </summary>
    private static double ComputeDefaultColdStartFactor(double injCount, double startTempC)
    {
        double coldRatio = Math.Clamp((80.0 - startTempC) / 60.0, 0.0, 1.3);
        double peakAdd = 0.65 * coldRatio;
        double decayCounts = 80.0 + 420.0 * coldRatio; // 20°C 約 500 次噴油 (約 35 秒)
        double progress = Math.Clamp(injCount / decayCounts, 0.0, 1.0);
        return 1.0 + peakAdd * (1.0 - progress) * (1.0 - progress);
    }

    /// <summary>
    /// 內建 MSE8.0 水溫暖車加濃曲線 (20°C 約 1.24x，隨水溫升至 75°C 平滑歸 1.0)。
    /// </summary>
    private static double ComputeDefaultWarmupFactor(double currentTempC, double _)
    {
        if (currentTempC >= 75.0) return 1.0;
        double ratio = Math.Clamp((75.0 - currentTempC) / 55.0, 0.0, 1.0);
        return 1.0 + 0.24 * ratio;
    }
}
