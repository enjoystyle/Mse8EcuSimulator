using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Parsers;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.ViewModels;

/// <summary>
/// 純淨 ETAS INCA 實車標定工作站 ViewModel：
/// 啟動即直接進入 INCA 實車標定工作站，完全不含任何虛擬模擬引擎或 SimulatorTarget。
/// </summary>
public sealed partial class WorkstationViewModel : CalibrationEditorViewModelBase
{
    private readonly IncaComTarget _incaTarget;
    private readonly DispatcherTimer _incaPollTimer;
    private readonly DispatcherTimer _incaHeartbeatTimer;
    private readonly Stopwatch _incaStopwatch = new();
    private readonly EcuState _incaLiveState = new();
    private int _isPollingInca;
    private int _isCheckingHeartbeat;
    private bool _isEnumeratingInca;
    private int _incaPollFailCount;
    private bool _autoPauseOnIncaStop;
    private DateTime _lastIncaStatusCheckUtc = DateTime.MinValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteDatasetOp))]
    private bool _isIncaConnected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteDatasetOp))]
    private bool _isDatasetOpInProgress;
    public bool CanExecuteDatasetOp => IsIncaConnected && !IsDatasetOpInProgress;
    [ObservableProperty] private bool _isConnectingInca;
    [ObservableProperty] private int _connectProgressValue;
    [ObservableProperty] private string _connectProgressText = string.Empty;

    [ObservableProperty] private string _incaMeasureStatusText = "INCA 量測狀態：未啟動";
    [ObservableProperty] private bool _isIncaRecordingActive;
    [ObservableProperty] private string _incaRunStateBadge = "INCA: 未連線";
    [ObservableProperty] private string _incaRunStateBg = "#FEE2E2";
    [ObservableProperty] private string _incaRunStateFg = "#991B1B";

    [ObservableProperty] private bool _isIncaWorkingPage = true;
    [ObservableProperty] private string _incaDatasetName = "--";
    [ObservableProperty] private string _incaWpName = string.Empty;
    [ObservableProperty] private string _incaRpName = string.Empty;
    [ObservableProperty] private string _incaPageBadge = "Page: --";
    [ObservableProperty] private string _incaPageBg = "#E2E8F0";
    [ObservableProperty] private string _incaPageFg = "#64748B";

    [ObservableProperty] private string _lampF3Text = "F3 ECU連線";
    [ObservableProperty] private string _lampF3Bg = "#E2E8F0";
    [ObservableProperty] private string _lampF3Fg = "#64748B";

    [ObservableProperty] private string _lampF9Text = "F9 停止量測";
    [ObservableProperty] private string _lampF9Bg = "#E2E8F0";
    [ObservableProperty] private string _lampF9Fg = "#64748B";

    [ObservableProperty] private string _lampF11Text = "F11 量測中";
    [ObservableProperty] private string _lampF11Bg = "#E2E8F0";
    [ObservableProperty] private string _lampF11Fg = "#64748B";

    [ObservableProperty] private string _lampF12Text = "F12 錄製中";
    [ObservableProperty] private string _lampF12Bg = "#E2E8F0";
    [ObservableProperty] private string _lampF12Fg = "#64748B";

    [ObservableProperty] private string _incaRecordElapsedText = string.Empty;
    private DateTime? _incaRecordStartUtc;

    public bool IsIncaOnlineMode => true;

    private sealed record IncaMeasureCacheItem(string Name, string DeviceName, string FullIncaName, string Description, string OriginalDescription = "", string Unit = "");
    private sealed record IncaCalCacheItem(string Name, DcmBlockKind Kind, string Description = "", string FullIncaName = "", string OriginalDescription = "");
    private readonly List<(string Kind, string Name, string DeviceName, string OriginalDescription, string TranslatedDescription)> _exportDictSnapshot = new();
    private string _exportProjectName = string.Empty;
    private sealed class IncaMetadataCacheDto
    {
        public string ProjectName { get; set; } = string.Empty;
        public string DeviceSignature { get; set; } = string.Empty;
        public string ExperimentName { get; set; } = string.Empty;
        public string DatasetInfo { get; set; } = string.Empty;
        public List<IncaMeasureCacheItem> Measures { get; set; } = new();
        public List<IncaCalCacheItem> Calibrations { get; set; } = new();
    }

    public WorkstationViewModel()
        : this(new CalibrationData())
    {
    }

    private WorkstationViewModel(CalibrationData calibration)
        : base(calibration, new IncaComTarget(calibration))
    {
        _incaTarget = (IncaComTarget)_target;
        _incaTarget.ExperimentDetached += msg =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                EcuVariableChineseDictionary.ResetProjectDynamicDescriptions();
                string status = string.IsNullOrWhiteSpace(msg)
                    ? "⚠️ 偵測到 INCA Experiment 已關閉，已自動斷線。"
                    : (msg.StartsWith("⚠️", StringComparison.Ordinal) ? msg : $"⚠️ {msg}");
                ResetUiToOfflineState(status, showClosedBadge: true);
            });
        };

        _incaPollTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _incaPollTimer.Tick += OnIncaPollTick;

        _incaHeartbeatTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _incaHeartbeatTimer.Tick += OnIncaHeartbeatTick;

        InitBaseAppTitle("INCA Tuning Assistant");
        ActiveModeBadge = "INCA 工作站 (離線編輯)";
        LoadedFileName = "離線模式 (請載入 DCM/A2L 或點擊「連線 INCA」)";

        InitKpiSlots();
        LoadSavedCustomChannels();
        RebuildKpiChannelOptions();

        // 啟動直接進入乾淨 INCA 工作站（不塞入虛擬模擬器假參數）
        _allParameters.Clear();
        FilteredParameters.Clear();
        SelectedParameterItem = null;
        SelectedParameterName = null;
        SelectedTableView = null;
        SelectedParameterChineseName = "（尚未載入 .DCM / .A2L）";
        SelectedParameterInfo = "請載入 .DCM / .A2L 或點擊「🔌 連線 INCA」";

        foreach (var slot in KpiSlots)
            slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;

        ApplyWatchFilter();
        RefreshKpiSlots();
        DiffService.CaptureBaseline(_calibration);
        AutoTuneTableView = AutoTune.BuildSuggestionTable().DefaultView;
        StatusMessage = "已啟動 INCA 實車標定工作站（可先載入 DCM/A2L 編輯配置，或按「🔌 連線 INCA」）";
    }

    // =========================================================================
    // 覆寫基底擴充掛鉤
    // =========================================================================
    protected override bool IsOnlineTargetActive => true;
    protected override bool IsOnlineTargetConnected => _incaTarget.IsConnected;

    protected override bool TryGetTargetParameterLimits(string name, out CalibrationLimitsInfo limits)
        => _incaTarget.TryGetParameterLimits(name, out limits);

    protected override bool TrySyncParameterFromTarget(CalibrationParameter param, out string syncNote)
        => _incaTarget.TrySyncParameterFromInca(param, out syncNote);

    protected override void OnAutoFuelMapsSyncRequested() => SyncAutoFuelMapsFromInca();

    protected override void OnSteadyMapsSyncRequested() => SyncSteadyMapsFromInca();

    protected override void OnChannelMarkedMissing(string channelName) => _incaTarget.MarkChannelAsMissing(channelName);

    protected override bool OnValidateNewWatchChannel(string inputName, out string resolvedName, out string devName, out string unit)
    {
        resolvedName = inputName;
        devName = "INCA";
        unit = "-";

        if (_incaTarget.IsConnected)
        {
            if (!_incaTarget.TryValidateMeasureChannel(inputName, out resolvedName, out devName, out unit))
            {
                var ans = MessageBox.Show(
                    $"在 INCA 目前量測清單中未直接驗證到「{inputName}」（若為 CalcDev 計算變數或子群組變數，可能需要啟動量測後才會啟用）。\n\n是否仍要強制加入監控清單？",
                    "新增 INCA 變數",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (ans != MessageBoxResult.Yes) return false;
                devName = "INCA (待驗證)";
            }
            _incaTarget.UnquarantineChannel(resolvedName);
        }
        return true;
    }

    public void SyncAutoFuelMapsFromInca()
    {
        if (!_incaTarget.IsConnected) return;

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

    public void SyncSteadyMapsFromInca()
    {
        if (!_incaTarget.IsConnected) return;

        try
        {
            string mapName = SteadyTargetMapName.Trim();
            if (!string.IsNullOrWhiteSpace(mapName))
            {
                var targetParam = _target.GetParameterMetadata(mapName);
                if (targetParam != null)
                {
                    if (_incaTarget.TrySyncParameterFromInca(targetParam, out string syncNote))
                    {
                        if (!DiffService.HasPopulatedBaseline(targetParam))
                            DiffService.UpdateParameterBaseline(targetParam);
                        StatusMessage = $"已從 INCA WP 同步定速目標 MAP：{targetParam.Name} {syncNote}".Trim();
                    }
                    else if (!string.IsNullOrWhiteSpace(syncNote))
                    {
                        SteadyStatusBanner = $"⚠️ 同步 MAP「{targetParam.Name}」失敗：{syncNote}";
                        StatusMessage = SteadyStatusBanner;
                    }
                }
                else
                {
                    SteadyStatusBanner = $"⚠️ 找不到目標 MAP：{mapName}";
                    StatusMessage = SteadyStatusBanner;
                }
            }

            if (SteadyTargetLambdaModeIndex == 1 && !string.IsNullOrWhiteSpace(SteadyTargetLambdaMap))
            {
                var lamParam = _target.GetParameterMetadata(SteadyTargetLambdaMap.Trim());
                if (lamParam != null && (lamParam.Values2D.Length == 0 || lamParam.AxisX.Length == 0 || lamParam.AxisY.Length == 0))
                {
                    if (_incaTarget.TrySyncParameterFromInca(lamParam, out _) && !DiffService.HasPopulatedBaseline(lamParam))
                        DiffService.UpdateParameterBaseline(lamParam);
                }
            }

            SteadyMapPreviewView = null;
            RebuildSteadyMapPreviewView();
            RefreshSteadyAxisUnitHints();
            OnPropertyChanged(nameof(SteadyMapPreviewView));
        }
        catch (Exception ex)
        {
            SteadyMapPreviewView = null;
            SteadyStatusBanner = $"⚠️ 同步定速目標 MAP 發生例外：{ex.Message}";
            StatusMessage = SteadyStatusBanner;
        }
    }

    // =========================================================================
    // INCA 連線、版本隔離字典快取與自動英翻中
    // =========================================================================
    private static string GetIncaCacheFilePath(string projectName, string deviceSignature)
    {
        static string CleanSegment(string? input)
        {
            string s = (input ?? string.Empty).Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            s = s.Replace(' ', '_').Replace('/', '_').Replace('\\', '_').Replace('|', '_').Replace(':', '_');
            return System.Text.RegularExpressions.Regex.Replace(s, "_+", "_").Trim('_');
        }

        string safeProj = CleanSegment(projectName);
        if (string.IsNullOrWhiteSpace(safeProj)) safeProj = "DefaultProject";
        string safeDevSig = CleanSegment(deviceSignature);
        string fileName = string.IsNullOrWhiteSpace(safeDevSig)
            ? $"DictCache_{safeProj}.json"
            : $"DictCache_{safeProj}_{safeDevSig}.json";
        string dir = Path.Combine(AppContext.BaseDirectory, "IncaMetadataCache");
        return Path.Combine(dir, fileName);
    }

    [RelayCommand]
    private void RecordCurrentSteadyPoint()
    {
        double? TryReadLive(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var ch = DaqChannels.FirstOrDefault(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            return ch?.CurrentValue;
        }

        var rec = BuildSteadyPointFromLive(TryReadLive, out string errMsg);
        if (rec == null)
        {
            SteadyStatusBanner = errMsg;
            return;
        }

        SteadyCalibrator.Records.Insert(0, rec);
        SelectedSteadyRecord = rec;
        SteadyStatusBanner = $"📌 已記錄定速點 [X={rec.X:G5}, Y={rec.Y:G5}] 誤差 {rec.ErrorPct:+0.00;-0.00;0.00}%（共 {SteadyCalibrator.Records.Count} 筆）";
    }

    private void ProcessSteadyCalibratorTick(Func<string?, double?> tryReadChannel)
    {
        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        double x = tryReadChannel(SteadyXChannel) ?? _incaLiveState.nmot_w;
        double y = tryReadChannel(SteadyYChannel) ?? _incaLiveState.rl_w;

        bool isHybrid = SteadyErrorSourceModeIndex == 3;
        bool? clFlag = null;
        if (isHybrid && !string.IsNullOrWhiteSpace(SteadyClosedLoopFlagChannel))
        {
            double? clv = tryReadChannel(SteadyClosedLoopFlagChannel);
            if (clv.HasValue) clFlag = clv.Value != 0.0;
        }
        bool useO2Now = SteadyErrorSourceModeIndex == 1 || (isHybrid && clFlag == true);
        string srcTag = SteadyErrorSourceModeIndex switch
        {
            1 => "O2",
            2 => "目標對齊",
            3 => useO2Now ? "O2" : "AFR",
            _ => "AFR"
        };
        SteadyActiveSourceText = isHybrid
            ? (clFlag.HasValue ? (useO2Now ? "目前使用：O2 閉迴路" : "目前使用：外部 AFR") : "⚠️ 請填寫並讀取閉迴路旗標變數")
            : string.Empty;

        double measured = SteadyErrorSourceModeIndex == 2
            ? (tryReadChannel(SteadyCurrentCalcChannel) ?? 0.0)
            : useO2Now
                ? (tryReadChannel(isHybrid ? SteadyO2Channel : SteadyErrorChannel) ?? (SteadyO2CalcModeIndex == 1 ? 0.0 : 1.0))
                : (tryReadChannel(SteadyErrorChannel) ?? (SteadyWidebandUnitIndex == 0 ? _incaLiveState.lambda_ist * SteadyStoichAfr : _incaLiveState.lambda_ist));

        double targetVal = ComputeSteadyTargetValue(x, y, meta, tryReadChannel, useO2Now);
        double errPct = ComputeSteadyErrorPct(measured, targetVal, useO2Now);
        string bandTag = BilinearLeastSquaresCalibrator.IsWithinTargetBand(errPct, SteadyTargetMinPct, SteadyTargetMaxPct) ? " [已達標]" : string.Empty;
        SteadyLiveReadout = $"[{srcTag}] X={x:F2} | Y={y:F2} | 實測={measured:F3} | 目標={targetVal:F3} | 誤差={errPct:+0.00;-0.00;0.00}%{bandTag}";

        if (EnableMapLiveTrackingBox && _incaTarget.IsConnected && _incaTarget.IsMonitoring &&
            meta != null && meta.AxisX.Length > 0 && meta.AxisY.Length > 0)
        {
            var neighbors = BilinearLeastSquaresCalibrator.ComputeBilinearNeighbors(meta.AxisX, meta.AxisY, x, y);
            if (neighbors.Count > 0)
            {
                var primary = neighbors.OrderByDescending(n => n.Weight).First();
                UpdateSteadyLiveHitCell(primary.Row, primary.Col);
            }
            else
            {
                ClearSteadyLiveHitCell();
            }
        }
        else
        {
            ClearSteadyLiveHitCell();
        }

        if (!IsAutoSteadyDetecting)
            return;

        if (isHybrid && !clFlag.HasValue)
        {
            SteadyCalibrator.ResetSteadyBuffer();
            SteadyStatusBanner = "⚠️ 混合模式需填寫並讀取「閉迴路旗標變數」，暫停採樣／積分";
            return;
        }

        double? fc = tryReadChannel(SteadyFuelCutChannel);
        if (fc.HasValue && fc.Value != 0.0)
        {
            SteadyCalibrator.ResetSteadyBuffer();
            SteadyStatusBanner = "⏸ 斷油中，暫停定速穩態偵測";
            return;
        }

        double? temp = tryReadChannel(SteadyTempChannel);
        if (temp.HasValue && temp.Value < SteadyMinTempC)
        {
            SteadyCalibrator.ResetSteadyBuffer();
            SteadyStatusBanner = $"⏸ 水溫 {temp.Value:F1}°C < {SteadyMinTempC:F0}°C，暫停定速穩態偵測";
            return;
        }

        if (!useO2Now && SteadyErrorSourceModeIndex != 2)
        {
            bool ready = SteadyWidebandUnitIndex == 0
                ? (measured >= 8.5 && measured <= 22.0)
                : (measured >= 0.4 && measured <= 2.0);
            if (!ready)
            {
                SteadyCalibrator.ResetSteadyBuffer();
                SteadyStatusBanner = SteadyWidebandUnitIndex == 0 ? "⏸ 等待外部 AFR 數值就緒..." : "⏸ 等待外部 Lambda 數值就緒...";
                return;
            }
        }
        else if (SteadyErrorSourceModeIndex == 2)
        {
            if (Math.Abs(measured) <= 1e-6 || Math.Abs(targetVal) <= 1e-6)
            {
                SteadyCalibrator.ResetSteadyBuffer();
                SteadyStatusBanner = "⏸ 等待目標基準／目前計算變數數值就緒...";
                return;
            }
        }

        if (SteadyCalibrator.TickSteadyMonitor(
            x, y, measured, targetVal, SteadyXTol, SteadyYTol, SteadyHoldSec, 0.2,
            out double avgMeasured, out double avgTargetVal, out double progSec,
            (AxisToleranceMode)SteadyXTolModeIndex, (AxisToleranceMode)SteadyYTolModeIndex,
            EnableSameConditionLimit, Math.Max(1, MaxRecordsPerCondition),
            isHybrid ? clFlag : null))
        {
            var rec = BuildSteadyPointFromLive(
                tryReadChannel,
                out string errMsg,
                overrideMeasured: avgMeasured,
                overrideTarget: SteadyErrorSourceModeIndex == 2 ? avgTargetVal : null);
            if (rec == null)
            {
                SteadyStatusBanner = errMsg;
                return;
            }

            SteadyCalibrator.Records.Insert(0, rec);
            SelectedSteadyRecord = rec;
            if (SteadyModeIndex == 1)
                ApplySingleSteadyPointToMap(rec, "單點穩態權重自動寫入");
            else
                SteadyStatusBanner = $"🟢 自動記錄定速點 [{rec.ErrorSourceDisplay}] [X={rec.X:G5}, Y={rec.Y:G5}] 誤差 {rec.ErrorPct:+0.00;-0.00;0.00}%（共 {SteadyCalibrator.Records.Count} 筆）";
        }
        else if (SteadyCalibrator.IsCurrentConditionLimitReached)
        {
            SteadyStatusBanner = $"⏸ 已達同工況上限（最多 {Math.Max(1, MaxRecordsPerCondition)} 筆），離開該 X/Y 容許範圍後才重新記錄";
        }
        else if (progSec > 0)
        {
            SteadyStatusBanner = $"🟡 定速穩態積分中 [{srcTag}] ({progSec:F1}/{SteadyHoldSec:F1}s) | X={x:G5}, Y={y:G5} | 誤差={errPct:+0.00;-0.00;0.00}%";
        }
    }

    private double ComputeSteadyTargetValue(double x, double y, CalibrationParameter? fuelMeta, Func<string?, double?> tryReadChannel, bool useO2Now)
    {
        if (useO2Now)
            return SteadyO2TargetRef;
        if (SteadyErrorSourceModeIndex == 2)
            return tryReadChannel(SteadyTargetRefChannel) ?? 0.0;

        double targetLam = 1.0;
        if (SteadyTargetLambdaModeIndex == 0)
        {
            double? liveLam = tryReadChannel(SteadyTargetLambdaSignal);
            if (liveLam.HasValue && liveLam.Value > 0.3 && liveLam.Value < 3.0)
                targetLam = liveLam.Value;
        }
        else
        {
            var lamMeta = _target.GetParameterMetadata(SteadyTargetLambdaMap.Trim());
            if (lamMeta != null)
                targetLam = lamMeta.Lookup2D(x, y);
        }
        return SteadyWidebandUnitIndex == 0 ? targetLam * SteadyStoichAfr : targetLam;
    }

    private double ComputeSteadyErrorPct(double measuredVal, double targetVal, bool useO2Now)
    {
        if (useO2Now)
        {
            return SteadyO2CalcModeIndex == 1
                ? measuredVal - targetVal
                : ((measuredVal / Math.Max(0.001, targetVal)) - 1.0) * 100.0;
        }
        if (SteadyErrorSourceModeIndex == 2)
        {
            return (Math.Abs(measuredVal) > 1e-6 && Math.Abs(targetVal) > 1e-6)
                ? ((targetVal / measuredVal) - 1.0) * 100.0
                : 0.0;
        }
        double minRef = SteadyWidebandUnitIndex == 0 ? 9.0 : 0.3;
        return ((measuredVal / Math.Max(minRef, targetVal)) - 1.0) * 100.0;
    }

    private SteadyPointRecord? BuildSteadyPointFromLive(
        Func<string?, double?> tryReadChannel,
        out string errMsg,
        double? overrideMeasured = null,
        double? overrideTarget = null)
    {
        errMsg = string.Empty;
        var meta = _target.GetParameterMetadata(SteadyTargetMapName.Trim());
        if (meta == null || meta.Kind is not (DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld))
        {
            errMsg = $"找不到 2D 目標 MAP：{SteadyTargetMapName}";
            return null;
        }

        bool isHybrid = SteadyErrorSourceModeIndex == 3;
        bool? clFlag = null;
        if (isHybrid && !string.IsNullOrWhiteSpace(SteadyClosedLoopFlagChannel))
        {
            double? clv = tryReadChannel(SteadyClosedLoopFlagChannel);
            if (clv.HasValue) clFlag = clv.Value != 0.0;
        }
        bool useO2Now = SteadyErrorSourceModeIndex == 1 || (isHybrid && clFlag == true);
        string srcTag = SteadyErrorSourceModeIndex switch
        {
            1 => "O2",
            2 => "目標對齊",
            3 => useO2Now ? "O2" : "AFR",
            _ => "AFR"
        };

        double x = tryReadChannel(SteadyXChannel) ?? _incaLiveState.nmot_w;
        double y = tryReadChannel(SteadyYChannel) ?? _incaLiveState.rl_w;
        double measured = overrideMeasured ?? (SteadyErrorSourceModeIndex == 2
            ? (tryReadChannel(SteadyCurrentCalcChannel) ?? 0.0)
            : useO2Now
                ? (tryReadChannel(isHybrid ? SteadyO2Channel : SteadyErrorChannel) ?? (SteadyO2CalcModeIndex == 1 ? 0.0 : 1.0))
                : (tryReadChannel(SteadyErrorChannel) ?? (SteadyWidebandUnitIndex == 0 ? _incaLiveState.lambda_ist * SteadyStoichAfr : _incaLiveState.lambda_ist)));

        double targetVal = overrideTarget ?? ComputeSteadyTargetValue(x, y, meta, tryReadChannel, useO2Now);
        double errPct = ComputeSteadyErrorPct(measured, targetVal, useO2Now);
        var neighbors = BilinearLeastSquaresCalibrator.ComputeBilinearNeighbors(meta.AxisX, meta.AxisY, x, y);

        double? secondaryY = tryReadChannel(SteadySecondaryYChannel);
        double? mapFuelOut = tryReadChannel(SteadyMapFuelOutputChannel);
        double? tpsFuelOut = tryReadChannel(SteadyTpsFuelOutputChannel);
        double? coolantTemp = tryReadChannel(SteadyTempChannel);
        double? baroVal = tryReadChannel(SteadyBaroRefChannel);
        double? afrOrLamVal = SteadyErrorSourceModeIndex != 1
            ? tryReadChannel(SteadyErrorChannel)
            : null;
        double? o2CorrVal = !string.IsNullOrWhiteSpace(SteadyO2Channel)
            ? tryReadChannel(SteadyO2Channel)
            : (SteadyErrorSourceModeIndex == 1 ? tryReadChannel(SteadyErrorChannel) : null);
        double? targetLamVal = null;
        if (SteadyTargetLambdaModeIndex == 0 && !string.IsNullOrWhiteSpace(SteadyTargetLambdaSignal))
        {
            targetLamVal = tryReadChannel(SteadyTargetLambdaSignal);
        }
        else if (SteadyTargetLambdaModeIndex == 1 && !string.IsNullOrWhiteSpace(SteadyTargetLambdaMap))
        {
            var lamMeta = _target.GetParameterMetadata(SteadyTargetLambdaMap.Trim());
            if (lamMeta != null)
                targetLamVal = lamMeta.Lookup2D(x, y);
        }
        else if (!string.IsNullOrWhiteSpace(SteadyTargetLambdaSignal))
        {
            targetLamVal = tryReadChannel(SteadyTargetLambdaSignal);
        }
        double? dualDiffPct = (mapFuelOut.HasValue && tpsFuelOut.HasValue && Math.Abs(mapFuelOut.Value) > 1e-6)
            ? Math.Round(((tpsFuelOut.Value / mapFuelOut.Value) - 1.0) * 100.0, 2)
            : null;

        var rec = new SteadyPointRecord
        {
            ErrorSourceTag = srcTag,
            Timestamp = DateTime.Now.ToString("HH:mm:ss"),
            X = Math.Round(x, 2),
            Y = Math.Round(y, 2),
            SecondaryY = secondaryY.HasValue ? Math.Round(secondaryY.Value, 2) : null,
            MeasuredValue = Math.Round(measured, 3),
            TargetValue = Math.Round(targetVal, 3),
            ErrorPct = Math.Round(errPct, 2),
            AfrOrLambdaValue = afrOrLamVal.HasValue ? Math.Round(afrOrLamVal.Value, 3) : null,
            TargetLambdaValue = targetLamVal.HasValue ? Math.Round(targetLamVal.Value, 3) : null,
            O2CorrectionValue = o2CorrVal.HasValue ? Math.Round(o2CorrVal.Value, 4) : null,
            BaroPressureValue = baroVal.HasValue ? Math.Round(baroVal.Value, 2) : null,
            MapFuelOutput = mapFuelOut.HasValue ? Math.Round(mapFuelOut.Value, 4) : null,
            TpsFuelOutput = tpsFuelOut.HasValue ? Math.Round(tpsFuelOut.Value, 4) : null,
            DualTableDiffPct = dualDiffPct,
            CoolantTemp = coolantTemp.HasValue ? Math.Round(coolantTemp.Value, 1) : null,
            Neighbors = neighbors
        };
        rec.UpdateTargetBandStatus(SteadyTargetMinPct, SteadyTargetMaxPct);
        rec.UpdateDualTableDiffStatus(SteadyTargetMinPct, SteadyTargetMaxPct);
        return rec;
    }

    [RelayCommand]
    private void OpenChineseDictEditor()
    {
        var dlg = new Views.ChineseDictEditorDialog
        {
            Owner = Application.Current?.MainWindow
        };
        if (dlg.ShowDialog() != true)
            return;

        foreach (var p in _calibration.Document.Parameters.Values)
            p.LongName = EcuVariableChineseDictionary.ResolveChineseDescription(p.Name, p.LongName);

        _allA2lMeasurements = _allA2lMeasurements
            .Select(m => m with { Description = EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Description) })
            .ToList();
        FilterA2lMeasurements(NewIncaChannelName);

        foreach (var ch in DaqChannels)
            ch.Description = EcuVariableChineseDictionary.ResolveChineseDescription(ch.Name, ch.Description);

        foreach (var opt in KpiChannelOptions)
        {
            if (opt.Name != KpiSlotViewModel.NoneChannelId)
                opt.Description = EcuVariableChineseDictionary.ResolveChineseDescription(opt.Name, opt.Description);
        }

        RefreshParameterIndex();
        ApplyWatchFilter();
        RefreshKpiSlots();
        if (!string.IsNullOrEmpty(SelectedParameterName))
            LoadSelectedParameterToEditor(SelectedParameterName);

        StatusMessage = "✅ 已更新中文字典並即時套用至參數與量測清單。";
    }

    [RelayCommand]
    private void ExportParameterDictionaryCsv()
    {
        var rows = new List<(string Kind, string Name, string Device, string Original, string Translated)>();
        if (_exportDictSnapshot.Count > 0)
        {
            foreach (var r in _exportDictSnapshot)
            {
                string orig = ResolveOriginalDescription(r.OriginalDescription, r.TranslatedDescription);
                rows.Add((r.Kind, r.Name, r.DeviceName, orig, r.TranslatedDescription));
            }
        }
        else
        {
            foreach (var p in _calibration.Document.Parameters.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                string orig = ResolveOriginalDescription(string.Empty, p.LongName);
                rows.Add(("標定 (Calibration)", p.Name, "ECU", orig, p.LongName));
            }
            foreach (var m in _allA2lMeasurements)
            {
                string orig = ResolveOriginalDescription(string.Empty, m.Description);
                rows.Add(("量測 (Measurement)", m.Name, "INCA", orig, m.Description));
            }
        }

        if (rows.Count == 0)
        {
            StatusMessage = "目前尚未載入標定參數或量測訊號清單，無法匯出。";
            return;
        }

        string safeProj = string.IsNullOrWhiteSpace(_exportProjectName) ? "INCA_Project" : _exportProjectName;
        foreach (char c in Path.GetInvalidFileNameChars())
            safeProj = safeProj.Replace(c, '_');

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "匯出標定參數與量測訊號說明清單 (CSV)",
            Filter = "CSV 檔案 (*.csv)|*.csv",
            FileName = $"{safeProj}_ParamsDict_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() != true)
            return;

        static string CsvEscape(string? val)
        {
            string s = val ?? string.Empty;
            if (s.Contains('"') || s.Contains(',') || s.Contains('\r') || s.Contains('\n'))
                return $"\"{s.Replace("\"", "\"\"")}\"";
            return s;
        }

        var sb = new System.Text.StringBuilder(rows.Count * 64);
        sb.AppendLine("類型,名稱,裝置,原始說明,翻譯後說明");
        foreach (var r in rows)
            sb.AppendLine($"{CsvEscape(r.Kind)},{CsvEscape(r.Name)},{CsvEscape(r.Device)},{CsvEscape(r.Original)},{CsvEscape(r.Translated)}");

        File.WriteAllText(dlg.FileName, sb.ToString(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        StatusMessage = $"✅ 已匯出 {rows.Count:N0} 筆參數與訊號說明至：{Path.GetFileName(dlg.FileName)}";
    }

    private static string ResolveOriginalDescription(string original, string translated)
    {
        if (!string.IsNullOrWhiteSpace(original))
            return original.Trim();
        if (string.IsNullOrWhiteSpace(translated))
            return string.Empty;
        string t = translated.Trim();
        if (t.EndsWith(')'))
        {
            int openIdx = t.LastIndexOf('(');
            if (openIdx > 0 && openIdx < t.Length - 2)
                return t[(openIdx + 1)..^1].Trim();
        }
        return string.Empty;
    }

    [RelayCommand]
    private Task ConnectIncaExperimentAsync() => ConnectIncaExperimentInternalAsync(forceRefresh: false);

    [RelayCommand]
    private Task RefreshIncaMetadataCacheAsync() => ConnectIncaExperimentInternalAsync(forceRefresh: true);

    private async Task ConnectIncaExperimentInternalAsync(bool forceRefresh)
    {
        if (IsConnectingInca) return;

        _incaHeartbeatTimer.Stop();
        _incaPollTimer.Stop();
        IsConnectingInca = true;
        _isEnumeratingInca = true;
        _incaTarget.IsMonitoring = false;

        try
        {
            ConnectProgressValue = 15;
            ConnectProgressText = "正在檢查 INCA 狀態並連線至 Experiment...";
            await Task.Yield();

            try
            {
                Targets.IncaComTarget.LogHeartbeatTraceExternal(
                    nameof(ConnectIncaExperimentInternalAsync),
                    "EnterResetCom",
                    $"staTid={_incaTarget.CurrentStaThreadId}");
                var resetTask = _incaTarget.RunOnStaAsync(() =>
                {
                    _incaTarget.ResetComReferences();
                    return true;
                });
                if (await Task.WhenAny(resetTask, Task.Delay(5000)) != resetTask)
                {
                    Targets.IncaComTarget.LogHeartbeatTraceExternal(
                        nameof(ConnectIncaExperimentInternalAsync),
                        "Timeout5s_ResetComReferences",
                        $"staTid={_incaTarget.CurrentStaThreadId}");
                    _incaTarget.ForceDetachAndRotateSta();
                    IsIncaConnected = false;
                    StatusMessage = "⚠️ 檢查 INCA 狀態逾時（ResetComReferences 超過 5 秒未回應），請確認 INCA 視窗後再重試";
                    return;
                }
                Targets.IncaComTarget.LogHeartbeatTraceExternal(
                    nameof(ConnectIncaExperimentInternalAsync),
                    "AfterResetCom",
                    $"staTid={_incaTarget.CurrentStaThreadId}");

                Targets.IncaComTarget.LogHeartbeatTraceExternal(
                    nameof(ConnectIncaExperimentInternalAsync),
                    "EnterHasOpened",
                    $"staTid={_incaTarget.CurrentStaThreadId}");
                var hasOpenedTask = _incaTarget.RunOnStaAsync(() => _incaTarget.HasOpenedExperiment());
                bool hasOpened = false;
                bool hasOpenedTimedOut = false;
                if (await Task.WhenAny(hasOpenedTask, Task.Delay(5000)) != hasOpenedTask)
                {
                    Targets.IncaComTarget.LogHeartbeatTraceExternal(
                        nameof(ConnectIncaExperimentInternalAsync),
                        "Timeout5s_HasOpenedExperiment",
                        $"staTid={_incaTarget.CurrentStaThreadId}");
                    _incaTarget.ForceDetachAndRotateSta();
                    IsIncaConnected = false;
                    hasOpenedTimedOut = true;
                    StatusMessage = "⚠️ 檢查 INCA 狀態逾時（HasOpenedExperiment 超過 5 秒未回應），將提供智慧啟動器選擇專案";
                }
                else
                {
                    hasOpened = await hasOpenedTask;
                }
                Targets.IncaComTarget.LogHeartbeatTraceExternal(
                    nameof(ConnectIncaExperimentInternalAsync),
                    "AfterHasOpened",
                    $"hasOpened={hasOpened}; timedOut={hasOpenedTimedOut}; staTid={_incaTarget.CurrentStaThreadId}");

                if (hasOpenedTimedOut)
                {
                    // HasOpenedExperiment 逾時不代表「未開啟 Experiment」；先關閉進度條並讓使用者選擇直接重試連線或開啟智慧啟動器
                    IsConnectingInca = false;
                    ConnectProgressValue = 0;
                    ConnectProgressText = string.Empty;
                    ConnectIncaExperimentCommand.NotifyCanExecuteChanged();

                    var choice = MessageBox.Show(
                        "檢查 INCA 狀態逾時（HasOpenedExperiment 超過 5 秒未回應）。\n" +
                        "常見原因：INCA 剛關閉／開啟 Experiment 尚未完成，或 INCA 出現錯誤訊息視窗（例如 Transport Layer Failure）。\n\n" +
                        "• 按「是」：直接重試連線目前開啟的 Experiment\n" +
                        "• 按「否」：開啟「INCA 智慧啟動器」選擇專案\n" +
                        "• 按「取消」：先回到離線畫面（可先確認 INCA 視窗後再按連線）",
                        "連線 INCA 逾時",
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Warning);

                    if (choice == MessageBoxResult.Cancel)
                    {
                        IsIncaConnected = false;
                        StatusMessage = "已取消連線（INCA COM 暫時無回應，請確認 INCA 視窗後再重試）。";
                        return;
                    }

                    if (choice == MessageBoxResult.Yes)
                    {
                        hasOpened = true;
                        hasOpenedTimedOut = false;
                        IsConnectingInca = true;
                        ConnectProgressValue = 20;
                        ConnectProgressText = "正在重試連線至 INCA Experiment...";
                        await Task.Yield();
                    }
                }

                string connMsg;
                string? launchedDb = null;
                string? launchedFolder = null;
                string? launchedItemName = null;
                if (hasOpened || (!hasOpenedTimedOut && (App.AutoDiagSeconds > 0 || !string.IsNullOrWhiteSpace(App.VerifyMapQuery))))
                {
                    Targets.IncaComTarget.LogHeartbeatTraceExternal(
                        nameof(ConnectIncaExperimentInternalAsync),
                        "EnterConnect",
                        $"staTid={_incaTarget.CurrentStaThreadId}");
                    var connTask = _incaTarget.RunOnStaAsync(() => _incaTarget.Connect());
                    if (await Task.WhenAny(connTask, Task.Delay(5000)) != connTask)
                    {
                        Targets.IncaComTarget.LogHeartbeatTraceExternal(
                            nameof(ConnectIncaExperimentInternalAsync),
                            "Timeout5s_Connect",
                            $"staTid={_incaTarget.CurrentStaThreadId}");
                        _incaTarget.ForceDetachAndRotateSta();
                        IsIncaConnected = false;
                        StatusMessage = "⚠️ 檢查 INCA 狀態逾時（Connect 超過 5 秒未回應），請確認 INCA 視窗後再重試";
                        return;
                    }
                    connMsg = await connTask;
                    Targets.IncaComTarget.LogHeartbeatTraceExternal(
                        nameof(ConnectIncaExperimentInternalAsync),
                        "AfterConnect",
                        $"staTid={_incaTarget.CurrentStaThreadId}");
                }
                else
                {
                    // 未開啟 INCA 或未開啟 Experiment：先關閉主畫面進度條，再彈出確認提示（逾時分支已詢問過，直接開啟智慧啟動器）
                    IsConnectingInca = false;
                    ConnectProgressValue = 0;
                    ConnectProgressText = string.Empty;
                    ConnectIncaExperimentCommand.NotifyCanExecuteChanged();

                    if (!hasOpenedTimedOut)
                    {
                        var ask = MessageBox.Show(
                            "目前尚未開啟 INCA Experiment，是否要啟動／喚起 INCA 並開啟專案挑選器？",
                            "連線 INCA",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);
                        if (ask != MessageBoxResult.Yes)
                        {
                            IsIncaConnected = false;
                            StatusMessage = "已取消開啟 INCA。";
                            return;
                        }
                    }

                    var launcher = new Views.IncaLauncherDialog(_incaTarget)
                    {
                        Owner = Application.Current?.MainWindow
                    };
                    if (launcher.ShowDialog() != true || string.IsNullOrWhiteSpace(launcher.SelectedExperimentPathOrName))
                    {
                        IsIncaConnected = false;
                        StatusMessage = "已取消開啟 INCA Experiment。";
                        return;
                    }

                    IsConnectingInca = true;
                    ConnectProgressValue = 25;
                    ConnectProgressText = $"正在開啟 INCA Experiment：{launcher.SelectedExperimentName ?? launcher.SelectedExperimentPathOrName}...";
                    await Task.Yield();

                    string? selDb = launcher.SelectedDatabaseName;
                    string selExp = launcher.SelectedExperimentPathOrName;
                    string? selFolder = launcher.SelectedExperimentFolderPath;
                    string? selExpName = launcher.SelectedExperimentName;
                    string? selWsExpName = launcher.SelectedWorkspaceExperimentName;
                    string? selDs = launcher.SelectedDatasetPathOrName;
                    bool minInca = launcher.MinimizeIncaWindow;

                    launchedDb = selDb;
                    launchedFolder = selFolder;
                    launchedItemName = selExpName;

                    connMsg = await _incaTarget.RunOnStaAsync(() =>
                        _incaTarget.OpenExperimentAndConnect(selDb, selExp, selFolder, selExpName, selDs, minInca, selWsExpName));
                }

                StatusMessage = connMsg;
                IsIncaConnected = true;

                // 第三層即時校準：無論由啟動器開啟或直接連上已開啟的 Experiment，皆讀取真實 Project / Working Dataset 寫入 WorkspaceBindingHistory.json
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var calib = await _incaTarget.RunOnStaAsync(() =>
                        {
                            _incaTarget.GetProjectAndPageDetails(out string p, out string w, out _, out _);
                            var ctx = _incaTarget.GetActiveWorkspaceContext();
                            return (Project: p, WpDs: w, Ctx: ctx);
                        });

                        string? dbForHistory = !string.IsNullOrWhiteSpace(launchedDb)
                            ? launchedDb
                            : (!string.IsNullOrWhiteSpace(calib.Ctx.DatabaseName) ? calib.Ctx.DatabaseName : _incaTarget.WorkspaceName);
                        string? folderForHistory = !string.IsNullOrWhiteSpace(launchedFolder)
                            ? launchedFolder
                            : calib.Ctx.FolderPath;
                        string? itemForHistory = !string.IsNullOrWhiteSpace(launchedItemName)
                            ? launchedItemName
                            : calib.Ctx.WorkspaceName;

                        Views.IncaLauncherDialog.RememberWorkspaceBindingInCache(
                            dbForHistory, folderForHistory, itemForHistory, calib.Ctx.ExperimentName, calib.Project, calib.WpDs);

                        // 若是由啟動器點選 Experiment 開啟，同步連同其關聯的 Active Workspace 一併寫入記憶檔
                        if (!string.IsNullOrWhiteSpace(calib.Ctx.WorkspaceName) &&
                            !string.Equals(itemForHistory, calib.Ctx.WorkspaceName, StringComparison.OrdinalIgnoreCase))
                        {
                            Views.IncaLauncherDialog.RememberWorkspaceBindingInCache(
                                dbForHistory, folderForHistory, calib.Ctx.WorkspaceName, calib.Ctx.ExperimentName, calib.Project, calib.WpDs);
                        }
                    }
                    catch { }
                });
            }
            catch (Exception ex)
            {
                IsIncaConnected = false;
                StatusMessage = $"連線失敗：{ex.Message}";
                if (App.AutoDiagSeconds <= 0)
                    MessageBox.Show($"INCA 連線失敗：\n{ex.Message}", "INCA 連線失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ConnectProgressValue = 45;
            ConnectProgressText = forceRefresh
                ? "正在從 INCA 極速枚舉最新清單 (並更新本機快取)..."
                : "正在檢查本機專案快取或從 INCA 極速讀取清單...";

            var savedSlotNames = KpiSlots.Select(s => s.SelectedChannelName).ToList();

            // 切換/連線新 Experiment 時先清空前專案動態字典（僅保留 a2l_zh_dict.json 手動覆寫）
            EcuVariableChineseDictionary.ResetProjectDynamicDescriptions();

            var (projName, wpName) = await _incaTarget.RunOnStaAsync(() =>
            {
                _incaTarget.GetProjectAndPageDetails(out string p, out string wp, out _, out _);
                return (p, wp);
            });
            string expName = _incaTarget.ExperimentName;
            string cacheProjKey = !string.IsNullOrWhiteSpace(projName) ? projName : expName;
            EcuVariableChineseDictionary.SetCurrentProjectContext(cacheProjKey);
            string deviceSig = string.Join("+", _incaTarget.DeviceNames
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
            string dsInfo = $"{projName} / {wpName}".Trim(' ', '/');
            string cachePath = GetIncaCacheFilePath(cacheProjKey, deviceSig);

            IncaMetadataCacheDto? cachedDto = null;
            if (!forceRefresh && File.Exists(cachePath))
            {
                cachedDto = await Task.Run(() =>
                {
                    try { return JsonSerializer.Deserialize<IncaMetadataCacheDto>(File.ReadAllText(cachePath)); }
                    catch { return null; }
                });
            }

            List<(string Name, string DeviceName, string FullIncaName, string Comment, string Unit)>? rawMeas = null;
            List<(CalibrationParameter Param, string Comment)>? rawCal = null;
            bool usedCache = cachedDto != null &&
                             cachedDto.Measures.Count > 0 &&
                             string.Equals(cachedDto.ProjectName, cacheProjKey, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(cachedDto.DeviceSignature, deviceSig, StringComparison.OrdinalIgnoreCase);

            if (usedCache && cachedDto != null)
            {
                var mappings = cachedDto.Measures.Select(m => (m.Name, m.FullIncaName)).ToList();
                var calMappings = cachedDto.Calibrations
                    .Select(c => (c.Name, string.IsNullOrWhiteSpace(c.FullIncaName) ? c.Name : c.FullIncaName))
                    .ToList();
                await _incaTarget.RunOnStaAsync(() =>
                {
                    _incaTarget.RestoreCleanNameMappings(mappings);
                    _incaTarget.RestoreCalNameMappings(calMappings);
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
                if (string.IsNullOrWhiteSpace(dsInfo) && !string.IsNullOrWhiteSpace(enumRes.fastDs))
                    dsInfo = enumRes.fastDs;
            }

            var bgLoad = await Task.Run(() =>
            {
                if (usedCache && cachedDto != null)
                {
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
                        .Select(m => new A2lMeasureEntry(
                            m.Name,
                            EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Description),
                            IsValidUnit(m.Unit) ? m.Unit.Trim() : string.Empty))
                        .ToList();

                    var kpiList = new List<DaqChannelItem>(cachedDto.Measures.Count + 1)
                    {
                        new DaqChannelItem(KpiSlotViewModel.NoneChannelId, "不使用", "", "#94A3B8", _ => 0, false)
                        { DeviceName = "停用" }
                    };
                    foreach (var m in cachedDto.Measures)
                    {
                        string desc = EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Description);
                        string unit = IsValidUnit(m.Unit) ? m.Unit.Trim() : string.Empty;
                        kpiList.Add(new DaqChannelItem(m.Name, desc, unit, "#2563EB", _ => 0, false)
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

                var measSrc = rawMeas ?? new List<(string Name, string DeviceName, string FullIncaName, string Comment, string Unit)>();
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
                    string calFullName = _incaTarget.GetCalibrationFullIncaName(param.Name);
                    cacheCalList.Add(new IncaCalCacheItem(param.Name, param.Kind, resolved, calFullName, comment ?? string.Empty));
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
                    string unit = IsValidUnit(m.Unit) ? m.Unit.Trim() : string.Empty;

                    finalMeasLive.Add(new A2lMeasureEntry(m.Name, finalDesc, unit));
                    kpiListLive.Add(new DaqChannelItem(m.Name, finalDesc, unit, "#2563EB", _ => 0, false)
                    {
                        DeviceName = string.IsNullOrWhiteSpace(m.DeviceName) ? "INCA" : m.DeviceName
                    });
                    cacheMeasList.Add(new IncaMeasureCacheItem(m.Name, m.DeviceName, m.FullIncaName, resolved, m.Comment ?? string.Empty, unit));
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                    var dto = new IncaMetadataCacheDto
                    {
                        ProjectName = cacheProjKey,
                        DeviceSignature = deviceSig,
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

            _exportDictSnapshot.Clear();
            _exportProjectName = cacheProjKey;
            if (usedCache && cachedDto != null)
            {
                foreach (var c in cachedDto.Calibrations)
                {
                    string dev = c.FullIncaName.Contains('\\') ? c.FullIncaName[(c.FullIncaName.IndexOf('\\') + 1)..] : "ECU";
                    string zh = EcuVariableChineseDictionary.ResolveChineseDescription(c.Name, c.Description);
                    _exportDictSnapshot.Add(("標定 (Calibration)", c.Name, dev, c.OriginalDescription, zh));
                }
                foreach (var m in cachedDto.Measures)
                {
                    string dev = string.IsNullOrWhiteSpace(m.DeviceName) ? "INCA" : m.DeviceName;
                    string zh = EcuVariableChineseDictionary.ResolveChineseDescription(m.Name, m.Description);
                    _exportDictSnapshot.Add(("量測 (Measurement)", m.Name, dev, m.OriginalDescription, zh));
                }
            }
            else if (rawCal != null || rawMeas != null)
            {
                foreach (var p in bgLoad.calParams)
                {
                    string full = _incaTarget.GetCalibrationFullIncaName(p.Name);
                    string dev = full.Contains('\\') ? full[(full.IndexOf('\\') + 1)..] : "ECU";
                    string orig = rawCal?.FirstOrDefault(x => string.Equals(x.Param.Name, p.Name, StringComparison.OrdinalIgnoreCase)).Comment ?? string.Empty;
                    _exportDictSnapshot.Add(("標定 (Calibration)", p.Name, dev, orig, p.LongName));
                }
                var measLookup = rawMeas?.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                foreach (var m in bgLoad.finalMeas)
                {
                    string dev = "INCA";
                    string orig = string.Empty;
                    if (measLookup != null && measLookup.TryGetValue(m.Name, out var rm))
                    {
                        if (!string.IsNullOrWhiteSpace(rm.DeviceName)) dev = rm.DeviceName;
                        orig = rm.Comment ?? string.Empty;
                    }
                    _exportDictSnapshot.Add(("量測 (Measurement)", m.Name, dev, orig, m.Description));
                }
            }

            ConnectProgressValue = 90;
            ConnectProgressText = "正在綁定畫面配置與下拉選單...";

            var existingUnitMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ch in DaqChannels)
            {
                if (IsValidUnit(ch.Unit))
                    existingUnitMap[ch.Name] = ch.Unit.Trim();
            }
            foreach (var opt in KpiChannelOptions)
            {
                if (IsValidUnit(opt.Unit) && !existingUnitMap.ContainsKey(opt.Name))
                    existingUnitMap[opt.Name] = opt.Unit.Trim();
            }
            foreach (var prev in _allA2lMeasurements)
            {
                if (IsValidUnit(prev.Unit) && !existingUnitMap.ContainsKey(prev.Name))
                    existingUnitMap[prev.Name] = prev.Unit.Trim();
            }

            _allA2lMeasurements = bgLoad.finalMeas;
            LoadedA2lFileName = $"INCA Live ({bgLoad.finalMeas.Count:N0} 訊號)";
            FilterA2lMeasurements(NewIncaChannelName);

            var kpiMap = new Dictionary<string, DaqChannelItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in bgLoad.kpiList)
            {
                if (!IsValidUnit(item.Unit) && existingUnitMap.TryGetValue(item.Name, out string? u))
                    item.Unit = u;
                kpiMap[item.Name] = item;
            }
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
                    string unit = existingUnitMap.TryGetValue(sName, out string? u) ? u : string.Empty;
                    kpiMap[sName] = new DaqChannelItem(sName, zh, unit, "#2563EB", _ => 0, false) { DeviceName = "INCA" };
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
                if (!IsValidUnit(ch.Unit) && existingUnitMap.TryGetValue(ch.Name, out string? u))
                    ch.Unit = u;
                if (validSet.Contains(ch.Name))
                {
                    ch.IsAvailableInA2l = true;
                    ch.LinkStatus = "待命";
                    ch.Description = EcuVariableChineseDictionary.ResolveChineseDescription(ch.Name, "");
                }
            }
            BackfillChannelUnits(existingUnitMap);
            ApplyWatchFilter();
            RefreshKpiSlots();

            string dsInfoFinal = bgLoad.dsInfo;
            var calParamsFinal = bgLoad.calParams;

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
            IncaDatasetName = string.IsNullOrWhiteSpace(dsInfoFinal) ? _incaTarget.ExperimentName : dsInfoFinal;

            _incaStopwatch.Restart();
            RaiseChartCleared();
            DaqRecorder.Clear();
            AutoTune.Reset();

            if (!string.IsNullOrEmpty(SelectedParameterName))
                LoadSelectedParameterToEditor(SelectedParameterName);

            RefreshCurrentKrkteReadout();
            RefreshO2TempThresholdReadout();
            RebuildAutoFuelMapView();
            RebuildSteadyMapPreviewView();

            var pageDetails = await _incaTarget.RunOnStaAsync(() =>
            {
                _incaTarget.RefreshOpenedExperimentBinding();
                _incaTarget.GetProjectAndPageDetails(out string proj, out string wpN, out string rpN, out bool wp);
                return (proj, wpN, rpN, wp);
            });
            IsIncaConnected = true;
            _connectedAtUtc = DateTime.UtcNow;
            _lastAliveCheckUtc = DateTime.UtcNow;
            _consecutiveStaTimeouts = 0;
            System.Threading.Interlocked.Exchange(ref _isCheckingHeartbeat, 0);
            _incaPollTimer.Stop();
            _incaPollTimer.Start();
            _incaHeartbeatTimer.Stop();
            _incaHeartbeatTimer.Start();
            if (!string.IsNullOrWhiteSpace(pageDetails.proj))
            {
                LoadedFileName = string.IsNullOrWhiteSpace(pageDetails.wpN)
                    ? $"{pageDetails.proj} ({calParamsFinal.Count} 參數)"
                    : $"{pageDetails.proj} ({calParamsFinal.Count} 參數) | WP: {pageDetails.wpN}";
            }
            else if (LoadedFileName.StartsWith("離線模式", StringComparison.Ordinal))
            {
                LoadedFileName = $"INCA Live ({calParamsFinal.Count} 參數)";
            }
            IncaWpName = pageDetails.wpN;
            IncaRpName = pageDetails.rpN;
            IncaDatasetName = pageDetails.wp ? pageDetails.wpN : pageDetails.rpN;
            ConnectIncaExperimentCommand.NotifyCanExecuteChanged();

            ConnectProgressValue = 100;
            var liveStat = await _incaTarget.RunOnStaAsync(() => _incaTarget.GetIncaLiveStatus());
            UpdateRunStateBadgeFromStatus(liveStat);
            UpdateMemoryPageBadge(connected: true, isWorkingPage: pageDetails.wp);
            string cacheTag = bgLoad.usedCache
                ? $"⚡ 命中 A2L 快取秒連（{cacheProjKey}）"
                : $"✅ 建立新 A2L 快取（{cacheProjKey}）";
            StatusMessage = $"{cacheTag}：{_incaTarget.ExperimentName}（量測 {bgLoad.finalMeas.Count:N0} 個 / 標定 {calParamsFinal.Count:N0} 個），請按「▶ 啟動」開始讀取";
        }
        catch (Exception ex)
        {
            IsIncaConnected = false;
            StatusMessage = $"連線失敗：{ex.Message}";
            if (App.AutoDiagSeconds <= 0)
                MessageBox.Show($"INCA 連線失敗：\n{ex.Message}", "INCA 連線失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isEnumeratingInca = false;
            IsConnectingInca = false;
            ConnectProgressValue = 0;
            ConnectProgressText = string.Empty;
            ConnectIncaExperimentCommand.NotifyCanExecuteChanged();
        }
    }

    private DateTime _lastSaveAsCompletedUtc = DateTime.MinValue;

    [RelayCommand]
    private async Task SaveAsNewDatasetAsync()
    {
        if (IsDatasetOpInProgress || (DateTime.UtcNow - _lastSaveAsCompletedUtc).TotalSeconds < 2.0)
            return;
        if (!IsIncaConnected || !_incaTarget.IsConnected)
        {
            StatusMessage = "請先連線至 INCA Experiment。";
            return;
        }

        IsDatasetOpInProgress = true;
        try
        {
            try
            {
                string tracePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "inca_saveas_trace.log");
                System.IO.File.AppendAllText(tracePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] VM.SaveAsNewDatasetAsync entry | wp={IncaWpName}{Environment.NewLine}{Environment.StackTrace}{Environment.NewLine}");
            }
            catch { }
            var dlg = new Views.DatasetActionDialog(IncaWpName)
            {
                Owner = Application.Current?.MainWindow
            };
            if (dlg.ShowDialog() != true)
                return;

            string newName = dlg.NewDatasetName;
            bool switchToWp = dlg.SwitchToWpAfterSave;
            StatusMessage = $"正在另存新 Dataset「{newName}」...";

            var res = await _incaTarget.RunOnStaAsync(() => _incaTarget.SaveAsNewDataset(newName, switchToWp));
            StatusMessage = res.Message;
            if (!res.Success)
            {
                MessageBox.Show(res.Message, "另存 Dataset", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (switchToWp)
            {
                var pageDetails = await _incaTarget.RunOnStaAsync(() =>
                {
                    _incaTarget.GetProjectAndPageDetails(out string proj, out string wpN, out string rpN, out bool wp);
                    return (proj, wpN, rpN, wp);
                });
                IncaWpName = pageDetails.wpN;
                IncaRpName = pageDetails.rpN;
                IncaDatasetName = pageDetails.wp ? pageDetails.wpN : pageDetails.rpN;
                if (!string.IsNullOrWhiteSpace(pageDetails.proj))
                {
                    LoadedFileName = string.IsNullOrWhiteSpace(pageDetails.wpN)
                        ? $"{pageDetails.proj} ({_allParameters.Count} 參數)"
                        : $"{pageDetails.proj} ({_allParameters.Count} 參數) | WP: {pageDetails.wpN}";
                }
                UpdateMemoryPageBadge(connected: true, isWorkingPage: pageDetails.wp);
                if (!string.IsNullOrEmpty(SelectedParameterName))
                    LoadSelectedParameterToEditor(SelectedParameterName);
            }
        }
        finally
        {
            _lastSaveAsCompletedUtc = DateTime.UtcNow;
            IsDatasetOpInProgress = false;
        }
    }

    [RelayCommand]
    private async Task SwitchActiveDatasetAsync()
    {
        if (IsDatasetOpInProgress)
            return;
        if (!IsIncaConnected || !_incaTarget.IsConnected)
        {
            StatusMessage = "請先連線至 INCA Experiment。";
            return;
        }

        IsDatasetOpInProgress = true;
        try
        {
            StatusMessage = "正在讀取目前 Project 的 Dataset 清單...";
            var projInfo = await _incaTarget.RunOnStaAsync(() => _incaTarget.GetOpenedExperimentProjectDatasets());
            if (projInfo.Datasets.Count == 0)
            {
                StatusMessage = "⚠️ 目前 Project 下找不到可切換的 Dataset。";
                return;
            }

            var dlg = new Views.DatasetActionDialog(projInfo.ProjectName, projInfo.Datasets, IncaWpName)
            {
                Owner = Application.Current?.MainWindow
            };
            if (dlg.ShowDialog() != true)
            {
                StatusMessage = "已取消切換 Dataset。";
                return;
            }

            bool asWp = dlg.TargetAsWorkingPage;
            string targetDs = dlg.SelectedDataset != null
                ? (string.IsNullOrWhiteSpace(dlg.SelectedDataset.FullDbPath) ? dlg.SelectedDataset.Name : dlg.SelectedDataset.FullDbPath)
                : string.Empty;

            StatusMessage = asWp ? $"正在切換 Working Dataset 為「{dlg.SelectedDataset?.Name}」..." : "正在切換至 Reference Page...";
            var res = await _incaTarget.RunOnStaAsync(() => _incaTarget.SwitchActiveDataset(targetDs, asWp));
            StatusMessage = res.Message;
            if (!res.Success)
            {
                MessageBox.Show(res.Message, "切換 Dataset", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var pageDetails = await _incaTarget.RunOnStaAsync(() =>
            {
                _incaTarget.GetProjectAndPageDetails(out string proj, out string wpN, out string rpN, out bool wp);
                return (proj, wpN, rpN, wp);
            });
            IncaWpName = pageDetails.wpN;
            IncaRpName = pageDetails.rpN;
            IncaDatasetName = pageDetails.wp ? pageDetails.wpN : pageDetails.rpN;
            if (!string.IsNullOrWhiteSpace(pageDetails.proj))
            {
                LoadedFileName = string.IsNullOrWhiteSpace(pageDetails.wpN)
                    ? $"{pageDetails.proj} ({_allParameters.Count} 參數)"
                    : $"{pageDetails.proj} ({_allParameters.Count} 參數) | WP: {pageDetails.wpN}";
            }
            UpdateMemoryPageBadge(connected: true, isWorkingPage: pageDetails.wp);
            if (!string.IsNullOrEmpty(SelectedParameterName))
                LoadSelectedParameterToEditor(SelectedParameterName);
        }
        finally
        {
            IsDatasetOpInProgress = false;
        }
    }

    private DispatcherTimer? _ridePriorityPollTimer;
    private bool _isRidePriorityPollInFlight;

    protected override void OnRideStyleChanged() => UpdateRidePriorityPollTimer();
    protected override void OnRideRunStateActiveChanged(bool isActive) => UpdateRidePriorityPollTimer();
    protected override void OnWorkspaceTabChanged(int newTabIndex) => UpdateRidePriorityPollTimer();

    public void UpdateRidePriorityPollTimer()
    {
        bool activeContext = SelectedWorkspaceTabIndex == 6 || IsRidePopOutOpen;
        bool shouldRun = IsIncaConnected &&
                         _incaTarget.IsMonitoring &&
                         activeContext &&
                         IsRideRunningOrCountdown &&
                         RideStyle.PriorityPollEnabled &&
                         RideStyle.PriorityPollIntervalMs >= 20 &&
                         !string.IsNullOrWhiteSpace(RideSpeedChannel);

        if (!shouldRun)
        {
            _ridePriorityPollTimer?.Stop();
            return;
        }

        if (_ridePriorityPollTimer == null)
        {
            _ridePriorityPollTimer = new DispatcherTimer(DispatcherPriority.Send);
            _ridePriorityPollTimer.Tick += OnRidePriorityPollTick;
        }

        var desired = TimeSpan.FromMilliseconds(RideStyle.PriorityPollIntervalMs);
        if (_ridePriorityPollTimer.Interval != desired)
            _ridePriorityPollTimer.Interval = desired;

        if (!_ridePriorityPollTimer.IsEnabled)
            _ridePriorityPollTimer.Start();
    }

    private async void OnRidePriorityPollTick(object? sender, EventArgs e)
    {
        if (_isRidePriorityPollInFlight)
            return;

        bool activeContext = SelectedWorkspaceTabIndex == 6 || IsRidePopOutOpen;
        if (!IsIncaConnected ||
            !_incaTarget.IsMonitoring ||
            !activeContext ||
            !IsRideRunningOrCountdown ||
            !RideStyle.PriorityPollEnabled ||
            RideStyle.PriorityPollIntervalMs < 20)
        {
            _ridePriorityPollTimer?.Stop();
            return;
        }

        string ch = RideSpeedChannel?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(ch))
        {
            _ridePriorityPollTimer?.Stop();
            return;
        }

        _isRidePriorityPollInFlight = true;
        try
        {
            var res = await _incaTarget.RunOnStaAsync(() =>
            {
                if (!_incaTarget.IsConnected || !_incaTarget.IsMonitoring || !_incaTarget.IsMeasuring)
                    return (Ok: false, Val: 0.0);
                if (_incaTarget.TryReadMeasure(ch, out double val, out _))
                    return (Ok: true, Val: val);
                return (Ok: false, Val: 0.0);
            });

            if (res.Ok)
                UpdateRideLiveSpeed(res.Val);
        }
        catch
        {
            // 單次優先讀取失敗不影響主輪詢與心跳
        }
        finally
        {
            _isRidePriorityPollInFlight = false;
        }
    }

    [RelayCommand]
    private void DisconnectInca()
    {
        _ridePriorityPollTimer?.Stop();
        _incaPollTimer.Stop();
        _incaTarget.Disconnect();
        ResetUiToOfflineState("已安全中斷 ETAS INCA 連線（INCA 端量測維持原狀）", showClosedBadge: false);
    }

    private void ResetUiToOfflineState(string statusMessage, bool showClosedBadge)
    {
        EcuVariableChineseDictionary.SetCurrentProjectContext(null);
        _ridePriorityPollTimer?.Stop();
        _incaHeartbeatTimer.Stop();
        _incaPollTimer.Stop();
        _incaTarget.IsMonitoring = false;
        IsIncaConnected = false;
        IsConnectingInca = false;
        _isEnumeratingInca = false;
        ConnectProgressValue = 0;
        ConnectProgressText = string.Empty;
        IsIncaRecordingActive = false;
        _incaRecordStartUtc = null;
        IncaRecordElapsedText = string.Empty;
        IncaDatasetName = "--";
        IncaWpName = string.Empty;
        IncaRpName = string.Empty;
        IncaMeasureStatusText = "INCA 量測狀態：未啟動";
        ActiveModeBadge = "INCA 工作站 (離線編輯)";
        LoadedFileName = "離線模式（請載入 DCM/A2L 或點擊「💡 連線 INCA」）";
        if (showClosedBadge)
        {
            IncaRunStateBadge = "INCA: Experiment 已關閉/變更 (請重新連線)";
            IncaRunStateBg = "#FEE2E2";
            IncaRunStateFg = "#991B1B";
        }
        else
        {
            RefreshIncaHardwareAndRunState();
        }
        UpdateMemoryPageBadge(connected: false, isWorkingPage: true);
        ResetAllStatusLamps();
        ConnectIncaExperimentCommand.NotifyCanExecuteChanged();
        StatusMessage = statusMessage;
    }

    private void ResetAllStatusLamps()
    {
        LampF3Text = "F3 ECU連線";
        LampF3Bg = "#E2E8F0";
        LampF3Fg = "#64748B";

        LampF9Text = "F9 停止量測";
        LampF9Bg = "#E2E8F0";
        LampF9Fg = "#64748B";

        LampF11Text = "F11 量測中";
        LampF11Bg = "#E2E8F0";
        LampF11Fg = "#64748B";

        LampF12Text = "F12 錄製中";
        LampF12Bg = "#E2E8F0";
        LampF12Fg = "#64748B";
    }

    private void UpdateMemoryPageBadge(bool connected, bool isWorkingPage)
    {
        if (!connected)
        {
            IsIncaWorkingPage = true;
            IncaPageBadge = "Page: --";
            IncaPageBg = "#E2E8F0";
            IncaPageFg = "#64748B";
            CanEditCalibration = true;
            return;
        }

        IsIncaWorkingPage = isWorkingPage;
        CanEditCalibration = isWorkingPage;
        if (isWorkingPage)
        {
            string wpLabel = !string.IsNullOrWhiteSpace(IncaWpName) ? IncaWpName : IncaDatasetName;
            IncaPageBadge = string.IsNullOrWhiteSpace(wpLabel) || wpLabel == "--"
                ? "● WP 工作頁"
                : $"● WP: {wpLabel}";
            IncaPageBg = "#DCFCE7";
            IncaPageFg = "#166534";
        }
        else
        {
            string rpLabel = !string.IsNullOrWhiteSpace(IncaRpName) ? IncaRpName : IncaDatasetName;
            IncaPageBadge = string.IsNullOrWhiteSpace(rpLabel) || rpLabel == "--"
                ? "🔒 RP 參考頁"
                : $"🔒 RP: {rpLabel}";
            IncaPageBg = "#DBEAFE";
            IncaPageFg = "#1D4ED8";
        }
    }

    [RelayCommand]
    private async Task ToggleIncaMemoryPageAsync()
    {
        if (!_incaTarget.IsConnected)
        {
            StatusMessage = "請先點擊「連線 INCA」連線至 Experiment。";
            return;
        }

        bool targetWp = !IsIncaWorkingPage;
        IncaPageBadge = "切換中...";
        IncaPageBg = "#FEF3C7";
        IncaPageFg = "#B45309";
        var res = await _incaTarget.RunOnStaAsync(() =>
        {
            bool ok = _incaTarget.TrySwitchMemoryPage(targetWp, out string msg);
            return (ok, msg, _incaTarget.IsWorkingPage);
        });

        _lastIncaStatusCheckUtc = DateTime.UtcNow;
        UpdateMemoryPageBadge(connected: true, isWorkingPage: res.Item3);
        StatusMessage = res.msg;
    }

    private void RefreshIncaHardwareAndRunState()
    {
        if (!_incaTarget.IsConnected)
        {
            IncaRunStateBadge = "INCA: 未連線";
            IncaRunStateBg = "#FEE2E2";
            IncaRunStateFg = "#991B1B";
            ResetAllStatusLamps();
            return;
        }

        UpdateRunStateBadgeFromStatus(_incaTarget.GetIncaLiveStatus());
    }

    private void ProcessSteadySamplingTick(Func<string?, double?> tryReadChannel)
    {
        DateTime nowUtc = DateTime.UtcNow;
        double dtSec = _lastSamplingTickUtc == DateTime.MinValue
            ? 0.1
            : Math.Clamp((nowUtc - _lastSamplingTickUtc).TotalSeconds, 0.02, 0.5);
        _lastSamplingTickUtc = nowUtc;

        double? ptA = !string.IsNullOrWhiteSpace(SamplingPointVarA) ? tryReadChannel(SamplingPointVarA) : null;
        double? ptB = !string.IsNullOrWhiteSpace(SamplingPointVarB) ? tryReadChannel(SamplingPointVarB) : null;
        int activeCount = EnabledSamplingConditionCount;

        SamplingLiveReadout =
            $"工況點 A({(string.IsNullOrWhiteSpace(SamplingPointVarA) ? "—" : SamplingPointVarA)})={(ptA.HasValue ? ptA.Value.ToString("F2") : "—")} | " +
            $"B({(string.IsNullOrWhiteSpace(SamplingPointVarB) ? "—" : SamplingPointVarB)})={(ptB.HasValue ? ptB.Value.ToString("F2") : "—")} | " +
            $"啟用條件={activeCount}";

        if (!IsSamplingEnabled) return;

        var cfg = new SteadySamplingConfig(
            SamplingReadySec,
            SamplingRunSec,
            Math.Max(1, SamplingMaxRepeatsPerCondition),
            SamplingPointVarA,
            SamplingPointTolA,
            (AxisToleranceMode)SamplingPointTolModeAIndex,
            SamplingPointVarB,
            SamplingPointTolB,
            (AxisToleranceMode)SamplingPointTolModeBIndex,
            EnableSamplingPointA,
            EnableSamplingPointB,
            EnableSamplingPointSpeed,
            SamplingPointVarSpeed,
            SamplingPointTolSpeed,
            (AxisToleranceMode)SamplingPointTolModeSpeedIndex);

        SamplingEngine.Tick(
            dtSec,
            SamplingConditions,
            CurrentSamplingVariables,
            tryReadChannel,
            SelectedSamplingListName,
            cfg,
            _samplingSeqCounter + 1,
            out SteadySamplingRecord? completed);

        SyncSamplingUiFromEngine();
        if (completed != null)
        {
            _samplingSeqCounter = completed.Sequence;
            AppendCompletedSamplingRecord(completed);
            StatusMessage = $"✅ 定速取值完成 #{completed.Sequence}（{completed.ModeLabel}，{completed.SampleCount} 筆平均，清單：{completed.ListName}）";
        }
    }

    private void UpdateRunStateBadgeFromStatus((bool IsEcuConnected, bool IsMeasuring, bool IsRecording, string StatusSummary) status)
    {
        var (ecuOk, isStart, isRec, summary) = status;
        IncaMeasureStatusText = summary;
        string ecuText = ecuOk ? "ECU已連" : "ECU未連";

        // 1. F3 ECU連線燈號
        LampF3Text = "F3 ECU連線";
        if (ecuOk)
        {
            LampF3Bg = "#DCFCE7";
            LampF3Fg = "#166534";
        }
        else
        {
            LampF3Bg = "#E2E8F0";
            LampF3Fg = "#64748B";
        }

        // 2. F9 停止量測燈號（已連線 ECU 且目前未在量測時亮起）
        LampF9Text = "F9 停止量測";
        if (ecuOk && !isStart)
        {
            LampF9Bg = "#DCFCE7";
            LampF9Fg = "#166534";
        }
        else
        {
            LampF9Bg = "#E2E8F0";
            LampF9Fg = "#64748B";
        }

        // 3. F11 量測中燈號
        LampF11Text = "F11 量測中";
        if (isStart)
        {
            LampF11Bg = "#DCFCE7";
            LampF11Fg = "#166534";
        }
        else
        {
            LampF11Bg = "#E2E8F0";
            LampF11Fg = "#64748B";
        }

        // 4. F12 錄製中燈號與即時 HH:mm:ss 計時
        LampF12Text = "F12 錄製中";
        IsIncaRecordingActive = isRec;
        if (isRec)
        {
            LampF12Bg = "#FEE2E2";
            LampF12Fg = "#B91C1C";
            _incaRecordStartUtc ??= DateTime.UtcNow;
            TimeSpan elapsed = DateTime.UtcNow - _incaRecordStartUtc.Value;
            IncaRecordElapsedText = elapsed.ToString(@"hh\:mm\:ss");
        }
        else
        {
            LampF12Bg = "#E2E8F0";
            LampF12Fg = "#64748B";
            _incaRecordStartUtc = null;
            IncaRecordElapsedText = string.Empty;
        }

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
        if (!_incaTarget.IsConnected)
        {
            StatusMessage = "請先點擊「連線 INCA」連線至 Experiment。";
            return;
        }

        _isEnumeratingInca = true;
        LampF3Text = "F3 切換中...";
        LampF3Bg = "#FEF3C7";
        LampF3Fg = "#B45309";
        try
        {
            StatusMessage = "正在通知 INCA 初始化硬體並連線至 ECU (F3)...";
            var res = await _incaTarget.RunOnStaAsync(() =>
            {
                bool ok = _incaTarget.TryInitializeIncaHardware(out string msg);
                var live = _incaTarget.GetIncaLiveStatus();
                _incaTarget.CheckMemoryPageStatus(out bool dc, out bool wp, out string pd);
                return (ok, msg, live, dc, wp, pd);
            });

            UpdateRunStateBadgeFromStatus(res.live);
            UpdateMemoryPageBadge(connected: true, isWorkingPage: res.wp);
            StatusMessage = res.msg;

            if (!res.ok)
            {
                MessageBox.Show(res.msg, "INCA 連線 ECU (F3)", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!res.dc)
            {
                var choice = MessageBox.Show(
                    $"偵測到 ECU 與本機 Dataset 校驗碼不一致 ({res.pd})：\n\n" +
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
                        UpdateMemoryPageBadge(connected: true, isWorkingPage: _incaTarget.IsWorkingPage);
                        if (!string.IsNullOrEmpty(SelectedParameterName))
                            LoadSelectedParameterToEditor(SelectedParameterName);
                    }
                    else
                    {
                        MessageBox.Show(syncMsg, "Memory Page 同步失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            else if (!res.wp)
            {
                StatusMessage = $"⚠️ {res.pd}（建議切至 Working Page 才能即時修改參數）";
            }
        }
        finally
        {
            _isEnumeratingInca = false;
        }
    }

    [RelayCommand]
    private void StartMonitorOnly()
    {
        if (!_incaTarget.IsConnected)
        {
            StatusMessage = "請先點擊「連線 INCA」連線至 Experiment。";
            return;
        }

        _incaPollFailCount = 0;
        _autoPauseOnIncaStop = _incaTarget.IsMeasuring;
        _incaTarget.ResumeMonitoringCaches();
        _ = _incaTarget.RunOnStaAsync(() => _incaTarget.RefreshActiveMeasureLabels());
        _incaTarget.IsMonitoring = true;
        if (!_incaPollTimer.IsEnabled)
            _incaPollTimer.Start();
        IncaMeasureStatusText = _incaTarget.IsMeasuring
            ? "INCA 監控狀態：● 資料接收中 (唯讀監控)"
            : "INCA 監控狀態：● 純輪詢監控中 (無 ECU/未啟動 F11)";
        StatusMessage = _incaTarget.IsMeasuring
            ? "▶ 已啟動本機 100ms 即時輪詢通訊"
            : "▶ 已啟動純輪詢監控（未呼叫 INCA F11，無 ECU 時亦可讀取通道目前值）";
    }

    [RelayCommand]
    private async Task StartIncaHardwareMeasureAsync()
    {
        if (!_incaTarget.IsConnected)
        {
            MessageBox.Show("請先點擊「連線 INCA」連線。", "啟動量測 (F11)", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        LampF11Text = "F11 切換中...";
        LampF11Bg = "#FEF3C7";
        LampF11Fg = "#B45309";
        _incaPollFailCount = 0;
        _autoPauseOnIncaStop = true;
        _incaTarget.ResumeMonitoringCaches();
        var res = await _incaTarget.RunOnStaAsync(() =>
        {
            bool ok = _incaTarget.TryTriggerIncaHardwareMeasure(out string msg);
            var live = _incaTarget.GetIncaLiveStatus();
            return (ok, msg, live);
        });
        _lastIncaStatusCheckUtc = DateTime.UtcNow;
        UpdateRunStateBadgeFromStatus(res.live);
        if (res.ok && !_incaPollTimer.IsEnabled)
            _incaPollTimer.Start();

        if (res.ok)
        {
            IncaMeasureStatusText = "INCA 監控狀態：● 硬體量測與監控中";
            StatusMessage = $"▶ {res.msg}";
        }
        else
        {
            MessageBox.Show(res.msg, "啟動 INCA 量測 (F11)", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private async Task StopIncaHardwareMeasureAsync()
    {
        if (!_incaTarget.IsConnected)
        {
            StatusMessage = "請先點擊「連線 INCA」連線至 Experiment。";
            return;
        }

        LampF9Text = "F9 切換中...";
        LampF9Bg = "#FEF3C7";
        LampF9Fg = "#B45309";
        var res = await _incaTarget.RunOnStaAsync(() =>
        {
            bool ok = _incaTarget.TryStopIncaHardwareMeasure(out string msg);
            var live = _incaTarget.GetIncaLiveStatus();
            return (ok, msg, live);
        });
        _lastIncaStatusCheckUtc = DateTime.UtcNow;
        UpdateRunStateBadgeFromStatus(res.live);
        StatusMessage = res.msg;
        if (!res.ok)
            MessageBox.Show(res.msg, "停止 INCA 量測 (F9)", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private DateTime _lastSamplingTickUtc = DateTime.MinValue;
    private int _samplingSeqCounter;

    [RelayCommand]
    private void StopMonitorSafely()
    {
        _incaTarget.IsMonitoring = false;
        ClearSteadyLiveHitCell();
        if (IsSamplingEnabled)
        {
            SamplingEngine.StopCurrentCycle();
            SyncSamplingUiFromEngine();
        }
        IsKrkteSampling = false;
        KrkteAdvisor.IsSampling = false;

        if (IsAutoFuelCalRunning || AutoCalibrator.Config.IsRunning)
        {
            IsAutoFuelCalRunning = false;
            AutoCalibrator.Config.IsRunning = false;
        }

        IncaMeasureStatusText = "INCA 監控狀態：■ 本地監控已暫停 (INCA 原狀維持)";
        StatusMessage = "⏹ 已結束本程式通訊輪詢（不控制 INCA，端上量測與錄製維持原狀）";
    }

    [RelayCommand]
    private Task StartIncaMeasurement() => StartIncaHardwareMeasureAsync();

    [RelayCommand]
    private void StopIncaMeasurement() => StopMonitorSafely();

    public string GetActiveOperationsSummaryForClosePrompt()
    {
        var active = new List<string>(3);
        if (_incaTarget.IsMeasuring) active.Add("量測 (F11)");
        if (IsIncaRecordingActive) active.Add("錄製 (F12)");
        if (_incaTarget.IsMonitoring) active.Add("監控輪詢");
        return string.Join("／", active);
    }

    [RelayCommand]
    private async Task StartIncaRecordAsync()
    {
        if (!_incaTarget.IsConnected)
        {
            StatusMessage = "請先連線至 INCA Experiment。";
            return;
        }

        LampF12Text = "F12 切換中...";
        LampF12Bg = "#FEF3C7";
        LampF12Fg = "#B45309";
        var res = await _incaTarget.RunOnStaAsync(() =>
        {
            bool ok = _incaTarget.TryStartIncaRecording(out string msg);
            var live = _incaTarget.GetIncaLiveStatus();
            return (ok, msg, live);
        });

        if (res.ok)
            _incaRecordStartUtc = DateTime.UtcNow;
        _lastIncaStatusCheckUtc = DateTime.UtcNow;
        UpdateRunStateBadgeFromStatus(res.live);

        if (res.ok)
        {
            StatusMessage = res.msg;
        }
        else
        {
            MessageBox.Show(res.msg, "INCA 錄製 (F12)", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private async Task StopAndSaveIncaRecordAsync()
    {
        if (!_incaTarget.IsConnected) return;

        string rawProj = string.IsNullOrWhiteSpace(_incaTarget.ExperimentName)
            ? "INCA"
            : _incaTarget.ExperimentName;
        foreach (char ch in Path.GetInvalidFileNameChars())
            rawProj = rawProj.Replace(ch, '_');

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "停錄並儲存 INCA 測量檔",
            Filter = "MDF4 測量檔 (*.mf4)|*.mf4|MDF3 測量檔 (*.dat)|*.dat",
            DefaultExt = ".mf4",
            FileName = $"{rawProj}_{DateTime.Now:yyyyMMdd_HHmmss}.mf4"
        };
        if (!string.IsNullOrWhiteSpace(AutoFuelLogFolder) && Directory.Exists(AutoFuelLogFolder))
            dlg.InitialDirectory = AutoFuelLogFolder;

        if (dlg.ShowDialog() != true)
            return;

        LampF12Text = "F12 停錄中...";
        LampF12Bg = "#FEF3C7";
        LampF12Fg = "#B45309";
        var res = await _incaTarget.RunOnStaAsync(() =>
        {
            bool ok = _incaTarget.TryStopAndSaveIncaRecordingToFile(dlg.FileName, out string msg);
            var live = _incaTarget.GetIncaLiveStatus();
            return (ok, msg, live);
        });

        _incaRecordStartUtc = null;
        IncaRecordElapsedText = string.Empty;
        _lastIncaStatusCheckUtc = DateTime.UtcNow;
        UpdateRunStateBadgeFromStatus(res.live);

        if (res.ok)
        {
            StatusMessage = res.msg;
        }
        else
        {
            MessageBox.Show(res.msg, "停錄存檔", MessageBoxButton.OK, MessageBoxImage.Warning);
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

    // =========================================================================
    // 高速非同步 STA COM 輪詢迴圈
    // =========================================================================
    private async void OnIncaHeartbeatTick(object? sender, EventArgs e)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _isCheckingHeartbeat, 1, 0) != 0)
            return;

        try
        {
            if (!IsIncaConnected || _isEnumeratingInca || !_incaTarget.IsConnected)
                return;

            if (_connectedAtUtc != DateTime.MinValue && (DateTime.UtcNow - _connectedAtUtc).TotalSeconds < 3.0)
                return;

            var aliveTask = _incaTarget.RunOnStaAsync(() => _incaTarget.IsExperimentStillAlive(out _));
            var completed = await Task.WhenAny(aliveTask, Task.Delay(2000));
            if (completed != aliveTask)
            {
                _consecutiveStaTimeouts++;
                bool trigger = _consecutiveStaTimeouts >= 2;
                Targets.IncaComTarget.LogHeartbeatTraceExternal(
                    nameof(OnIncaHeartbeatTick),
                    "StaTimeout2s",
                    $"timeouts={_consecutiveStaTimeouts}; TriggeringDisconnect={trigger}");
                if (!trigger)
                    return;

                _incaHeartbeatTimer.Stop();
                _incaPollTimer.Stop();
                _consecutiveStaTimeouts = 0;
                _incaTarget.ForceDetachAndRotateSta();
                EcuVariableChineseDictionary.ResetProjectDynamicDescriptions();
                ResetUiToOfflineState("⚠️ 偵測到 INCA 無回應或 Experiment 已關閉，已自動斷線。", showClosedBadge: true);
                return;
            }

            _consecutiveStaTimeouts = 0;
            bool alive = await aliveTask;
            _lastAliveCheckUtc = DateTime.UtcNow;
            if (!alive)
            {
                _incaHeartbeatTimer.Stop();
                _incaPollTimer.Stop();
                _incaTarget.IsMonitoring = false;
                await Task.WhenAny(_incaTarget.DisconnectAsync(), Task.Delay(1500));
                EcuVariableChineseDictionary.ResetProjectDynamicDescriptions();
                ResetUiToOfflineState("⚠️ 偵測到 INCA Experiment 已關閉，已自動斷線。", showClosedBadge: true);
            }
        }
        catch { }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _isCheckingHeartbeat, 0);
        }
    }

    private DateTime _connectedAtUtc = DateTime.MinValue;
    private DateTime _lastAliveCheckUtc = DateTime.MinValue;
    private int _consecutiveStaTimeouts;

    private async void OnIncaPollTick(object? sender, EventArgs e)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _isPollingInca, 1, 0) != 0)
            return;

        bool shouldMonitor = false;
        int pollSignalCount = 0;
        long comReadMs = 0;
        Stopwatch? uiSw = null;
        Stopwatch? totalSw = null;

        try
        {
            if (_isEnumeratingInca || !_incaTarget.IsConnected)
                return;

            totalSw = Stopwatch.StartNew();
            var sw = Stopwatch.StartNew();
            shouldMonitor = _incaTarget.IsMonitoring;
            double statusIntervalSec = shouldMonitor ? 0.6 : 1.0;
            bool needStatusCheck = (DateTime.UtcNow - _lastIncaStatusCheckUtc).TotalSeconds >= statusIntervalSec;
            if (!shouldMonitor && !needStatusCheck)
                return;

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
                if (IsAutoFuelCalRunning || SelectedWorkspaceTabIndex == 3)
                {
                    foreach (string? chName in new[]
                    {
                        AutoFuelRpmChannel,
                        AutoFuelLoadChannel,
                        AutoFuelErrorSourceChannel,
                        AutoFuelAfrChannelName,
                        AutoFuelO2Channel,
                        AutoFuelClosedLoopFlagChannel,
                        AutoFuelTargetRefChannel,
                        AutoFuelCurrentCalcChannel,
                        AutoFuelSecondaryYChannel,
                        AutoFuelMapFuelOutputChannel,
                        AutoFuelTpsFuelOutputChannel,
                        AutoFuelBaroRefChannel,
                        AutoFuelTargetLambdaSignalName,
                        AutoFuelFuelCutChannel,
                        AutoFuelTempChannel
                    })
                    {
                        if (!string.IsNullOrWhiteSpace(chName))
                            activePollNames.Add(chName.Trim());
                    }
                }
                if (IsKrkteSampling)
                {
                    foreach (string? chName in new[]
                    {
                        KrkteRpmChannel,
                        KrkteLoadChannel,
                        KrkteO2TrimChannel,
                        KrkteClosedLoopFlagChannel,
                        AutoFuelErrorSourceChannel,
                        AutoFuelAfrChannelName,
                        AutoFuelFuelCutChannel,
                        AutoFuelTempChannel
                    })
                    {
                        if (!string.IsNullOrWhiteSpace(chName))
                            activePollNames.Add(chName.Trim());
                    }
                }
                if (IsAutoSteadyDetecting || SelectedWorkspaceTabIndex == 4)
                {
                    foreach (string? chName in new[]
                    {
                        SteadyXChannel,
                        SteadyYChannel,
                        SteadyErrorChannel,
                        SteadyO2Channel,
                        SteadyClosedLoopFlagChannel,
                        SteadyTargetRefChannel,
                        SteadyCurrentCalcChannel,
                        SteadySecondaryYChannel,
                        SteadyMapFuelOutputChannel,
                        SteadyTpsFuelOutputChannel,
                        SteadyBaroRefChannel,
                        SteadyTargetLambdaSignal,
                        SteadyFuelCutChannel,
                        SteadyTempChannel
                    })
                    {
                        if (!string.IsNullOrWhiteSpace(chName))
                            activePollNames.Add(chName.Trim());
                    }
                }
                if (UseExternalAfrMode && !string.IsNullOrWhiteSpace(ExternalAfrChannelName))
                    activePollNames.Add(ExternalAfrChannelName);
                if (IsSamplingEnabled || SelectedWorkspaceTabIndex == 5)
                {
                    foreach (string? chName in new[] { EnableSamplingPointA ? SamplingPointVarA : null, EnableSamplingPointB ? SamplingPointVarB : null, EnableSamplingPointSpeed ? SamplingPointVarSpeed : null, "tmot" })
                    {
                        if (!string.IsNullOrWhiteSpace(chName))
                            activePollNames.Add(chName.Trim());
                    }
                    foreach (var cond in SamplingConditions)
                    {
                        if (cond.Enabled && !string.IsNullOrWhiteSpace(cond.VariableName))
                            activePollNames.Add(cond.VariableName.Trim());
                    }
                    foreach (string v in CurrentSamplingVariables)
                    {
                        if (!string.IsNullOrWhiteSpace(v))
                            activePollNames.Add(v.Trim());
                    }
                }
                if (SelectedWorkspaceTabIndex == 6 || IsRideRunningOrCountdown)
                {
                    if (!string.IsNullOrWhiteSpace(RideSpeedChannel))
                        activePollNames.Add(RideSpeedChannel.Trim());
                }
            }

            pollSignalCount = activePollNames.Count;
            double elapsedSec = _incaStopwatch.Elapsed.TotalSeconds;

            var comSw = Stopwatch.StartNew();
            var bg = await _incaTarget.RunOnStaAsync(() =>
            {
                if (!_incaTarget.ValidateBoundExperiment(out _))
                {
                    return (Valid: false, AliveFailed: false, AliveReason: string.Empty,
                            StoppedByInca: false, StatusUpdated: false,
                            Status: default((bool, bool, bool, string)),
                            IsWp: _incaTarget.IsWorkingPage,
                            Snapshot: new Dictionary<string, (double Val, long Ms)>());
                }

                bool statusUpdated = false;
                (bool, bool, bool, string) liveStatus = default;
                bool isWp = _incaTarget.IsWorkingPage;
                if (needStatusCheck)
                {
                    liveStatus = _incaTarget.GetIncaLiveStatus();
                    _incaTarget.CheckMemoryPageStatus(out _, out isWp, out _);
                    statusUpdated = true;
                }

                if (!shouldMonitor)
                {
                    return (Valid: true, AliveFailed: false, AliveReason: string.Empty,
                            StoppedByInca: false, StatusUpdated: statusUpdated,
                            Status: liveStatus, IsWp: isWp,
                            Snapshot: new Dictionary<string, (double Val, long Ms)>());
                }

                if (_autoPauseOnIncaStop && !_incaTarget.IsMeasuring)
                {
                    return (Valid: true, AliveFailed: false, AliveReason: string.Empty,
                            StoppedByInca: true, StatusUpdated: statusUpdated,
                            Status: liveStatus, IsWp: isWp,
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

                return (Valid: true, AliveFailed: false, AliveReason: string.Empty,
                        StoppedByInca: false, StatusUpdated: statusUpdated,
                        Status: liveStatus, IsWp: isWp, Snapshot: dict);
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
                UpdateMemoryPageBadge(connected: true, isWorkingPage: bg.IsWp);
            }
            else if (_incaRecordStartUtc.HasValue)
            {
                IncaRecordElapsedText = (DateTime.UtcNow - _incaRecordStartUtc.Value).ToString(@"hh\:mm\:ss");
            }

            if (!shouldMonitor)
                return;

            if (bg.StoppedByInca)
            {
                _incaTarget.IsMonitoring = false;
                UpdateRunStateBadgeFromStatus(bg.Status);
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
            double? TryReadChannel(string? name)
            {
                if (string.IsNullOrWhiteSpace(name)) return null;
                string key = name.Trim();
                if (rawSnapshot.TryGetValue(key, out var snapVal))
                    return snapVal.Val;
                var ch = DaqChannels.FirstOrDefault(c => string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase));
                return ch?.CurrentValue;
            }

            string afErrChannel = !string.IsNullOrWhiteSpace(AutoFuelErrorSourceChannel)
                ? AutoFuelErrorSourceChannel
                : AutoFuelAfrChannelName;
            double? afAlignTargetRef = AutoFuelSourceModeIndex == 2 ? TryReadChannel(AutoFuelTargetRefChannel) : null;
            double afSrcVal = AutoFuelSourceModeIndex == 2
                ? (TryReadChannel(AutoFuelCurrentCalcChannel) ?? 0.0)
                : (TryReadChannel(afErrChannel)
                    ?? (AutoFuelSourceModeIndex == 0
                        ? (AutoFuelWidebandUnitIndex == 0 ? _incaLiveState.lambda_ist * AutoFuelStoichAfr : _incaLiveState.lambda_ist)
                        : (AutoFuelO2CalcModeIndex == 1 ? 0.0 : 1.0)));
            double afRpm = TryReadChannel(AutoFuelRpmChannel) ?? _incaLiveState.nmot_w;
            double afLoad = TryReadChannel(AutoFuelLoadChannel) ?? _incaLiveState.rl_w;
            double? afSecY = TryReadChannel(AutoFuelSecondaryYChannel);
            double? afMapFuelOut = TryReadChannel(AutoFuelMapFuelOutputChannel);
            double? afTpsFuelOut = TryReadChannel(AutoFuelTpsFuelOutputChannel);
            double? afDualDiffPct = null;
            if (afMapFuelOut.HasValue && afTpsFuelOut.HasValue && Math.Abs(afMapFuelOut.Value) > 1e-6)
            {
                afDualDiffPct = Math.Round(((afTpsFuelOut.Value / afMapFuelOut.Value) - 1.0) * 100.0, 2);
                AutoFuelDualTableDiffDisplay = $"雙表差異: {afDualDiffPct.Value:+0.00;-0.00;0.00}% (開度 {afTpsFuelOut.Value:F3} / 負壓 {afMapFuelOut.Value:F3})";
                double lo = Math.Min(AutoFuelNegDeadbandPct, AutoFuelPosDeadbandPct);
                double hi = Math.Max(AutoFuelNegDeadbandPct, AutoFuelPosDeadbandPct);
                IsAutoFuelDualTableDiffExceeded = afDualDiffPct.Value < lo || afDualDiffPct.Value > hi;
            }
            else
            {
                AutoFuelDualTableDiffDisplay = string.Empty;
                IsAutoFuelDualTableDiffExceeded = false;
            }

            double? afFuelCutVal = TryReadChannel(AutoFuelFuelCutChannel);
            bool? afFuelCut = afFuelCutVal.HasValue ? (afFuelCutVal.Value != 0.0) : (bool?)null;
            double? afTempC = TryReadChannel(AutoFuelTempChannel);
            bool afIsHybrid = AutoFuelSourceModeIndex == 3;
            bool? afClosedLoop = null;
            string clFlagName = afIsHybrid
                ? AutoFuelClosedLoopFlagChannel
                : (AutoFuelSourceModeIndex == 1 ? KrkteClosedLoopFlagChannel : string.Empty);
            if (!string.IsNullOrWhiteSpace(clFlagName))
            {
                double? clv = TryReadChannel(clFlagName);
                if (clv.HasValue) afClosedLoop = clv.Value != 0.0;
            }
            double? afHybridO2Val = afIsHybrid ? TryReadChannel(AutoFuelO2Channel) : null;
            double? afLiveTargetLambda = (AutoFuelSourceModeIndex == 0 || afIsHybrid) && AutoFuelTargetLambdaModeIndex == 0
                ? TryReadChannel(AutoFuelTargetLambdaSignalName)
                : null;

            bool needGridRefresh = AutoCalibrator.Step(afRpm, afLoad, afSrcVal, afLiveTargetLambda, afClosedLoop, afFuelCut, afTempC, _target, out string? updatedMap, DaqChannels, afAlignTargetRef, afHybridO2Val);
            AutoFuelStatusBanner = AutoCalibrator.StatusBanner;
            AutoFuelActiveSourceText = afIsHybrid
                ? (afClosedLoop.HasValue ? (afClosedLoop.Value ? "目前使用：O2 閉迴路" : "目前使用：外部 AFR") : "⚠️ 請填寫並讀取閉迴路旗標變數")
                : string.Empty;
            bool afUsedO2 = AutoCalibrator.LastEffectiveSourceTag == "O2";
            AutoFuelLiveReadout = afUsedO2
                ? $"[O2] O2 基準: {AutoFuelO2TargetRef:F3} | 實測 O2: {(afHybridO2Val ?? afSrcVal):F3} | 誤差: {AutoCalibrator.CurrentErrorPct:+0.00;-0.00;0.00}%"
                : AutoFuelSourceModeIndex == 2
                    ? $"[目標對齊] 目標基準: {(afAlignTargetRef ?? 0.0):F4} | 目前計算: {afSrcVal:F4} | 誤差: {AutoCalibrator.CurrentErrorPct:+0.00;-0.00;0.00}%"
                    : AutoFuelWidebandUnitIndex == 1
                        ? $"[AFR/λ] 目標 λ: {AutoCalibrator.CurrentTargetAfr:F3} | 實測 λ: {afSrcVal:F3} | 誤差: {AutoCalibrator.CurrentErrorPct:+0.00;-0.00;0.00}%"
                        : $"[AFR] 目標 AFR: {AutoCalibrator.CurrentTargetAfr:F2} | 實測 AFR: {afSrcVal:F2} | 誤差: {AutoCalibrator.CurrentErrorPct:+0.00;-0.00;0.00}%";

            if (needGridRefresh)
            {
                double? afBaroVal = TryReadChannel(AutoFuelBaroRefChannel);
                double? afAfrOrLamVal = AutoFuelSourceModeIndex != 1
                    ? TryReadChannel(afErrChannel)
                    : null;
                double? afO2CorrVal = !string.IsNullOrWhiteSpace(AutoFuelO2Channel)
                    ? TryReadChannel(AutoFuelO2Channel)
                    : (AutoFuelSourceModeIndex == 1 ? TryReadChannel(afErrChannel) : null);
                double? afTargetLamVal = null;
                if (AutoFuelTargetLambdaModeIndex == 0 && !string.IsNullOrWhiteSpace(AutoFuelTargetLambdaSignalName))
                {
                    afTargetLamVal = TryReadChannel(AutoFuelTargetLambdaSignalName);
                }
                else if (AutoFuelTargetLambdaModeIndex == 1 && !string.IsNullOrWhiteSpace(AutoFuelLambdaMapName))
                {
                    var lamMeta = _target.GetParameterMetadata(AutoFuelLambdaMapName.Trim());
                    if (lamMeta != null)
                        afTargetLamVal = lamMeta.Lookup2D(afRpm, afLoad);
                }
                else if (!string.IsNullOrWhiteSpace(AutoFuelTargetLambdaSignalName))
                {
                    afTargetLamVal = TryReadChannel(AutoFuelTargetLambdaSignalName);
                }

                var afMeta = _target.GetParameterMetadata(AutoFuelTargetMapName.Trim());
                IReadOnlyList<BilinearNeighbor> afNeighbors = (afMeta != null && afMeta.AxisX.Length > 0 && afMeta.AxisY.Length > 0)
                    ? BilinearLeastSquaresCalibrator.ComputeBilinearNeighbors(afMeta.AxisX, afMeta.AxisY, afRpm, afLoad)
                    : Array.Empty<BilinearNeighbor>();
                var afRec = new SteadyPointRecord
                {
                    ErrorSourceTag = AutoCalibrator.LastEffectiveSourceTag,
                    Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                    X = Math.Round(afRpm, 2),
                    Y = Math.Round(afLoad, 2),
                    SecondaryY = afSecY.HasValue ? Math.Round(afSecY.Value, 2) : null,
                    MeasuredValue = Math.Round(AutoCalibrator.CurrentMeasuredAfr, 3),
                    TargetValue = Math.Round(AutoCalibrator.CurrentTargetAfr, 3),
                    ErrorPct = Math.Round(AutoCalibrator.CurrentErrorPct, 2),
                    AfrOrLambdaValue = afAfrOrLamVal.HasValue ? Math.Round(afAfrOrLamVal.Value, 3) : null,
                    TargetLambdaValue = afTargetLamVal.HasValue ? Math.Round(afTargetLamVal.Value, 3) : null,
                    O2CorrectionValue = afO2CorrVal.HasValue ? Math.Round(afO2CorrVal.Value, 4) : null,
                    BaroPressureValue = afBaroVal.HasValue ? Math.Round(afBaroVal.Value, 2) : null,
                    MapFuelOutput = afMapFuelOut.HasValue ? Math.Round(afMapFuelOut.Value, 4) : null,
                    TpsFuelOutput = afTpsFuelOut.HasValue ? Math.Round(afTpsFuelOut.Value, 4) : null,
                    DualTableDiffPct = afDualDiffPct,
                    CoolantTemp = afTempC.HasValue ? Math.Round(afTempC.Value, 1) : null,
                    ActionNote = AutoCalibrator.LastStepActionNote,
                    Neighbors = afNeighbors
                };
                afRec.UpdateTargetBandStatus(AutoFuelNegDeadbandPct, AutoFuelPosDeadbandPct);
                afRec.UpdateDualTableDiffStatus(AutoFuelNegDeadbandPct, AutoFuelPosDeadbandPct);
                AutoFuelRecords.Insert(0, afRec);
                if (afNeighbors.Count > 0)
                    SteadyCalibrator.Records.Insert(0, afRec);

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
                KrkteAdvisor.O2Mode = KrkteO2CalcModeIndex == 1 ? O2CalcMode.Percentage : O2CalcMode.Ratio;
                KrkteAdvisor.TargetAfr = KrkteTargetAfr;
                KrkteAdvisor.TargetO2Trim = KrkteTargetO2Trim;
                KrkteAdvisor.HoldTimeSec = KrkteHoldTimeSec;

                double kRpm = TryReadChannel(KrkteRpmChannel) ?? afRpm;
                double kLoad = TryReadChannel(KrkteLoadChannel) ?? afLoad;
                double kSrcVal = KrkteModeIndex == 0
                    ? afSrcVal
                    : (TryReadChannel(KrkteO2TrimChannel) ?? (KrkteO2CalcModeIndex == 1 ? 0.0 : 1.0));
                double? kClVal = TryReadChannel(KrkteClosedLoopFlagChannel);
                bool? kClosedLoop = kClVal.HasValue ? kClVal.Value != 0.0 : null;

                bool hasNewPoint = KrkteAdvisor.Tick(kRpm, kLoad, kSrcVal, kClosedLoop, afFuelCut, afTempC, CurrentKrkteValue, IsKrkteNonScalar, 0.2);
                KrkteAdvisorStatus = KrkteAdvisor.StatusText;
                if (hasNewPoint)
                {
                    SuggestedKrkteDisplay = KrkteAdvisor.LatestSuggestedDisplay;
                    AverageKrkteDisplay = IsKrkteNonScalar
                        ? $"×{KrkteAdvisor.AverageSuggestedKrkte:F4}"
                        : KrkteAdvisor.AverageSuggestedKrkte.ToString("F6", CultureInfo.InvariantCulture);
                }
            }

            if (IsAutoSteadyDetecting || SelectedWorkspaceTabIndex == 4)
            {
                ProcessSteadyCalibratorTick(TryReadChannel);
            }

            if (IsSamplingEnabled || SelectedWorkspaceTabIndex == 5)
            {
                ProcessSteadySamplingTick(TryReadChannel);
            }

            if (SelectedWorkspaceTabIndex == 6 || IsRideRunningOrCountdown)
            {
                double? liveSpd = TryReadChannel(RideSpeedChannel);
                if (liveSpd.HasValue)
                    UpdateRideLiveSpeed(liveSpd.Value);
            }

            var snap = SimulationSnapshot.FromState(_incaLiveState);
            ApplySnapshotToUi(snap);
            if (IsScopeChartEnabled)
                RaiseChartPointReceived(snap);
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

    public async Task RunAutoDiagnosticAsync(int durationSeconds)
    {
        IncaPerfTraceLogger.ResetForDiagnosticRun();
        try
        {
            await ConnectIncaExperimentInternalAsync(forceRefresh: false);
            if (!IsIncaConnected || !_incaTarget.IsConnected)
                return;

            var validSet = new HashSet<string>(_allA2lMeasurements.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);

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
            Console.WriteLine($"[AutoDiag] ActiveLabels={activeLabelCount}, Cold-start monitoring {activePicked.Count} signals for {durationSeconds}s.");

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

    public override void Dispose()
    {
        _ridePriorityPollTimer?.Stop();
        StopRideTimer();
        _incaPollTimer.Stop();
        _incaTarget.Dispose();
    }
}
