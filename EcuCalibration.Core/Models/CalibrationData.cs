using System;
using System.Collections.Generic;

namespace Mse8EcuSimulator.Models;

/// <summary>
/// MSE8.0 全系統標定參數容器。
/// 1. 內部持有完整 DcmDocument，確保實車 .dcm 內數千個參數可無損讀寫與匯出。
/// 2. 提供強型別屬性指向核心控制參數，讓 1ms 物理模擬迴圈零字典查表開銷。
/// </summary>
public sealed class CalibrationData
{
    public DcmDocument Document { get; private set; } = new();

    // =========================================================================
    // 01. 扭力模型與怠速閉環 (MDVER / LLRNS / LLRMR / LLRRM / FUELLS)
    // =========================================================================
    /// <summary>引擎拖曳摩擦損失扭力 [25 x 6] (X: nmot_w [1/min], Y: ps/hPa, W: %)</summary>
    public CalibrationParameter KFMDS { get; private set; } = null!;

    /// <summary>怠速與近怠速區扭力儲備 [6 x 4] (X: nmot_w [1/min], Y: mi [%], W: %)</summary>
    public CalibrationParameter KFMRES { get; private set; } = null!;

    /// <summary>離合器斷開時怠速扭力儲備 [6 x 4]</summary>
    public CalibrationParameter KFMRESK { get; private set; } = null!;

    /// <summary>非怠速狀態扭力儲備 [6 x 4]</summary>
    public CalibrationParameter KFMRESNL { get; private set; } = null!;

    /// <summary>收油回怠速動態目標轉速濾波時間常數 [4 x 3] (X: dn [1/min], Y: tmot [deg C], W: s)</summary>
    public CalibrationParameter KFTFNSOL { get; private set; } = null!;

    /// <summary>靜止怠速目標轉速曲線 (X: EngDa_tEng [deg C], W: 1/min) - 若 DCM 名稱異動可由 Bind 覆寫</summary>
    public CalibrationParameter NLL_Tmot { get; private set; } = null!;

    /// <summary>LLR 靜止狀態 P 增益 (快速點火路徑) [6] (X: dn [1/min])</summary>
    public CalibrationParameter PVDN { get; private set; } = null!;

    /// <summary>LLR 靜止狀態空氣路徑 P 增益 [6] (X: dn [1/min])</summary>
    public CalibrationParameter PVLDN { get; private set; } = null!;

    /// <summary>LLR 扭力干預上限 [6] (X: nmot_w [1/min], W: %)</summary>
    public CalibrationParameter DMLLRMXN { get; private set; } = null!;

    /// <summary>LLR 扭力干預下限 [6] (X: nmot_w [1/min], W: %)</summary>
    public CalibrationParameter DMLLRMNN { get; private set; } = null!;

    /// <summary>步進馬達每 10ms 變化梯度上限 / 下限與開度上下限</summary>
    public CalibrationParameter DOLLSABGES { get; private set; } = null!;
    public CalibrationParameter DOLLSABGE { get; private set; } = null!;
    public CalibrationParameter OLLSSMX { get; private set; } = null!;
    public CalibrationParameter OLLSSMN { get; private set; } = null!;
    public CalibrationParameter OLLSSBGMXHY { get; private set; } = null!;
    public CalibrationParameter OLLSSBGMNHY { get; private set; } = null!;

    // =========================================================================
    // 02. 進氣與充氣模型 (BGRLDK / BGRLFG / BGFKMS)
    // =========================================================================
    /// <summary>節氣門空氣質量流 Map [25 x 30] (X: wdkba_w [%DK], Y: nmot_w [1/min], W: kg/h)</summary>
    public CalibrationParameter KFMSWDKQ { get; private set; } = null!;

    /// <summary>怠速步進馬達旁通空氣質量流 Map [14 x 12] (X: ollst_w [%], Y: nmot_w [1/min], W: kg/h)</summary>
    public CalibrationParameter KFMSOLLS { get; private set; } = null!;

    /// <summary>節氣門位置感測器自學習上下限與滯回</summary>
    public CalibrationParameter UWDKUAMX { get; private set; } = null!;
    public CalibrationParameter UWDKUAMN { get; private set; } = null!;
    public CalibrationParameter UWDKOAMX { get; private set; } = null!;
    public CalibrationParameter UWDKOAMN { get; private set; } = null!;
    public CalibrationParameter WDKSLNHY { get; private set; } = null!;

