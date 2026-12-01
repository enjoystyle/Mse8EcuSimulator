using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Threading;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Parsers;

namespace Mse8EcuSimulator.Targets;

public enum IncaRecordFormat
{
    MDF3_DAT, // *.dat
    MDF4_MF4  // *.mf4
}

public sealed record DiscoveredMeasureInfo(string Name, string DeviceName, string Unit);

public readonly record struct CalibrationLimitsInfo(
    double HardMin,
    double HardMax,
    double WeakMin,
    double WeakMax,
    double MinIncrement);

/// <summary>
/// ETAS INCA 7.2.4 COM-API 標定與量測目標 (x86 STA Late-Binding)。
/// 透過 ProgID "Inca.Inca" 連接開啟中的 Experiment，無需在開發機安裝 Interop.Inca.dll 即可編譯。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class IncaComTarget : ICalibrationTarget, IDisposable
{
    private readonly CalibrationData _localMirror;
    private readonly Dictionary<string, dynamic> _calElementCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, dynamic?> _measElementCache = new(StringComparer.OrdinalIgnoreCase);

    private dynamic? _inca;
    private dynamic? _experiment;
    private dynamic? _expEnvironment;

    public string TargetName => IsConnected ? $"INCA Online ({ExperimentName})" : "INCA Online (未連線)";
    public bool IsConnected { get; private set; }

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
            }
            catch
            {
                ExperimentName = "Opened Experiment";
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
            string devSummary = DeviceNames.Count > 0 ? string.Join(", ", DeviceNames) : "未偵測到裝置";
            return $"已連線 INCA Experiment: {ExperimentName} | Devices: {devSummary}";
        }
        catch
        {
            Disconnect();
            throw;
        }
    }

    public void Disconnect()
    {
        IsConnected = false;
        ExperimentName = string.Empty;
        WorkspaceName = string.Empty;
        DeviceNames.Clear();

        foreach (var item in _calElementCache.Values)
            SafeReleaseCom(item);
        _calElementCache.Clear();

        foreach (var item in _measElementCache.Values)
            SafeReleaseCom(item);
        _measElementCache.Clear();

        SafeReleaseCom(_expEnvironment);
        SafeReleaseCom(_experiment);
        SafeReleaseCom(_inca);

        _expEnvironment = null;
        _experiment = null;
        _inca = null;
    }

    // =========================================================================
    // 2. ICalibrationTarget 標定讀寫實作 (對應 INCA 7.2.4 CalibrationDataItem)
    // =========================================================================
    public double ReadScalar(string name)
    {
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
            // 若本身已是底層 Value 物件則直接取物理值
            return calObj.GetDoublePhysValue();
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
                bool ok = TryInvokeSetPhysValue(innerObj, value, errors);

                if (!ok && value is double[,] d2)
                    ok = TryInvokeSetPhysValue(innerObj, ToObjectArray2D(d2), errors);
                else if (!ok && value is double[] d1)
                    ok = TryInvokeSetPhysValue(innerObj, ToObjectArray1D(d1), errors);

                if (!ok && value is double[,] d2Cell)
                    ok = TrySetCellsIndividually(innerObj, d2Cell, errors);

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

    private static bool TrySetCellsIndividually(object innerObj, double[,] grid, List<string> errors)
    {
        dynamic innerDyn = innerObj;
        try
        {
            int rows = grid.GetLength(0);
            int cols = grid.GetLength(1);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    object? ret = innerDyn.SetDoublePhysValue(r, c, grid[r, c]);
                    if (!IsComCallSuccess(ret))
                    {
                        errors.Add($"SetDoublePhysValue({r},{c}) 返回 false");
                        return false;
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            errors.Add($"SetDoublePhysValue(r,c,val): {ex.Message}");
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
        if (!IsConnected || _experiment == null) return false;
        try { return Convert.ToBoolean(_experiment.IsMeasurementRunning()); }
        catch { return false; }
    }

    public bool StartIncaRecorder()
    {
        if (!IsConnected || _experiment == null) return false;
        object? recObj = null;
        try
        {
            recObj = _experiment.GetRecorder();
            if (recObj == null) return false;
            dynamic recorder = recObj;
            recorder.StartRecording();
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
        if (!IsConnected || _experiment == null) return false;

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
                recObj = _experiment.GetRecorder();
                if (recObj != null)
                {
                    dynamic recorder = recObj;
                    recorder.StopRecording();
                    recorder.SaveRecording(savedFullPath, formatId);
                    return true;
                }
            }
            catch
            {
                measObj = _experiment.GetMeasurement();
                if (measObj != null)
                {
                    dynamic meas = measObj;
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
        if (!IsConnected || _experiment == null)
        {
            detail = "尚未連線至 INCA Experiment";
            return false;
        }

        try
        {
            dynamic? devices = _experiment.GetAllDevices();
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

    public void StartMeasurement()
    {
        EnsureConnected();
        if (IsMeasurementRunning()) return;

        // 1. 預檢：若 ES582 / XCP 尚未初始化連線，直接阻擋，絕不呼叫阻塞式的 _experiment.StartMeasurement()
        if (!IsHardwareInitialized(out string hwDetail))
        {
            throw new InvalidOperationException(
                $"偵測到硬體尚未連線（{hwDetail}），已取消啟動量測以避免 INCA 凍結。\n\n" +
                $"請先在 INCA 確認 ES582 已連接並完成硬體初始化（狀態轉綠燈）後再啟動量測。");
        }

        // 2. 即使通過預檢，仍透過逾時保護執行 StartMeasurement，防止拔線瞬間卡死 WPF UI
        Exception? threadEx = null;
        bool callCompleted = false;

        var staThread = new Thread(() =>
        {
            try
            {
                object? ret = _experiment!.StartMeasurement();
                if (!IsComCallSuccess(ret))
                    threadEx = new InvalidOperationException($"INCA StartMeasurement 回傳失敗：{GetIncaToolError(_experiment)}");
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
            throw new TimeoutException("INCA 啟動量測逾時（超過 2.5 秒未回應），請檢查 INCA 視窗是否有硬體錯誤提示框。");
        }

        if (threadEx != null)
            throw threadEx;
    }

    public void StopMeasurement()
    {
        if (IsConnected && IsMeasurementRunning())
            _experiment!.StopMeasurement();
    }

    /// <summary>
    /// 針對單一變數名稱向 INCA 查詢是否存在（支援 XCP / ES650 / ES410 / ES415 / CalcDev），避免全量掃描導致 x86 OOM。
    /// </summary>
    public bool TryValidateMeasureChannel(string name, out string resolvedName, out string deviceName, out string unit)
    {
        resolvedName = name.Trim();
        deviceName = "INCA";
        unit = "-";
        if (!IsConnected || _experiment == null || string.IsNullOrWhiteSpace(resolvedName))
            return false;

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
                try { elemObj = _experiment.GetMeasureElement(cand); } catch { }
                if (elemObj != null)
                {
                    resolvedName = cand;
                    break;
                }
            }

            // 2. 若找不到，逐一掃描所有裝置 (XCP:1, CalcDev, ES650, ES415)
            if (elemObj == null)
            {
                dynamic? devices = _experiment.GetAllDevices();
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
                                try { elemObj = _experiment.GetMeasureElement($"{cand}\\{dName}"); } catch { }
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
                                    if (dbObj != null)
                                    {
                                        dynamic dbDyn = dbObj;
                                        dbElemObj = dbDyn.GetMeasureElement(cand);
                                        if (dbElemObj != null)
                                        {
                                            _experiment.AddMeasureElement(dbElemObj);
                                            if (!string.IsNullOrEmpty(dName))
                                            {
                                                try { elemObj = _experiment.GetMeasureElement($"{cand}\\{dName}"); } catch { }
                                            }
                                            if (elemObj == null)
                                            {
                                                try { elemObj = _experiment.GetMeasureElement(cand); } catch { }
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

        // 從剛讀到的快取字典直接對應回 EcuState (零額外 COM 呼叫)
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

    public bool TryReadMeasure(string name, out double value)
    {
        value = 0.0;
        if (!IsConnected || _experiment == null) return false;

        if (!_measElementCache.TryGetValue(name, out dynamic? elem))
        {
            try
            {
                elem = _experiment.GetMeasureElement(name);
            }
            catch
            {
                elem = null;
            }

            if (elem == null && !name.Contains('\\'))
            {
                try
                {
                    elem = _experiment.GetMeasureElement($"{name}\\XCP:1");
                }
                catch
                {
                    elem = null;
                }
            }

            _measElementCache[name] = elem;
        }

        if (elem == null) return false;

        dynamic? mVal = null;
        try
        {
            mVal = elem.GetValue();
            if (mVal == null) return false;
            value = Convert.ToDouble(mVal.GetDoublePhysValue());
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeReleaseCom(mVal);
        }
    }

    // =========================================================================
    // 內部輔助與 COM 資源管理
    // =========================================================================
    private dynamic GetCalibrationElement(string name)
    {
        if (_calElementCache.TryGetValue(name, out dynamic? cached) && cached != null)
            return cached;

        object? elem = _experiment!.GetCalibrationElement(name);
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

    public void Dispose() => Disconnect();
}
