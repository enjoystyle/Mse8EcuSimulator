using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Mse8EcuSimulator.Helpers;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Parsers;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.Simulation;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly CalibrationData _calibration;
    private readonly SimulatorTarget _simTarget;
    private readonly IncaComTarget _incaTarget;
    private ICalibrationTarget _target;
    private readonly SimulationEngine _engine;
    private readonly DispatcherTimer _incaPollTimer;
    private readonly Stopwatch _incaStopwatch = new();
    private readonly EcuState _incaLiveState = new();
    private readonly List<ParameterListItem> _allParameters = new();
    private bool _isSyncingTempFromEngine;
    private int _isPollingInca;
    private bool _isEnumeratingInca;

    [ObservableProperty] private bool _isIncaOnlineMode;
    [ObservableProperty] private bool _isIncaConnected;
    [ObservableProperty] private string _activeModeBadge = "Virtual Simulator";
    [ObservableProperty] private bool _isConnectingInca;
    [ObservableProperty] private int _connectProgressValue;
    [ObservableProperty] private string _connectProgressText = string.Empty;

    public event Action<SimulationSnapshot>? ChartPointReceived;
    public event Action? ChartCleared;

    // =========================================================================
    // 系統狀態與控制
    // =========================================================================
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private string _statusMessage = "就緒（目前使用 MSE8.0 預設參數，可載入實車 .dcm）";
    [ObservableProperty] private string _loadedFileName = "內建預設參數";
    [ObservableProperty] private double _timeScale = 1.0;

    // =========================================================================
    // 即時工況與擾動輸入
    // =========================================================================
    [ObservableProperty] private double _throttlePct;
    [ObservableProperty] private double _externalLoadPct;
    [ObservableProperty] private double _engineTempC = 90.0;
    [ObservableProperty] private double _plantFuelBias = 1.00;
    [ObservableProperty] private int _selectedAtvGearIndex = 1; // 0=N, 1=H, 2=L, 3=R
    public string[] AtvGearOptions { get; } =
    {
        "N (空檔 - 切斷副變速箱動力)",
        "H (前進高速檔 - 1.00x 巡航)",
        "L (前進低速加力檔 - 1.85x 攀爬)",
        "R (倒車檔 - 1.65x 含倒車限速)"
    };
    [ObservableProperty] private double _cvtClutchEngageRpm = 2800.0;
    [ObservableProperty] private double _cvtWotShiftRpm = 7200.0;
    [ObservableProperty] private double _thermalTimeScale = 15.0;
    [ObservableProperty] private double _intakeAirTempC = 25.0;

    // =========================================================================
    // V1 功能開關與 Bypass 控制
    // =========================================================================
    [ObservableProperty] private bool _enableIdleAir = true;
    [ObservableProperty] private bool _enableIdleIgnition = true;
    [ObservableProperty] private bool _enableO2ClosedLoop = true;
    [ObservableProperty] private bool _bypassColdStart = false;
    [ObservableProperty] private bool _bypassWarmup = false;
    [ObservableProperty] private bool _bypassWallFilm = false;
    [ObservableProperty] private bool _bypassFuelCutoff = false;
    [ObservableProperty] private bool _bypassWot = false;
    [ObservableProperty] private bool _bypassKnock = false;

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
    // 線上標定參數編輯器 (透過 ICalibrationTarget 讀寫)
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

    private CalibrationLimitsInfo? _currentLimits;

    public ObservableCollection<ParameterListItem> FilteredParameters { get; } = new();

    public DaqRecorderService DaqRecorder { get; } = new();
    public CalibrationDiffService DiffService { get; } = new();
    public AutoTuneAnalyzer AutoTune { get; } = new();
    [ObservableProperty] private string _appWindowTitle = "INCA Tuning Assistant";
    private string _baseAppTitle = "INCA Tuning Assistant";

    [ObservableProperty] private bool _autoFuelEnableLogSave;
    [ObservableProperty] private double _autoFuelLogDurationSec = 3.0;
    [ObservableProperty] private int _autoFuelLogFormatIndex = 0; // 0=MDF4 (.mf4), 1=MDF3 (.dat)
    [ObservableProperty] private string _autoFuelLogPattern = "{Date}_{X}_{Y}";
    [ObservableProperty] private string _autoFuelLogFolder =
        Path.Combine(AppContext.BaseDirectory, "AutoCalLogs");

    [RelayCommand]
    private void BrowseAutoFuelLogFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "選擇自動基礎油量標定存檔資料夾",
            InitialDirectory = Directory.Exists(AutoFuelLogFolder) ? AutoFuelLogFolder : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog() == true)
        {
            AutoFuelLogFolder = dlg.FolderName;
        }
    }

    private void InitAppTitle()
    {
        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        string verText = ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
        _baseAppTitle = $"INCA Tuning Assistant v{verText} (Design by Chien-Mun ky5244)";
        AppWindowTitle = _baseAppTitle;
    }

    public MapAutoCalibrator AutoCalibrator { get; } = new();
    [ObservableProperty] private bool _isScopeChartEnabled = false;
    public string ScopeToggleLabel => IsScopeChartEnabled ? "📈 波形圖：開啟中" : "⏸ 波形圖：已關閉 (省資源)";

    partial void OnIsScopeChartEnabledChanged(bool value) => OnPropertyChanged(nameof(ScopeToggleLabel));

    [RelayCommand]
    private void ToggleScopeChart() => IsScopeChartEnabled = !IsScopeChartEnabled;

    public KrkteAdvisorService KrkteAdvisor { get; } = new();
    public CalibrationUndoRedoService UndoRedo { get; } = new();

    [ObservableProperty] private int _krkteModeIndex = 0; // 0 = 外部 AFR 模式, 1 = O2 閉迴路修正模式
    [ObservableProperty] private double _krkteTargetAfr = 14.1;
    [ObservableProperty] private double _krkteTargetO2Trim = 1.000;
    [ObservableProperty] private double _krkteHoldTimeSec = 3.0;
    [ObservableProperty] private double _currentKrkteValue;
    [ObservableProperty] private string _suggestedKrkteDisplay = "—";
    [ObservableProperty] private string _averageKrkteDisplay = "—";
    [ObservableProperty] private string _krkteAdvisorStatus = "待命中：設定目標與穩定時間後按「開始 / 暫停採樣」";
    [ObservableProperty] private bool _isKrkteSampling;

    public event Action<string>? MapDataUpdated;

    [ObservableProperty] private bool _isAutoFuelCalRunning;
    [ObservableProperty] private string _autoFuelStatusBanner = "待命中";
    [ObservableProperty] private string _autoFuelTargetMapName = "KFRLSN";
    [ObservableProperty] private string _autoFuelLambdaMapName = "KFLBTS";
    [ObservableProperty] private string _autoFuelAfrChannelName = "AFR_NTK_415";
    [ObservableProperty] private double _autoFuelStoichAfr = 14.7;
    [ObservableProperty] private double _autoFuelRpmTol = 100.0;
    [ObservableProperty] private double _autoFuelTpsTol = 1.5;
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
    [ObservableProperty] private int _autoFuelSourceModeIndex = 0; // 0=外部AFR, 1=內部O2 fr_w
    [ObservableProperty] private string _o2ClosedLoopTempParam = "FlMA_tLowrThdEngT_C";
    [ObservableProperty] private double _o2ForceOpenLoopTempC = 140.0;
    [ObservableProperty] private bool _isEcuO2ClosedLoopEnabled = true;
    private double? _savedOriginalO2TempThreshold;

    [ObservableProperty] private int _selectedWorkspaceTabIndex;

    partial void OnSelectedWorkspaceTabIndexChanged(int value)
    {
        // Index 3 = 「自動基礎油量標定」分頁
        if (value == 3 && IsIncaOnlineMode && _incaTarget.IsConnected)
            SyncAutoFuelMapsFromInca();
    }

    public void SyncAutoFuelMapsFromInca()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected) return;

        var targetParam = _target.GetParameterMetadata(AutoFuelTargetMapName.Trim());
        if (targetParam != null && _incaTarget.TrySyncParameterFromInca(targetParam, out _))
        {
            if (!DiffService.HasPopulatedBaseline(targetParam))
                DiffService.UpdateParameterBaseline(targetParam);
        }

        var lambdaParam = _target.GetParameterMetadata(AutoFuelLambdaMapName.Trim());
        if (lambdaParam != null && (lambdaParam.Values2D.Length == 0 || lambdaParam.AxisX.Length == 0 || lambdaParam.AxisY.Length == 0))
        {
            if (_incaTarget.TrySyncParameterFromInca(lambdaParam, out _) && !DiffService.HasPopulatedBaseline(lambdaParam))
                DiffService.UpdateParameterBaseline(lambdaParam);
        }

        AutoFuelMapView = null;
        RebuildAutoFuelMapView();
        OnPropertyChanged(nameof(AutoFuelMapView));
    }

    partial void OnAutoFuelTargetMapNameChanged(string value)
    {
        if (IsIncaOnlineMode && _incaTarget.IsConnected)
            SyncAutoFuelMapsFromInca();
        else
            RebuildAutoFuelMapView();
    }

    public void RebuildAutoFuelMapView()
    {
        string mapName = AutoFuelTargetMapName.Trim();
        var meta = _target.GetParameterMetadata(mapName);

        // 若為 INCA Live 模式且尚未讀入該目標表（例如 KFRLSN），自動向 INCA 同步真實維度、座標軸與數值
        if (IsIncaOnlineMode && _incaTarget.IsConnected && meta != null &&
            (meta.Values2D.Length == 0 || meta.AxisX.Length == 0 || meta.AxisY.Length == 0))
        {
            if (_incaTarget.TrySyncParameterFromInca(meta, out _) && !DiffService.HasPopulatedBaseline(meta))
                DiffService.UpdateParameterBaseline(meta);
        }

        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            AutoFuelMapView = null;
            AutoFuelProgressText = "進度：找不到 2D MAP";
            return;
        }

        double[,] vals;
        try
        {
            vals = _target.ReadMap2D(meta.Name);
        }
        catch
        {
            vals = meta.Values2D;
        }
        if (vals.GetLength(0) == 0 || vals.GetLength(1) == 0)
        {
            AutoFuelMapView = null;
            AutoFuelProgressText = $"進度：找不到 {meta.Name} 數值";
            return;
        }
        int rows = vals.GetLength(0);
        int cols = vals.GetLength(1);

        var dt = new DataTable();
        // ColumnName 不可包含 '/' 或 '\'，否則 WPF DataGrid AutoGenerateColumns 綁定路徑會失效導致整欄空白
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

    public ObservableCollection<DaqChannelItem> DaqChannels { get; } = new();
    public ObservableCollection<DaqChannelItem> FilteredDaqChannels { get; } = new();
    [ObservableProperty] private ObservableCollection<DaqChannelItem> _kpiChannelOptions = new();
    public ObservableCollection<KpiSlotViewModel> KpiSlots { get; } = new();

    partial void OnKpiChannelOptionsChanged(ObservableCollection<DaqChannelItem> value)
    {
        var list = value.ToList();
        foreach (var slot in KpiSlots)
            slot.SetOptionsFast(list);
    }
    public ObservableCollection<CalibrationDiffEntry> DiffEntries { get; } = new();
    private List<A2lMeasureEntry> _allA2lMeasurements = new();
    public ObservableCollection<A2lMeasureEntry> FilteredA2lMeasurements { get; } = new();
    [ObservableProperty] private string _loadedA2lFileName = "尚未載入 .A2L 清單";

    public bool IsSimulatorMode => !IsIncaOnlineMode;
    partial void OnIsIncaOnlineModeChanged(bool value) => OnPropertyChanged(nameof(IsSimulatorMode));

    [ObservableProperty] private bool _isDaqRecording = true;
    [ObservableProperty] private string _daqStatusText = "已錄製 0 筆樣本";
    [ObservableProperty] private string _watchFilterText = string.Empty;
    [ObservableProperty] private int _modifiedCellCount;
    [ObservableProperty] private int _dirtyVersion;
    [ObservableProperty] private DataView? _autoTuneTableView;
    [ObservableProperty] private string _autoTuneSummaryText = "穩態樣本數：0（需熱車 >= 65°C 且 O2 閉環穩定運行）";
    [ObservableProperty] private bool _useExternalAfrMode;
    [ObservableProperty] private string _externalAfrChannelName = "AFR_NTK_415";
    [ObservableProperty] private double _targetAfr = 14.7;

    partial void OnWatchFilterTextChanged(string value) => ApplyWatchFilter();
    partial void OnUseExternalAfrModeChanged(bool value) => AutoTune.UseExternalAfrMode = value;
    partial void OnExternalAfrChannelNameChanged(string value) => AutoTune.ExternalAfrChannelName = value;
    partial void OnTargetAfrChanged(double value) => AutoTune.TargetAfr = value;

    public MainViewModel()
    {
        _calibration = new CalibrationData();
        _simTarget = new SimulatorTarget(_calibration);
        _incaTarget = new IncaComTarget(_calibration);
        _incaTarget.ExperimentDetached += msg =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _incaPollTimer?.Stop();
                IsIncaConnected = false;
                EcuVariableChineseDictionary.ResetProjectDynamicDescriptions();
                StatusMessage = $"⚠️ {msg}";
                IncaRunStateBadge = "INCA: Experiment 已關閉/變更 (請重新連線)";
                IncaRunStateBg = "#FEE2E2";
                IncaRunStateFg = "#991B1B";
            });
        };
        _target = _simTarget;
        _engine = new SimulationEngine(_calibration);
        _engine.SnapshotUpdated += OnSnapshotUpdated;

        _incaPollTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _incaPollTimer.Tick += OnIncaPollTick;

        foreach (var ch in DaqRecorder.Channels)
            DaqChannels.Add(ch);

        LoadSavedCustomChannels();
        RebuildKpiChannelOptions();

        InitAppTitle();
        InitKpiSlots();

        ApplyWatchFilter();
        RefreshKpiSlots();

        DiffService.CaptureBaseline(_calibration);
        _engine.StateSampled += OnStateSampled;
        AutoTuneTableView = AutoTune.BuildSuggestionTable().DefaultView;

        RefreshParameterIndex();
        ApplySnapshotToUi(_engine.GetSnapshot());
    }

    private void InitKpiSlots()
    {
        string[] defaults =
        {
            // 第 1 排 (8 格)：核心引擎工況
            "nmot_w", "nsol_dyn_w", "wdkba_w", "rl_w", "ml_w", "psxzs_w", "zwout", "etazwist",
            // 第 2 排 (8 格)：噴油與閉迴路空燃比
            "tieff_w", "usvkl_w", "lambda_ist", "fr_w", "fri", "frp", "rkukg_w", "AFR_NTK_415",
            // 第 3 排 (8 格)：溫度、車速與扭力動態
            "EngDa_tEng", "tans", "VehV_v", "osllst_w", "miist_w", "mibas_w", "dzw_kr", "dzw_iat"
        };

        KpiSlots.Clear();
        foreach (string chName in defaults)
        {
            KpiSlots.Add(new KpiSlotViewModel(chName, "#1565C0", KpiChannelOptions,
                name => DaqChannels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                        ?? KpiChannelOptions.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))));
        }
    }

    private void RebuildKpiChannelOptions()
    {
        // 1. 確保第一筆「（不使用）」只加入一次，絕不呼叫 Clear() 以免重置 24 張 KPI 卡片的 SelectedValue
        if (!KpiChannelOptions.Any(c => c.Name == KpiSlotViewModel.NoneChannelId))
        {
            KpiChannelOptions.Insert(0, new DaqChannelItem(
                KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
            {
                DeviceName = "停用"
            });
        }

        // 2. 僅增量補入尚未存在於下拉選單的新通道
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

    // =========================================================================
    // 屬性變更同步至模擬引擎
    // =========================================================================
    partial void OnTimeScaleChanged(double value) => _engine.TimeScale = value;
    partial void OnThrottlePctChanged(double value) => _engine.SetThrottlePct(value);
    partial void OnExternalLoadPctChanged(double value) => _engine.SetExternalLoadTorquePct(value);
    partial void OnEngineTempCChanged(double value)
    {
        if (!_isSyncingTempFromEngine)
            _engine.SetEngineTempC(value);
    }
    partial void OnPlantFuelBiasChanged(double value) => _engine.PlantModel.PlantFuelBiasFactor = value;
    partial void OnSelectedAtvGearIndexChanged(int value)
    {
        _engine.SetAtvGearRange((AtvGearRange)Math.Clamp(value, 0, 3));
    }
    partial void OnCvtClutchEngageRpmChanged(double value) => _engine.SetCvtParameters(value, CvtWotShiftRpm);
    partial void OnCvtWotShiftRpmChanged(double value) => _engine.SetCvtParameters(CvtClutchEngageRpm, value);
    partial void OnThermalTimeScaleChanged(double value) => _engine.SetThermalTimeScale(value);
    partial void OnIntakeAirTempCChanged(double value) => _engine.SetIntakeAirTempC(value);

    partial void OnEnableIdleAirChanged(bool value) => _engine.Bypass.EnableIdleAirClosedLoop = value;
    partial void OnEnableIdleIgnitionChanged(bool value) => _engine.Bypass.EnableIdleIgnitionClosedLoop = value;
    partial void OnEnableO2ClosedLoopChanged(bool value) => _engine.Bypass.EnableO2ClosedLoop = value;
    partial void OnBypassColdStartChanged(bool value) => _engine.Bypass.BypassColdStartEnrichment = value;
    partial void OnBypassWarmupChanged(bool value) => _engine.Bypass.BypassWarmupEnrichment = value;
    partial void OnBypassWallFilmChanged(bool value) => _engine.Bypass.BypassTransientWallFilm = value;
    partial void OnBypassFuelCutoffChanged(bool value) => _engine.Bypass.BypassFuelCutoff = value;
    partial void OnBypassWotChanged(bool value) => _engine.Bypass.BypassWotEnrichment = value;
    partial void OnBypassKnockChanged(bool value) => _engine.Bypass.BypassKnockRetard = value;

    partial void OnParameterSearchTextChanged(string value) => ApplyParameterFilter();
    partial void OnSelectedParameterItemChanged(ParameterListItem? value)
    {
        SelectedParameterName = value?.Name;
    }
    partial void OnSelectedParameterNameChanged(string? value) => LoadSelectedParameterToEditor(value);
    partial void OnIsDaqRecordingChanged(bool value) => DaqRecorder.IsRecording = value;

    [RelayCommand]
    private void SwitchToSimulatorMode()
    {
        _incaPollTimer.Stop();
        _target = _simTarget;
        IsIncaOnlineMode = false;
        ActiveModeBadge = "Virtual Simulator";

        if (!string.IsNullOrEmpty(SelectedParameterName))
            LoadSelectedParameterToEditor(SelectedParameterName);

        StatusMessage = "已切換回【Virtual Simulator】記憶體物理模擬模式";
    }

    /// <summary>1. 切入「INCA 實車標定工作站」：純切換介面，不強制連線（可離線載入 DCM/A2L 編輯配置）。</summary>
    [RelayCommand]
    private void EnterIncaWorkstationOffline()
    {
        if (IsRunning) Stop();
        _target = _incaTarget;
        IsIncaOnlineMode = true;
        _incaTarget.IsMonitoring = false;

        if (!_incaTarget.IsConnected)
            ActiveModeBadge = "INCA 工作站 (離線編輯)";

        // 若目前沒有載入任何 DCM/A2L，保持乾淨空白（不塞入模擬器 [ECU] 假通道）
        if (string.IsNullOrEmpty(LoadedFileName) || LoadedFileName.Contains("內建預設"))
        {
            _allParameters.Clear();
            FilteredParameters.Clear();
            SelectedParameterItem = null;
            SelectedParameterName = null;
            SelectedTableView = null;
            SelectedParameterChineseName = "（尚未載入 .DCM / .A2L）";
            SelectedParameterInfo = "請載入 .DCM / .A2L 或點擊「🔌 連線 INCA」";

            DaqChannels.Clear();
            foreach (var slot in KpiSlots)
                slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;

            LoadedFileName = "離線模式 (請載入 DCM/A2L 或點擊「連線 INCA」)";
            ApplyWatchFilter();
            RefreshKpiSlots();
        }

        RebuildAutoFuelMapView();
        StatusMessage = "已進入 INCA 實車工作站（目前離線：可先載入 DCM/A2L 編輯配置，或按「🔌 連線 INCA」）";
    }

    private sealed record IncaMeasureCacheItem(string Name, string DeviceName, string FullIncaName, string Description);
    private sealed record IncaCalCacheItem(string Name, DcmBlockKind Kind, string Description = "");
    private sealed class IncaMetadataCacheDto
    {
        public string ExperimentName { get; set; } = string.Empty;
        public string DatasetInfo { get; set; } = string.Empty;
        public List<IncaMeasureCacheItem> Measures { get; set; } = new();
        public List<IncaCalCacheItem> Calibrations { get; set; } = new();
    }

    private static string GetIncaCacheFilePath(string expName, string dsInfo)
    {
        string raw = $"{expName}_{dsInfo}";
        foreach (char c in Path.GetInvalidFileNameChars())
            raw = raw.Replace(c, '_');
        raw = raw.Replace(' ', '_').Replace('/', '_').Replace('\\', '_').Replace('|', '_');
        raw = System.Text.RegularExpressions.Regex.Replace(raw, "_+", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(raw)) raw = "DefaultExperiment";
        string dir = Path.Combine(AppContext.BaseDirectory, "IncaMetadataCache");
        return Path.Combine(dir, $"DictCache_{raw}.json");
    }

    private static void FlushUiProgress()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
            null);
        Dispatcher.PushFrame(frame);
    }

    /// <summary>2. 手動點擊「🔌 連線 INCA」：優先使用本機專案快取秒連，無快取時於背景極速枚舉並寫入快取。</summary>
    [RelayCommand]
    private Task ConnectIncaExperimentAsync() => ConnectIncaExperimentInternalAsync(forceRefresh: false);

    /// <summary>忽略本機快取，強制從 INCA 重新讀取最新量測變數與標定清單。</summary>
    [RelayCommand]
    private Task RefreshIncaMetadataCacheAsync() => ConnectIncaExperimentInternalAsync(forceRefresh: true);

    private async Task ConnectIncaExperimentInternalAsync(bool forceRefresh)
    {
        if (IsConnectingInca) return;
        if (IsRunning) Stop();

        IsConnectingInca = true;
        _isEnumeratingInca = true;
        _incaTarget.IsMonitoring = false;

        try
        {
            ConnectProgressValue = 15;
            ConnectProgressText = "正在連線至開啟中的 INCA Experiment...";
            await Task.Yield();

            try
            {
                // 每次按下連線皆重新綁定 INCA 目前前景開啟的 Experiment，確保切換不同廠牌/A2L 時立即偵測到變更
                string connMsg = await _incaTarget.RunOnStaAsync(() => _incaTarget.Connect());
                StatusMessage = connMsg;
                IsIncaConnected = true;
            }
            catch (Exception ex)
            {
                IsIncaConnected = false;
                StatusMessage = $"連線失敗：{ex.Message}";
                if (App.AutoDiagSeconds <= 0)
                    MessageBox.Show($"INCA 連線失敗：\n{ex.Message}", "INCA 連線失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _target = _incaTarget;
            IsIncaOnlineMode = true;

            ConnectProgressValue = 45;
            ConnectProgressText = forceRefresh
                ? "正在從 INCA 極速枚舉最新清單 (並更新本機快取)..."
                : "正在檢查本機專案快取或從 INCA 極速讀取清單...";

            var savedSlotNames = KpiSlots.Select(s => s.SelectedChannelName).ToList();

            // 切換/連線新 Experiment 時，先清空上一個專案的動態說明字典（僅保留 a2l_zh_dict.json 手動覆寫）
            EcuVariableChineseDictionary.ResetProjectDynamicDescriptions();

            // 在背景 STA 執行緒快速取得 Experiment / Project / Dataset 名稱 (< 5ms)
            var (expName, dsInfo) = _incaTarget.GetCurrentDatasetInfo();
            string cachePath = GetIncaCacheFilePath(expName, dsInfo);

            // 先於背景執行緒檢查並讀取該 ECU 版本專屬 JSON 字典快取（純檔案 I/O，不碰 COM）
            IncaMetadataCacheDto? cachedDto = null;
            if (!forceRefresh && File.Exists(cachePath))
            {
                cachedDto = await Task.Run(() =>
                {
                    try { return JsonSerializer.Deserialize<IncaMetadataCacheDto>(File.ReadAllText(cachePath)); }
                    catch { return null; }
                });
            }

            List<(string Name, string DeviceName, string FullIncaName, string Comment)>? rawMeas = null;
            List<(CalibrationParameter Param, string Comment)>? rawCal = null;
            bool usedCache = cachedDto != null &&
                             cachedDto.Measures.Count > 0 &&
                             (string.IsNullOrWhiteSpace(dsInfo) ||
                              string.Equals(cachedDto.DatasetInfo, dsInfo, StringComparison.OrdinalIgnoreCase));

            if (usedCache && cachedDto != null)
            {
                if (!string.IsNullOrWhiteSpace(cachedDto.DatasetInfo))
                    dsInfo = cachedDto.DatasetInfo;
                var mappings = cachedDto.Measures.Select(m => (m.Name, m.FullIncaName)).ToList();
                await _incaTarget.RunOnStaAsync(() =>
                {
                    _incaTarget.RestoreCleanNameMappings(mappings);
                    return true;
                });
            }
            else
            {
                ConnectProgressValue = 25;
                ConnectProgressText = "正在向 INCA 取得量測清單與英文說明...";
                StatusMessage = "⏳ 首次遇到此 ECU 版本，正在從 INCA 讀取清單與 Description 並自動翻譯...";

                var uiDispatcher = Application.Current?.Dispatcher;
                var enumRes = await _incaTarget.RunOnStaAsync(() =>
                {
                    var meas = _incaTarget.FetchAllMeasureMetadataFromIncaFast((cur, total) =>
                    {
                        int pct = total > 0 ? 25 + (int)(35.0 * cur / total) : 45;
                        uiDispatcher?.BeginInvoke(() =>
                        {
                            ConnectProgressValue = pct;
                            ConnectProgressText = $"正在掃描量測訊號與說明 ({cur:N0} / {total:N0})...";
                            StatusMessage = $"⏳ 正在掃描量測訊號與說明：{cur:N0} / {total:N0} ({pct}%)";
                        });
                    });

                    var cal = _incaTarget.FetchAllCalibrationMetadataFromIncaFast(out string fastDs, (cur, total) =>
                    {
                        int pct = total > 0 ? 60 + (int)(25.0 * cur / total) : 75;
                        uiDispatcher?.BeginInvoke(() =>
                        {
                            ConnectProgressValue = pct;
                            ConnectProgressText = $"正在掃描標定參數與說明 ({cur:N0} / {total:N0})...";
                            StatusMessage = $"⏳ 正在掃描標定參數與說明：{cur:N0} / {total:N0} ({pct}%)";
                        });
                    });

                    return (meas, cal, fastDs);
                });

                rawMeas = enumRes.meas;
                rawCal = enumRes.cal;
                if (!string.IsNullOrWhiteSpace(enumRes.fastDs))
                    dsInfo = enumRes.fastDs;
                cachePath = GetIncaCacheFilePath(expName, dsInfo);
            }

            var bgLoad = await Task.Run(() =>
            {
                if (usedCache && cachedDto != null)
                {
                    // 載入本版本專屬字典至記憶體動態層
                    var dynEntries = new List<KeyValuePair<string, string>>(cachedDto.Measures.Count + cachedDto.Calibrations.Count);
                    foreach (var m in cachedDto.Measures)
                    {
                        if (!string.IsNullOrWhiteSpace(m.Description))
                            dynEntries.Add(new KeyValuePair<string, string>(m.Name, m.Description));
                    }
                    foreach (var c in cachedDto.Calibrations)
                    {
                        if (!string.IsNullOrWhiteSpace(c.Description))
                            dynEntries.Add(new KeyValuePair<string, string>(c.Name, c.Description));
                    }
                    EcuVariableChineseDictionary.LoadProjectDynamicDescriptions(dynEntries);

                    var finalMeas = cachedDto.Measures
                        .Select(m => new A2lMeasureEntry(m.Name, EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Description), ""))
                        .ToList();

                    var kpiList = new List<DaqChannelItem>(cachedDto.Measures.Count + 1)
                    {
                        new DaqChannelItem(KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
                        { DeviceName = "停用" }
                    };
                    foreach (var m in cachedDto.Measures)
                    {
                        string desc = EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Description);
                        kpiList.Add(new DaqChannelItem(m.Name, desc, "", "#2563EB", _ => 0, false)
                        {
                            DeviceName = string.IsNullOrWhiteSpace(m.DeviceName) ? "INCA" : m.DeviceName
                        });
                    }

                    var calParams = cachedDto.Calibrations
                        .Select(c => new CalibrationParameter
                        {
                            Name = c.Name,
                            Kind = c.Kind,
                            LongName = EcuVariableChineseDictionary.ResolveChineseDescription(c.Name, c.Description)
                        })
                        .ToList();

                    return (finalMeas, kpiList, calParams, dsInfo, usedCache: true);
                }

                var measSrc = rawMeas ?? new List<(string Name, string DeviceName, string FullIncaName, string Comment)>();
                var calSrc = rawCal ?? new List<(CalibrationParameter Param, string Comment)>();

                var calParamsLive = new List<CalibrationParameter>(calSrc.Count);
                var cacheCalList = new List<IncaCalCacheItem>(calSrc.Count);
                foreach (var (param, comment) in calSrc)
                {
                    string bilingual = EcuDescriptionTranslator.TranslateToBilingual(comment);
                    string resolved = !string.IsNullOrWhiteSpace(bilingual)
                        ? bilingual
                        : EcuVariableChineseDictionary.ResolveChineseDescription(param.Name, "");
                    EcuVariableChineseDictionary.SetProjectDynamicDescription(param.Name, resolved);
                    param.LongName = EcuVariableChineseDictionary.ResolveChineseDescription(param.Name, resolved);
                    calParamsLive.Add(param);
                    cacheCalList.Add(new IncaCalCacheItem(param.Name, param.Kind, resolved));
                }

                var calNameSet = new HashSet<string>(
                    calParamsLive.Select(p => p.Name),
                    StringComparer.OrdinalIgnoreCase);

                var sortedMeas = measSrc
                    .Where(m => m.Name.StartsWith("B_", StringComparison.OrdinalIgnoreCase) || !calNameSet.Contains(m.Name))
                    .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var finalMeasLive = new List<A2lMeasureEntry>(sortedMeas.Count);
                var kpiListLive = new List<DaqChannelItem>(sortedMeas.Count + 1)
                {
                    new DaqChannelItem(KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
                    { DeviceName = "停用" }
                };
                var cacheMeasList = new List<IncaMeasureCacheItem>(sortedMeas.Count);

                foreach (var m in sortedMeas)
                {
                    string bilingual = EcuDescriptionTranslator.TranslateToBilingual(m.Comment);
                    string resolved = !string.IsNullOrWhiteSpace(bilingual)
                        ? bilingual
                        : EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, "");
                    EcuVariableChineseDictionary.SetProjectDynamicDescription(m.Name, resolved);
                    string finalDesc = EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, resolved);

                    finalMeasLive.Add(new A2lMeasureEntry(m.Name, finalDesc, ""));
                    kpiListLive.Add(new DaqChannelItem(m.Name, finalDesc, "", "#2563EB", _ => 0, false)
                    {
                        DeviceName = string.IsNullOrWhiteSpace(m.DeviceName) ? "INCA" : m.DeviceName
                    });
                    cacheMeasList.Add(new IncaMeasureCacheItem(m.Name, m.DeviceName, m.FullIncaName, resolved));
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                    var dto = new IncaMetadataCacheDto
                    {
                        ExperimentName = expName,
                        DatasetInfo = dsInfo,
                        Measures = cacheMeasList,
                        Calibrations = cacheCalList
                    };
                    File.WriteAllText(cachePath, JsonSerializer.Serialize(dto));
                }
                catch { }

                return (finalMeas: finalMeasLive, kpiList: kpiListLive, calParams: calParamsLive, dsInfo, usedCache: false);
            });

            ConnectProgressValue = 90;
            ConnectProgressText = "正在綁定畫面配置與下拉選單...";

            _allA2lMeasurements = bgLoad.finalMeas;
            LoadedA2lFileName = $"INCA Live ({bgLoad.finalMeas.Count:N0} 訊號)";
            FilterA2lMeasurements(NewIncaChannelName);

            // 整批建立共享選項集合並單次指派
            var kpiMap = new Dictionary<string, DaqChannelItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in bgLoad.kpiList)
                kpiMap[item.Name] = item;
            foreach (var ch in DaqChannels)
            {
                if (!kpiMap.ContainsKey(ch.Name))
                    kpiMap[ch.Name] = ch;
            }
            foreach (var sName in savedSlotNames)
            {
                if (!string.IsNullOrWhiteSpace(sName) &&
                    sName != KpiSlotViewModel.NoneChannelId &&
                    !kpiMap.ContainsKey(sName))
                {
                    string zh = EcuVariableChineseDictionary.ResolveChineseDescription(sName, "");
                    kpiMap[sName] = new DaqChannelItem(sName, zh, "-", "#2563EB", _ => 0, false) { DeviceName = "INCA" };
                }
            }

            KpiChannelOptions = new ObservableCollection<DaqChannelItem>(kpiMap.Values);

            foreach (var slot in KpiSlots) slot.SuspendFilterRefresh = true;
            try
            {
                for (int i = 0; i < KpiSlots.Count && i < savedSlotNames.Count; i++)
                    KpiSlots[i].SelectedChannelName = savedSlotNames[i];
            }
            finally
            {
                foreach (var slot in KpiSlots)
                {
                    slot.SuspendFilterRefresh = false;
                    slot.RefreshFilter();
                }
            }

            var validSet = new HashSet<string>(bgLoad.finalMeas.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var ch in DaqChannels)
            {
                if (validSet.Contains(ch.Name))
                {
                    ch.IsAvailableInA2l = true;
                    ch.LinkStatus = "待命";
                    ch.Description = EcuVariableChineseDictionary.ResolveChineseDescription(ch.Name, "");
                }
            }
            ApplyWatchFilter();
            RefreshKpiSlots();

            string dsInfoFinal = bgLoad.dsInfo;
            var calParamsFinal = bgLoad.calParams;

            // 更新左側標定清單 (保留先前已載入 DCM/A2L 的座標軸與單位作為備援)
            if (calParamsFinal.Count > 0)
            {
                var existingAxes = _calibration.Document.Parameters.Values
                    .Where(p => p.AxisX.Length > 0 || p.AxisY.Length > 0)
                    .ToDictionary(
                        p => p.Name,
                        p => (p.AxisX, p.AxisY, p.UnitX, p.UnitY, p.UnitW, p.Function),
                        StringComparer.OrdinalIgnoreCase);

                _calibration.Document.Parameters.Clear();
                DiffService.Clear();
                foreach (var p in calParamsFinal)
                {
                    if (existingAxes.TryGetValue(p.Name, out var cached))
                    {
                        if (cached.AxisX.Length > 0) p.AxisX = cached.AxisX;
                        if (cached.AxisY.Length > 0) p.AxisY = cached.AxisY;
                        if (string.IsNullOrEmpty(p.UnitX)) p.UnitX = cached.UnitX;
                        if (string.IsNullOrEmpty(p.UnitY)) p.UnitY = cached.UnitY;
                        if (string.IsNullOrEmpty(p.UnitW)) p.UnitW = cached.UnitW;
                        if (string.IsNullOrEmpty(p.Function)) p.Function = cached.Function;
                    }
                    _calibration.Document.Parameters[p.Name] = p;
                }

                LoadedFileName = string.IsNullOrWhiteSpace(dsInfoFinal)
                    ? $"INCA Live ({calParamsFinal.Count} 參數)"
                    : $"INCA Live [{dsInfoFinal}] ({calParamsFinal.Count} 參數)";

                RefreshParameterIndex();
                if (FilteredParameters.Count > 0)
                    SelectedParameterItem = FilteredParameters[0];
            }

            ActiveModeBadge = string.IsNullOrEmpty(dsInfoFinal)
                ? $"INCA Online ({_incaTarget.ExperimentName})"
                : $"INCA Online ({dsInfoFinal})";

            _incaStopwatch.Restart();
            ChartCleared?.Invoke();
            DaqRecorder.Clear();
            AutoTune.Reset();
            _incaPollTimer.Start();

            if (!string.IsNullOrEmpty(SelectedParameterName))
                LoadSelectedParameterToEditor(SelectedParameterName);

            RebuildAutoFuelMapView();

            ConnectProgressValue = 100;
            RefreshIncaHardwareAndRunState();
            string cacheTag = bgLoad.usedCache ? "⚡ 本機專案快取秒連" : "✅ INCA 極速枚舉並已建立快取";
            StatusMessage = $"{cacheTag}（{bgLoad.finalMeas.Count:N0} 量測訊號 / {calParamsFinal.Count:N0} 標定參數），原畫面配置已保留";
        }
        catch (Exception ex)
        {
            IsIncaConnected = false;
            StatusMessage = $"連線失敗：{ex.Message}";
            MessageBox.Show($"INCA 連線失敗：\n{ex.Message}", "INCA 連線失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isEnumeratingInca = false;
            IsConnectingInca = false;
        }
    }

    /// <summary>
    /// 將 INCA Experiment 枚舉出的所有真實量測變數一次性更新至 8x3 卡片下拉選單（保留「（不使用）」在第一項）。
    /// </summary>
    private void RefreshKpiAvailableChannelsFromExperiment(
        IEnumerable<(string Name, string DeviceName, string Unit, string Comment)> measures)
    {
        var list = new List<DaqChannelItem>
        {
            new DaqChannelItem(KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
            {
                DeviceName = "停用"
            }
        };

        foreach (var m in measures.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            string zh = EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Comment);
            list.Add(new DaqChannelItem(m.Name, zh, m.Unit, "#2563EB", _ => 0, false)
            {
                DeviceName = string.IsNullOrWhiteSpace(m.DeviceName) ? "INCA" : m.DeviceName
            });
        }

        KpiChannelOptions = new ObservableCollection<DaqChannelItem>(list);
    }

    /// <summary>
    /// 載入本機 .A2L 後同步更新 8x3 卡片下拉選單（保留既有配置選項並補齊所有 A2L 變數含 B_ 旗標）。
    /// </summary>
    private void RefreshKpiAvailableChannelsFromA2l(IEnumerable<A2lMeasureEntry> entries)
    {
        var savedSlotNames = KpiSlots.Select(s => s.SelectedChannelName).ToList();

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
                list.Add(existing);
        }

        foreach (var m in entries.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!seen.Add(m.Name)) continue;
            list.Add(new DaqChannelItem(m.Name, m.Description, m.Unit, "#2563EB", _ => 0, false)
            {
                DeviceName = "A2L"
            });
        }

        KpiChannelOptions = new ObservableCollection<DaqChannelItem>(list);

        for (int i = 0; i < KpiSlots.Count && i < savedSlotNames.Count; i++)
            KpiSlots[i].SelectedChannelName = savedSlotNames[i];
        RefreshKpiSlots();
    }

    [RelayCommand]
    private void DisconnectInca()
    {
        _incaPollTimer.Stop();
        _incaTarget.Disconnect();
        IsIncaConnected = false;
        IncaMeasureStatusText = "INCA 量測狀態：未啟動";
        SwitchToSimulatorMode();
        StatusMessage = "已中斷 ETAS INCA 連線，自動切回 Virtual Simulator 模式";
    }

    [ObservableProperty] private string _incaMeasureStatusText = "INCA 量測狀態：未啟動";
    [ObservableProperty] private bool _isIncaRecordingActive;
    [ObservableProperty] private string _incaRunStateBadge = "INCA: 未連線";
    [ObservableProperty] private string _incaRunStateBg = "#FEE2E2";
    [ObservableProperty] private string _incaRunStateFg = "#991B1B";
    private int _incaPollFailCount;
    private DateTime _lastIncaStatusCheckUtc = DateTime.MinValue;

    private void RefreshIncaHardwareAndRunState()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected)
        {
            IncaRunStateBadge = "INCA: 未連線";
            IncaRunStateBg = "#FEE2E2";
            IncaRunStateFg = "#991B1B";
            return;
        }

        UpdateRunStateBadgeFromStatus(_incaTarget.GetIncaLiveStatus());
    }

    private void UpdateRunStateBadgeFromStatus((bool IsEcuConnected, bool IsMeasuring, bool IsRecording, string StatusSummary) status)
    {
        var (ecuOk, isStart, isRec, summary) = status;
        IncaMeasureStatusText = summary;
        string ecuText = ecuOk ? "ECU已連" : "ECU未連";

        if (isRec)
        {
            IncaRunStateBadge = $"● {ecuText} | 🔴 F12 錄製中";
            IncaRunStateBg = "#FCE7F3";
            IncaRunStateFg = "#9D174D";
        }
        else if (isStart)
        {
            IncaRunStateBadge = $"● {ecuText} | ▶ F11 START 運行中";
            IncaRunStateBg = "#DCFCE7";
            IncaRunStateFg = "#166534";
        }
        else
        {
            IncaRunStateBadge = $"● {ecuText} | ⏸ F11 未啟動 (無即時值)";
            IncaRunStateBg = "#FEF3C7";
            IncaRunStateFg = "#92400E";
        }
    }

    [RelayCommand]
    private async Task InitializeIncaHardwareAsync()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected)
        {
            StatusMessage = "請先點擊「🔌 連線 INCA」連線至 Experiment。";
            return;
        }

        _isEnumeratingInca = true;
        try
        {
            StatusMessage = "正在通知 INCA 初始化硬體並連線至 ECU...";
            await Task.Yield();

            bool ok = _incaTarget.TryInitializeIncaHardware(out string msg);
            RefreshIncaHardwareAndRunState();
            StatusMessage = msg;

            if (!ok)
            {
                MessageBox.Show(msg, "INCA 連線 ECU", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 檢查 ECU 與本機 Dataset 的 Memory Page Checksum 是否一致
            if (_incaTarget.CheckMemoryPageStatus(out bool dataConform, out bool isWorkPage, out string pageDetail) && !dataConform)
            {
                var choice = MessageBox.Show(
                    $"偵測到 ECU 與本機 Dataset 校驗碼不一致 ({pageDetail})：\n\n" +
                    "• 按「是 (Yes)」：將本機 Working Page 下載至 ECU (Download)\n" +
                    "• 按「否 (No)」：從 ECU 上傳實車數值至本機 (Upload)\n" +
                    "• 按「取消 (Cancel)」：暫不處理，維持現狀",
                    "INCA Memory Page 不一致",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (choice == MessageBoxResult.Yes || choice == MessageBoxResult.No)
                {
                    if (_incaTarget.TrySyncMemoryPage(downloadToEcu: choice == MessageBoxResult.Yes, out string syncMsg))
                    {
                        StatusMessage = syncMsg;
                        if (!string.IsNullOrEmpty(SelectedParameterName))
                            LoadSelectedParameterToEditor(SelectedParameterName);
                    }
                    else
                    {
                        MessageBox.Show(syncMsg, "Memory Page 同步失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            else if (!isWorkPage)
            {
                StatusMessage = $"⚠️ {pageDetail}（建議在 INCA 切至 Working Page 才能即時修改參數）";
            }
        }
        finally
        {
            _isEnumeratingInca = false;
        }
    }

    /// <summary>1. 啟動監控：僅開啟本程式資料讀取傳輸，完全不動 INCA 的量測或錄製狀態。</summary>
    [RelayCommand]
    private void StartMonitorOnly()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected)
        {
            StatusMessage = "請先切換至「INCA 實車標定工作站」並確認已連線 INCA。";
            return;
        }

        _incaPollFailCount = 0;
        _incaTarget.ResumeMonitoringCaches();
        _ = _incaTarget.RunOnStaAsync(() => _incaTarget.RefreshActiveMeasureLabels());
        _incaTarget.IsMonitoring = true;
        IncaMeasureStatusText = "INCA 監控狀態：● 資料接收中 (唯讀監控)";
        StatusMessage = "▶ 已啟動資料傳輸監控（唯讀模式，不影響 INCA 原有量測與錄製）";
    }

    /// <summary>2. 量測：若 INCA 尚未按 F11 啟動量測，由此鈕觸發 INCA 開始量測並同步開啟監控。</summary>
    [RelayCommand]
    private async Task StartIncaHardwareMeasureAsync()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected)
        {
            MessageBox.Show("請先點擊「🔌 INCA 實車標定工作站」連線。", "INCA 量測", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _incaPollFailCount = 0;
        _incaTarget.ResumeMonitoringCaches();
        var res = await _incaTarget.RunOnStaAsync(() =>
        {
            bool ok = _incaTarget.TryTriggerIncaHardwareMeasure(out string msg);
            return (ok, msg);
        });
        if (res.ok)
        {
            IncaMeasureStatusText = "INCA 監控狀態：● 硬體量測與監控中";
            StatusMessage = $"⏺ {res.msg}";
        }
        else
        {
            MessageBox.Show(res.msg, "啟動 INCA 量測", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>3. 結束：僅停止本程式的資料輪詢與自動標定，絕對不會停止 INCA 正在進行的量測或錄影。</summary>
    [RelayCommand]
    private void StopMonitorSafely()
    {
        _incaTarget.IsMonitoring = false;
        IsKrkteSampling = false;
        KrkteAdvisor.IsSampling = false;

        if (IsAutoFuelCalRunning || AutoCalibrator.Config.IsRunning)
        {
            IsAutoFuelCalRunning = false;
            AutoCalibrator.Config.IsRunning = false;
        }

        IncaMeasureStatusText = "INCA 監控狀態：■ 本地監控已暫停 (INCA 原狀維持)";
        StatusMessage = "⏹ 已結束本程式資料傳輸監控（INCA 端量測與錄製維持原狀，未被停止）";
    }

    [RelayCommand]
    private Task StartIncaMeasurement() => StartIncaHardwareMeasureAsync();

    [RelayCommand]
    private void StopIncaMeasurement() => StopMonitorSafely();

    [RelayCommand]
    private void StartIncaRecord()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected)
        {
            StatusMessage = "請先連線至 INCA 實車標定工作站。";
            return;
        }

        if (_incaTarget.TryStartIncaRecording(out string msg))
        {
            IsIncaRecordingActive = true;
            IncaMeasureStatusText = "INCA 監控狀態：🔴 錄製中 (F12)";
            StatusMessage = msg;
        }
        else
        {
            MessageBox.Show(msg, "INCA 錄製", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void StopAndSaveIncaRecord()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected) return;

        string folder = string.IsNullOrWhiteSpace(AutoFuelLogFolder)
            ? Path.Combine(AppContext.BaseDirectory, "AutoCalLogs")
            : AutoFuelLogFolder;

        string fileName = $"INCA_{DateTime.Now:yyyyMMdd_HHmmss}";
        bool useMdf4 = AutoFuelLogFormatIndex == 0;

        if (_incaTarget.TryStopAndSaveIncaRecording(folder, fileName, useMdf4, out _, out string msg))
        {
            IsIncaRecordingActive = false;
            IncaMeasureStatusText = "INCA 監控狀態：● 資料接收中";
            StatusMessage = msg;
        }
        else
        {
            IsIncaRecordingActive = false;
            MessageBox.Show(msg, "INCA 存檔", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void StopAllIncaHardware()
    {
        _incaTarget.StopIncaHardwareVisualization();
        IsIncaRecordingActive = false;
        IncaMeasureStatusText = "INCA 量測狀態：■ 已停止";
        StatusMessage = "⏹ 已停止本程式監控與 INCA 硬體播放/量測狀態";
    }

    [RelayCommand]
    private void ResetWatchMinMax()
    {
        foreach (var ch in DaqChannels)
            ch.ResetMinMax();
        StatusMessage = "已重置所有監控變數的 Min / Max 紀錄";
    }

    private async void OnIncaPollTick(object? sender, EventArgs e)
    {
        // 1. 防止重入：若上一輪背景讀取還在進行中，直接跳過本輪，絕不堆疊阻塞
        if (System.Threading.Interlocked.CompareExchange(ref _isPollingInca, 1, 0) != 0)
            return;

        bool shouldMonitor = false;
        int pollSignalCount = 0;
        long comReadMs = 0;
        Stopwatch? uiSw = null;
        Stopwatch? totalSw = null;

        try
        {
            if (_isEnumeratingInca || !IsIncaOnlineMode || !_incaTarget.IsConnected)
                return;

            totalSw = Stopwatch.StartNew();
            var sw = Stopwatch.StartNew();
            shouldMonitor = _incaTarget.IsMonitoring;
            bool needStatusCheck = (DateTime.UtcNow - _lastIncaStatusCheckUtc).TotalSeconds >= 2.5;

            var activePollNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (shouldMonitor)
            {
                foreach (var slot in KpiSlots)
                {
                    if (!string.IsNullOrWhiteSpace(slot.SelectedChannelName) &&
                        slot.SelectedChannelName != KpiSlotViewModel.NoneChannelId)
                    {
                        activePollNames.Add(slot.SelectedChannelName);
                    }
                }
                foreach (var ch in DaqChannels)
                {
                    if (ch.IsSelected)
                        activePollNames.Add(ch.Name);
                }
                if (IsAutoFuelCalRunning || IsKrkteSampling)
                {
                    activePollNames.Add("nmot_w");
                    activePollNames.Add("rl_w");
                    activePollNames.Add("wdkba_w");
                    activePollNames.Add("fr_w");
                    activePollNames.Add("b_lr");
                    activePollNames.Add("B_sa");
                    activePollNames.Add("EngDa_tEng");
                }
                if (UseExternalAfrMode && !string.IsNullOrWhiteSpace(ExternalAfrChannelName))
                    activePollNames.Add(ExternalAfrChannelName);
                if (IsAutoFuelCalRunning && !string.IsNullOrWhiteSpace(AutoFuelAfrChannelName))
                    activePollNames.Add(AutoFuelAfrChannelName);
            }

            pollSignalCount = activePollNames.Count;
            double elapsedSec = _incaStopwatch.Elapsed.TotalSeconds;

            // 2. 在專用 [STAThread] 背景 COM 執行緒執行讀取：零跨執行緒封送開銷，且完全不阻塞 WPF UI 主執行緒
            var comSw = Stopwatch.StartNew();
            var bg = await _incaTarget.RunOnStaAsync(() =>
            {
                if (!_incaTarget.ValidateBoundExperiment(out _))
                {
                    return (Valid: false, StoppedByInca: false, StatusUpdated: false,
                            Status: default((bool, bool, bool, string)),
                            Snapshot: new Dictionary<string, (double Val, long Ms)>());
                }

                bool statusUpdated = false;
                (bool, bool, bool, string) liveStatus = default;
                if (needStatusCheck)
                {
                    liveStatus = _incaTarget.GetIncaLiveStatus();
                    statusUpdated = true;
                }

                if (!shouldMonitor)
                {
                    return (Valid: true, StoppedByInca: false, StatusUpdated: statusUpdated,
                            Status: liveStatus,
                            Snapshot: new Dictionary<string, (double Val, long Ms)>());
                }

                // 若 INCA 端已被按下 STOP (F11 停止量測)，立即通知 UI 暫停監控，不對已停止的通道發送讀取
                if (!_incaTarget.IsMeasuring)
                {
                    return (Valid: true, StoppedByInca: true, StatusUpdated: statusUpdated,
                            Status: liveStatus,
                            Snapshot: new Dictionary<string, (double Val, long Ms)>());
                }

                _incaTarget.BeginPollRound();
                var dict = new Dictionary<string, (double Val, long Ms)>(StringComparer.OrdinalIgnoreCase);
                var budgetSw = Stopwatch.StartNew();
                foreach (string varName in activePollNames)
                {
                    if (budgetSw.ElapsedMilliseconds > 120)
                        break;
                    if (_incaTarget.TryReadMeasure(varName, out double v, out long ms))
                        dict[varName] = (v, ms);
                }

                return (Valid: true, StoppedByInca: false, StatusUpdated: statusUpdated,
                        Status: liveStatus, Snapshot: dict);
            });
            comSw.Stop();
            comReadMs = comSw.ElapsedMilliseconds;
            uiSw = Stopwatch.StartNew();

            if (!bg.Valid)
                return;

            if (bg.StatusUpdated)
            {
                _lastIncaStatusCheckUtc = DateTime.UtcNow;
                UpdateRunStateBadgeFromStatus(bg.Status);
            }

            if (!shouldMonitor)
                return;

            if (bg.StoppedByInca)
            {
                _incaTarget.IsMonitoring = false;
                RefreshIncaHardwareAndRunState();
                StatusMessage = "⏸ 偵測到 INCA 已停止量測 (F11 STOP)，已自動暫停本程式讀取以避免卡頓（按 ▶ 啟動 或 ⏺ 量測 可恢復）";
                return;
            }

            var rawSnapshot = bg.Snapshot;

            var snapshot = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in rawSnapshot)
                snapshot[kv.Key] = kv.Value.Val;

            foreach (var ch in DaqChannels)
            {
                if (!ch.IsSelected && !activePollNames.Contains(ch.Name))
                    continue;

                if (rawSnapshot.TryGetValue(ch.Name, out var item))
                    ch.UpdateValueWithTiming(item.Val, item.Ms);
                else if (ch.LinkStatus != "✔ 線上")
                    ch.LinkStatus = "無此變數";
            }

            _incaTarget.ApplySnapshotToState(_incaLiveState, snapshot, elapsedSec);
            _incaPollFailCount = 0;

            foreach (var slot in KpiSlots)
            {
                if (!string.IsNullOrWhiteSpace(slot.SelectedChannelName) &&
                    slot.SelectedChannelName != KpiSlotViewModel.NoneChannelId &&
                    rawSnapshot.TryGetValue(slot.SelectedChannelName, out var snapItem))
                {
                    if (!DaqChannels.Any(d => string.Equals(d.Name, slot.SelectedChannelName, StringComparison.OrdinalIgnoreCase)))
                    {
                        var optCh = KpiChannelOptions.FirstOrDefault(c => string.Equals(c.Name, slot.SelectedChannelName, StringComparison.OrdinalIgnoreCase));
                        optCh?.UpdateValueWithTiming(snapItem.Val, snapItem.Ms);
                    }
                    slot.Refresh();
                }
            }

            sw.Stop();
            var slowest = rawSnapshot.OrderByDescending(kv => kv.Value.Ms).FirstOrDefault();
            string slowInfo = slowest.Key != null ? $" | 最慢: {slowest.Key} ({slowest.Value.Ms}ms)" : "";
            string errHint = (rawSnapshot.Count == 0 && activePollNames.Count > 0 && !string.IsNullOrEmpty(_incaTarget.LastReadError))
                ? $" | 原因: {_incaTarget.LastReadError}"
                : "";
            StatusMessage = $"▶ 監控中 | 有效: {rawSnapshot.Count}/{activePollNames.Count} | 總耗時: {sw.ElapsedMilliseconds} ms{slowInfo}{errHint}";

            SyncAutoFuelConfigFromUi();
            var afrCh = DaqChannels.FirstOrDefault(c =>
                string.Equals(c.Name, AutoFuelAfrChannelName, StringComparison.OrdinalIgnoreCase));
            double measAfr = afrCh != null ? afrCh.CurrentValue : (_incaLiveState.lambda_ist * AutoFuelStoichAfr);

            bool needGridRefresh = AutoCalibrator.Step(_incaLiveState, measAfr, _target, out string? updatedMap, DaqChannels);
            AutoFuelStatusBanner = AutoCalibrator.StatusBanner;
            AutoFuelLiveReadout =
                $"目標 AFR: {AutoCalibrator.CurrentTargetAfr:F2} | 實測 AFR: {measAfr:F2} | 誤差: {AutoCalibrator.CurrentErrorPct:+0.00;-0.00;0.00}%";

            if (needGridRefresh)
            {
                if (updatedMap != null && string.Equals(SelectedParameterName, updatedMap, StringComparison.OrdinalIgnoreCase))
                    LoadSelectedParameterToEditor(updatedMap);
                RebuildAutoFuelMapView();
                RefreshDiffList();
                DirtyVersion++;
            }
            else
            {
                if (AutoFuelMapView == null)
                    RebuildAutoFuelMapView();
                else
                    AutoFuelVisualVersion++;
            }

            if (IsKrkteSampling)
            {
                KrkteAdvisor.Mode = KrkteModeIndex == 0 ? KrkteRefMode.ExternalAfr : KrkteRefMode.ClosedLoopO2;
                KrkteAdvisor.TargetAfr = KrkteTargetAfr;
                KrkteAdvisor.TargetO2Trim = KrkteTargetO2Trim;
                KrkteAdvisor.HoldTimeSec = KrkteHoldTimeSec;

                bool hasNewPoint = KrkteAdvisor.Tick(_incaLiveState, CurrentKrkteValue, measAfr, 0.2);
                KrkteAdvisorStatus = KrkteAdvisor.StatusText;
                if (hasNewPoint)
                {
                    SuggestedKrkteDisplay = KrkteAdvisor.LatestSuggestedKrkte.ToString("F6", CultureInfo.InvariantCulture);
                    AverageKrkteDisplay = KrkteAdvisor.AverageSuggestedKrkte.ToString("F6", CultureInfo.InvariantCulture);
                }
            }

            var snap = SimulationSnapshot.FromState(_incaLiveState);
            ApplySnapshotToUi(snap);
            if (IsScopeChartEnabled)
                ChartPointReceived?.Invoke(snap);
            OnStateSampled(_incaLiveState.Clone());

            uiSw.Stop();
            totalSw.Stop();
        }
        catch (Exception ex)
        {
            if (++_incaPollFailCount >= 3)
            {
                _incaPollTimer?.Stop();
                IncaMeasureStatusText = "INCA 量測狀態：■ 輪詢異常已暫停";
                StatusMessage = $"INCA 量測輪詢已自動停止：{ex.Message}";
            }
        }
        finally
        {
            if (shouldMonitor && totalSw != null)
            {
                uiSw?.Stop();
                totalSw.Stop();
                IncaPerfTraceLogger.Enqueue(pollSignalCount, comReadMs, uiSw?.ElapsedMilliseconds ?? 0, totalSw.ElapsedMilliseconds);
            }
            System.Threading.Interlocked.Exchange(ref _isPollingInca, 0);
        }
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
            TpsTol = AutoFuelTpsTol,
            PosDeadband = AutoFuelPosDeadbandPct,
            NegDeadband = AutoFuelNegDeadbandPct,
            HoldSec = AutoFuelHoldSec,
            MaxErrPct = AutoFuelMaxErrPct,
            Gain = AutoFuelGain,
            MaxStepPct = AutoFuelMaxStepPct,
            O2TempParam = O2ClosedLoopTempParam,
            O2ForceTempC = O2ForceOpenLoopTempC,
            EnableAutoLogSave = AutoFuelEnableLogSave,
            LogDurationSec = AutoFuelLogDurationSec,
            LogFormatIndex = AutoFuelLogFormatIndex,
            LogFileNamePattern = AutoFuelLogPattern,
            LogOutputDirectory = AutoFuelLogFolder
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
                LowAlarmColorTag = slot.LowAlarmColorTag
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

        try
        {
            var profile = JsonSerializer.Deserialize<WorkspaceLayoutProfile>(File.ReadAllText(dlg.FileName));
            if (profile == null) return;

            // 1. 完整還原右側監控變數清單 (含 Y 軸群組與 Min/Max 上下限)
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

            // 2. 一次性建立乾淨共享選項集合，不逐筆觸發 24 個 ComboBox UI 通知（消除 14 秒卡頓）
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

            // 3. 直接還原 8x3 卡片選擇與警示上下限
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
                KpiSlots[i].Refresh();
            }

            AutoFuelTargetMapName = profile.TargetFuelMap;
            AutoFuelLambdaMapName = profile.TargetLambdaMap;
            AutoFuelAfrChannelName = profile.AfrChannel;
            AutoFuelStoichAfr = profile.StoichAfr;
            AutoFuelRpmTol = profile.RpmTol;
            AutoFuelTpsTol = profile.TpsTol;
            AutoFuelPosDeadbandPct = profile.PosDeadband;
            AutoFuelNegDeadbandPct = profile.NegDeadband;
            AutoFuelHoldSec = profile.HoldSec;
            AutoFuelMaxErrPct = profile.MaxErrPct;
            AutoFuelGain = profile.Gain;
            AutoFuelMaxStepPct = profile.MaxStepPct;
            O2ClosedLoopTempParam = profile.O2TempParam;
            O2ForceOpenLoopTempC = profile.O2ForceTempC;
            AutoFuelEnableLogSave = profile.EnableAutoLogSave;
            AutoFuelLogDurationSec = profile.LogDurationSec > 0 ? profile.LogDurationSec : 3.0;
            AutoFuelLogFormatIndex = profile.LogFormatIndex;
            if (!string.IsNullOrWhiteSpace(profile.LogFileNamePattern))
                AutoFuelLogPattern = profile.LogFileNamePattern;
            if (!string.IsNullOrWhiteSpace(profile.LogOutputDirectory))
                AutoFuelLogFolder = profile.LogOutputDirectory;

            AppWindowTitle = $"{_baseAppTitle} - [{profile.ProfileName}]";
            RebuildAutoFuelMapView();
            StatusMessage = $"已載入工作站畫面配置：{Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"讀取畫面配置檔失敗：{ex.Message}", "讀取配置失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public CalibrationParameter? CalibrationMetaLookup(string name) => _target.GetParameterMetadata(name);
    public double[] ReadCurve1DForPreview(string name) => _target.ReadCurve1D(name);
    public double[,] ReadMap2DForPreview(string name) => _target.ReadMap2D(name);

    private void RefreshCurrentKrkteReadout()
    {
        try
        {
            CurrentKrkteValue = _target.ReadScalar("KRKTE");
        }
        catch
        {
            CurrentKrkteValue = 0;
        }
    }

    [RelayCommand]
    private void ToggleKrkteSampling()
    {
        RefreshCurrentKrkteReadout();
        KrkteAdvisor.Mode = KrkteModeIndex == 0 ? KrkteRefMode.ExternalAfr : KrkteRefMode.ClosedLoopO2;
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
    private void ToggleAutoFuelCalibration()
    {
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
    private void ToggleEcuO2ClosedLoop()
    {
        string paramName = O2ClosedLoopTempParam.Trim();
        if (string.IsNullOrWhiteSpace(paramName)) return;

        try
        {
            if (!IsEcuO2ClosedLoopEnabled)
            {
                // 關閉閉迴路：先備份原本溫度門檻 (若尚未備份)，再寫入 140°C 強制開迴路
                if (_savedOriginalO2TempThreshold == null)
                {
                    double orig = _target.ReadScalar(paramName);
                    // 若讀到本身已是 130°C 以上，預設還原基準為 40°C
                    _savedOriginalO2TempThreshold = orig < 130.0 ? orig : 40.0;
                }

                _target.WriteScalar(paramName, O2ForceOpenLoopTempC);
                StatusMessage = $"已將 {paramName} 設為 {O2ForceOpenLoopTempC:F1} °C（強制開迴路 Open-Loop，已備份原值 {_savedOriginalO2TempThreshold:F1} °C）";
            }
            else
            {
                // 恢復閉迴路：寫回備份的原始溫度門檻
                double restoreVal = _savedOriginalO2TempThreshold ?? 40.0;
                _target.WriteScalar(paramName, restoreVal);
                StatusMessage = $"已將 {paramName} 還原為 {restoreVal:F1} °C（恢復 ECU 含氧閉迴路）";
            }

            RefreshDiffList();
            DirtyVersion++;
        }
        catch (Exception ex)
        {
            // 若寫入失敗，將勾選框復原為先前狀態
            IsEcuO2ClosedLoopEnabled = !IsEcuO2ClosedLoopEnabled;
            MessageBox.Show($"切換閉迴路溫度門檻失敗（請確認參數 {paramName} 是否已載入）：\n{ex.Message}",
                "閉迴路溫度門檻控制", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void SmoothAutoFuelMap()
    {
        RunSmoothModeA(0, 0, 0, 0, hasSelection: false);
    }

    /// <summary>方式 A：自選範圍 (若未選取則全表) 鎖定綠格錨點平滑。</summary>
    public void RunSmoothModeA(int minR, int maxR, int minC, int maxC, bool hasSelection)
    {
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

    /// <summary>方式 B：圈選範圍自由局部平滑 (不鎖定綠格，適合手動修改後平滑)。</summary>
    public void RunSmoothModeB(int minR, int maxR, int minC, int maxC, bool hasSelection)
    {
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

    /// <summary>將 AutoFuelMapView 表格中手動輸入或 Ctrl+V 貼上的數值寫回 INCA / Simulator。</summary>
    [RelayCommand]
    public void ApplyAutoFuelMapEdits()
    {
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

        UndoRedo.Record2DChange(meta.Name, meta.Kind, beforeMap, newMap, "自動標定表手動編輯/貼上");
        _target.WriteMap2D(meta.Name, newMap);
        SyncAfterAutoFuelMapChange();
        StatusMessage = $"已將 {meta.Name} 的手動編輯 / 貼上數值寫入目標";
    }

    [RelayCommand]
    private void UndoCalibration()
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
            if (param != null) MapDataUpdated?.Invoke(param);
        }
        StatusMessage = msg;
    }

    [RelayCommand]
    private void RedoCalibration()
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
            if (param != null) MapDataUpdated?.Invoke(param);
        }
        StatusMessage = msg;
    }

    private void SyncAfterAutoFuelMapChange()
    {
        RebuildAutoFuelMapView();
        if (string.Equals(SelectedParameterName, AutoFuelTargetMapName, StringComparison.OrdinalIgnoreCase))
            LoadSelectedParameterToEditor(AutoFuelTargetMapName);
        RefreshDiffList();
        DirtyVersion++;
        AutoFuelVisualVersion++;
        MapDataUpdated?.Invoke(AutoFuelTargetMapName.Trim());
    }

    private void SyncAutoFuelConfigFromUi()
    {
        var cfg = AutoCalibrator.Config;
        cfg.SourceMode = (FuelCalSourceMode)AutoFuelSourceModeIndex;
        cfg.TargetFuelMapName = AutoFuelTargetMapName.Trim();
        cfg.TargetLambdaMapName = AutoFuelLambdaMapName.Trim();
        cfg.MeasuredAfrChannel = AutoFuelAfrChannelName.Trim();
        cfg.StoichAfr = AutoFuelStoichAfr;
        cfg.RpmTolerance = AutoFuelRpmTol;
        cfg.TpsTolerancePct = AutoFuelTpsTol;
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

    private int _autoTuneUiCounter;

    private void ApplyWatchFilter()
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

    private void RefreshKpiSlots()
    {
        foreach (var slot in KpiSlots)
            slot.Refresh();
    }

    private static readonly string CustomChannelsFilePath =
        Path.Combine(AppContext.BaseDirectory, "inca_watch_channels.json");

    [ObservableProperty] private string _newIncaChannelName = string.Empty;

    private sealed record SavedCustomChannel(string Name, string DeviceName, string Unit, string? Description = null);

    private void LoadSavedCustomChannels()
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

    private void SaveCustomChannels()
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

            // 若尚未載入 .DCM，直接以 .A2L 內的 CHARACTERISTIC 填充真實標定參數清單
            if (LoadedFileName == "內建預設參數")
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

            SyncAutoFuelMapsFromInca();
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

        foreach (var ch in DaqChannels)
        {
            bool isExternalHw = ch.DeviceName.Contains("ES", StringComparison.OrdinalIgnoreCase) ||
                                ch.Name.Contains("AFR", StringComparison.OrdinalIgnoreCase);

            bool exists = isExternalHw || validNames.Contains(ch.Name);
            ch.IsAvailableInA2l = exists;

            if (!exists)
            {
                ch.IsSelected = false;
                ch.LinkStatus = "不在目前 A2L";
                _incaTarget.MarkChannelAsMissing(ch.Name);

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

        string devName = "INCA";
        string unit = "-";

        string resolvedName = name;
        if (IsIncaOnlineMode && _incaTarget.IsConnected)
        {
            if (!_incaTarget.TryValidateMeasureChannel(name, out resolvedName, out devName, out unit))
            {
                var ans = MessageBox.Show(
                    $"在 INCA 目前量測清單中未直接驗證到「{name}」（若為 CalcDev 計算變數或子群組變數，可能需要啟動量測後才會啟用）。\n\n是否仍要強制加入監控清單？",
                    "新增 INCA 變數",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (ans != MessageBoxResult.Yes) return;
                devName = "INCA (待驗證)";
            }
        }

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
        StatusMessage = $"已新增 INCA 量測變數：{resolvedName} [{devName}] ({unit})，現在可於 8×3 卡片選單選用";
    }

    private void OnStateSampled(EcuState state)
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
            if (!IsIncaOnlineMode)
            {
                foreach (var ch in DaqChannels)
                    ch.CurrentValue = ch.Getter(state);
                RefreshKpiSlots();
            }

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
        ChartCleared?.Invoke();
    }

    [RelayCommand]
    private void RefreshDiffList()
    {
        DiffEntries.Clear();
        foreach (var entry in DiffService.ComputeAllDiffs(_calibration))
            DiffEntries.Add(entry);
        ModifiedCellCount = DiffEntries.Count;
    }

    [RelayCommand]
    private void RevertSelectedParameter()
    {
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
        // 找出所有有差異的參數名稱，逐一還原並寫回目標 (INCA / Simulator)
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
    private void ColdStart20C()
    {
        bool wasRunning = IsRunning;
        if (wasRunning) Stop();

        ThrottlePct = 0.0;
        ExternalLoadPct = 0.0;
        EngineTempC = 20.0;

        _engine.TriggerColdStart(20.0);
        DaqRecorder.Clear();
        AutoTune.Reset();
        ChartCleared?.Invoke();
        StatusMessage = "已啟動 20°C 冷車發動（觀察啟動馬達著車、fstns/fwl 加濃、與水溫達 50°C 後開啟 b_lr 閉環）";
        Start();
    }

    [RelayCommand]
    private void SetThrottlePreset(string pctStr)
    {
        if (double.TryParse(pctStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
        {
            ThrottlePct = pct;
            StatusMessage = pct switch
            {
                <= 0.1 => "油門已全收 (0%) — 若高轉速將觸發 DFCO 減速斷油 (B_sa)",
                >= 99.0 => "油門已踩到底 (100% WOT) — 觸發全油門加濃 (B_vl / KFLBTS)",
                _ => $"油門已設定為 {pct:F0}% (部分負載)"
            };
        }
    }

    [RelayCommand]
    private void TriggerKnockTest()
    {
        _engine.InjectKnockBurst(0.5);
        StatusMessage = "已注入 0.5s 爆震脈衝 — 觀察 dzw_kr 快速退角、指示扭力 miist_w 下降與緩慢恢復";
    }

    [RelayCommand]
    private void SetHighIatTest()
    {
        IntakeAirTempC = 65.0;
        StatusMessage = "已將進氣溫度 (tans) 設為 65°C — 觸發高進氣溫熱保護退角 (dzw_iat = 6.25°)";
    }

    [RelayCommand]
    private void SnapThrottleTipIn()
    {
        ThrottlePct = 65.0;
        StatusMessage = "已執行大腳踩油門 Tip-In (0% → 65%) — 可切換「Bypass 過渡油膜補償」對比 Lean Spike 頓挫差異";
    }

    // =========================================================================
    // 命令 (DCM 檔案 / 模擬排程 / 負載擾動 / 參數寫入)
    // =========================================================================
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
            bool wasRunning = _engine.IsRunning;
            if (wasRunning) Stop();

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
            Reset();
            DiffService.CaptureBaseline(_calibration);
            RefreshDiffList();
            RebuildAutoFuelMapView();
            DirtyVersion++;

            StatusMessage = $"已載入 {LoadedFileName}（共 {doc.Parameters.Count} 個參數 | " +
                            $"KFMDS={_calibration.KFMDS.SizeX}x{_calibration.KFMDS.SizeY}, " +
                            $"KFMRES={_calibration.KFMRES.SizeX}x{_calibration.KFMRES.SizeY}）";

            if (wasRunning) Start();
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
    private void Start()
    {
        _engine.Start();
        IsRunning = true;
        StatusMessage = "模擬運行中 (1ms Plant / 10ms ECU)...";
    }

    [RelayCommand]
    private void Stop()
    {
        _engine.Stop();
        IsRunning = false;
        StatusMessage = "模擬已暫停";
    }

    [RelayCommand]
    private void StepOnce()
    {
        if (IsRunning) Stop();
        _engine.StepOnce10Ms();
        StatusMessage = $"單步前進 +10ms (t = {_engine.State.SimTimeSeconds:F3} s)";
    }

    [RelayCommand]
    private void Reset()
    {
        bool wasRunning = IsRunning;
        if (wasRunning) Stop();

        ThrottlePct = 0.0;
        ExternalLoadPct = 0.0;
        EngineTempC = 90.0;

        _engine.Reset();
        DaqRecorder.Clear();
        AutoTune.Reset();
        ChartCleared?.Invoke();
        StatusMessage = "模擬狀態已重置（熱車 90°C 怠速）";

        if (wasRunning) Start();
    }

    [RelayCommand]
    private void ApplyLoadPulse()
    {
        ExternalLoadPct = 3.0;
        StatusMessage = "已注入 +3.0% 外部負載擾動（觀察 IGA 快速提角與 ISC 補氣接手）";
    }

    [RelayCommand]
    private void ClearLoadPulse()
    {
        ExternalLoadPct = 0.0;
        StatusMessage = "外部負載擾動已歸零";
    }

    [RelayCommand]
    private void ApplySelectedParameter()
    {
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
                {
                    newVals[i] = ParseCell(table.Rows[i][1], meta.Values1D[i]);
                }
                UndoRedo.Record1DChange(meta.Name, meta.Kind, before1D, newVals, "修改 1D 曲線");
                _target.WriteCurve1D(meta.Name, newVals);
                MapDataUpdated?.Invoke(meta.Name);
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
                    {
                        newMap[r, c] = ParseCell(table.Rows[r][c + 1], before2D[r, c]);
                    }
                }
                UndoRedo.Record2DChange(meta.Name, meta.Kind, before2D, newMap, "修改 2D MAP");
                _target.WriteMap2D(meta.Name, newMap);
                if (string.Equals(meta.Name, AutoFuelTargetMapName.Trim(), StringComparison.OrdinalIgnoreCase))
                    RebuildAutoFuelMapView();
                MapDataUpdated?.Invoke(meta.Name);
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

    // =========================================================================
    // 快照推播與參數清單輔助方法
    // =========================================================================
    private void OnSnapshotUpdated(SimulationSnapshot snap)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            ApplySnapshotToUi(snap);
            ChartPointReceived?.Invoke(snap);
        });
    }

    private void ApplySnapshotToUi(SimulationSnapshot s)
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

        if (Math.Abs(EngineTempC - s.EngineTempC) > 0.2)
        {
            _isSyncingTempFromEngine = true;
            EngineTempC = s.EngineTempC;
            _isSyncingTempFromEngine = false;
        }
    }

    private void RefreshParameterIndex()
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

    private void ApplyParameterFilter()
    {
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
    }

    private void LoadSelectedParameterToEditor(string? name)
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
        if (IsIncaOnlineMode && _incaTarget.TryGetParameterLimits(p.Name, out var limits))
        {
            _currentLimits = limits;
            string stepInfo = limits.MinIncrement > 0 ? $" | 最小步進：{limits.MinIncrement:G6}" : "";
            SelectedParameterRangeText =
                $"INCA 可輸入範圍：[{limits.HardMin:G6} ~ {limits.HardMax:G6}] {p.UnitW}{stepInfo}";
        }
        else
        {
            SelectedParameterRangeText = IsIncaOnlineMode
                ? "INCA 可輸入範圍：（此參數無範圍限制資訊）"
                : "（連線 INCA Online 後可自動顯示 A2L 硬體上下限）";
        }

        if (IsIncaOnlineMode && _incaTarget.IsConnected)
        {
            try
            {
                if (_incaTarget.TrySyncParameterFromInca(p, out string syncNote))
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
            double scalarVal = IsIncaOnlineMode ? p.ScalarValue : _target.ReadScalar(p.Name);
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

            double[] vals = IsIncaOnlineMode ? p.Values1D : _target.ReadCurve1D(p.Name);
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

            double[,] map = IsIncaOnlineMode ? p.Values2D : _target.ReadMap2D(p.Name);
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

    public async Task RunAutoDiagnosticAsync(int durationSeconds)
    {
        IncaPerfTraceLogger.ResetForDiagnosticRun();
        try
        {
            await ConnectIncaExperimentInternalAsync(forceRefresh: false);
            if (!IsIncaConnected || !_incaTarget.IsConnected)
                return;

            var validSet = new HashSet<string>(_allA2lMeasurements.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);

            // 1. 先清空所有訂閱，改由官方 GetAllActiveMeasureLabels() 立即挑出 15 個真實活耀訊號（冷啟動直接實測首輪耗時）
            foreach (var ch in DaqChannels)
                ch.IsSelected = false;
            foreach (var slot in KpiSlots)
                slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;

            int activeLabelCount = await _incaTarget.RunOnStaAsync(() => _incaTarget.RefreshActiveMeasureLabels());

            string[] preferredOrder =
            {
                "nmot_w", "wdkba_w", "tmot", "tans", "fho_w", "fr_w", "psrgwind_w", "zwout",
                "lamsol", "rl", "rlfgdss_w", "rldkfil_w", "B_ll", "B_lr", "B_sa", "B_syn"
            };

            var activePicked = preferredOrder
                .Where(n => validSet.Contains(n) && _incaTarget.IsLabelActiveInInca(n))
                .Concat(DaqChannels.Select(c => c.Name).Where(n => validSet.Contains(n) && _incaTarget.IsLabelActiveInInca(n)))
                .Concat(_allA2lMeasurements.Select(m => m.Name).Where(n => _incaTarget.IsLabelActiveInInca(n)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(15)
                .ToList();

            foreach (var name in activePicked)
            {
                var existing = DaqChannels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.IsAvailableInA2l = true;
                    existing.IsSelected = true;
                }
                else
                {
                    string zh = EcuVariableChineseDictionary.ResolveChineseDescription(name, "");
                    DaqChannels.Add(new DaqChannelItem(name, zh, "", "#2563EB", _ => 0, true)
                    {
                        IsAvailableInA2l = true,
                        LinkStatus = "待命"
                    });
                }
            }

            IsScopeChartEnabled = true;
            StartMonitorOnly();
            Console.WriteLine($"[AutoDiag] ActiveLabels={activeLabelCount}, Cold-start monitoring {activePicked.Count} signals (incl. B_sa/B_syn if active) for {durationSeconds}s.");

            await Task.Delay(TimeSpan.FromSeconds(durationSeconds));
            Console.WriteLine($"[AutoDiag] Finished {durationSeconds}s wait. Status='{StatusMessage}'");
        }
        finally
        {
            StopMonitorSafely();
            _incaPollTimer.Stop();
            try
            {
                await _incaTarget.RunOnStaAsync(() =>
                {
                    _incaTarget.Disconnect();
                    return true;
                });
            }
            catch { }
            await IncaPerfTraceLogger.FlushAndStopAsync();
        }
    }

    public void Dispose()
    {
        _incaPollTimer.Stop();
        _incaTarget.Dispose();
        _engine.SnapshotUpdated -= OnSnapshotUpdated;
        _engine.StateSampled -= OnStateSampled;
        _engine.Dispose();
    }
}

public sealed record ParameterListItem(string Name, string ChineseName, string DisplayText);
