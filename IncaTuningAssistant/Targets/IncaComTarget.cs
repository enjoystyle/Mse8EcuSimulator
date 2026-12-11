using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Mse8EcuSimulator.Helpers;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Parsers;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.Targets;

/// <summary>
/// ETAS INCA 7.2.4 COM-API 標定與量測目標 (x86 STA Late-Binding)。
/// 透過 ProgID "Inca.Inca" 連接開啟中的 Experiment，無需在開發機安裝 Interop.Inca.dll 即可編譯。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class IncaComTarget : IIncaRecorderTarget, IDisposable
{
    private readonly CalibrationData _localMirror;
    private readonly Dictionary<string, dynamic> _calElementCache = new(StringComparer.OrdinalIgnoreCase);
    private sealed class CachedMeasureHandle
    {
        public required object DataItemCom { get; init; }
        public required string AcquisitionRate { get; init; }
        public required string PhysType { get; init; }
        public required bool IsEngineSyncRaster { get; init; }
        public bool UseImplValue { get; set; }
    }

    private readonly Dictionary<string, dynamic?> _measElementCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedMeasureHandle> _measDataItemCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeMeasureLabels = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastActiveLabelsRefreshUtc = DateTime.MinValue;
    private double _lastKnownRpm;
    private readonly Dictionary<string, string> _cleanNameToIncaFullName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _calCleanNameToFullName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _missingElements = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inactiveElements = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _failCount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _slowSkipCounter = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _slowBackoffLevel = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _consecutiveSlowCount = new(StringComparer.OrdinalIgnoreCase);
    private bool _slowProbedThisRound;

    private readonly StaThreadDispatcher _sta = new();
    private dynamic? _inca;
    private dynamic? _experiment;

    public Task<T> RunOnStaAsync<T>(Func<T> func) => _sta.RunAsync(func);
    private dynamic? _expEnvironment;
    private string _boundExperimentName = string.Empty;
    private int _consecutiveValidateFails;

    public event Action<string>? ExperimentDetached;

    public string TargetName => IsConnected ? $"INCA Online ({ExperimentName})" : "INCA Online (未連線)";
    public bool IsConnected { get; private set; }
    public bool IsWorkingPage { get; private set; } = true;
    public bool IsMeasuring { get; private set; }
    public bool IsMonitoring { get; set; }
    public bool IsIncaRecording { get; private set; }
    public string LastReadError { get; private set; } = string.Empty;

    public string ExperimentName { get; private set; } = string.Empty;
    public string WorkspaceName { get; private set; } = string.Empty;
    public List<string> DeviceNames { get; } = new();

    /// <summary>
    /// INCA 7.2.4 COM-API 的 2D Map 陣列排列為 [X, Y]，與 DCM/DataGrid 的 [Y, X] 相反，預設啟用轉置。
    /// </summary>
    public bool TransposeMap2D { get; set; } = true;

    public event EventHandler<string>? ParameterChanged;

    public IncaComTarget(CalibrationData localMirror)
    {
        _localMirror = localMirror ?? throw new ArgumentNullException(nameof(localMirror));
    }

    // =========================================================================
    // 1. 連線至開啟中的 INCA 7.2.4 Experiment 與列舉裝置
    // =========================================================================
    public string Connect()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(Connect);

        Disconnect();

        Type? incaType = Type.GetTypeFromProgID("Inca.Inca");
        if (incaType == null)
            throw new InvalidOperationException(
                "找不到 ETAS INCA COM 元件 (ProgID: Inca.Inca)。\n請確認此電腦已安裝 32-bit INCA 7.2.4，且本程式以 x86 編譯。");

        try
        {
            _inca = Activator.CreateInstance(incaType)
                ?? throw new InvalidOperationException("無法建立 Inca.Inca COM 執行個體。");

            _experiment = _inca.GetOpenedExperiment();
            if (_experiment == null)
            {
                Disconnect();
                throw new InvalidOperationException(
                    "已連接 INCA，但目前未開啟任何 Experiment。\n請先在 INCA 開啟實車實驗環境 (Experiment) 後再重新連線。");
            }

            try
            {
                _expEnvironment = _inca.GetOpenedExperimentEnvironment();
                ExperimentName = Convert.ToString(_experiment.GetName()) ?? "Unknown Experiment";
                _boundExperimentName = ExperimentName;
            }
            catch
            {
                ExperimentName = "Opened Experiment";
                try { _boundExperimentName = Convert.ToString(_experiment.GetName()) ?? string.Empty; } catch { _boundExperimentName = string.Empty; }
            }

            try
            {
                dynamic? db = _inca.GetCurrentDataBase();
                WorkspaceName = db != null ? (Convert.ToString(db.GetName()) ?? "") : "";
            }
            catch
            {
                WorkspaceName = string.Empty;
            }

            // 列舉當前 Experiment 內的所有 ECU / 量測裝置
            DeviceNames.Clear();
            try
            {
                dynamic? devices = _experiment.GetAllDevices();
                if (devices is Array devArr)
                {
                    foreach (dynamic dev in devArr)
                    {
                        string? devName = Convert.ToString(dev.GetName());
                        if (!string.IsNullOrWhiteSpace(devName))
                            DeviceNames.Add(devName);
                    }
                }
            }
            catch
            {
                // 部分 INCA 版本或空實驗無裝置清單時略過
            }

            IsConnected = true;
            IsMeasuring = IsMeasurementRunning();
            _missingElements.Clear();
            RefreshActiveMeasureLabels();
            string devSummary = DeviceNames.Count > 0 ? string.Join(", ", DeviceNames) : "未偵測到裝置";
            return $"已連線 INCA Experiment: {ExperimentName} | Devices: {devSummary}";
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    public void MarkChannelAsMissing(string name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            _missingElements.Add(name.Trim());
    }

    public bool IsChannelMissing(string name) => _missingElements.Contains(name.Trim());

    /// <summary>
    /// 呼叫 INCA 官方 API IncaOnlineExperiment.GetAllActiveMeasureLabels() (~27ms)，
    /// 一次取得所有已於 INCA Measure Window / Recorder 啟用採樣的變數清單，
    /// 徹底避免對 NotInUse 變數呼叫 GetDoublePhysValue() 觸發 2.1 秒 Error #54 阻塞。
    /// </summary>
    public int RefreshActiveMeasureLabels()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(RefreshActiveMeasureLabels);

        _lastActiveLabelsRefreshUtc = DateTime.UtcNow;
        if (!IsConnected || _experiment is not { } exp)
            return 0;

        try
        {
            object? labelsObj = exp.GetAllActiveMeasureLabels();
            if (labelsObj is Array arr)
            {
                _activeMeasureLabels.Clear();
                foreach (object? item in arr)
                {
                    string s = Convert.ToString(item) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(s)) continue;
                    _activeMeasureLabels.Add(s);
                    int idx = s.IndexOf('\\');
                    if (idx > 0)
                        _activeMeasureLabels.Add(s[..idx].Trim());
                }
                return _activeMeasureLabels.Count;
            }
        }
        catch { }
        return _activeMeasureLabels.Count;
    }

    public bool IsLabelActiveInInca(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (_activeMeasureLabels.Count == 0) return true;
        return _activeMeasureLabels.Contains(name.Trim());
    }

    public void ResumeMonitoringCaches()
    {
        _failCount.Clear();
        _slowSkipCounter.Clear();
        _slowBackoffLevel.Clear();
        _consecutiveSlowCount.Clear();
        _slowProbedThisRound = false;
        LastReadError = string.Empty;
        _validateTickCounter = 0;
    }

    public void UnquarantineChannel(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        string key = name.Trim();
        _inactiveElements.Remove(key);
        _missingElements.Remove(key);
        _slowSkipCounter.Remove(key);
        _slowBackoffLevel.Remove(key);
        _consecutiveSlowCount.Remove(key);
    }

    private void ReleaseMeasureDataItemCache()
    {
        foreach (var h in _measDataItemCache.Values)
            SafeReleaseCom(h.DataItemCom);
        _measDataItemCache.Clear();
    }

    public void ResetElementCaches()
    {
        ReleaseMeasureDataItemCache();
        foreach (var item in _measElementCache.Values)
            SafeReleaseCom(item);
        _measElementCache.Clear();
        _activeMeasureLabels.Clear();
        _lastActiveLabelsRefreshUtc = DateTime.MinValue;
        _missingElements.Clear();
        _inactiveElements.Clear();
        _failCount.Clear();
        _slowSkipCounter.Clear();
        _slowBackoffLevel.Clear();
        _consecutiveSlowCount.Clear();
        _slowProbedThisRound = false;
        LastReadError = string.Empty;
    }

    /// <summary>偵測 INCA 硬體連線 (ECU)、量測與錄影狀態。</summary>
    public (bool IsEcuConnected, bool IsMeasuring, bool IsRecording, string StatusSummary) GetIncaLiveStatus()
    {
        if (!IsConnected || _experiment is not { } exp)
            return (false, false, false, "INCA 未連線");

        // 若目前正在高速監控且已成功快取量測元件，直接沿用 ValidateBoundExperiment 的 IsMeasuring 並僅補查 IsRecording()
        if (IsMonitoring && _measElementCache.Count > 0)
        {
            bool recNow = false;
            try { recNow = Convert.ToBoolean(exp.IsRecording()); }
            catch
            {
                dynamic? recFast = null;
                try
                {
                    recFast = exp.GetRecorder();
                    if (recFast != null) recNow = Convert.ToBoolean(recFast.IsRecording());
                }
                catch { }
                finally { SafeReleaseCom(recFast); }
            }
            IsIncaRecording = recNow;
            return (true, IsMeasuring, recNow, "XCP-1 已連線");
        }

        bool ecuConnected = false;
        bool isMeasuring = false;
        bool isRecording = false;
        string ecuDetail = "ECU 未連線";

        try { isMeasuring = Convert.ToBoolean(exp.IsMeasurementRunning()); } catch { }
        try { isRecording = Convert.ToBoolean(exp.IsRecording()); } catch { }
        if (!isRecording)
        {
            dynamic? recorder = null;
            try
            {
                recorder = exp.GetRecorder();
                if (recorder != null)
                    isRecording = Convert.ToBoolean(recorder.IsRecording());
            }
            catch { }
            finally { SafeReleaseCom(recorder); }
        }
        IsIncaRecording = isRecording;

        if (IsMonitoring && isMeasuring && _measElementCache.Count > 0)
        {
            ecuConnected = true;
            ecuDetail = "XCP-1 已連線";
        }
        else
        {
            dynamic? devices = null;
            try
            {
                devices = exp.GetAllDevices();
                if (devices is Array devArr)
                {
                    foreach (object? item in devArr)
                    {
                        if (item == null) continue;
                        dynamic dev = item;
                        try
                        {
                            string dName = "";
                            try { dName = Convert.ToString(dev.GetName()) ?? ""; } catch { }
                            if (dName.Equals("CalcDev", StringComparison.OrdinalIgnoreCase)) continue;

                            // 1. 檢查裝置是否已開啟/連線 (INCA 7.x 裝置物件支援 IsOpen / GetActivePage / GetCurrentPage)
                            bool devOnline = false;
                            try { devOnline = Convert.ToBoolean(dev.IsOpen()); } catch { }
                            if (!devOnline)
                            {
                                object? curPage = null;
                                try { curPage = dev.GetCurrentPage(); devOnline = curPage != null; } catch { }
                                finally { SafeReleaseCom(curPage); }
                            }
                            if (!devOnline)
                            {
                                object? actPage = null;
                                try { actPage = dev.GetActivePage(); devOnline = actPage != null; } catch { }
                                finally { SafeReleaseCom(actPage); }
                            }
                            if (!devOnline)
                            {
                                try { devOnline = Convert.ToBoolean(dev.IsHardwareInitialized()); } catch { }
                            }
                            if (!devOnline && _calElementCache.Count > 0)
                            {
                                devOnline = true;
                            }

                            if (devOnline || isMeasuring)
                            {
                                ecuConnected = true;
                                ecuDetail = string.IsNullOrEmpty(dName) ? "XCP-1 已連線" : $"{dName} 已連線";
                                break;
                            }
                        }
                        finally
                        {
                            SafeReleaseCom(item);
                        }
                    }
                }
            }
            catch { }
            finally { SafeReleaseCom(devices); }
        }

        // 保底判定：只要 INCA 已經在量測運行中，或已成功快取過量測/標定元素，代表硬體已就緒
        if (!ecuConnected && (isMeasuring || _measElementCache.Count > 0))
        {
            ecuConnected = true;
            ecuDetail = "XCP-1 已連線";
        }
        else if (!ecuConnected && _calElementCache.Count > 0)
        {
            object? testVal = null;
            try
            {
                foreach (var cal in _calElementCache.Values)
                {
                    testVal = cal.GetValue();
                    if (testVal != null)
                    {
                        ecuConnected = true;
                        ecuDetail = "XCP-1 已連線";
                        break;
                    }
                }
            }
            catch { }
            finally { SafeReleaseCom(testVal); }
        }

        string mTag = isMeasuring ? "量測中" : "停止";
        string rTag = isRecording ? "🔴錄影中" : "待機";
        return (ecuConnected, isMeasuring, isRecording, $"ECU: {ecuDetail} | 量測: {mTag} | 錄製: {rTag}");
    }

    /// <summary>由本程式直接觸發 INCA 初始化並連線至 ECU (等同 INCA 的 Hardware Init)。</summary>
    public bool TryInitializeIncaHardware(out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryInitializeIncaHardware(out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        try
        {
            exp.InitializeHardware();
            message = "已通知 INCA 完成硬體初始化 (ECU 已連線)。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"INCA 連線 ECU 失敗（請確認車輛電門已開且 ES582 接線正常）：{ex.Message}";
            return false;
        }
    }

    /// <summary>檢查 WorkbaseDevice (如 XCP:1) 的 Host Dataset 與 ECU Checksum 是否一致，以及目前是否位於 Working Page。</summary>
    public bool CheckMemoryPageStatus(out bool dataConform, out bool isWorkPage, out string detail)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = CheckMemoryPageStatus(out bool dc, out bool wp, out string dt);
                return (ok, dc, wp, dt);
            });
            dataConform = r.dc;
            isWorkPage = r.wp;
            detail = r.dt;
            return r.ok;
        }

        dataConform = true;
        isWorkPage = true;
        detail = string.Empty;
        if (!IsConnected || _experiment is not { } exp) return false;

        dynamic? devices = null;
        try
        {
            devices = exp.GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (object? item in devArr)
                {
                    if (item == null) continue;
                    dynamic dev = item;
                    try
                    {
                        string dName = Convert.ToString(dev.GetName()) ?? "";
                        if (!dName.Contains("XCP", StringComparison.OrdinalIgnoreCase) &&
                            !dName.Contains("ETK", StringComparison.OrdinalIgnoreCase))
                            continue;

                        try { dataConform = Convert.ToBoolean(dev.CheckDataPagesConform()); } catch { }
                        try { isWorkPage = Convert.ToBoolean(dev.IsTargetOnWorkPage()); } catch { }
                        IsWorkingPage = isWorkPage;
                        detail = $"{dName} | Page: {(isWorkPage ? "Working Page" : "Reference Page")} | Checksum: {(dataConform ? "一致" : "不一致")}";
                        return true;
                    }
                    catch { }
                    finally { SafeReleaseCom(item); }
                }
            }
        }
        catch { }
        finally { SafeReleaseCom(devices); }

        return false;
    }

    /// <summary>自動處理 INCA Memory Pages 不一致：DownloadWorkPage (Host -> ECU) 或 UploadWorkbase (ECU -> Host)。</summary>
    public bool TrySyncMemoryPage(bool downloadToEcu, out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TrySyncMemoryPage(downloadToEcu, out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        dynamic? devices = null;
        try
        {
            devices = exp.GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (object? item in devArr)
                {
                    if (item == null) continue;
                    dynamic dev = item;
                    try
                    {
                        string dName = Convert.ToString(dev.GetName()) ?? "";
                        if (!dName.Contains("XCP", StringComparison.OrdinalIgnoreCase) &&
                            !dName.Contains("ETK", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (downloadToEcu)
                        {
                            try { dev.DownloadWorkPage(); }
                            catch { dev.DownloadWorkbase(); }
                            try { dev.SwitchToWorkingPage(); } catch { }
                            message = $"已將本機 Working Page 下載至 {dName} ECU 並切換為 Working Page。";
                        }
                        else
                        {
                            dev.UploadWorkbase();
                            try { dev.SwitchToWorkingPage(); } catch { }
                            message = $"已從 {dName} ECU 上傳實車數值至本機工作頁。";
                        }
                        return true;
                    }
                    finally { SafeReleaseCom(item); }
                }
            }

            message = "找不到可同步 Memory Page 的 XCP/ETK 裝置。";
            return false;
        }
        catch (Exception ex)
        {
            message = $"同步 Memory Page 失敗：{ex.Message}";
            return false;
        }
        finally { SafeReleaseCom(devices); }
    }

    /// <summary>在 Working Page (WP) 與 Reference Page (RP) 之間直接切換。</summary>
    public bool TrySwitchMemoryPage(bool toWorkingPage, out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TrySwitchMemoryPage(toWorkingPage, out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        dynamic? devices = null;
        try
        {
            devices = exp.GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (object? item in devArr)
                {
                    if (item == null) continue;
                    dynamic dev = item;
                    try
                    {
                        string dName = Convert.ToString(dev.GetName()) ?? "";
                        if (!dName.Contains("XCP", StringComparison.OrdinalIgnoreCase) &&
                            !dName.Contains("ETK", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (toWorkingPage)
                        {
                            try { dev.SwitchToWorkingPage(); }
                            catch { dev.SetWorkingPage(); }
                        }
                        else
                        {
                            try { dev.SwitchToReferencePage(); }
                            catch { dev.SetReferencePage(); }
                        }

                        bool actualWp = toWorkingPage;
                        for (int retry = 0; retry < 5; retry++)
                        {
                            try { actualWp = Convert.ToBoolean(dev.IsTargetOnWorkPage()); } catch { break; }
                            if (actualWp == toWorkingPage) break;
                            System.Threading.Thread.Sleep(50);
                        }
                        IsWorkingPage = actualWp;

                        message = actualWp
                            ? $"✅ {dName} 已切換至 Working Page (WP，允許寫入)"
                            : $"🔒 {dName} 已切換至 Reference Page (RP，唯讀鎖定)";
                        return true;
                    }
                    finally { SafeReleaseCom(item); }
                }
            }

            message = "找不到可切換 Memory Page 的 XCP/ETK 裝置。";
            return false;
        }
        catch (Exception ex)
        {
            message = $"切換 Memory Page 失敗：{ex.Message}";
            return false;
        }
        finally { SafeReleaseCom(devices); }
    }

    public void Disconnect()
    {
        if (!_sta.IsOnStaThread)
        {
            _sta.Invoke(Disconnect);
            return;
        }

        IsConnected = false;
        IsWorkingPage = true;
        IsMeasuring = false;
        IsMonitoring = false;
        IsIncaRecording = false;
        ExperimentName = string.Empty;
        WorkspaceName = string.Empty;
        DeviceNames.Clear();

        foreach (var item in _calElementCache.Values)
            SafeReleaseCom(item);
        _calElementCache.Clear();

        ReleaseMeasureDataItemCache();
        foreach (var item in _measElementCache.Values)
            SafeReleaseCom(item);
        _measElementCache.Clear();
        _activeMeasureLabels.Clear();
        _lastActiveLabelsRefreshUtc = DateTime.MinValue;

        SafeReleaseCom(_expEnvironment);
        SafeReleaseCom(_experiment);
        SafeReleaseCom(_inca);

        _expEnvironment = null;
        _experiment = null;
        _inca = null;
        _boundExperimentName = string.Empty;
    }

    private int _validateTickCounter;

    /// <summary>檢查原本綁定的 Experiment 是否仍開啟且有效；若使用者在 INCA 切換了其他 Experiment 或關閉，立即安全釋放。</summary>
    public bool ValidateBoundExperiment(out string reason)
    {
        reason = string.Empty;
        if (!IsConnected || _experiment is null)
            return false;

        object? activeExpObj = null;
        try
        {
            // 1. 每輪先透過 Application.GetOpenedExperiment() 確認前景 Experiment 未關閉也未切換，避免後續誤觸已失效的 _experiment 造成卡死
            if (_inca is not null)
            {
                dynamic incaApp = _inca;
                activeExpObj = incaApp.GetOpenedExperiment();
                if (activeExpObj == null)
                {
                    reason = "INCA 端已關閉 Experiment，已自動安全斷開連線。";
                    ForceDisconnectSilently();
                    ExperimentDetached?.Invoke(reason);
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(_boundExperimentName))
                {
                    string? currentName = null;
                    try { currentName = Convert.ToString(((dynamic)activeExpObj).GetName()); } catch { }
                    if (!string.IsNullOrWhiteSpace(currentName) &&
                        !string.Equals(currentName, _boundExperimentName, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = $"偵測到 INCA 切換為「{currentName}」，原綁定（{_boundExperimentName}）已自動安全斷開，請重新按「🔌 連線 INCA」。";
                        ForceDisconnectSilently();
                        ExperimentDetached?.Invoke(reason);
                        return false;
                    }
                }
            }

            // 2. 高速監控期間每 5 輪 (~0.5 秒) 探測一次 IsMeasurementRunning()，省下 80% 輪詢的額外跨行程 COM 往返
            if (!IsMonitoring || !IsMeasuring || _measDataItemCache.Count == 0 || ++_validateTickCounter % 5 == 1)
            {
                dynamic boundExp = _experiment;
                IsMeasuring = Convert.ToBoolean(boundExp.IsMeasurementRunning());
            }

            _consecutiveValidateFails = 0;
            return true;
        }
        catch (Exception ex)
        {
            // 若 INCA 正在切換 Experiment 或顯示模態對話框 (RPC_E_CALL_REJECTED / RETRYLATER)，連續 2 次即安全斷開避免卡死
            int hr = ex.HResult;
            bool isBusyRetry = hr == unchecked((int)0x80010001) || hr == unchecked((int)0x8001010A);
            _consecutiveValidateFails++;
            if (!isBusyRetry || _consecutiveValidateFails >= 2)
            {
                reason = $"INCA 端 Experiment 狀態變更或忙碌中（0x{ex.HResult:X8}），已自動安全斷開避免卡死。";
                ForceDisconnectSilently();
                ExperimentDetached?.Invoke(reason);
            }
            return false;
        }
        finally
        {
            SafeReleaseCom(activeExpObj);
        }
    }

    private void ForceDisconnectSilently()
    {
        IsMonitoring = false;
        IsConnected = false;
        IsWorkingPage = true;
        IsMeasuring = false;
        IsIncaRecording = false;
        ExperimentName = string.Empty;
        _boundExperimentName = string.Empty;
        _consecutiveValidateFails = 0;

        ResetElementCaches();
        _cleanNameToIncaFullName.Clear();

        foreach (var item in _calElementCache.Values)
            SafeReleaseCom(item);
        _calElementCache.Clear();

        SafeReleaseCom(_expEnvironment);
        SafeReleaseCom(_experiment);
        _expEnvironment = null;
        _experiment = null;
    }

    // =========================================================================
    // 2. ICalibrationTarget 標定讀寫實作 (對應 INCA 7.2.4 CalibrationDataItem)
    // =========================================================================
    public double ReadScalar(string name)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => ReadScalar(name));

        EnsureConnected();
        dynamic elem = GetCalibrationElement(name);
        dynamic calObj = elem.GetValue();
        try
        {
            object raw = ExtractRawValue(calObj);
            double val = Convert.ToDouble(raw);
            SyncLocalScalar(name, val);
            return val;
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    public void WriteScalar(string name, double value)
    {
        if (!_sta.IsOnStaThread)
        {
            _sta.Invoke(() => WriteScalar(name, value));
            return;
        }

        EnsureConnected();
        dynamic elem = GetCalibrationElement(name);
        dynamic calObj = elem.GetValue();
        try
        {
            WriteRawValue(elem, calObj, value);
            SyncLocalScalar(name, value);
            ParameterChanged?.Invoke(this, name);
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    public double[] ReadCurve1D(string name)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => ReadCurve1D(name));

        EnsureConnected();
        dynamic elem = GetCalibrationElement(name);
        dynamic calObj = elem.GetValue();
        try
        {
            object raw = ExtractRawValue(calObj);
            double[] result = ConvertTo1DArray(raw);
            SyncLocalCurve1D(name, result);
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{ex.Message}\n\n[calObj 方法]: {DumpComMethods((object)calObj)}", ex);
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    public void WriteCurve1D(string name, double[] values)
    {
        if (!_sta.IsOnStaThread)
        {
            _sta.Invoke(() => WriteCurve1D(name, values));
            return;
        }

        EnsureConnected();
        dynamic elem = GetCalibrationElement(name);
        dynamic calObj = elem.GetValue();
        try
        {
            WriteRawValue(elem, calObj, values);
            SyncLocalCurve1D(name, values);
            ParameterChanged?.Invoke(this, name);
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    public double[,] ReadMap2D(string name)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => ReadMap2D(name));

        EnsureConnected();
        dynamic elem = GetCalibrationElement(name);
        dynamic calObj = elem.GetValue();
        try
        {
            object raw = ExtractRawValue(calObj);
            double[,] result = ConvertTo2DArray(raw, TransposeMap2D);
            SyncLocalMap2D(name, result);
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{ex.Message}\n\n[calObj 方法]: {DumpComMethods((object)calObj)}", ex);
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    public void WriteMap2D(string name, double[,] values)
    {
        if (!_sta.IsOnStaThread)
        {
            _sta.Invoke(() => WriteMap2D(name, values));
            return;
        }

        EnsureConnected();
        dynamic elem = GetCalibrationElement(name);
        dynamic calObj = elem.GetValue();
        try
        {
            double[,] toWrite = TransposeMap2D ? Transpose(values) : values;
            WriteRawValue(elem, calObj, toWrite);
            SyncLocalMap2D(name, values);
            ParameterChanged?.Invoke(this, name);
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    /// <summary>依據 INCA 7.2.4 官方 Tool-API 階層讀取真實 X/Y 軸物理座標 (支援 STD_AXIS / COM_AXIS / FIX_AXIS / RESCALE / CURVE_AXIS)。</summary>
    private static double[] ResolveMapAxisCoordinates(dynamic calElement, dynamic valObj, bool isXAxis, int expectedSize, double[]? fallbackLocalAxis)
    {
        if (expectedSize <= 0) return Array.Empty<double>();

        // 1. INCA 7.2.4 標準 2D MAP：CalibrationTwoDTableData.GetXDistribution() / GetYDistribution() -> DistributionData.GetDoublePhysValue()
        dynamic? distObj = null;
        try
        {
            distObj = isXAxis ? valObj.GetXDistribution() : valObj.GetYDistribution();
            double[] arr = ExtractAxisDoubles(distObj, expectedSize);
            if (arr.Length == expectedSize)
                return arr;
        }
        catch { }
        finally { SafeReleaseCom(distObj); }

        // 2. INCA 7.2.4 Rescale / CurveAxis 2D MAP：GetCalculatedXDistribution() / GetCalculatedYDistribution()
        dynamic? calcDistObj = null;
        try
        {
            calcDistObj = isXAxis ? valObj.GetCalculatedXDistribution() : valObj.GetCalculatedYDistribution();
            double[] arr = ExtractAxisDoubles(calcDistObj, expectedSize);
            if (arr.Length == expectedSize)
                return arr;
        }
        catch { }
        finally { SafeReleaseCom(calcDistObj); }

        // 3. INCA 7.2.4 CalibrationCurveAxisTwoDTableData：GetXCurveAxis().GetDistribution() / GetYCurveAxis().GetDistribution()
        dynamic? curveAxisObj = null;
        dynamic? curveAxisDist = null;
        try
        {
            curveAxisObj = isXAxis ? valObj.GetXCurveAxis() : valObj.GetYCurveAxis();
            if (curveAxisObj != null)
            {
                curveAxisDist = curveAxisObj.GetDistribution();
                double[] arr = ExtractAxisDoubles(curveAxisDist, expectedSize);
                if (arr.Length == expectedSize)
                    return arr;
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(curveAxisDist);
            SafeReleaseCom(curveAxisObj);
        }

        // 4. INCA 7.2.4 1D Curve：GetDistribution() / GetCalculatedDistribution() / GetCurveAxis().GetDistribution()
        if (isXAxis)
        {
            dynamic? dist1D = null;
            try
            {
                dist1D = valObj.GetDistribution();
                double[] arr = ExtractAxisDoubles(dist1D, expectedSize);
                if (arr.Length == expectedSize)
                    return arr;
            }
            catch { }
            finally { SafeReleaseCom(dist1D); }

            dynamic? calcDist1D = null;
            try
            {
                calcDist1D = valObj.GetCalculatedDistribution();
                double[] arr = ExtractAxisDoubles(calcDist1D, expectedSize);
                if (arr.Length == expectedSize)
                    return arr;
            }
            catch { }
            finally { SafeReleaseCom(calcDist1D); }

            dynamic? ca1D = null;
            dynamic? caDist1D = null;
            try
            {
                ca1D = valObj.GetCurveAxis();
                if (ca1D != null)
                {
                    caDist1D = ca1D.GetDistribution();
                    double[] arr = ExtractAxisDoubles(caDist1D, expectedSize);
                    if (arr.Length == expectedSize)
                        return arr;
                }
            }
            catch { }
            finally
            {
                SafeReleaseCom(caDist1D);
                SafeReleaseCom(ca1D);
            }
        }

        // 5. 若 COM 無法取得，退回已載入之本機 .DCM / .A2L 座標軸，最後才退回 0..N-1
        if (fallbackLocalAxis != null && fallbackLocalAxis.Length == expectedSize &&
            !IsDefaultZeroBasedIndex(fallbackLocalAxis))
        {
            return fallbackLocalAxis;
        }

        return BuildSequentialAxis(expectedSize);
    }

    private static double[] ExtractAxisDoubles(dynamic? obj, int expectedSize)
    {
        if (obj == null) return Array.Empty<double>();

        // 官方 DistributionData 標準方法為單數 GetDoublePhysValue()，並保留複數及 GetValues() 備援
        foreach (string mName in new[] { "GetDoublePhysValue", "GetDoublePhysValues", "GetValues" })
        {
            try
            {
                object? raw = obj.GetType().InvokeMember(
                    mName, System.Reflection.BindingFlags.InvokeMethod, null, obj, null);
                if (raw is Array arr && arr.Length == expectedSize)
                {
                    var res = new double[expectedSize];
                    for (int i = 0; i < expectedSize; i++)
                        res[i] = Convert.ToDouble(arr.GetValue(i));
                    return res;
                }
            }
            catch { }
        }

        // 備援：GetDoublePhysValuesRange(0, expectedSize - 1)
        try
        {
            object? raw = obj.GetType().InvokeMember(
                "GetDoublePhysValuesRange",
                System.Reflection.BindingFlags.InvokeMethod,
                null, obj, new object[] { 0, expectedSize - 1 });
            if (raw is Array arr && arr.Length == expectedSize)
            {
                var res = new double[expectedSize];
                for (int i = 0; i < expectedSize; i++)
                    res[i] = Convert.ToDouble(arr.GetValue(i));
                return res;
            }
        }
        catch { }

        return Array.Empty<double>();
    }

    private static bool IsDefaultZeroBasedIndex(double[] arr)
    {
        if (arr.Length <= 1) return true;
        for (int i = 0; i < arr.Length; i++)
        {
            if (Math.Abs(arr[i] - i) > 1e-6) return false;
        }
        return true;
    }

    private static double[] BuildSequentialAxis(int size)
    {
        var arr = new double[size];
        for (int i = 0; i < size; i++) arr[i] = i;
        return arr;
    }

    /// <summary>
    /// 直接從 INCA Working Page 同步單一標定參數的真實維度、X/Y 座標軸與數值，不依賴本機 DCM 是否已載入。
    /// </summary>
    public bool TrySyncParameterFromInca(CalibrationParameter param, out string info)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TrySyncParameterFromInca(param, out string i);
                return (ok, i);
            });
            info = r.i;
            return r.ok;
        }

        info = string.Empty;
        if (!IsConnected || _experiment is not { } exp || param == null)
            return false;

        object? elObj = null;
        object? valRaw = null;
        try
        {
            elObj = TryResolveCalibrationElementCom(exp, param.Name);
            if (elObj is not { } validEl)
                return false;

            dynamic el = validEl;
            valRaw = el.GetValue();
            if (valRaw is not { } validVal)
                return false;
            dynamic valObj = validVal;

            // 動態偵測實際維度 (不再依賴枚舉時的字串猜測)
            int xSize = 0, ySize = 0;
            try { xSize = Convert.ToInt32(valObj.GetXSize()); } catch { }
            try { ySize = Convert.ToInt32(valObj.GetYSize()); } catch { }

            if (xSize > 1 && ySize > 1)
            {
                param.Kind = DcmBlockKind.Kennfeld;
                double[] newX = ResolveMapAxisCoordinates(el, valObj, true, xSize, param.AxisX);
                double[] newY = ResolveMapAxisCoordinates(el, valObj, false, ySize, param.AxisY);

                double[,] newMap;
                try
                {
                    // 優先單次整塊讀取二維陣列（1 次 COM IPC 取代 256~480 次 GetValueAt）
                    object raw = ExtractRawValue(valObj);
                    newMap = ConvertTo2DArray(raw, TransposeMap2D);
                    if (newMap.GetLength(0) == xSize && newMap.GetLength(1) == ySize && xSize != ySize)
                        newMap = Transpose(newMap);
                    if (newMap.GetLength(0) != ySize || newMap.GetLength(1) != xSize)
                    {
                        ySize = newMap.GetLength(0);
                        xSize = newMap.GetLength(1);
                        newX = ResolveMapAxisCoordinates(el, valObj, true, xSize, param.AxisX);
                        newY = ResolveMapAxisCoordinates(el, valObj, false, ySize, param.AxisY);
                    }
                }
                catch
                {
                    newMap = new double[ySize, xSize];
                    for (int y = 0; y < ySize; y++)
                        for (int x = 0; x < xSize; x++)
                            newMap[y, x] = Convert.ToDouble(valObj.GetValueAt(x, y));
                }

                param.AxisX = newX;
                param.AxisY = newY;
                param.Values2D = newMap;
                param.SizeX = xSize;
                param.SizeY = ySize;
                info = $"MAP [{param.SizeY}×{param.SizeX}]";
                return true;
            }
            else if (xSize > 1)
            {
                param.Kind = DcmBlockKind.Kennlinie;
                double[] newX = ResolveMapAxisCoordinates(el, valObj, true, xSize, param.AxisX);

                double[] newVal;
                try
                {
                    // 優先單次整塊讀取 1D 曲線（1 次 COM IPC 取代逐點 GetValueAt）
                    object raw = ExtractRawValue(valObj);
                    newVal = ConvertTo1DArray(raw);
                    if (newVal.Length != xSize)
                    {
                        xSize = newVal.Length;
                        newX = ResolveMapAxisCoordinates(el, valObj, true, xSize, param.AxisX);
                    }
                }
                catch
                {
                    newVal = new double[xSize];
                    for (int x = 0; x < xSize; x++)
                        newVal[x] = Convert.ToDouble(valObj.GetValueAt(x));
                }

                param.AxisX = newX;
                param.Values1D = newVal;
                param.SizeX = xSize;
                param.SizeY = 0;
                info = $"Curve [{param.SizeX}]";
                return true;
            }
            else
            {
                object raw = ExtractRawValue(valObj);
                bool is2DJagged = raw is Array ja && ja.Rank == 1 && ja.Length > 0 && ja.GetValue(ja.GetLowerBound(0)) is Array;
                if ((raw is Array rawArr && rawArr.Rank == 2) || is2DJagged)
                {
                    param.Kind = DcmBlockKind.Kennfeld;
                    double[,] newMap = ConvertTo2DArray(raw, TransposeMap2D);
                    int rY = newMap.GetLength(0);
                    int rX = newMap.GetLength(1);
                    param.Values2D = newMap;
                    param.SizeY = rY;
                    param.SizeX = rX;
                    param.AxisX = ResolveMapAxisCoordinates(el, valObj, true, rX, param.AxisX);
                    param.AxisY = ResolveMapAxisCoordinates(el, valObj, false, rY, param.AxisY);
                    info = $"MAP [{param.SizeY}×{param.SizeX}]";
                    return true;
                }
                else if (raw is Array rawArr1 && rawArr1.Rank == 1 && rawArr1.Length > 1)
                {
                    param.Kind = DcmBlockKind.Kennlinie;
                    double[] newVal = ConvertTo1DArray(raw);
                    param.Values1D = newVal;
                    param.SizeX = newVal.Length;
                    param.SizeY = 0;
                    param.AxisX = ResolveMapAxisCoordinates(el, valObj, true, newVal.Length, param.AxisX);
                    info = $"Curve [{param.SizeX}]";
                    return true;
                }

                param.Kind = DcmBlockKind.Festwert;
                param.SizeX = 0;
                param.SizeY = 0;
                param.ScalarValue = Convert.ToDouble(raw);
                info = $"Scalar = {param.ScalarValue:G6}";
                return true;
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeReleaseCom(valRaw);
            SafeReleaseCom(elObj);
        }
    }

    /// <summary>讀取 INCA 實車裝置 (XCP/ETK) 的 A2L 專案名稱、WP Dataset 名稱、RP Dataset 名稱與目前作用頁面。</summary>
    public bool GetProjectAndPageDetails(out string projectName, out string wpName, out string rpName, out bool isWorkPage)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = GetProjectAndPageDetails(out string p, out string w, out string rp, out bool isWp);
                return (ok, p, w, rp, isWp);
            });
            projectName = r.p;
            wpName = r.w;
            rpName = r.rp;
            isWorkPage = r.isWp;
            return r.ok;
        }

        projectName = ExperimentName;
        wpName = string.Empty;
        rpName = string.Empty;
        isWorkPage = IsWorkingPage;
        if (!IsConnected || _experiment is not { } exp) return false;

        dynamic? devices = null;
        try
        {
            devices = exp.GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (object? item in devArr)
                {
                    if (item == null) continue;
                    dynamic dev = item;
                    object? wpObj = null;
                    object? rpObj = null;
                    object? projObj = null;
                    try
                    {
                        string dName = "";
                        try { dName = Convert.ToString(dev.GetName()) ?? ""; } catch { }
                        if (!dName.Contains("XCP", StringComparison.OrdinalIgnoreCase) &&
                            !dName.Contains("ETK", StringComparison.OrdinalIgnoreCase))
                            continue;

                        try { isWorkPage = Convert.ToBoolean(dev.IsTargetOnWorkPage()); } catch { }
                        IsWorkingPage = isWorkPage;

                        try { wpName = ExtractIncaDbLeafName(Convert.ToString(dev.GetWorkingDataSetDataBasePath())); } catch { }
                        try { rpName = ExtractIncaDbLeafName(Convert.ToString(dev.GetReferenceDataSetDataBasePath())); } catch { }

                        string p = string.Empty;
                        try { p = ExtractIncaDbLeafName(Convert.ToString(dev.GetProjectDataBasePath())); } catch { }
                        if (string.IsNullOrWhiteSpace(p))
                        {
                            try { p = Path.GetFileNameWithoutExtension(Convert.ToString(dev.GetDescriptionFileName()) ?? ""); } catch { }
                        }
                        if (!string.IsNullOrWhiteSpace(p))
                            projectName = p;

                        return true;
                    }
                    finally
                    {
                        SafeReleaseCom(projObj);
                        SafeReleaseCom(rpObj);
                        SafeReleaseCom(wpObj);
                        SafeReleaseCom(item);
                    }
                }
            }
        }
        catch { }
        finally { SafeReleaseCom(devices); }

        return false;
    }

    private static string ExtractIncaDbLeafName(string? dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath)) return string.Empty;
        string trimmed = dbPath.Trim().TrimEnd('\\', '/');
        int idx = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        return idx >= 0 ? trimmed[(idx + 1)..].Trim() : trimmed;
    }

    private static string TryReadComObjectName(object? obj)
    {
        if (obj == null) return string.Empty;
        try { return Convert.ToString(((dynamic)obj).GetName())?.Trim() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string TryReadComDatasetName(object? pageObj)
    {
        if (pageObj == null) return string.Empty;
        string direct = TryReadComObjectName(pageObj);
        if (!string.IsNullOrWhiteSpace(direct)) return direct;

        object? ds = null;
        try { ds = ((dynamic)pageObj).GetDataset(); } catch { }
        if (ds == null)
        {
            try { ds = ((dynamic)pageObj).GetDataSet(); } catch { }
        }
        try { return TryReadComObjectName(ds); }
        finally { SafeReleaseCom(ds); }
    }

    /// <summary>快速取得目前開啟的 Experiment 名稱與 ECU 裝置的 Project / Dataset 名稱（耗時 &lt; 5 ms）。</summary>
    public (string ExperimentName, string DatasetInfo) GetCurrentDatasetInfo()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(GetCurrentDatasetInfo);

        if (!IsConnected || _experiment is not { } exp)
            return (string.Empty, string.Empty);

        if (GetProjectAndPageDetails(out string projName, out string wpName, out _, out _))
        {
            string combined = $"{projName} / {wpName}".Trim(' ', '/');
            if (!string.IsNullOrWhiteSpace(combined))
                return (ExperimentName, combined);
        }

        string expName = ExperimentName;
        string dsInfo = string.Empty;
        dynamic? devices = null;
        try
        {
            devices = exp.GetAllDevices();
            if (devices is Array devArr && devArr.Length > 0)
            {
                var ecuInfos = new List<string>();
                for (int i = 0; i < devArr.Length; i++)
                {
                    object? devObj = devArr.GetValue(i);
                    if (devObj == null) continue;
                    dynamic dev = devObj;
                    object? projObj = null;
                    object? dsObj = null;
                    try
                    {
                        string devName = "";
                        try { devName = Convert.ToString(dev.GetName()) ?? ""; } catch { }
                        if (devName.Equals("CalcDev", StringComparison.OrdinalIgnoreCase)) continue;

                        try { projObj = dev.GetProject(); } catch { }
                        try { dsObj = dev.GetDataset(); } catch { }
                        string pName = projObj != null ? (Convert.ToString(((dynamic)projObj).GetName()) ?? "") : "";
                        string dName = dsObj != null ? (Convert.ToString(((dynamic)dsObj).GetName()) ?? "") : "";
                        string combined = $"{pName} / {dName}".Trim(' ', '/');
                        if (!string.IsNullOrWhiteSpace(combined))
                            ecuInfos.Add(combined);
                    }
                    finally
                    {
                        SafeReleaseCom(dsObj);
                        SafeReleaseCom(projObj);
                        SafeReleaseCom(devObj);
                    }
                }
                if (ecuInfos.Count > 0)
                    dsInfo = string.Join(" | ", ecuInfos.Distinct(StringComparer.OrdinalIgnoreCase));
                else if (DeviceNames.Count > 0)
                    dsInfo = string.Join("_", DeviceNames);
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(devices);
        }

        return (expName, dsInfo);
    }

    /// <summary>由本機快取還原「純變數名稱 -> INCA 完整裝置路徑」對照表並清空舊快取。</summary>
    public void RestoreCleanNameMappings(IEnumerable<(string Name, string FullIncaName)> mappings)
    {
        _cleanNameToIncaFullName.Clear();
        ResetElementCaches();

        foreach (var (name, fullName) in mappings)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(fullName)) continue;
            if (!_cleanNameToIncaFullName.ContainsKey(name) ||
                fullName.Contains("XCP", StringComparison.OrdinalIgnoreCase))
            {
                _cleanNameToIncaFullName[name] = fullName;
            }
            _cleanNameToIncaFullName[fullName] = fullName;
        }
    }

    /// <summary>
    /// 讀取 INCA 量測/標定元件的原始 Description / LongIdentifier：
    /// 先嘗試 el.GetComment()，若為空再透過 el.GetDatabaseObject() / GetAsap2Label() 取得 A2L 原始 LongIdentifier，
    /// 並確保所有中繼 COM 物件皆透過 SafeReleaseCom 釋放。
    /// </summary>
    private static string TryReadElementComment(dynamic el)
    {
        try
        {
            string? c = Convert.ToString(el.GetComment());
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        catch { }

        object? dbObj = null;
        try
        {
            try { dbObj = el.GetDatabaseObject(); } catch { dbObj = null; }
            if (dbObj == null)
            {
                try { dbObj = el.GetAsap2Label(); } catch { dbObj = null; }
            }
            if (dbObj != null)
            {
                string? c = Convert.ToString(((dynamic)dbObj).GetComment());
                if (!string.IsNullOrWhiteSpace(c))
                    return c.Trim();
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(dbObj);
        }

        return string.Empty;
    }

    /// <summary>極速版標定清單枚舉：同時讀取 Name 與 Comment (Description / LongIdentifier)，並即時回報進度。</summary>
    public List<(CalibrationParameter Param, string Comment)> FetchAllCalibrationMetadataFromIncaFast(
        out string datasetInfo,
        Action<int, int>? onProgress = null)
    {
        var result = new List<(CalibrationParameter Param, string Comment)>(4096);
        _calCleanNameToFullName.Clear();
        var (_, dsInfo) = GetCurrentDatasetInfo();
        datasetInfo = dsInfo;
        if (!IsConnected || _experiment is not { } exp) return result;

        dynamic? calElements = null;
        try
        {
            calElements = exp.GetAllCalibrationElements();
            if (calElements is Array arr)
            {
                int total = arr.Length;
                int idx = 0;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object? item in arr)
                {
                    idx++;
                    if (idx % 200 == 0 || idx == total)
                        onProgress?.Invoke(idx, total);

                    if (item == null) continue;
                    dynamic el = item;
                    try
                    {
                        string fullName = Convert.ToString(el.GetName()) ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(fullName)) continue;

                        int slashIdx = fullName.IndexOf('\\');
                        string cleanName = slashIdx > 0 ? fullName[..slashIdx].Trim() : fullName.Trim();

                        if (!_calCleanNameToFullName.ContainsKey(cleanName) ||
                            fullName.Contains("XCP", StringComparison.OrdinalIgnoreCase))
                        {
                            _calCleanNameToFullName[cleanName] = fullName;
                        }
                        _calCleanNameToFullName[fullName] = fullName;

                        if (!seen.Add(cleanName)) continue;

                        string comment = TryReadElementComment(el);
                        var param = new CalibrationParameter
                        {
                            Name = cleanName,
                            Kind = DcmBlockKind.Festwert,
                            LongName = comment
                        };
                        result.Add((param, comment));
                    }
                    catch { }
                    finally
                    {
                        SafeReleaseCom(item);
                    }
                }
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(calElements);
        }

        return result;
    }

    /// <summary>極速版量測清單枚舉：同時讀取 Name 與 Comment (Description / LongIdentifier)，並即時回報進度。</summary>
    public List<(string Name, string DeviceName, string FullIncaName, string Comment)> FetchAllMeasureMetadataFromIncaFast(
        Action<int, int>? onProgress = null)
    {
        var result = new List<(string Name, string DeviceName, string FullIncaName, string Comment)>(8192);
        _cleanNameToIncaFullName.Clear();
        ResetElementCaches();

        if (!IsConnected || _experiment is not { } exp) return result;

        dynamic? measElements = null;
        try
        {
            measElements = exp.GetAllMeasureElements();
            if (measElements is Array arr)
            {
                int total = arr.Length;
                int idx = 0;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object? item in arr)
                {
                    idx++;
                    if (idx % 200 == 0 || idx == total)
                        onProgress?.Invoke(idx, total);

                    if (item == null) continue;
                    dynamic el = item;
                    try
                    {
                        string fullName = Convert.ToString(el.GetName()) ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(fullName)) continue;

                        int slashIdx = fullName.IndexOf('\\');
                        string cleanName = slashIdx > 0 ? fullName[..slashIdx].Trim() : fullName.Trim();
                        string devName = slashIdx > 0 ? fullName[(slashIdx + 1)..].Trim() : "ECU";

                        if (!_cleanNameToIncaFullName.ContainsKey(cleanName) ||
                            fullName.Contains("XCP", StringComparison.OrdinalIgnoreCase))
                        {
                            _cleanNameToIncaFullName[cleanName] = fullName;
                        }
                        _cleanNameToIncaFullName[fullName] = fullName;

                        if (!seen.Add(cleanName)) continue;
                        string comment = TryReadElementComment(el);
                        result.Add((cleanName, devName, fullName, comment));
                    }
                    catch { }
                    finally
                    {
                        SafeReleaseCom(item);
                    }
                }
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(measElements);
        }

        return result;
    }

    /// <summary>
    /// 直接從目前開啟的 INCA Experiment 枚舉所有真實標定參數 (無需手動選取 DCM/A2L)。
    /// </summary>
    public List<CalibrationParameter> FetchAllCalibrationMetadataFromInca(out string datasetInfo)
    {
        var result = new List<CalibrationParameter>();
        datasetInfo = string.Empty;
        if (!IsConnected || _experiment is not { } exp) return result;

        dynamic? devices = null;
        dynamic? calElements = null;
        try
        {
            try
            {
                devices = exp.GetAllDevices();
                if (devices is Array devArr && devArr.Length > 0)
                {
                    dynamic? firstDev = devArr.GetValue(0);
                    if (firstDev != null)
                    {
                        try
                        {
                            string pName = Convert.ToString(firstDev.GetProject()?.GetName()) ?? "";
                            string dName = Convert.ToString(firstDev.GetDataset()?.GetName()) ?? "";
                            datasetInfo = $"{pName} / {dName}".Trim(' ', '/');
                        }
                        finally
                        {
                            SafeReleaseCom(firstDev);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                SafeReleaseCom(devices);
                devices = null;
            }

            calElements = exp.GetAllCalibrationElements();
            if (calElements is Array arr)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var zhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (object? item in arr)
                {
                    if (item == null) continue;
                    dynamic el = item;
                    try
                    {
                        string fullName = Convert.ToString(el.GetName()) ?? "";
                        if (string.IsNullOrWhiteSpace(fullName)) continue;

                        int slashIdx = fullName.IndexOf('\\');
                        string cleanName = slashIdx > 0 ? fullName[..slashIdx].Trim() : fullName.Trim();
                        if (!seen.Add(cleanName)) continue;

                        string comment = "";
                        try { comment = Convert.ToString(el.GetComment()) ?? ""; } catch { }

                        string typeStr = "";
                        try { typeStr = Convert.ToString(el.GetType()) ?? ""; } catch { }

                        DcmBlockKind kind = DcmBlockKind.Festwert;
                        if (typeStr.Contains("2D", StringComparison.OrdinalIgnoreCase) ||
                            typeStr.Contains("MAP", StringComparison.OrdinalIgnoreCase) ||
                            typeStr.Contains("KENNFELD", StringComparison.OrdinalIgnoreCase))
                        {
                            kind = DcmBlockKind.Kennfeld;
                        }
                        else if (typeStr.Contains("1D", StringComparison.OrdinalIgnoreCase) ||
                                 typeStr.Contains("CURVE", StringComparison.OrdinalIgnoreCase) ||
                                 typeStr.Contains("KENNLINIE", StringComparison.OrdinalIgnoreCase))
                        {
                            kind = DcmBlockKind.Kennlinie;
                        }

                        if (!string.IsNullOrWhiteSpace(comment))
                            zhMap[cleanName] = comment;

                        result.Add(new CalibrationParameter
                        {
                            Name = cleanName,
                            Kind = kind,
                            LongName = comment
                        });
                    }
                    catch { }
                    finally
                    {
                        SafeReleaseCom(item);
                    }
                }

                if (zhMap.Count > 0)
                    EcuVariableChineseDictionary.RegisterBulkA2lDescriptions(zhMap);
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(calElements);
            SafeReleaseCom(devices);
        }

        return result;
    }

    /// <summary>
    /// 直接從目前開啟的 INCA Experiment 枚舉所有真實量測訊號 (DAQ / Measure Elements)。
    /// </summary>
    public List<(string Name, string DeviceName, string Unit, string Comment)> FetchAllMeasureMetadataFromInca()
    {
        var result = new List<(string Name, string DeviceName, string Unit, string Comment)>();
        _cleanNameToIncaFullName.Clear();
        ResetElementCaches();

        if (!IsConnected || _experiment is not { } exp) return result;

        dynamic? measElements = null;
        try
        {
            measElements = exp.GetAllMeasureElements();
            if (measElements is Array arr)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var zhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (object? item in arr)
                {
                    if (item == null) continue;
                    dynamic el = item;
                    try
                    {
                        string fullName = Convert.ToString(el.GetName()) ?? "";
                        if (string.IsNullOrWhiteSpace(fullName)) continue;

                        int slashIdx = fullName.IndexOf('\\');
                        string cleanName = slashIdx > 0 ? fullName[..slashIdx].Trim() : fullName.Trim();
                        string devName = slashIdx > 0 ? fullName[(slashIdx + 1)..].Trim() : "ECU";

                        // 記錄對照：若有多個裝置含同名變數，優先保留 XCP 裝置路徑
                        if (!_cleanNameToIncaFullName.ContainsKey(cleanName) ||
                            fullName.Contains("XCP", StringComparison.OrdinalIgnoreCase))
                        {
                            _cleanNameToIncaFullName[cleanName] = fullName;
                        }
                        _cleanNameToIncaFullName[fullName] = fullName;

                        if (!seen.Add(cleanName)) continue;

                        string unit = "";
                        try { unit = Convert.ToString(el.GetUnit()) ?? ""; } catch { }

                        string comment = "";
                        try { comment = Convert.ToString(el.GetComment()) ?? ""; } catch { }

                        if (!string.IsNullOrWhiteSpace(comment))
                            zhMap[cleanName] = comment;

                        result.Add((cleanName, devName, unit, comment));
                    }
                    catch { }
                    finally
                    {
                        SafeReleaseCom(item);
                    }
                }

                if (zhMap.Count > 0)
                    EcuVariableChineseDictionary.RegisterBulkA2lDescriptions(zhMap);
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(measElements);
        }

        return result;
    }

    /// <summary>
    /// 自動解開 INCA CalibrationDataItem：支援直接 GetDoublePhysValue 或透過 calObj.GetValue() 取得原生陣列/內層 Value 物件。
    /// </summary>
    private static object ExtractRawValue(dynamic calObj)
    {
        // 1. 先嘗試呼叫 calObj.GetValue() (INCA 7.2.4 TwoDTable / OneDTable / Scalar 容器標準方法)
        object inner;
        try
        {
            inner = calObj.GetValue();
        }
        catch
        {
            // 若本身已是底層 Value 物件則依序嘗試各種物理型別取回值
            try { return calObj.GetDoublePhysValue(); } catch { }
            try { return calObj.GetDoublePhysValues(); } catch { }
            try { return calObj.GetFloatPhysValue(); } catch { }
            try { return calObj.GetLongPhysValue(); } catch { }
            try { return calObj.GetIntegerPhysValue(); } catch { }
            return calObj.GetImplValue();
        }

        // 若已直接回傳 double / double[] / double[,] / object[,]
        if (inner != null && !Marshal.IsComObject(inner))
            return inner;

        // 若 inner 仍是 COM 物件 (例如 TwoDTableValue / ScalarValue)，再從 inner 取出物理值
        if (inner != null)
        {
            dynamic innerDyn = inner;
            try
            {
                try { return innerDyn.GetDoublePhysValue(); } catch { }
                try { return innerDyn.GetDoublePhysValues(); } catch { }
                try { return innerDyn.GetFloatPhysValue(); } catch { }
                try { return innerDyn.GetLongPhysValue(); } catch { }
                try { return innerDyn.GetIntegerPhysValue(); } catch { }
                try { return innerDyn.GetImplValue(); } catch { }
                throw new InvalidOperationException(
                    $"無法從內層 COM 物件讀取數值。\n[inner 方法]: {DumpComMethods(inner)}");
            }
            finally
            {
                SafeReleaseCom(inner);
            }
        }

        throw new InvalidOperationException("INCA 回傳的參數數值為 null。");
    }

    /// <summary>
    /// 將數值寫回 INCA Working Page，並自動處理 ReadOnly 檢查與 double[,] / object[,] 型別相容。
    /// </summary>
    private static void WriteRawValue(dynamic elem, dynamic calObj, object value)
    {
        try
        {
            if (Convert.ToBoolean(calObj.IsReadOnly()))
                throw new InvalidOperationException("此參數為唯讀狀態，請確認 INCA 已切換至 Working Page (WP)。");
        }
        catch (InvalidOperationException) { throw; }
        catch { }

        // 1. 標量 (ScalarValue)：直接呼叫 SetDoublePhysValue 即寫入 INCA Working Page (elem 無 SetValue 方法)
        if (value is double scalarVal)
        {
            object? ret = calObj.SetDoublePhysValue(scalarVal);
            if (!IsComCallSuccess(ret))
                throw new InvalidOperationException($"INCA 標量寫入被拒絕：{GetIncaToolError(calObj)}");
            return;
        }

        // 2. 1D 曲線 / 2D Map (TwoDTable / OneDTable 容器)：透過 calObj.GetValue() 取得內層數值物件寫入
        object? innerObj = null;
        try
        {
            innerObj = calObj.GetValue();
            if (innerObj != null && Marshal.IsComObject(innerObj))
            {
                var errors = new List<string>();
                object? sample = null;
                try { sample = ((dynamic)innerObj).GetDoublePhysValue(); } catch { }

                bool ok = false;
                if (value is double[,] d2)
                {
                    if (sample != null)
                    {
                        object? matched = TryBuildMatching2DArray(sample, d2);
                        if (matched != null)
                            ok = TryInvokeSetPhysValue(innerObj, matched, errors);
                    }

                    double[,] d2T = Transpose(d2);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, d2, errors);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, d2T, errors);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, ToObjectArray2D(d2T), errors);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, ToObjectArray2D(d2), errors);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, ToJaggedObjectArray2D(d2), errors);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, ToJaggedObjectArray2D(d2T), errors);
                    if (!ok) ok = TrySetPhysValuesRange2D(innerObj, d2, sample, errors);
                }
                else if (value is double[] d1)
                {
                    if (sample != null)
                    {
                        object? matched = TryBuildMatching1DArray(sample, d1);
                        if (matched != null)
                            ok = TryInvokeSetPhysValue(innerObj, matched, errors);
                    }
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, d1, errors);
                    if (!ok) ok = TryInvokeSetPhysValue(innerObj, ToObjectArray1D(d1), errors);
                }
                else
                {
                    ok = TryInvokeSetPhysValue(innerObj, value, errors);
                }

                if (!ok)
                {
                    string methods = DumpComMethods(innerObj);
                    throw new InvalidOperationException(
                        $"INCA 寫入失敗：{GetIncaToolError(calObj)}\n" +
                        $"[嘗試紀錄]: {string.Join(" | ", errors)}\n\n" +
                        $"[innerObj 實際方法]:\n{methods}");
                }

                object? commitRet = calObj.SetValue(innerObj);
                if (!IsComCallSuccess(commitRet))
                    throw new InvalidOperationException(
                        $"INCA calObj.SetValue 被拒絕：{GetIncaToolError(calObj)}");

                return;
            }
        }
        finally
        {
            SafeReleaseCom(innerObj);
        }

        object? directRet = calObj.SetValue(value);
        if (!IsComCallSuccess(directRet))
            throw new InvalidOperationException($"INCA SetValue 被拒絕：{GetIncaToolError(calObj)}");
    }

    private static bool TryInvokeSetPhysValue(object innerObj, object value, List<string> errors)
    {
        dynamic innerDyn = innerObj;
        try
        {
            object? ret = innerDyn.SetDoublePhysValue(value);
            if (IsComCallSuccess(ret)) return true;
            errors.Add($"SetDoublePhysValue({value.GetType().Name}) 返回 false");
            return false;
        }
        catch (Exception ex)
        {
            errors.Add($"SetDoublePhysValue({value.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    private static object? TryBuildMatching1DArray(object sample, double[] src)
    {
        if (sample is not Array arr || arr.Rank != 1 || arr.Length != src.Length)
            return null;

        int lb = arr.GetLowerBound(0);
        Type elemType = arr.GetType().GetElementType() ?? typeof(double);
        if (lb == 0 && elemType == typeof(double))
            return src;

        Array dst = Array.CreateInstance(elemType, new[] { src.Length }, new[] { lb });
        for (int i = 0; i < src.Length; i++)
            dst.SetValue(elemType == typeof(object) ? (object)src[i] : Convert.ChangeType(src[i], elemType), lb + i);
        return dst;
    }

    private static object? TryBuildMatching2DArray(object sample, double[,] grid)
    {
        int rows = grid.GetLength(0);
        int cols = grid.GetLength(1);

        if (sample is Array rect && rect.Rank == 2)
        {
            int len0 = rect.GetLength(0);
            int len1 = rect.GetLength(1);
            bool transposed = (len0 == cols && len1 == rows && rows != cols);
            if (!transposed && (len0 != rows || len1 != cols))
                return null;

            int lb0 = rect.GetLowerBound(0);
            int lb1 = rect.GetLowerBound(1);
            Type elemType = rect.GetType().GetElementType() ?? typeof(double);
            Array dst = Array.CreateInstance(elemType, new[] { len0, len1 }, new[] { lb0, lb1 });
            for (int i = 0; i < len0; i++)
            {
                for (int j = 0; j < len1; j++)
                {
                    double val = transposed ? grid[j, i] : grid[i, j];
                    dst.SetValue(elemType == typeof(object) ? (object)val : Convert.ChangeType(val, elemType), lb0 + i, lb1 + j);
                }
            }
            return dst;
        }

        if (sample is Array jagged && jagged.Rank == 1 && jagged.Length > 0)
        {
            int lb0 = jagged.GetLowerBound(0);
            if (jagged.GetValue(lb0) is not Array firstInner || firstInner.Rank != 1)
                return null;

            int len0 = jagged.Length;
            int len1 = firstInner.Length;
            bool transposed = (len0 == cols && len1 == rows && rows != cols);
            if (!transposed && (len0 != rows || len1 != cols))
                return null;

            int lb1 = firstInner.GetLowerBound(0);
            Type outerElemType = jagged.GetType().GetElementType() ?? typeof(object);
            Type innerElemType = firstInner.GetType().GetElementType() ?? typeof(double);
            Array dstOuter = Array.CreateInstance(outerElemType, new[] { len0 }, new[] { lb0 });
            for (int i = 0; i < len0; i++)
            {
                Array dstInner = Array.CreateInstance(innerElemType, new[] { len1 }, new[] { lb1 });
                for (int j = 0; j < len1; j++)
                {
                    double val = transposed ? grid[j, i] : grid[i, j];
                    dstInner.SetValue(innerElemType == typeof(object) ? (object)val : Convert.ChangeType(val, innerElemType), lb1 + j);
                }
                dstOuter.SetValue(dstInner, lb0 + i);
            }
            return dstOuter;
        }

        return null;
    }

    private static object[] ToJaggedObjectArray2D(double[,] src)
    {
        int rows = src.GetLength(0);
        int cols = src.GetLength(1);
        object[] dst = new object[rows];
        for (int r = 0; r < rows; r++)
        {
            double[] row = new double[cols];
            for (int c = 0; c < cols; c++)
                row[c] = src[r, c];
            dst[r] = row;
        }
        return dst;
    }

    private static bool TrySetPhysValuesRange2D(object innerObj, double[,] grid, object? sample, List<string> errors)
    {
        dynamic innerDyn = innerObj;
        try
        {
            int xSize = grid.GetLength(1);
            int ySize = grid.GetLength(0);
            try
            {
                xSize = Convert.ToInt32(innerDyn.GetXSize());
                ySize = Convert.ToInt32(innerDyn.GetYSize());
            }
            catch { }

            object? payload = sample != null ? TryBuildMatching2DArray(sample, grid) : null;
            payload ??= ToObjectArray2D(Transpose(grid));
            object? ret = innerDyn.SetDoublePhysValuesRange(0, 0, xSize - 1, ySize - 1, payload);
            if (IsComCallSuccess(ret)) return true;
            errors.Add($"SetDoublePhysValuesRange(0,0,{xSize - 1},{ySize - 1}) 返回 false");
            return false;
        }
        catch (Exception ex)
        {
            errors.Add($"SetDoublePhysValuesRange: {ex.Message}");
            return false;
        }
    }

    private static bool TrySetCellsIndividually(object innerObj, double[,] grid, List<string> errors)
    {
        dynamic innerDyn = innerObj;
        try
        {
            int rows = grid.GetLength(0);
            int cols = grid.GetLength(1);
            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    object? ret = innerDyn.SetDoublePhysValue(x, y, grid[y, x]);
                    if (!IsComCallSuccess(ret))
                    {
                        errors.Add($"SetDoublePhysValue({x},{y}) 返回 false");
                        return false;
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            errors.Add($"SetDoublePhysValue(x,y,val): {ex.Message}");
            return false;
        }
    }

    private static bool IsComCallSuccess(object? ret)
    {
        if (ret == null) return true;
        if (ret is bool b) return b;
        try { return Convert.ToInt32(ret) != 0; }
        catch { return true; }
    }

    private static string GetIncaToolError(dynamic calObj)
    {
        try
        {
            object? code = calObj.GetToolErrorCode();
            object? msg = calObj.GetToolErrorMessage();
            return $"[ErrorCode={code}] {msg}";
        }
        catch
        {
            return "(無法取得 ToolErrorMessage)";
        }
    }

    private static object[] ToObjectArray1D(double[] src)
    {
        object[] dst = new object[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = src[i];
        return dst;
    }

    private static object[,] ToObjectArray2D(double[,] src)
    {
        int rows = src.GetLength(0);
        int cols = src.GetLength(1);
        object[,] dst = new object[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                dst[r, c] = src[r, c];
        return dst;
    }

    public void WriteMap2DCell(string name, int yIndex, int xIndex, double value)
    {
        double[,] map = ReadMap2D(name);
        map[yIndex, xIndex] = value;
        WriteMap2D(name, map);
    }

    public CalibrationParameter? GetParameterMetadata(string name) =>
        _localMirror.Document.Parameters.TryGetValue(name, out var param) ? param : null;

    public void ExportDcm(string filePath)
    {
        // 將目前與 INCA 同步後的本地標定鏡像匯出為標準 ETAS .dcm
        DcmParser.Export(_localMirror.Document, filePath);
    }

    /// <summary>
    /// 從 INCA A2L 資料庫讀取該參數的硬上下限 (Hard Bounds)、建議上下限 (Weak Bounds) 與最小步進。
    /// </summary>
    public bool TryGetParameterLimits(string name, out CalibrationLimitsInfo limits)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryGetParameterLimits(name, out CalibrationLimitsInfo l);
                return (ok, l);
            });
            limits = r.l;
            return r.ok;
        }

        limits = default;
        if (!IsConnected || _experiment == null) return false;

        dynamic? calObj = null;
        try
        {
            dynamic elem = GetCalibrationElement(name);
            calObj = elem.GetValue();
            if (calObj == null) return false;

            double hardMin = Convert.ToDouble(calObj.GetCalibrationHardBoundMin());
            double hardMax = Convert.ToDouble(calObj.GetCalibrationHardBoundMax());

            double weakMin = hardMin;
            double weakMax = hardMax;
            double step = 0.0;

            try { weakMin = Convert.ToDouble(calObj.GetCalibrationWeakBoundMin()); } catch { }
            try { weakMax = Convert.ToDouble(calObj.GetCalibrationWeakBoundMax()); } catch { }
            try { step = Convert.ToDouble(calObj.GetCalibrationMinIncrement()); } catch { }

            limits = new CalibrationLimitsInfo(hardMin, hardMax, weakMin, weakMax, step);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeReleaseCom(calObj);
        }
    }

    // =========================================================================
    // 3. 實車即時量測輪詢 (將 INCA MeasureElement 餵入 EcuState)
    // =========================================================================
    public bool IsMeasurementRunning()
    {
        if (!IsConnected || _experiment is not { } exp) return false;
        try { return Convert.ToBoolean(exp.IsMeasurementRunning()); }
        catch { return false; }
    }

    public bool StartIncaRecorder()
    {
        if (!IsConnected || _experiment is not { } exp) return false;
        object? recObj = null;
        try
        {
            recObj = exp.GetRecorder();
            if (recObj is not { } recorder) return false;
            ((dynamic)recorder).StartRecording();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeReleaseCom(recObj);
        }
    }

    public bool StopAndSaveIncaRecorder(string outputFolder, string baseFileName, IncaRecordFormat format, out string savedFullPath)
    {
        savedFullPath = string.Empty;
        if (!IsConnected || _experiment is not { } exp) return false;

        object? recObj = null;
        object? measObj = null;
        try
        {
            Directory.CreateDirectory(outputFolder);
            string ext = format == IncaRecordFormat.MDF4_MF4 ? ".mf4" : ".dat";
            string formatId = format == IncaRecordFormat.MDF4_MF4 ? "MDF4" : "MDF3";

            if (!baseFileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                baseFileName += ext;

            savedFullPath = Path.Combine(outputFolder, baseFileName);

            try
            {
                recObj = exp.GetRecorder();
                if (recObj is { } recorderObj)
                {
                    dynamic recorder = recorderObj;
                    recorder.StopRecording();
                    recorder.SaveRecording(savedFullPath, formatId);
                    return true;
                }
            }
            catch
            {
                measObj = exp.GetMeasurement();
                if (measObj is { } measRaw)
                {
                    dynamic meas = measRaw;
                    meas.SaveMeasurementData(savedFullPath, formatId);
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeReleaseCom(measObj);
            SafeReleaseCom(recObj);
        }
    }

    /// <summary>
    /// 檢查目前 Experiment 內的硬體裝置是否已初始化連線 (避免無 ES582 時呼叫 StartMeasurement 導致 INCA 死鎖)。
    /// </summary>
    public bool IsHardwareInitialized(out string detail)
    {
        detail = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            detail = "尚未連線至 INCA Experiment";
            return false;
        }

        try
        {
            dynamic? devices = exp.GetAllDevices();
            if (devices is not Array devArr || devArr.Length == 0)
            {
                detail = "Experiment 中未設定任何硬體裝置";
                return false;
            }

            var states = new List<string>();
            bool anyOnline = false;

            foreach (dynamic dev in devArr)
            {
                string devName = Convert.ToString(dev.GetName()) ?? "Unknown";
                string stateStr = "Unknown";

                // 依序嘗試 INCA 7.2.4 Device 狀態查詢方法
                try { stateStr = Convert.ToString(dev.GetState()) ?? ""; } catch { }
                try
                {
                    if (Convert.ToBoolean(dev.IsInitialized()))
                    {
                        anyOnline = true;
                        stateStr = "Initialized";
                    }
                }
                catch { }

                if (stateStr.Contains("Initialized", StringComparison.OrdinalIgnoreCase) ||
                    stateStr.Contains("Connected", StringComparison.OrdinalIgnoreCase) ||
                    stateStr.Contains("Online", StringComparison.OrdinalIgnoreCase))
                {
                    anyOnline = true;
                }

                states.Add($"{devName}: {stateStr}");
            }

            detail = string.Join(" | ", states);
            return anyOnline;
        }
        catch (Exception ex)
        {
            detail = $"無法查詢硬體狀態 ({ex.Message})";
            return false;
        }
    }

    /// <summary>僅在 INCA 尚未啟動量測時，由使用者主動觸發 INCA StartMeasurement。</summary>
    public bool TryTriggerIncaHardwareMeasure(out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryTriggerIncaHardwareMeasure(out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        try
        {
            // 1. 啟動 INCA 變數採樣與顯示 (Visualization = 讓 INCA 視窗數值一起跳動)
            try { exp.StartVisualization(); } catch { }
            try { exp.StartMeasurement(); } catch { }

            IsMeasuring = true;
            IsMonitoring = true;
            RefreshActiveMeasureLabels();
            message = "已通知 INCA 啟動量測與顯示，並開啟資料傳輸監控。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"啟動 INCA 量測失敗：{ex.Message}";
            return false;
        }
    }

    /// <summary>停止 INCA 量測 (等同按下 INCA F9)，保留 ECU 硬體連線。</summary>
    public bool TryStopIncaHardwareMeasure(out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryStopIncaHardwareMeasure(out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        try
        {
            try { exp.StopMeasurement(); }
            catch
            {
                exp.StopVisualization();
            }

            IsMonitoring = false;
            IsMeasuring = false;
            IsIncaRecording = false;
            message = "已通知 INCA 停止量測 (F9)，ECU 維持連線待機。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"停止 INCA 量測失敗：{ex.Message}";
            return false;
        }
    }

    /// <summary>1. 啟動 INCA 錄製 (等同按下 INCA 紅色圓點 F12；若尚未播放會自動先啟動播放)。</summary>
    public bool TryStartIncaRecording(out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryStartIncaRecording(out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        object? recObj = null;
        try
        {
            // 1. 若 INCA 尚未進入 F11 量測狀態，先啟動量測並等待 300ms 讓硬體就緒
            bool running = false;
            try { running = Convert.ToBoolean(exp.IsMeasurementRunning()); } catch { }
            if (!running)
            {
                try { exp.StartVisualization(); } catch { }
                try { exp.StartMeasurement(); } catch { }
                Thread.Sleep(300);
            }

            // 2. 優先呼叫 Experiment.StartRecording()，若不支援再退回 GetRecorder().StartRecording()
            bool started = false;
            string lastErr = string.Empty;
            try
            {
                exp.StartRecording();
                started = true;
            }
            catch (Exception ex1)
            {
                lastErr = ex1.Message;
                try
                {
                    recObj = exp.GetRecorder();
                    if (recObj is { } recRaw)
                    {
                        ((dynamic)recRaw).StartRecording();
                        started = true;
                    }
                    else
                    {
                        lastErr = $"{ex1.Message} / 無法取得 INCA Recorder 物件";
                    }
                }
                catch (Exception ex2)
                {
                    lastErr = $"{ex1.Message} / {ex2.Message}";
                }
            }

            if (!started)
            {
                message = $"啟動 INCA 錄製失敗：{lastErr}";
                return false;
            }

            IsMeasuring = true;
            IsMonitoring = true;
            IsIncaRecording = true;
            message = "🔴 INCA 已開始錄製數據 (F12 錄影中)...";
            return true;
        }
        catch (Exception ex)
        {
            message = $"啟動 INCA 錄製失敗：{ex.Message}";
            return false;
        }
        finally
        {
            SafeReleaseCom(recObj);
        }
    }

    /// <summary>2. 停止 INCA 錄製並直接匯出為 MDF4 (*.mf4) 或 MDF3 (*.dat)。</summary>
    public bool TryStopAndSaveIncaRecording(
        string outputFolder, string fileNameWithoutExt, bool useMdf4,
        out string savedPath, out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryStopAndSaveIncaRecording(outputFolder, fileNameWithoutExt, useMdf4, out string sp, out string m);
                return (ok, sp, m);
            });
            savedPath = r.sp;
            message = r.m;
            return r.ok;
        }

        savedPath = string.Empty;
        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        object? recObj = null;
        try
        {
            Directory.CreateDirectory(outputFolder);
            string ext = useMdf4 ? ".mf4" : ".dat";
            string formatTag = useMdf4 ? "MDF4" : "MDF3";

            string cleanName = fileNameWithoutExt.Trim();
            if (cleanName.EndsWith(".mf4", StringComparison.OrdinalIgnoreCase) ||
                cleanName.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
            {
                cleanName = Path.GetFileNameWithoutExtension(cleanName);
            }

            savedPath = Path.Combine(outputFolder, cleanName + ext);

            // INCA 7.2.4 Experiment 直接支援 StopRecording(檔案路徑, 格式) 一次完成停錄與匯出
            try
            {
                exp.StopRecording(savedPath, formatTag);
            }
            catch
            {
                try
                {
                    exp.StopRecording();
                    exp.SaveRecording(savedPath, formatTag);
                }
                catch
                {
                    recObj = exp.GetRecorder();
                    if (recObj is not { } recRaw)
                    {
                        message = "無法取得 INCA Recorder 物件，且 Experiment.StopRecording 失敗。";
                        return false;
                    }
                    dynamic recorder = recRaw;
                    recorder.StopRecording();
                    recorder.SaveRecording(savedPath, formatTag);
                }
            }

            IsIncaRecording = false;
            message = $"💾 已停止錄製並存檔：{savedPath}";
            return true;
        }
        catch (Exception ex)
        {
            IsIncaRecording = false;
            message = $"停止並儲存 INCA 錄檔失敗：{ex.Message}";
            return false;
        }
        finally
        {
            SafeReleaseCom(recObj);
        }
    }

    /// <summary>2b. 僅停止 INCA 錄製並直接匯出至指定檔案路徑（絕對不呼叫 StopMeasurement，維持 F11 量測狀態）。</summary>
    public bool TryStopAndSaveIncaRecordingToFile(string fullFilePath, out string message)
    {
        if (!_sta.IsOnStaThread)
        {
            var r = _sta.Invoke(() =>
            {
                bool ok = TryStopAndSaveIncaRecordingToFile(fullFilePath, out string m);
                return (ok, m);
            });
            message = r.m;
            return r.ok;
        }

        message = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            message = "尚未連線至 INCA Experiment。";
            return false;
        }

        object? recObj = null;
        try
        {
            string? dir = Path.GetDirectoryName(fullFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string formatTag = fullFilePath.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ? "MDF3" : "MDF4";

            try
            {
                exp.StopRecording(fullFilePath);
            }
            catch
            {
                try
                {
                    exp.StopRecording(fullFilePath, formatTag);
                }
                catch
                {
                    try
                    {
                        exp.StopRecording();
                        exp.SaveRecording(fullFilePath, formatTag);
                    }
                    catch
                    {
                        recObj = exp.GetRecorder();
                        if (recObj is not { } recRaw)
                        {
                            message = "無法取得 INCA Recorder 物件，且 Experiment.StopRecording 失敗。";
                            return false;
                        }
                        dynamic recorder = recRaw;
                        recorder.StopRecording();
                        recorder.SaveRecording(fullFilePath, formatTag);
                    }
                }
            }

            IsIncaRecording = false;
            try { IsMeasuring = Convert.ToBoolean(exp.IsMeasurementRunning()); } catch { }
            message = $"💾 已停錄存檔：{fullFilePath}（INCA 維持 F11 量測狀態）";
            return true;
        }
        catch (Exception ex)
        {
            IsIncaRecording = false;
            message = $"停止並儲存 INCA 錄檔失敗：{ex.Message}";
            return false;
        }
        finally
        {
            SafeReleaseCom(recObj);
        }
    }

    /// <summary>3. 完全停止 INCA 的播放/量測狀態 (等同按下 INCA 的停止鍵)。</summary>
    public void StopIncaHardwareVisualization()
    {
        IsMonitoring = false;
        IsMeasuring = false;
        IsIncaRecording = false;
        if (!IsConnected || _experiment is not { } exp) return;

        try { exp.StopMeasurement(); } catch { }
        try { exp.StopVisualization(); } catch { }
    }

    public bool TryStartMeasurement(out string errorMessage)
    {
        errorMessage = string.Empty;
        if (!IsConnected || _experiment is not { } exp)
        {
            errorMessage = "尚未連線至 INCA Experiment。";
            return false;
        }

        if (IsMeasurementRunning())
        {
            IsMeasuring = true;
            return true;
        }

        try
        {
            var disconnectedModules = new List<string>();
            bool hasAnyActiveDevice = false;

            dynamic? devices = exp.GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (dynamic dev in devArr)
                {
                    string dName = "";
                    string stateStr = "";
                    try { dName = Convert.ToString(dev.GetName()) ?? ""; } catch { }
                    try { stateStr = Convert.ToString(dev.GetState()) ?? ""; } catch { }

                    if (dName.Equals("CalcDev", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (stateStr.Contains("NotConnected", StringComparison.OrdinalIgnoreCase) ||
                        stateStr.Contains("Inactive", StringComparison.OrdinalIgnoreCase))
                    {
                        disconnectedModules.Add($"{dName}: {stateStr}");
                    }
                    else
                    {
                        hasAnyActiveDevice = true;
                    }
                }
            }

            if (!hasAnyActiveDevice)
            {
                errorMessage = $"找不到任何已連線的 ECU 裝置（未就緒：{string.Join(" | ", disconnectedModules)}）。\n請先在 INCA 確認主 ECU (XCP-1) 已轉為綠燈連線狀態。";
                return false;
            }

            Exception? threadEx = null;
            bool callCompleted = false;

            var staThread = new Thread(() =>
            {
                try
                {
                    object? ret = exp.StartMeasurement();
                    if (!IsComCallSuccess(ret))
                        threadEx = new InvalidOperationException($"INCA StartMeasurement 回傳失敗：{GetIncaToolError(exp)}");
                    callCompleted = true;
                }
                catch (Exception ex)
                {
                    threadEx = ex;
                    callCompleted = true;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            if (!staThread.Join(TimeSpan.FromMilliseconds(2500)) || !callCompleted)
            {
                errorMessage = "INCA 啟動量測逾時（超過 2.5 秒未回應），請檢查 INCA 視窗是否有硬體錯誤提示框。";
                return false;
            }

            if (threadEx != null)
            {
                errorMessage = threadEx.Message;
                return false;
            }

            if (disconnectedModules.Count > 0)
                errorMessage = $"已啟動量測（略過未連線模組：{string.Join(", ", disconnectedModules)}）";

            IsMeasuring = true;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"INCA 啟動量測發生例外：{ex.Message}";
            return false;
        }
    }

    public void StartMeasurement()
    {
        if (!TryStartMeasurement(out string err) && !string.IsNullOrEmpty(err))
            throw new InvalidOperationException(err);
    }

    public void StopMeasurement()
    {
        if (IsConnected && IsMeasurementRunning())
            _experiment!.StopMeasurement();
        IsMeasuring = false;
    }

    /// <summary>
    /// 針對單一變數名稱向 INCA 查詢是否存在（支援 XCP / ES650 / ES410 / ES415 / CalcDev），避免全量掃描導致 x86 OOM。
    /// </summary>
    public bool TryValidateMeasureChannel(string name, out string resolvedName, out string deviceName, out string unit)
    {
        resolvedName = name.Trim();
        deviceName = "INCA";
        unit = "-";
        if (!IsConnected || _experiment is not { } exp || string.IsNullOrWhiteSpace(resolvedName))
            return false;

        // 0. 優先命中連線/快取時已建立的精準對照表，完全省去多次 COM 試探與 GetAllDevices() 掃描
        if (_cleanNameToIncaFullName.TryGetValue(resolvedName, out string? mappedFull))
        {
            int sIdx = mappedFull.IndexOf('\\');
            resolvedName = sIdx > 0 ? mappedFull[..sIdx].Trim() : resolvedName;
            deviceName = sIdx > 0 ? mappedFull[(sIdx + 1)..].Trim() : "XCP:1";
            return true;
        }

        string[] candidates = new[]
        {
            resolvedName,
            resolvedName.ToLowerInvariant(),
            resolvedName.ToUpperInvariant()
        }.Distinct().ToArray();

        object? elemObj = null;
        object? devObj = null;
        try
        {
            // 1. 直接從 Experiment 頂層尋找
            foreach (string cand in candidates)
            {
                try { elemObj = exp.GetMeasureElement(cand); } catch { }
                if (elemObj != null)
                {
                    resolvedName = cand;
                    break;
                }
            }

            // 2. 若找不到，逐一掃描所有裝置 (XCP:1, CalcDev, ES650, ES415)
            if (elemObj == null)
            {
                dynamic? devices = exp.GetAllDevices();
                if (devices is Array devArr)
                {
                    foreach (dynamic dev in devArr)
                    {
                        string dName = "";
                        try { dName = Convert.ToString(dev.GetName()) ?? ""; } catch { }

                        foreach (string cand in candidates)
                        {
                            // 2a. 正確格式為 "變數名\裝置名"，例如 "fra_w\XCP:1"
                            if (!string.IsNullOrEmpty(dName))
                            {
                                try { elemObj = exp.GetMeasureElement($"{cand}\\{dName}"); } catch { }
                            }

                            // 2b. 直接呼叫裝置物件的 GetMeasureElement
                            if (elemObj == null)
                            {
                                try { elemObj = dev.GetMeasureElement(cand); } catch { }
                            }

                            // 2c. 查詢裝置對應的 A2L 資料庫並自動掛載進 Experiment
                            if (elemObj == null)
                            {
                                object? dbObj = null;
                                object? dbElemObj = null;
                                try
                                {
                                    dbObj = dev.GetDatabase();
                                    if (dbObj is { } dbRaw)
                                    {
                                        dynamic dbDyn = dbRaw;
                                        dbElemObj = dbDyn.GetMeasureElement(cand);
                                        if (dbElemObj != null)
                                        {
                                            exp.AddMeasureElement(dbElemObj);
                                            if (!string.IsNullOrEmpty(dName))
                                            {
                                                try { elemObj = exp.GetMeasureElement($"{cand}\\{dName}"); } catch { }
                                            }
                                            if (elemObj == null)
                                            {
                                                try { elemObj = exp.GetMeasureElement(cand); } catch { }
                                            }
                                            elemObj ??= dbElemObj;
                                            if (ReferenceEquals(elemObj, dbElemObj))
                                                dbElemObj = null;
                                        }
                                    }
                                }
                                catch { }
                                finally
                                {
                                    SafeReleaseCom(dbElemObj);
                                    SafeReleaseCom(dbObj);
                                }
                            }

                            if (elemObj != null)
                            {
                                resolvedName = cand;
                                if (!string.IsNullOrEmpty(dName)) deviceName = dName;
                                break;
                            }
                        }

                        if (elemObj != null) break;
                    }
                }
            }

            if (elemObj == null) return false;

            dynamic el = elemObj;
            try
            {
                devObj = el.GetDevice();
                if (devObj != null)
                {
                    dynamic devDyn = devObj;
                    deviceName = Convert.ToString(devDyn.GetName()) ?? deviceName;
                }
            }
            catch { }

            try { unit = Convert.ToString(el.GetUnit()) ?? "-"; } catch { }

            // 以 INCA 實際識別的正確大小寫名稱存入快取
            _measElementCache[resolvedName] = el;
            _missingElements.Remove(resolvedName);
            elemObj = null; // 交由 _measElementCache 管理生命週期，先不釋放
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeReleaseCom(devObj);
            SafeReleaseCom(elemObj);
        }
    }

    /// <summary>
    /// 單次輪詢指定 activePollNames 與已勾選的 Watch 變數，並同步更新 EcuState，確保高通道數下輪詢速度 < 20ms。
    /// </summary>
    public void PollLiveAndWatch(
        EcuState state,
        IEnumerable<Mse8EcuSimulator.Services.DaqChannelItem> channels,
        ISet<string> activePollNames,
        double elapsedSec)
    {
        if (!IsConnected || _experiment == null || !IsMeasurementRunning())
            return;

        state.SimTimeSeconds = elapsedSec;
        var snapshotMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var ch in channels)
        {
            if (!ch.IsSelected && !activePollNames.Contains(ch.Name))
                continue;

            if (TryReadMeasure(ch.Name, out double val))
            {
                ch.UpdateLiveSample(val, "✔ 線上");
                snapshotMap[ch.Name] = val;
            }
            else
            {
                ch.LinkStatus = "無此變數";
            }
        }

        ApplySnapshotToState(state, snapshotMap, elapsedSec);
    }

    public void ApplySnapshotToState(
        EcuState state,
        IReadOnlyDictionary<string, double> snapshotMap,
        double elapsedSec)
    {
        state.SimTimeSeconds = elapsedSec;
        if (snapshotMap.TryGetValue("nmot_w", out double rpm)) state.nmot_w = rpm;
        if (snapshotMap.TryGetValue("nsol_dyn_w", out double nsol)) state.nsol_dyn_w = nsol;
        if (snapshotMap.TryGetValue("wdkba_w", out double tps)) state.wdkba_w = tps;
        if (snapshotMap.TryGetValue("osllst_w", out double isc)) state.osllst_w = isc;
        if (snapshotMap.TryGetValue("rl_w", out double rl)) state.rl_w = rl;
        if (snapshotMap.TryGetValue("ml_w", out double ml)) state.ml_w = ml;
        if (snapshotMap.TryGetValue("psxzs_w", out double ps)) state.psxzs_w = ps;
        if (snapshotMap.TryGetValue("zwout", out double zw)) state.zwout = zw;
        if (snapshotMap.TryGetValue("etazwist", out double eta)) state.etazwist = eta;
        if (snapshotMap.TryGetValue("tieff_w", out double ti)) state.tieff_w = ti;
        if (snapshotMap.TryGetValue("usvkl_w", out double uo2)) state.usvkl_w = uo2;
        if (snapshotMap.TryGetValue("fr_w", out double fr)) state.fr_w = fr;
        if (snapshotMap.TryGetValue("fri", out double fri)) state.fri = fri;
        if (snapshotMap.TryGetValue("frp", out double frp)) state.frp = frp;
        if (snapshotMap.TryGetValue("rkukg_w", out double rkukg)) state.rkukg_w = rkukg;
        if (snapshotMap.TryGetValue("fstns", out double fstns)) state.fstns = fstns;
        if (snapshotMap.TryGetValue("fwl", out double fwl)) state.fwl = fwl;
        if (snapshotMap.TryGetValue("EngDa_tEng", out double ect)) state.EngDa_tEng = ect;
        if (snapshotMap.TryGetValue("tans", out double iat)) state.tans = iat;
        if (snapshotMap.TryGetValue("VehV_v", out double spd)) state.VehV_v = spd;
        if (snapshotMap.TryGetValue("miist_w", out double miist)) state.miist_w = miist;
        if (snapshotMap.TryGetValue("mdver_w", out double mdver)) state.mdver_w = mdver;
        if (snapshotMap.TryGetValue("dzw_kr", out double dzwKr)) state.dzw_kr = dzwKr;

        if (snapshotMap.TryGetValue("B_ll", out double bLl)) state.B_ll = bLl > 0.5;
        if (snapshotMap.TryGetValue("b_lr", out double bLr)) state.b_lr = bLr > 0.5;
        if (snapshotMap.TryGetValue("B_sa", out double bSa)) state.B_sa = bSa > 0.5;
        if (snapshotMap.TryGetValue("B_vl", out double bVl)) state.B_vl = bVl > 0.5;

        state.B_stend = state.nmot_w > 400.0;
        state.B_st = !state.B_stend && state.nmot_w > 30.0;
    }

    public void BeginPollRound() => _slowProbedThisRound = false;

    public bool TryReadMeasure(string name, out double value)
        => TryReadMeasure(name, out value, out _);

    public bool TryReadMeasure(string name, out double value, out long elapsedMs)
    {
        value = 0.0;
        elapsedMs = 0;
        // 只要按下了本程式的「啟動監控」，且已連線 INCA，就背景讀取數值（不干涉 INCA 錄製狀態）
        if (!IsConnected || !IsMonitoring || _experiment is not { } exp || string.IsNullOrWhiteSpace(name))
            return false;

        string key = name.Trim();
        if (_missingElements.Contains(key) || _inactiveElements.Contains(key))
            return false;

        // 1. 透過 INCA 官方 GetAllActiveMeasureLabels() 快速過濾 NotInUse 變數，0ms 略過絕不觸發 2.1 秒 Error #54
        if (_activeMeasureLabels.Count == 0 && (DateTime.UtcNow - _lastActiveLabelsRefreshUtc).TotalSeconds > 2.0)
            RefreshActiveMeasureLabels();

        if (_activeMeasureLabels.Count > 0 && !_activeMeasureLabels.Contains(key))
        {
            LastReadError = $"{key}: 未在 INCA Measure Window 啟用 (NotInUse)";
            return false;
        }

        // 若該變數曾連續超時或失敗，依退避計數降頻，不拖垮高速通道
        if (_slowSkipCounter.TryGetValue(key, out int skip) && skip > 0)
        {
            _slowSkipCounter[key] = skip - 1;
            return false;
        }

        // 錯開慢速通道重試：同一輪最多只探測 1 個曾慢速/失敗的通道，避免多通道同時重試造成週期性卡頓
        if (_slowBackoffLevel.ContainsKey(key))
        {
            if (_slowProbedThisRound)
                return false;
            _slowProbedThisRound = true;
        }

        long startTs = System.Diagnostics.Stopwatch.GetTimestamp();

        // 2. 快取持久 MeasureDataItem (MeasureScalarData) 句柄：每輪僅需 1 次 COM 呼叫，零 RCW 建置與釋放開銷
        if (!_measDataItemCache.TryGetValue(key, out var handle))
        {
            if (!_measElementCache.TryGetValue(key, out dynamic? elem) || elem is not { } validElem)
            {
                if (_cleanNameToIncaFullName.Count > 0 && !_cleanNameToIncaFullName.ContainsKey(key) && !key.Contains('\\'))
                {
                    _missingElements.Add(key);
                    LastReadError = $"Experiment 中無此量測元件: {key}";
                    return false;
                }

                try { elem = exp.GetMeasureElement(key); } catch { elem = null; }

                if (elem is null && _cleanNameToIncaFullName.TryGetValue(key, out string? mapped) &&
                    !string.Equals(mapped, key, StringComparison.OrdinalIgnoreCase))
                {
                    try { elem = exp.GetMeasureElement(mapped); } catch { elem = null; }
                }

                if (elem == null && !key.Contains('\\'))
                {
                    try { elem = exp.GetMeasureElement($"{key}\\XCP:1"); } catch { elem = null; }
                }

                if (elem is not { } foundElem)
                {
                    _missingElements.Add(key);
                    LastReadError = $"找不到量測元件: {key}";
                    return false;
                }
                validElem = foundElem;
                _measElementCache[key] = validElem;
            }

            object? diObj = null;
            try
            {
                diObj = validElem.GetValue();
                if (diObj == null)
                {
                    LastReadError = $"{key}: GetValue() 回傳 null";
                    return false;
                }

                dynamic diDyn = diObj;
                string rate = string.Empty;
                string physType = string.Empty;
                try { rate = Convert.ToString(diDyn.GetCurrentAcquisitionRate()) ?? string.Empty; } catch { }
                try { physType = Convert.ToString(diDyn.GetPhysType()) ?? string.Empty; } catch { }

                // 判斷是否為曲軸/段同步 Raster（如 segment synchronous）：引擎未發動 (RPM=0) 時無觸發事件，呼叫 GetDoublePhysValue 會阻塞 ~2.2 秒
                bool isEngineSync = !string.IsNullOrEmpty(rate) &&
                    !rate.Contains("time", StringComparison.OrdinalIgnoreCase) &&
                    (rate.Contains("segment", StringComparison.OrdinalIgnoreCase) ||
                     rate.Contains("synch", StringComparison.OrdinalIgnoreCase) ||
                     rate.Contains("crank", StringComparison.OrdinalIgnoreCase) ||
                     rate.Contains("tooth", StringComparison.OrdinalIgnoreCase) ||
                     rate.Contains("combust", StringComparison.OrdinalIgnoreCase));

                // 依官方 GetPhysType() 決定讀取介面：char/int/bool 直接呼叫 GetImplValue()，避免 WrongResultTypeException
                bool useImpl = !string.IsNullOrEmpty(physType) &&
                    !physType.Contains("real", StringComparison.OrdinalIgnoreCase) &&
                    !physType.Contains("double", StringComparison.OrdinalIgnoreCase) &&
                    !physType.Contains("float", StringComparison.OrdinalIgnoreCase);

                handle = new CachedMeasureHandle
                {
                    DataItemCom = diObj,
                    AcquisitionRate = rate,
                    PhysType = physType,
                    IsEngineSyncRaster = isEngineSync,
                    UseImplValue = useImpl
                };
                _measDataItemCache[key] = handle;
                diObj = null; // 交由 _measDataItemCache 託管生命週期
            }
            catch (Exception ex)
            {
                SafeReleaseCom(diObj);
                LastReadError = $"{key}: 建立 MeasureDataItem 失敗: {ex.Message}";
                return false;
            }
        }

        // 3. 引擎未發動 (RPM < 10) 時，直接 0ms 略過 segment synchronous 通道（如 B_sa / B_syn），發動後自動恢復讀取
        if (handle.IsEngineSyncRaster && _lastKnownRpm < 10.0)
        {
            LastReadError = $"{key}: 等待引擎發動 ({handle.AcquisitionRate})";
            return false;
        }

        try
        {
            dynamic di = handle.DataItemCom;
            try
            {
                value = handle.UseImplValue
                    ? Convert.ToDouble(di.GetImplValue())
                    : Convert.ToDouble(di.GetDoublePhysValue());
            }
            catch (Exception typeEx) when (!handle.UseImplValue &&
                typeEx.Message.Contains("WrongResultType", StringComparison.OrdinalIgnoreCase))
            {
                value = Convert.ToDouble(di.GetImplValue());
                handle.UseImplValue = true;
            }

            if (string.Equals(key, "nmot_w", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "nmot", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("nmot_w\\", StringComparison.OrdinalIgnoreCase))
            {
                _lastKnownRpm = value;
            }

            elapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            LastReadError = string.Empty;

            // 需連續 3 次超過 50ms 才視為非高速 DAQ 通道並退避隔離，避免單次 INCA 拍頻抖動誤殺健康通道
            if (elapsedMs > 50)
            {
                int slowStreak = _consecutiveSlowCount.TryGetValue(key, out int s) ? s + 1 : 1;
                _consecutiveSlowCount[key] = slowStreak;
                if (slowStreak >= 3)
                {
                    int lvl = _slowBackoffLevel.TryGetValue(key, out int prev) ? Math.Min(prev + 1, 3) : 1;
                    _slowBackoffLevel[key] = lvl;
                    _slowSkipCounter[key] = lvl == 1 ? 150 : (lvl == 2 ? 300 : 600);
                }
            }
            else
            {
                _consecutiveSlowCount.Remove(key);
                _slowSkipCounter.Remove(key);
                _slowBackoffLevel.Remove(key);
            }

            return true;
        }
        catch (Exception ex)
        {
            elapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            _validateTickCounter = 0; // 發生異常時下輪立即驗證 IsMeasurementRunning
            if (IsMeasuring &&
                (ex.Message.Contains("Error #54", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("action failed", StringComparison.OrdinalIgnoreCase)))
            {
                // INCA Measure Window 未啟用或無資料 (Error #54 阻塞 ~2.1 秒)，本輪監控期間直接永久隔離，不再重試造成卡頓
                _inactiveElements.Add(key);
                LastReadError = $"{key}: 無即時採樣資料 (Error #54)";
                return false;
            }
            int lvl = _slowBackoffLevel.TryGetValue(key, out int prev) ? Math.Min(prev + 1, 3) : 1;
            _slowBackoffLevel[key] = lvl;
            _slowSkipCounter[key] = lvl == 1 ? 150 : (lvl == 2 ? 300 : 600);
            LastReadError = $"{key}: {ex.Message}";
            return false;
        }
    }

    // =========================================================================
    // 內部輔助與 COM 資源管理
    // =========================================================================
    /// <summary>由本機快取還原「純標定參數名稱 -> INCA 完整名稱 (含精確大小寫與裝置路徑)」對照表。</summary>
    public void RestoreCalNameMappings(IEnumerable<(string Name, string FullIncaName)> mappings)
    {
        _calCleanNameToFullName.Clear();
        foreach (var (name, fullName) in mappings)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            string effectiveFull = string.IsNullOrWhiteSpace(fullName) ? name : fullName;
            if (!_calCleanNameToFullName.ContainsKey(name) ||
                effectiveFull.Contains("XCP", StringComparison.OrdinalIgnoreCase))
            {
                _calCleanNameToFullName[name] = effectiveFull;
            }
            _calCleanNameToFullName[effectiveFull] = effectiveFull;
        }
    }

    public string GetCalibrationFullIncaName(string cleanName)
        => _calCleanNameToFullName.TryGetValue(cleanName, out string? full) ? full : cleanName;

    private object? TryResolveCalibrationElementCom(dynamic exp, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string key = name.Trim();
        object? elObj = null;

        try { elObj = exp.GetCalibrationElement(key); } catch { }
        if (elObj == null && _calCleanNameToFullName.TryGetValue(key, out string? mappedCal) &&
            !string.Equals(mappedCal, key, StringComparison.Ordinal))
        {
            try { elObj = exp.GetCalibrationElement(mappedCal); } catch { }
        }
        if (elObj == null && !key.Contains('\\'))
        {
            try { elObj = exp.GetCalibrationElement($"{key}\\XCP:1"); } catch { }
        }
        if (elObj == null)
        {
            // INCA 官方不分大小寫查詢 API（解決 DCM 大寫名如 IP_MAF_MAP_AMP_INSYBK[0] 對不到小寫 A2L 的問題）
            string bare = key.Contains('\\') ? key[..key.IndexOf('\\')].Trim() : key;
            try
            {
                object? ciObj = exp.GetExperimentElementForCaseInsensitiveLabel(bare);
                if (ciObj != null)
                {
                    bool isCal = false;
                    try { isCal = Convert.ToBoolean(((dynamic)ciObj).IsCalibrationElement()); } catch { }
                    if (isCal)
                    {
                        elObj = ciObj;
                        try
                        {
                            string realName = Convert.ToString(((dynamic)ciObj).GetName()) ?? bare;
                            if (!string.IsNullOrWhiteSpace(realName))
                                _calCleanNameToFullName[key] = realName;
                        }
                        catch { }
                    }
                    else
                    {
                        SafeReleaseCom(ciObj);
                    }
                }
            }
            catch { }
        }

        return elObj;
    }

    private dynamic GetCalibrationElement(string name)
    {
        if (_calElementCache.TryGetValue(name, out dynamic? cached) && cached is { } hit)
            return hit;

        object? elem = TryResolveCalibrationElementCom(_experiment!, name);
        if (elem == null)
            throw new KeyNotFoundException($"在目前 INCA Experiment 中找不到標定參數：{name}");

        _calElementCache[name] = elem;
        return elem;
    }

    private void EnsureConnected()
    {
        if (!IsConnected || _experiment == null)
            throw new InvalidOperationException("尚未連線至 ETAS INCA Experiment。");
    }

    private void SyncLocalScalar(string name, double value)
    {
        if (_localMirror.Document.Parameters.TryGetValue(name, out var p))
            p.ScalarValue = value;
    }

    private void SyncLocalCurve1D(string name, double[] values)
    {
        if (_localMirror.Document.Parameters.TryGetValue(name, out var p) && p.Values1D.Length == values.Length)
            Array.Copy(values, p.Values1D, values.Length);
    }

    private void SyncLocalMap2D(string name, double[,] values)
    {
        if (_localMirror.Document.Parameters.TryGetValue(name, out var p) &&
            p.Values2D.GetLength(0) == values.GetLength(0) &&
            p.Values2D.GetLength(1) == values.GetLength(1))
        {
            Array.Copy(values, p.Values2D, values.Length);
        }
    }

    private static double[] ConvertTo1DArray(object raw)
    {
        if (raw is double[] dArr) return (double[])dArr.Clone();
        if (raw is Array arr)
        {
            double[] res = new double[arr.Length];
            int idx = 0;
            foreach (var item in arr)
                res[idx++] = Convert.ToDouble(item);
            return res;
        }
        return new[] { Convert.ToDouble(raw) };
    }

    private static double[,] ConvertTo2DArray(object raw, bool transpose)
    {
        if (raw is Array arr && arr.Rank == 2)
        {
            int d0 = arr.GetLength(0);
            int d1 = arr.GetLength(1);
            int lb0 = arr.GetLowerBound(0);
            int lb1 = arr.GetLowerBound(1);

            double[,] res = transpose ? new double[d1, d0] : new double[d0, d1];
            for (int r = 0; r < d0; r++)
            {
                for (int c = 0; c < d1; c++)
                {
                    object? rawCell = arr.GetValue(lb0 + r, lb1 + c);
                    double v = rawCell != null ? Convert.ToDouble(rawCell) : 0.0;
                    if (transpose) res[c, r] = v;
                    else res[r, c] = v;
                }
            }
            return res;
        }
        if (raw is Array jagged && jagged.Rank == 1 && jagged.Length > 0 && jagged.GetValue(jagged.GetLowerBound(0)) is Array firstRow)
        {
            int d0 = jagged.Length;
            int d1 = firstRow.Length;
            int lb0 = jagged.GetLowerBound(0);
            double[,] res = transpose ? new double[d1, d0] : new double[d0, d1];
            for (int r = 0; r < d0; r++)
            {
                if (jagged.GetValue(lb0 + r) is not Array rowArr) continue;
                int lb1 = rowArr.GetLowerBound(0);
                int cols = Math.Min(d1, rowArr.Length);
                for (int c = 0; c < cols; c++)
                {
                    object? rawCell = rowArr.GetValue(lb1 + c);
                    double v = rawCell != null ? Convert.ToDouble(rawCell) : 0.0;
                    if (transpose) res[c, r] = v;
                    else res[r, c] = v;
                }
            }
            return res;
        }
        throw new InvalidOperationException("INCA 回傳的 2D Map 格式非預期二維陣列。");
    }

    private static double[,] Transpose(double[,] src)
    {
        int rows = src.GetLength(0);
        int cols = src.GetLength(1);
        double[,] dst = new double[cols, rows];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                dst[c, r] = src[r, c];
        return dst;
    }

    private static void SafeReleaseCom(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); }
            catch { /* 忽略已釋放物件 */ }
        }
    }

    [ComImport, Guid("00020400-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDispatchRaw
    {
        int GetTypeInfoCount(out int pctinfo);
        int GetTypeInfo(int iTInfo, int lcid, out ITypeInfo ppTInfo);
    }

    public static string DumpComMethods(object? comObj)
    {
        if (comObj is not IDispatchRaw disp) return "(不支援 IDispatch)";
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            disp.GetTypeInfo(0, 0, out ITypeInfo? typeInfo);
            if (typeInfo == null) return "(無法取得 ITypeInfo)";
            typeInfo.GetTypeAttr(out IntPtr pAttr);
            try
            {
                var attr = Marshal.PtrToStructure<TYPEATTR>(pAttr);
                for (int i = 0; i < attr.cFuncs; i++)
                {
                    typeInfo.GetFuncDesc(i, out IntPtr pFunc);
                    try
                    {
                        var func = Marshal.PtrToStructure<FUNCDESC>(pFunc);
                        typeInfo.GetDocumentation(func.memid, out string funcName, out _, out _, out _);
                        if (!string.IsNullOrEmpty(funcName))
                            names.Add($"{funcName}({func.cParams})");
                    }
                    finally { typeInfo.ReleaseFuncDesc(pFunc); }
                }
            }
            finally { typeInfo.ReleaseTypeAttr(pAttr); }
        }
        catch (Exception ex) { return $"(反射失敗: {ex.Message})"; }

        return string.Join(", ", names);
    }

    public void Dispose()
    {
        Disconnect();
        _sta.Dispose();
    }
}
