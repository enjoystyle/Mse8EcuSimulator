using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Mse8EcuSimulator.Services;

/// <summary>
/// 免聯網、零延遲的 Bosch / ECU 英文術語自動英翻中轉換器（台灣車輛工程常用繁體中文）。
/// 輸出格式為「中文 (原文)」，保留原始英文方便標定工程師對照。
/// </summary>
public static class EcuDescriptionTranslator
{
    // 依詞組長度由長至短排列，優先比對完整片語與 Bosch 縮寫
    private static readonly (string Pattern, string Zh)[] OrderedPhrases =
    {
        // --- 完整高頻片語 ---
        ("multiplicative correction of the mixture adaptation", "乘性混合比適應修正"),
        ("additive correction of the mixture adaptation", "加性混合比適應修正"),
        ("relative air charge", "相對進氣負荷"),
        ("relative fuel mass", "相對噴油量"),
        ("effective injection time", "有效噴油時間"),
        ("basic injection time", "基本噴油時間"),
        ("injection valve dead time", "噴油嘴無效時間"),
        ("injector dead time", "噴油嘴無效時間"),
        ("intake manifold pressure", "進氣歧管壓力"),
        ("ambient pressure", "大氣壓力"),
        ("barometric pressure", "大氣壓力"),
        ("throttle valve angle", "節氣門開度"),
        ("throttle position", "節氣門開度"),
        ("accelerator pedal position", "油門踏板開度"),
        ("intake air temperature", "進氣溫度"),
        ("engine coolant temperature", "引擎冷卻水溫"),
        ("coolant temperature", "冷卻水溫"),
        ("engine temperature", "引擎溫度"),
        ("exhaust gas temperature", "排氣溫度"),
        ("catalyst temperature", "觸媒溫度"),
        ("oil temperature", "機油溫度"),
        ("battery voltage", "電瓶電壓"),
        ("supply voltage", "供電電壓"),
        ("sensor voltage", "感測器電壓"),
        ("oxygen sensor", "含氧感測器"),
        ("lambda sensor", "含氧感測器"),
        ("upstream oxygen sensor", "前氧感測器"),
        ("downstream oxygen sensor", "後氧感測器"),
        ("closed loop control", "閉迴路控制"),
        ("closed-loop control", "閉迴路控制"),
        ("open loop control", "開迴路控制"),
        ("lambda control", "含氧閉迴路控制"),
        ("mixture adaptation", "混合比適應學習"),
        ("fuel adaptation", "燃油適應學習"),
        ("fuel cut-off", "減速斷油"),
        ("fuel cutoff", "減速斷油"),
        ("overrun fuel cut", "減速斷油"),
        ("warm-up enrichment", "暖車加濃"),
        ("warmup enrichment", "暖車加濃"),
        ("after-start enrichment", "啟動後加濃"),
        ("afterstart enrichment", "啟動後加濃"),
        ("cold start enrichment", "冷啟動加濃"),
        ("full load enrichment", "全負荷加濃"),
        ("component protection", "零件保護"),
        ("catalytic converter", "觸媒轉換器"),
        ("ignition angle", "點火提前角"),
        ("ignition timing", "點火正時"),
        ("spark advance", "點火提前角"),
        ("basic ignition angle", "基本點火角"),
        ("optimum ignition angle", "最佳效率點火角"),
        ("minimum ignition angle", "最低允許點火角"),
        ("knock retard", "爆震退角"),
        ("knock control", "爆震控制"),
        ("knock sensor", "爆震感測器"),
        ("dwell time", "點火充磁時間"),
        ("dwell angle", "點火充磁角"),
        ("idle speed control", "怠速轉速控制"),
        ("idle speed", "怠速轉速"),
        ("target engine speed", "目標引擎轉速"),
        ("desired engine speed", "目標引擎轉速"),
        ("nominal engine speed", "目標引擎轉速"),
        ("actual engine speed", "實際引擎轉速"),
        ("engine speed", "引擎轉速"),
        ("vehicle speed", "車速"),
        ("air mass flow", "空氣質量流量"),
        ("mass air flow", "空氣質量流量"),
        ("air mass", "空氣質量"),
        ("fuel mass", "燃油質量"),
        ("wall film", "進氣道油膜"),
        ("transient compensation", "過渡工況補償"),
        ("acceleration enrichment", "加速加濃"),
        ("deceleration enleanment", "減速減稀"),
        ("stepper motor", "步進馬達"),
        ("idle air control", "怠速空氣控制"),
        ("purge valve", "活性碳罐電磁閥"),
        ("canister purge", "碳罐脫附"),
        ("evap purge", "蒸發排放脫附"),
        ("crankshaft sensor", "曲軸位置感測器"),
        ("camshaft sensor", "凸輪軸位置感測器"),
        ("indicated torque", "指示扭力"),
        ("friction torque", "摩擦損失扭力"),
        ("drag torque", "拖曳損失扭力"),
        ("torque reserve", "扭力儲備"),
        ("torque loss", "扭力損失"),
        ("target lambda", "目標空燃比 Lambda"),
        ("desired lambda", "目標空燃比 Lambda"),
        ("actual lambda", "實際空燃比 Lambda"),
        ("target value", "目標值"),
        ("desired value", "目標值"),
        ("nominal value", "目標值"),
        ("setpoint", "目標設定值"),
        ("actual value", "實際值"),
        ("measured value", "量測值"),
        ("filtered value", "濾波值"),
        ("raw value", "原始值"),
        ("time constant", "時間常數"),
        ("delay time", "延遲時間"),
        ("hold time", "保持時間"),
        ("filter constant", "濾波常數"),
        ("proportional gain", "比例增益 P"),
        ("integral gain", "積分增益 I"),
        ("derivative gain", "微分增益 D"),
        ("characteristic curve", "特性曲線"),
        ("characteristic map", "特性 MAP"),
        ("lookup table", "查表"),
        ("upper limit", "上限"),
        ("lower limit", "下限"),
        ("maximum value", "最大值"),
        ("minimum value", "最小值"),
        ("threshold", "門檻值"),
        ("hysteresis", "遲滯區間"),
        ("diagnostic trouble code", "故障碼 DTC"),
        ("fault memory", "故障記憶體"),
        ("error flag", "錯誤旗標"),
        ("status flag", "狀態旗標"),
        ("condition flag", "條件旗標"),
        ("enable flag", "啟用旗標"),
        ("switch-off", "關閉"),
        ("switch-on", "開啟"),
        ("cylinder", "汽缸"),
        ("bank 1", "第 1 缸列"),
        ("bank 2", "第 2 缸列"),

        // --- 常見單詞與 Bosch/ECU 縮寫 ---
        ("enrichment", "加濃"),
        ("enleanment", "減稀"),
        ("adaptation", "適應學習"),
        ("correction", "修正"),
        ("compensation", "補償"),
        ("factor", "係數"),
        ("offset", "偏移量"),
        ("gradient", "斜率"),
        ("deviation", "偏差"),
        ("difference", "差值"),
        ("efficiency", "效率"),
        ("injection", "噴油"),
        ("injector", "噴油嘴"),
        ("ignition", "點火"),
        ("throttle", "節氣門"),
        ("manifold", "歧管"),
        ("pressure", "壓力"),
        ("temperature", "溫度"),
        ("voltage", "電壓"),
        ("current", "電流"),
        ("resistance", "電阻"),
        ("frequency", "頻率"),
        ("duty cycle", "佔空比"),
        ("pulse width", "脈寬"),
        ("torque", "扭力"),
        ("load", "負荷"),
        ("speed", "轉速/速度"),
        ("idle", "怠速"),
        ("start", "啟動"),
        ("cranking", "曲軸啟動"),
        ("warmup", "暖車"),
        ("warm-up", "暖車"),
        ("knock", "爆震"),
        ("misfire", "失火"),
        ("catalyst", "觸媒"),
        ("exhaust", "排氣"),
        ("intake", "進氣"),
        ("coolant", "冷卻水"),
        ("fuel", "燃油"),
        ("air", "空氣"),
        ("mixture", "混合氣"),
        ("lambda", "Lambda"),
        ("sensor", "感測器"),
        ("actuator", "致動器"),
        ("valve", "閥門"),
        ("pump", "泵浦"),
        ("fan", "風扇"),
        ("relay", "繼電器"),
        ("heater", "加熱器"),
        ("heating", "加熱"),
        ("control", "控制"),
        ("controller", "控制器"),
        ("limiter", "限制器"),
        ("limit", "限制"),
        ("protection", "保護"),
        ("diagnosis", "診斷"),
        ("diagnostic", "診斷"),
        ("monitoring", "監控"),
        ("counter", "計數器"),
        ("timer", "計時器"),
        ("status", "狀態"),
        ("state", "狀態"),
        ("condition", "條件"),
        ("flag", "旗標"),
        ("switch", "開關"),
        ("request", "請求"),
        ("demand", "需求"),
        ("output", "輸出"),
        ("input", "輸入"),
        ("signal", "訊號"),
        ("filter", "濾波"),
        ("ratio", "比例"),
        ("angle", "角度"),
        ("position", "位置"),
        ("volume", "體積"),
        ("mass", "質量"),
        ("flow", "流量"),
        ("rate", "速率"),
        ("time", "時間"),
        ("gain", "增益"),
        ("slope", "斜率"),
        ("curve", "曲線"),
        ("map", "MAP"),
        ("table", "表格"),
        ("constant", "常數"),
        ("max", "最大"),
        ("min", "最小"),
        ("avg", "平均"),
        ("ect", "水溫"),
        ("iat", "進氣溫"),
        ("tps", "節氣門"),
        ("maf", "空氣流量計"),
        ("rpm", "轉速"),
        ("afr", "空燃比"),
        ("o2", "含氧"),
        ("dtc", "故障碼"),
        ("ecu", "ECU")
    };

