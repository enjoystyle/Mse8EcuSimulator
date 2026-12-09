namespace Mse8EcuSimulator.Models;

public enum AtvGearRange
{
    Neutral = 0, // N 空檔
    High = 1,    // H 前進高速檔
    Low = 2,     // L 前進低速加力檔
    Reverse = 3  // R 倒車檔
}

/// <summary>
/// 模擬模組啟用與 Bypass 開關 (V3 預設啟用全工況 + 過渡油膜 + 爆震/高進氣溫保護)。
/// </summary>
public sealed class SimulationBypassConfig
{
    // --- 核心閉環開關 ---
    public bool EnableIdleAirClosedLoop { get; set; } = true;      // ISC 步進馬達空氣路徑閉環
    public bool EnableIdleIgnitionClosedLoop { get; set; } = true; // IGA 快速點火角路徑閉環
    public bool EnableO2ClosedLoop { get; set; } = true;           // Lambda O2 PI 閉環 (fr_w)

    // --- V2 & V3 已啟用模組 (預設 false = 啟用) ---
    public bool BypassColdStartEnrichment { get; set; } = false;   // fstns (KFFSTNS)
    public bool BypassWarmupEnrichment { get; set; } = false;      // fwl (KFFWL)
    public bool BypassFuelCutoff { get; set; } = false;            // DFCO 減速斷油與超轉斷油 (B_sa)
    public bool BypassWotEnrichment { get; set; } = false;         // 全油門加濃 (B_vl / KFLBTS)
    public bool BypassTransientWallFilm { get; set; } = false;     // %ESUK 過渡油膜補償 (rkukg_w)
    public bool BypassKnockRetard { get; set; } = false;           // 爆震與高進氣溫點火退角保護 (dzw_kr / dzw_iat)

    // --- 預留進階補償 ---
    public bool BypassCatalystHeating { get; set; } = true;        // B_kh = false
    public bool BypassCanisterPurge { get; set; } = true;          // rkte_w = 0
    public bool BypassSelfLearningLra { get; set; } = true;        // fra_w = 1.0, rka_w = 0
}

public sealed class EcuState
{
    public double SimTimeSeconds { get; set; }

    // =========================================================================
    // 1. 基礎感測器與環境 / 車輛輸入
    // =========================================================================
    public double nmot_w { get; set; } = 1700.0;        // 引擎實際轉速 [rpm]
    public double wdkba_w { get; set; } = 0.0;          // 節氣門相對開度 [%DK] (0~100%)
    public double uwdk_w { get; set; } = 0.65;          // 節氣門位置感測器電壓 [V]
    public double udss_w { get; set; } = 1.40;          // 進氣壓力原始訊號電壓 [V]
    public double psxzs_w { get; set; } = 380.0;        // 修正後進氣歧管壓力 [hPa]
    public double psrgwind_w { get; set; } = 380.0;     // 負荷計算用採樣壓力 [hPa]
    public double EngDa_tEng { get; set; } = 90.0;      // 引擎目前水溫 [deg C]
    public double EngDa_tStrt { get; set; } = 90.0;     // 起動作動當下的初始水溫 [deg C]
    public double tans { get; set; } = 25.0;            // 進氣溫度 IAT [deg C]
    public double evtmod { get; set; } = 45.0;          // 進氣模型溫度 [deg C]
    public double ftbr_w { get; set; } = 1.0;           // 進氣溫度修正係數 [-]
    public double fho { get; set; } = 1.0;              // 海拔修正係數 [-]
    public double ub { get; set; } = 13.8;              // 電瓶電壓 [V]
    public double ExternalLoadTorquePct { get; set; } = 0.0; // 外部電負載 / 測功機附加負載 [%]

    // ATV / UTV 副變速箱 + CVT 傳動狀態
    public AtvGearRange GearRange { get; set; } = AtvGearRange.High; // H / L / N / R
    public double CvtRatio { get; set; } = 2.60;          // 普利盤無段減速比 (2.60 ~ 0.82)
    public double SubGearMultiplier { get; set; } = 1.0;  // 副變速箱終傳倍率 (N=0, H=1.0, L=1.85, R=1.65)
    public double VehV_v { get; set; } = 0.0;             // 車速 [km/h] (R檔為負值)
    public double RoadLoadTorquePct { get; set; } = 0.0;
    public bool StarterActive { get; set; } = false;

    // 實體環境擾動狀態
    public double PlantWallFilmEquivPct { get; set; } = 22.0; // 物理歧管壁面實際殘留油膜等效負荷 [%]
    public bool KnockSensorEvent { get; set; } = false;       // 爆震感測器檢出脈衝

    // =========================================================================
    // 2. 空氣路徑與充氣模型
    // =========================================================================
    public double osllst_w { get; set; } = 25.0;        // 步進馬達目標占空比 [%]
    public double stpstepi_w { get; set; } = 38.0;      // 步進馬達實際步數 [steps]
    public double msdkrohq_w { get; set; } = 0.0;       // 流經節氣門空氣量 [kg/h]
    public double msolls_w { get; set; } = 3.2;         // 流經怠速旁通閥空氣量 [kg/h]
    public double ml_w { get; set; } = 3.2;             // 引擎總進氣質量流 [kg/h]
    public double iwl_w { get; set; } = 0.0;            // 進氣量積分值 [kg]
    public double rldkfil_w { get; set; } = 22.0;       // 次充 (TPS) 負荷 [%]
    public double rlfgdss_w { get; set; } = 22.0;       // 次充 (MAP) 負荷 [%]
    public double rl_w { get; set; } = 22.0;            // 引擎最終相對負荷 [%]
    public double rlp_w { get; set; } = 22.0;           // 負荷預測值 [%]

