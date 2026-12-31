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
    public int? DecimalPlacesOverride { get; set; }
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
    public int AutoFuelXTolModeIndex { get; set; } = 0; // 0=數值, 1=%
    public double TpsTol { get; set; } = 1.5;
    public int AutoFuelYTolModeIndex { get; set; } = 0; // 0=數值, 1=%
    public double PosDeadband { get; set; } = 0.0;
    public double NegDeadband { get; set; } = -1.5;
    public double HoldSec { get; set; } = 1.5;
    public double MaxErrPct { get; set; } = 25.0;
    public double Gain { get; set; } = 0.65;
    public double MaxStepPct { get; set; } = 5.0;

    public int AutoFuelSourceModeIndex { get; set; } = 0;
    public int AutoFuelWidebandUnitIndex { get; set; } = 0;
    public string AutoFuelErrorSourceChannel { get; set; } = "AFR_NTK_415";
    public int AutoFuelO2CalcModeIndex { get; set; } = 0;
    public double AutoFuelO2TargetRef { get; set; } = 1.000;
    public int AutoFuelTargetLambdaModeIndex { get; set; } = 0; // 0=即時訊號, 1=2D表
    public string AutoFuelTargetLambdaSignal { get; set; } = "lamsol";
    public string AutoFuelRpmChannel { get; set; } = string.Empty;
    public string AutoFuelLoadChannel { get; set; } = string.Empty;
    public string AutoFuelFuelCutChannel { get; set; } = string.Empty;
    public string AutoFuelTempChannel { get; set; } = string.Empty;
    public double AutoFuelMinTempC { get; set; } = 65.0;
    public string AutoFuelTargetRefChannel { get; set; } = string.Empty;
    public string AutoFuelCurrentCalcChannel { get; set; } = string.Empty;
    public string AutoFuelSecondaryYChannel { get; set; } = string.Empty;
    public string AutoFuelMapFuelOutputChannel { get; set; } = string.Empty;
    public string AutoFuelTpsFuelOutputChannel { get; set; } = string.Empty;
    public string AutoFuelBaroRefChannel { get; set; } = string.Empty;
    public string AutoFuelO2Channel { get; set; } = string.Empty;
    public string AutoFuelClosedLoopFlagChannel { get; set; } = string.Empty;

    // 4. 閉迴路溫度門檻參數
    public string O2TempParam { get; set; } = string.Empty;
    public double O2ForceTempC { get; set; } = 140.0;

    // 4.5 燃料/噴嘴變更修正設定
    public int KrkteModeIndex { get; set; } = 0;
    public int KrkteO2CalcModeIndex { get; set; } = 0;
    public double KrkteTargetAfr { get; set; } = 14.1;
    public double KrkteTargetO2Trim { get; set; } = 1.000;
    public double KrkteHoldTimeSec { get; set; } = 3.0;
    public string KrkteParamName { get; set; } = "KRKTE";
    public string KrkteRpmChannel { get; set; } = string.Empty;
    public string KrkteLoadChannel { get; set; } = string.Empty;
    public string KrkteO2TrimChannel { get; set; } = string.Empty;
    public string KrkteClosedLoopFlagChannel { get; set; } = string.Empty;

    // 5. 自動標定錄製存檔設定
    public bool EnableAutoLogSave { get; set; } = false;
    public double LogDurationSec { get; set; } = 3.0;
    public int LogFormatIndex { get; set; } = 0; // 0=MDF4, 1=MDF3
    public string LogFileNamePattern { get; set; } = "{Date}_{X}_{Y}";
    public string LogOutputDirectory { get; set; } = string.Empty;

    // 6. MAP 表格字體與欄寬聯動縮放設定
    public double MapGridFontSize { get; set; } = 12.0;
    public double MapGridColumnWidth { get; set; } = 68.0;

    // 7. 定速多點標定（動力計/坡度）設定
    public int SteadyModeIndex { get; set; } = 0;
    public int SteadySingleWeightRuleIndex { get; set; } = 0;
    public double SteadyLambda { get; set; } = 0.05;
    public double SteadyHoldSec { get; set; } = 2.0;
    public double SteadyXTol { get; set; } = 80.0;
    public int SteadyXTolModeIndex { get; set; } = 0; // 0=數值, 1=%
    public double SteadyYTol { get; set; } = 2.0;
    public int SteadyYTolModeIndex { get; set; } = 0; // 0=數值, 1=%
    public string SteadyTargetMapName { get; set; } = "KFRLSN";
    public string SteadyXChannel { get; set; } = string.Empty;
    public string SteadyYChannel { get; set; } = string.Empty;
    public int SteadyErrorSourceModeIndex { get; set; } = 0;
    public int SteadyWidebandUnitIndex { get; set; } = 0;
    public string SteadyErrorChannel { get; set; } = "AFR_NTK_415";
    public int SteadyO2CalcModeIndex { get; set; } = 0;
    public double SteadyO2TargetRef { get; set; } = 1.000;
    public double SteadyStoichAfr { get; set; } = 14.7;
    public int SteadyTargetLambdaModeIndex { get; set; } = 0;
    public string SteadyTargetLambdaSignal { get; set; } = "lamsol";
    public string SteadyTargetLambdaMap { get; set; } = "KFLBTS";
    public string SteadyFuelCutChannel { get; set; } = string.Empty;
    public string SteadyTempChannel { get; set; } = string.Empty;
    public double SteadyMinTempC { get; set; } = 65.0;
    public double SteadyMaxStepPct { get; set; } = 5.0;
    public double SteadyMaxTotalTrimPct { get; set; } = 25.0;
    public double SteadyTargetMinPct { get; set; } = -1.5;
    public double SteadyTargetMaxPct { get; set; } = 1.5;
    public string SteadyTargetRefChannel { get; set; } = string.Empty;
    public string SteadyCurrentCalcChannel { get; set; } = string.Empty;
    public string SteadySecondaryYChannel { get; set; } = string.Empty;
    public string SteadyMapFuelOutputChannel { get; set; } = string.Empty;
    public string SteadyTpsFuelOutputChannel { get; set; } = string.Empty;
    public string SteadyBaroRefChannel { get; set; } = string.Empty;
    public string SteadyO2Channel { get; set; } = string.Empty;
    public string SteadyClosedLoopFlagChannel { get; set; } = string.Empty;
    public bool EnableSameConditionLimit { get; set; } = true;
    public int MaxRecordsPerCondition { get; set; } = 1;
    public bool EnableMergeNearbyRecords { get; set; } = true;

    // 8. 介面版面展開與導覽列狀態
    public bool IsMonitorExpanded { get; set; } = false;
    public double? MonitorPanelExpandedHeight { get; set; }
    public double? MonitorPanelCollapsedHeight { get; set; }
    public int? MonitorColumns { get; set; }
    public int? MonitorRows { get; set; }
    public bool? EnableKpiFlagTint { get; set; }
    public bool? EnableMapLiveTrackingBox { get; set; }
    public bool? EnableMapErrorHeatmap { get; set; }
    public bool IsNavCollapsed { get; set; } = false;
    public double NavPanelWidth { get; set; } = 165.0;
    public string SelectedNavKey { get; set; } = "MAP / Scalar 標定";

    // 9. 定速取值設定（僅記錄目前選擇的清單名稱，清單本體獨立存於 SamplingLists\*.json）
    public string? SelectedSamplingListName { get; set; }
    public string SamplingXChannel { get; set; } = string.Empty;
    public string SamplingYChannel { get; set; } = string.Empty;
    public double SamplingXTol { get; set; } = 80.0;
    public int SamplingXTolModeIndex { get; set; } = 0;
    public double SamplingYTol { get; set; } = 2.0;
    public int SamplingYTolModeIndex { get; set; } = 0;
    public string SamplingTempChannel { get; set; } = string.Empty;
    public double SamplingMinTempC { get; set; } = 65.0;
    public string SamplingFuelCutChannel { get; set; } = string.Empty;
    public double SamplingReadySec { get; set; } = 2.0;
    public double SamplingRunSec { get; set; } = 3.0;
    public int SamplingMaxRepeatsPerCondition { get; set; } = 1;
    public int SamplingModeIndex { get; set; } = 0;
    public bool? EnableSamplingTempCheck { get; set; }
    public bool? EnableSamplingXCheck { get; set; }
    public bool? EnableSamplingYCheck { get; set; }
    public bool? EnableSamplingFuelCutCheck { get; set; }
    public int? SamplingFuelCutExpectedIndex { get; set; }
    public bool? EnableSamplingSpeedCheck { get; set; }
    public string SamplingSpeedChannel { get; set; } = string.Empty;
    public double? SamplingSpeedTol { get; set; }
    public int? SamplingSpeedTolModeIndex { get; set; }
    public bool? EnableSamplingCustomFlagCheck { get; set; }
    public string SamplingCustomFlagChannel { get; set; } = string.Empty;
    public int? SamplingCustomFlagExpectedIndex { get; set; }
    public bool? EnableSamplingCustomFlag2Check { get; set; }
    public string SamplingCustomFlag2Channel { get; set; } = string.Empty;
    public int? SamplingCustomFlag2ExpectedIndex { get; set; }
    public bool? EnableSamplingCustomNumericCheck { get; set; }
    public string SamplingCustomNumericChannel { get; set; } = string.Empty;
    public int? SamplingCustomNumericOpIndex { get; set; }
    public double? SamplingCustomNumericTarget { get; set; }
    public bool? EnableSamplingCustomNumeric2Check { get; set; }
    public string SamplingCustomNumeric2Channel { get; set; } = string.Empty;
    public int? SamplingCustomNumeric2OpIndex { get; set; }
    public double? SamplingCustomNumeric2Target { get; set; }

    // 9.1 通用動態穩定條件清單與獨立工況點座標（相容舊版 JSON）
    public List<Mse8EcuSimulator.Services.SamplingConditionProfile>? SamplingConditions { get; set; }
    public string? SamplingPointVarA { get; set; }
    public double? SamplingPointTolA { get; set; }
    public int? SamplingPointTolModeAIndex { get; set; }
    public string? SamplingPointVarB { get; set; }
    public double? SamplingPointTolB { get; set; }
    public int? SamplingPointTolModeBIndex { get; set; }
    public bool? EnableSamplingPointA { get; set; }
    public bool? EnableSamplingPointB { get; set; }
    public bool? EnableSamplingPointSpeed { get; set; }
    public string? SamplingPointVarSpeed { get; set; }
    public double? SamplingPointTolSpeed { get; set; }
    public int? SamplingPointTolModeSpeedIndex { get; set; }

    // 10. 輔助騎乘設定（相容舊版配置檔）
    public string? RideSpeedChannel { get; set; }
    public double? RideUpperTolKmh { get; set; }
    public double? RideLowerTolKmh { get; set; }
    public double? RideTimeTolSec { get; set; }
    public int? RideCountdownSec { get; set; }
    public int? RideDistanceUnitIndex { get; set; } // 0=km, 1=m
    public string? RideLastRouteFileName { get; set; }
    public string? RideLastTimeColumnName { get; set; }
    public string? RideLastSpeedColumnName { get; set; }

    // 10b. 輔助騎乘外觀與訊號取樣／平滑濾波設定（選填，相容舊版配置檔）
    public string? RidePanelBgColor { get; set; }
    public string? RideGridColor { get; set; }
    public double? RideGridWidth { get; set; }
    public string? RideTargetColor { get; set; }
    public double? RideTargetWidth { get; set; }
    public string? RideToleranceColor { get; set; }
    public double? RideToleranceWidth { get; set; }
    public string? RideTrailInColor { get; set; }
    public double? RideTrailInWidth { get; set; }
    public string? RideBaselineColor { get; set; }
    public double? RideBaselineWidth { get; set; }
    public string? RideOverviewFillColor { get; set; }
    public string? RideOverviewWindowColor { get; set; }
    public bool? RidePriorityPollEnabled { get; set; }
    public int? RidePriorityPollIntervalMs { get; set; }
    public int? RideSpeedFilterMode { get; set; }
    public int? RideSmaWindow { get; set; }
    public double? RideEmaAlpha { get; set; }
    public bool? RideApplyFilterToStats { get; set; }
}
