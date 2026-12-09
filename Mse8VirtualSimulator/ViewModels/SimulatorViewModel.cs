using System;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Simulation;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.ViewModels;

/// <summary>
/// 純淨 MSE8.0 虛擬物理模擬器 ViewModel：
/// 專注於離線物理引擎、冷熱車、CVT/ATV/UV 檔位負載、Bypass 開關與離線 DCM 編輯，完全不含 INCA COM 相依。
/// </summary>
public sealed partial class SimulatorViewModel : CalibrationEditorViewModelBase
{
    private readonly SimulatorTarget _simTarget;
    private readonly SimulationEngine _engine;
    private bool _isSyncingTempFromEngine;

    public bool IsSimulatorMode => true;

    // =========================================================================
    // 模擬器排程與工況控制
    // =========================================================================
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private double _timeScale = 1.0;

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

    public SimulatorViewModel()
        : this(new CalibrationData())
    {
    }

    private SimulatorViewModel(CalibrationData calibration)
        : base(calibration, new SimulatorTarget(calibration))
    {
        _simTarget = (SimulatorTarget)_target;
        _engine = new SimulationEngine(_calibration);
        _engine.SnapshotUpdated += OnSnapshotUpdated;
        _engine.StateSampled += OnStateSampled;

        foreach (var ch in DaqRecorder.Channels)
            DaqChannels.Add(ch);

        LoadSavedCustomChannels();
        RebuildKpiChannelOptions();

        InitBaseAppTitle("MSE8.0 Virtual Physical Simulator");
        ActiveModeBadge = "Virtual Simulator";
        StatusMessage = "就緒（目前使用 MSE8.0 預設參數，可載入實車 .dcm）";

        InitKpiSlots();
        ApplyWatchFilter();
        RefreshKpiSlots();

        DiffService.CaptureBaseline(_calibration);
        AutoTuneTableView = AutoTune.BuildSuggestionTable().DefaultView;

        RefreshParameterIndex();
        ApplySnapshotToUi(_engine.GetSnapshot());
    }

    // =========================================================================
    // 屬性變更同步至物理模擬引擎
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
        => _engine.SetAtvGearRange((AtvGearRange)Math.Clamp(value, 0, 3));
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

    // =========================================================================
    // 覆寫基底掛鉤
    // =========================================================================
    protected override bool OnBeforeDcmLoad()
    {
        bool wasRunning = _engine.IsRunning;
        if (wasRunning) Stop();
        return wasRunning;
    }

    protected override void OnAfterDcmLoad(bool wasRunning)
    {
        Reset();
        if (wasRunning) Start();
    }

    protected override void OnSnapshotEngineTempUpdated(double engineTempC)
    {
        if (Math.Abs(EngineTempC - engineTempC) > 0.2)
        {
            _isSyncingTempFromEngine = true;
            EngineTempC = engineTempC;
            _isSyncingTempFromEngine = false;
        }
    }

    protected override void OnStateSampledTargetUiUpdate(EcuState state)
    {
        foreach (var ch in DaqChannels)
            ch.CurrentValue = ch.Getter(state);
        RefreshKpiSlots();
    }

    // =========================================================================
    // 模擬器操作指令
    // =========================================================================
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
        RaiseChartCleared();
        StatusMessage = "模擬狀態已重置（熱車 90°C 怠速）";

        if (wasRunning) Start();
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
        RaiseChartCleared();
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

    private void OnSnapshotUpdated(SimulationSnapshot snap)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            ApplySnapshotToUi(snap);
            RaiseChartPointReceived(snap);
        });
    }

    public override void Dispose()
    {
        _engine.SnapshotUpdated -= OnSnapshotUpdated;
        _engine.StateSampled -= OnStateSampled;
        _engine.Dispose();
    }
}