    private static readonly Regex CjkRegex = new(@"[\u4E00-\u9FFF]", RegexOptions.Compiled);
    private static readonly Regex StopWordsRegex = new(@"\b(the|of|for|in|at|to|from|by|with|and|or|on|a|an|is|are|be|as)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// 將英文 ECU Description / LongIdentifier 翻譯為「繁體中文 (原文)」雙語格式。
    /// 若原文為空回傳空字串；若原文已含中文則直接回傳。
    /// </summary>
    public static string TranslateToBilingual(string? englishComment)
    {
        if (string.IsNullOrWhiteSpace(englishComment))
            return string.Empty;

        string orig = MultiSpaceRegex.Replace(englishComment.Trim(), " ");
        if (orig.Length == 0)
            return string.Empty;

        // 若已含中文字（例如已翻譯過或 A2L 本身即中文），直接保留
        if (CjkRegex.IsMatch(orig))
            return orig;

        string working = orig;
        bool matchedAny = false;

        foreach (var (pattern, zh) in OrderedPhrases)
        {
            if (working.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            string regexPattern = $@"\b{Regex.Escape(pattern)}\b";
            string replaced = Regex.Replace(working, regexPattern, zh, RegexOptions.IgnoreCase);
            if (!ReferenceEquals(replaced, working) && !string.Equals(replaced, working, StringComparison.Ordinal))
            {
                working = replaced;
                matchedAny = true;
            }
        }

        if (!matchedAny)
            return orig;

        // 移除殘留英文虛詞並整理空白與標點
        working = StopWordsRegex.Replace(working, " ");
        working = working.Replace("_", " ").Replace("  ", " ");
        working = MultiSpaceRegex.Replace(working, " ").Trim(' ', '-', ',', '.', ';', ':');

        // 若中文字符比例極低或結果與原文相同，直接回傳原文
        if (string.IsNullOrWhiteSpace(working) ||
            string.Equals(working, orig, StringComparison.OrdinalIgnoreCase) ||
            !CjkRegex.IsMatch(working))
        {
            return orig;
        }

        return $"{working} ({orig})";
    }
}
