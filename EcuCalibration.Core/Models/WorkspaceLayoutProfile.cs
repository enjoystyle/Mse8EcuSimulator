using System.Collections.Generic;

namespace Mse8EcuSimulator.Models;

public sealed class KpiSlotProfile
{
    public string ChannelName { get; set; } = "__NONE__";
    public double? HighAlarmLimit { get; set; }
    public string HighAlarmColorTag { get; set; } = "#FEE2E2|#B91C1C";
    public double? HighWarnLimit { get; set; }
    public string HighWarnColorTag { get; set; } = "#FEF3C7|#B45309";
    public double? LowWarnLimit { get; set; }
    public string LowWarnColorTag { get; set; } = "#DBEAFE|#1D4ED8";
    public double? LowAlarmLimit { get; set; }
    public string LowAlarmColorTag { get; set; } = "#F3E8FF|#6D28D9";
}

public sealed class ChartChannelProfile
{
    public string ChannelName { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
    public int AxisGroupIndex { get; set; }
    public string YMinText { get; set; } = string.Empty;
    public string YMaxText { get; set; } = string.Empty;
}

public sealed class WorkspaceLayoutProfile
{
    public string ProfileName { get; set; } = "Default";

    // 1. 24 格 (8x3) KPI 卡片配置與警示上下限
    public List<KpiSlotProfile> KpiSlots { get; set; } = new();

    // 2. 右側示波器勾選通道與多 Y 軸範圍
    public List<ChartChannelProfile> ChartChannels { get; set; } = new();

    // 3. 自動基礎油量標定設定
    public string TargetFuelMap { get; set; } = "KFRLSN";
    public string TargetLambdaMap { get; set; } = "KFLBTS";
    public string AfrChannel { get; set; } = "AFR_NTK_415";
    public double StoichAfr { get; set; } = 14.7;
    public double RpmTol { get; set; } = 100.0;
    public double TpsTol { get; set; } = 1.5;
    public double PosDeadband { get; set; } = 0.0;
    public double NegDeadband { get; set; } = -1.5;
    public double HoldSec { get; set; } = 1.5;
    public double MaxErrPct { get; set; } = 25.0;
    public double Gain { get; set; } = 0.65;
    public double MaxStepPct { get; set; } = 5.0;

    // 4. 閉迴路溫度門檻參數
    public string O2TempParam { get; set; } = "FlMA_tLowrThdEngT_C";
    public double O2ForceTempC { get; set; } = 140.0;

    // 5. 自動標定錄製存檔設定
    public bool EnableAutoLogSave { get; set; } = false;
    public double LogDurationSec { get; set; } = 3.0;
    public int LogFormatIndex { get; set; } = 0; // 0=MDF4, 1=MDF3
    public string LogFileNamePattern { get; set; } = "{Date}_{X}_{Y}";
    public string LogOutputDirectory { get; set; } = string.Empty;

    // 6. MAP 表格字體與欄寬聯動縮放設定
    public double MapGridFontSize { get; set; } = 12.0;
    public double MapGridColumnWidth { get; set; } = 68.0;
}
