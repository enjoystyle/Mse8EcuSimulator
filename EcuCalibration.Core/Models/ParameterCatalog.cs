using System;
using System.Collections.Generic;

namespace Mse8EcuSimulator.Models;

public sealed record ParameterDoc(string ChineseName, string Formula);

/// <summary>
/// MSE8.0 標定參數中文名稱與控制公式對照表。
/// </summary>
public static class ParameterCatalog
{
    private static readonly Dictionary<string, ParameterDoc> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        // --- 扭力與怠速閉環 ---
        ["KFMDS"] = new("引擎拖曳摩擦損失扭力 Map",
            "mdver_w = KFMDS(nmot_w, psxzs_w)  →  mibas_w = mdver_w + mres_w + dmllri_w + dmAirP"),
        ["KFMRES"] = new("怠速與近怠速區扭力儲備 Map",
            "mres_w = KFMRES(nmot_w, mdver_w)  |  調低：抬升怠速點火角、降 ISC；調高：增加抗掉轉提角空間"),
        ["KFMRESK"] = new("離合器斷開怠速扭力儲備 Map",
            "mres_w (離合器斷開) = KFMRESK(nmot_w, mdver_w)"),
        ["KFMRESNL"] = new("非怠速狀態扭力儲備 Map",
            "mres_w (非怠速) = KFMRESNL(nmot_w, mdver_w)"),
        ["KFTFNSOL"] = new("收油回怠速目標轉速濾波時間常數 Map",
            "nsol_dyn += [dt / (τ + dt)] × (nsol_stat - nsol_dyn),  τ = KFTFNSOL(dn, EngDa_tEng)"),
        ["NLL"] = new("靜態目標怠速轉速曲線",
            "nsol_stat = NLL(EngDa_tEng)  →  dn_llr_w = nsol_dyn - nmot_w"),
        ["NSOL"] = new("靜態目標怠速轉速曲線",
            "nsol_stat = NSOL(EngDa_tEng)  →  dn_llr_w = nsol_dyn - nmot_w"),
        ["PVDN"] = new("怠速快速點火路徑 P 增益曲線 (靜止)",
            "dmllrp_w = dn_llr_w × PVDN(dn_llr_w)  →  misol_w = mdver_w + dmllri_w + dmllrp_w"),
        ["PVLDN"] = new("怠速慢速空氣路徑 P 增益曲線 (靜止)",
            "dmAirP = dn_llr_w × PVLDN(dn_llr_w)  →  mibas_w = mdver_w + mres_w + dmllri_w + dmAirP"),
        ["DMLLRMXN"] = new("怠速扭力干預上限曲線",
            "dmllr_w ≤ DMLLRMXN(nmot_w)"),
        ["DMLLRMNN"] = new("怠速扭力干預下限曲線",
            "dmllr_w ≥ DMLLRMNN(nmot_w)"),
        ["DOLLSABGE"] = new("步進馬達目標開度變化梯度限制 (每 10ms)",
            "|Δosllst_w| ≤ DOLLSABGE  (每 10ms 週期最大變化 %)"),
        ["DOLLSABGES"] = new("起動作動步進馬達變化梯度限制 (每 10ms)",
            "|Δosllst_w| ≤ DOLLSABGES  (起動作動階段)"),
        ["OLLSSMX"] = new("步進馬達占空比上限",
            "osllst_w ≤ OLLSSMX [%]"),
        ["OLLSSMN"] = new("步進馬達占空比下限",
            "osllst_w ≥ OLLSSMN [%]"),

        // --- 進氣與充氣 ---
        ["KFMSOLLS"] = new("怠速步進馬達旁通空氣質量流 Map",
            "msolls_w = KFMSOLLS(osllst_w, nmot_w) [kg/h]  |  空氣路徑反查此表輸出目標 osllst_w"),
        ["KFMSWDKQ"] = new("節氣門空氣質量流 Map (高解析度)",
            "msdkrohq_w = KFMSWDKQ(wdkba_w, nmot_w) [kg/h]  →  ml_w = msdkrohq_w + msolls_w"),
        ["WDKSLNHY"] = new("怠速開度判定滯回門檻",
            "B_ll 退出條件：wdkba_w > 0.5 + WDKSLNHY"),