    // =========================================================================
    // 3. 扭力模型與怠速閉環
    // =========================================================================
    public double nsol_stat_w { get; set; } = 1700.0;   // 靜態目標怠速 [rpm]
    public double nsol_dyn_w { get; set; } = 1700.0;    // 動態濾波目標怠速 [rpm]
    public double dn_llr_w { get; set; } = 0.0;         // 怠速轉速偏差 [rpm]

    public double mdver_w { get; set; } = 10.5;         // 引擎摩擦損失扭力 [%]
    public double mres_w { get; set; } = 2.6;           // 怠速扭力儲備 [%]
    public double dmllrp_w { get; set; } = 0.0;         // 怠速 P 項 [%]
    public double dmllri_w { get; set; } = 0.0;         // 怠速 I 項 [%]
    public double dmllr_w { get; set; } = 0.0;          // 怠速總扭力干預 [%]

    public double mibas_w { get; set; } = 13.1;         // 空氣路徑目標基礎扭力 [%]
    public double misol_w { get; set; } = 10.5;         // 快速點火路徑目標扭力 [%]
    public double miopt_w { get; set; } = 13.1;         // 當前進氣量 MBT 最大扭力 [%]
    public double miist_w { get; set; } = 10.5;         // 實際指示扭力 [%]

    // =========================================================================
    // 4. 點火與保護退角路徑 (IGC2W / MDZW / KR)
    // =========================================================================
    public double zwopt { get; set; } = 22.0;           // MBT 最佳點火角 [deg BTDC]
    public double zwbas { get; set; } = 15.0;           // 基準點火角 [deg BTDC]
    public double zwmn { get; set; } = -7.5;            // 最晚點火角 [deg BTDC]
    public double dzw_kr { get; set; } = 0.0;           // 爆震累積退角量 [deg KW] (>= 0)
    public double dzw_iat { get; set; } = 0.0;          // 高進氣溫熱保護退角量 [deg KW] (>= 0)
    public double etazwsol { get; set; } = 0.80;        // 目標點火效率 [-]
    public double etazwist { get; set; } = 0.80;        // 實際點火效率 [-]
    public double zwout { get; set; } = 12.0;           // 輸出點火提前角 [deg BTDC]

    // =========================================================================
    // 5. 噴油與含氧閉環 (InjSyG_FuInjPah / LR / ESUK)
    // =========================================================================
    public double lamsol { get; set; } = 1.0;           // 目標 Lambda [-]
    public double lambda_ist { get; set; } = 1.0;       // 實際排氣 Lambda [-]
    public double usvkl_w { get; set; } = 0.45;         // 前氧感測器電壓 [V]

    public double frp { get; set; } = 0.0;              // O2 閉環 P 部分 [-]
    public double fri { get; set; } = 0.0;              // O2 閉環 I 部分 [-]
    public double fr_w { get; set; } = 1.0;             // O2 閉環總修正 [-]
    public double tlrs { get; set; } = 0.0;             // 排氣延遲時間 [s]
    public double fra_w { get; set; } = 1.0;            // 乘法自學習 [-]
    public double rka_w { get; set; } = 0.0;            // 加法自學習 [%]

    public double fstns { get; set; } = 1.0;            // 起動作動與起動作動後加濃 [-]
    public double fwl { get; set; } = 1.0;              // 暖機加濃 [-]
    public double rkukg_w { get; set; } = 0.0;          // 過渡油膜補償總量 (rkukk + rkukl) [%]
    public double rkukk { get; set; } = 0.0;            // 短部分油膜補償量 [%]
    public double rkukl { get; set; } = 0.0;            // 長部分油膜補償量 [%]
    public double rkte_w { get; set; } = 0.0;

    public double rk_w { get; set; } = 22.0;            // 修正後相對燃油負荷 [%]
    public double tieff_w { get; set; } = 2.50;         // 有效噴油脈寬 [ms]
    public double ti_total_w { get; set; } = 3.12;      // 總噴油脈寬 [ms]
    public int anzesw_w { get; set; } = 1500;           // 累計噴油次數

    // DFCO 門檻監控
    public double nsawe_w { get; set; } = 2900.0;
    public double nwe_w { get; set; } = 2150.0;

    // =========================================================================
    // 6. 排氣與熱量積分模型 (ATM)
    // =========================================================================
    public double tatmsta { get; set; } = 420.0;
    public double taikrm { get; set; } = 420.0;
    public double tkihkm { get; set; } = 450.0;
    public double iwmatm_w { get; set; } = 100.0;

    // =========================================================================
    // 7. 狀態機旗標
    // =========================================================================
    public bool B_st { get; set; } = false;
    public bool B_stend { get; set; } = true;
    public bool B_ll { get; set; } = true;
    public bool B_vl { get; set; } = false;
    public bool b_lr { get; set; } = true;
    public bool b_lra { get; set; } = false;
    public bool B_hsve { get; set; } = true;
    public bool B_sa { get; set; } = false;
    public bool B_nmax { get; set; } = false;
    public bool B_uk1 { get; set; } = true;
    public bool B_ukg { get; set; } = false;            // 過渡油膜補償作用中旗標
    public bool B_kr { get; set; } = false;             // 爆震退角作用中旗標
    public bool B_kuppl { get; set; } = true;           // 離心離合器分離旗標
    public bool B_neutgear { get; set; } = false;       // 副變速箱空檔旗標 (N 檔)
    public bool B_revgear { get; set; } = false;        // 副變速箱倒車旗標 (R 檔)
    public bool B_atmtpa { get; set; } = true;
    public bool B_kh { get; set; } = false;
    public bool B_edk { get; set; } = false;
    public bool B_OvHEngShDwn { get; set; } = false;

    public EcuState Clone() => (EcuState)MemberwiseClone();
}
