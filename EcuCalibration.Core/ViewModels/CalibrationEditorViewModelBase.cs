using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Mse8EcuSimulator.Helpers;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Parsers;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.ViewModels;

public sealed record ParameterListItem(string Name, string ChineseName, string DisplayText);

public enum StatusLogLevel { Info, Warning, Error }

public sealed record StatusLogEntry(string Timestamp, string Message, StatusLogLevel Level)
{
    public string LevelLabel => Level switch
    {
        StatusLogLevel.Error => "錯誤",
        StatusLogLevel.Warning => "警告",
        _ => "一般"
    };
    public string LevelBadgeBg => Level switch
    {
        StatusLogLevel.Error => "#FEE2E2",
        StatusLogLevel.Warning => "#FEF3C7",
        _ => "#E2E8F0"
    };
    public string LevelBadgeFg => Level switch
    {
        StatusLogLevel.Error => "#B91C1C",
        StatusLogLevel.Warning => "#B45309",
        _ => "#334155"
    };
    public string FormattedLine => $"[{Timestamp}] [{LevelLabel}] {Message}";
}

/// <summary>
/// 共用標定工作區 ViewModel 基底：封裝 DCM/A2L 載入、參數表格編輯、Diff、Undo/Redo、
/// 自動基礎油量標定、KRKTE 噴嘴輔助、DAQ 紀錄器、8×3 KPI 看板與工作區配置檔。
/// 由 IncaTuningAssistant (WorkstationViewModel) 與 Mse8VirtualSimulator (SimulatorViewModel) 各自繼承擴充。
/// </summary>
public abstract partial class CalibrationEditorViewModelBase : ObservableObject, IDisposable
{
    protected readonly CalibrationData _calibration;
    protected ICalibrationTarget _target;
    protected readonly List<ParameterListItem> _allParameters = new();
    protected List<A2lMeasureEntry> _allA2lMeasurements = new();
    protected CalibrationLimitsInfo? _currentLimits;
    protected string _baseAppTitle = "ECU Calibration Suite";
    protected double? _savedOriginalO2TempThreshold;
    private int _autoTuneUiCounter;
    private System.Threading.CancellationTokenSource? _paramLoadDebounceCts;

    private static readonly string CustomChannelsFilePath =
        Path.Combine(AppContext.BaseDirectory, "inca_watch_channels.json");

    private sealed record SavedCustomChannel(string Name, string DeviceName, string Unit, string? Description = null);

    public event Action<SimulationSnapshot>? ChartPointReceived;
    public event Action? ChartCleared;
    public event Action<string>? MapDataUpdated;

    protected void RaiseChartPointReceived(SimulationSnapshot snap) => ChartPointReceived?.Invoke(snap);
    protected void RaiseChartCleared() => ChartCleared?.Invoke();
    protected void RaiseMapDataUpdated(string paramName) => MapDataUpdated?.Invoke(paramName);

    // =========================================================================
    // 系統狀態與視窗標題
    // =========================================================================
    private const int MaxStatusHistoryCount = 30;
    private DateTime _lastStatusLogUtc = DateTime.MinValue;
    public ObservableCollection<StatusLogEntry> StatusHistory { get; } = new();
    public string StatusHistoryButtonText => $"▲ 紀錄 ({StatusHistory.Count})";

    partial void OnStatusMessageChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        string msg = value.Trim();

        StatusLogLevel level = StatusLogLevel.Info;
        if (msg.Contains("失敗") || msg.Contains("例外") || msg.Contains("錯誤") ||
            msg.Contains("❌") || msg.Contains("無法") || msg.Contains("異常") || msg.Contains("逾時"))
        {
            level = StatusLogLevel.Error;
        }
        else if (msg.Contains("⚠️") || msg.Contains("警告") || msg.Contains("唯讀") ||
                 msg.Contains("禁止") || msg.Contains("暫停") || msg.Contains("尚未") ||
                 msg.Contains("請先") || msg.Contains("中止") || msg.Contains("斷線") || msg.Contains("找不到"))
        {
            level = StatusLogLevel.Warning;
        }

        void Append()
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (StatusHistory.Count > 0 &&
                string.Equals(StatusHistory[0].Message, msg, StringComparison.Ordinal) &&
                (nowUtc - _lastStatusLogUtc).TotalSeconds < 1.0)
            {
                return;
            }