    // =========================================================================
    // 03. 點火系統 (IGC2W / MDZW)
    // =========================================================================
    /// <summary>基準點火提前角 Map (X: nmot_w [1/min], Y: rl_w [%], W: Grad KW)</summary>
    public CalibrationParameter KFZW { get; private set; } = null!;

    /// <summary>最佳效率點火角 (MBT) Map (X: nmot_w [1/min], Y: rl_w [%], W: Grad KW)</summary>
    public CalibrationParameter KFZWOP { get; private set; } = null!;

    /// <summary>最晚點火角 / 燃燒極限 Map [30 x 20] (X: nmot_w [1/min], Y: rl_w [%], W: Grad KW)</summary>
    public CalibrationParameter KFZWMN { get; private set; } = null!;

    /// <summary>水溫點火修正權重 Map [12 x 6]</summary>
    public CalibrationParameter KFZWFNRLTM { get; private set; } = null!;

    // =========================================================================
    // 04. 噴油與含氧閉環 (InjSyG_FuInjPah / LR / LRA / ESUK)
    // =========================================================================
    /// <summary>噴油量轉換係數 (負荷 -> 脈寬 ms/%)</summary>
    public CalibrationParameter KRKTE { get; private set; } = null!;

    /// <summary>最小噴油脈寬 [ms]</summary>
    public CalibrationParameter TEMIN { get; private set; } = null!;

    /// <summary>噴油器無效時間 (電壓修正曲線 X: ub [V], W: ms)</summary>
    public CalibrationParameter TVUB { get; private set; } = null!;

    /// <summary>噴油量修正係數</summary>
    public CalibrationParameter FKKVS { get; private set; } = null!;

    /// <summary>O2 閉環控制 P 部分 Map</summary>
    public CalibrationParameter KFRP { get; private set; } = null!;

    /// <summary>O2 閉環控制振幅/P 比值 (I 部分相關) [10 x 10] (X: nmot_w, Y: rl_w)</summary>
    public CalibrationParameter KFRAP { get; private set; } = null!;

    /// <summary>O2 閉環催化器窗口偏移 Map</summary>
    public CalibrationParameter KFDLAV { get; private set; } = null!;

    /// <summary>O2 感測器訊號延遲 (飛行時間 + 響應時間)</summary>
    public CalibrationParameter TKRFLR { get; private set; } = null!;

    // =========================================================================
    // 05. 預留進階補償 (V1 預設 Bypass：冷啟動、暖機、油膜、零件保護、台架應用開關)
    // =========================================================================
    public CalibrationParameter KFFSTNS { get; private set; } = null!;
    public CalibrationParameter KFFWL { get; private set; } = null!;
    public CalibrationParameter WFRL { get; private set; } = null!;
    public CalibrationParameter KFLBTS { get; private set; } = null!;
    public CalibrationParameter CWAPPLIF { get; private set; } = null!;
    public CalibrationParameter FRKAP { get; private set; } = null!;
    public CalibrationParameter DZWAPP { get; private set; } = null!;
    public CalibrationParameter OLLSAPP { get; private set; } = null!;
    public CalibrationParameter LAMSOLAPP { get; private set; } = null!;

    public CalibrationData()
    {
        InitializeDefaults();
    }

    /// <summary>
    /// 載入外部解析完成的 DcmDocument，並將強型別屬性重新綁定至實際 DCM 參數；
    /// 若某參數在 DCM 中缺漏，則保留合理預設值並補入字典避免 NullReferenceException。
    /// </summary>
    public void LoadFromDocument(DcmDocument doc)
    {
        Document = doc ?? throw new ArgumentNullException(nameof(doc));
        BindAllKnownParameters();
    }

    private void InitializeDefaults()
    {
        Document = new DcmDocument();
        BindAllKnownParameters();
    }

