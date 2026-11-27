using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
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
    private bool _isPollingInca;

    [ObservableProperty] private bool _isIncaOnlineMode;
    [ObservableProperty] private bool _isIncaConnected;
    [ObservableProperty] private string _activeModeBadge = "Virtual Simulator";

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

    public ObservableCollection<DaqChannelItem> DaqChannels { get; } = new();
    public ObservableCollection<CalibrationDiffEntry> DiffEntries { get; } = new();

    [ObservableProperty] private bool _isDaqRecording = true;
    [ObservableProperty] private string _daqStatusText = "已錄製 0 筆樣本";
    [ObservableProperty] private int _modifiedCellCount;
    [ObservableProperty] private int _dirtyVersion;
    [ObservableProperty] private DataView? _autoTuneTableView;
    [ObservableProperty] private string _autoTuneSummaryText = "穩態樣本數：0（需熱車 >= 65°C 且 O2 閉環穩定運行）";

    public MainViewModel()
    {
        _calibration = new CalibrationData();
        _simTarget = new SimulatorTarget(_calibration);
        _incaTarget = new IncaComTarget(_calibration);
        _target = _simTarget;
        _engine = new SimulationEngine(_calibration);
        _engine.SnapshotUpdated += OnSnapshotUpdated;

        _incaPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _incaPollTimer.Tick += OnIncaPollTick;

        foreach (var ch in DaqRecorder.Channels)
            DaqChannels.Add(ch);

        DiffService.CaptureBaseline(_calibration);
        _engine.StateSampled += OnStateSampled;
        AutoTuneTableView = AutoTune.BuildSuggestionTable().DefaultView;

        RefreshParameterIndex();
        ApplySnapshotToUi(_engine.GetSnapshot());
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

    [RelayCommand]
    private void SwitchToIncaOnlineMode()
    {
        if (LoadedFileName == "內建預設參數")
        {
            var res = MessageBox.Show(
                "目前尚未載入實車 .dcm 標定檔（使用內建預設參數）。\n建議先載入對應的 .dcm 以確保參數維度與實車一致，是否仍要繼續連線？",
                "尚未載入 DCM", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
        }

        // 先暫停虛擬物理模擬器，避免與實車量測數據互相覆蓋
        if (IsRunning) Stop();

        try
        {
            if (!_incaTarget.IsConnected)
            {
                string connMsg = _incaTarget.Connect();
                IsIncaConnected = true;
                StatusMessage = connMsg;
            }

            _target = _incaTarget;
            IsIncaOnlineMode = true;
            ActiveModeBadge = $"INCA Online ({_incaTarget.ExperimentName})";

            // 啟動 10Hz STA 輪詢，將實車數據送入既有 KPI、示波器、DAQ 與 Auto-Tune
            _incaStopwatch.Restart();
            ChartCleared?.Invoke();
            DaqRecorder.Clear();
            AutoTune.Reset();
            _incaPollTimer.Start();

            // 重新從實車/離線 INCA 讀取目前選取的標定參數值
            if (!string.IsNullOrEmpty(SelectedParameterName))
            {
                try
                {
                    LoadSelectedParameterToEditor(SelectedParameterName);
                }
                catch (Exception paramEx)
                {
                    StatusMessage = $"INCA 已連線，但讀取 {SelectedParameterName} 失敗：{paramEx.Message}";
                    MessageBox.Show(paramEx.Message, "INCA 參數讀取診斷");
                }
            }
        }
        catch (Exception ex)
        {
            IsIncaConnected = false;
            SwitchToSimulatorMode();
            MessageBox.Show($"INCA 連線失敗：\n{ex.Message}", "INCA COM-API", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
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
    private int _incaPollFailCount;

    [RelayCommand]
    private void StartIncaMeasurement()
    {
        if (!IsIncaOnlineMode || !_incaTarget.IsConnected)
        {
            MessageBox.Show("請先點擊右上角「🔌 INCA Online」連線。", "INCA 量測", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            _incaPollFailCount = 0;
            _incaTarget.StartMeasurement();
            IncaMeasureStatusText = "INCA 量測狀態：● 運行中 (Measurement Running)";
            StatusMessage = "已啟動 INCA 實車量測，即時數據同步中";
        }
        catch (Exception ex)
        {
            IncaMeasureStatusText = "INCA 量測狀態：■ 啟動失敗 (無硬體連線)";
            MessageBox.Show(ex.Message, "無法啟動 INCA 量測", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void StopIncaMeasurement()
    {
        if (!_incaTarget.IsConnected) return;
        _incaTarget.StopMeasurement();
        IncaMeasureStatusText = "INCA 量測狀態：■ 已停止 (Measurement Stopped)";
        StatusMessage = "已停止 INCA 量測";
    }

    [RelayCommand]
    private void ResetWatchMinMax()
    {
        foreach (var ch in DaqChannels)
            ch.ResetMinMax();
        StatusMessage = "已重置所有監控變數的 Min / Max 紀錄";
    }

    private void OnIncaPollTick(object? sender, EventArgs e)
    {
        if (_isPollingInca || !IsIncaOnlineMode || !_incaTarget.IsConnected) return;

        _isPollingInca = true;
        try
        {
            if (!_incaTarget.IsMeasurementRunning())
            {
                if (IncaMeasureStatusText.Contains("運行中"))
                    IncaMeasureStatusText = "INCA 量測狀態：■ 已停止 (Measurement Stopped)";
                return;
            }

            _incaTarget.PollLiveAndWatch(_incaLiveState, DaqChannels, _incaStopwatch.Elapsed.TotalSeconds);
            _incaPollFailCount = 0;

            var snap = SimulationSnapshot.FromState(_incaLiveState);
            ApplySnapshotToUi(snap);
            ChartPointReceived?.Invoke(snap);
            OnStateSampled(_incaLiveState.Clone());
        }
        catch (Exception ex)
        {
            if (++_incaPollFailCount >= 3)
            {
                _incaPollTimer.Stop();
                IncaMeasureStatusText = "INCA 量測狀態：■ 輪詢異常已暫停";
                StatusMessage = $"INCA 量測輪詢已自動停止：{ex.Message}";
            }
        }
        finally
        {
            _isPollingInca = false;
        }
    }

    public CalibrationParameter? CalibrationMetaLookup(string name) => _target.GetParameterMetadata(name);

    private int _autoTuneUiCounter;

    private void OnStateSampled(EcuState state)
    {
        DaqRecorder.RecordSample(state);
        AutoTune.RecordSample(state);

        if (++_autoTuneUiCounter % 10 != 0) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            foreach (var ch in DaqChannels)
                ch.CurrentValue = ch.Getter(state);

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

                _target.WriteScalar(meta.Name, val);
                double actualVal = _target.ReadScalar(meta.Name);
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
                double[] newVals = new double[meta.Values1D.Length];
                for (int i = 0; i < newVals.Length && i < table.Rows.Count; i++)
                {
                    newVals[i] = ParseCell(table.Rows[i][1], meta.Values1D[i]);
                }
                _target.WriteCurve1D(meta.Name, newVals);
                StatusMessage = $"已更新 1D 曲線 {meta.Name}（{newVals.Length} 點）";
            }
            else if (meta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
            {
                if (SelectedTableView == null) return;
                var table = SelectedTableView.Table!;
                int rows = meta.Values2D.GetLength(0);
                int cols = meta.Values2D.GetLength(1);
                double[,] newMap = new double[rows, cols];

                for (int r = 0; r < rows && r < table.Rows.Count; r++)
                {
                    for (int c = 0; c < cols && (c + 1) < table.Columns.Count; c++)
                    {
                        newMap[r, c] = ParseCell(table.Rows[r][c + 1], meta.Values2D[r, c]);
                    }
                }
                _target.WriteMap2D(meta.Name, newMap);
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
                _allParameters.Add(new ParameterListItem(name, longName, name));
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
                item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.ChineseName.Contains(q, StringComparison.OrdinalIgnoreCase))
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
            SelectedParameterChineseName = string.IsNullOrEmpty(p.LongName) ? "（未收錄中文說明）" : p.LongName;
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

        if (p.Kind == DcmBlockKind.Festwert && !p.IsTextValue)
        {
            IsSelectedScalar = true;
            double scalarVal = _target.ReadScalar(p.Name);
            SelectedScalarText = scalarVal.ToString("G9", CultureInfo.InvariantCulture);
            SelectedTableView = null;
            return;
        }

        IsSelectedScalar = false;

        if (p.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
        {
            var dt = new DataTable();
            dt.Columns.Add($"X ({p.UnitX})", typeof(string));
            dt.Columns.Add($"W ({p.UnitW})", typeof(double));
            dt.Columns[0].ReadOnly = true;

            double[] vals = _target.ReadCurve1D(p.Name);
            for (int i = 0; i < vals.Length; i++)
            {
                string xLabel = i < p.AxisX.Length ? p.AxisX[i].ToString("G6", CultureInfo.InvariantCulture) : i.ToString();
                dt.Rows.Add(xLabel, Math.Round(vals[i], 6));
            }
            SelectedTableView = dt.DefaultView;
        }
        else if (p.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
        {
            var dt = new DataTable();
            dt.Columns.Add($"Y\\X ({p.UnitY}\\{p.UnitX})", typeof(string));
            dt.Columns[0].ReadOnly = true;

            double[,] map = _target.ReadMap2D(p.Name);
            int rows = map.GetLength(0);
            int cols = map.GetLength(1);

            for (int c = 0; c < cols; c++)
            {
                string xHeader = c < p.AxisX.Length ? p.AxisX[c].ToString("G5", CultureInfo.InvariantCulture) : $"X{c}";
                // 避免 DataTable 欄名重複
                if (dt.Columns.Contains(xHeader)) xHeader = $"{xHeader}_{c}";
                dt.Columns.Add(xHeader, typeof(double));
            }

            for (int r = 0; r < rows; r++)
            {
                var row = dt.NewRow();
                row[0] = r < p.AxisY.Length ? p.AxisY[r].ToString("G5", CultureInfo.InvariantCulture) : $"Y{r}";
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