            _lastStatusLogUtc = nowUtc;
            StatusHistory.Insert(0, new StatusLogEntry(DateTime.Now.ToString("HH:mm:ss"), msg, level));
            while (StatusHistory.Count > MaxStatusHistoryCount)
                StatusHistory.RemoveAt(StatusHistory.Count - 1);
            OnPropertyChanged(nameof(StatusHistoryButtonText));
        }

        var app = Application.Current;
        if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
            app.Dispatcher.BeginInvoke(Append);
        else
            Append();
    }

    [RelayCommand]
    private void CopyAllStatusHistory()
    {
        if (StatusHistory.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, StatusHistory.Select(x => x.FormattedLine)));
        }
        catch { }
    }

    [ObservableProperty] private string _appWindowTitle = "ECU Calibration Suite";
    [ObservableProperty] private string _activeModeBadge = string.Empty;
    [ObservableProperty] private string _statusMessage = "就緒";
    [ObservableProperty] private string _loadedFileName = "內建預設參數";

    // =========================================================================
    // 即時監控數值顯示 (KPI)
    // =========================================================================
    [ObservableProperty] private string _simTimeText = "0.00 s";
    [ObservableProperty] private string _rpmText = "1700 rpm";
    [ObservableProperty] private string _targetRpmText = "1700 rpm";
    [ObservableProperty] private string _iscText = "28.0 % (45 步)";
    [ObservableProperty] private string _ignitionText = "12.0° (η=80%)";
    [ObservableProperty] private string _loadText = "22.0 % (3.2 kg/h)";
    [ObservableProperty] private string _injPulseText = "2.50 ms";
    [ObservableProperty] private string _o2Text = "0.45 V | fr=1.000";
    [ObservableProperty] private string _torqueText = "mi=10.5% | md=10.5%";
    [ObservableProperty] private bool _isIdleFlag = true;
    [ObservableProperty] private bool _isO2LoopFlag = true;
    [ObservableProperty] private string _tempAndSpeedText = "90.0°C | 0 km/h (N)";
    [ObservableProperty] private string _enrichmentText = "fstns=1.00 | fwl=1.00 | λ_sol=1.00";
    [ObservableProperty] private string _transientAndProtectText = "油膜 rkukg=0.0% | 爆震退角=0.0° | IAT退角=0.0°";
    [ObservableProperty] private string _stateFlagsText = "[運行 B_stend] [怠速 B_ll] [過露點] [O2閉環 b_lr]";

    // =========================================================================
    // 標定參數編輯器 (透過 ICalibrationTarget 讀寫)
    // =========================================================================
    [ObservableProperty] private string _parameterSearchText = string.Empty;
    [ObservableProperty] private ParameterListItem? _selectedParameterItem;
    [ObservableProperty] private string? _selectedParameterName;
    [ObservableProperty] private string _selectedParameterInfo = "請從左側清單選擇參數";
    [ObservableProperty] private string _selectedParameterChineseName = string.Empty;
    [ObservableProperty] private string _selectedParameterFormula = string.Empty;
    [ObservableProperty] private bool _isSelectedScalar;
    [ObservableProperty] private string _selectedScalarText = "0";
    [ObservableProperty] private string _selectedParameterRangeText = string.Empty;
    [ObservableProperty] private DataView? _selectedTableView;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCalibrationReadOnly))]
    private bool _canEditCalibration = true;

    public bool IsCalibrationReadOnly => !CanEditCalibration;

    protected bool EnsureCanEditCalibration()
    {
        if (CanEditCalibration) return true;
        StatusMessage = "🔒 目前 INCA 位於 Reference Page (RP 唯讀)，禁止修改！請先點擊上方「RP」切換至 WP。";
        return false;
    }
    [ObservableProperty] private double _mapGridFontSize = 12.0;
    [ObservableProperty] private double _mapGridColumnWidth = 68.0;

    [RelayCommand]
    private void ZoomInMapGrid()
    {
        if (MapGridFontSize >= 20.0) return;
        MapGridFontSize += 1.0;
        MapGridColumnWidth = Math.Round(MapGridFontSize * 5.6);
    }

    [RelayCommand]
    private void ZoomOutMapGrid()
    {
        if (MapGridFontSize <= 9.0) return;
        MapGridFontSize -= 1.0;
        MapGridColumnWidth = Math.Round(MapGridFontSize * 5.6);
    }

    [RelayCommand]
    private void ResetMapGridZoom()
    {
        MapGridFontSize = 12.0;
        MapGridColumnWidth = 68.0;
    }

    public ObservableCollection<ParameterListItem> FilteredParameters { get; } = new();

    // =========================================================================
    // 共用核心服務
    // =========================================================================
    public DaqRecorderService DaqRecorder { get; } = new();
    public CalibrationDiffService DiffService { get; } = new();
    public AutoTuneAnalyzer AutoTune { get; } = new();
    public MapAutoCalibrator AutoCalibrator { get; } = new();
    public KrkteAdvisorService KrkteAdvisor { get; } = new();
    public BilinearLeastSquaresCalibrator SteadyCalibrator { get; } = new();
    public ObservableCollection<SteadyPointRecord> SteadyRecords => SteadyCalibrator.Records;
    public CalibrationUndoRedoService UndoRedo { get; } = new();

    // =========================================================================
    // 示波器 / 8×3 看板 / DAQ 清單
    // =========================================================================
    [ObservableProperty] private bool _isScopeChartEnabled = false;
    public string ScopeToggleLabel => IsScopeChartEnabled ? "📈 波形圖：開啟中" : "⏸ 波形圖：已關閉 (省資源)";

    partial void OnIsScopeChartEnabledChanged(bool value) => OnPropertyChanged(nameof(ScopeToggleLabel));

    [RelayCommand]
    private void ToggleScopeChart() => IsScopeChartEnabled = !IsScopeChartEnabled;

    public ObservableCollection<DaqChannelItem> DaqChannels { get; } = new();
    public ObservableCollection<DaqChannelItem> FilteredDaqChannels { get; } = new();
    [ObservableProperty] private ObservableCollection<DaqChannelItem> _kpiChannelOptions = new();
    public ObservableCollection<KpiSlotViewModel> KpiSlots { get; } = new();
    public ObservableCollection<KpiSlotViewModel> KpiSlotsRow1 { get; } = new();
    public ObservableCollection<KpiSlotViewModel> KpiSlotsRows2And3 { get; } = new();

    partial void OnKpiChannelOptionsChanged(ObservableCollection<DaqChannelItem> value)
    {
        var list = value.ToList();
        foreach (var slot in KpiSlots)
            slot.SetOptionsFast(list);
    }

    public ObservableCollection<CalibrationDiffEntry> DiffEntries { get; } = new();
    public ObservableCollection<A2lMeasureEntry> FilteredA2lMeasurements { get; } = new();
    [ObservableProperty] private string _loadedA2lFileName = "尚未載入 .A2L 清單";
    [ObservableProperty] private string _newIncaChannelName = string.Empty;

    [ObservableProperty] private bool _isDaqRecording = true;
    [ObservableProperty] private string _daqStatusText = "已錄製 0 筆樣本";
    [ObservableProperty] private string _watchFilterText = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCalibrationMapDirty))]
    [NotifyPropertyChangedFor(nameof(NavMapLabel))]
    [NotifyPropertyChangedFor(nameof(NavDiffLabel))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private int _modifiedCellCount;

    public bool IsCalibrationMapDirty => ModifiedCellCount > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavAutoFuelLabel))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private bool _isAutoFuelDirty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavSteadyLabel))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private bool _isSteadyDirty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private bool _isLayoutConfigDirty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavSamplingLabel))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private bool _isSamplingDirty;

    public bool HasUnsavedChanges => IsCalibrationMapDirty || IsAutoFuelDirty || IsSteadyDirty || IsSamplingDirty || IsLayoutConfigDirty;
    public string NavMapLabel => IsCalibrationMapDirty ? "MAP / Scalar 標定 *" : "MAP / Scalar 標定";
    public string NavDiffLabel => IsCalibrationMapDirty ? "Diff 版本比對 *" : "Diff 版本比對";
    public string NavAutoFuelLabel => IsAutoFuelDirty ? "自動基礎油量標定 *" : "自動基礎油量標定";
    public string NavSteadyLabel => IsSteadyDirty ? "定速多點標定 *" : "定速多點標定";
    public string NavSamplingLabel => IsSamplingDirty ? "定速取值 *" : "定速取值";

    public event Action? LayoutResetRequested;
    private bool _isLoadingProfile;

    public void MarkLayoutDirty()
    {
        if (!_isLoadingProfile && !_isInitializingMonitorGrid)
            IsLayoutConfigDirty = true;
    }

    public string GetUnsavedChangesSummary()
    {
        var parts = new List<string>(5);
        if (IsCalibrationMapDirty) parts.Add("MAP / Scalar 標定變更");
        if (IsAutoFuelDirty) parts.Add("自動基礎油量標定紀錄");
        if (IsSteadyDirty) parts.Add("定速多點標定變更");
        if (IsSamplingDirty) parts.Add("定速取值紀錄");
        if (IsLayoutConfigDirty) parts.Add("版面配置變更");
        return string.Join("、", parts);
    }

    [RelayCommand]
    private void ResetWorkspaceLayout()
    {
        var result = MessageBox.Show(
            "確定要將版面配置重設回預設值嗎？\n（將恢復 8×3 監控格、預設高度與導覽寬度，以及各項顯示開關；不會斷開 INCA 連線或清除已記錄的標定點位）",
            "重置版面配置",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes) return;

        _isInitializingMonitorGrid = true;
        try
        {
            MonitorColumns = 8;
            MonitorRows = 3;
            MonitorPanelExpandedHeight = 192.0;
            MonitorPanelCollapsedHeight = 64.0;
            IsMonitorExpanded = false;
            NavPanelWidth = 165.0;
            IsNavCollapsed = false;
            EnableKpiFlagTint = true;
            EnableMapLiveTrackingBox = true;
            EnableMapErrorHeatmap = true;
            MapGridFontSize = 12.0;
            MapGridColumnWidth = 68.0;
        }
        finally
        {
            _isInitializingMonitorGrid = false;
        }

        RebuildMonitorRowCollections();
        LayoutResetRequested?.Invoke();
        MarkLayoutDirty();
        StatusMessage = "已重置版面配置為預設值（8×3、預設比例與顯示開關；連線與標定資料未受影響）";
    }
    [ObservableProperty] private int _dirtyVersion;
    [ObservableProperty] private DataView? _autoTuneTableView;
    [ObservableProperty] private string _autoTuneSummaryText = "穩態樣本數：0（需熱車 >= 65°C 且 O2 閉環穩定運行）";
    [ObservableProperty] private bool _useExternalAfrMode;
    [ObservableProperty] private string _externalAfrChannelName = "AFR_NTK_415";
    [ObservableProperty] private double _targetAfr = 14.7;

    // =========================================================================
    // 自動基礎油量標定 / KRKTE 噴嘴輔助
    // =========================================================================
    [ObservableProperty] private bool _autoFuelEnableLogSave;
    [ObservableProperty] private double _autoFuelLogDurationSec = 3.0;
    [ObservableProperty] private int _autoFuelLogFormatIndex = 0; // 0=MDF4 (.mf4), 1=MDF3 (.dat)
    [ObservableProperty] private string _autoFuelLogPattern = "{Date}_{X}_{Y}";
    [ObservableProperty] private string _autoFuelLogFolder =
        Path.Combine(AppContext.BaseDirectory, "AutoCalLogs");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKrkteO2Mode))]
    private int _krkteModeIndex = 0;
    public bool IsKrkteO2Mode => KrkteModeIndex == 1;
    [ObservableProperty] private int _krkteO2CalcModeIndex = 0;
    [ObservableProperty] private double _krkteTargetAfr = 14.1;
    [ObservableProperty] private double _krkteTargetO2Trim = 1.000;
    [ObservableProperty] private double _krkteHoldTimeSec = 3.0;
    [ObservableProperty] private string _krkteParamName = "KRKTE";
    [ObservableProperty] private double _currentKrkteValue;
    [ObservableProperty] private string _currentKrkteDisplay = "—";
    [ObservableProperty] private bool _isKrkteNonScalar;
    [ObservableProperty] private string _krkteRpmChannel = string.Empty;
    [ObservableProperty] private string _krkteLoadChannel = string.Empty;
    [ObservableProperty] private string _krkteO2TrimChannel = string.Empty;
    [ObservableProperty] private string _krkteClosedLoopFlagChannel = string.Empty;
    [ObservableProperty] private string _suggestedKrkteDisplay = "—";
    [ObservableProperty] private string _averageKrkteDisplay = "—";
    [ObservableProperty] private string _krkteAdvisorStatus = "待命中：設定目標與穩定時間後按「開始 / 暫停採樣」";
    [ObservableProperty] private bool _isKrkteSampling;

    [ObservableProperty] private bool _isAutoFuelCalRunning;
    [ObservableProperty] private string _autoFuelStatusBanner = "待命中";
    [ObservableProperty] private string _autoFuelTargetMapName = "KFRLSN";
    [ObservableProperty] private string _autoFuelLambdaMapName = "KFLBTS";
    [ObservableProperty] private string _autoFuelAfrChannelName = "AFR_NTK_415";
    [ObservableProperty] private string _autoFuelErrorSourceChannel = "AFR_NTK_415";
    [ObservableProperty] private int _autoFuelO2CalcModeIndex = 0;
    [ObservableProperty] private double _autoFuelO2TargetRef = 1.000;
    [ObservableProperty] private string _autoFuelRpmChannel = string.Empty;
    [ObservableProperty] private string _autoFuelLoadChannel = string.Empty;
    [ObservableProperty] private string _autoFuelFuelCutChannel = string.Empty;
    [ObservableProperty] private string _autoFuelTempChannel = string.Empty;
    [ObservableProperty] private double _autoFuelMinTempC = 65.0;
    [ObservableProperty] private string _autoFuelTargetRefChannel = string.Empty;
    [ObservableProperty] private string _autoFuelCurrentCalcChannel = string.Empty;
    [ObservableProperty] private string _autoFuelSecondaryYChannel = string.Empty;
    [ObservableProperty] private string _autoFuelMapFuelOutputChannel = string.Empty;
    [ObservableProperty] private string _autoFuelTpsFuelOutputChannel = string.Empty;
    [ObservableProperty] private string _autoFuelBaroRefChannel = string.Empty;
    [ObservableProperty] private string _autoFuelO2Channel = string.Empty;
    [ObservableProperty] private string _autoFuelClosedLoopFlagChannel = string.Empty;
    [ObservableProperty] private string _autoFuelActiveSourceText = string.Empty;
    [ObservableProperty] private SteadyPointRecord? _selectedAutoFuelRecord;
    public ObservableCollection<SteadyPointRecord> AutoFuelRecords { get; } = new();
    [ObservableProperty] private string _autoFuelDualTableDiffDisplay = string.Empty;
    [ObservableProperty] private bool _isAutoFuelDualTableDiffExceeded;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelLiveLambdaMode))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelTableLambdaMode))]
    private int _autoFuelTargetLambdaModeIndex = 0;
    public bool IsAutoFuelLiveLambdaMode => AutoFuelTargetLambdaModeIndex == 0;
    public bool IsAutoFuelTableLambdaMode => AutoFuelTargetLambdaModeIndex == 1;
    [ObservableProperty] private string _autoFuelTargetLambdaSignalName = "lamsol";
    [ObservableProperty] private double _autoFuelStoichAfr = 14.7;
    [ObservableProperty] private double _autoFuelRpmTol = 100.0;
    [ObservableProperty] private int _autoFuelXTolModeIndex = 0; // 0=數值, 1=%
    [ObservableProperty] private double _autoFuelTpsTol = 1.5;
    [ObservableProperty] private int _autoFuelYTolModeIndex = 0; // 0=數值, 1=%
    [ObservableProperty] private string _autoFuelXUnitHint = string.Empty;
    [ObservableProperty] private string _autoFuelYUnitHint = string.Empty;
    [ObservableProperty] private double _autoFuelHoldSec = 1.5;
    [ObservableProperty] private double _autoFuelPosDeadbandPct = 0.0;
    [ObservableProperty] private double _autoFuelNegDeadbandPct = -1.5;
    [ObservableProperty] private double _autoFuelMaxErrPct = 25.0;
    [ObservableProperty] private double _autoFuelGain = 0.65;
    [ObservableProperty] private double _autoFuelMaxStepPct = 5.0;
    [ObservableProperty] private string _autoFuelLiveReadout = "目標 AFR: 14.70 | 實測 AFR: - | 誤差: -";
    [ObservableProperty] private string _autoFuelProgressText = "進度：0 / 0 格已達標";
    [ObservableProperty] private DataView? _autoFuelMapView;
    [ObservableProperty] private int _autoFuelVisualVersion;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelAfrMode))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelO2Mode))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelVarAlignMode))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelHybridMode))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelSingleSourceChannelVisible))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelTargetLambdaVisible))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelStoichVisible))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelO2ForceOpenLoopWarningVisible))]
    [NotifyPropertyChangedFor(nameof(AutoFuelO2ForceOpenLoopWarningText))]
    [NotifyPropertyChangedFor(nameof(AutoFuelSettingsSummary))]
    private int _autoFuelSourceModeIndex = 0;
    public bool IsAutoFuelAfrMode => AutoFuelSourceModeIndex == 0 || AutoFuelSourceModeIndex == 3;
    public bool IsAutoFuelO2Mode => AutoFuelSourceModeIndex == 1 || AutoFuelSourceModeIndex == 3;
    public bool IsAutoFuelVarAlignMode => AutoFuelSourceModeIndex == 2;
    public bool IsAutoFuelHybridMode => AutoFuelSourceModeIndex == 3;
    public bool IsAutoFuelSingleSourceChannelVisible => AutoFuelSourceModeIndex == 0 || AutoFuelSourceModeIndex == 1;
    public bool IsAutoFuelTargetLambdaVisible => AutoFuelSourceModeIndex == 0 || AutoFuelSourceModeIndex == 3;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelStoichVisible))]
    [NotifyPropertyChangedFor(nameof(AutoFuelSettingsSummary))]
    private int _autoFuelWidebandUnitIndex = 0; // 0=AFR, 1=Lambda
    public bool IsAutoFuelStoichVisible => (AutoFuelSourceModeIndex == 0 || AutoFuelSourceModeIndex == 3) && AutoFuelWidebandUnitIndex == 0;
    public bool IsAutoFuelO2ForceOpenLoopWarningVisible => (AutoFuelSourceModeIndex == 1 || AutoFuelSourceModeIndex == 3) && EnableO2TempOverride;
    public string AutoFuelO2ForceOpenLoopWarningText => AutoFuelSourceModeIndex == 3
        ? "⚠️ 強制開迴路啟用中，將僅使用外部 AFR"
        : "⚠️ 目前強制開迴路啟用中，O2 修正將無作用";
    [ObservableProperty] private string _o2ClosedLoopTempParam = string.Empty;
    [ObservableProperty] private string _o2TempCurrentValueDisplay = "—";
    [ObservableProperty] private double _o2ForceOpenLoopTempC = 140.0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteadyO2ForceOpenLoopWarningVisible))]
    [NotifyPropertyChangedFor(nameof(SteadyO2ForceOpenLoopWarningText))]
    [NotifyPropertyChangedFor(nameof(IsAutoFuelO2ForceOpenLoopWarningVisible))]
    [NotifyPropertyChangedFor(nameof(AutoFuelO2ForceOpenLoopWarningText))]
    private bool _enableO2TempOverride = false;
    [ObservableProperty] private bool _isEcuO2ClosedLoopEnabled = true;

    partial void OnKrkteO2CalcModeIndexChanged(int value)
    {
        KrkteTargetO2Trim = value == 1 ? 0.0 : 1.000;
    }

    partial void OnKrkteParamNameChanged(string value) => RefreshCurrentKrkteReadout();

    partial void OnO2ClosedLoopTempParamChanged(string value) => RefreshO2TempThresholdReadout();

    partial void OnAutoFuelO2CalcModeIndexChanged(int value)
    {
        AutoFuelO2TargetRef = value == 1 ? 0.0 : 1.000;
    }

    partial void OnAutoFuelErrorSourceChannelChanged(string value)
    {
        if (AutoFuelSourceModeIndex == 0 && !string.IsNullOrWhiteSpace(value))
            AutoFuelAfrChannelName = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonitorExpandButtonText))]
    private bool _isMonitorExpanded = false;
    public string MonitorExpandButtonText => IsMonitorExpanded ? "▲ 收合精簡" : "▼ 展開全部";
    [ObservableProperty] private double _monitorPanelExpandedHeight = 192.0;
    [ObservableProperty] private double _monitorPanelCollapsedHeight = 64.0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonitorGridLabel))]
    private int _monitorColumns = 8;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonitorGridLabel))]
    [NotifyPropertyChangedFor(nameof(MonitorExtraRows))]
    private int _monitorRows = 3;
    public string MonitorGridLabel => $"{MonitorColumns}×{MonitorRows}";
    public int MonitorExtraRows => Math.Max(0, MonitorRows - 1);
    public int[] MonitorColumnOptions { get; } = { 2, 3, 4, 5, 6, 7, 8, 9, 10 };
    public int[] MonitorRowOptions { get; } = { 1, 2, 3, 4, 5, 6 };
    [ObservableProperty] private double _kpiTitleFontSize = 11.5;

    private bool _isInitializingMonitorGrid;

    partial void OnMonitorColumnsChanged(int value)
    {
        if (value < 2) { MonitorColumns = 2; return; }
        if (value > 10) { MonitorColumns = 10; return; }
        if (!_isInitializingMonitorGrid)
        {
            RebuildMonitorRowCollections();
            MarkLayoutDirty();
        }
    }

    partial void OnMonitorRowsChanged(int value)
    {
        if (value < 1) { MonitorRows = 1; return; }
        if (value > 6) { MonitorRows = 6; return; }
        if (!_isInitializingMonitorGrid)
        {
            RebuildMonitorRowCollections();
            MarkLayoutDirty();
        }
    }

    protected void EnsureKpiSlotCapacity(int minCount)
    {
        while (KpiSlots.Count < minCount)
        {
            var slot = new KpiSlotViewModel(KpiSlotViewModel.NoneChannelId, "#1565C0", KpiChannelOptions,
                name => DaqChannels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                        ?? KpiChannelOptions.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                EnableFlagTint = EnableKpiFlagTint
            };
            KpiSlots.Add(slot);
        }
    }

    [ObservableProperty] private bool _enableKpiFlagTint = true;
    [ObservableProperty] private bool _enableMapLiveTrackingBox = true;
    [ObservableProperty] private bool _enableMapErrorHeatmap = true;

    public int SteadyLiveHitRow { get; private set; } = -1;
    public int SteadyLiveHitCol { get; private set; } = -1;
    public bool IsSteadyLiveTrackingVisible =>
        EnableMapLiveTrackingBox && IsOnlineTargetConnected && SteadyLiveHitRow >= 0 && SteadyLiveHitCol >= 0;

    partial void OnEnableKpiFlagTintChanged(bool value)
    {
        foreach (var slot in KpiSlots)
        {
            slot.EnableFlagTint = value;
            slot.Refresh();
        }
        MarkLayoutDirty();
    }

    partial void OnEnableMapLiveTrackingBoxChanged(bool value)
    {
        SteadyPreviewVisualVersion++;
        MarkLayoutDirty();
    }

    partial void OnEnableMapErrorHeatmapChanged(bool value)
    {
        SteadyPreviewVisualVersion++;
        MarkLayoutDirty();
    }

    public void UpdateSteadyLiveHitCell(int row, int col)
    {
        if (SteadyLiveHitRow == row && SteadyLiveHitCol == col)
            return;
        SteadyLiveHitRow = row;
        SteadyLiveHitCol = col;
        SteadyPreviewVisualVersion++;
    }

    public void ClearSteadyLiveHitCell() => UpdateSteadyLiveHitCell(-1, -1);

    protected void RebuildMonitorRowCollections()
    {
        int cols = Math.Clamp(MonitorColumns, 2, 10);
        int rows = Math.Clamp(MonitorRows, 1, 6);
        int needed = Math.Max(24, cols * rows);
        EnsureKpiSlotCapacity(needed);

        KpiSlotsRow1.Clear();
        KpiSlotsRows2And3.Clear();
        int visibleTotal = cols * rows;
        for (int i = 0; i < visibleTotal && i < KpiSlots.Count; i++)
        {
            if (i < cols)
                KpiSlotsRow1.Add(KpiSlots[i]);
            else
                KpiSlotsRows2And3.Add(KpiSlots[i]);
        }
    }
    [ObservableProperty] private double _kpiValueFontSize = 19.0;
    [ObservableProperty] private double _kpiUnitFontSize = 12.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavToggleButtonText))]
    private bool _isNavCollapsed = false;
    public string NavToggleButtonText => IsNavCollapsed ? "▶" : "◀ 收合";
    [ObservableProperty] private double _navPanelWidth = 165.0;

    public string AutoFuelSettingsSummary
    {
        get
        {
            string mode = AutoFuelSourceModeIndex switch
            {
                0 => AutoFuelWidebandUnitIndex == 1 ? "外部 λ" : "外部 AFR",
                1 => "內部 O2",
                2 => "目標對齊",
                3 => "混合",
                _ => "—"
            };
            return $"模式：{mode}｜目標：{AutoFuelTargetMapName}｜X：{AutoFuelRpmChannel}｜Y：{AutoFuelLoadChannel}";
        }
    }

    public string SteadySettingsSummary
    {
        get
        {
            string mode = SteadyErrorSourceModeIndex switch
            {
                0 => SteadyWidebandUnitIndex == 1 ? "外部 λ" : "外部 AFR",
                1 => "內部 O2",
                2 => "目標對齊",
                3 => "混合",
                _ => "—"
            };
            return $"模式：{mode}｜目標：{SteadyTargetMapName}｜X：{SteadyXChannel}｜Y：{SteadyYChannel}";
        }
    }

    private static readonly string[] NavKeys =
    {
        "MAP / Scalar 標定",
        "Diff 版本比對",
        "燃油/噴射變更修正",
        "自動基礎油量標定",
        "定速多點標定",
        "定速取值",
        "輔助騎乘"
    };

    // =========================================================================
    // 輔助騎乘（HORIBA CRSD-7000 路線輔助模式 + 自由計量模式）
    // =========================================================================
    public DrivingAidEngine RideEngine { get; } = new();
    public DrivingAidStyleSettings RideStyle { get; } = new();
    public event Action? RideVisualUpdated;
    public event Action? RideStyleChanged;

    private readonly DrivingSpeedFilter _rideSpeedFilter = new();
    private bool _isRideRenderingSubscribed;
    private readonly System.Diagnostics.Stopwatch _rideTickSw = new();
    private double _lastRideTickSec;
    private double _lastRideKpiRefreshSec = -1.0;
    private DrivingAidRunState _lastRideObservedState = DrivingAidRunState.Idle;
    private double _latestLiveRideSpeedKmh;
    private double _latestSmoothedRideSpeedKmh;
    public bool IsRidePopOutOpen { get; set; }

    protected virtual void OnRideStyleChanged() { }
    protected virtual void OnRideRunStateActiveChanged(bool isActive) { }

    public void NotifyRideStyleChanged()
    {
        RideStyle.Normalize();
        if (RideStyle.SpeedFilterMode == SpeedFilterMode.Off)
            _rideSpeedFilter.Reset();
        OnRideStyleChanged();
        RideStyleChanged?.Invoke();
        RideVisualUpdated?.Invoke();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRideRouteMode))]
    [NotifyPropertyChangedFor(nameof(IsRideFreeMode))]
    private int _rideModeIndex = 0;
    public bool IsRideRouteMode => RideModeIndex == 0;
    public bool IsRideFreeMode => RideModeIndex == 1;

    [ObservableProperty] private string _rideSpeedChannel = "VehV_v";
    [ObservableProperty] private int _rideCountdownSec = 5;
    [ObservableProperty] private int _rideDistanceUnitIndex = 0; // 0=km, 1=m
    [ObservableProperty] private double _rideUpperTolKmh = 2.0;
    [ObservableProperty] private double _rideLowerTolKmh = 2.0;
    [ObservableProperty] private double _rideTimeTolSec = 1.0;
    [ObservableProperty] private double _rideSpeedMaxManual = 0.0;
    [ObservableProperty] private bool _rideShowFullRouteView;
    [ObservableProperty] private string _rideRouteName = "尚未載入路線";
    [ObservableProperty] private string _rideLastRouteFileName = string.Empty;
    [ObservableProperty] private string _rideLastTimeColumnName = string.Empty;
    [ObservableProperty] private string _rideLastSpeedColumnName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RideDragLockButtonText))]
    private bool _isRideDragLocked = true;
    public string RideDragLockButtonText => IsRideDragLocked ? "🔒 鎖定拖拉" : "🔓 解鎖拖拉";

    [RelayCommand]
    private void ToggleRideDragLock()
    {
        if (IsRideRunningOrCountdown)
        {
            IsRideDragLocked = true;
            return;
        }
        IsRideDragLocked = !IsRideDragLocked;
        RideVisualUpdated?.Invoke();
    }

    public void SeekRideToTime(double timeSec)
    {
        RideEngine.SeekToTime(timeSec);
        RefreshRideDisplayMetrics();
        RideVisualUpdated?.Invoke();
    }

    [ObservableProperty] private string _rideRunStateText = "待機";
    [ObservableProperty] private string _rideActualSpeedText = "0.0 km/h";
    [ObservableProperty] private string _rideTargetSpeedText = "0.0 km/h";
    [ObservableProperty] private bool _isRideOutOfBounds;
    [ObservableProperty] private string _rideTheoreticalDistText = "0.000 km";
    [ObservableProperty] private string _rideActualDistText = "0.000 km";
    [ObservableProperty] private string _rideAbsErrorDistText = "0.000 km";
    [ObservableProperty] private string _rideOutOfBoundsSecText = "0.0 sec";
    [ObservableProperty] private string _rideOutOfBoundsDistText = "0.000 km";
    [ObservableProperty] private string _rideTimeSummaryText = "總共 0.0s ｜ 經過 0.0s ｜ 剩餘 0.0s";
    [ObservableProperty] private string _rideTimeCompactText = "0.0 / 0.0 / 0.0 s";

    [ObservableProperty] private string _freeCurrentSpeedText = "0.00 km/h";
    [ObservableProperty] private string _freeDistanceText = "0.000 km";
    [ObservableProperty] private string _freeElapsedText = "00:00.0";
    [ObservableProperty] private string _freeAvgSpeedText = "0.00 km/h";
    [ObservableProperty] private string _freeCountdownHintText = string.Empty;

    public bool IsRideRunningOrCountdown =>
        RideEngine.RunState is DrivingAidRunState.Countdown or DrivingAidRunState.Running;

    partial void OnRideCountdownSecChanged(int value)
    {
        if (value < 0) RideCountdownSec = 0;
        else if (value > 30) RideCountdownSec = 30;
    }

    partial void OnRideDistanceUnitIndexChanged(int value) => RefreshRideDisplayMetrics();
    partial void OnRideUpperTolKmhChanged(double value)
    {
        double r = Math.Round(Math.Max(0.0, value), 1);
        if (Math.Abs(value - r) > 1e-9) { RideUpperTolKmh = r; return; }
        RideVisualUpdated?.Invoke();
    }
    partial void OnRideLowerTolKmhChanged(double value)
    {
        double r = Math.Round(Math.Max(0.0, value), 1);
        if (Math.Abs(value - r) > 1e-9) { RideLowerTolKmh = r; return; }
        RideVisualUpdated?.Invoke();
    }
    partial void OnRideTimeTolSecChanged(double value)
    {
        double r = Math.Round(Math.Clamp(value, 0.0, 5.0), 1);
        if (Math.Abs(value - r) > 1e-9) { RideTimeTolSec = r; return; }
        RideVisualUpdated?.Invoke();
    }
    partial void OnRideSpeedMaxManualChanged(double value) => RideVisualUpdated?.Invoke();
    partial void OnRideShowFullRouteViewChanged(bool value) => RideVisualUpdated?.Invoke();

    protected void StopRideTimer()
    {
        if (_isRideRenderingSubscribed)
        {
            System.Windows.Media.CompositionTarget.Rendering -= OnRideCompositionRendering;
            _isRideRenderingSubscribed = false;
        }
        _rideTickSw.Stop();
        OnRideRunStateActiveChanged(false);
    }

    private void EnsureRideTimerStarted()
    {
        _lastRideTickSec = 0.0;
        _lastRideKpiRefreshSec = -1.0;
        _lastRideObservedState = RideEngine.RunState;
        _rideTickSw.Restart();
        if (!_isRideRenderingSubscribed)
        {
            System.Windows.Media.CompositionTarget.Rendering += OnRideCompositionRendering;
            _isRideRenderingSubscribed = true;
        }
        OnRideRunStateActiveChanged(true);
    }

    public void UpdateRideLiveSpeed(double speedKmh)
    {
        double raw = Math.Max(0.0, speedKmh);
        _latestLiveRideSpeedKmh = raw;
        _latestSmoothedRideSpeedKmh = _rideSpeedFilter.Filter(raw, RideStyle.SpeedFilterMode, RideStyle.SmaWindow, RideStyle.EmaAlpha);

        if (!IsRideRunningOrCountdown)
        {
            double disp = RideStyle.SpeedFilterMode != SpeedFilterMode.Off ? _latestSmoothedRideSpeedKmh : raw;
            double calc = (RideStyle.SpeedFilterMode != SpeedFilterMode.Off && RideStyle.ApplyFilterToStats) ? _latestSmoothedRideSpeedKmh : raw;
            RideEngine.UpdateIdlePreviewSpeed(calc, disp);
            RefreshRideDisplayMetrics();
        }
    }

    private void OnRideCompositionRendering(object? sender, EventArgs e)
    {
        double nowSec = _rideTickSw.Elapsed.TotalSeconds;
        double dt = nowSec - _lastRideTickSec;
        if (dt <= 0.0005)
            return;

        dt = Math.Clamp(dt, 0.0, 0.25);
        _lastRideTickSec = nowSec;

        double calcSpeed = (RideStyle.SpeedFilterMode != SpeedFilterMode.Off && RideStyle.ApplyFilterToStats)
            ? _latestSmoothedRideSpeedKmh
            : _latestLiveRideSpeedKmh;
        double displaySpeed = RideStyle.SpeedFilterMode != SpeedFilterMode.Off
            ? _latestSmoothedRideSpeedKmh
            : _latestLiveRideSpeedKmh;

        // 純記憶體 60Hz 推進與捲動，零磁碟 I/O
        RideEngine.Tick(dt, calcSpeed, RideUpperTolKmh, RideLowerTolKmh, RideTimeTolSec, displaySpeed);

        // KPI 文字更新節流至約 15Hz（狀態切換時立即更新），減少文字排版開銷
        bool stateChanged = RideEngine.RunState != _lastRideObservedState;
        if (stateChanged || _lastRideKpiRefreshSec < 0 || (nowSec - _lastRideKpiRefreshSec) >= 0.066)
        {
            _lastRideObservedState = RideEngine.RunState;
            _lastRideKpiRefreshSec = nowSec;
            RefreshRideDisplayMetrics();
        }

        // 圖表維持 60Hz 絲滑重繪
        RideVisualUpdated?.Invoke();

        if (RideEngine.RunState is DrivingAidRunState.Finished or DrivingAidRunState.Stopped or DrivingAidRunState.Idle)
        {
            StopRideTimer();
            if (RideEngine.RunState == DrivingAidRunState.Finished)
                StatusMessage = $"🏁 輔助騎乘已完成（實際 {RideActualDistText}，絕對誤差 {RideAbsErrorDistText}）";
        }
    }

    private string FormatRideDistance(double meters) =>
        RideDistanceUnitIndex == 1
            ? $"{meters:F1} m"
            : $"{meters / 1000.0:F3} km";

    private string FormatRideAbsError(double meters) =>
        RideDistanceUnitIndex == 1
            ? $"{meters / 1000.0:F3} km ({meters:F1} m)"
            : $"{meters / 1000.0:F3} km";

    public void RefreshRideDisplayMetrics()
    {
        RideRunStateText = RideEngine.RunState switch
        {
            DrivingAidRunState.Countdown => $"倒數 {Math.Ceiling(RideEngine.CountdownRemainingSec):F0}s",
            DrivingAidRunState.Running => "執行中",
            DrivingAidRunState.Finished => "已完成",
            DrivingAidRunState.Stopped => "已停止",
            _ => "待機"
        };

        RideActualSpeedText = $"{RideEngine.CurrentDisplaySpeedKmh:F1} km/h";
        RideTargetSpeedText = $"{RideEngine.CurrentTargetSpeedKmh:F1} km/h";
        IsRideOutOfBounds = RideEngine.IsOutOfBounds;

        RideTheoreticalDistText = FormatRideDistance(RideEngine.TheoreticalDistanceMeters);
        RideActualDistText = FormatRideDistance(RideEngine.ActualDistanceMeters);
        RideAbsErrorDistText = FormatRideAbsError(RideEngine.AbsTrajectoryErrorMeters);
        RideOutOfBoundsSecText = $"{RideEngine.OutOfBoundsSec:F1} sec";
        RideOutOfBoundsDistText = FormatRideDistance(RideEngine.OutOfBoundsDistanceMeters);
        RideTimeSummaryText = $"總共 {RideEngine.TotalRouteSec:F1}s ｜ 經過 {RideEngine.ElapsedSec:F1}s ｜ 剩餘 {RideEngine.RemainingSec:F1}s";
        RideTimeCompactText = $"{RideEngine.TotalRouteSec:F1} / {RideEngine.ElapsedSec:F1} / {RideEngine.RemainingSec:F1} s";

        FreeCurrentSpeedText = $"{RideEngine.CurrentDisplaySpeedKmh:F2} km/h";
        FreeDistanceText = FormatRideDistance(RideEngine.FreeDistanceMeters);
        var ts = TimeSpan.FromSeconds(Math.Max(0.0, RideEngine.FreeElapsedSec));
        FreeElapsedText = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
        FreeAvgSpeedText = $"{RideEngine.FreeAverageSpeedKmh:F2} km/h";
        FreeCountdownHintText = (RideEngine.Mode == DrivingAidMode.FreeMeter && RideEngine.RunState == DrivingAidRunState.Countdown)
            ? $"倒數 {Math.Ceiling(RideEngine.CountdownRemainingSec):F0} 秒後開始計量..."
            : string.Empty;
    }

    public void ApplyRoutePoints(string displayName, string? fileName, IEnumerable<DrivingRoutePoint> points)
    {
        StopRideTimer();
        RideEngine.LoadRoute(points);
        RideRouteName = displayName;
        if (fileName != null)
            RideLastRouteFileName = fileName;
        RefreshRideDisplayMetrics();
        RideVisualUpdated?.Invoke();
        StatusMessage = $"已載入路線「{displayName}」（{RideEngine.RoutePoints.Count} 點，{RideEngine.TotalRouteSec:F1}s，理論 {RideTheoreticalDistText}）";
    }

    public void TryAutoLoadRouteFile(string? fileName, bool warnIfMissing)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        string candidate = Path.IsPathRooted(fileName)
            ? fileName
            : Path.Combine(DrivingRouteStore.RoutesDirectory, fileName);

        if (!File.Exists(candidate))
        {
            if (warnIfMissing)
                StatusMessage = $"⚠️ 找不到路線檔「{fileName}」，已保持未載入狀態";
            return;
        }

        try
        {
            var pts = DrivingRouteStore.ParseFile(candidate);
            if (pts.Count >= 2)
                ApplyRoutePoints(Path.GetFileName(candidate), Path.GetFileName(candidate), pts);
        }
        catch (Exception ex)
        {
            if (warnIfMissing)
                StatusMessage = $"⚠️ 讀取路線檔失敗 ({fileName})：{ex.Message}";
        }
    }

    [RelayCommand]
    private void ImportRideRoute()
    {
        DrivingRouteStore.EnsureDirectory();
        var dlg = new OpenFileDialog
        {
            Title = "匯入路線檔案 (.csv / .txt / .asc)",
            Filter = "路線檔案 (*.csv;*.txt;*.asc;*.ascii)|*.csv;*.txt;*.asc;*.ascii|所有檔案 (*.*)|*.*",
            InitialDirectory = DrivingRouteStore.RoutesDirectory
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var pts = DrivingRouteStore.ParseFile(dlg.FileName);
            if (pts.Count < 2)
            {
                MessageBox.Show("路線檔有效資料點不足 2 筆，請確認格式為兩欄（秒數, 目標車速 km/h）。", "匯入路線", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ApplyRoutePoints(Path.GetFileName(dlg.FileName), Path.GetFileName(dlg.FileName), pts);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"匯入路線失敗：{ex.Message}", "匯入路線", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void StartRideRoute()
    {
        if (RideEngine.RoutePoints.Count < 2)
        {
            StatusMessage = "⚠️ 請先匯入路線檔或點擊「編輯路線」建立至少 2 筆資料點";
            return;
        }
        IsRideDragLocked = true;
        _rideSpeedFilter.Reset();
        _latestSmoothedRideSpeedKmh = _latestLiveRideSpeedKmh;
        RideEngine.Start(DrivingAidMode.RouteAssist, RideCountdownSec);
        RefreshRideDisplayMetrics();
        EnsureRideTimerStarted();
        RideVisualUpdated?.Invoke();
    }

    [RelayCommand]
    private void StopRideRoute()
    {
        StopRideTimer();
        RideEngine.Stop();
        RefreshRideDisplayMetrics();
        RideVisualUpdated?.Invoke();
    }

    [RelayCommand]
    private void ResetRideRoute()
    {
        StopRideTimer();
        _rideSpeedFilter.Reset();
        _latestSmoothedRideSpeedKmh = _latestLiveRideSpeedKmh;
        RideEngine.ResetRoute();
        RefreshRideDisplayMetrics();
        RideVisualUpdated?.Invoke();
    }

    [RelayCommand]
    private void StartRideFree()
    {
        _rideSpeedFilter.Reset();
        _latestSmoothedRideSpeedKmh = _latestLiveRideSpeedKmh;
        RideEngine.Start(DrivingAidMode.FreeMeter, RideCountdownSec);
        RefreshRideDisplayMetrics();
        EnsureRideTimerStarted();
    }

    [RelayCommand]
    private void StopRideFree()
    {
        StopRideTimer();
        RideEngine.Stop();
        RefreshRideDisplayMetrics();
    }

    [RelayCommand]
    private void ResetRideFree()
    {
        _rideSpeedFilter.Reset();
        _latestSmoothedRideSpeedKmh = _latestLiveRideSpeedKmh;
        RideEngine.ResetFreeCalculation();
        RefreshRideDisplayMetrics();
        if (RideEngine.RunState == DrivingAidRunState.Idle)
            StopRideTimer();
    }

    // =========================================================================
    // 定速取值（獨立狀態機與自訂取值清單 SamplingLists\*.json）
    // =========================================================================
    public SteadySamplingEngine SamplingEngine { get; } = new();
    public ObservableCollection<SteadySamplingRecord> SamplingRecords { get; } = new();
    [ObservableProperty] private DataView? _samplingRecordsView;
    [ObservableProperty] private int _selectedSamplingRowIndex = -1;

    public ObservableCollection<string> AvailableSamplingLists { get; } = new();
    public ObservableCollection<string> CurrentSamplingVariables { get; } = new();
    [ObservableProperty] private string _selectedSamplingListName = string.Empty;
    private bool _isSwitchingSamplingList;

    public string SamplingListSummaryText =>
        CurrentSamplingVariables.Count > 0 ? $"({CurrentSamplingVariables.Count} 個變數)" : "(空白清單)";

    public ObservableCollection<SamplingConditionItem> SamplingConditions { get; } = new();

    public int EnabledSamplingConditionCount => SamplingConditions.Count(c => c.Enabled);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingSettingsSummary))]
    private double _samplingReadySec = 2.0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingSettingsSummary))]
    private double _samplingRunSec = 3.0;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingSettingsSummary))]
    private int _samplingMaxRepeatsPerCondition = 1;

    // 獨立工況點座標判定（與上方穩定條件清單解耦；3 組各自獨立勾選）
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingPointDedupHint))]
    private bool _enableSamplingPointA = true;
    [ObservableProperty] private string _samplingPointVarA = "nmot_w";
    [ObservableProperty] private double _samplingPointTolA = 50.0;
    [ObservableProperty] private int _samplingPointTolModeAIndex = 0; // 0=數值, 1=%
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingPointDedupHint))]
    private bool _enableSamplingPointB = true;
    [ObservableProperty] private string _samplingPointVarB = "wdkba_w";
    [ObservableProperty] private double _samplingPointTolB = 2.0;
    [ObservableProperty] private int _samplingPointTolModeBIndex = 1; // 0=數值, 1=%
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingPointDedupHint))]
    private bool _enableSamplingPointSpeed = false;
    [ObservableProperty] private string _samplingPointVarSpeed = string.Empty;
    [ObservableProperty] private double _samplingPointTolSpeed = 2.0;
    [ObservableProperty] private int _samplingPointTolModeSpeedIndex = 0; // 0=數值, 1=%

    public string SamplingPointDedupHint =>
        (!EnableSamplingPointA && !EnableSamplingPointB && !EnableSamplingPointSpeed)
            ? "（未啟用工況點去重）"
            : string.Empty;

    public string SamplingSettingsSummary =>
        $"已啟用 {EnabledSamplingConditionCount} 項條件｜穩定 {SamplingReadySec:G4}s｜取值 {SamplingRunSec:G4}s｜同點上限 {Math.Max(1, SamplingMaxRepeatsPerCondition)} 次";

    private void InitDefaultSamplingConditions()
    {
        SamplingConditions.CollectionChanged -= OnSamplingConditionsCollectionChanged;
        SamplingConditions.CollectionChanged += OnSamplingConditionsCollectionChanged;
        ReplaceSamplingConditions(SamplingConditionItem.CreateDefaults());
    }

    private void ReplaceSamplingConditions(IEnumerable<SamplingConditionItem> items)
    {
        foreach (var old in SamplingConditions)
            old.PropertyChanged -= OnSamplingConditionItemPropertyChanged;
        SamplingConditions.Clear();
        foreach (var item in items)
        {
            item.PropertyChanged += OnSamplingConditionItemPropertyChanged;
            SamplingConditions.Add(item);
        }
        OnPropertyChanged(nameof(EnabledSamplingConditionCount));
        OnPropertyChanged(nameof(SamplingSettingsSummary));
    }

    private void OnSamplingConditionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (var obj in e.OldItems)
                if (obj is SamplingConditionItem oldItem)
                    oldItem.PropertyChanged -= OnSamplingConditionItemPropertyChanged;
        }
        if (e.NewItems != null)
        {
            foreach (var obj in e.NewItems)
                if (obj is SamplingConditionItem newItem)
                    newItem.PropertyChanged += OnSamplingConditionItemPropertyChanged;
        }
        OnPropertyChanged(nameof(EnabledSamplingConditionCount));
        OnPropertyChanged(nameof(SamplingSettingsSummary));
        MarkLayoutDirty();
    }

    private void OnSamplingConditionItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SamplingConditionItem.Enabled))
        {
            OnPropertyChanged(nameof(EnabledSamplingConditionCount));
            OnPropertyChanged(nameof(SamplingSettingsSummary));
        }
        MarkLayoutDirty();
    }

    [RelayCommand]
    private void AddNumericSamplingCondition()
    {
        SamplingConditions.Add(new SamplingConditionItem
        {
            Enabled = true,
            Type = SamplingConditionType.Numeric,
            VariableName = string.Empty,
            Operator = NumericCompareOperator.PlusMinus,
            Value = 1.0,
            ToleranceUnit = AxisToleranceMode.Absolute
        });
    }

    [RelayCommand]
    private void AddFlagSamplingCondition()
    {
        SamplingConditions.Add(new SamplingConditionItem
        {
            Enabled = true,
            Type = SamplingConditionType.Flag,
            VariableName = string.Empty,
            ExpectedFlagTrue = false
        });
    }

    [RelayCommand]
    private void RemoveSamplingCondition(SamplingConditionItem? item)
    {
        if (item == null) return;
        SamplingConditions.Remove(item);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTriggerManualSampling))]
    [NotifyPropertyChangedFor(nameof(SamplingOnOffButtonText))]
    private bool _isSamplingEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSamplingManualMode))]
    [NotifyPropertyChangedFor(nameof(CanTriggerManualSampling))]
    private int _samplingModeIndex = 0;

    public bool IsSamplingManualMode => SamplingModeIndex == 0;
    public bool CanTriggerManualSampling => IsSamplingEnabled && SamplingModeIndex == 0;
    public string SamplingOnOffButtonText => IsSamplingEnabled ? "● 定速取值：ON" : "○ 定速取值：OFF";

    [ObservableProperty] private string _samplingStateLabel = "OFF";
    [ObservableProperty] private string _samplingStateBg = "#E2E8F0";
    [ObservableProperty] private string _samplingStateFg = "#475569";
    [ObservableProperty] private string _samplingCountdownText = "0.0 / 0.0 s";
    [ObservableProperty] private double _samplingProgressPct;
    [ObservableProperty] private string _samplingStatusBanner = "待機中（定速取值 OFF）";
    [ObservableProperty] private string _samplingLiveReadout = "X=— | Y=— | 水溫=— | 斷油=—";

    partial void OnIsSamplingEnabledChanged(bool value)
    {
        if (value && EnabledSamplingConditionCount == 0)
        {
            StatusMessage = "⚠️ 至少需勾選 1 項穩定條件才能啟用定速取值";
            SamplingStatusBanner = "⚠️ 至少需勾選 1 項穩定條件";
            IsSamplingEnabled = false;
            return;
        }
        SamplingEngine.SetEnabled(value, SamplingModeIndex == 1 ? SteadySamplingMode.Auto : SteadySamplingMode.Manual);
        SyncSamplingUiFromEngine();
    }

    partial void OnSamplingModeIndexChanged(int value)
    {
        if (value == 1 && IsSamplingEnabled && EnabledSamplingConditionCount == 0)
        {
            StatusMessage = "⚠️ 至少需勾選 1 項穩定條件才能切換至自動模式";
            SamplingStatusBanner = "⚠️ 至少需勾選 1 項穩定條件";
            SamplingModeIndex = 0;
            return;
        }
        SamplingEngine.SetMode(value == 1 ? SteadySamplingMode.Auto : SteadySamplingMode.Manual);
        SyncSamplingUiFromEngine();
    }

    partial void OnSelectedSamplingListNameChanged(string value)
    {
        if (_isSwitchingSamplingList || _isLoadingProfile) return;
        LoadSamplingListByName(value, warnIfMissing: true);
        MarkLayoutDirty();
    }

    public void RefreshAvailableSamplingLists()
    {
        _isSwitchingSamplingList = true;
        try
        {
            string prev = SelectedSamplingListName;
            var names = SamplingListStore.ListAvailableNames();
            AvailableSamplingLists.Clear();
            foreach (string n in names)
                AvailableSamplingLists.Add(n);

            if (!string.IsNullOrWhiteSpace(prev))
            {
                string? matched = names.FirstOrDefault(n => string.Equals(n, prev, StringComparison.OrdinalIgnoreCase));
                SelectedSamplingListName = matched ?? string.Empty;
            }
        }
        finally
        {
            _isSwitchingSamplingList = false;
        }
    }

    public void LoadSamplingListByName(string? name, bool warnIfMissing)
    {
        _isSwitchingSamplingList = true;
        try
        {
            CurrentSamplingVariables.Clear();
            if (string.IsNullOrWhiteSpace(name))
            {
                SelectedSamplingListName = string.Empty;
                OnPropertyChanged(nameof(SamplingListSummaryText));
                return;
            }

            if (SamplingListStore.TryLoad(name, out var def, out string? err) && def != null)
            {
                foreach (string v in def.Variables)
                    CurrentSamplingVariables.Add(v);
                SelectedSamplingListName = SamplingListStore.SanitizeName(def.Name);
            }
            else
            {
                SelectedSamplingListName = string.Empty;
                if (warnIfMissing)
                    StatusMessage = $"⚠️ 找不到自訂取值清單「{name}」（{err ?? "檔案不存在"}），已自動退回空清單";
            }
            OnPropertyChanged(nameof(SamplingListSummaryText));
            RebuildSamplingRecordsView();
        }
        finally
        {
            _isSwitchingSamplingList = false;
        }
    }

    public void ApplyEditedSamplingList(string? listName, List<string> variables)
    {
        _isSwitchingSamplingList = true;
        try
        {
            var names = SamplingListStore.ListAvailableNames();
            AvailableSamplingLists.Clear();
            foreach (string n in names)
                AvailableSamplingLists.Add(n);

            CurrentSamplingVariables.Clear();
            foreach (string v in variables.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
                CurrentSamplingVariables.Add(v);

            string? matched = !string.IsNullOrWhiteSpace(listName)
                ? names.FirstOrDefault(n => string.Equals(n, listName, StringComparison.OrdinalIgnoreCase))
                : null;
            SelectedSamplingListName = matched ?? string.Empty;
            OnPropertyChanged(nameof(SamplingListSummaryText));
            RebuildSamplingRecordsView();
            MarkLayoutDirty();
            StatusMessage = string.IsNullOrEmpty(SelectedSamplingListName)
                ? $"已套用自訂取值清單（{CurrentSamplingVariables.Count} 個變數，未存檔）"
                : $"已切換至取值清單「{SelectedSamplingListName}」（{CurrentSamplingVariables.Count} 個變數）";
        }
        finally
        {
            _isSwitchingSamplingList = false;
        }
    }

    public void SyncSamplingUiFromEngine()
    {
        switch (SamplingEngine.State)
        {
            case SteadySamplingState.Monitor:
                SamplingStateLabel = "MONITOR";
                SamplingStateBg = "#DBEAFE";
                SamplingStateFg = "#1D4ED8";
                break;
            case SteadySamplingState.Ready:
                SamplingStateLabel = "READY";
                SamplingStateBg = "#FEF3C7";
                SamplingStateFg = "#B45309";
                break;
            case SteadySamplingState.Run:
                SamplingStateLabel = "RUN";
                SamplingStateBg = "#DCFCE7";
                SamplingStateFg = "#166534";
                break;
            case SteadySamplingState.Finish:
                SamplingStateLabel = SamplingEngine.IsConditionLimitReached ? "LIMIT" : "FINISH";
                SamplingStateBg = SamplingEngine.IsConditionLimitReached ? "#FFEDD5" : "#E0E7FF";
                SamplingStateFg = SamplingEngine.IsConditionLimitReached ? "#9A3412" : "#3730A3";
                break;
            default:
                SamplingStateLabel = "OFF";
                SamplingStateBg = "#E2E8F0";
                SamplingStateFg = "#475569";
                break;
        }

        SamplingCountdownText = $"{SamplingEngine.ElapsedInPhaseSec:F1} / {SamplingEngine.TargetPhaseSec:F1} s";
        SamplingProgressPct = SamplingEngine.ProgressPct;
        SamplingStatusBanner = SamplingEngine.StatusDetail;
    }

    public void AppendCompletedSamplingRecord(SteadySamplingRecord record)
    {
        SamplingRecords.Insert(0, record);
        IsSamplingDirty = true;
        RebuildSamplingRecordsView();
    }

    public void RebuildSamplingRecordsView()
    {
        var varCols = SteadySamplingExportHelper.CollectOrderedVariables(SamplingRecords, CurrentSamplingVariables);
        var dt = new DataTable();
        dt.Columns.Add("#", typeof(string));
        dt.Columns.Add("時間", typeof(string));
        dt.Columns.Add("模式", typeof(string));
        dt.Columns.Add("X軸", typeof(string));
        dt.Columns.Add("Y軸", typeof(string));
        dt.Columns.Add("水溫", typeof(string));
        dt.Columns.Add("樣本數", typeof(string));
        for (int i = 0; i < varCols.Count; i++)
            dt.Columns.Add(new DataColumn($"V{i}", typeof(string)) { Caption = varCols[i] });

        foreach (var r in SamplingRecords)
        {
            var row = dt.NewRow();
            row[0] = r.Sequence.ToString(CultureInfo.InvariantCulture);
            row[1] = r.Timestamp;
            row[2] = r.ModeLabel;
            row[3] = r.XValue.ToString("F2", CultureInfo.InvariantCulture);
            row[4] = r.YValue.ToString("F2", CultureInfo.InvariantCulture);
            row[5] = r.CoolantTemp.HasValue ? r.CoolantTemp.Value.ToString("F1", CultureInfo.InvariantCulture) : "—";
            row[6] = r.SampleCount.ToString(CultureInfo.InvariantCulture);
            for (int i = 0; i < varCols.Count; i++)
            {
                row[7 + i] = r.Averages.TryGetValue(varCols[i], out double val)
                    ? val.ToString("F4", CultureInfo.InvariantCulture)
                    : "—";
            }
            dt.Rows.Add(row);
        }

        SamplingRecordsView = dt.DefaultView;
    }

    [RelayCommand]
    private void ToggleSamplingEnabled() => IsSamplingEnabled = !IsSamplingEnabled;

    [RelayCommand]
    private void StartManualSamplingCycle()
    {
        if (!IsSamplingEnabled || SamplingModeIndex != 0) return;
        if (EnabledSamplingConditionCount == 0)
        {
            StatusMessage = "⚠️ 至少需勾選 1 項穩定條件才能開始取值";
            SamplingStatusBanner = "⚠️ 至少需勾選 1 項穩定條件";
            return;
        }
        SamplingEngine.StartManualSingleCycle();
        SyncSamplingUiFromEngine();
    }

    [RelayCommand]
    private void StopSamplingCycle()
    {
        SamplingEngine.StopCurrentCycle();
        SyncSamplingUiFromEngine();
    }

    [RelayCommand]
    private void CopySamplingRecords()
    {
        if (SamplingRecords.Count == 0)
        {
            StatusMessage = "定速取值紀錄清單目前為空，無可複製內容。";
            return;
        }
        Clipboard.SetText(SteadySamplingExportHelper.FormatAsTsv(SamplingRecords, CurrentSamplingVariables));
        StatusMessage = $"已複製 {SamplingRecords.Count} 筆定速取值紀錄至剪貼簿（TSV 格式，可直接貼上 Excel）";
    }

    [RelayCommand]
    private void ExportSamplingRecordsCsv()
    {
        if (SamplingRecords.Count == 0)
        {
            StatusMessage = "定速取值紀錄清單目前為空，無可匯出內容。";
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "匯出定速取值紀錄 (CSV)",
            Filter = "CSV 檔案 (*.csv)|*.csv",
            FileName = $"SteadySampling_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, SteadySamplingExportHelper.FormatAsCsv(SamplingRecords, CurrentSamplingVariables), new System.Text.UTF8Encoding(true));
        IsSamplingDirty = false;
        StatusMessage = $"已匯出 {SamplingRecords.Count} 筆定速取值紀錄至 {Path.GetFileName(dlg.FileName)}";
    }

    [RelayCommand]
    private void DeleteSelectedSamplingRecord()
    {
        if (SelectedSamplingRowIndex < 0 || SelectedSamplingRowIndex >= SamplingRecords.Count) return;
        SamplingRecords.RemoveAt(SelectedSamplingRowIndex);
        SelectedSamplingRowIndex = -1;
        RebuildSamplingRecordsView();
        IsSamplingDirty = SamplingRecords.Count > 0;
        StatusMessage = $"已刪除選取定速取值紀錄（剩餘 {SamplingRecords.Count} 筆）";
    }

    [RelayCommand]
    private void ClearSamplingRecords()
    {
        SamplingRecords.Clear();
        SelectedSamplingRowIndex = -1;
        RebuildSamplingRecordsView();
        IsSamplingDirty = false;
        StatusMessage = "已清空定速取值紀錄清單";
    }

    [RelayCommand]
    private void ToggleMonitorExpanded() => IsMonitorExpanded = !IsMonitorExpanded;

    [RelayCommand]
    private void ToggleNavCollapsed() => IsNavCollapsed = !IsNavCollapsed;

    [RelayCommand]
    private void SelectNavTab(string? indexText)
    {
        if (int.TryParse(indexText, out int idx) && idx >= 0 && idx < NavKeys.Length)
            SelectedWorkspaceTabIndex = idx;
    }

    [ObservableProperty] private int _selectedWorkspaceTabIndex;

    // =========================================================================
    // 定速多點標定（動力計/坡度）
    // =========================================================================
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteadySinglePointControlsEnabled))]
    private int _steadyModeIndex = 0; // 0=多點聯立, 1=單點自動, 2=手動逐點
    public bool IsSteadySinglePointControlsEnabled => SteadyModeIndex != 0;
    [ObservableProperty] private bool _enableSameConditionLimit = true;
    [ObservableProperty] private int _maxRecordsPerCondition = 1;
    [ObservableProperty] private bool _enableMergeNearbyRecords = true;
    [ObservableProperty] private int _steadySingleWeightRuleIndex = 0; // 0=比例分配, 1=權重正規化投影
    [ObservableProperty] private double _steadyLambda = 0.05;
    [ObservableProperty] private double _steadyHoldSec = 2.0;
    [ObservableProperty] private double _steadyXTol = 80.0;
    [ObservableProperty] private int _steadyXTolModeIndex = 0; // 0=數值, 1=%
    [ObservableProperty] private double _steadyYTol = 2.0;
    [ObservableProperty] private int _steadyYTolModeIndex = 0; // 0=數值, 1=%
    [ObservableProperty] private string _steadyXUnitHint = string.Empty;
    [ObservableProperty] private string _steadyYUnitHint = string.Empty;
    [ObservableProperty] private string _steadyTargetMapName = "KFRLSN";
    [ObservableProperty] private string _steadyXChannel = string.Empty;
    [ObservableProperty] private string _steadyYChannel = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteadyAfrMode))]
    [NotifyPropertyChangedFor(nameof(IsSteadyO2Mode))]
    [NotifyPropertyChangedFor(nameof(IsSteadyVarAlignMode))]
    [NotifyPropertyChangedFor(nameof(IsSteadyHybridMode))]
    [NotifyPropertyChangedFor(nameof(IsSteadySingleSourceChannelVisible))]
    [NotifyPropertyChangedFor(nameof(IsSteadyStoichVisible))]
    [NotifyPropertyChangedFor(nameof(IsSteadyO2ForceOpenLoopWarningVisible))]
    [NotifyPropertyChangedFor(nameof(SteadyO2ForceOpenLoopWarningText))]
    [NotifyPropertyChangedFor(nameof(SteadySettingsSummary))]
    private int _steadyErrorSourceModeIndex = 0;
    public bool IsSteadyAfrMode => SteadyErrorSourceModeIndex == 0 || SteadyErrorSourceModeIndex == 3;
    public bool IsSteadyO2Mode => SteadyErrorSourceModeIndex == 1 || SteadyErrorSourceModeIndex == 3;
    public bool IsSteadyVarAlignMode => SteadyErrorSourceModeIndex == 2;
    public bool IsSteadyHybridMode => SteadyErrorSourceModeIndex == 3;
    public bool IsSteadySingleSourceChannelVisible => SteadyErrorSourceModeIndex == 0 || SteadyErrorSourceModeIndex == 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteadyStoichVisible))]
    [NotifyPropertyChangedFor(nameof(SteadySettingsSummary))]
    private int _steadyWidebandUnitIndex = 0; // 0=AFR, 1=Lambda
    public bool IsSteadyStoichVisible => (SteadyErrorSourceModeIndex == 0 || SteadyErrorSourceModeIndex == 3) && SteadyWidebandUnitIndex == 0;
    public bool IsSteadyO2ForceOpenLoopWarningVisible => (SteadyErrorSourceModeIndex == 1 || SteadyErrorSourceModeIndex == 3) && EnableO2TempOverride;
    public string SteadyO2ForceOpenLoopWarningText => SteadyErrorSourceModeIndex == 3
        ? "⚠️ 強制開迴路啟用中，將僅使用外部 AFR"
        : "⚠️ 目前強制開迴路啟用中，O2 修正將無作用";
    [ObservableProperty] private string _steadyO2Channel = string.Empty;
    [ObservableProperty] private string _steadyClosedLoopFlagChannel = string.Empty;
    [ObservableProperty] private string _steadyActiveSourceText = string.Empty;
    [ObservableProperty] private string _steadyErrorChannel = "AFR_NTK_415";
    [ObservableProperty] private int _steadyO2CalcModeIndex = 0;
    [ObservableProperty] private double _steadyO2TargetRef = 1.000;
    [ObservableProperty] private double _steadyStoichAfr = 14.7;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteadyLiveLambdaMode))]
    [NotifyPropertyChangedFor(nameof(IsSteadyTableLambdaMode))]
    private int _steadyTargetLambdaModeIndex = 0;
    public bool IsSteadyLiveLambdaMode => SteadyTargetLambdaModeIndex == 0;
    public bool IsSteadyTableLambdaMode => SteadyTargetLambdaModeIndex == 1;
    [ObservableProperty] private string _steadyTargetLambdaSignal = "lamsol";
    [ObservableProperty] private string _steadyTargetLambdaMap = "KFLBTS";
    [ObservableProperty] private string _steadyFuelCutChannel = string.Empty;
    [ObservableProperty] private string _steadyTempChannel = string.Empty;
    [ObservableProperty] private string _steadyTargetRefChannel = string.Empty;
    [ObservableProperty] private string _steadyCurrentCalcChannel = string.Empty;
    [ObservableProperty] private string _steadySecondaryYChannel = string.Empty;
    [ObservableProperty] private string _steadyMapFuelOutputChannel = string.Empty;
    [ObservableProperty] private string _steadyTpsFuelOutputChannel = string.Empty;
    [ObservableProperty] private string _steadyBaroRefChannel = string.Empty;
    [ObservableProperty] private int _steadyPreviewVisualVersion;
    private bool _isAutoSolvingSteady;
    private bool _suppressSteadyMapSync;
    [ObservableProperty] private double _steadyMinTempC = 65.0;
    [ObservableProperty] private double _steadyGain = 0.65;
    [ObservableProperty] private double _steadyMaxStepPct = 5.0;
    [ObservableProperty] private double _steadyMaxTotalTrimPct = 25.0;
    [ObservableProperty] private double _steadyTargetMinPct = -1.5;
    [ObservableProperty] private double _steadyTargetMaxPct = 1.5;
    [ObservableProperty] private bool _isAutoSteadyDetecting;
    [ObservableProperty] private int _steadyMapPreviewModeIndex = 0;
    [ObservableProperty] private DataView? _steadyMapPreviewView;
    [ObservableProperty] private SteadyPointRecord? _selectedSteadyRecord;
    [ObservableProperty] private string _steadyStatusBanner = "待命中：設定目標 MAP、X/Y 軸與誤差來源後，可記錄多個定速工況點";
    [ObservableProperty] private string _steadyLiveReadout = "X: — | Y: — | 實測: — | 目標: — | 誤差: —";

    partial void OnSteadyO2CalcModeIndexChanged(int value)
    {
        SteadyO2TargetRef = value == 1 ? 0.0 : 1.000;
    }

    partial void OnSteadyMapPreviewModeIndexChanged(int value) => RebuildSteadyMapPreviewView();

    partial void OnSteadyTargetMapNameChanged(string value)
    {
        if (!_suppressSteadyMapSync)
        {
            if (IsOnlineTargetConnected)
                OnSteadyMapsSyncRequested();
            else
                RebuildSteadyMapPreviewView();
        }
        RefreshSteadyAxisUnitHints();
    }

    partial void OnSteadyXChannelChanged(string value) => RefreshSteadyAxisUnitHints();

    partial void OnSteadyYChannelChanged(string value) => RefreshSteadyAxisUnitHints();

    partial void OnAutoFuelRpmChannelChanged(string value) => RefreshAutoFuelAxisUnitHints();

    partial void OnAutoFuelLoadChannelChanged(string value) => RefreshAutoFuelAxisUnitHints();

    protected void RefreshAutoFuelAxisUnitHints()
    {
        var meta = _target.GetParameterMetadata(AutoFuelTargetMapName.Trim());
        string ux = !string.IsNullOrWhiteSpace(meta?.UnitX)
            ? meta!.UnitX
            : (DaqChannels.FirstOrDefault(c => string.Equals(c.Name, AutoFuelRpmChannel.Trim(), StringComparison.OrdinalIgnoreCase))?.Unit ?? string.Empty);
        string uy = !string.IsNullOrWhiteSpace(meta?.UnitY)
            ? meta!.UnitY
            : (DaqChannels.FirstOrDefault(c => string.Equals(c.Name, AutoFuelLoadChannel.Trim(), StringComparison.OrdinalIgnoreCase))?.Unit ?? string.Empty);
        AutoFuelXUnitHint = ux;
        AutoFuelYUnitHint = uy;
        OnPropertyChanged(nameof(AutoFuelSettingsSummary));
    }

    protected void RefreshSteadyAxisUnitHints()
    {
        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        string ux = !string.IsNullOrWhiteSpace(meta?.UnitX)
            ? meta!.UnitX
            : (DaqChannels.FirstOrDefault(c => string.Equals(c.Name, SteadyXChannel.Trim(), StringComparison.OrdinalIgnoreCase))?.Unit ?? string.Empty);
        string uy = !string.IsNullOrWhiteSpace(meta?.UnitY)
            ? meta!.UnitY
            : (DaqChannels.FirstOrDefault(c => string.Equals(c.Name, SteadyYChannel.Trim(), StringComparison.OrdinalIgnoreCase))?.Unit ?? string.Empty);
        SteadyXUnitHint = ux;
        SteadyYUnitHint = uy;
        OnPropertyChanged(nameof(SteadySettingsSummary));

        var axisUnits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(SteadyXChannel) && IsValidUnit(meta?.UnitX))
            axisUnits[SteadyXChannel.Trim()] = meta!.UnitX.Trim();
        if (!string.IsNullOrWhiteSpace(SteadyYChannel) && IsValidUnit(meta?.UnitY))
            axisUnits[SteadyYChannel.Trim()] = meta!.UnitY.Trim();
        if (axisUnits.Count > 0)
            BackfillChannelUnits(axisUnits);
    }

    partial void OnSteadyTargetMinPctChanged(double value) => RefreshSteadyRecordsTargetBand();

    partial void OnSteadyTargetMaxPctChanged(double value) => RefreshSteadyRecordsTargetBand();

    partial void OnEnableMergeNearbyRecordsChanged(bool value) => AutoRefreshSteadyPreviewIfModeA();

    protected void RefreshSteadyRecordsTargetBand()
    {
        foreach (var rec in SteadyCalibrator.Records)
        {
            rec.UpdateTargetBandStatus(SteadyTargetMinPct, SteadyTargetMaxPct);
            rec.UpdateDualTableDiffStatus(SteadyTargetMinPct, SteadyTargetMaxPct);
        }
    }

    private void OnSteadyRecordsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (var item in e.OldItems)
            {
                if (item is SteadyPointRecord oldRec)
                    oldRec.PropertyChanged -= OnSteadyRecordPropertyChanged;
            }
        }
        if (e.NewItems != null)
        {
            foreach (var item in e.NewItems)
            {
                if (item is SteadyPointRecord newRec)
                    newRec.PropertyChanged += OnSteadyRecordPropertyChanged;
            }
        }

        AutoRefreshSteadyPreviewIfModeA();
        IsSteadyDirty = SteadyCalibrator.Records.Count > 0;
    }

    private void OnSteadyRecordPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SteadyPointRecord.IsEnabled))
            AutoRefreshSteadyPreviewIfModeA();
        IsSteadyDirty = SteadyCalibrator.Records.Count > 0;
    }

    private void AutoRefreshSteadyPreviewIfModeA()
    {
        if (_isAutoSolvingSteady || SteadyModeIndex != 0)
            return;
        if (SteadyCalibrator.Records.Count == 0)
            return;

        _isAutoSolvingSteady = true;
        try
        {
            RunSteadyRidgeSolve(updateBanner: false);
        }
        catch
        {
            // 自動預覽更新失敗不中斷使用者操作
        }
        finally
        {
            _isAutoSolvingSteady = false;
        }
    }

    protected CalibrationEditorViewModelBase(CalibrationData calibration, ICalibrationTarget target)
    {
        _calibration = calibration;
        _target = target;
        SteadyCalibrator.Records.CollectionChanged += OnSteadyRecordsCollectionChanged;
        AutoFuelRecords.CollectionChanged += (_, _) => IsAutoFuelDirty = AutoFuelRecords.Count > 0;
        RefreshAvailableSamplingLists();
        InitDefaultSamplingConditions();
        StatusHistory.Add(new StatusLogEntry(DateTime.Now.ToString("HH:mm:ss"), StatusMessage, StatusLogLevel.Info));
    }

    // =========================================================================
    // 子類別可覆寫的擴充掛鉤 (INCA vs Virtual Simulator 差異點)
    // =========================================================================
    protected virtual bool IsOnlineTargetActive => false;
    protected virtual bool IsOnlineTargetConnected => false;
    protected virtual bool TryGetTargetParameterLimits(string name, out CalibrationLimitsInfo limits)
    {
        limits = default;
        return false;
    }
    protected virtual bool TrySyncParameterFromTarget(CalibrationParameter param, out string syncNote)
    {
        syncNote = string.Empty;
        return false;
    }
    protected virtual void OnAutoFuelMapsSyncRequested() { }
    protected virtual void OnSteadyMapsSyncRequested() { }
    protected virtual void OnChannelMarkedMissing(string channelName) { }
    protected virtual bool OnValidateNewWatchChannel(string inputName, out string resolvedName, out string devName, out string unit)
    {
        resolvedName = inputName;
        devName = "INCA";
        unit = "-";
        return true;
    }
    protected virtual bool OnBeforeDcmLoad() => false;
    protected virtual void OnAfterDcmLoad(bool wasRunning) { }
    protected virtual void OnSnapshotEngineTempUpdated(double engineTempC) { }
    protected virtual void OnStateSampledTargetUiUpdate(EcuState state) { }

    // =========================================================================
    // Partial 屬性變更反應
    // =========================================================================
    partial void OnWatchFilterTextChanged(string value) => ApplyWatchFilter();
    partial void OnUseExternalAfrModeChanged(bool value) => AutoTune.UseExternalAfrMode = value;
    partial void OnExternalAfrChannelNameChanged(string value) => AutoTune.ExternalAfrChannelName = value;
    partial void OnTargetAfrChanged(double value) => AutoTune.TargetAfr = value;
    partial void OnParameterSearchTextChanged(string value) => ApplyParameterFilter();
    partial void OnSelectedParameterItemChanged(ParameterListItem? value) => SelectedParameterName = value?.Name;
    partial void OnSelectedParameterNameChanged(string? value)
    {
        var prevCts = _paramLoadDebounceCts;
        _paramLoadDebounceCts = null;
        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
            try { prevCts.Dispose(); } catch { }
        }

        if (string.IsNullOrWhiteSpace(value))
            return;

        var cts = new System.Threading.CancellationTokenSource();
        _paramLoadDebounceCts = cts;
        _ = LoadSelectedParameterDebouncedAsync(value, cts.Token);
    }

    private async System.Threading.Tasks.Task LoadSelectedParameterDebouncedAsync(string name, System.Threading.CancellationToken token)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(120, token);
            if (!token.IsCancellationRequested)
                LoadSelectedParameterToEditor(name);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusMessage = $"載入參數 {name} 失敗：{ex.Message}";
        }
    }
    partial void OnIsDaqRecordingChanged(bool value) => DaqRecorder.IsRecording = value;

    protected virtual void OnWorkspaceTabChanged(int newTabIndex) { }

    partial void OnSelectedWorkspaceTabIndexChanged(int value)
    {
        if (value == 3 && IsOnlineTargetConnected)
            OnAutoFuelMapsSyncRequested();
        else if (value == 4 && IsOnlineTargetConnected && !_suppressSteadyMapSync)
            OnSteadyMapsSyncRequested();
        OnWorkspaceTabChanged(value);
    }

    partial void OnAutoFuelTargetMapNameChanged(string value)
    {
        if (IsOnlineTargetConnected)
            OnAutoFuelMapsSyncRequested();
        else
            RebuildAutoFuelMapView();
        RefreshAutoFuelAxisUnitHints();
    }

    protected void InitBaseAppTitle(string productName)
    {
        var ver = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version
                  ?? System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        string verText = ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.2.0";
        _baseAppTitle = $"{productName} v{verText} (Design by Chien-Min ky5244)";
        AppWindowTitle = _baseAppTitle;
    }

    protected void InitKpiSlots()
    {
        string[] defaults =
        {
            "nmot_w", "nsol_dyn_w", "wdkba_w", "rl_w", "ml_w", "psxzs_w", "zwout", "etazwist",
            "tieff_w", "usvkl_w", "lambda_ist", "fr_w", "fri", "frp", "rkukg_w", "AFR_NTK_415",
            "EngDa_tEng", "tans", "VehV_v", "osllst_w", "miist_w", "mibas_w", "dzw_kr", "dzw_iat"
        };

        KpiSlots.Clear();
        for (int i = 0; i < defaults.Length; i++)
        {
            var slot = new KpiSlotViewModel(defaults[i], "#1565C0", KpiChannelOptions,
                name => DaqChannels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                        ?? KpiChannelOptions.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                EnableFlagTint = EnableKpiFlagTint
            };
            KpiSlots.Add(slot);
        }
        RebuildMonitorRowCollections();
    }

    protected void RebuildKpiChannelOptions()
    {
        if (!KpiChannelOptions.Any(c => c.Name == KpiSlotViewModel.NoneChannelId))
        {
            KpiChannelOptions.Insert(0, new DaqChannelItem(
                KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
            {
                DeviceName = "停用"
            });
        }

        bool added = false;
        foreach (var ch in DaqChannels)
        {
            if (!KpiChannelOptions.Any(c => string.Equals(c.Name, ch.Name, StringComparison.OrdinalIgnoreCase)))
            {
                KpiChannelOptions.Add(ch);
                added = true;
            }
        }

        if (added)
        {
            var list = KpiChannelOptions.ToList();
            foreach (var slot in KpiSlots)
                slot.SetOptionsFast(list);
        }
    }

    protected static bool IsValidUnit(string? unit) =>
        !string.IsNullOrWhiteSpace(unit) && unit.Trim() != "-";

    private static readonly Dictionary<string, string> KnownChannelUnits = BuildKnownChannelUnits();

    private static Dictionary<string, string> BuildKnownChannelUnits()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in new DaqRecorderService().Channels)
        {
            if (IsValidUnit(ch.Unit))
                map[ch.Name] = ch.Unit.Trim();
        }
        return map;
    }

    protected void BackfillChannelUnits(IReadOnlyDictionary<string, string>? extraUnitMap = null)
    {
        var unitMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in KnownChannelUnits)
            unitMap[kv.Key] = kv.Value;

        foreach (var ch in DaqChannels)
        {
            if (IsValidUnit(ch.Unit))
                unitMap[ch.Name] = ch.Unit.Trim();
        }
        foreach (var opt in KpiChannelOptions)
        {
            if (IsValidUnit(opt.Unit) && !unitMap.ContainsKey(opt.Name))
                unitMap[opt.Name] = opt.Unit.Trim();
        }
        foreach (var m in _allA2lMeasurements)
        {
            if (IsValidUnit(m.Unit))
                unitMap[m.Name] = m.Unit.Trim();
        }
        if (extraUnitMap != null)
        {
            foreach (var kv in extraUnitMap)
            {
                if (IsValidUnit(kv.Value))
                    unitMap[kv.Key] = kv.Value.Trim();
            }
        }

        foreach (var ch in DaqChannels)
        {
            if (!IsValidUnit(ch.Unit) && unitMap.TryGetValue(ch.Name, out string? u))
                ch.Unit = u;
        }
        foreach (var opt in KpiChannelOptions)
        {
            if (!IsValidUnit(opt.Unit) && unitMap.TryGetValue(opt.Name, out string? u))
                opt.Unit = u;
        }
        RefreshKpiSlots();
    }

    protected void RefreshKpiAvailableChannelsFromA2l(IEnumerable<A2lMeasureEntry> entries)
    {
        var savedSlotNames = KpiSlots.Select(s => s.SelectedChannelName).ToList();
        var a2lUnitMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var a2lDecMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in entries)
        {
            if (IsValidUnit(m.Unit))
                a2lUnitMap[m.Name] = m.Unit.Trim();
            if (m.DefaultDecimalPlaces.HasValue)
                a2lDecMap[m.Name] = m.DefaultDecimalPlaces.Value;
        }

        var list = new List<DaqChannelItem>
        {
            new DaqChannelItem(KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
            {
                DeviceName = "停用"
            }
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { KpiSlotViewModel.NoneChannelId };

        foreach (var existing in KpiChannelOptions)
        {
            if (seen.Add(existing.Name))
            {
                if (!IsValidUnit(existing.Unit) && a2lUnitMap.TryGetValue(existing.Name, out string? u))
                    existing.Unit = u;
                if (a2lDecMap.TryGetValue(existing.Name, out int d))
                    existing.DefaultDecimalPlaces = d;
                list.Add(existing);
            }
        }

        foreach (var m in entries.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!seen.Add(m.Name)) continue;
            string unit = IsValidUnit(m.Unit) ? m.Unit.Trim() : string.Empty;
            list.Add(new DaqChannelItem(m.Name, m.Description, unit, "#2563EB", _ => 0, false)
            {
                DeviceName = "A2L",
                DefaultDecimalPlaces = m.DefaultDecimalPlaces
            });
        }

        KpiChannelOptions = new ObservableCollection<DaqChannelItem>(list);

        for (int i = 0; i < KpiSlots.Count && i < savedSlotNames.Count; i++)
            KpiSlots[i].SelectedChannelName = savedSlotNames[i];
        BackfillChannelUnits(a2lUnitMap);
    }

    protected void ApplyWatchFilter()
    {
        FilteredDaqChannels.Clear();
        string q = WatchFilterText.Trim();
        foreach (var ch in DaqChannels)
        {
            if (q.Length == 0 ||
                ch.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                ch.DeviceName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                ch.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredDaqChannels.Add(ch);
            }
        }
    }

    protected void RefreshKpiSlots()
    {
        foreach (var slot in KpiSlots)
            slot.Refresh();
    }

    public void MoveKpiSlot(KpiSlotViewModel? source, KpiSlotViewModel? target, bool insertAfter)
    {
        if (source == null || target == null || ReferenceEquals(source, target))
            return;

        int srcIdx = KpiSlots.IndexOf(source);
        int hoverIdx = KpiSlots.IndexOf(target);
        if (srcIdx < 0 || hoverIdx < 0)
            return;

        int insertPos = insertAfter ? hoverIdx + 1 : hoverIdx;
        int targetIdx = srcIdx < insertPos ? insertPos - 1 : insertPos;
        targetIdx = Math.Clamp(targetIdx, 0, KpiSlots.Count - 1);
        if (srcIdx == targetIdx)
            return;

        var draggedState = KpiSlots[srcIdx].CaptureState();
        if (srcIdx > targetIdx)
        {
            for (int i = srcIdx; i > targetIdx; i--)
                KpiSlots[i].ApplyState(KpiSlots[i - 1].CaptureState());
        }
        else
        {
            for (int i = srcIdx; i < targetIdx; i++)
                KpiSlots[i].ApplyState(KpiSlots[i + 1].CaptureState());
        }

        KpiSlots[targetIdx].ApplyState(draggedState);
        MarkLayoutDirty();
        StatusMessage = $"已移動監控格：第 {srcIdx + 1} 格 → 第 {targetIdx + 1} 格";
    }

    public void MoveKpiSlotVertical(KpiSlotViewModel? source, KpiSlotViewModel? target, bool insertAfter)
    {
        if (source == null || target == null || ReferenceEquals(source, target))
            return;

        int srcIdx = KpiSlots.IndexOf(source);
        int hoverIdx = KpiSlots.IndexOf(target);
        if (srcIdx < 0 || hoverIdx < 0)
            return;

        int cols = Math.Clamp(MonitorColumns, 2, 10);
        int rows = Math.Clamp(MonitorRows, 1, 6);
        int visibleCount = Math.Min(KpiSlots.Count, cols * rows);
        int srcRow = srcIdx / cols;
        int srcCol = srcIdx % cols;
        int hoverRow = hoverIdx / cols;
        int hoverCol = hoverIdx % cols;

        if (srcCol != hoverCol)
        {
            MoveKpiSlot(source, target, insertAfter);
            return;
        }

        int rowCount = Math.Max(1, (visibleCount + cols - 1) / cols);
        int insertPos = insertAfter ? hoverRow + 1 : hoverRow;
        int targetRow = Math.Clamp(srcRow < insertPos ? insertPos - 1 : insertPos, 0, rowCount - 1);
        if (srcRow == targetRow)
            return;

        var colIndices = new List<int>(rowCount);
        for (int r = 0; r < rowCount; r++)
        {
            int idx = r * cols + srcCol;
            if (idx < visibleCount)
                colIndices.Add(idx);
        }

        var states = colIndices.Select(idx => KpiSlots[idx].CaptureState()).ToList();
        var dragged = states[srcRow];
        states.RemoveAt(srcRow);
        states.Insert(targetRow, dragged);

        for (int i = 0; i < colIndices.Count; i++)
            KpiSlots[colIndices[i]].ApplyState(states[i]);

        MarkLayoutDirty();
        StatusMessage = $"已垂直移動監控格（第 {srcCol + 1} 欄）：第 {srcRow + 1} 列 → 第 {targetRow + 1} 列";
    }

    public void SwapKpiSlots(KpiSlotViewModel? source, KpiSlotViewModel? target)
    {
        if (source == null || target == null || ReferenceEquals(source, target))
            return;

        int srcIdx = KpiSlots.IndexOf(source);
        int dstIdx = KpiSlots.IndexOf(target);
        if (srcIdx < 0 || dstIdx < 0 || srcIdx == dstIdx)
            return;

        source.SwapWith(target);
        MarkLayoutDirty();
        StatusMessage = $"已交換監控格位置：第 {srcIdx + 1} 格 ↔ 第 {dstIdx + 1} 格";
    }

    protected void LoadSavedCustomChannels()
    {
        if (!File.Exists(CustomChannelsFilePath)) return;
        try
        {
            var json = File.ReadAllText(CustomChannelsFilePath);
            var list = JsonSerializer.Deserialize<List<SavedCustomChannel>>(json);
            if (list == null) return;

            foreach (var item in list)
            {
                string desc = !string.IsNullOrWhiteSpace(item.Description)
                    ? item.Description
                    : EcuVariableChineseDictionary.ResolveChineseDescription(item.Name, string.Empty);

                var ch = DaqRecorder.RegisterOrUpdateDynamicChannel(item.Name, item.DeviceName, item.Unit, desc);
                ch.IsCustomAdded = true;
                if (!DaqChannels.Contains(ch))
                    DaqChannels.Add(ch);
            }
        }
        catch { }
    }

    protected void SaveCustomChannels()
    {
        try
        {
            var custom = DaqChannels
                .Where(c => c.IsCustomAdded)
                .Select(c => new SavedCustomChannel(c.Name, c.DeviceName, c.Unit, c.Description))
                .ToList();
            File.WriteAllText(CustomChannelsFilePath,
                JsonSerializer.Serialize(custom, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    // =========================================================================
    // 共用指令：配置檔 / A2L / 字典 / Watch / AutoFuel / KRKTE / Diff / DCM
    // =========================================================================
    [RelayCommand]
    private void BrowseAutoFuelLogFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇自動基礎油量標定存檔資料夾",
            InitialDirectory = Directory.Exists(AutoFuelLogFolder) ? AutoFuelLogFolder : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog() == true)
            AutoFuelLogFolder = dlg.FolderName;
    }

    [RelayCommand]
    private void SaveWorkspaceProfile()
    {
        var dlg = new SaveFileDialog
        {
            Title = "儲存工作站畫面配置檔",
            Filter = "工作站配置檔 (*.json)|*.json",
            DefaultExt = ".json",
            FileName = "INCA_Workstation_Layout.json"
        };
        if (dlg.ShowDialog() != true) return;

        var profile = new WorkspaceLayoutProfile
        {
            ProfileName = Path.GetFileNameWithoutExtension(dlg.FileName),
            TargetFuelMap = AutoFuelTargetMapName,
            TargetLambdaMap = AutoFuelLambdaMapName,
            AfrChannel = AutoFuelAfrChannelName,
            StoichAfr = AutoFuelStoichAfr,
            RpmTol = AutoFuelRpmTol,
            AutoFuelXTolModeIndex = AutoFuelXTolModeIndex,
            TpsTol = AutoFuelTpsTol,
            AutoFuelYTolModeIndex = AutoFuelYTolModeIndex,
            PosDeadband = AutoFuelPosDeadbandPct,
            NegDeadband = AutoFuelNegDeadbandPct,
            HoldSec = AutoFuelHoldSec,
            MaxErrPct = AutoFuelMaxErrPct,
            Gain = AutoFuelGain,
            MaxStepPct = AutoFuelMaxStepPct,
            O2TempParam = O2ClosedLoopTempParam,
            O2ForceTempC = O2ForceOpenLoopTempC,
            AutoFuelSourceModeIndex = AutoFuelSourceModeIndex,
            AutoFuelWidebandUnitIndex = AutoFuelWidebandUnitIndex,
            AutoFuelErrorSourceChannel = AutoFuelErrorSourceChannel,
            AutoFuelO2CalcModeIndex = AutoFuelO2CalcModeIndex,
            AutoFuelO2TargetRef = AutoFuelO2TargetRef,
            AutoFuelTargetLambdaModeIndex = AutoFuelTargetLambdaModeIndex,
            AutoFuelTargetLambdaSignal = AutoFuelTargetLambdaSignalName,
            AutoFuelRpmChannel = AutoFuelRpmChannel,
            AutoFuelLoadChannel = AutoFuelLoadChannel,
            AutoFuelFuelCutChannel = AutoFuelFuelCutChannel,
            AutoFuelTempChannel = AutoFuelTempChannel,
            AutoFuelMinTempC = AutoFuelMinTempC,
            AutoFuelTargetRefChannel = AutoFuelTargetRefChannel,
            AutoFuelCurrentCalcChannel = AutoFuelCurrentCalcChannel,
            AutoFuelSecondaryYChannel = AutoFuelSecondaryYChannel,
            AutoFuelMapFuelOutputChannel = AutoFuelMapFuelOutputChannel,
            AutoFuelTpsFuelOutputChannel = AutoFuelTpsFuelOutputChannel,
            AutoFuelBaroRefChannel = AutoFuelBaroRefChannel,
            AutoFuelO2Channel = AutoFuelO2Channel,
            AutoFuelClosedLoopFlagChannel = AutoFuelClosedLoopFlagChannel,
            KrkteModeIndex = KrkteModeIndex,
            KrkteO2CalcModeIndex = KrkteO2CalcModeIndex,
            KrkteTargetAfr = KrkteTargetAfr,
            KrkteTargetO2Trim = KrkteTargetO2Trim,
            KrkteHoldTimeSec = KrkteHoldTimeSec,
            KrkteParamName = KrkteParamName,
            KrkteRpmChannel = KrkteRpmChannel,
            KrkteLoadChannel = KrkteLoadChannel,
            KrkteO2TrimChannel = KrkteO2TrimChannel,
            KrkteClosedLoopFlagChannel = KrkteClosedLoopFlagChannel,
            EnableAutoLogSave = AutoFuelEnableLogSave,
            LogDurationSec = AutoFuelLogDurationSec,
            LogFormatIndex = AutoFuelLogFormatIndex,
            LogFileNamePattern = AutoFuelLogPattern,
            LogOutputDirectory = AutoFuelLogFolder,
            MapGridFontSize = MapGridFontSize,
            MapGridColumnWidth = MapGridColumnWidth,
            SteadyModeIndex = SteadyModeIndex,
            SteadySingleWeightRuleIndex = SteadySingleWeightRuleIndex,
            SteadyLambda = SteadyLambda,
            SteadyHoldSec = SteadyHoldSec,
            SteadyXTol = SteadyXTol,
            SteadyXTolModeIndex = SteadyXTolModeIndex,
            SteadyYTol = SteadyYTol,
            SteadyYTolModeIndex = SteadyYTolModeIndex,
            SteadyTargetMapName = SteadyTargetMapName,
            SteadyXChannel = SteadyXChannel,
            SteadyYChannel = SteadyYChannel,
            SteadyErrorSourceModeIndex = SteadyErrorSourceModeIndex,
            SteadyWidebandUnitIndex = SteadyWidebandUnitIndex,
            SteadyErrorChannel = SteadyErrorChannel,
            SteadyO2CalcModeIndex = SteadyO2CalcModeIndex,
            SteadyO2TargetRef = SteadyO2TargetRef,
            SteadyStoichAfr = SteadyStoichAfr,
            SteadyTargetLambdaModeIndex = SteadyTargetLambdaModeIndex,
            SteadyTargetLambdaSignal = SteadyTargetLambdaSignal,
            SteadyTargetLambdaMap = SteadyTargetLambdaMap,
            SteadyFuelCutChannel = SteadyFuelCutChannel,
            SteadyTempChannel = SteadyTempChannel,
            SteadyMinTempC = SteadyMinTempC,
            SteadyMaxStepPct = SteadyMaxStepPct,
            SteadyMaxTotalTrimPct = SteadyMaxTotalTrimPct,
            SteadyTargetMinPct = SteadyTargetMinPct,
            SteadyTargetMaxPct = SteadyTargetMaxPct,
            SteadyTargetRefChannel = SteadyTargetRefChannel,
            SteadyCurrentCalcChannel = SteadyCurrentCalcChannel,
            SteadySecondaryYChannel = SteadySecondaryYChannel,
            SteadyMapFuelOutputChannel = SteadyMapFuelOutputChannel,
            SteadyTpsFuelOutputChannel = SteadyTpsFuelOutputChannel,
            SteadyBaroRefChannel = SteadyBaroRefChannel,
            SteadyO2Channel = SteadyO2Channel,
            SteadyClosedLoopFlagChannel = SteadyClosedLoopFlagChannel,
            EnableSameConditionLimit = EnableSameConditionLimit,
            MaxRecordsPerCondition = Math.Max(1, MaxRecordsPerCondition),
            EnableMergeNearbyRecords = EnableMergeNearbyRecords,
            IsMonitorExpanded = IsMonitorExpanded,
            MonitorPanelExpandedHeight = Math.Clamp(MonitorPanelExpandedHeight > 0 ? MonitorPanelExpandedHeight : 192.0, 120.0, 900.0),
            MonitorPanelCollapsedHeight = Math.Clamp(MonitorPanelCollapsedHeight > 0 ? MonitorPanelCollapsedHeight : 64.0, 48.0, 600.0),
            MonitorColumns = Math.Clamp(MonitorColumns, 2, 10),
            MonitorRows = Math.Clamp(MonitorRows, 1, 6),
            EnableKpiFlagTint = EnableKpiFlagTint,
            EnableMapLiveTrackingBox = EnableMapLiveTrackingBox,
            EnableMapErrorHeatmap = EnableMapErrorHeatmap,
            IsNavCollapsed = IsNavCollapsed,
            NavPanelWidth = Math.Clamp(NavPanelWidth > 0 ? NavPanelWidth : 165.0, 130.0, 320.0),
            SelectedNavKey = (SelectedWorkspaceTabIndex >= 0 && SelectedWorkspaceTabIndex < NavKeys.Length)
                ? NavKeys[SelectedWorkspaceTabIndex]
                : NavKeys[0],
            SelectedSamplingListName = string.IsNullOrWhiteSpace(SelectedSamplingListName) ? null : SelectedSamplingListName,
            SamplingReadySec = SamplingReadySec,
            SamplingRunSec = SamplingRunSec,
            SamplingMaxRepeatsPerCondition = Math.Max(1, SamplingMaxRepeatsPerCondition),
            SamplingModeIndex = SamplingModeIndex,
            SamplingConditions = SamplingConditions.Select(c => c.ToProfile()).ToList(),
            SamplingPointVarA = SamplingPointVarA,
            SamplingPointTolA = SamplingPointTolA,
            SamplingPointTolModeAIndex = SamplingPointTolModeAIndex,
            SamplingPointVarB = SamplingPointVarB,
            SamplingPointTolB = SamplingPointTolB,
            SamplingPointTolModeBIndex = SamplingPointTolModeBIndex,
            EnableSamplingPointA = EnableSamplingPointA,
            EnableSamplingPointB = EnableSamplingPointB,
            EnableSamplingPointSpeed = EnableSamplingPointSpeed,
            SamplingPointVarSpeed = SamplingPointVarSpeed,
            SamplingPointTolSpeed = SamplingPointTolSpeed,
            SamplingPointTolModeSpeedIndex = SamplingPointTolModeSpeedIndex,
            RideSpeedChannel = RideSpeedChannel,
            RideUpperTolKmh = Math.Round(Math.Max(0.0, RideUpperTolKmh), 1),
            RideLowerTolKmh = Math.Round(Math.Max(0.0, RideLowerTolKmh), 1),
            RideTimeTolSec = Math.Round(Math.Clamp(RideTimeTolSec, 0.0, 5.0), 1),
            RideCountdownSec = RideCountdownSec,
            RideDistanceUnitIndex = RideDistanceUnitIndex,
            RideLastRouteFileName = string.IsNullOrWhiteSpace(RideLastRouteFileName) ? null : RideLastRouteFileName,
            RideLastTimeColumnName = string.IsNullOrWhiteSpace(RideLastTimeColumnName) ? null : RideLastTimeColumnName,
            RideLastSpeedColumnName = string.IsNullOrWhiteSpace(RideLastSpeedColumnName) ? null : RideLastSpeedColumnName,
            RidePanelBgColor = RideStyle.PanelBgColor,
            RideGridColor = RideStyle.GridColor,
            RideGridWidth = RideStyle.GridWidth,
            RideTargetColor = RideStyle.TargetColor,
            RideTargetWidth = RideStyle.TargetWidth,
            RideToleranceColor = RideStyle.ToleranceColor,
            RideToleranceWidth = RideStyle.ToleranceWidth,
            RideTrailInColor = RideStyle.TrailInColor,
            RideTrailInWidth = RideStyle.TrailInWidth,
            RideBaselineColor = RideStyle.BaselineColor,
            RideBaselineWidth = RideStyle.BaselineWidth,
            RideOverviewFillColor = RideStyle.OverviewFillColor,
            RideOverviewWindowColor = RideStyle.OverviewWindowColor,
            RidePriorityPollEnabled = RideStyle.PriorityPollEnabled,
            RidePriorityPollIntervalMs = RideStyle.PriorityPollIntervalMs,
            RideSpeedFilterMode = (int)RideStyle.SpeedFilterMode,
            RideSmaWindow = RideStyle.SmaWindow,
            RideEmaAlpha = RideStyle.EmaAlpha,
            RideApplyFilterToStats = RideStyle.ApplyFilterToStats
        };

        foreach (var slot in KpiSlots)
        {
            profile.KpiSlots.Add(new KpiSlotProfile
            {
                ChannelName = slot.SelectedChannelName,
                HighAlarmLimit = slot.HighAlarmLimit,
                HighAlarmColorTag = slot.HighAlarmColorTag,
                HighWarnLimit = slot.HighWarnLimit,
                HighWarnColorTag = slot.HighWarnColorTag,
                LowWarnLimit = slot.LowWarnLimit,
                LowWarnColorTag = slot.LowWarnColorTag,
                LowAlarmLimit = slot.LowAlarmLimit,
                LowAlarmColorTag = slot.LowAlarmColorTag,
                DecimalPlacesOverride = slot.DecimalPlacesOverride
            });
        }

        foreach (var ch in DaqChannels)
        {
            profile.ChartChannels.Add(new ChartChannelProfile
            {
                ChannelName = ch.Name,
                IsSelected = ch.IsSelected,
                AxisGroupIndex = ch.AxisGroupIndex,
                YMinText = ch.YMinText,
                YMaxText = ch.YMaxText
            });
        }

        string json = JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(dlg.FileName, json);
        IsLayoutConfigDirty = false;
        StatusMessage = $"已儲存工作站畫面配置：{Path.GetFileName(dlg.FileName)}";
    }

    [RelayCommand]
    private void LoadWorkspaceProfile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "讀取工作站畫面配置檔",
            Filter = "工作站配置檔 (*.json)|*.json"
        };
        if (dlg.ShowDialog() != true) return;

        _isLoadingProfile = true;
        try
        {
            var profile = JsonSerializer.Deserialize<WorkspaceLayoutProfile>(File.ReadAllText(dlg.FileName));
            if (profile == null) return;

            DaqChannels.Clear();
            foreach (var cCfg in profile.ChartChannels)
            {
                if (string.IsNullOrWhiteSpace(cCfg.ChannelName)) continue;
                var ch = DaqRecorder.RegisterOrUpdateDynamicChannel(cCfg.ChannelName, "INCA", "-", "INCA 自訂通道");
                ch.IsSelected = cCfg.IsSelected;
                ch.AxisGroupIndex = cCfg.AxisGroupIndex;
                ch.YMinText = cCfg.YMinText;
                ch.YMaxText = cCfg.YMaxText;
                DaqChannels.Add(ch);
            }

            var optionMap = new Dictionary<string, DaqChannelItem>(StringComparer.OrdinalIgnoreCase)
            {
                [KpiSlotViewModel.NoneChannelId] = new DaqChannelItem(
                    KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
                { DeviceName = "停用" }
            };

            foreach (var existing in KpiChannelOptions)
                optionMap[existing.Name] = existing;

            foreach (var ch in DaqChannels)
            {
                if (!optionMap.ContainsKey(ch.Name))
                    optionMap[ch.Name] = ch;
            }

            foreach (var sCfg in profile.KpiSlots)
            {
                if (string.IsNullOrWhiteSpace(sCfg.ChannelName) ||
                    sCfg.ChannelName == KpiSlotViewModel.NoneChannelId) continue;

                if (!optionMap.ContainsKey(sCfg.ChannelName))
                {
                    string zh = EcuVariableChineseDictionary.ResolveChineseDescription(sCfg.ChannelName, "");
                    optionMap[sCfg.ChannelName] = new DaqChannelItem(
                        sCfg.ChannelName, zh, "-", "#2563EB", _ => 0, false)
                    { DeviceName = "配置" };
                }
            }

            KpiChannelOptions = new ObservableCollection<DaqChannelItem>(optionMap.Values);
            ApplyWatchFilter();
            BackfillChannelUnits();

            int loadedCols = profile.MonitorColumns.HasValue ? Math.Clamp(profile.MonitorColumns.Value, 2, 10) : 8;
            int loadedRows = profile.MonitorRows.HasValue ? Math.Clamp(profile.MonitorRows.Value, 1, 6) : 3;
            EnsureKpiSlotCapacity(Math.Max(24, Math.Max(profile.KpiSlots.Count, loadedCols * loadedRows)));

            for (int i = 0; i < KpiSlots.Count && i < profile.KpiSlots.Count; i++)
            {
                var sCfg = profile.KpiSlots[i];
                string targetCh = string.IsNullOrWhiteSpace(sCfg.ChannelName)
                    ? KpiSlotViewModel.NoneChannelId
                    : sCfg.ChannelName;
                KpiSlots[i].SelectedChannelName = targetCh;
                KpiSlots[i].HighAlarmLimit = sCfg.HighAlarmLimit;
                KpiSlots[i].HighAlarmColorTag = sCfg.HighAlarmColorTag;
                KpiSlots[i].HighWarnLimit = sCfg.HighWarnLimit;
                KpiSlots[i].HighWarnColorTag = sCfg.HighWarnColorTag;
                KpiSlots[i].LowWarnLimit = sCfg.LowWarnLimit;
                KpiSlots[i].LowWarnColorTag = sCfg.LowWarnColorTag;
                KpiSlots[i].LowAlarmLimit = sCfg.LowAlarmLimit;
                KpiSlots[i].LowAlarmColorTag = sCfg.LowAlarmColorTag;
                KpiSlots[i].DecimalPlacesOverride = sCfg.DecimalPlacesOverride;
                KpiSlots[i].Refresh();
            }

            AutoFuelTargetMapName = profile.TargetFuelMap;
            AutoFuelLambdaMapName = profile.TargetLambdaMap;
            AutoFuelAfrChannelName = profile.AfrChannel;
            AutoFuelStoichAfr = profile.StoichAfr;
            AutoFuelRpmTol = profile.RpmTol;
            AutoFuelXTolModeIndex = profile.AutoFuelXTolModeIndex == 1 ? 1 : 0;
            AutoFuelTpsTol = profile.TpsTol;
            AutoFuelYTolModeIndex = profile.AutoFuelYTolModeIndex == 1 ? 1 : 0;
            AutoFuelPosDeadbandPct = profile.PosDeadband;
            AutoFuelNegDeadbandPct = profile.NegDeadband;
            AutoFuelHoldSec = profile.HoldSec;
            AutoFuelMaxErrPct = profile.MaxErrPct;
            AutoFuelGain = profile.Gain;
            AutoFuelMaxStepPct = profile.MaxStepPct;
            O2ClosedLoopTempParam = profile.O2TempParam ?? string.Empty;
            O2ForceOpenLoopTempC = profile.O2ForceTempC;
            EnableO2TempOverride = false;
            _savedOriginalO2TempThreshold = null;

            AutoFuelSourceModeIndex = profile.AutoFuelSourceModeIndex;
            AutoFuelWidebandUnitIndex = profile.AutoFuelWidebandUnitIndex;
            AutoFuelErrorSourceChannel = !string.IsNullOrWhiteSpace(profile.AutoFuelErrorSourceChannel)
                ? profile.AutoFuelErrorSourceChannel
                : profile.AfrChannel;
            AutoFuelO2CalcModeIndex = profile.AutoFuelO2CalcModeIndex;
            AutoFuelO2TargetRef = profile.AutoFuelO2TargetRef;
            AutoFuelTargetLambdaModeIndex = profile.AutoFuelTargetLambdaModeIndex;
            AutoFuelTargetLambdaSignalName = !string.IsNullOrWhiteSpace(profile.AutoFuelTargetLambdaSignal)
                ? profile.AutoFuelTargetLambdaSignal
                : "lamsol";
            AutoFuelRpmChannel = profile.AutoFuelRpmChannel ?? string.Empty;
            AutoFuelLoadChannel = profile.AutoFuelLoadChannel ?? string.Empty;
            AutoFuelFuelCutChannel = profile.AutoFuelFuelCutChannel ?? string.Empty;
            AutoFuelTempChannel = profile.AutoFuelTempChannel ?? string.Empty;
            AutoFuelMinTempC = profile.AutoFuelMinTempC > -40 ? profile.AutoFuelMinTempC : 65.0;
            AutoFuelTargetRefChannel = profile.AutoFuelTargetRefChannel ?? string.Empty;
            AutoFuelCurrentCalcChannel = profile.AutoFuelCurrentCalcChannel ?? string.Empty;
            AutoFuelSecondaryYChannel = profile.AutoFuelSecondaryYChannel ?? string.Empty;
            AutoFuelMapFuelOutputChannel = profile.AutoFuelMapFuelOutputChannel ?? string.Empty;
            AutoFuelTpsFuelOutputChannel = profile.AutoFuelTpsFuelOutputChannel ?? string.Empty;
            AutoFuelBaroRefChannel = profile.AutoFuelBaroRefChannel ?? string.Empty;
            AutoFuelO2Channel = profile.AutoFuelO2Channel ?? string.Empty;
            AutoFuelClosedLoopFlagChannel = profile.AutoFuelClosedLoopFlagChannel ?? string.Empty;

            KrkteModeIndex = profile.KrkteModeIndex;
            KrkteO2CalcModeIndex = profile.KrkteO2CalcModeIndex;
            KrkteTargetAfr = profile.KrkteTargetAfr > 0 ? profile.KrkteTargetAfr : 14.1;
            KrkteTargetO2Trim = profile.KrkteTargetO2Trim;
            KrkteHoldTimeSec = profile.KrkteHoldTimeSec > 0 ? profile.KrkteHoldTimeSec : 3.0;
            KrkteParamName = string.IsNullOrWhiteSpace(profile.KrkteParamName) ? "KRKTE" : profile.KrkteParamName;
            KrkteRpmChannel = profile.KrkteRpmChannel ?? string.Empty;
            KrkteLoadChannel = profile.KrkteLoadChannel ?? string.Empty;
            KrkteO2TrimChannel = profile.KrkteO2TrimChannel ?? string.Empty;
            KrkteClosedLoopFlagChannel = profile.KrkteClosedLoopFlagChannel ?? string.Empty;

            AutoFuelEnableLogSave = profile.EnableAutoLogSave;
            AutoFuelLogDurationSec = profile.LogDurationSec > 0 ? profile.LogDurationSec : 3.0;
            AutoFuelLogFormatIndex = profile.LogFormatIndex;
            if (!string.IsNullOrWhiteSpace(profile.LogFileNamePattern))
                AutoFuelLogPattern = profile.LogFileNamePattern;
            if (!string.IsNullOrWhiteSpace(profile.LogOutputDirectory))
                AutoFuelLogFolder = profile.LogOutputDirectory;

            if (profile.MapGridFontSize > 0)
            {
                MapGridFontSize = Math.Clamp(profile.MapGridFontSize, 9.0, 20.0);
                MapGridColumnWidth = profile.MapGridColumnWidth > 0
                    ? profile.MapGridColumnWidth
                    : Math.Round(MapGridFontSize * 5.6);
            }
            else
            {
                MapGridFontSize = 12.0;
                MapGridColumnWidth = 68.0;
            }

            SteadyModeIndex = profile.SteadyModeIndex;
            SteadySingleWeightRuleIndex = profile.SteadySingleWeightRuleIndex;
            SteadyLambda = profile.SteadyLambda > 0 ? profile.SteadyLambda : 0.05;
            SteadyHoldSec = profile.SteadyHoldSec > 0 ? profile.SteadyHoldSec : 2.0;
            SteadyXTol = profile.SteadyXTol > 0 ? profile.SteadyXTol : 80.0;
            SteadyXTolModeIndex = profile.SteadyXTolModeIndex == 1 ? 1 : 0;
            SteadyYTol = profile.SteadyYTol > 0 ? profile.SteadyYTol : 2.0;
            SteadyYTolModeIndex = profile.SteadyYTolModeIndex == 1 ? 1 : 0;
            SteadyTargetMapName = !string.IsNullOrWhiteSpace(profile.SteadyTargetMapName) ? profile.SteadyTargetMapName : "KFRLSN";
            SteadyXChannel = profile.SteadyXChannel ?? string.Empty;
            SteadyYChannel = profile.SteadyYChannel ?? string.Empty;
            SteadyErrorSourceModeIndex = profile.SteadyErrorSourceModeIndex;
            SteadyWidebandUnitIndex = profile.SteadyWidebandUnitIndex;
            SteadyErrorChannel = !string.IsNullOrWhiteSpace(profile.SteadyErrorChannel) ? profile.SteadyErrorChannel : "AFR_NTK_415";
            SteadyO2CalcModeIndex = profile.SteadyO2CalcModeIndex;
            SteadyO2TargetRef = profile.SteadyO2TargetRef;
            SteadyStoichAfr = profile.SteadyStoichAfr > 0 ? profile.SteadyStoichAfr : 14.7;
            SteadyTargetLambdaModeIndex = profile.SteadyTargetLambdaModeIndex;
            SteadyTargetLambdaSignal = !string.IsNullOrWhiteSpace(profile.SteadyTargetLambdaSignal) ? profile.SteadyTargetLambdaSignal : "lamsol";
            SteadyTargetLambdaMap = !string.IsNullOrWhiteSpace(profile.SteadyTargetLambdaMap) ? profile.SteadyTargetLambdaMap : "KFLBTS";
            SteadyFuelCutChannel = profile.SteadyFuelCutChannel ?? string.Empty;
            SteadyTempChannel = profile.SteadyTempChannel ?? string.Empty;
            SteadyMinTempC = profile.SteadyMinTempC > -40 ? profile.SteadyMinTempC : 65.0;
            SteadyMaxStepPct = profile.SteadyMaxStepPct > 0 ? profile.SteadyMaxStepPct : 5.0;
            SteadyMaxTotalTrimPct = profile.SteadyMaxTotalTrimPct > 0 ? profile.SteadyMaxTotalTrimPct : 25.0;
            SteadyTargetMinPct = profile.SteadyTargetMinPct;
            SteadyTargetMaxPct = profile.SteadyTargetMaxPct;
            SteadyTargetRefChannel = profile.SteadyTargetRefChannel ?? string.Empty;
            SteadyCurrentCalcChannel = profile.SteadyCurrentCalcChannel ?? string.Empty;
            SteadySecondaryYChannel = profile.SteadySecondaryYChannel ?? string.Empty;
            SteadyMapFuelOutputChannel = profile.SteadyMapFuelOutputChannel ?? string.Empty;
            SteadyTpsFuelOutputChannel = profile.SteadyTpsFuelOutputChannel ?? string.Empty;
            SteadyBaroRefChannel = profile.SteadyBaroRefChannel ?? string.Empty;
            SteadyO2Channel = profile.SteadyO2Channel ?? string.Empty;
            SteadyClosedLoopFlagChannel = profile.SteadyClosedLoopFlagChannel ?? string.Empty;
            EnableSameConditionLimit = profile.EnableSameConditionLimit;
            MaxRecordsPerCondition = profile.MaxRecordsPerCondition > 0 ? profile.MaxRecordsPerCondition : 1;
            EnableMergeNearbyRecords = profile.EnableMergeNearbyRecords;
            MonitorPanelExpandedHeight = profile.MonitorPanelExpandedHeight.HasValue && profile.MonitorPanelExpandedHeight.Value > 0
                ? Math.Clamp(profile.MonitorPanelExpandedHeight.Value, 120.0, 900.0)
                : 192.0;
            MonitorPanelCollapsedHeight = profile.MonitorPanelCollapsedHeight.HasValue && profile.MonitorPanelCollapsedHeight.Value > 0
                ? Math.Clamp(profile.MonitorPanelCollapsedHeight.Value, 48.0, 600.0)
                : 64.0;
            _isInitializingMonitorGrid = true;
            try
            {
                MonitorColumns = profile.MonitorColumns.HasValue ? Math.Clamp(profile.MonitorColumns.Value, 2, 10) : 8;
                MonitorRows = profile.MonitorRows.HasValue ? Math.Clamp(profile.MonitorRows.Value, 1, 6) : 3;
            }
            finally
            {
                _isInitializingMonitorGrid = false;
            }
            RebuildMonitorRowCollections();
            EnableKpiFlagTint = profile.EnableKpiFlagTint ?? true;
            EnableMapLiveTrackingBox = profile.EnableMapLiveTrackingBox ?? true;
            EnableMapErrorHeatmap = profile.EnableMapErrorHeatmap ?? true;
            IsMonitorExpanded = profile.IsMonitorExpanded;
            NavPanelWidth = Math.Clamp(profile.NavPanelWidth > 0 ? profile.NavPanelWidth : 165.0, 130.0, 320.0);
            IsNavCollapsed = profile.IsNavCollapsed;
            if (!string.IsNullOrWhiteSpace(profile.SelectedNavKey))
            {
                int navIdx = Array.FindIndex(NavKeys, k => string.Equals(k, profile.SelectedNavKey, StringComparison.OrdinalIgnoreCase));
                if (navIdx >= 0) SelectedWorkspaceTabIndex = navIdx;
            }
            SamplingReadySec = profile.SamplingReadySec > 0 ? profile.SamplingReadySec : 2.0;
            SamplingRunSec = profile.SamplingRunSec > 0 ? profile.SamplingRunSec : 3.0;
            SamplingMaxRepeatsPerCondition = profile.SamplingMaxRepeatsPerCondition > 0 ? profile.SamplingMaxRepeatsPerCondition : 1;
            SamplingModeIndex = profile.SamplingModeIndex == 1 ? 1 : 0;
            SamplingPointVarA = !string.IsNullOrWhiteSpace(profile.SamplingPointVarA) ? profile.SamplingPointVarA : "nmot_w";
            SamplingPointTolA = profile.SamplingPointTolA.HasValue && profile.SamplingPointTolA.Value >= 0 ? profile.SamplingPointTolA.Value : 50.0;
            SamplingPointTolModeAIndex = profile.SamplingPointTolModeAIndex == 1 ? 1 : 0;
            SamplingPointVarB = !string.IsNullOrWhiteSpace(profile.SamplingPointVarB) ? profile.SamplingPointVarB : "wdkba_w";
            SamplingPointTolB = profile.SamplingPointTolB.HasValue && profile.SamplingPointTolB.Value >= 0 ? profile.SamplingPointTolB.Value : 2.0;
            SamplingPointTolModeBIndex = profile.SamplingPointTolModeBIndex.HasValue ? (profile.SamplingPointTolModeBIndex.Value == 1 ? 1 : 0) : 1;
            EnableSamplingPointA = profile.EnableSamplingPointA ?? true;
            EnableSamplingPointB = profile.EnableSamplingPointB ?? true;
            EnableSamplingPointSpeed = profile.EnableSamplingPointSpeed ?? false;
            SamplingPointVarSpeed = profile.SamplingPointVarSpeed ?? string.Empty;
            SamplingPointTolSpeed = profile.SamplingPointTolSpeed.HasValue && profile.SamplingPointTolSpeed.Value >= 0 ? profile.SamplingPointTolSpeed.Value : 2.0;
            SamplingPointTolModeSpeedIndex = profile.SamplingPointTolModeSpeedIndex == 1 ? 1 : 0;
            RideSpeedChannel = !string.IsNullOrWhiteSpace(profile.RideSpeedChannel) ? profile.RideSpeedChannel : "VehV_v";
            RideUpperTolKmh = profile.RideUpperTolKmh.HasValue && profile.RideUpperTolKmh.Value >= 0 ? Math.Round(profile.RideUpperTolKmh.Value, 1) : 2.0;
            RideLowerTolKmh = profile.RideLowerTolKmh.HasValue && profile.RideLowerTolKmh.Value >= 0 ? Math.Round(profile.RideLowerTolKmh.Value, 1) : 2.0;
            RideTimeTolSec = profile.RideTimeTolSec.HasValue ? Math.Round(Math.Clamp(profile.RideTimeTolSec.Value, 0.0, 5.0), 1) : 1.0;
            RideCountdownSec = profile.RideCountdownSec.HasValue ? Math.Clamp(profile.RideCountdownSec.Value, 0, 30) : 5;
            RideDistanceUnitIndex = profile.RideDistanceUnitIndex == 1 ? 1 : 0;
            RideLastTimeColumnName = profile.RideLastTimeColumnName ?? string.Empty;
            RideLastSpeedColumnName = profile.RideLastSpeedColumnName ?? string.Empty;
            RideStyle.PanelBgColor = profile.RidePanelBgColor ?? DrivingAidStyleSettings.DefaultPanelBgColor;
            RideStyle.GridColor = profile.RideGridColor ?? DrivingAidStyleSettings.DefaultGridColor;
            RideStyle.GridWidth = profile.RideGridWidth ?? DrivingAidStyleSettings.DefaultGridWidth;
            RideStyle.TargetColor = profile.RideTargetColor ?? DrivingAidStyleSettings.DefaultTargetColor;
            RideStyle.TargetWidth = profile.RideTargetWidth ?? DrivingAidStyleSettings.DefaultTargetWidth;
            RideStyle.ToleranceColor = profile.RideToleranceColor ?? DrivingAidStyleSettings.DefaultToleranceColor;
            RideStyle.ToleranceWidth = profile.RideToleranceWidth ?? DrivingAidStyleSettings.DefaultToleranceWidth;
            RideStyle.TrailInColor = profile.RideTrailInColor ?? DrivingAidStyleSettings.DefaultTrailInColor;
            RideStyle.TrailInWidth = profile.RideTrailInWidth ?? DrivingAidStyleSettings.DefaultTrailInWidth;
            RideStyle.BaselineColor = profile.RideBaselineColor ?? DrivingAidStyleSettings.DefaultBaselineColor;
            RideStyle.BaselineWidth = profile.RideBaselineWidth ?? DrivingAidStyleSettings.DefaultBaselineWidth;
            RideStyle.OverviewFillColor = profile.RideOverviewFillColor ?? DrivingAidStyleSettings.DefaultOverviewFillColor;
            RideStyle.OverviewWindowColor = profile.RideOverviewWindowColor ?? DrivingAidStyleSettings.DefaultOverviewWindowColor;
            RideStyle.PriorityPollEnabled = profile.RidePriorityPollEnabled ?? false;
            RideStyle.PriorityPollIntervalMs = profile.RidePriorityPollIntervalMs ?? 0;
            RideStyle.SpeedFilterMode = profile.RideSpeedFilterMode.HasValue && Enum.IsDefined(typeof(SpeedFilterMode), profile.RideSpeedFilterMode.Value)
                ? (SpeedFilterMode)profile.RideSpeedFilterMode.Value
                : SpeedFilterMode.Off;
            RideStyle.SmaWindow = profile.RideSmaWindow ?? 4;
            RideStyle.EmaAlpha = profile.RideEmaAlpha ?? 0.50;
            RideStyle.ApplyFilterToStats = profile.RideApplyFilterToStats ?? false;
            NotifyRideStyleChanged();
            if (!string.IsNullOrWhiteSpace(profile.RideLastRouteFileName))
                TryAutoLoadRouteFile(profile.RideLastRouteFileName, warnIfMissing: true);
            if (profile.SamplingConditions != null && profile.SamplingConditions.Count > 0)
                ReplaceSamplingConditions(profile.SamplingConditions.Select(SamplingConditionItem.FromProfile));
            else
                ReplaceSamplingConditions(SamplingConditionItem.CreateDefaults());
            IsSamplingEnabled = false;
            RefreshAvailableSamplingLists();
            LoadSamplingListByName(profile.SelectedSamplingListName, warnIfMissing: !string.IsNullOrWhiteSpace(profile.SelectedSamplingListName));
            OnPropertyChanged(nameof(AutoFuelSettingsSummary));
            OnPropertyChanged(nameof(SteadySettingsSummary));
            RefreshSteadyRecordsTargetBand();

            AppWindowTitle = $"{_baseAppTitle} - [{profile.ProfileName}]";
            RebuildAutoFuelMapView();
            if (IsOnlineTargetConnected)
                OnSteadyMapsSyncRequested();
            else
                RebuildSteadyMapPreviewView();
            RefreshAutoFuelAxisUnitHints();
            RefreshSteadyAxisUnitHints();
            RefreshCurrentKrkteReadout();
            RefreshO2TempThresholdReadout();
            IsLayoutConfigDirty = false;
            StatusMessage = $"已載入工作站畫面配置：{Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"讀取畫面配置檔失敗：{ex.Message}", "讀取配置失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isLoadingProfile = false;
        }
    }

    public CalibrationParameter? CalibrationMetaLookup(string name) => _target.GetParameterMetadata(name);
    public double[] ReadCurve1DForPreview(string name) => _target.ReadCurve1D(name);
    public double[,] ReadMap2DForPreview(string name) => _target.ReadMap2D(name);

    public void RebuildAutoFuelMapView()
    {
        string mapName = AutoFuelTargetMapName.Trim();
        var meta = _target.GetParameterMetadata(mapName);

        if (IsOnlineTargetConnected && meta != null &&
            (meta.Values2D.Length == 0 || meta.AxisX.Length == 0 || meta.AxisY.Length == 0))
        {
            if (TrySyncParameterFromTarget(meta, out _) && !DiffService.HasPopulatedBaseline(meta))
                DiffService.UpdateParameterBaseline(meta);
        }

        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            AutoFuelMapView = null;
            AutoFuelProgressText = "進度：找不到 2D MAP";
            return;
        }

        double[,] vals;
        try { vals = _target.ReadMap2D(meta.Name); }
        catch { vals = meta.Values2D; }

        if (vals.GetLength(0) == 0 || vals.GetLength(1) == 0)
        {
            AutoFuelMapView = null;
            AutoFuelProgressText = $"進度：找不到 {meta.Name} 數值";
            return;
        }
        int rows = vals.GetLength(0);
        int cols = vals.GetLength(1);

        var dt = new DataTable();
        dt.Columns.Add(new DataColumn("YAxisCol", typeof(string))
        {
            Caption = $"Y\\X ({meta.UnitY}\\{meta.UnitX})",
            ReadOnly = true
        });
        for (int c = 0; c < cols; c++)
        {
            string xHdr = c < meta.AxisX.Length ? meta.AxisX[c].ToString("G5", CultureInfo.InvariantCulture) : $"X{c}";
            dt.Columns.Add(new DataColumn($"X_{c}", typeof(double)) { Caption = xHdr });
        }

        for (int r = 0; r < rows; r++)
        {
            var row = dt.NewRow();
            row[0] = (meta.AxisY != null && r < meta.AxisY.Length)
                ? meta.AxisY[r].ToString("G5", CultureInfo.InvariantCulture)
                : $"Y{r}";
            for (int c = 0; c < cols; c++)
                row[c + 1] = Math.Round(vals[r, c], 4);
            dt.Rows.Add(row);
        }

        AutoFuelMapView = dt.DefaultView;
        int totalCells = rows * cols;
        AutoFuelProgressText = $"進度：{AutoCalibrator.CompletedCellCount} / {totalCells} 格已達標";
        AutoFuelVisualVersion++;
    }

    protected void RefreshCurrentKrkteReadout()
    {
        string pName = (KrkteParamName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(pName))
        {
            CurrentKrkteValue = 0;
            IsKrkteNonScalar = false;
            CurrentKrkteDisplay = "—";
            return;
        }

        try
        {
            var meta = _target.GetParameterMetadata(pName);
            if (meta == null)
            {
                CurrentKrkteValue = 0;
                IsKrkteNonScalar = false;
                CurrentKrkteDisplay = "— (未找到)";
                return;
            }

            if (meta.Kind == DcmBlockKind.Festwert)
            {
                IsKrkteNonScalar = false;
                double val = _target.ReadScalar(meta.Name);
                CurrentKrkteValue = val;
                CurrentKrkteDisplay = val.ToString("F6", CultureInfo.InvariantCulture);
            }
            else if (meta.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
            {
                IsKrkteNonScalar = true;
                double[] arr = _target.ReadCurve1D(meta.Name);
                double mean = arr.Length > 0 ? arr.Average() : 0;
                CurrentKrkteValue = mean;
                CurrentKrkteDisplay = $"Curve [{arr.Length}] (均值 {mean:F4})";
            }
            else
            {
                IsKrkteNonScalar = true;
                double[,] map = _target.ReadMap2D(meta.Name);
                int r = map.GetLength(0);
                int c = map.GetLength(1);
                double sum = 0;
                int cnt = r * c;
                for (int i = 0; i < r; i++)
                    for (int j = 0; j < c; j++)
                        sum += map[i, j];
                double mean = cnt > 0 ? sum / cnt : 0;
                CurrentKrkteValue = mean;
                CurrentKrkteDisplay = $"MAP [{r}×{c}] (均值 {mean:F4})";
            }
        }
        catch
        {
            CurrentKrkteValue = 0;
            IsKrkteNonScalar = false;
            CurrentKrkteDisplay = "—";
        }
    }

    protected void RefreshO2TempThresholdReadout()
    {
        string pName = (O2ClosedLoopTempParam ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(pName))
        {
            O2TempCurrentValueDisplay = "—";
            return;
        }

        try
        {
            var meta = _target.GetParameterMetadata(pName);
            if (meta == null || meta.Kind != DcmBlockKind.Festwert)
            {
                O2TempCurrentValueDisplay = "—";
                return;
            }
            double val = _target.ReadScalar(meta.Name);
            string unit = string.IsNullOrWhiteSpace(meta.UnitW) ? "°C" : meta.UnitW;
            O2TempCurrentValueDisplay = $"{val:F1} {unit}";
        }
        catch
        {
            O2TempCurrentValueDisplay = "—";
        }
    }

    [RelayCommand]
    private void ToggleKrkteSampling()
    {
        RefreshCurrentKrkteReadout();
        KrkteAdvisor.Mode = KrkteModeIndex == 0 ? KrkteRefMode.ExternalAfr : KrkteRefMode.ClosedLoopO2;
        KrkteAdvisor.O2Mode = KrkteO2CalcModeIndex == 1 ? O2CalcMode.Percentage : O2CalcMode.Ratio;
        KrkteAdvisor.TargetAfr = KrkteTargetAfr;
        KrkteAdvisor.TargetO2Trim = KrkteTargetO2Trim;
        KrkteAdvisor.HoldTimeSec = KrkteHoldTimeSec;

        IsKrkteSampling = !IsKrkteSampling;
        KrkteAdvisor.IsSampling = IsKrkteSampling;
        KrkteAdvisorStatus = KrkteAdvisor.StatusText;
    }

    [RelayCommand]
    private void ClearKrkteSamples()
    {
        KrkteAdvisor.ClearSamples();
        SuggestedKrkteDisplay = "—";
        AverageKrkteDisplay = "—";
        KrkteAdvisorStatus = KrkteAdvisor.StatusText;
    }

    [RelayCommand]
    private void SwapSteadyAxes()
    {
        (SteadyXChannel, SteadyYChannel) = (SteadyYChannel, SteadyXChannel);
        (SteadyXTol, SteadyYTol) = (SteadyYTol, SteadyXTol);
        (SteadyXTolModeIndex, SteadyYTolModeIndex) = (SteadyYTolModeIndex, SteadyXTolModeIndex);
        (SteadyXUnitHint, SteadyYUnitHint) = (SteadyYUnitHint, SteadyXUnitHint);
        string xUnit = SteadyXTolModeIndex == 1 ? "%" : SteadyXUnitHint;
        string yUnit = SteadyYTolModeIndex == 1 ? "%" : SteadyYUnitHint;
        StatusMessage = $"已對調定速標定 X / Y 軸：X={SteadyXChannel} (±{SteadyXTol}{xUnit}), Y={SteadyYChannel} (±{SteadyYTol}{yUnit})";
    }

    [RelayCommand]
    private void ToggleAutoSteadyRecord()
    {
        IsAutoSteadyDetecting = !IsAutoSteadyDetecting;
        SteadyCalibrator.ResetSteadyBuffer();
        SteadyStatusBanner = IsAutoSteadyDetecting
            ? "🟡 已啟動自動偵測穩態記錄（滿足維持時間將自動新增/處理穩態點）"
            : "已暫停自動偵測穩態記錄";
    }

    [RelayCommand]
    private void DeleteSelectedSteadyRecord()
    {
        if (SelectedSteadyRecord == null) return;
        SteadyCalibrator.Records.Remove(SelectedSteadyRecord);
        SelectedSteadyRecord = null;
        SteadyStatusBanner = $"已刪除選取定速點（剩餘 {SteadyCalibrator.Records.Count} 筆）";
    }

    [RelayCommand]
    private void ClearSteadyRecords()
    {
        SteadyCalibrator.Records.Clear();
        SteadyCalibrator.ResetSnapshot();
        RebuildSteadyMapPreviewView();
        IsSteadyDirty = false;
        SteadyStatusBanner = "已清空定速紀錄與求解預覽";
    }

    [RelayCommand]
    private void CopySteadyRecords()
    {
        if (SteadyCalibrator.Records.Count == 0)
        {
            StatusMessage = "定速紀錄清單目前為空，無可複製內容。";
            return;
        }
        Clipboard.SetText(SteadyRecordExportHelper.FormatRecordsAsTsv(SteadyCalibrator.Records, isAutoFuel: false));
        StatusMessage = $"已複製 {SteadyCalibrator.Records.Count} 筆定速紀錄至剪貼簿（TSV 格式，可直接貼上 Excel）";
    }

    [RelayCommand]
    private void ExportSteadyRecordsCsv()
    {
        if (SteadyCalibrator.Records.Count == 0)
        {
            StatusMessage = "定速紀錄清單目前為空，無可匯出內容。";
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "匯出定速多點標定紀錄 (CSV)",
            Filter = "CSV 檔案 (*.csv)|*.csv",
            FileName = $"SteadyPoints_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, SteadyRecordExportHelper.FormatRecordsAsCsv(SteadyCalibrator.Records, isAutoFuel: false), new System.Text.UTF8Encoding(true));
        IsSteadyDirty = false;
        StatusMessage = $"已匯出 {SteadyCalibrator.Records.Count} 筆定速紀錄至 {Path.GetFileName(dlg.FileName)}";
    }

    [RelayCommand]
    private void DeleteSelectedAutoFuelRecord()
    {
        if (SelectedAutoFuelRecord == null) return;
        AutoFuelRecords.Remove(SelectedAutoFuelRecord);
        SelectedAutoFuelRecord = null;
        StatusMessage = $"已刪除選取自動標定紀錄（剩餘 {AutoFuelRecords.Count} 筆）";
    }

    [RelayCommand]
    private void ClearAutoFuelRecords()
    {
        AutoFuelRecords.Clear();
        SelectedAutoFuelRecord = null;
        IsAutoFuelDirty = false;
        StatusMessage = "已清空自動基礎油量標定紀錄清單";
    }

    [RelayCommand]
    private void CopyAutoFuelRecords()
    {
        if (AutoFuelRecords.Count == 0)
        {
            StatusMessage = "自動標定紀錄清單目前為空，無可複製內容。";
            return;
        }
        Clipboard.SetText(SteadyRecordExportHelper.FormatRecordsAsTsv(AutoFuelRecords, isAutoFuel: true));
        StatusMessage = $"已複製 {AutoFuelRecords.Count} 筆自動標定紀錄至剪貼簿（TSV 格式，可直接貼上 Excel）";
    }

    [RelayCommand]
    private void ExportAutoFuelRecordsCsv()
    {
        if (AutoFuelRecords.Count == 0)
        {
            StatusMessage = "自動標定紀錄清單目前為空，無可匯出內容。";
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "匯出自動基礎油量標定紀錄 (CSV)",
            Filter = "CSV 檔案 (*.csv)|*.csv",
            FileName = $"AutoFuelLog_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, SteadyRecordExportHelper.FormatRecordsAsCsv(AutoFuelRecords, isAutoFuel: true), new System.Text.UTF8Encoding(true));
        IsAutoFuelDirty = false;
        StatusMessage = $"已匯出 {AutoFuelRecords.Count} 筆自動標定紀錄至 {Path.GetFileName(dlg.FileName)}";
    }

    [RelayCommand]
    private void SolveSteadyLeastSquares() => RunSteadyRidgeSolve(updateBanner: true);

    private void RunSteadyRidgeSolve(bool updateBanner)
    {
        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            if (updateBanner)
                SteadyStatusBanner = $"找不到 2D 目標 MAP：{SteadyTargetMapName}";
            return;
        }

        double[,] curMap = _target.ReadMap2D(meta.Name);
        int rows = curMap.GetLength(0);
        int cols = curMap.GetLength(1);
        SteadyCalibrator.EnsureSnapshot(meta.Name, curMap);
        SteadyCalibrator.SolveRidgeLeastSquares(
            rows, cols, SteadyLambda, SteadyMaxTotalTrimPct,
            EnableMergeNearbyRecords, meta.AxisX, meta.AxisY,
            SteadyXTol, SteadyYTol,
            (AxisToleranceMode)SteadyXTolModeIndex, (AxisToleranceMode)SteadyYTolModeIndex);
        RefreshSteadyRecordsTargetBand();
        RebuildSteadyMapPreviewView();

        if (updateBanner)
        {
            var resList = SteadyCalibrator.Records
                .Where(r => r.IsEnabled && r.PredictedResidualPct.HasValue)
                .Select(r => Math.Abs(r.PredictedResidualPct!.Value))
                .ToList();
            int activeCount = SteadyCalibrator.Records.Count(r => r.IsEnabled);
            int eqCount = SteadyCalibrator.LastSolvedEquationCount;
            string eqText = EnableMergeNearbyRecords && eqCount != activeCount
                ? $"原始 {activeCount} 筆 → 合併為 {eqCount} 組"
                : $"參與 {activeCount} 筆定速點";
            double avgAbsRes = resList.Count > 0 ? resList.Average() : 0;
            if (eqCount > 0) IsSteadyDirty = true;
            SteadyStatusBanner = $"🧮 聯立求解完成（{eqText}，λ={SteadyLambda:G3}，平均預估殘差 {avgAbsRes:F2}%），請檢視下方預覽後按「套用建議至 MAP」";
        }
    }

    [RelayCommand]
    private void ProjectSecondaryTablePreview()
    {
        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            SteadyStatusBanner = $"找不到 2D 目標 MAP：{SteadyTargetMapName}";
            return;
        }

        double[,] curMap = _target.ReadMap2D(meta.Name);
        SteadyCalibrator.EnsureSnapshot(meta.Name, curMap);

        double? baroRef = null;
        if (!string.IsNullOrWhiteSpace(SteadyBaroRefChannel))
        {
            var ch = DaqChannels.FirstOrDefault(c => string.Equals(c.Name, SteadyBaroRefChannel.Trim(), StringComparison.OrdinalIgnoreCase));
            if (ch != null && ch.CurrentValue > 0)
                baroRef = ch.CurrentValue;
        }

        double[,]? mainRefMap = null;
        double[]? mainAxisX = null;
        string mainName = AutoFuelTargetMapName.Trim();
        if (!string.IsNullOrWhiteSpace(mainName) && !string.Equals(mainName, meta.Name, StringComparison.OrdinalIgnoreCase))
        {
            var mainMeta = _target.GetParameterMetadata(mainName);
            if (mainMeta != null && mainMeta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
            {
                mainRefMap = _target.ReadMap2D(mainMeta.Name);
                mainAxisX = mainMeta.AxisX;
            }
        }

        var result = SteadyCalibrator.ProjectSecondaryTable(
            curMap, meta.AxisX, meta.AxisY, SteadyLambda, SteadyMaxTotalTrimPct, baroRef, mainRefMap, mainAxisX);

        if (result.UsedPointCount == 0)
        {
            SteadyStatusBanner = "⚠️ 無可用實測點進行副表投影（請先記錄包含負壓基礎油量輸出或目標基準值的定速點）";
            return;
        }

        if (SteadyMapPreviewModeIndex != (int)SteadyMapPreviewMode.PredictedNewValue)
            SteadyMapPreviewModeIndex = (int)SteadyMapPreviewMode.PredictedNewValue;
        else
            RebuildSteadyMapPreviewView();

        SteadyPreviewVisualVersion++;
        IsSteadyDirty = true;
        SteadyStatusBanner = $"📐 副表投影預覽完成（採用 {result.UsedPointCount} 筆實測點，飽和區平推 {result.ClampedCellCount} 格以紫底標示；確認後按「✔ 套用建議至 MAP」才寫入 ECU）";
    }

    [RelayCommand]
    private void ApplySteadyDeltaToMap()
    {
        if (!EnsureCanEditCalibration()) return;
        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            SteadyStatusBanner = $"找不到 2D 目標 MAP：{SteadyTargetMapName}";
            return;
        }

        if (SteadyCalibrator.LastSolvedDeltaPct == null && SteadyCalibrator.LastProjectedValueMap == null)
            SolveSteadyLeastSquares();

        double[,]? delta = SteadyCalibrator.LastSolvedDeltaPct;
        double[,]? projMap = SteadyCalibrator.LastProjectedValueMap;
        if (delta == null && projMap == null) return;

        double[,] beforeMap = _target.ReadMap2D(meta.Name);
        int rows = beforeMap.GetLength(0);
        int cols = beforeMap.GetLength(1);
        bool hasProj = projMap != null && projMap.GetLength(0) == rows && projMap.GetLength(1) == cols;
        if (!hasProj && (delta == null || delta.GetLength(0) != rows || delta.GetLength(1) != cols))
        {
            SteadyStatusBanner = "目標 MAP 維度與求解結果不相符，請重新求解。";
            return;
        }

        SteadyCalibrator.EnsureSnapshot(meta.Name, beforeMap);
        double[,] baseSnapshot = SteadyCalibrator.InitialMapSnapshot ?? beforeMap;
        double[,] afterMap = new double[rows, cols];
        int changedCells = 0;

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                double candidate;
                if (hasProj)
                {
                    candidate = projMap![r, c];
                }
                else
                {
                    double dPct = delta![r, c];
                    if (Math.Abs(dPct) < 1e-4)
                    {
                        afterMap[r, c] = beforeMap[r, c];
                        continue;
                    }
                    candidate = beforeMap[r, c] * (1.0 + dPct / 100.0);
                }

                double baseVal = baseSnapshot[r, c];
                if (Math.Abs(baseVal) > 1e-9)
                {
                    double minV = baseVal * (1.0 - SteadyMaxTotalTrimPct / 100.0);
                    double maxV = baseVal * (1.0 + SteadyMaxTotalTrimPct / 100.0);
                    if (minV > maxV) (minV, maxV) = (maxV, minV);
                    candidate = Math.Clamp(candidate, minV, maxV);
                }
                afterMap[r, c] = Math.Round(candidate, 4);
                if (Math.Abs(afterMap[r, c] - beforeMap[r, c]) > 1e-6)
                    changedCells++;
            }
        }

        if (changedCells == 0)
        {
            SteadyStatusBanner = "無顯著變動格點需要寫入。";
            return;
        }

        _target.WriteMap2D(meta.Name, afterMap);
        UndoRedo.Record2DChange(meta.Name, meta.Kind, beforeMap, afterMap, "定速多點聯立求解修正");
        RefreshDiffList();
        DirtyVersion++;
        RebuildAutoFuelMapView();
        RebuildSteadyMapPreviewView();
        RaiseMapDataUpdated(meta.Name);
        if (string.Equals(SelectedParameterName, meta.Name, StringComparison.OrdinalIgnoreCase))
            LoadSelectedParameterToEditor(meta.Name);

        IsSteadyDirty = false;
        SteadyStatusBanner = $"✔ 已套用聯立修正至 {meta.Name}（共更新 {changedCells} 格，可按 Ctrl+Z 復原）";
        StatusMessage = SteadyStatusBanner;
    }

    [RelayCommand]
    private void ApplySelectedSteadyPoint()
    {
        if (!EnsureCanEditCalibration()) return;
        if (SelectedSteadyRecord == null)
        {
            SteadyStatusBanner = "請先於清單選取一筆定速點。";
            return;
        }

        ApplySingleSteadyPointToMap(SelectedSteadyRecord, "手動單點權重寫入");
    }

    protected bool ApplySingleSteadyPointToMap(SteadyPointRecord point, string actionLabel)
    {
        point.UpdateTargetBandStatus(SteadyTargetMinPct, SteadyTargetMaxPct);
        if (BilinearLeastSquaresCalibrator.IsWithinTargetBand(point.ErrorPct, SteadyTargetMinPct, SteadyTargetMaxPct))
        {
            double lo = Math.Min(SteadyTargetMinPct, SteadyTargetMaxPct);
            double hi = Math.Max(SteadyTargetMinPct, SteadyTargetMaxPct);
            SteadyStatusBanner = $"✔ 已達標（誤差 {point.ErrorPct:+0.00;-0.00;0.00}% 落於 [{lo:+0.00;-0.00;0.00}%, {hi:+0.00;-0.00;0.00}%]），不重複寫入 MAP";
            return false;
        }

        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            SteadyStatusBanner = $"找不到 2D 目標 MAP：{SteadyTargetMapName}";
            return false;
        }

        double[,] beforeMap = _target.ReadMap2D(meta.Name);
        int rows = beforeMap.GetLength(0);
        int cols = beforeMap.GetLength(1);
        SteadyCalibrator.EnsureSnapshot(meta.Name, beforeMap);
        double[,] baseSnapshot = SteadyCalibrator.InitialMapSnapshot ?? beforeMap;

        var rule = SteadySingleWeightRuleIndex == 1
            ? SinglePointWeightRule.NormalizedProjection
            : SinglePointWeightRule.Proportional;
        double[,] stepDelta = BilinearLeastSquaresCalibrator.ComputeSinglePointDelta(
            rows, cols, point, rule, SteadyGain, SteadyMaxStepPct);

        double[,] afterMap = new double[rows, cols];
        int changed = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                double dPct = stepDelta[r, c];
                if (Math.Abs(dPct) < 1e-4)
                {
                    afterMap[r, c] = beforeMap[r, c];
                    continue;
                }
                double candidate = beforeMap[r, c] * (1.0 + dPct / 100.0);
                double baseVal = baseSnapshot[r, c];
                if (Math.Abs(baseVal) > 1e-9)
                {
                    double minV = baseVal * (1.0 - SteadyMaxTotalTrimPct / 100.0);
                    double maxV = baseVal * (1.0 + SteadyMaxTotalTrimPct / 100.0);
                    if (minV > maxV) (minV, maxV) = (maxV, minV);
                    candidate = Math.Clamp(candidate, minV, maxV);
                }
                afterMap[r, c] = Math.Round(candidate, 4);
                if (Math.Abs(afterMap[r, c] - beforeMap[r, c]) > 1e-6)
                    changed++;
            }
        }

        if (changed == 0) return false;

        _target.WriteMap2D(meta.Name, afterMap);
        UndoRedo.Record2DChange(meta.Name, meta.Kind, beforeMap, afterMap, actionLabel);
        RefreshDiffList();
        DirtyVersion++;
        RebuildAutoFuelMapView();
        RebuildSteadyMapPreviewView();
        RaiseMapDataUpdated(meta.Name);
        if (string.Equals(SelectedParameterName, meta.Name, StringComparison.OrdinalIgnoreCase))
            LoadSelectedParameterToEditor(meta.Name);

        SteadyStatusBanner = $"✔ 已套用單點權重修正至 {meta.Name}（{changed} 格，誤差 {point.ErrorPct:+0.00;-0.00;0.00}%）";
        return true;
    }

    public void RebuildSteadyMapPreviewView()
    {
        try
        {
            string mapName = SteadyTargetMapName.Trim();
            if (string.IsNullOrWhiteSpace(mapName))
            {
                SteadyMapPreviewView = null;
                return;
            }

            var meta = _target.GetParameterMetadata(mapName);
            if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
            {
                SteadyMapPreviewView = null;
                SteadyStatusBanner = $"⚠️ 找不到 2D 目標 MAP：{mapName}";
                return;
            }

            double[,] curMap = _target.ReadMap2D(meta.Name);
            int rows = curMap.GetLength(0);
            int cols = curMap.GetLength(1);
            if (rows == 0 || cols == 0)
            {
                SteadyMapPreviewView = null;
                string msg = $"⚠️ 目標 MAP「{meta.Name}」無有效 2D 資料 ({rows}×{cols})，請確認是否已從 INCA WP 同步。";
                SteadyStatusBanner = msg;
                StatusMessage = msg;
                return;
            }

            double[,]? delta = SteadyCalibrator.LastSolvedDeltaPct;
            double[,]? weight = SteadyCalibrator.LastAccumulatedWeight;
            double[,]? projMap = SteadyCalibrator.LastProjectedValueMap;
            bool hasProj = projMap != null && projMap.GetLength(0) == rows && projMap.GetLength(1) == cols;

            // 使用唯一內部鍵值 C0, C1... 作為 ColumnName，避免 X 軸接近值重複觸發 DuplicateNameException
            var dt = new DataTable();
            dt.Columns.Add(new DataColumn("RowAxisCol", typeof(string)) { Caption = "Y \\ X", ReadOnly = true });
            for (int c = 0; c < cols; c++)
            {
                string hdr = c < meta.AxisX.Length ? meta.AxisX[c].ToString("G5", CultureInfo.InvariantCulture) : $"C{c}";
                dt.Columns.Add(new DataColumn($"C{c}", typeof(string)) { Caption = hdr, ReadOnly = true });
            }

            var mode = (SteadyMapPreviewMode)SteadyMapPreviewModeIndex;
            for (int r = 0; r < rows; r++)
            {
                var row = dt.NewRow();
                row[0] = r < meta.AxisY.Length ? meta.AxisY[r].ToString("G5", CultureInfo.InvariantCulture) : $"R{r}";
                for (int c = 0; c < cols; c++)
                {
                    double d = (delta != null && r < delta.GetLength(0) && c < delta.GetLength(1)) ? delta[r, c] : 0;
                    double w = (weight != null && r < weight.GetLength(0) && c < weight.GetLength(1)) ? weight[r, c] : 0;
                    bool isSat = SteadyCalibrator.IsCellSaturatedClamped(r, c);
                    row[c + 1] = mode switch
                    {
                        SteadyMapPreviewMode.AccumulatedWeight => w > 1e-4 ? w.ToString("F2", CultureInfo.InvariantCulture) : (isSat ? "飽和平推" : "—"),
                        SteadyMapPreviewMode.PredictedNewValue => hasProj
                            ? projMap![r, c].ToString("G6", CultureInfo.InvariantCulture)
                            : Math.Round(curMap[r, c] * (1.0 + d / 100.0), 4).ToString("G6", CultureInfo.InvariantCulture),
                        _ => Math.Abs(d) > 1e-4 ? d.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + "%" : "0.00%"
                    };
                }
                dt.Rows.Add(row);
            }

            SteadyMapPreviewView = dt.DefaultView;
            SteadyPreviewVisualVersion++;
        }
        catch (Exception ex)
        {
            SteadyMapPreviewView = null;
            string errMsg = $"⚠️ 建立 2D MAP 預覽失敗 ({SteadyTargetMapName.Trim()})：{ex.Message}";
            SteadyStatusBanner = errMsg;
            StatusMessage = errMsg;
        }
    }

    [RelayCommand]
    private void ProjectAutoFuelSecondaryTablePreview()
    {
        string targetName = AutoFuelTargetMapName.Trim();
        var meta = _target.GetParameterMetadata(targetName);
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            AutoFuelStatusBanner = $"⚠️ 找不到 2D 目標 MAP：{targetName}";
            return;
        }

        double[,] curMap = _target.ReadMap2D(meta.Name);
        if (curMap.GetLength(0) == 0 || curMap.GetLength(1) == 0)
        {
            AutoFuelStatusBanner = $"⚠️ 目標 MAP「{meta.Name}」無有效 2D 資料，請確認已從 INCA WP 同步。";
            return;
        }

        SteadyCalibrator.EnsureSnapshot(meta.Name, curMap);

        double? baroRef = null;
        if (!string.IsNullOrWhiteSpace(AutoFuelBaroRefChannel))
        {
            var ch = DaqChannels.FirstOrDefault(c => string.Equals(c.Name, AutoFuelBaroRefChannel.Trim(), StringComparison.OrdinalIgnoreCase));
            if (ch != null && ch.CurrentValue > 0)
                baroRef = ch.CurrentValue;
        }

        double[,]? mainRefMap = null;
        double[]? mainAxisX = null;
        string steadyMainName = SteadyTargetMapName.Trim();
        if (!string.IsNullOrWhiteSpace(steadyMainName) && !string.Equals(steadyMainName, meta.Name, StringComparison.OrdinalIgnoreCase))
        {
            var mainMeta = _target.GetParameterMetadata(steadyMainName);
            if (mainMeta != null && mainMeta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
            {
                mainRefMap = _target.ReadMap2D(mainMeta.Name);
                mainAxisX = mainMeta.AxisX;
            }
        }

        var result = SteadyCalibrator.ProjectSecondaryTable(
            curMap, meta.AxisX, meta.AxisY, SteadyLambda, SteadyMaxTotalTrimPct, baroRef, mainRefMap, mainAxisX);

        if (result.UsedPointCount == 0)
        {
            AutoFuelStatusBanner = "⚠️ 無可用實測點進行副表投影（請先在自動標定或定速標定中累積包含主表輸出或目標基準值的點位）";
            return;
        }

        // 將結果同步顯示至「定速多點標定」2D 預覽檢視（避免觸發 OnSteadyMapsSyncRequested 覆寫投影結果）
        _suppressSteadyMapSync = true;
        try
        {
            SteadyTargetMapName = meta.Name;
            SteadyMapPreviewModeIndex = (int)SteadyMapPreviewMode.PredictedNewValue;
            RebuildSteadyMapPreviewView();
            SelectedWorkspaceTabIndex = 4;
        }
        finally
        {
            _suppressSteadyMapSync = false;
        }

        string msg = $"📐 副表投影預覽完成（目標 {meta.Name}，採用 {result.UsedPointCount} 筆實測點，飽和區平推 {result.ClampedCellCount} 格以紫底標示；檢視確認後按「✔ 套用建議至 MAP」才寫入 ECU）";
        AutoFuelStatusBanner = msg;
        SteadyStatusBanner = msg;
        StatusMessage = msg;
    }

    [RelayCommand]
    private void SwapAutoFuelAxes()
    {
        (AutoFuelRpmChannel, AutoFuelLoadChannel) = (AutoFuelLoadChannel, AutoFuelRpmChannel);
        (AutoFuelRpmTol, AutoFuelTpsTol) = (AutoFuelTpsTol, AutoFuelRpmTol);
        (AutoFuelXTolModeIndex, AutoFuelYTolModeIndex) = (AutoFuelYTolModeIndex, AutoFuelXTolModeIndex);
        (AutoFuelXUnitHint, AutoFuelYUnitHint) = (AutoFuelYUnitHint, AutoFuelXUnitHint);
        string xUnit = AutoFuelXTolModeIndex == 1 ? "%" : AutoFuelXUnitHint;
        string yUnit = AutoFuelYTolModeIndex == 1 ? "%" : AutoFuelYUnitHint;
        StatusMessage = $"已對調 X / Y 軸來源與容許差：X={AutoFuelRpmChannel} (±{AutoFuelRpmTol}{xUnit}), Y={AutoFuelLoadChannel} (±{AutoFuelTpsTol}{yUnit})";
    }

    [RelayCommand]
    private void ToggleAutoFuelCalibration()
    {
        if (!EnsureCanEditCalibration()) return;
        SyncAutoFuelConfigFromUi();
        IsAutoFuelCalRunning = !IsAutoFuelCalRunning;
        AutoCalibrator.Config.IsRunning = IsAutoFuelCalRunning;

        if (IsAutoFuelCalRunning)
        {
            SelectedParameterName = AutoFuelTargetMapName;
            StatusMessage = $"已啟動自動基礎油量標定：目標表 {AutoFuelTargetMapName}，參考 Lambda 表 {AutoFuelLambdaMapName}";
        }
        else
        {
            StatusMessage = "已暫停自動基礎油量標定";
        }
    }

    [RelayCommand]
    private void ResetAutoFuelProgress()
    {
        AutoCalibrator.ResetProgress();
        AutoFuelStatusBanner = AutoCalibrator.StatusBanner;
        RebuildAutoFuelMapView();
        DirtyVersion++;
    }

    [RelayCommand]
    private void ToggleO2TempOverride()
    {
        string paramName = O2ClosedLoopTempParam.Trim();
        if (string.IsNullOrWhiteSpace(paramName))
        {
            EnableO2TempOverride = false;
            StatusMessage = "請先選擇或輸入閉迴路溫度門檻參數名稱。";
            return;
        }

        try
        {
            if (EnableO2TempOverride)
            {
                if (_savedOriginalO2TempThreshold == null)
                {
                    _savedOriginalO2TempThreshold = _target.ReadScalar(paramName);
                }

                _target.WriteScalar(paramName, O2ForceOpenLoopTempC);
                StatusMessage = $"已啟用強制開迴路：{paramName} 設為 {O2ForceOpenLoopTempC:F1}（已備份原值 {_savedOriginalO2TempThreshold:F1}）";
            }
            else if (_savedOriginalO2TempThreshold.HasValue)
            {
                double restoreVal = _savedOriginalO2TempThreshold.Value;
                _target.WriteScalar(paramName, restoreVal);
                _savedOriginalO2TempThreshold = null;
                StatusMessage = $"已取消強制開迴路並還原 {paramName} 為 {restoreVal:F1}";
            }

            RefreshO2TempThresholdReadout();
            RefreshDiffList();
            DirtyVersion++;
        }
        catch (Exception ex)
        {
            EnableO2TempOverride = !EnableO2TempOverride;
            MessageBox.Show($"寫入閉迴路溫度門檻失敗（請確認參數 {paramName} 是否已載入）：\n{ex.Message}",
                "閉迴路溫度門檻控制", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void ToggleEcuO2ClosedLoop()
    {
        string paramName = O2ClosedLoopTempParam.Trim();
        if (string.IsNullOrWhiteSpace(paramName)) return;

        try
        {
            if (!IsEcuO2ClosedLoopEnabled)
            {
                if (_savedOriginalO2TempThreshold == null)
                {
                    double orig = _target.ReadScalar(paramName);
                    _savedOriginalO2TempThreshold = orig < 130.0 ? orig : 40.0;
                }

                _target.WriteScalar(paramName, O2ForceOpenLoopTempC);
                StatusMessage = $"已將 {paramName} 設為 {O2ForceOpenLoopTempC:F1} °C（強制開迴路 Open-Loop，已備份原值 {_savedOriginalO2TempThreshold:F1} °C）";
            }
            else
            {
                double restoreVal = _savedOriginalO2TempThreshold ?? 40.0;
                _target.WriteScalar(paramName, restoreVal);
                StatusMessage = $"已將 {paramName} 還原為 {restoreVal:F1} °C（恢復 ECU 含氧閉迴路）";
            }

            RefreshO2TempThresholdReadout();
            RefreshDiffList();
            DirtyVersion++;
        }
        catch (Exception ex)
        {
            IsEcuO2ClosedLoopEnabled = !IsEcuO2ClosedLoopEnabled;
            MessageBox.Show($"切換閉迴路溫度門檻失敗（請確認參數 {paramName} 是否已載入）：\n{ex.Message}",
                "閉迴路溫度門檻控制", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void SmoothAutoFuelMap() => RunSmoothModeA(0, 0, 0, 0, hasSelection: false);

    public void RunSmoothModeA(int minR, int maxR, int minC, int maxC, bool hasSelection)
    {
        if (!EnsureCanEditCalibration()) return;
        if (AutoCalibrator.CompletedCellCount == 0)
        {
            MessageBox.Show("目前尚無已達標（亮綠色）的錨點格點。\n請先完成部分工況點自動標定後，或改用「B:圈選自由平滑」。",
                "方式 A：錨定平滑", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var meta = _target.GetParameterMetadata(AutoFuelTargetMapName.Trim());
        if (meta == null) return;

        double[,] beforeMap = _target.ReadMap2D(meta.Name);
        if (!hasSelection)
        {
            minR = 0; maxR = beforeMap.GetLength(0) - 1;
            minC = 0; maxC = beforeMap.GetLength(1) - 1;
        }

        int changed = AutoCalibrator.SmoothMapRegion(_target, minR, maxR, minC, maxC, lockCompletedAnchors: true, iterations: 2, blendStrength: 0.7);
        if (changed > 0)
        {
            double[,] afterMap = _target.ReadMap2D(meta.Name);
            UndoRedo.Record2DChange(meta.Name, meta.Kind, beforeMap, afterMap, "方式 A 錨定平滑");
        }
        SyncAfterAutoFuelMapChange();
        string scope = hasSelection ? $"圈選區 [{minR + 1}..{maxR + 1}, {minC + 1}..{maxC + 1}]" : "全表";
        StatusMessage = $"[方式 A 錨定平滑] 已處理 {scope}（鎖定綠格不變，平滑過渡 {changed} 格並寫入目標）";
    }

    public void RunSmoothModeB(int minR, int maxR, int minC, int maxC, bool hasSelection)
    {
        if (!EnsureCanEditCalibration()) return;
        if (!hasSelection)
        {
            MessageBox.Show("請先用滑鼠在下方 MAP 表格拖曳圈選要局部平滑的範圍（建議至少 2×2、3×3 或單列/單欄 ≥ 3 格）。",
                "方式 B：圈選區自由平滑", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var meta = _target.GetParameterMetadata(AutoFuelTargetMapName.Trim());
        if (meta == null) return;

        double[,] beforeMap = _target.ReadMap2D(meta.Name);
        int changed = AutoCalibrator.SmoothMapRegion(_target, minR, maxR, minC, maxC, lockCompletedAnchors: false, iterations: 2, blendStrength: 0.65);
        if (changed > 0)
        {
            double[,] afterMap = _target.ReadMap2D(meta.Name);
            UndoRedo.Record2DChange(meta.Name, meta.Kind, beforeMap, afterMap, "方式 B 自由平滑");
        }
        SyncAfterAutoFuelMapChange();
        StatusMessage = $"[方式 B 自由平滑] 已平滑圈選區 [{minR + 1}..{maxR + 1}, {minC + 1}..{maxC + 1}]（共 {changed} 格更新至目標）";
    }

    [RelayCommand]
    public void ApplyAutoFuelMapEdits()
    {
        if (!EnsureCanEditCalibration()) return;
        if (AutoFuelMapView?.Table is not DataTable dt) return;
        var meta = _target.GetParameterMetadata(AutoFuelTargetMapName.Trim());
        if (meta == null) return;

        double[,] beforeMap = _target.ReadMap2D(meta.Name);
        int rows = dt.Rows.Count;
        int cols = dt.Columns.Count - 1;
        double[,] newMap = new double[rows, cols];

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                object val = dt.Rows[r][c + 1];
                newMap[r, c] = val is double d ? d : Convert.ToDouble(val, CultureInfo.InvariantCulture);
            }
        }

        bool anyChanged = beforeMap.GetLength(0) != rows || beforeMap.GetLength(1) != cols;
        if (!anyChanged)
        {
            for (int r = 0; r < rows && !anyChanged; r++)
                for (int c = 0; c < cols; c++)
                    if (Math.Abs(newMap[r, c] - beforeMap[r, c]) > 1e-12)
                    {
                        anyChanged = true;
                        break;
                    }
        }
        if (!anyChanged) return;

        UndoRedo.Record2DChange(meta.Name, meta.Kind, beforeMap, newMap, "自動標定表手動編輯/貼上");
        _target.WriteMap2D(meta.Name, newMap);
        SyncAfterAutoFuelMapChange();
        StatusMessage = $"已將 {meta.Name} 的手動編輯 / 貼上數值寫入目標";
    }

    [RelayCommand]
    private void UndoCalibration()
    {
        if (!EnsureCanEditCalibration()) return;
        try
        {
            if (UndoRedo.Undo(_target, out string? param, out string msg))
            {
                if (param != null && string.Equals(param, AutoFuelTargetMapName.Trim(), StringComparison.OrdinalIgnoreCase))
                    RebuildAutoFuelMapView();
                if (param != null && string.Equals(param, SelectedParameterName, StringComparison.OrdinalIgnoreCase))
                    LoadSelectedParameterToEditor(param);
                RefreshDiffList();
                DirtyVersion++;
                AutoFuelVisualVersion++;
                if (param != null) RaiseMapDataUpdated(param);
            }
            StatusMessage = msg;
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠️ 復原寫入失敗：{ex.Message}";
        }
    }

    [RelayCommand]
    private void RedoCalibration()
    {
        if (!EnsureCanEditCalibration()) return;
        try
        {
            if (UndoRedo.Redo(_target, out string? param, out string msg))
            {
                if (param != null && string.Equals(param, AutoFuelTargetMapName.Trim(), StringComparison.OrdinalIgnoreCase))
                    RebuildAutoFuelMapView();
                if (param != null && string.Equals(param, SelectedParameterName, StringComparison.OrdinalIgnoreCase))
                    LoadSelectedParameterToEditor(param);
                RefreshDiffList();
                DirtyVersion++;
                AutoFuelVisualVersion++;
                if (param != null) RaiseMapDataUpdated(param);
            }
            StatusMessage = msg;
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠️ 重做寫入失敗：{ex.Message}";
        }
    }

    protected void SyncAfterAutoFuelMapChange()
    {
        RebuildAutoFuelMapView();
        if (string.Equals(SelectedParameterName, AutoFuelTargetMapName, StringComparison.OrdinalIgnoreCase))
            LoadSelectedParameterToEditor(AutoFuelTargetMapName);
        RefreshDiffList();
        DirtyVersion++;
        AutoFuelVisualVersion++;
        RaiseMapDataUpdated(AutoFuelTargetMapName.Trim());
    }

    protected void SyncAutoFuelConfigFromUi()
    {
        var cfg = AutoCalibrator.Config;
        cfg.SourceMode = (FuelCalSourceMode)AutoFuelSourceModeIndex;
        cfg.TargetFuelMapName = AutoFuelTargetMapName.Trim();
        cfg.TargetLambdaMode = AutoFuelTargetLambdaModeIndex == 1
            ? TargetLambdaSourceMode.MapTable2D
            : TargetLambdaSourceMode.LiveSignal;
        cfg.TargetLambdaSignalName = AutoFuelTargetLambdaSignalName.Trim();
        cfg.TargetLambdaMapName = AutoFuelLambdaMapName.Trim();
        cfg.MinEngineTempC = AutoFuelMinTempC;
        cfg.MeasuredAfrChannel = !string.IsNullOrWhiteSpace(AutoFuelErrorSourceChannel)
            ? AutoFuelErrorSourceChannel.Trim()
            : AutoFuelAfrChannelName.Trim();
        cfg.WidebandUnitIsLambda = AutoFuelWidebandUnitIndex == 1;
        cfg.O2Mode = AutoFuelO2CalcModeIndex == 1 ? O2CalcMode.Percentage : O2CalcMode.Ratio;
        cfg.O2TargetRef = AutoFuelO2TargetRef;
        cfg.StoichAfr = AutoFuelStoichAfr;
        cfg.RpmTolerance = AutoFuelRpmTol;
        cfg.XAxisToleranceMode = (AxisToleranceMode)AutoFuelXTolModeIndex;
        cfg.TpsTolerancePct = AutoFuelTpsTol;
        cfg.YAxisToleranceMode = (AxisToleranceMode)AutoFuelYTolModeIndex;
        cfg.HoldTimeSec = AutoFuelHoldSec;
        cfg.PositiveDeadbandPct = AutoFuelPosDeadbandPct;
        cfg.NegativeDeadbandPct = AutoFuelNegDeadbandPct;
        cfg.MaxValidErrorPct = AutoFuelMaxErrPct;
        cfg.LearningGain = AutoFuelGain;
        cfg.MaxStepChangePct = AutoFuelMaxStepPct;
        cfg.EnableAutoLogSave = AutoFuelEnableLogSave;
        cfg.LogDurationSec = AutoFuelLogDurationSec;
        cfg.LogFormat = AutoFuelLogFormatIndex == 1 ? IncaRecordFormat.MDF3_DAT : IncaRecordFormat.MDF4_MF4;
        cfg.LogFileNamePattern = AutoFuelLogPattern;
        cfg.LogOutputDirectory = AutoFuelLogFolder;
    }

    [RelayCommand]
    private void LoadA2lIndex()
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇專案 A2L 檔案 (同步索引量測變數與 MAP 標定中文說明)",
            Filter = "ASAM MCD-2MC 描述檔 (*.a2l;*.txt)|*.a2l;*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var entries = A2lMeasurementIndex.ParseAll(dlg.FileName, out var charEntries);
            _allA2lMeasurements = entries;
            FilterA2lMeasurements(NewIncaChannelName);
            RefreshKpiAvailableChannelsFromA2l(entries);
            SyncChannelsWithLoadedA2l(entries);

            if (LoadedFileName == "內建預設參數" || LoadedFileName.StartsWith("離線模式", StringComparison.Ordinal))
            {
                _calibration.Document.Parameters.Clear();
                foreach (var c in charEntries)
                {
                    _calibration.Document.Parameters[c.Name] = new CalibrationParameter
                    {
                        Name = c.Name,
                        Kind = c.Kind,
                        LongName = c.Description
                    };
                }
            }

            RefreshParameterIndex();
            if (!string.IsNullOrWhiteSpace(SelectedParameterName))
                LoadSelectedParameterToEditor(SelectedParameterName);

            OnAutoFuelMapsSyncRequested();
            RebuildAutoFuelMapView();

            LoadedA2lFileName = Path.GetFileName(dlg.FileName);
            StatusMessage = $"✅ 已載入 {LoadedA2lFileName}（量測變數 {entries.Count:N0} 個、標定參數 {charEntries.Count:N0} 個），8×3 卡片與右側選單已同步更新";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"讀取 A2L 清單失敗：{ex.Message}", "A2L 解析錯誤", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SyncChannelsWithLoadedA2l(List<A2lMeasureEntry> a2lEntries)
    {
        var validNames = new HashSet<string>(a2lEntries.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
        var unitMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var decMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in a2lEntries)
        {
            if (IsValidUnit(e.Unit))
                unitMap[e.Name] = e.Unit.Trim();
            if (e.DefaultDecimalPlaces.HasValue)
                decMap[e.Name] = e.DefaultDecimalPlaces.Value;
        }

        foreach (var ch in DaqChannels)
        {
            if (!IsValidUnit(ch.Unit) && unitMap.TryGetValue(ch.Name, out string? u))
                ch.Unit = u;
            if (decMap.TryGetValue(ch.Name, out int dec))
                ch.DefaultDecimalPlaces = dec;

            bool isExternalHw = ch.DeviceName.Contains("ES", StringComparison.OrdinalIgnoreCase) ||
                                ch.Name.Contains("AFR", StringComparison.OrdinalIgnoreCase);

            bool exists = isExternalHw || validNames.Contains(ch.Name);
            ch.IsAvailableInA2l = exists;

            if (!exists)
            {
                ch.IsSelected = false;
                ch.LinkStatus = "不在目前 A2L";
                OnChannelMarkedMissing(ch.Name);

                foreach (var slot in KpiSlots)
                {
                    if (string.Equals(slot.SelectedChannelName, ch.Name, StringComparison.OrdinalIgnoreCase))
                        slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;
                }
            }
        }
    }

    [RelayCommand]
    private void ImportChineseDictionary()
    {
        var dlg = new OpenFileDialog
        {
            Title = "匯入 A2L/DCM 中文參數對照字典 (.json)",
            Filter = "JSON 字典檔 (*.json;*.txt)|*.json;*.txt|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            int count = EcuVariableChineseDictionary.ImportDictionaryFile(dlg.FileName);
            if (count == 0) return;

            RefreshParameterIndex();
            if (!string.IsNullOrWhiteSpace(SelectedParameterName))
                LoadSelectedParameterToEditor(SelectedParameterName);

            foreach (var ch in DaqChannels)
                ch.Description = EcuVariableChineseDictionary.ResolveChineseDescription(ch.Name, ch.Description);

            RefreshKpiSlots();
            StatusMessage = $"已匯入 {count:N0} 筆中文參數對照並儲存至 a2l_zh_dict.json";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"匯入字典失敗（請確認為有效 JSON 格式）：\n{ex.Message}",
                "匯入中文字典", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void FilterA2lMeasurements(string keyword)
    {
        FilteredA2lMeasurements.Clear();
        string kw = keyword?.Trim() ?? string.Empty;

        var matched = string.IsNullOrEmpty(kw)
            ? _allA2lMeasurements.Take(80)
            : _allA2lMeasurements
                .Where(x => WildcardMatcher.IsMatch(x.Name, kw) ||
                            WildcardMatcher.IsMatch(x.Description, kw))
                .OrderBy(x => !x.Name.StartsWith(kw.TrimStart('*'), StringComparison.OrdinalIgnoreCase))
                .Take(100);

        foreach (var item in matched)
            FilteredA2lMeasurements.Add(item);
    }

    [RelayCommand]
    private void RemoveWatchChannel(DaqChannelItem? channel)
    {
        if (channel == null) return;
        string targetName = channel.Name;

        foreach (var slot in KpiSlots)
        {
            if (string.Equals(slot.SelectedChannelName, targetName, StringComparison.OrdinalIgnoreCase))
                slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;
        }

        for (int i = DaqChannels.Count - 1; i >= 0; i--)
        {
            if (string.Equals(DaqChannels[i].Name, targetName, StringComparison.OrdinalIgnoreCase))
                DaqChannels.RemoveAt(i);
        }

        for (int i = KpiChannelOptions.Count - 1; i >= 0; i--)
        {
            if (string.Equals(KpiChannelOptions[i].Name, targetName, StringComparison.OrdinalIgnoreCase))
                KpiChannelOptions.RemoveAt(i);
        }

        DaqRecorder.RemoveChannel(targetName);
        ApplyWatchFilter();
        SaveCustomChannels();
        StatusMessage = $"已從右側清單與 3×8 選單徹底移除：{targetName}";
    }

    public void OnChannelDescriptionUpdated(DaqChannelItem ch)
    {
        EcuVariableChineseDictionary.SaveUserOverride(ch.Name, ch.Description);
        SaveCustomChannels();
        RefreshKpiSlots();
        StatusMessage = $"已更新變數「{ch.Name}」中文說明：{ch.Description}";
    }

    [RelayCommand]
    private void AddIncaWatchChannel()
    {
        string raw = NewIncaChannelName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return;

        int dashIdx = raw.IndexOf(" — ", StringComparison.Ordinal);
        string name = dashIdx > 0 ? raw.Substring(0, dashIdx).Trim() : raw;
        string a2lDesc = dashIdx > 0 ? raw.Substring(dashIdx + 3).Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return;

        if (!OnValidateNewWatchChannel(name, out string resolvedName, out string devName, out string unit))
            return;

        if (string.IsNullOrWhiteSpace(a2lDesc))
        {
            var a2lEntry = _allA2lMeasurements.FirstOrDefault(e => string.Equals(e.Name, resolvedName, StringComparison.OrdinalIgnoreCase));
            if (a2lEntry != null) a2lDesc = a2lEntry.Description;
        }

        string finalDesc = EcuVariableChineseDictionary.ResolveChineseDescription(resolvedName, a2lDesc);
        var ch = DaqRecorder.RegisterOrUpdateDynamicChannel(resolvedName, devName, unit, finalDesc);
        ch.IsCustomAdded = true;
        ch.IsSelected = true;
        if (!DaqChannels.Contains(ch))
            DaqChannels.Add(ch);

        ApplyWatchFilter();
        if (!KpiChannelOptions.Any(c => string.Equals(c.Name, ch.Name, StringComparison.OrdinalIgnoreCase)))
            RebuildKpiChannelOptions();
        SaveCustomChannels();
        NewIncaChannelName = string.Empty;
        StatusMessage = $"已新增量測變數：{resolvedName} [{devName}] ({unit})，現在可於 8×3 卡片選單選用";
    }

    [RelayCommand]
    private void ResetWatchMinMax()
    {
        foreach (var ch in DaqChannels)
            ch.ResetMinMax();
        StatusMessage = "已重置所有監控變數的 Min / Max 紀錄";
    }

    protected void OnStateSampled(EcuState state)
    {
        DaqRecorder.RecordSample(state);

        double? extAfr = null;
        if (UseExternalAfrMode)
        {
            var afrCh = DaqChannels.FirstOrDefault(c =>
                string.Equals(c.Name, ExternalAfrChannelName, StringComparison.OrdinalIgnoreCase));
            if (afrCh != null)
                extAfr = afrCh.CurrentValue;
        }
        AutoTune.RecordSampleWithExternalAfr(state, extAfr);

        if (++_autoTuneUiCounter % 10 != 0) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            OnStateSampledTargetUiUpdate(state);
            DaqStatusText = $"已錄製 {DaqRecorder.RecordedSampleCount} 筆樣本";

            var (ok, avgPct, mult) = AutoTune.GetOverallSuggestion(15);
            AutoTuneSummaryText = ok
                ? $"穩態樣本：{AutoTune.TotalValidSamples} 筆 | 整體平均 O2 Trim：{avgPct:+0.00;-0.00;0.00}% | 建議油量倍率：×{mult:F4}"
                : $"穩態樣本：{AutoTune.TotalValidSamples} 筆（持續穩態閉環採樣中...）";

            AutoTuneTableView = AutoTune.BuildSuggestionTable().DefaultView;
        });
    }

    [RelayCommand]
    private void ExportDaqCsv()
    {
        var dlg = new SaveFileDialog
        {
            Title = "匯出 DAQ 數據紀錄 (CSV)",
            Filter = "CSV 數據檔 (*.csv)|*.csv",
            FileName = $"MSE8_DAQ_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            InitialDirectory = AppContext.BaseDirectory
        };
        if (dlg.ShowDialog() != true) return;

        int rows = DaqRecorder.ExportCsv(dlg.FileName, selectedChannelsOnly: false);
        StatusMessage = $"已匯出 DAQ CSV：{Path.GetFileName(dlg.FileName)}（共 {rows} 筆時間樣本）";
    }

    [RelayCommand]
    private void ClearDaqLog()
    {
        DaqRecorder.Clear();
        DaqStatusText = "已錄製 0 筆樣本";
        RaiseChartCleared();
    }

    [RelayCommand]
    protected void RefreshDiffList()
    {
        DiffEntries.Clear();
        foreach (var entry in DiffService.ComputeAllDiffs(_calibration))
            DiffEntries.Add(entry);
        ModifiedCellCount = DiffEntries.Count;
    }

    [RelayCommand]
    private void RevertSelectedParameter()
    {
        if (!EnsureCanEditCalibration()) return;
        if (string.IsNullOrWhiteSpace(SelectedParameterName)) return;

        if (DiffService.RevertParameter(_calibration, SelectedParameterName))
        {
            var meta = _target.GetParameterMetadata(SelectedParameterName);
            if (meta != null)
            {
                if (meta.Kind == DcmBlockKind.Festwert && !meta.IsTextValue)
                    _target.WriteScalar(meta.Name, meta.ScalarValue);
                else if (meta.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
                    _target.WriteCurve1D(meta.Name, meta.Values1D);
                else if (meta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
                    _target.WriteMap2D(meta.Name, meta.Values2D);
            }

            LoadSelectedParameterToEditor(SelectedParameterName);
            RefreshDiffList();
            DirtyVersion++;
            StatusMessage = $"已將 {SelectedParameterName} 還原為載入 .dcm 的原始值並寫回目標";
        }
    }

    [RelayCommand]
    private void RevertAllParameters()
    {
        var changedNames = DiffService.ComputeAllDiffs(_calibration)
            .Select(d => d.ParameterName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var name in changedNames)
        {
            DiffService.RevertParameter(_calibration, name);
            var meta = _target.GetParameterMetadata(name);
            if (meta == null) continue;

            if (meta.Kind == DcmBlockKind.Festwert && !meta.IsTextValue)
                _target.WriteScalar(meta.Name, meta.ScalarValue);
            else if (meta.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
                _target.WriteCurve1D(meta.Name, meta.Values1D);
            else if (meta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
                _target.WriteMap2D(meta.Name, meta.Values2D);
        }

        if (!string.IsNullOrEmpty(SelectedParameterName))
            LoadSelectedParameterToEditor(SelectedParameterName);

        RefreshDiffList();
        DirtyVersion++;
        StatusMessage = $"已將全部 {changedNames.Count} 個已修改參數還原為 .dcm 原始值並同步寫回目標";
    }

    [RelayCommand]
    private void SetCurrentAsBaseline()
    {
        DiffService.CaptureBaseline(_calibration);
        RefreshDiffList();
        DirtyVersion++;
        StatusMessage = "已將目前所有參數數值設為新的比對基準（清除黃底標記）";
    }

    [RelayCommand]
    private void ResetAutoTune()
    {
        AutoTune.Reset();
        AutoTuneTableView = AutoTune.BuildSuggestionTable().DefaultView;
        AutoTuneSummaryText = "穩態樣本數：0（已重置統計）";
    }

    [RelayCommand]
    private void ApplyAutoTuneToKrkte()
    {
        var (ok, avgPct, mult) = AutoTune.GetOverallSuggestion(15);
        if (!ok)
        {
            MessageBox.Show("穩態閉環樣本數不足（至少需 15 筆），請在熱車穩定工況下多運行幾秒。",
                "Auto-Tune 輔助", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        double oldKrkte = _target.ReadScalar("KRKTE");
        double newKrkte = Math.Round(oldKrkte * mult, 6);
        _target.WriteScalar("KRKTE", newKrkte);
        RefreshDiffList();
        DirtyVersion++;
        AutoTune.Reset();

        if (string.Equals(SelectedParameterName, "KRKTE", StringComparison.OrdinalIgnoreCase))
            LoadSelectedParameterToEditor("KRKTE");

        StatusMessage = $"Auto-Tune 已套用：KRKTE 由 {oldKrkte:F5} 修正為 {newKrkte:F5} ({avgPct:+0.00;-0.00}%)，已標記為待匯出差異";
    }

    [RelayCommand]
    private void LoadDcm()
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇 ETAS DCM 標定檔案",
            Filter = "ETAS DCM 檔案 (*.dcm;*.txt)|*.dcm;*.txt|所有檔案 (*.*)|*.*",
            InitialDirectory = AppContext.BaseDirectory
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            bool wasRunning = OnBeforeDcmLoad();

            var doc = DcmParser.ParseFile(dlg.FileName);
            if (doc.Parameters.Count == 0)
            {
                MessageBox.Show("此檔案內未解析到任何有效 ETAS DCM 標定參數，請確認是否選錯檔案。",
                    "非有效 DCM 檔案", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _calibration.LoadFromDocument(doc);
            LoadedFileName = Path.GetFileName(dlg.FileName);

            RefreshParameterIndex();
            OnAfterDcmLoad(wasRunning);
            DiffService.CaptureBaseline(_calibration);
            RefreshDiffList();
            RebuildAutoFuelMapView();
            DirtyVersion++;

            StatusMessage = $"已載入 {LoadedFileName}（共 {doc.Parameters.Count} 個參數 | " +
                            $"KFMDS={_calibration.KFMDS.SizeX}x{_calibration.KFMDS.SizeY}, " +
                            $"KFMRES={_calibration.KFMRES.SizeX}x{_calibration.KFMRES.SizeY}）";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"DCM 解析失敗：\n{ex.Message}", "載入錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void ExportDcm()
    {
        var dlg = new SaveFileDialog
        {
            Title = "匯出 ETAS DCM 標定檔案",
            Filter = "ETAS DCM 檔案 (*.dcm)|*.dcm|文字檔案 (*.txt)|*.txt",
            FileName = "MSE8_Calibrated_Export.dcm",
            InitialDirectory = AppContext.BaseDirectory
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            _target.ExportDcm(dlg.FileName);
            DiffService.CaptureBaseline(_calibration);
            RefreshDiffList();
            DirtyVersion++;
            StatusMessage = $"已無損匯出 DCM：{Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"DCM 匯出失敗：\n{ex.Message}", "匯出錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void ApplySelectedParameter()
    {
        if (!EnsureCanEditCalibration()) return;
        if (string.IsNullOrWhiteSpace(SelectedParameterName)) return;

        var meta = _target.GetParameterMetadata(SelectedParameterName);
        if (meta == null) return;

        try
        {
            if (meta.Kind == DcmBlockKind.Festwert && !meta.IsTextValue)
            {
                if (!double.TryParse(SelectedScalarText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                {
                    MessageBox.Show($"「{SelectedScalarText}」不是有效的數字（請使用半形小數點 . ）。",
                        "數值格式錯誤", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (_currentLimits is { } lim && (val < lim.HardMin - 1e-9 || val > lim.HardMax + 1e-9))
                {
                    MessageBox.Show(
                        $"輸入值 {val:G6} 超出 INCA 允許範圍！\n\n" +
                        $"參數 {meta.Name} 的合法範圍為：\n" +
                        $"最小值：{lim.HardMin:G6}\n最大值：{lim.HardMax:G6}",
                        "超出 A2L 硬體上下限", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                double beforeScalar = _target.ReadScalar(meta.Name);
                _target.WriteScalar(meta.Name, val);
                double actualVal = _target.ReadScalar(meta.Name);
                UndoRedo.RecordScalarChange(meta.Name, beforeScalar, actualVal, "修改標量");
                SelectedScalarText = actualVal.ToString("G9", CultureInfo.InvariantCulture);

                RefreshDiffList();
                DirtyVersion++;
                StatusMessage = $"已更新標量 {meta.Name} = {actualVal:G6}";
                return;
            }
            else if (meta.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
            {
                if (SelectedTableView == null) return;
                var table = SelectedTableView.Table!;
                double[] before1D = _target.ReadCurve1D(meta.Name);
                double[] newVals = new double[meta.Values1D.Length];
                for (int i = 0; i < newVals.Length && i < table.Rows.Count; i++)
                    newVals[i] = ParseCell(table.Rows[i][1], meta.Values1D[i]);

                UndoRedo.Record1DChange(meta.Name, meta.Kind, before1D, newVals, "修改 1D 曲線");
                _target.WriteCurve1D(meta.Name, newVals);
                RaiseMapDataUpdated(meta.Name);
                StatusMessage = $"已更新 1D 曲線 {meta.Name}（{newVals.Length} 點）";
            }
            else if (meta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
            {
                if (SelectedTableView == null) return;
                var table = SelectedTableView.Table!;
                double[,] before2D = _target.ReadMap2D(meta.Name);
                int rows = before2D.GetLength(0);
                int cols = before2D.GetLength(1);
                double[,] newMap = new double[rows, cols];

                for (int r = 0; r < rows && r < table.Rows.Count; r++)
                {
                    for (int c = 0; c < cols && (c + 1) < table.Columns.Count; c++)
                        newMap[r, c] = ParseCell(table.Rows[r][c + 1], before2D[r, c]);
                }
                UndoRedo.Record2DChange(meta.Name, meta.Kind, before2D, newMap, "修改 2D MAP");
                _target.WriteMap2D(meta.Name, newMap);
                if (string.Equals(meta.Name, AutoFuelTargetMapName.Trim(), StringComparison.OrdinalIgnoreCase))
                    RebuildAutoFuelMapView();
                RaiseMapDataUpdated(meta.Name);
                StatusMessage = $"已更新 2D Map {meta.Name}（{cols} x {rows}）";
            }

            RefreshDiffList();
            DirtyVersion++;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"參數寫入失敗：\n{ex.Message}", "寫入錯誤", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected void ApplySnapshotToUi(SimulationSnapshot s)
    {
        SimTimeText = $"{s.TimeSec:F2} s";
        RpmText = $"{s.Rpm:F0} rpm";
        TargetRpmText = $"{s.TargetRpm:F0} rpm";
        IscText = $"{s.IscDutyPct:F1} % ({s.IscSteps:F0} 步)";
        IgnitionText = $"{s.IgnitionDeg:F1}° (η={s.IgnitionEfficiency * 100.0:F0}%)";
        LoadText = $"{s.LoadRlPct:F1} % ({s.AirMassKgH:F2} kg/h)";
        InjPulseText = $"{s.InjPulseEffectiveMs:F2} ms";
        O2Text = $"{s.O2VoltageV:F2} V | fr={s.O2CorrectionFr:F3} | λ={s.LambdaActual:F3}";
        TorqueText = $"mi={s.TorqueActualPct:F1}% | md={s.TorqueDragPct:F1}% | res={s.TorqueReservePct:F1}%";
        IsIdleFlag = s.IsIdle;
        IsO2LoopFlag = s.IsO2ClosedLoop;

        string gearTag = s.GearRange switch
        {
            AtvGearRange.Neutral => "N檔",
            AtvGearRange.High => "H檔",
            AtvGearRange.Low => "L檔",
            AtvGearRange.Reverse => "R檔",
            _ => "H檔"
        };
        string clutchState = s.GearRange == AtvGearRange.Neutral
            ? "空檔切離"
            : (s.IsClutchDisengaged ? "離合分離" : $"CVT比 {s.CvtRatio:F2}");
        TempAndSpeedText = $"{s.EngineTempC:F1}°C | {s.VehicleSpeedKmh:F0} km/h [{gearTag} | {clutchState}]";
        EnrichmentText = $"fstns={s.Fstns:F2} | fwl={s.Fwl:F2} | λ_sol={s.LambdaTarget:F2}";
        TransientAndProtectText = $"油膜 rkukg={s.RkukgPct:+0.0;-0.0;0.0}% | 爆震退角={s.KnockRetardDeg:F1}° | IAT退角={s.IatRetardDeg:F1}°";

        var flags = new List<string>();
        if (s.IsCranking) flags.Add("起動作動 B_st");
        if (s.IsStartEnd) flags.Add("運轉 B_stend");
        if (s.IsIdle) flags.Add("怠速 B_ll");
        if (s.IsWot) flags.Add("全油門加濃 B_vl");
        if (s.IsFuelCutoff) flags.Add("斷油 DFCO B_sa");
        if (s.IsTransientFuel) flags.Add("過渡補油 B_ukg");
        if (s.IsKnockActive) flags.Add("爆震退角 B_kr");
        if (s.IsDewPointPassed) flags.Add("過露點 B_atmtpa");
        flags.Add(s.IsO2ClosedLoop ? "O2閉環 b_lr=1" : "開環 Open-Loop");
        StateFlagsText = string.Join("  |  ", flags);

        OnSnapshotEngineTempUpdated(s.EngineTempC);
    }

    protected void RefreshParameterIndex()
    {
        _allParameters.Clear();

        string[] pinned =
        {
            "KFMDS", "KFMRES", "KFTFNSOL", "NLL", "PVDN", "PVLDN",
            "KFMSOLLS", "KFMSWDKQ", "KFZW", "KFZWOP", "KFZWMN",
            "KRKTE", "TEMIN", "TVUB", "KFRP", "KFRAP", "TKRFLR",
            "DOLLSABGE", "OLLSAPP", "DZWAPP", "FRKAP", "LAMSOLAPP"
        };

        var pinnedSet = new HashSet<string>(pinned, StringComparer.OrdinalIgnoreCase);

        void AddItem(string name)
        {
            if (ParameterCatalog.TryGet(name, out var doc))
            {
                _allParameters.Add(new ParameterListItem(name, doc.ChineseName, $"{name} ({doc.ChineseName})"));
            }
            else
            {
                string longName = _calibration.Document.Parameters.TryGetValue(name, out var p) ? p.LongName : string.Empty;
                string zh = EcuVariableChineseDictionary.ResolveChineseDescription(name, longName);
                string display = (string.IsNullOrWhiteSpace(zh) || zh == "INCA 量測通道") ? name : $"{name} ({zh})";
                _allParameters.Add(new ParameterListItem(name, zh, display));
            }
        }

        foreach (var p in pinned)
        {
            if (_calibration.Document.Parameters.ContainsKey(p))
                AddItem(p);
        }

        foreach (var name in _calibration.Document.Parameters.Keys
                     .Where(k => !pinnedSet.Contains(k))
                     .OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            AddItem(name);
        }

        ApplyParameterFilter();
        if (FilteredParameters.Count > 0 && SelectedParameterItem == null)
            SelectedParameterItem = FilteredParameters[0];
    }

    protected void ApplyParameterFilter()
    {
        string? prevName = SelectedParameterName;
        FilteredParameters.Clear();
        string q = ParameterSearchText.Trim();

        int count = 0;
        foreach (var item in _allParameters)
        {
            if (q.Length == 0 ||
                WildcardMatcher.IsMatch(item.Name, q) ||
                WildcardMatcher.IsMatch(item.ChineseName, q))
            {
                FilteredParameters.Add(item);
                if (++count >= 300) break;
            }
        }

        if (!string.IsNullOrEmpty(prevName))
        {
            var match = FilteredParameters.FirstOrDefault(x =>
                string.Equals(x.Name, prevName, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                SelectedParameterItem = match;
        }
    }

    protected void LoadSelectedParameterToEditor(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var p = _target.GetParameterMetadata(name);
        if (p == null) return;

        SelectedParameterInfo = $"{p.Name} [{p.Kind}] | Func: {p.Function} | Unit: {p.UnitW}" +
                                (string.IsNullOrEmpty(p.LongName) ? "" : $" | {p.LongName}");

        if (ParameterCatalog.TryGet(p.Name, out var doc))
        {
            SelectedParameterChineseName = doc.ChineseName;
            SelectedParameterFormula = $"公式：{doc.Formula}";
        }
        else
        {
            string zh = EcuVariableChineseDictionary.ResolveChineseDescription(p.Name, p.LongName);
            SelectedParameterChineseName = (string.IsNullOrWhiteSpace(zh) || zh == "INCA 量測通道") ? "（未收錄中文說明）" : zh;
            SelectedParameterFormula = "公式：尚無對應公式說明（可於 ParameterCatalog.cs 擴充）";
        }

        _currentLimits = null;
        if (IsOnlineTargetActive && TryGetTargetParameterLimits(p.Name, out var limits))
        {
            _currentLimits = limits;
            string stepInfo = limits.MinIncrement > 0 ? $" | 最小步進：{limits.MinIncrement:G6}" : "";
            SelectedParameterRangeText =
                $"INCA 可輸入範圍：[{limits.HardMin:G6} ~ {limits.HardMax:G6}] {p.UnitW}{stepInfo}";
        }
        else
        {
            SelectedParameterRangeText = IsOnlineTargetActive
                ? "INCA 可輸入範圍：（此參數無範圍限制資訊）"
                : "（離線虛擬模擬器模式）";
        }

        if (IsOnlineTargetConnected)
        {
            try
            {
                if (TrySyncParameterFromTarget(p, out string syncNote))
                {
                    if (!DiffService.HasPopulatedBaseline(p))
                        DiffService.UpdateParameterBaseline(p);
                    SelectedParameterInfo = $"{p.Name} [{p.Kind}] | Func: {p.Function} | Unit: {p.UnitW}" +
                                            (string.IsNullOrEmpty(p.LongName) ? "" : $" | {p.LongName}");
                    StatusMessage = $"已從 INCA WP 同步 {p.Name} 最新數值 ({syncNote})";
                }
                else
                    StatusMessage = $"⚠ INCA Experiment 中無此參數：{p.Name}（目前顯示本地快取數值）";
            }
            catch (Exception ex)
            {
                StatusMessage = $"讀取 INCA 參數 {p.Name} 略過：{ex.Message}";
            }
        }

        if (p.Kind == DcmBlockKind.Festwert && !p.IsTextValue)
        {
            IsSelectedScalar = true;
            double scalarVal = IsOnlineTargetActive ? p.ScalarValue : _target.ReadScalar(p.Name);
            SelectedScalarText = scalarVal.ToString("G9", CultureInfo.InvariantCulture);
            SelectedTableView = null;
            return;
        }

        IsSelectedScalar = false;

        if (p.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
        {
            var dt = new DataTable();
            dt.Columns.Add(new DataColumn("XAxisCol", typeof(string)) { Caption = $"X ({p.UnitX})", ReadOnly = true });
            dt.Columns.Add(new DataColumn("WValCol", typeof(double)) { Caption = $"W ({p.UnitW})" });

            double[] vals = IsOnlineTargetActive ? p.Values1D : _target.ReadCurve1D(p.Name);
            for (int i = 0; i < vals.Length; i++)
            {
                string xLabel = (p.AxisX != null && i < p.AxisX.Length)
                    ? p.AxisX[i].ToString("G6", CultureInfo.InvariantCulture)
                    : i.ToString();
                dt.Rows.Add(xLabel, Math.Round(vals[i], 6));
            }
            SelectedTableView = dt.DefaultView;
        }
        else if (p.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
        {
            var dt = new DataTable();
            dt.Columns.Add(new DataColumn("YAxisCol", typeof(string))
            {
                Caption = $"Y\\X ({p.UnitY}\\{p.UnitX})",
                ReadOnly = true
            });

            double[,] map = IsOnlineTargetActive ? p.Values2D : _target.ReadMap2D(p.Name);
            int rows = map.GetLength(0);
            int cols = map.GetLength(1);

            for (int c = 0; c < cols; c++)
            {
                string xHeader = (p.AxisX != null && c < p.AxisX.Length)
                    ? p.AxisX[c].ToString("G5", CultureInfo.InvariantCulture)
                    : $"X{c}";
                dt.Columns.Add(new DataColumn($"X_{c}", typeof(double)) { Caption = xHeader });
            }

            for (int r = 0; r < rows; r++)
            {
                var row = dt.NewRow();
                row[0] = (p.AxisY != null && r < p.AxisY.Length)
                    ? p.AxisY[r].ToString("G5", CultureInfo.InvariantCulture)
                    : $"Y{r}";
                for (int c = 0; c < cols; c++)
                    row[c + 1] = Math.Round(map[r, c], 5);
                dt.Rows.Add(row);
            }
            SelectedTableView = dt.DefaultView;
        }
        else
        {
            SelectedTableView = null;
        }
    }

    private static double ParseCell(object? cellObj, double fallback)
    {
        if (cellObj == null || cellObj == DBNull.Value) return fallback;
        if (cellObj is double d) return d;
        return double.TryParse(cellObj.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : fallback;
    }

    public abstract void Dispose();
}