    private void BindAllKnownParameters()
    {
        // --- 扭力與怠速 ---
        KFMDS = BindOrAdd("KFMDS", () => CreateDefaultMap("KFMDS",
            new double[] { 800, 1000, 1200, 1400, 1600, 1800, 2000, 2500, 3000, 4000, 5000, 6000 },
            new double[] { 0, 50, 100, 200, 500, 750 },
            10.5, "1/min", "hPa", "%", "MDVER"));

        KFMRES = BindOrAdd("KFMRES", () => CreateDefaultMap("KFMRES",
            new double[] { 1000, 1500, 1800, 2000, 3000, 4000 },
            new double[] { 10.15625, 20.0, 30.0, 40.0 },
            2.6, "1/min", "%", "%", "LLRMR", DcmBlockKind.Gruppenkennfeld));

        KFMRESK = BindOrAdd("KFMRESK", () => CreateDefaultMap("KFMRESK",
            new double[] { 1000, 1500, 1800, 2000, 3000, 4000 },
            new double[] { 10.15625, 20.0, 30.0, 40.0 },
            2.6, "1/min", "%", "%", "LLRMR", DcmBlockKind.Gruppenkennfeld));

        KFMRESNL = BindOrAdd("KFMRESNL", () => CreateDefaultMap("KFMRESNL",
            new double[] { 1000, 1500, 1800, 2000, 3000, 4000 },
            new double[] { 10.15625, 20.0, 30.0, 40.0 },
            2.4, "1/min", "%", "%", "LLRMR", DcmBlockKind.Gruppenkennfeld));

        KFTFNSOL = BindOrAdd("KFTFNSOL", () => CalibrationParameter.CreateMap2D("KFTFNSOL",
            new double[] { -800, -500, -200, 0 },
            new double[] { -20.04, 29.96, 89.96 },
            new double[,]
            {
                { 0.20, 0.30, 0.40, 0.50 },
                { 0.14, 0.19, 0.24, 0.29 },
                { 0.04, 0.065, 0.09, 0.115 }
            },
            "1/min", "deg C", "s", "LLRNS"));

        // 支援常見目標怠速曲線別名 (NLL / NSOL / KFNLL)
        NLL_Tmot = BindFirstOrAdd(new[] { "NLL", "NSOL", "NLLM", "KFNLL" }, () =>
            CalibrationParameter.CreateCurve1D("NLL",
                new double[] { -20, 0, 20, 40, 60, 80, 100 },
                new double[] { 2200, 2000, 1900, 1800, 1750, 1700, 1700 },
                "deg C", "1/min", "LLRNS"));

        PVDN = BindOrAdd("PVDN", () => CalibrationParameter.CreateCurve1D("PVDN",
            new double[] { -200, -150, -80, 80, 150, 200 },
            new double[] { 0.0148, 0.0094, 0.0043, 0.0043, 0.0191, 0.0223 },
            "1/min", "-", "LLRRM", DcmBlockKind.Gruppenkennlinie));

        PVLDN = BindOrAdd("PVLDN", () => CalibrationParameter.CreateCurve1D("PVLDN",
            new double[] { -200, -150, -80, 80, 150, 200 },
            new double[] { 0.0023, 0.0020, 0.0, 0.0012, 0.0156, 0.0230 },
            "1/min", "-", "LLRRM", DcmBlockKind.Gruppenkennlinie));

        DMLLRMXN = BindOrAdd("DMLLRMXN", () => CalibrationParameter.CreateCurve1D("DMLLRMXN",
            new double[] { 1000, 1500, 1800, 2000, 3000, 4000 },
            new double[] { 24.8, 14.8, 8.0, 5.1, 3.9, 0.0 },
            "1/min", "%", "LLRRM", DcmBlockKind.Gruppenkennlinie));

        DMLLRMNN = BindOrAdd("DMLLRMNN", () => CalibrationParameter.CreateCurve1D("DMLLRMNN",
            new double[] { 1000, 1500, 1800, 2000, 3000, 4000 },
            new double[] { -10.15, -12.1, -15.2, -20.1, -20.1, -20.1 },
            "1/min", "%", "LLRRM", DcmBlockKind.Gruppenkennlinie));

        DOLLSABGES = BindOrAdd("DOLLSABGES", () => CalibrationParameter.CreateScalar("DOLLSABGES", 20.0, "%", "FUELLS"));
        DOLLSABGE = BindOrAdd("DOLLSABGE", () => CalibrationParameter.CreateScalar("DOLLSABGE", 20.0, "%", "FUELLS"));
        OLLSSMX = BindOrAdd("OLLSSMX", () => CalibrationParameter.CreateScalar("OLLSSMX", 100.0, "%", "FUELLS"));
        OLLSSMN = BindOrAdd("OLLSSMN", () => CalibrationParameter.CreateScalar("OLLSSMN", 0.0, "%", "FUELLS"));
        OLLSSBGMXHY = BindOrAdd("OLLSSBGMXHY", () => CalibrationParameter.CreateScalar("OLLSSBGMXHY", 0.5, "%", "FUELLS"));
        OLLSSBGMNHY = BindOrAdd("OLLSSBGMNHY", () => CalibrationParameter.CreateScalar("OLLSSBGMNHY", 0.5, "%", "FUELLS"));

        // --- 空氣與充氣 ---
        KFMSWDKQ = BindOrAdd("KFMSWDKQ", () => CreateDefaultMap("KFMSWDKQ",
            new double[] { 0, 1, 2, 4, 8, 12, 20, 40, 60, 100 },
            new double[] { 0, 600, 1000, 1400, 1800, 2500, 4000, 6000 },
            0.3, "%DK", "1/min", "kg/h", "BGRLDK"));

        KFMSOLLS = BindOrAdd("KFMSOLLS", () => CreateDefaultMap("KFMSOLLS",
            new double[] { 0, 10, 15, 20, 25, 30, 35, 40, 50, 60, 70, 80, 90, 100 },
            new double[] { 0, 500, 1200, 1400, 1800, 2000, 2500, 3000, 4000, 5000, 6000, 7000 },
            1.5, "%", "1/min", "kg/h", "FUELLS"));

        UWDKUAMX = BindOrAdd("UWDKUAMX", () => CalibrationParameter.CreateScalar("UWDKUAMX", 0.75, "V", "GGDKG"));
        UWDKUAMN = BindOrAdd("UWDKUAMN", () => CalibrationParameter.CreateScalar("UWDKUAMN", 0.55, "V", "GGDKG"));
        UWDKOAMX = BindOrAdd("UWDKOAMX", () => CalibrationParameter.CreateScalar("UWDKOAMX", 4.10, "V", "GGDKG"));
        UWDKOAMN = BindOrAdd("UWDKOAMN", () => CalibrationParameter.CreateScalar("UWDKOAMN", 3.60, "V", "GGDKG"));
        WDKSLNHY = BindOrAdd("WDKSLNHY", () => CalibrationParameter.CreateScalar("WDKSLNHY", 0.30, "%DK", "LLRBB"));

        // --- 點火 ---
        KFZW = BindOrAdd("KFZW", () => CreateDefaultMap("KFZW",
            new double[] { 1000, 1600, 2000, 3000, 4000, 6000 },
            new double[] { 15, 25, 40, 60, 80, 100 },
            15.0, "1/min", "%", "Grad KW", "IGC2W", DcmBlockKind.Gruppenkennfeld));

        KFZWOP = BindOrAdd("KFZWOP", () => CreateDefaultMap("KFZWOP",
            new double[] { 1000, 1600, 2000, 3000, 4000, 6000 },
            new double[] { 15, 25, 40, 60, 80, 100 },
            22.0, "1/min", "%", "Grad KW", "MDZW", DcmBlockKind.Gruppenkennfeld));

        KFZWMN = BindOrAdd("KFZWMN", () => CreateDefaultMap("KFZWMN",
            new double[] { 1000, 1600, 2200, 3000, 4000, 6000 },
            new double[] { 9.75, 20.25, 30.0, 50.0, 80.0 },
            -7.5, "1/min", "%", "Grad KW", "IGC2W", DcmBlockKind.Gruppenkennfeld));

        KFZWFNRLTM = BindOrAdd("KFZWFNRLTM", () => CreateDefaultMap("KFZWFNRLTM",
            new double[] { 0, 1000, 1500, 2000, 2500, 3000 },
            new double[] { 20.25, 30.0, 35.25, 39.75, 60.0, 80.25 },
            0.0, "1/min", "%", "-", "IGC2W"));

        // --- 噴油與 O2 閉環 ---
        KRKTE = BindOrAdd("KRKTE", () => CalibrationParameter.CreateScalar("KRKTE", 0.085, "ms/%", "InjSyG_FuInjPah"));
        TEMIN = BindOrAdd("TEMIN", () => CalibrationParameter.CreateScalar("TEMIN", 1.0, "ms", "InjSyG_FuInjPah"));
        TVUB = BindOrAdd("TVUB", () => CalibrationParameter.CreateCurve1D("TVUB",
            new double[] { 8.0, 10.0, 12.0, 14.0, 16.0 },
            new double[] { 1.45, 1.05, 0.80, 0.62, 0.50 },
            "V", "ms", "InjSyG_FuInjPah"));

        FKKVS = BindOrAdd("FKKVS", () => CalibrationParameter.CreateScalar("FKKVS", 1.0, "-", "InjSyG_FuInjPah"));

        KFRP = BindOrAdd("KFRP", () => CreateDefaultMap("KFRP",
            new double[] { 1500, 1800, 2000, 3000, 4000, 6000 },
            new double[] { 24.75, 35.25, 50.25, 70.0 },
            0.03, "1/min", "%", "-", "LR", DcmBlockKind.Gruppenkennfeld));

        KFRAP = BindOrAdd("KFRAP", () => CreateDefaultMap("KFRAP",
            new double[] { 1500, 1800, 2000, 3000, 3500, 4000, 5000, 6000, 7000, 8000 },
            new double[] { 24.75, 30.0, 35.25, 39.75, 45.0, 50.25, 60.0, 69.75, 80.25, 90.0 },
            0.65, "1/min", "%", "-", "LR", DcmBlockKind.Gruppenkennfeld));

        KFDLAV = BindOrAdd("KFDLAV", () => CreateDefaultMap("KFDLAV",
            new double[] { 1500, 2000, 3000, 5000 },
            new double[] { 25.0, 50.0, 75.0 },
            0.0, "1/min", "%", "-", "LR"));

        TKRFLR = BindOrAdd("TKRFLR", () => CalibrationParameter.CreateScalar("TKRFLR", 0.18, "s", "LR"));

        // --- 預留進階補償與應用開關 ---
        KFFSTNS = BindOrAdd("KFFSTNS", () => CalibrationParameter.CreateScalar("KFFSTNS", 1.0, "-", "InjSyG_FuInjPah"));
        KFFWL = BindOrAdd("KFFWL", () => CalibrationParameter.CreateScalar("KFFWL", 1.0, "-", "InjSyG_FuInjPah"));
        WFRL = BindOrAdd("WFRL", () => CalibrationParameter.CreateCurve1D("WFRL",
            new double[] { 10.01, 15.0, 30.0, 40.01, 45.0, 49.99, 55.01, 60.0, 64.99, 70.01, 75.0, 79.99 },
            new double[] { 15.0, 30.0, 39.98, 50.02, 90.0, 120.0, 150.0, 180.0, 210.0, 240.0, 260.02, 279.98 },
            "%", "%", "ESUK"));
        KFLBTS = BindOrAdd("KFLBTS", () => CalibrationParameter.CreateScalar("KFLBTS", 0.85, "-", "LAMBTS"));

        CWAPPLIF = BindOrAdd("CWAPPLIF", () => CalibrationParameter.CreateScalar("CWAPPLIF", 0.0, "-", "ApplIf"));
        FRKAP = BindOrAdd("FRKAP", () => CalibrationParameter.CreateScalar("FRKAP", 1.0, "-", "ApplIf"));
        DZWAPP = BindOrAdd("DZWAPP", () => CalibrationParameter.CreateScalar("DZWAPP", 0.0, "Grad KW", "ApplIf"));
        OLLSAPP = BindOrAdd("OLLSAPP", () => CalibrationParameter.CreateScalar("OLLSAPP", 0.0, "%", "ApplIf"));
        LAMSOLAPP = BindOrAdd("LAMSOLAPP", () => CalibrationParameter.CreateScalar("LAMSOLAPP", 1.0, "-", "ApplIf"));
    }

    private CalibrationParameter BindOrAdd(string name, Func<CalibrationParameter> factory)
    {
        if (Document.Parameters.TryGetValue(name, out var existing))
            return existing;

        var created = factory();
        Document.AddOrReplace(created);
        return created;
    }

    private CalibrationParameter BindFirstOrAdd(IEnumerable<string> aliases, Func<CalibrationParameter> factory)
    {
        foreach (var alias in aliases)
        {
            if (Document.Parameters.TryGetValue(alias, out var existing))
                return existing;
        }

        var created = factory();
        Document.AddOrReplace(created);
        return created;
    }

    private static CalibrationParameter CreateDefaultMap(
        string name, double[] x, double[] y, double fillVal,
        string unitX, string unitY, string unitW, string function,
        DcmBlockKind kind = DcmBlockKind.Kennfeld)
    {
        var matrix = new double[y.Length, x.Length];
        for (int r = 0; r < y.Length; r++)
            for (int c = 0; c < x.Length; c++)
                matrix[r, c] = fillVal;

        return CalibrationParameter.CreateMap2D(name, x, y, matrix, unitX, unitY, unitW, function, kind);
    }
}