        // --- 點火路徑 ---
        ["KFZW"] = new("基準點火提前角 Map",
            "zwbas = KFZW(nmot_w, rl_w) + DZWAPP [deg BTDC]"),
        ["KFZWOP"] = new("最佳效率點火角 (MBT) Map",
            "zwsol = KFZWOP(nmot_w, rl_w) - DZWETA(etazwsol)"),
        ["KFZWMN"] = new("最晚點火角 / 燃燒極限 Map",
            "zwout = Clamp(zwsol, KFZWMN(nmot_w, rl_w), zwopt)"),
        ["ETADZW"] = new("點火退角效率查詢曲線",
            "etazwist = ETADZW(zwopt - zwout) [%]  →  miist_w = miopt_w × etazwist × η_λ"),
        ["DZWETA"] = new("目標效率反查點火退角曲線",
            "Δzw = DZWETA(misol_w / miopt_w × 100%)  →  zwsol = zwopt - Δzw"),

        // --- 噴油與含氧閉環 ---
        ["KRKTE"] = new("相對負荷轉噴油脈寬係數",
            "tieff_w = Max(TEMIN, rk_w × KRKTE × FKKVS) [ms]"),
        ["TEMIN"] = new("最小有效噴油脈寬",
            "tieff_w = Max(TEMIN, raw_tieff) [ms]"),
        ["TVUB"] = new("噴油器電瓶電壓無效時間補償曲線",
            "ti_total_w = tieff_w + TVUB(ub) [ms]"),
        ["FKKVS"] = new("噴油量修正係數",
            "tieff_w = rk_w × KRKTE × FKKVS"),
        ["KFRP"] = new("含氧閉環控制 P 跳階量 Map",
            "usvkl_w 跨過 0.45V 時：frp = ±KFRP(nmot_w, rl_w)"),
        ["KFRAP"] = new("含氧閉環振幅/P 比值 (I 斜率修正) Map",
            "I_slope = (KFRP × KFRAP) / tlrs  →  fr_w = 1 + frp + fri + KFDLAV"),
        ["KFDLAV"] = new("含氧閉環催化器窗口偏移 Map",
            "fr_w = 1 + frp + fri + KFDLAV(nmot_w, rl_w)"),
        ["TKRFLR"] = new("氧感測器訊號延遲 (響應+燃油飛行時間)",
            "tlrs = TKRFLR + 120/nmot_w + (KTZLR × KLKTZLR) / (rl_w × nmot_w)"),

        // --- 台架手動干預開關 ---
        ["OLLSAPP"] = new("台架手動指定步進馬達開度",
            "OLLSAPP > 0 時強制 osllst_w = OLLSAPP (覆蓋怠速空氣閉環)"),
        ["DZWAPP"] = new("台架手動點火角偏移量",
            "zwbas = KFZW(nmot_w, rl_w) + DZWAPP"),
        ["FRKAP"] = new("台架手動噴油調整係數",
            "rk_w = rl_w × fr_w × FRKAP / lamsol"),
        ["LAMSOLAPP"] = new("台架手動目標 Lambda",
            "lamsol = LAMSOLAPP"),

        // --- 過渡工況油膜補償 (%ESUK X-Tau 模型) ---
        ["WFRL"] = new("穩態進氣歧管壁面油膜附著量曲線",
            "wfrl_sol = WFRL(rl_w) [%]  |  負荷驟增時壁面吸附油膜，需由 %ESUK 額外補油防止 Lean Spike"),
        ["KFABAK"] = new("加速時短部分油膜比例分配係數",
            "短油膜比例 = KFABAK  |  將油膜變化量拆分為短時 (rkukk) 與長時 (rkukl) 兩階動態"),
        ["KFAVAK"] = new("減速時短部分油膜比例分配係數",
            "減速短油膜比例 = KFAVAK  |  收油減稀時拆分短時與長時油膜蒸發量"),
        ["ZBAKM"] = new("加速時短部分油膜作用時間常數",
            "τ_short_acc = ZBAKM [s]  |  控制大腳踩油門瞬間短油膜加濃衰減快慢"),
        ["ZVAKM"] = new("減速時短部分油膜作用時間常數",
            "τ_short_dec = ZVAKM [s]  |  控制快速收油瞬間短油膜減稀衰減快慢"),
        ["ZBALM"] = new("加速時長部分油膜作用時間常數",
            "τ_long_acc = ZBALM [s]  |  控制中後段管壁油膜建立的長時補償時間"),
        ["ZVALM"] = new("減速時長部分油膜作用時間常數",
            "τ_long_dec = ZVALM [s]  |  控制收油後殘留油膜揮發的長時減稀時間")
    };

    public static bool TryGet(string name, out ParameterDoc doc) =>
        Catalog.TryGetValue(name, out doc!);
}
