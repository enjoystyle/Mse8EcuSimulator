using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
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

    private StaThreadDispatcher _sta = new();
    private dynamic? _inca;
    private dynamic? _experiment;

    public Task<T> RunOnStaAsync<T>(Func<T> func) => _sta.RunAsync(func);
    private dynamic? _expEnvironment;
    private string _boundExperimentName = string.Empty;
    private int _consecutiveValidateFails;
    private int _consecutiveAliveFails;
    private DateTime _connectedUtc = DateTime.MinValue;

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

            string realExpName = TryReadComObjectName((object)_experiment);
            if (string.IsNullOrWhiteSpace(realExpName))
            {
                realExpName = TryReadActiveExperimentNameFromDb(_inca);
            }
            ExperimentName = !string.IsNullOrWhiteSpace(realExpName) ? realExpName : "Opened Experiment";
            _boundExperimentName = realExpName;
            try
            {
                _expEnvironment = _inca.GetOpenedExperimentEnvironment();
            }
            catch { }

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
            _connectedUtc = DateTime.UtcNow;
            _consecutiveValidateFails = 0;
            _consecutiveAliveFails = 0;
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

    // =========================================================================
    // 1b. 智慧 INCA 啟動器與雙模式連線 (資料庫掃描 / 自動開啟 Experiment / 切換 Dataset)
    // =========================================================================
    public sealed record IncaExperimentEntry(
        string Name,
        string FolderPath,
        string FullDbPath,
        string ItemKind = "Experiment",
        string DefaultProjectName = "",
        string DefaultDatasetName = "",
        string ItemStamp = "",
        bool BindingResolved = false,
        string DefaultExperimentName = "");
    public sealed record IncaDatasetEntry(string Name, string FullDbPath);
    public sealed record IncaProjectEntry(
        string Name,
        string FolderPath,
        string FullDbPath,
        List<IncaDatasetEntry> Datasets,
        string ItemStamp = "");

    public sealed class IncaDatabaseTreeInfo
    {
        public int CacheSchemaVersion { get; set; } = 9;
        public string DirectoryFingerprint { get; set; } = string.Empty;
        public string CurrentDatabaseName { get; set; } = string.Empty;
        public List<string> RegisteredDatabases { get; set; } = new();
        public List<string> MruFolders { get; set; } = new();
        public List<IncaExperimentEntry> Experiments { get; set; } = new();
        public List<IncaProjectEntry> Projects { get; set; } = new();

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsIncrementalResult { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public int DeltaUpdatedCount { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public int DeltaAddedCount { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public int DeltaRemovedCount { get; set; }
    }

    private const string IncaOidAlphabet = "0123456789abcdefghijklmnopqrstuv";

    /// <summary>
    /// 第一層快篩：遞迴遍歷資料庫實體目錄下所有有效檔案（排除 *.lck / *.tmp / *.swp），計算有效檔案總數與所有檔案 LastWriteTimeUtc/Length 雜湊與最大值（純 NTFS 查詢約 20ms）。
    /// </summary>
    public string ComputeDatabaseDirectoryFingerprint(string? dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            return string.Empty;

        string dir = dbPath.Trim();
        if (!Directory.Exists(dir))
            return string.Empty;

        try
        {
            var di = new DirectoryInfo(dir);
            long maxTicks = di.LastWriteTimeUtc.Ticks;
            int validCount = 0;
            long totalBytes = 0;
            ulong fnv = 14695981039346656037UL;
            var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

            foreach (var f in di.EnumerateFiles("*", enumOpts))
            {
                string ext = f.Extension;
                if (string.Equals(ext, ".lck", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".tmp", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".swp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                validCount++;
                long t = 0;
                long len = 0;
                try
                {
                    t = f.LastWriteTimeUtc.Ticks;
                    len = f.Length;
                }
                catch { }

                if (t > maxTicks) maxTicks = t;
                totalBytes += len;

                string token = $"{f.Name}|{t}|{len}";
                foreach (char ch in token)
                {
                    fnv ^= ch;
                    fnv *= 1099511628211UL;
                }
            }

            return $"v8|n={validCount}|b={totalBytes}|t={maxTicks}|h={fnv:X16}";
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>安全取得本機 INCA 目前開啟中的 Workspace 與 Experiment/Project/Dataset 對應（不主動喚起 INCA，並以 GetName() 保護）。</summary>
    public (string DatabaseName, string FolderPath, string WorkspaceName, string ExperimentName, string ProjectName, string DatasetName) GetOpenedWorkspaceExperimentBinding()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(GetOpenedWorkspaceExperimentBinding);

        string dbName = string.Empty;
        string folderPath = string.Empty;
        string wsName = string.Empty;
        string expName = string.Empty;
        string projName = string.Empty;
        string dsName = string.Empty;

        if (_inca == null && System.Diagnostics.Process.GetProcessesByName("Inca").Length == 0)
            return (dbName, folderPath, wsName, expName, projName, dsName);

        dynamic? dbObj = null;
        object? activeHw = null;
        object? parentFld = null;
        object? openedExp = null;
        try
        {
            dynamic inca = EnsureIncaAppOnSta();
            try { openedExp = inca.GetOpenedExperiment(); } catch { openedExp = null; }
            if (openedExp == null)
                return (dbName, folderPath, wsName, expName, projName, dsName);

            try { expName = TryReadComObjectName(openedExp); } catch { expName = string.Empty; }
            if (string.IsNullOrWhiteSpace(expName))
                return (dbName, folderPath, wsName, expName, projName, dsName);

            TryReadOpenedExperimentBinding(openedExp, out projName, out dsName);

            try { dbObj = inca.GetCurrentDataBase(); } catch { }
            if (dbObj != null)
                dbName = TryReadComObjectName((object)dbObj);

            if (dbObj != null)
            {
                try { activeHw = dbObj.GetActiveHardwareConfiguration(); } catch { }
            }
            if (activeHw == null)
            {
                try { activeHw = ((dynamic)openedExp).GetHardwareConfiguration(); } catch { }
            }
            if (activeHw != null)
            {
                wsName = TryReadComObjectName(activeHw);
                if (!string.IsNullOrWhiteSpace(wsName))
                {
                    try
                    {
                        parentFld = ((dynamic)activeHw).GetParentFolder();
                        if (parentFld != null)
                            folderPath = Convert.ToString(((dynamic)parentFld).GetNameWithPath()) ?? TryReadComObjectName(parentFld);
                    }
                    catch { }
                }
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(openedExp);
            SafeReleaseCom(parentFld);
            SafeReleaseCom(activeHw);
            SafeReleaseCom(dbObj);
        }

        return (dbName, folderPath, wsName, expName, projName, dsName);
    }

    /// <summary>取得目前開啟中 Experiment 關聯的 Active Workspace 資料夾路徑與名稱（供第三層 WorkspaceBindingHistory 校準）。</summary>
    public (string DatabaseName, string FolderPath, string WorkspaceName, string ExperimentName) GetActiveWorkspaceContext()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(GetActiveWorkspaceContext);

        string dbName = string.Empty;
        string folderPath = string.Empty;
        string wsName = string.Empty;
        string expName = ExperimentName;

        dynamic? dbObj = null;
        object? activeHw = null;
        object? parentFld = null;
        object? openedExp = null;
        try
        {
            dynamic inca = EnsureIncaAppOnSta();
            if (string.IsNullOrWhiteSpace(expName) || string.Equals(expName, "Opened Experiment", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    openedExp = inca.GetOpenedExperiment();
                    string realExpName = TryReadComObjectName(openedExp);
                    if (!string.IsNullOrWhiteSpace(realExpName))
                        expName = realExpName;
                }
                catch { }
            }
            try { dbObj = inca.GetCurrentDataBase(); } catch { }
            if (dbObj != null)
            {
                dbName = TryReadComObjectName((object)dbObj);
                try { activeHw = dbObj.GetActiveHardwareConfiguration(); } catch { }
                if (activeHw == null && openedExp != null)
                {
                    try { activeHw = ((dynamic)openedExp).GetHardwareConfiguration(); } catch { }
                }
                if (activeHw != null)
                {
                    wsName = TryReadComObjectName(activeHw);
                    try
                    {
                        parentFld = ((dynamic)activeHw).GetParentFolder();
                        if (parentFld != null)
                            folderPath = Convert.ToString(((dynamic)parentFld).GetNameWithPath()) ?? TryReadComObjectName(parentFld);
                    }
                    catch { }
                }
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(openedExp);
            SafeReleaseCom(parentFld);
            SafeReleaseCom(activeHw);
            SafeReleaseCom(dbObj);
        }

        return (dbName, folderPath, wsName, expName);
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private dynamic EnsureIncaAppOnSta()
    {
        if (_inca != null)
        {
            try
            {
                _ = Convert.ToString(((dynamic)_inca).GetCurrentVersion());
                return _inca;
            }
            catch
            {
                try
                {
                    _ = Convert.ToString(((dynamic)_inca).APIVersion());
                    return _inca;
                }
                catch
                {
                    SafeReleaseCom(_inca);
                    _inca = null;
                }
            }
        }

        Type? incaType = Type.GetTypeFromProgID("Inca.Inca");
        if (incaType == null)
            throw new InvalidOperationException(
                "找不到 ETAS INCA COM 元件 (ProgID: Inca.Inca)。\n請確認此電腦已安裝 32-bit INCA 7.2.4，且本程式以 x86 編譯。");

        _inca = Activator.CreateInstance(incaType)
            ?? throw new InvalidOperationException("無法建立 Inca.Inca COM 執行個體。");
        return _inca;
    }

    /// <summary>檢查 INCA 目前是否已有開啟中的 Experiment（若 Inca.exe 未啟動或無開啟專案則直接回傳 false，不主動喚起 INCA）。</summary>
    public bool HasOpenedExperiment()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(HasOpenedExperiment);

        int procCount = System.Diagnostics.Process.GetProcessesByName("Inca").Length;
        object? opened = null;
        try
        {
            if (_inca == null && procCount == 0)
            {
                LogOpenedExpDiag(procCount, comReady: false, openedIsNull: true, ex: null);
                return false;
            }

            dynamic inca = EnsureIncaAppOnSta();
            opened = inca.GetOpenedExperiment();
            if (opened == null)
            {
                LogOpenedExpDiag(procCount, comReady: true, openedIsNull: true, ex: null);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            LogOpenedExpDiag(procCount, comReady: _inca != null, openedIsNull: opened == null, ex: ex);
            _inca = null;
            return false;
        }
        finally
        {
            SafeReleaseCom(opened);
        }
    }

    private static void LogOpenedExpDiag(int procCount, bool comReady, bool openedIsNull, Exception? ex)
    {
        try
        {
            string logPath = Path.Combine(AppContext.BaseDirectory, "inca_perf_trace.csv");
            string err = ex != null ? $"HResult=0x{ex.HResult:X8}; {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}" : "None";
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},HasOpenedExperiment,IncaProc={procCount},ComReady={comReady},OpenedNull={openedIsNull},Error={err}{Environment.NewLine}";
            File.AppendAllText(logPath, line);
        }
        catch { }
    }

    /// <summary>快速取得目前作用中的 INCA Database 名稱與本機資料庫目錄清單（不掃描資料夾樹，耗時 &lt; 0.2s）。</summary>
    public (string CurrentDatabaseName, List<string> Databases) GetIncaDatabaseList()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(GetIncaDatabaseList);

        var dbs = new List<string>();
        string currentName = string.Empty;
        dynamic inca = EnsureIncaAppOnSta();
        dynamic? curDb = null;
        try
        {
            try { curDb = inca.GetCurrentDataBase(); } catch { }
            if (curDb != null)
            {
                currentName = TryReadComObjectName((object)curDb);
                if (!string.IsNullOrWhiteSpace(currentName))
                    dbs.Add(currentName);
            }

            var candidateRoots = new List<string>();
            if (!string.IsNullOrWhiteSpace(currentName))
            {
                string? parent = Path.GetDirectoryName(currentName.TrimEnd('\\', '/'));
                if (!string.IsNullOrWhiteSpace(parent))
                    candidateRoots.Add(parent);
            }
            try
            {
                string? dbRoot = Convert.ToString(inca.GetDataBasePath());
                if (!string.IsNullOrWhiteSpace(dbRoot))
                    candidateRoots.Add(dbRoot);
            }
            catch { }
            candidateRoots.Add(@"C:\ETASData\INCA7.2\Database");

            foreach (string root in candidateRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        if (!dbs.Contains(dir, StringComparer.OrdinalIgnoreCase))
                            dbs.Add(dir);
                    }
                }
                catch { }
            }
        }
        finally
        {
            SafeReleaseCom(curDb);
        }

        return (currentName, dbs);
    }

    /// <summary>
    /// 掃描 INCA Database 內的資料夾階層、Experiment / Workspace 與 Project 清單。
    /// 支援第二層「增量 COM 差異比對 (Delta Scan)」：比對 previousCache，未變動節點直接沿用快取 Datasets 與預設綁定，僅針對新增/刪除/變更節點重新解析。
    /// </summary>
    public IncaDatabaseTreeInfo ScanIncaDatabaseTree(
        string? targetDatabaseName = null,
        IncaDatabaseTreeInfo? previousCache = null,
        Action<int, int, int, int, string>? onProgress = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? mruFolders = null,
        Action<List<IncaExperimentEntry>, List<IncaProjectEntry>>? onMruBatchCompleted = null,
        bool lightweightStructureOnly = false)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => ScanIncaDatabaseTree(targetDatabaseName, previousCache, onProgress, ct, mruFolders, onMruBatchCompleted, lightweightStructureOnly));

        var info = new IncaDatabaseTreeInfo
        {
            IsIncrementalResult = previousCache != null
        };
        var mruSource = mruFolders ?? previousCache?.MruFolders;
        if (mruSource != null)
        {
            foreach (string mf in mruSource)
            {
                if (!string.IsNullOrWhiteSpace(mf) &&
                    !info.MruFolders.Contains(mf, StringComparer.OrdinalIgnoreCase))
                {
                    info.MruFolders.Add(mf);
                }
            }
        }
        var (curName, dbList) = GetIncaDatabaseList();
        info.RegisteredDatabases.AddRange(dbList);

        var prevProjects = new Dictionary<string, IncaProjectEntry>(StringComparer.OrdinalIgnoreCase);
        var prevExperiments = new Dictionary<string, IncaExperimentEntry>(StringComparer.OrdinalIgnoreCase);
        var seenPrevProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPrevExperiments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (previousCache != null)
        {
            foreach (var p in previousCache.Projects)
                prevProjects[$"{p.FolderPath}|{p.Name}"] = p;
            foreach (var e in previousCache.Experiments)
                prevExperiments[$"{e.FolderPath}|{e.ItemKind}|{e.Name}"] = e;
        }

        int deltaUpdated = 0;
        LogScanPerfTrace("ScanIncaDatabaseTree_Start", $"db={targetDatabaseName ?? "<current>"}; hasPrev={previousCache != null}");
        dynamic inca = EnsureIncaAppOnSta();
        dynamic? dbObj = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(targetDatabaseName) &&
                !string.Equals(targetDatabaseName, curName, StringComparison.OrdinalIgnoreCase))
            {
                try { dbObj = inca.OpenDataBase(targetDatabaseName); } catch { }
            }

            if (dbObj == null)
            {
                for (int retry = 0; retry < 5 && dbObj == null; retry++)
                {
                    try { dbObj = inca.GetCurrentDataBase(); } catch { }
                    if (dbObj == null && !string.IsNullOrWhiteSpace(targetDatabaseName))
                    {
                        try { dbObj = inca.OpenDataBase(targetDatabaseName); } catch { }
                    }
                    if (dbObj == null && info.RegisteredDatabases.Count > 0)
                    {
                        try { dbObj = inca.OpenDataBase(info.RegisteredDatabases[0]); } catch { }
                    }
                    if (dbObj == null) Thread.Sleep(400);
                }
            }

            if (dbObj == null)
                throw new InvalidOperationException("無法開啟 INCA 資料庫（INCA 可能尚未完成啟動，請稍候再按「重新掃描」）。");

            info.CurrentDatabaseName = TryReadComObjectName((object)dbObj);
            if (!string.IsNullOrWhiteSpace(info.CurrentDatabaseName) &&
                !info.RegisteredDatabases.Contains(info.CurrentDatabaseName, StringComparer.OrdinalIgnoreCase))
            {
                info.RegisteredDatabases.Insert(0, info.CurrentDatabaseName);
            }

            // 先查詢目前 INCA Active Workspace 所屬資料夾，確保冷啟動掃描也能預先完整解析當前活動資料夾
            string activeWsName = string.Empty;
            string activeWsFolder = string.Empty;
            string activeExpName = string.Empty;
            string activeProj = string.Empty;
            string activeWpDs = string.Empty;
            object? activeHw = null;
            object? activeHwParent = null;
            object? openedExp = null;
            try
            {
                try
                {
                    activeHw = dbObj.GetActiveHardwareConfiguration();
                    if (activeHw != null)
                    {
                        activeWsName = TryReadComObjectName(activeHw);
                        try
                        {
                            activeHwParent = ((dynamic)activeHw).GetParentFolder();
                            if (activeHwParent != null)
                                activeWsFolder = Convert.ToString(((dynamic)activeHwParent).GetNameWithPath()) ?? TryReadComObjectName(activeHwParent);
                        }
                        catch { }
                    }
                }
                catch { }
                try { openedExp = inca.GetOpenedExperiment(); activeExpName = TryReadComObjectName(openedExp); } catch { }
                if (openedExp != null)
                    TryReadOpenedExperimentBinding(openedExp, out activeProj, out activeWpDs);
            }
            finally
            {
                SafeReleaseCom(openedExp);
                SafeReleaseCom(activeHwParent);
                SafeReleaseCom(activeHw);
            }

            // 決定哪些資料夾在掃描階段立即展開 Datasets 與 OID 綁定：
            // 1) 目前 INCA 活動中的資料夾 (如 BLD3_BOSCH)
            // 2) 舊快取中已解析過 (BindingResolved 或 Datasets > 0) 的資料夾，若發生變動則於增量掃描立即重算
            var eagerResolveFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(activeWsFolder))
            {
                string cleanAct = activeWsFolder.Trim('\\', '/');
                eagerResolveFolders.Add(cleanAct);
                if (!info.MruFolders.Contains(cleanAct, StringComparer.OrdinalIgnoreCase))
                    info.MruFolders.Insert(0, cleanAct);
            }
            foreach (string mf in info.MruFolders)
            {
                if (!string.IsNullOrWhiteSpace(mf))
                    eagerResolveFolders.Add(mf.Trim('\\', '/'));
            }
            if (previousCache != null)
            {
                foreach (var p in previousCache.Projects)
                {
                    if (p.Datasets.Count > 0 && !string.IsNullOrWhiteSpace(p.FolderPath))
                        eagerResolveFolders.Add(p.FolderPath.Trim('\\', '/'));
                }
                foreach (var e in previousCache.Experiments)
                {
                    if (e.BindingResolved && !string.IsNullOrWhiteSpace(e.FolderPath))
                        eagerResolveFolders.Add(e.FolderPath.Trim('\\', '/'));
                }
            }

            object? rootFoldersObj = null;
            try { rootFoldersObj = dbObj.GetAllIncaFolders(); }
            catch { try { rootFoldersObj = dbObj.GetAllFolders(); } catch { } }

            var mruPriority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < info.MruFolders.Count; i++)
            {
                string firstSeg = info.MruFolders[i].Trim('\\', '/').Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(firstSeg) && !mruPriority.ContainsKey(firstSeg))
                    mruPriority[firstSeg] = i;
            }

            var mruRoots = new List<(int Priority, object Folder)>();
            var otherRoots = new List<object>();
            foreach (object rf in EnumerateComCollection(rootFoldersObj))
            {
                string rName = TryReadComObjectName(rf);
                if (!string.IsNullOrWhiteSpace(rName) && mruPriority.TryGetValue(rName, out int prio))
                    mruRoots.Add((prio, rf));
                else
                    otherRoots.Add(rf);
            }
            mruRoots.Sort((a, b) => a.Priority.CompareTo(b.Priority));

            var orderedRoots = new List<object>(mruRoots.Count + otherRoots.Count);
            foreach (var mr in mruRoots) orderedRoots.Add(mr.Folder);
            orderedRoots.AddRange(otherRoots);

            int totalRoots = orderedRoots.Count;
            int mruRootCount = mruRoots.Count;
            int doneRoots = 0;
            var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long lastProgressTick = Environment.TickCount64;
            LogScanPerfTrace("ScanIncaDatabaseTree_RootFoldersAcquired", $"totalRoots={totalRoots}; mruRoots={mruRootCount}; lightweight={lightweightStructureOnly}");
            onProgress?.Invoke(0, totalRoots, 0, 0, string.Empty);

            foreach (object rootFolder in orderedRoots)
            {
                string rootName = TryReadComObjectName(rootFolder);
                LogScanPerfTrace("ScanIncaDatabaseTree_RootEnter", $"idx={doneRoots + 1}/{totalRoots}; name={rootName}");
                if (doneRoots == 0)
                    LogScanPerfTrace("ScanIncaDatabaseTree_FirstFolderStart", rootName);
                onProgress?.Invoke(doneRoots + 1, totalRoots, info.Experiments.Count, info.Projects.Count, rootName);
                try
                {
                    if (ct.IsCancellationRequested)
                        continue;
                    ScanFolderRecursive(
                        rootFolder,
                        string.Empty,
                        0,
                        visitedPaths,
                        info,
                        eagerResolveFolders,
                        prevProjects,
                        prevExperiments,
                        seenPrevProjects,
                        seenPrevExperiments,
                        ref deltaUpdated,
                        ct,
                        lightweightStructureOnly);
                }
                catch
                {
                    // 單一損壞資料夾不影響其餘資料夾掃描
                }
                finally
                {
                    doneRoots++;
                    if (doneRoots == 1)
                        LogScanPerfTrace("ScanIncaDatabaseTree_FirstFolderDone", $"exps={info.Experiments.Count}; projs={info.Projects.Count}");
                    if (mruRootCount > 0 && doneRoots == mruRootCount && onMruBatchCompleted != null && !ct.IsCancellationRequested)
                    {
                        try
                        {
                            onMruBatchCompleted(
                                new List<IncaExperimentEntry>(info.Experiments),
                                new List<IncaProjectEntry>(info.Projects));
                        }
                        catch { }
                    }
                    long nowTick = Environment.TickCount64;
                    if (doneRoots == totalRoots)
                    {
                        lastProgressTick = nowTick;
                        onProgress?.Invoke(doneRoots, totalRoots, info.Experiments.Count, info.Projects.Count, rootName);
                    }
                    SafeReleaseCom(rootFolder);
                }
            }

            int removedCount = 0;
            if (previousCache != null)
            {
                int deletedProj = Math.Max(0, prevProjects.Count - seenPrevProjects.Count);
                int deletedExp = Math.Max(0, prevExperiments.Count - seenPrevExperiments.Count);
                removedCount = deletedProj + deletedExp;
                info.DeltaAddedCount = deltaUpdated;
                info.DeltaRemovedCount = removedCount;
                deltaUpdated += removedCount;
            }

            if (!string.IsNullOrWhiteSpace(activeProj))
            {
                for (int i = 0; i < info.Experiments.Count; i++)
                {
                    var ex = info.Experiments[i];
                    bool sameFolder = string.IsNullOrWhiteSpace(activeWsFolder) ||
                                      string.Equals(ex.FolderPath, activeWsFolder, StringComparison.OrdinalIgnoreCase);
                    bool matchWs = sameFolder &&
                                   !string.IsNullOrWhiteSpace(activeWsName) &&
                                   ex.ItemKind == "Workspace" &&
                                   string.Equals(ex.Name, activeWsName, StringComparison.OrdinalIgnoreCase);
                    bool matchExp = sameFolder &&
                                    !string.IsNullOrWhiteSpace(activeExpName) &&
                                    ex.ItemKind == "Experiment" &&
                                    string.Equals(ex.Name, activeExpName, StringComparison.OrdinalIgnoreCase);
                    if (matchWs || matchExp)
                    {
                        info.Experiments[i] = ex with
                        {
                            DefaultProjectName = activeProj,
                            DefaultDatasetName = activeWpDs,
                            DefaultExperimentName = ex.ItemKind == "Workspace" && !string.IsNullOrWhiteSpace(activeExpName)
                                ? activeExpName
                                : ex.DefaultExperimentName,
                            BindingResolved = true
                        };
                    }
                }
            }

            info.DirectoryFingerprint = ComputeDatabaseDirectoryFingerprint(info.CurrentDatabaseName);
            info.DeltaUpdatedCount = deltaUpdated;
            LogScanPerfTrace("ScanIncaDatabaseTree_End", $"exps={info.Experiments.Count}; projs={info.Projects.Count}; delta={deltaUpdated}");
        }
        finally
        {
            SafeReleaseCom(dbObj);
        }

        return info;
    }

    private static void TryReadOpenedExperimentBinding(object openedExp, out string projName, out string wpDsName)
    {
        projName = string.Empty;
        wpDsName = string.Empty;
        dynamic? devices = null;
        try
        {
            devices = ((dynamic)openedExp).GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (object? item in devArr)
                {
                    if (item == null) continue;
                    dynamic dev = item;
                    try
                    {
                        string dName = TryReadComObjectName(item);
                        if (!dName.Contains("XCP", StringComparison.OrdinalIgnoreCase) &&
                            !dName.Contains("ETK", StringComparison.OrdinalIgnoreCase))
                            continue;
                        try { projName = ExtractIncaDbLeafName(Convert.ToString(dev.GetProjectDataBasePath())); } catch { }
                        try { wpDsName = ExtractIncaDbLeafName(Convert.ToString(dev.GetWorkingDataSetDataBasePath())); } catch { }
                        if (!string.IsNullOrWhiteSpace(projName)) return;
                    }
                    finally { SafeReleaseCom(item); }
                }
            }
        }
        catch { }
        finally { SafeReleaseCom(devices); }
    }

    /// <summary>延遲載入單一 Project 的所有 Dataset (MAP) 清單（點擊 Project 時呼叫，耗時 &lt; 0.1s）。</summary>
    public List<IncaDatasetEntry> FetchProjectDatasets(
        string? databaseName,
        string projectFolderPath,
        string projectName,
        string projectFullPath)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => FetchProjectDatasets(databaseName, projectFolderPath, projectName, projectFullPath));

        dynamic inca = EnsureIncaAppOnSta();
        dynamic? dbObj = null;
        object? projObj = null;
        try
        {
            try { dbObj = inca.GetCurrentDataBase(); } catch { }
            string curDbName = dbObj != null ? TryReadComObjectName((object)dbObj) : string.Empty;
            if (!string.IsNullOrWhiteSpace(databaseName) &&
                !string.Equals(databaseName, curDbName, StringComparison.OrdinalIgnoreCase))
            {
                SafeReleaseCom(dbObj);
                dbObj = null;
                try { dbObj = inca.OpenDataBase(databaseName); } catch { }
            }
            if (dbObj == null)
                return new List<IncaDatasetEntry>();

            projObj = FindItemBySubFolderPath(dbObj, projectFolderPath, projectName);
            if (projObj == null && !string.IsNullOrWhiteSpace(projectFolderPath))
            {
                try { projObj = dbObj.GetItemInFolder(projectName, projectFolderPath); } catch { }
            }
            if (projObj == null && !string.IsNullOrWhiteSpace(projectFullPath))
            {
                try { projObj = dbObj.GetItem(projectFullPath); } catch { }
            }
            if (projObj == null)
                return new List<IncaDatasetEntry>();

            return ReadProjectDatasets(projObj);
        }
        catch
        {
            return new List<IncaDatasetEntry>();
        }
        finally
        {
            SafeReleaseCom(projObj);
            SafeReleaseCom(dbObj);
        }
    }

    private static IEnumerable<object> EnumerateComCollection(object? obj)
    {
        if (obj == null) yield break;
        if (obj is Array arr)
        {
            foreach (object? item in arr)
                if (item != null) yield return item;
            yield break;
        }
        if (obj is System.Collections.IEnumerable en)
        {
            foreach (object? item in en)
                if (item != null) yield return item;
        }
    }

    private sealed class FolderProjectHolder
    {
        public required string Name { get; init; }
        public required string FullDbPath { get; init; }
        public required string Oid { get; init; }
        public required string Stamp { get; init; }
        public required object ComObj { get; init; }
        public required List<IncaDatasetEntry> Datasets { get; init; }
    }

    private sealed class FolderExpWsHolder
    {
        public required string Name { get; init; }
        public required string FullDbPath { get; init; }
        public required string ItemKind { get; init; }
        public required string Oid { get; init; }
        public required string Stamp { get; init; }
        public required object ComObj { get; init; }
        public required bool NeedsResolve { get; init; }
        public string DefaultProjectName { get; set; } = string.Empty;
        public string DefaultDatasetName { get; set; } = string.Empty;
        public string DefaultExperimentName { get; set; } = string.Empty;
        public bool BindingResolved { get; set; }
    }

    /// <summary>
    /// 針對單一指定資料夾即時解析所有 Project 的 Dataset 清單以及所有 Workspace / Experiment 的預設綁定（耗時約 0.1~0.2s）。
    /// </summary>
    public (List<IncaProjectEntry> Projects, List<IncaExperimentEntry> Experiments, bool FolderFound) ResolveSingleFolderBindingsAndDatasets(
        string? databaseName,
        string folderPath)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => ResolveSingleFolderBindingsAndDatasets(databaseName, folderPath));

        var projsOut = new List<IncaProjectEntry>();
        var expsOut = new List<IncaExperimentEntry>();
        if (string.IsNullOrWhiteSpace(folderPath))
            return (projsOut, expsOut, false);

        dynamic inca = EnsureIncaAppOnSta();
        dynamic? dbObj = null;
        object? folderObj = null;
        var folderProjs = new List<FolderProjectHolder>();
        var folderItems = new List<FolderExpWsHolder>();
        object? compsObj = null;

        try
        {
            try { dbObj = inca.GetCurrentDataBase(); } catch { }
            string curDbName = dbObj != null ? TryReadComObjectName((object)dbObj) : string.Empty;
            if (!string.IsNullOrWhiteSpace(databaseName) &&
                !string.Equals(databaseName, curDbName, StringComparison.OrdinalIgnoreCase))
            {
                SafeReleaseCom(dbObj);
                dbObj = null;
                try { dbObj = inca.OpenDataBase(databaseName); } catch { }
            }
            if (dbObj == null)
                return (projsOut, expsOut, false);

            string cleanFolder = folderPath.Trim().Trim('\\', '/');
            folderObj = FindSubFolderByPath(dbObj, cleanFolder);
            if (folderObj == null)
                return (projsOut, expsOut, false);

            try { compsObj = ((dynamic)folderObj).GetAllDataBaseItems(); }
            catch { try { compsObj = ((dynamic)folderObj).GetAllComponents(); } catch { } }

            foreach (object comp in EnumerateComCollection(compsObj))
            {
                bool keepAlive = false;
                dynamic item = comp;
                try
                {
                    string itemName = TryReadComObjectName(comp);
                    if (string.IsNullOrWhiteSpace(itemName)) continue;

                    string itemPath = $"{cleanFolder}\\{itemName}";
                    try
                    {
                        string p = Convert.ToString(item.GetNameWithPath()) ?? "";
                        if (!string.IsNullOrWhiteSpace(p)) itemPath = p;
                    }
                    catch { }

                    string comType = string.Empty;
                    try { comType = Microsoft.VisualBasic.Information.TypeName(comp) ?? string.Empty; } catch { }

                    bool isExp = comType.Contains("ExperimentEnvironment", StringComparison.OrdinalIgnoreCase) ||
                                 comType.Contains("Experiment", StringComparison.OrdinalIgnoreCase);
                    bool isWs = !isExp && (comType.Contains("HardwareConfiguration", StringComparison.OrdinalIgnoreCase) ||
                                           comType.Contains("Workspace", StringComparison.OrdinalIgnoreCase));
                    bool isProj = !isExp && !isWs && (comType.Contains("Asap2Project", StringComparison.OrdinalIgnoreCase) ||
                                                      comType.Contains("Project", StringComparison.OrdinalIgnoreCase));

                    if (!isExp && !isWs && !isProj) continue;

                    string oid = string.Empty;
                    string stamp = string.Empty;
                    try { oid = Convert.ToString(item.GetOID()) ?? string.Empty; } catch { }
                    try { stamp = Convert.ToString(item.GetDate()) ?? string.Empty; } catch { }

                    keepAlive = true;
                    if (isProj)
                    {
                        folderProjs.Add(new FolderProjectHolder
                        {
                            Name = itemName,
                            FullDbPath = itemPath,
                            Oid = oid,
                            Stamp = stamp,
                            ComObj = comp,
                            Datasets = ReadProjectDatasets(comp)
                        });
                    }
                    else
                    {
                        folderItems.Add(new FolderExpWsHolder
                        {
                            Name = itemName,
                            FullDbPath = itemPath,
                            ItemKind = isWs ? "Workspace" : "Experiment",
                            Oid = oid,
                            Stamp = stamp,
                            ComObj = comp,
                            NeedsResolve = true
                        });
                    }
                }
                catch { }
                finally
                {
                    if (!keepAlive) SafeReleaseCom(comp);
                }
            }

            if (folderItems.Count > 0)
            {
                ResolveFolderBindingsViaOid(folderProjs, folderItems, maxDatasetProbesPerProject: 200, CancellationToken.None);
            }

            foreach (var p in folderProjs)
                projsOut.Add(new IncaProjectEntry(p.Name, cleanFolder, p.FullDbPath, p.Datasets, p.Stamp));
            foreach (var x in folderItems)
                expsOut.Add(new IncaExperimentEntry(x.Name, cleanFolder, x.FullDbPath, x.ItemKind, x.DefaultProjectName, x.DefaultDatasetName, x.Stamp, true, x.DefaultExperimentName));
        }
        catch { }
        finally
        {
            foreach (var p in folderProjs) SafeReleaseCom(p.ComObj);
            foreach (var x in folderItems) SafeReleaseCom(x.ComObj);
            if (compsObj != null && Marshal.IsComObject(compsObj)) SafeReleaseCom(compsObj);
            SafeReleaseCom(folderObj);
            SafeReleaseCom(dbObj);
        }

        return (projsOut, expsOut, true);
    }

    private static void ScanFolderRecursive(
        object folderObj,
        string parentPath,
        int depth,
        HashSet<string> visitedPaths,
        IncaDatabaseTreeInfo info,
        HashSet<string> eagerResolveFolders,
        Dictionary<string, IncaProjectEntry> prevProjects,
        Dictionary<string, IncaExperimentEntry> prevExperiments,
        HashSet<string> seenPrevProjects,
        HashSet<string> seenPrevExperiments,
        ref int deltaUpdated,
        CancellationToken ct,
        bool lightweightStructureOnly = false)
    {
        if (depth > 12 || folderObj == null || ct.IsCancellationRequested) return;

        dynamic folder = folderObj;
        string folderName = TryReadComObjectName(folderObj);
        string currentPath = string.Empty;
        try { currentPath = Convert.ToString(folder.GetNameWithPath()) ?? string.Empty; } catch { }
        if (string.IsNullOrWhiteSpace(currentPath))
            currentPath = string.IsNullOrWhiteSpace(parentPath) ? folderName : $"{parentPath}\\{folderName}";

        if (!visitedPaths.Add(currentPath))
            return;

        var folderSw = System.Diagnostics.Stopwatch.StartNew();
        LogScanPerfTrace("FolderEnter", $"path={currentPath}; depth={depth}");
        try
        {

        bool isEagerFolder = !lightweightStructureOnly && eagerResolveFolders.Contains(currentPath.Trim('\\', '/'));
        var folderProjs = new List<FolderProjectHolder>();
        var folderItems = new List<FolderExpWsHolder>();
        object? compsObj = null;
        try
        {
            try { compsObj = folder.GetAllDataBaseItems(); }
            catch
            {
                try { compsObj = folder.GetAllComponents(); } catch { }
            }

            foreach (object comp in EnumerateComCollection(compsObj))
            {
                bool keepComAliveForFolder = false;
                dynamic item = comp;
                try
                {
                    if (ct.IsCancellationRequested) continue;

                    string itemName = TryReadComObjectName(comp);
                    if (string.IsNullOrWhiteSpace(itemName)) continue;

                    string itemPath = $"{currentPath}\\{itemName}";

                    string comType = string.Empty;
                    try { comType = Microsoft.VisualBasic.Information.TypeName(comp) ?? string.Empty; } catch { }

                    bool isExp = comType.Contains("ExperimentEnvironment", StringComparison.OrdinalIgnoreCase) ||
                                 comType.Contains("Experiment", StringComparison.OrdinalIgnoreCase);
                    bool isWs = !isExp && (comType.Contains("HardwareConfiguration", StringComparison.OrdinalIgnoreCase) ||
                                           comType.Contains("Workspace", StringComparison.OrdinalIgnoreCase));
                    bool isProj = !isExp && !isWs && (comType.Contains("Asap2Project", StringComparison.OrdinalIgnoreCase) ||
                                                      comType.Contains("Project", StringComparison.OrdinalIgnoreCase));

                    if (!isExp && !isWs && !isProj)
                    {
                        try { isExp = Convert.ToBoolean(item.IsExperimentEnvironment()); } catch { }
                        if (!isExp)
                        {
                            try { isWs = Convert.ToBoolean(item.IsHardwareConfiguration()); } catch { }
                        }
                        if (!isExp && !isWs)
                        {
                            try { isProj = Convert.ToBoolean(item.IsAsap2Project()) || Convert.ToBoolean(item.IsProject()); } catch { }
                        }
                    }

                    if (!isExp && !isWs && !isProj)
                        continue;

                    if (isProj)
                    {
                        string pKey = $"{currentPath}|{itemName}";
                        string oid = string.Empty;
                        string stamp = string.Empty;
                        List<IncaDatasetEntry> datasets;
                        if (prevProjects.TryGetValue(pKey, out var prevProj))
                        {
                            // 名稱清單未變動的 Project：直接沿用舊快取 Datasets 清單，跳過 GetAllDatasets / GetDate COM 呼叫
                            seenPrevProjects.Add(pKey);
                            datasets = prevProj.Datasets;
                            stamp = prevProj.ItemStamp;
                            if (isEagerFolder && datasets.Count == 0)
                            {
                                datasets = ReadProjectDatasets(comp);
                                deltaUpdated++;
                            }
                        }
                        else
                        {
                            try { stamp = Convert.ToString(item.GetDate()) ?? string.Empty; } catch { }
                            datasets = isEagerFolder ? ReadProjectDatasets(comp) : new List<IncaDatasetEntry>();
                            deltaUpdated++;
                        }

                        if (isEagerFolder)
                        {
                            try { oid = Convert.ToString(item.GetOID()) ?? string.Empty; } catch { }
                        }

                        keepComAliveForFolder = isEagerFolder;
                        folderProjs.Add(new FolderProjectHolder
                        {
                            Name = itemName,
                            FullDbPath = itemPath,
                            Oid = oid,
                            Stamp = stamp,
                            ComObj = comp,
                            Datasets = datasets
                        });
                    }
                    else
                    {
                        string kind = isWs ? "Workspace" : "Experiment";
                        string eKey = $"{currentPath}|{kind}|{itemName}";
                        bool itemChangedOrNew = true;
                        string defProj = string.Empty;
                        string defDs = string.Empty;
                        string defExp = string.Empty;
                        string stamp = string.Empty;
                        string oid = string.Empty;
                        bool resolved = false;

                        if (prevExperiments.TryGetValue(eKey, out var prevExp))
                        {
                            // 名稱清單未變動的 Workspace / Experiment：直接沿用舊快取關聯，省去重複 COM 呼叫
                            seenPrevExperiments.Add(eKey);
                            itemChangedOrNew = false;
                            defProj = prevExp.DefaultProjectName;
                            defDs = prevExp.DefaultDatasetName;
                            defExp = prevExp.DefaultExperimentName;
                            stamp = prevExp.ItemStamp;
                            resolved = prevExp.BindingResolved;

                            if (!lightweightStructureOnly && kind == "Workspace" && string.IsNullOrWhiteSpace(defExp))
                            {
                                object? directExp = null;
                                try
                                {
                                    directExp = ((dynamic)comp).GetAssignedExperimentEnvironment();
                                    if (directExp != null)
                                        defExp = TryReadComObjectName(directExp);
                                }
                                catch { }
                                finally { SafeReleaseCom(directExp); }
                            }
                        }
                        else
                        {
                            try { stamp = Convert.ToString(item.GetDate()) ?? string.Empty; } catch { }
                            deltaUpdated++;
                        }

                        bool needsResolveNow = isEagerFolder && (itemChangedOrNew || !resolved);
                        if (isEagerFolder)
                        {
                            try { oid = Convert.ToString(item.GetOID()) ?? string.Empty; } catch { }
                        }

                        keepComAliveForFolder = isEagerFolder;
                        folderItems.Add(new FolderExpWsHolder
                        {
                            Name = itemName,
                            FullDbPath = itemPath,
                            ItemKind = kind,
                            Oid = oid,
                            Stamp = stamp,
                            ComObj = comp,
                            NeedsResolve = needsResolveNow,
                            DefaultProjectName = defProj,
                            DefaultDatasetName = defDs,
                            DefaultExperimentName = defExp,
                            BindingResolved = resolved
                        });
                    }
                }
                catch
                {
                    // 單一損壞項目略過
                }
                finally
                {
                    if (!keepComAliveForFolder)
                        SafeReleaseCom(comp);
                }
            }

            if (isEagerFolder && !ct.IsCancellationRequested && folderItems.Any(x => x.NeedsResolve))
            {
                ResolveFolderBindingsViaOid(folderProjs, folderItems, maxDatasetProbesPerProject: 120, ct);
            }

            foreach (var p in folderProjs)
            {
                info.Projects.Add(new IncaProjectEntry(p.Name, currentPath, p.FullDbPath, p.Datasets, p.Stamp));
            }
            foreach (var x in folderItems)
            {
                info.Experiments.Add(new IncaExperimentEntry(
                    x.Name,
                    currentPath,
                    x.FullDbPath,
                    x.ItemKind,
                    x.DefaultProjectName,
                    x.DefaultDatasetName,
                    x.Stamp,
                    x.BindingResolved,
                    x.DefaultExperimentName));
            }
        }
        catch { }
        finally
        {
            if (isEagerFolder)
            {
                foreach (var p in folderProjs) SafeReleaseCom(p.ComObj);
                foreach (var x in folderItems) SafeReleaseCom(x.ComObj);
            }
            if (compsObj != null && Marshal.IsComObject(compsObj)) SafeReleaseCom(compsObj);
        }

        // 遞迴掃描子資料夾
        object? subFoldersObj = null;
        try
        {
            try { subFoldersObj = folder.GetAllIncaSubFolders(); }
            catch { try { subFoldersObj = folder.GetAllSubFolders(); } catch { } }

            foreach (object sub in EnumerateComCollection(subFoldersObj))
            {
                try
                {
                    if (!ct.IsCancellationRequested)
                    {
                        ScanFolderRecursive(
                            sub,
                            currentPath,
                            depth + 1,
                            visitedPaths,
                            info,
                            eagerResolveFolders,
                            prevProjects,
                            prevExperiments,
                            seenPrevProjects,
                            seenPrevExperiments,
                            ref deltaUpdated,
                            ct,
                            lightweightStructureOnly);
                    }
                }
                catch
                {
                    // 單一損壞子資料夾略過
                }
                finally
                {
                    SafeReleaseCom(sub);
                }
            }
        }
        catch { }
        finally { if (subFoldersObj != null && Marshal.IsComObject(subFoldersObj)) SafeReleaseCom(subFoldersObj); }
        }
        finally
        {
            folderSw.Stop();
            LogScanPerfTrace("FolderExit", $"path={currentPath}; ms={folderSw.ElapsedMilliseconds}");
        }
    }

    private static void ResolveFolderBindingsViaOid(
        List<FolderProjectHolder> folderProjs,
        List<FolderExpWsHolder> folderItems,
        int maxDatasetProbesPerProject,
        CancellationToken ct)
    {
        var projByOid27 = new Dictionary<string, FolderProjectHolder>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in folderProjs)
        {
            if (p.Oid.Length >= 27)
                projByOid27[p.Oid[..27]] = p;
        }

        var expByOid27 = new Dictionary<string, List<FolderExpWsHolder>>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in folderItems)
        {
            if (x.ItemKind == "Experiment" && x.Oid.Length >= 27)
            {
                string k = x.Oid[..27];
                if (!expByOid27.TryGetValue(k, out var list))
                {
                    list = new List<FolderExpWsHolder>();
                    expByOid27[k] = list;
                }
                list.Add(x);
            }
        }

        // 快取單一資料夾內已查詢過的 Project Dataset OID 對照表，避免同目錄多個 Workspace 重複呼叫 DataSetForName
        var projDatasetOidCache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var folderResolveSw = System.Diagnostics.Stopwatch.StartNew();

        bool needExportAllLocalWorkspaces = folderItems.Any(x => x.ItemKind == "Experiment" && x.NeedsResolve);
        foreach (var ws in folderItems.Where(x => x.ItemKind == "Workspace"))
        {
            if (ct.IsCancellationRequested) break;
            bool needWsExp = string.IsNullOrWhiteSpace(ws.DefaultExperimentName);
            if (!ws.NeedsResolve && !needExportAllLocalWorkspaces && !needWsExp) continue;

            string boundProj = string.Empty;
            string boundDs = string.Empty;
            string boundExp = string.Empty;
            var linkedExps = new List<FolderExpWsHolder>();

            object? directAssignedExp = null;
            try
            {
                directAssignedExp = ((dynamic)ws.ComObj).GetAssignedExperimentEnvironment();
                if (directAssignedExp != null)
                    boundExp = TryReadComObjectName(directAssignedExp);
            }
            catch { }
            finally { SafeReleaseCom(directAssignedExp); }

            if (ws.Oid.Length >= 27 && folderResolveSw.ElapsedMilliseconds <= 2000)
            {
                string tmpFile = Path.Combine(Path.GetTempPath(), $"inca_ws_{Guid.NewGuid():N}.exp");
                try
                {
                    ((dynamic)ws.ComObj).ExportToFile(tmpFile, false, false);
                    if (File.Exists(tmpFile) && new FileInfo(tmpFile).Length < 2 * 1024 * 1024)
                    {
                        byte[] raw = File.ReadAllBytes(tmpFile);
                        byte[] prefix8 = DecodeIncaOid19(ws.Oid).Take(8).ToArray();
                        string wsOid27 = ws.Oid[..27];

                        var projCounts = new Dictionary<string, (int Count, int LastOffset, object? ExternalProjCom)>(StringComparer.OrdinalIgnoreCase);
                        var expCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        var candidateOidsAfterHeader = new List<(int Offset, string Oid27, string Oid29)>();

                        for (int i = 0; i <= raw.Length - 20; i++)
                        {
                            bool match = true;
                            for (int j = 0; j < 8; j++)
                            {
                                if (raw[i + j] != prefix8[j]) { match = false; break; }
                            }
                            if (!match) continue;

                            string o29 = EncodeIncaOid29(raw, i);
                            string o27 = o29[..27];
                            if (string.Equals(o27, wsOid27, StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (projByOid27.TryGetValue(o27, out var localProj))
                            {
                                projCounts.TryGetValue(localProj.Name, out var prev);
                                projCounts[localProj.Name] = (prev.Count + 1, i, localProj.ComObj);
                            }
                            else if (expByOid27.ContainsKey(o27))
                            {
                                expCounts.TryGetValue(o27, out int c);
                                expCounts[o27] = c + 1;
                            }
                            else if (i > 4500)
                            {
                                candidateOidsAfterHeader.Add((i, o27, o29));
                            }
                        }

                        var bestProj = projCounts
                            .Where(kv => kv.Value.Count >= 2 || kv.Value.LastOffset > 4500)
                            .OrderByDescending(kv => kv.Value.Count)
                            .ThenByDescending(kv => kv.Value.LastOffset)
                            .FirstOrDefault();

                        object? targetProjCom = bestProj.Value.ExternalProjCom;
                        List<IncaDatasetEntry>? targetProjDatasets = null;

                        if (!string.IsNullOrEmpty(bestProj.Key))
                        {
                            boundProj = bestProj.Key;
                            targetProjDatasets = folderProjs.FirstOrDefault(p => string.Equals(p.Name, boundProj, StringComparison.OrdinalIgnoreCase))?.Datasets;
                        }

                        if (!string.IsNullOrEmpty(boundProj) && targetProjCom != null && candidateOidsAfterHeader.Count > 0)
                        {
                            var neededSet = candidateOidsAfterHeader.Select(c => c.Oid27).ToHashSet(StringComparer.OrdinalIgnoreCase);
                            if (!projDatasetOidCache.TryGetValue(boundProj, out var dsMap))
                            {
                                dsMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                projDatasetOidCache[boundProj] = dsMap;
                            }

                            bool allNeededCached = neededSet.All(k => dsMap.ContainsKey(k));
                            if (!allNeededCached)
                            {
                                var dsEntries = targetProjDatasets ?? ReadProjectDatasets(targetProjCom);
                                int probed = 0;
                                // 單一資料夾總解析時間上限 2000ms，避免大型 Project 造成掃描卡頓
                                for (int idx = dsEntries.Count - 1; idx >= 0 && probed < maxDatasetProbesPerProject && !ct.IsCancellationRequested; idx--)
                                {
                                    if (folderResolveSw.ElapsedMilliseconds > 2000)
                                        break;
                                    var dEntry = dsEntries[idx];
                                    string queryName = string.IsNullOrWhiteSpace(dEntry.FullDbPath) ? dEntry.Name : dEntry.FullDbPath;
                                    object? dso = null;
                                    try
                                    {
                                        probed++;
                                        dso = ((dynamic)targetProjCom).DataSetForName(queryName);
                                        if (dso != null)
                                        {
                                            string dOid = Convert.ToString(((dynamic)dso).GetOID()) ?? string.Empty;
                                            if (dOid.Length >= 27)
                                            {
                                                dsMap[dOid[..27]] = dEntry.Name;
                                                if (neededSet.All(k => dsMap.ContainsKey(k)))
                                                    break;
                                            }
                                        }
                                    }
                                    catch { }
                                    finally { SafeReleaseCom(dso); }
                                }
                            }

                            // 裝置記錄內依序儲存 RP (第 1 筆) 與 WP (最後 1 筆)，取最後 1 筆即為 Working Page Dataset
                            for (int idx = candidateOidsAfterHeader.Count - 1; idx >= 0; idx--)
                            {
                                if (dsMap.TryGetValue(candidateOidsAfterHeader[idx].Oid27, out string? matchedLeaf) &&
                                    !string.IsNullOrWhiteSpace(matchedLeaf))
                                {
                                    boundDs = matchedLeaf;
                                    break;
                                }
                            }
                        }

                        foreach (var kv in expCounts)
                        {
                            if (kv.Value >= 2 && expByOid27.TryGetValue(kv.Key, out var holders))
                                linkedExps.AddRange(holders);
                        }

                        // 若含中文路徑或編碼差異導致 OID 未完全命中，補充以 UTF-8 / Big5 (CP950) / UTF-16LE 比對實體檔內容
                        if (string.IsNullOrWhiteSpace(boundProj))
                        {
                            var textProj = folderProjs.FirstOrDefault(p =>
                                ContainsEncodedText(raw, p.Name) ||
                                (!string.IsNullOrWhiteSpace(p.FullDbPath) && ContainsEncodedText(raw, p.FullDbPath)));
                            if (textProj != null)
                            {
                                boundProj = textProj.Name;
                                targetProjDatasets ??= textProj.Datasets;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(boundExp))
                        {
                            var textExp = folderItems.FirstOrDefault(x =>
                                x.ItemKind == "Experiment" &&
                                (ContainsEncodedText(raw, x.Name) ||
                                 (!string.IsNullOrWhiteSpace(x.FullDbPath) && ContainsEncodedText(raw, x.FullDbPath))));
                            if (textExp != null)
                                boundExp = textExp.Name;
                        }

                        if (string.IsNullOrWhiteSpace(boundDs) && targetProjDatasets != null && targetProjDatasets.Count > 0)
                        {
                            int bestOffset = -1;
                            foreach (var dsEntry in targetProjDatasets)
                            {
                                int off = FindLastEncodedTextOffset(raw, dsEntry.Name);
                                if (off > bestOffset)
                                {
                                    bestOffset = off;
                                    boundDs = dsEntry.Name;
                                }
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                }
            }

            if (string.IsNullOrWhiteSpace(boundExp) && linkedExps.Count > 0)
                boundExp = linkedExps[0].Name;

            // 若仍無 boundExp，從同資料夾 Experiment 的 GetHardwareConfiguration() 反查關聯到此 Workspace 的 Experiment
            if (string.IsNullOrWhiteSpace(boundExp))
            {
                var hwMatchedExps = new List<FolderExpWsHolder>();
                foreach (var expHolder in folderItems.Where(x => x.ItemKind == "Experiment"))
                {
                    object? hwObj = null;
                    try
                    {
                        hwObj = ((dynamic)expHolder.ComObj).GetHardwareConfiguration();
                        if (hwObj != null && string.Equals(TryReadComObjectName(hwObj), ws.Name, StringComparison.OrdinalIgnoreCase))
                            hwMatchedExps.Add(expHolder);
                    }
                    catch { }
                    finally { SafeReleaseCom(hwObj); }
                }

                if (hwMatchedExps.Count > 0)
                {
                    var projMatched = !string.IsNullOrWhiteSpace(boundProj)
                        ? hwMatchedExps.FirstOrDefault(e => string.Equals(e.DefaultProjectName, boundProj, StringComparison.OrdinalIgnoreCase))
                        : null;
                    boundExp = (projMatched ?? hwMatchedExps[0]).Name;
                }
            }

            if (ws.NeedsResolve)
            {
                ws.DefaultProjectName = boundProj;
                ws.DefaultDatasetName = boundDs;
                ws.DefaultExperimentName = boundExp;
                ws.BindingResolved = true;
            }
            else if (string.IsNullOrWhiteSpace(ws.DefaultExperimentName) && !string.IsNullOrWhiteSpace(boundExp))
            {
                ws.DefaultExperimentName = boundExp;
            }

            foreach (var expHolder in linkedExps)
            {
                if (expHolder.NeedsResolve || string.IsNullOrWhiteSpace(expHolder.DefaultProjectName))
                {
                    expHolder.DefaultProjectName = boundProj;
                    expHolder.DefaultDatasetName = boundDs;
                    expHolder.BindingResolved = true;
                }
            }
        }

        // 同資料夾若只有單一 Workspace 且有未命中連結的 Experiment，或無綁定時標記已掃描完成避免每次重掃
        var singleWs = folderItems.Count(x => x.ItemKind == "Workspace") == 1
            ? folderItems.First(x => x.ItemKind == "Workspace")
            : null;

        foreach (var expHolder in folderItems.Where(x => x.ItemKind == "Experiment" && !x.BindingResolved))
        {
            if (singleWs != null && !string.IsNullOrWhiteSpace(singleWs.DefaultProjectName))
            {
                expHolder.DefaultProjectName = singleWs.DefaultProjectName;
                expHolder.DefaultDatasetName = singleWs.DefaultDatasetName;
            }
            expHolder.BindingResolved = true;
        }
    }

    private static byte[] DecodeIncaOid19(string oid)
    {
        var bits = new List<int>(152);
        foreach (char c in oid.ToLowerInvariant())
        {
            int v = IncaOidAlphabet.IndexOf(c);
            if (v < 0) v = 0;
            for (int b = 4; b >= 0; b--)
                bits.Add((v >> b) & 1);
        }
        while (bits.Count < 152)
            bits.Add(0);

        byte[] res = new byte[19];
        for (int i = 0; i < 19; i++)
        {
            int b = 0;
            for (int j = 0; j < 8; j++)
                b = (b << 1) | bits[i * 8 + j];
            res[i] = (byte)b;
        }
        return res;
    }

    private static string EncodeIncaOid29(byte[] raw, int offset)
    {
        var sb = new StringBuilder(29);
        for (int c = 0; c < 29; c++)
        {
            int bitPos = c * 5;
            int val = 0;
            for (int b = 0; b < 5; b++)
            {
                int idx = offset + ((bitPos + b) / 8);
                int shift = 7 - ((bitPos + b) % 8);
                int bit = (raw[idx] >> shift) & 1;
                val = (val << 1) | bit;
            }
            sb.Append(IncaOidAlphabet[val]);
        }
        return sb.ToString();
    }

    private static void TryReadDefaultProjectAndDataset(object itemObj, bool isWorkspace, out string defaultProject, out string defaultDataset)
    {
        defaultProject = string.Empty;
        defaultDataset = string.Empty;

        // 1. 嘗試直接透過 item.GetAllDevices() (排除 CalcDev) 讀取
        try
        {
            object? devsObj = ((dynamic)itemObj).GetAllDevices();
            ExtractProjectAndDatasetFromDevices(devsObj, ref defaultProject, ref defaultDataset);
            if (!string.IsNullOrWhiteSpace(defaultProject) || !string.IsNullOrWhiteSpace(defaultDataset))
                return;
        }
        catch { }

        // 2. 若為 ExperimentEnvironment，透過 GetHardwareConfiguration() 取得對應 Workspace 再查 Systems/Devices
        object? hwObj = null;
        try
        {
            object targetHw = itemObj;
            if (!isWorkspace)
            {
                try { hwObj = ((dynamic)itemObj).GetHardwareConfiguration(); } catch { }
                if (hwObj != null) targetHw = hwObj;
            }

            object? sysObj = null;
            try
            {
                sysObj = ((dynamic)targetHw).GetAllSystems();
                WalkSystemsForProjectAndDataset(sysObj, 0, ref defaultProject, ref defaultDataset);
                if (!string.IsNullOrWhiteSpace(defaultProject) && !string.IsNullOrWhiteSpace(defaultDataset))
                    return;
            }
            catch { }
            finally { if (sysObj != null && Marshal.IsComObject(sysObj)) SafeReleaseCom(sysObj); }
        }
        finally
        {
            SafeReleaseCom(hwObj);
        }

        // 3. 備援：透過 GetAllReferecedDataBaseItems() 解析關聯的 Project 與 Dataset
        if (string.IsNullOrWhiteSpace(defaultProject) || string.IsNullOrWhiteSpace(defaultDataset))
        {
            object? refsObj = null;
            try
            {
                refsObj = ((dynamic)itemObj).GetAllReferecedDataBaseItems();
                foreach (object r in EnumerateComCollection(refsObj))
                {
                    try
                    {
                        string tn = string.Empty;
                        try { tn = Microsoft.VisualBasic.Information.TypeName(r) ?? string.Empty; } catch { }
                        string rName = TryReadComObjectName(r);
                        if (string.IsNullOrWhiteSpace(rName)) continue;

                        if (string.IsNullOrWhiteSpace(defaultProject) &&
                            (tn.Contains("Project", StringComparison.OrdinalIgnoreCase) || tn.Contains("Asap2Project", StringComparison.OrdinalIgnoreCase)))
                        {
                            defaultProject = rName;
                        }
                        else if (string.IsNullOrWhiteSpace(defaultDataset) &&
                                 (tn.Contains("DataSet", StringComparison.OrdinalIgnoreCase) || tn.Contains("Workbase", StringComparison.OrdinalIgnoreCase)))
                        {
                            defaultDataset = rName;
                        }
                    }
                    finally
                    {
                        SafeReleaseCom(r);
                    }
                }
            }
            catch { }
            finally { if (refsObj != null && Marshal.IsComObject(refsObj)) SafeReleaseCom(refsObj); }
        }
    }

    private static void WalkSystemsForProjectAndDataset(object? sysObj, int depth, ref string defaultProject, ref string defaultDataset)
    {
        if (sysObj == null || depth > 5) return;
        foreach (object sys in EnumerateComCollection(sysObj))
        {
            try
            {
                object? sysDevs = null;
                try { sysDevs = ((dynamic)sys).GetAllDevices(); } catch { }
                ExtractProjectAndDatasetFromDevices(sysDevs, ref defaultProject, ref defaultDataset);
                if (!string.IsNullOrWhiteSpace(defaultProject) && !string.IsNullOrWhiteSpace(defaultDataset))
                    return;

                object? subSys = null;
                try { subSys = ((dynamic)sys).GetAllSystems(); } catch { }
                if (subSys != null)
                {
                    try { WalkSystemsForProjectAndDataset(subSys, depth + 1, ref defaultProject, ref defaultDataset); }
                    finally { if (Marshal.IsComObject(subSys)) SafeReleaseCom(subSys); }
                }
            }
            finally
            {
                SafeReleaseCom(sys);
            }
        }
    }

    private static void ExtractProjectAndDatasetFromDevices(object? devsObj, ref string defaultProject, ref string defaultDataset)
    {
        if (devsObj == null) return;
        try
        {
            foreach (object devObj in EnumerateComCollection(devsObj))
            {
                dynamic dev = devObj;
                object? projObj = null;
                object? dsObj = null;
                try
                {
                    string dName = TryReadComObjectName(devObj);
                    if (dName.Equals("CalcDev", StringComparison.OrdinalIgnoreCase)) continue;

                    if (string.IsNullOrWhiteSpace(defaultProject))
                    {
                        try { projObj = dev.GetProject(); defaultProject = TryReadComObjectName(projObj); } catch { }
                        if (string.IsNullOrWhiteSpace(defaultProject))
                        {
                            try { defaultProject = ExtractIncaDbLeafName(Convert.ToString(dev.GetProjectDataBasePath())); } catch { }
                        }
                    }

                    if (string.IsNullOrWhiteSpace(defaultDataset))
                    {
                        try { dsObj = dev.GetDataset(); defaultDataset = TryReadComObjectName(dsObj); } catch { }
                        if (string.IsNullOrWhiteSpace(defaultDataset))
                        {
                            try { defaultDataset = ExtractIncaDbLeafName(Convert.ToString(dev.GetWorkingDataSetDataBasePath())); } catch { }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(defaultProject) && !string.IsNullOrWhiteSpace(defaultDataset))
                        return;
                }
                finally
                {
                    SafeReleaseCom(dsObj);
                    SafeReleaseCom(projObj);
                    SafeReleaseCom(devObj);
                }
            }
        }
        finally
        {
            if (Marshal.IsComObject(devsObj)) SafeReleaseCom(devsObj);
        }
    }

    private static List<IncaDatasetEntry> ReadProjectDatasets(object projectObj)
    {
        dynamic proj = projectObj;
        string pName = TryReadComObjectName(projectObj);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        LogScanPerfTrace("GetAllDataSets_Start", $"proj={pName}");
        // 優先使用 GetAllDataSetNames() 直接回傳字串陣列，免去建立大量 COM RCW，速度提升 10 倍以上
        try
        {
            object? namesObj = proj.GetAllDataSetNames();
            var fast = ReadProjectDatasetNamesFromArray(namesObj);
            if (fast.Count > 0)
            {
                sw.Stop();
                LogScanPerfTrace("GetAllDataSets_Done", $"proj={pName}; mode=Names; count={fast.Count}; ms={sw.ElapsedMilliseconds}");
                return fast;
            }
        }
        catch { }

        object? dsArrObj = null;
        try
        {
            try { dsArrObj = proj.GetAllDataSets(); }
            catch { try { dsArrObj = proj.AllDataSets(); } catch { } }

            var res = ReadProjectDatasetsFromArray(dsArrObj);
            sw.Stop();
            LogScanPerfTrace("GetAllDataSets_Done", $"proj={pName}; mode=ComArr; count={res.Count}; ms={sw.ElapsedMilliseconds}");
            return res;
        }
        catch
        {
            sw.Stop();
            LogScanPerfTrace("GetAllDataSets_Done", $"proj={pName}; mode=Error; count=0; ms={sw.ElapsedMilliseconds}");
            return new List<IncaDatasetEntry>();
        }
        finally { if (dsArrObj != null && Marshal.IsComObject(dsArrObj)) SafeReleaseCom(dsArrObj); }
    }

    private static List<IncaDatasetEntry> ReadProjectDatasetNamesFromArray(object? namesObj)
    {
        var list = new List<IncaDatasetEntry>();
        foreach (object item in EnumerateComCollection(namesObj))
        {
            string? full = item as string ?? TryReadComObjectName(item);
            if (string.IsNullOrWhiteSpace(full)) continue;
            string leaf = ExtractIncaDbLeafName(full);
            list.Add(new IncaDatasetEntry(string.IsNullOrWhiteSpace(leaf) ? full : leaf, full));
            if (Marshal.IsComObject(item)) SafeReleaseCom(item);
        }
        return list;
    }

    private static List<IncaDatasetEntry> ReadProjectDatasetsFromArray(object? dsArrObj)
    {
        var list = new List<IncaDatasetEntry>();
        foreach (object ds in EnumerateComCollection(dsArrObj))
        {
            try
            {
                string dsName = TryReadComObjectName(ds);
                if (string.IsNullOrWhiteSpace(dsName)) continue;

                string dsPath = dsName;
                try
                {
                    string p = Convert.ToString(((dynamic)ds).GetNameWithPath()) ?? "";
                    if (!string.IsNullOrWhiteSpace(p)) dsPath = p;
                }
                catch { }

                list.Add(new IncaDatasetEntry(dsName, dsPath));
            }
            finally
            {
                SafeReleaseCom(ds);
            }
        }
        return list;
    }

    /// <summary>自動開啟選定的 INCA Experiment / Workspace，並視需要指派關聯 Experiment、切換 Dataset 與最小化 INCA 主視窗後執行連線。</summary>
    public string OpenExperimentAndConnect(
        string? databaseName,
        string experimentFullPathOrName,
        string? experimentFolderPath,
        string? experimentName,
        string? datasetFullPathOrName,
        bool minimizeIncaWindow,
        string? targetExperimentName = null)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => OpenExperimentAndConnect(databaseName, experimentFullPathOrName, experimentFolderPath, experimentName, datasetFullPathOrName, minimizeIncaWindow, targetExperimentName));

        dynamic inca = EnsureIncaAppOnSta();
        dynamic? dbObj = null;
        object? targetExpItem = null;
        object? assignedExpItem = null;
        object? customExpItem = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(databaseName))
            {
                try { dbObj = inca.OpenDataBase(databaseName); } catch { }
            }
            if (dbObj == null)
                dbObj = inca.GetCurrentDataBase();

            if (dbObj == null)
                throw new InvalidOperationException("無法開啟指定的 INCA Database。");

            // 1. 優先依據資料夾路徑逐層呼叫 GetIncaFolder / GetSubFolder 定位目標項目
            if (!string.IsNullOrWhiteSpace(experimentName))
                targetExpItem = FindItemBySubFolderPath(dbObj, experimentFolderPath, experimentName);

            // 2. 備援：以 GetItemInFolder / GetItem 定位
            if (targetExpItem == null && !string.IsNullOrWhiteSpace(experimentName) && !string.IsNullOrWhiteSpace(experimentFolderPath))
            {
                try { targetExpItem = dbObj.GetItemInFolder(experimentName, experimentFolderPath); } catch { }
            }
            if (targetExpItem == null)
            {
                try { targetExpItem = dbObj.GetItem(experimentFullPathOrName); } catch { }
            }

            if (targetExpItem == null)
                throw new InvalidOperationException($"在 INCA 資料庫中找不到項目：{experimentFullPathOrName}");

            // 若選擇的是 Workspace (HardwareConfiguration_Dispatch)，取出或指派其關聯的 ExperimentEnvironment 開啟
            string targetType = string.Empty;
            try { targetType = Microsoft.VisualBasic.Information.TypeName(targetExpItem) ?? string.Empty; } catch { }
            object itemToOpen = targetExpItem;
            if (targetType.Contains("HardwareConfiguration", StringComparison.OrdinalIgnoreCase))
            {
                try { assignedExpItem = ((dynamic)targetExpItem).GetAssignedExperimentEnvironment(); } catch { }
                string currentAssignedName = assignedExpItem != null ? TryReadComObjectName(assignedExpItem) : string.Empty;

                if (!string.IsNullOrWhiteSpace(targetExperimentName) &&
                    (assignedExpItem == null || !string.Equals(currentAssignedName, targetExperimentName, StringComparison.OrdinalIgnoreCase)))
                {
                    customExpItem = FindItemBySubFolderPath(dbObj, experimentFolderPath, targetExperimentName);
                    if (customExpItem == null && !string.IsNullOrWhiteSpace(experimentFolderPath))
                    {
                        try { customExpItem = dbObj.GetItemInFolder(targetExperimentName, experimentFolderPath); } catch { }
                    }
                    if (customExpItem == null)
                    {
                        try { customExpItem = dbObj.GetItem($"{experimentFolderPath}\\{targetExperimentName}"); } catch { }
                    }
                    if (customExpItem == null)
                        throw new InvalidOperationException($"找不到要指派給工作區「{experimentName}」的 Experiment：{targetExperimentName}");

                    try { ((dynamic)targetExpItem).SetExperimentEnvironment(customExpItem); } catch { }
                    try { ((dynamic)customExpItem).SetHardwareConfiguration(targetExpItem); } catch { }
                    itemToOpen = customExpItem;
                }
                else
                {
                    if (assignedExpItem == null)
                        throw new InvalidOperationException($"工作區「{experimentName}」尚未關聯任何 Experiment，請先於右側選擇關聯 Experiment。");
                    itemToOpen = assignedExpItem;
                }
            }

            try { ((dynamic)itemToOpen).OpenExperiment(); }
            catch { ((dynamic)itemToOpen).Open(); }

            // 等待 INCA 完成開啟 Experiment
            object? openedExp = null;
            for (int i = 0; i < 30; i++)
            {
                try { openedExp = inca.GetOpenedExperiment(); } catch { }
                if (openedExp != null) break;
                Thread.Sleep(150);
            }

            if (openedExp != null && !string.IsNullOrWhiteSpace(datasetFullPathOrName))
            {
                TryApplyDatasetToOpenedExperiment(openedExp, dbObj, datasetFullPathOrName);
            }
            SafeReleaseCom(openedExp);

            if (minimizeIncaWindow)
            {
                try
                {
                    foreach (var proc in System.Diagnostics.Process.GetProcessesByName("Inca"))
                    {
                        if (proc.MainWindowHandle != IntPtr.Zero)
                            ShowWindow(proc.MainWindowHandle, 6); // SW_MINIMIZE
                    }
                }
                catch { }
            }
        }
        finally
        {
            SafeReleaseCom(customExpItem);
            SafeReleaseCom(assignedExpItem);
            SafeReleaseCom(targetExpItem);
            SafeReleaseCom(dbObj);
        }

        return Connect();
    }

    private static void LogScanPerfTrace(string stage, string detail)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "inca_scan_trace.csv");
            string safeDetail = (detail ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
            using var sw = new StreamWriter(logPath, append: true, Encoding.UTF8);
            sw.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{stage},{safeDetail}");
            sw.Flush();
        }
        catch { }
    }

    private static bool ContainsEncodedText(byte[] raw, string? text)
        => FindLastEncodedTextOffset(raw, text) >= 0;

    private static int FindLastEncodedTextOffset(byte[] raw, string? text)
    {
        if (raw.Length == 0 || raw.Length >= 2 * 1024 * 1024 || string.IsNullOrWhiteSpace(text))
            return -1;

        int best = -1;
        Encoding cp950;
        try { cp950 = Encoding.GetEncoding(950); }
        catch { cp950 = Encoding.UTF8; }

        Encoding[] encodings = new[] { Encoding.UTF8, cp950, Encoding.Unicode };
        foreach (var enc in encodings)
        {
            try
            {
                byte[] pattern = enc.GetBytes(text);
                if (pattern.Length == 0 || pattern.Length > raw.Length) continue;
                int idx = raw.AsSpan().LastIndexOf(pattern);
                if (idx > best) best = idx;
            }
            catch { }
        }
        return best;
    }

    private static object? FindSubFolderByPath(dynamic dbObj, string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return null;

        string[] parts = folderPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        object? currentFolder = null;
        try
        {
            object? rootFoldersObj = null;
            try { rootFoldersObj = dbObj.GetAllIncaFolders(); }
            catch { try { rootFoldersObj = dbObj.GetAllFolders(); } catch { } }

            foreach (object rf in EnumerateComCollection(rootFoldersObj))
            {
                bool keep = false;
                try
                {
                    if (string.Equals(TryReadComObjectName(rf), parts[0], StringComparison.OrdinalIgnoreCase))
                    {
                        currentFolder = rf;
                        keep = true;
                        break;
                    }
                }
                finally
                {
                    if (!keep) SafeReleaseCom(rf);
                }
            }
            if (rootFoldersObj != null && Marshal.IsComObject(rootFoldersObj)) SafeReleaseCom(rootFoldersObj);

            if (currentFolder == null)
            {
                try { currentFolder = dbObj.GetIncaFolder(parts[0]); }
                catch { try { currentFolder = dbObj.GetFolder(parts[0]); } catch { } }
            }
            if (currentFolder == null) return null;

            for (int i = 1; i < parts.Length; i++)
            {
                object? next = null;
                object? subFoldersObj = null;
                try
                {
                    try { subFoldersObj = ((dynamic)currentFolder).GetAllIncaSubFolders(); }
                    catch
                    {
                        try { subFoldersObj = ((dynamic)currentFolder).GetAllSubFolders(); }
                        catch
                        {
                            try { subFoldersObj = ((dynamic)currentFolder).GetSubFolders(); }
                            catch { try { subFoldersObj = ((dynamic)currentFolder).GetFolders(); } catch { } }
                        }
                    }

                    foreach (object sf in EnumerateComCollection(subFoldersObj))
                    {
                        bool keep = false;
                        try
                        {
                            if (string.Equals(TryReadComObjectName(sf), parts[i], StringComparison.OrdinalIgnoreCase))
                            {
                                next = sf;
                                keep = true;
                                break;
                            }
                        }
                        finally
                        {
                            if (!keep) SafeReleaseCom(sf);
                        }
                    }
                }
                finally
                {
                    if (subFoldersObj != null && Marshal.IsComObject(subFoldersObj)) SafeReleaseCom(subFoldersObj);
                }

                if (next == null)
                {
                    try { next = ((dynamic)currentFolder).GetIncaSubFolder(parts[i]); }
                    catch { try { next = ((dynamic)currentFolder).GetSubFolder(parts[i]); } catch { } }
                }

                SafeReleaseCom(currentFolder);
                currentFolder = next;
                if (currentFolder == null) return null;
            }

            return currentFolder;
        }
        catch
        {
            SafeReleaseCom(currentFolder);
            return null;
        }
    }

    private static object? FindItemBySubFolderPath(dynamic dbObj, string? folderPath, string itemName)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return null;

        object? currentFolder = FindSubFolderByPath(dbObj, folderPath);
        if (currentFolder == null) return null;

        try
        {

            object? direct = null;
            try { direct = ((dynamic)currentFolder).GetDataBaseItem(itemName); }
            catch { try { direct = ((dynamic)currentFolder).GetComponent(itemName); } catch { } }
            if (direct != null) return direct;

            object? compsObj = null;
            try
            {
                try { compsObj = ((dynamic)currentFolder).GetAllDataBaseItems(); }
                catch { try { compsObj = ((dynamic)currentFolder).GetAllComponents(); } catch { } }

                foreach (object comp in EnumerateComCollection(compsObj))
                {
                    bool keep = false;
                    try
                    {
                        string name = TryReadComObjectName(comp);
                        if (string.Equals(name, itemName, StringComparison.OrdinalIgnoreCase))
                        {
                            keep = true;
                            return comp;
                        }
                    }
                    finally
                    {
                        if (!keep) SafeReleaseCom(comp);
                    }
                }
            }
            catch { }
            finally { if (compsObj != null && Marshal.IsComObject(compsObj)) SafeReleaseCom(compsObj); }
        }
        finally
        {
            SafeReleaseCom(currentFolder);
        }

        return null;
    }

    private static void TryApplyDatasetToOpenedExperiment(object openedExp, dynamic dbObj, string datasetFullPathOrName)
    {
        dynamic exp = openedExp;
        dynamic? devices = null;
        object? dsObj = null;
        try
        {
            try { dsObj = dbObj.GetComponent(datasetFullPathOrName); } catch { }
            devices = exp.GetAllDevices();
            if (devices is Array devArr)
            {
                foreach (object? item in devArr)
                {
                    if (item == null) continue;
                    dynamic dev = item;
                    try
                    {
                        string dName = TryReadComObjectName(item);
                        if (!dName.Contains("XCP", StringComparison.OrdinalIgnoreCase) &&
                            !dName.Contains("ETK", StringComparison.OrdinalIgnoreCase))
                            continue;

                        bool switched = false;
                        try { dev.SetDataset(datasetFullPathOrName); switched = true; } catch { }
                        if (!switched && dsObj != null)
                        {
                            try { dev.SetDataset(dsObj); switched = true; } catch { }
                        }
                        if (!switched)
                        {
                            try { dev.SetWorkingDataSet(datasetFullPathOrName); switched = true; } catch { }
                        }
                        if (!switched && dsObj != null)
                        {
                            try { dev.SetWorkingDataSet(dsObj); } catch { }
                        }
                        break;
                    }
                    finally { SafeReleaseCom(item); }
                }
            }
        }
        catch { }
        finally
        {
            SafeReleaseCom(dsObj);
            SafeReleaseCom(devices);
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
                        catch { }
                    }
                }
            }
            catch { }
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
                }
            }
        }
        catch { }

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

    private static void LogDatasetOp(string message)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "inca_dataset_ops.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static object? ResolveDbItemByPath(object? dbObjRaw, string? fullPath)
    {
        if (dbObjRaw == null || string.IsNullOrWhiteSpace(fullPath))
            return null;

        dynamic dbObj = dbObjRaw;
        string trimmed = fullPath.Trim().Trim('\\');
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;

        try
        {
            object? direct = dbObj.GetItem(fullPath);
            if (direct != null) return direct;
        }
        catch { }

        if (!string.Equals(trimmed, fullPath, StringComparison.Ordinal))
        {
            try
            {
                object? directTrimmed = dbObj.GetItem(trimmed);
                if (directTrimmed != null) return directTrimmed;
            }
            catch { }
        }

        string[] parts = trimmed.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        string dbName = TryReadComObjectName(dbObjRaw);
        int startIdx = (!string.IsNullOrWhiteSpace(dbName) && string.Equals(parts[0], dbName, StringComparison.OrdinalIgnoreCase)) ||
                       string.Equals(parts[0], "DB", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;

        for (int s = startIdx; s <= Math.Min(1, parts.Length - 1); s++)
        {
            string leaf = parts[^1];
            string folderPath = parts.Length - s > 1
                ? string.Join("\\", parts[s..^1])
                : string.Empty;

            object? found = FindItemBySubFolderPath(dbObj, folderPath, leaf);
            if (found != null) return found;

            if (!string.IsNullOrEmpty(folderPath))
            {
                try
                {
                    found = dbObj.GetItemInFolder(leaf, folderPath);
                    if (found != null) return found;
                }
                catch { }
            }

            try
            {
                string relPath = string.Join("\\", parts[s..]);
                found = dbObj.GetItem(relPath);
                if (found != null) return found;
            }
            catch { }
        }

        return null;
    }

    /// <summary>在 STA 執行緒即時解析目前 INCA 開啟中 Experiment 的標定裝置、Project、父資料夾與 Working/Reference DataSet。</summary>
    private bool ResolveActiveCalibrationContextOnSta(
        bool requireWorkingDataSet,
        out object? expObj,
        out object? dbObj,
        out object? devObj,
        out object? projObj,
        out object? parentFolderObj,
        out object? wpObj,
        out string projPath,
        out string wpPath,
        out string errorMsg)
    {
        expObj = null;
        dbObj = null;
        devObj = null;
        projObj = null;
        parentFolderObj = null;
        wpObj = null;
        projPath = string.Empty;
        wpPath = string.Empty;
        errorMsg = string.Empty;

        dynamic? inca = EnsureIncaAppOnSta();
        if (inca == null)
        {
            errorMsg = "無法連接 INCA COM 應用程式。";
            LogDatasetOp($"ResolveContext failed: {errorMsg}");
            return false;
        }

        try { expObj = inca.GetOpenedExperiment(); } catch (Exception ex) { LogDatasetOp($"GetOpenedExperiment ex: {ex.Message}"); }
        if (expObj == null && _experiment != null)
        {
            try
            {
                string cachedName = TryReadComObjectName(_experiment);
                if (!string.IsNullOrWhiteSpace(cachedName))
                    expObj = _experiment;
            }
            catch { }
        }
        if (expObj == null)
        {
            errorMsg = "目前 INCA 尚未開啟 Experiment。";
            LogDatasetOp($"ResolveContext failed: {errorMsg}");
            return false;
        }

        try { dbObj = inca.GetCurrentDataBase(); } catch (Exception ex) { LogDatasetOp($"GetCurrentDataBase ex: {ex.Message}"); }

        var diag = new System.Text.StringBuilder();
        string expName = TryReadComObjectName(expObj);
        string dbName = dbObj != null ? TryReadComObjectName(dbObj) : "(null)";
        diag.Append($"Exp={expName}, DB={dbName}");

        dynamic? devices = null;
        try
        {
            devices = ((dynamic)expObj).GetAllDevices();
            if (devices is Array devArr)
            {
                var candidates = new List<object>();
                foreach (object? item in devArr)
                {
                    if (item != null) candidates.Add(item);
                }

                // 優先檢查 XCP/ETK 裝置，其次檢查其餘任何具備 Project/Dataset 路徑的裝置
                var ordered = candidates
                    .OrderByDescending(d =>
                    {
                        string n = TryReadComObjectName(d);
                        return n.Contains("XCP", StringComparison.OrdinalIgnoreCase) ||
                               n.Contains("ETK", StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();

                foreach (object item in ordered)
                {
                    if (devObj != null)
                        continue;

                    string dName = TryReadComObjectName(item);
                    string curProjPath = string.Empty;
                    string curWpPath = string.Empty;
                    string curRpPath = string.Empty;
                    object? curProjObj = null;
                    object? curWpObj = null;
                    object? curParentObj = null;

                    try
                    {
                        dynamic dev = item;
                        try { curProjPath = Convert.ToString(dev.GetProjectDataBasePath()) ?? string.Empty; } catch (Exception ex) { diag.Append($" | [{dName}] GetProjectDataBasePath ex={ex.Message}"); }
                        try { curWpPath = Convert.ToString(dev.GetWorkingDataSetDataBasePath()) ?? string.Empty; } catch (Exception ex) { diag.Append($" | [{dName}] GetWorkingDataSetDataBasePath ex={ex.Message}"); }
                        try { curRpPath = Convert.ToString(dev.GetReferenceDataSetDataBasePath()) ?? string.Empty; } catch { }

                        diag.Append($" | [{dName}] projPath='{curProjPath}' wpPath='{curWpPath}' rpPath='{curRpPath}'");

                        if (string.IsNullOrWhiteSpace(curProjPath) && string.IsNullOrWhiteSpace(curWpPath))
                            continue;

                        curProjObj = ResolveDbItemByPath(dbObj, curProjPath);
                        curWpObj = ResolveDbItemByPath(dbObj, curWpPath);

                        if (curWpObj == null && curProjObj != null && !string.IsNullOrWhiteSpace(curWpPath))
                        {
                            string wpLeaf = ExtractIncaDbLeafName(curWpPath);
                            if (!string.IsNullOrWhiteSpace(wpLeaf))
                            {
                                try { curWpObj = ((dynamic)curProjObj).DataSetForName(wpLeaf); } catch { }
                            }
                        }
                        if (curProjObj == null && curWpObj != null)
                        {
                            try { curProjObj = ((dynamic)curWpObj).GetProject(); } catch { }
                        }

                        if (curWpObj != null)
                        {
                            try { curParentObj = ((dynamic)curWpObj).GetParentFolder(); } catch { }
                            if (curParentObj == null)
                            {
                                try { curParentObj = ((dynamic)curWpObj).GetParent(); } catch { }
                            }
                        }

                        bool matched = curProjObj != null && (!requireWorkingDataSet || curWpObj != null);
                        if (matched)
                        {
                            devObj = item;
                            projObj = curProjObj;
                            wpObj = curWpObj;
                            parentFolderObj = curParentObj;
                            projPath = curProjPath;
                            wpPath = curWpPath;
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        diag.Append($" | [{dName}] ex={ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            diag.Append($" | GetAllDevices ex={ex.Message}");
        }

        if (devObj != null && projObj != null && (!requireWorkingDataSet || wpObj != null))
            return true;

        parentFolderObj = null;
        wpObj = null;
        projObj = null;
        devObj = null;
        dbObj = null;
        expObj = null;

        errorMsg = requireWorkingDataSet
            ? "無法取得目前 Working Dataset 或所屬 Project。"
            : "無法取得目前裝置對應的 Project。";
        LogDatasetOp($"ResolveContext failed (requireWP={requireWorkingDataSet}): {diag}");
        return false;
    }

    /// <summary>取得目前已連線 Experiment 對應標定裝置所屬 Project 的完整 Dataset 清單。</summary>
    public (string ProjectName, List<IncaDatasetEntry> Datasets) GetOpenedExperimentProjectDatasets()
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(GetOpenedExperimentProjectDatasets);

        object? expObj = null, dbObj = null, devObj = null, projObj = null, parentFolderObj = null, wpObj = null;
        try
        {
            if (!ResolveActiveCalibrationContextOnSta(false, out expObj, out dbObj, out devObj, out projObj, out parentFolderObj, out wpObj, out string projPath, out _, out _))
                return (string.Empty, new List<IncaDatasetEntry>());

            string projName = TryReadComObjectName(projObj);
            if (string.IsNullOrWhiteSpace(projName))
                projName = ExtractIncaDbLeafName(projPath);
            var datasets = ReadProjectDatasets(projObj!);
            return (projName, datasets);
        }
        catch (Exception ex)
        {
            LogDatasetOp($"GetOpenedExperimentProjectDatasets ex: {ex.Message}");
            return (string.Empty, new List<IncaDatasetEntry>());
        }
    }

    private static void LogSaveAsTrace(string message)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "inca_saveas_trace.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private int _datasetOpInProgress;
    private string _lastSaveAsSourcePath = string.Empty;
    private DateTime _lastSaveAsTimestampUtc = DateTime.MinValue;

    /// <summary>透過 INCA COM DataSet.CopyToFolder() / Copy() / Duplicate() 另存新 Dataset，並可選擇立即切換為目前 Working Dataset。</summary>
    public (bool Success, string Message, string NewDatasetPath) SaveAsNewDataset(string newDatasetName, bool switchToWorkingPage)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => SaveAsNewDataset(newDatasetName, switchToWorkingPage));

        if (Interlocked.CompareExchange(ref _datasetOpInProgress, 1, 0) != 0)
            return (false, "Dataset 操作進行中，請勿重複執行。", string.Empty);

        try
        {
            return SaveAsNewDatasetCore(newDatasetName, switchToWorkingPage);
        }
        finally
        {
            Interlocked.Exchange(ref _datasetOpInProgress, 0);
        }
    }

    private (bool Success, string Message, string NewDatasetPath) SaveAsNewDatasetCore(string newDatasetName, bool switchToWorkingPage)
    {

        string cleanName = (newDatasetName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
            return (false, "請輸入新的 Dataset 名稱。", string.Empty);

        if (IsMeasurementRunning())
            return (false, "量測進行中，無法另存 Dataset，請先停止量測。", string.Empty);

        object? expObj = null, dbObj = null, devObj = null, projObj = null, parentFolderObj = null, wpObj = null;
        object? existObj = null, dupObj = null;
        try
        {
            if (!ResolveActiveCalibrationContextOnSta(true, out expObj, out dbObj, out devObj, out projObj, out parentFolderObj, out wpObj, out _, out string wpPath, out string err))
                return (false, err, string.Empty);

            LogSaveAsTrace($"COM.SaveAsNewDatasetCore | newName={cleanName} | wpPath={wpPath}{Environment.NewLine}{Environment.StackTrace}");
            if ((DateTime.UtcNow - _lastSaveAsTimestampUtc).TotalSeconds < 2.0 &&
                string.Equals(_lastSaveAsSourcePath, wpPath, StringComparison.OrdinalIgnoreCase))
            {
                LogSaveAsTrace($"BLOCKED duplicate SaveAs within 2s | newName={cleanName} | wpPath={wpPath}");
                return (false, "2 秒內偵測到重複的另存請求，已自動阻擋。", string.Empty);
            }

            try { existObj = ((dynamic)projObj!).DataSetForName(cleanName); } catch { }
            if (existObj != null)
                return (false, $"Dataset「{cleanName}」已存在，請改用其他名稱。", string.Empty);

            dupObj = ((dynamic)wpObj!).Duplicate();
            LogSaveAsTrace($"Duplicate returned {(dupObj == null ? "null" : "object")}");
            if (dupObj == null)
                return (false, "INCA DataSet.Duplicate() 失敗（未回傳新物件）。", string.Empty);

            try
            {
                ((dynamic)dupObj).SetName(cleanName);
            }
            catch (Exception renameEx)
            {
                LogSaveAsTrace($"SetName ex: {renameEx.Message}");
                return (false, $"已複製但重新命名為「{cleanName}」失敗：{renameEx.Message}", string.Empty);
            }

            _lastSaveAsSourcePath = wpPath;
            _lastSaveAsTimestampUtc = DateTime.UtcNow;

            string newFullPath = cleanName;
            try
            {
                string p = Convert.ToString(((dynamic)dupObj).GetNameWithPath()) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(p)) newFullPath = p;
            }
            catch { }

            if (switchToWorkingPage)
            {
                dynamic dev = devObj!;
                bool ok = Convert.ToBoolean(dev.SetWorkingDataSet((dynamic)dupObj));
                if (!ok)
                    return (false, $"已另存「{cleanName}」，但切換為 Working Dataset 失敗。", newFullPath);
                try { dev.SwitchToWorkingPage(); } catch { }
                IsWorkingPage = true;
                foreach (var ce in _calElementCache.Values) SafeReleaseCom(ce);
                _calElementCache.Clear();
                RefreshOpenedExperimentBinding();
                return (true, $"✅ 已另存新 Dataset「{cleanName}」並切換為目前 WP", newFullPath);
            }

            return (true, $"✅ 已另存新 Dataset「{cleanName}」", newFullPath);
        }
        catch (Exception ex)
        {
            LogDatasetOp($"SaveAsNewDataset ex: {ex.Message}");
            return (false, $"另存 Dataset 失敗：{ex.Message}", string.Empty);
        }
    }

    /// <summary>在不關閉 Experiment 的前提下，切換已開啟 Experiment 的 Working Dataset (WP) 或 Reference Page。</summary>
    public (bool Success, string Message) SwitchActiveDataset(string datasetPathOrName, bool asWorkingPage = true)
    {
        if (!_sta.IsOnStaThread)
            return _sta.Invoke(() => SwitchActiveDataset(datasetPathOrName, asWorkingPage));

        string targetQuery = (datasetPathOrName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetQuery))
            return (false, "請選擇要切換的目標 Dataset。");

        if (IsMeasurementRunning())
            return (false, "量測進行中，無法切換 Dataset，請先停止量測。");

        object? expObj = null, dbObj = null, devObj = null, projObj = null, parentFolderObj = null, wpObj = null;
        object? dsObj = null;
        try
        {
            if (!ResolveActiveCalibrationContextOnSta(false, out expObj, out dbObj, out devObj, out projObj, out parentFolderObj, out wpObj, out string projPath, out _, out string err))
                return (false, err);

            dynamic dev = devObj!;
            if (!asWorkingPage)
            {
                try { dev.SwitchToReferencePage(); }
                catch (Exception rpEx) { return (false, $"切換 Reference Page 失敗：{rpEx.Message}"); }
                IsWorkingPage = false;
                foreach (var ce in _calElementCache.Values) SafeReleaseCom(ce);
                _calElementCache.Clear();
                RefreshOpenedExperimentBinding();
                return (true, "✅ 已切換至 Reference Page (RP)");
            }

            dsObj = ResolveDbItemByPath(dbObj, targetQuery);
            if (dsObj == null && !string.IsNullOrWhiteSpace(projPath) && !targetQuery.StartsWith(projPath, StringComparison.OrdinalIgnoreCase))
            {
                dsObj = ResolveDbItemByPath(dbObj, $"{projPath.TrimEnd('\\')}\\{targetQuery.TrimStart('\\')}");
            }
            if (dsObj == null)
            {
                try { dsObj = ((dynamic)projObj!).DataSetForName(targetQuery); } catch { }
            }
            if (dsObj == null)
            {
                string leaf = ExtractIncaDbLeafName(targetQuery);
                if (!string.IsNullOrWhiteSpace(leaf) && !string.Equals(leaf, targetQuery, StringComparison.OrdinalIgnoreCase))
                {
                    try { dsObj = ((dynamic)projObj!).DataSetForName(leaf); } catch { }
                }
            }
            if (dsObj == null)
                return (false, $"在 Project 中找不到 Dataset：{targetQuery}");

            bool ok = Convert.ToBoolean(dev.SetWorkingDataSet((dynamic)dsObj));
            if (!ok)
                return (false, $"INCA SetWorkingDataSet 失敗（請確認非唯讀或硬體狀態允許切換）。");

            try { dev.SwitchToWorkingPage(); } catch { }
            IsWorkingPage = true;
            foreach (var ce in _calElementCache.Values) SafeReleaseCom(ce);
            _calElementCache.Clear();
            RefreshOpenedExperimentBinding();
            string dsDisplay = TryReadComObjectName(dsObj);
            return (true, $"✅ 已切換 Working Dataset (WP) 為：{dsDisplay}");
        }
        catch (Exception ex)
        {
            LogDatasetOp($"SwitchActiveDataset ex: {ex.Message}");
            return (false, $"切換 Dataset 失敗：{ex.Message}");
        }
    }

    public Task DisconnectAsync() => _sta.RunAsync(() =>
    {
        Disconnect();
        return true;
    });

    /// <summary>徹底釋放所有快取的 COM 物件指標並重設參考為 null，避免二次連線沿用殘留 RCW。</summary>
    public void ResetComReferences()
    {
        if (!_sta.IsOnStaThread)
        {
            _sta.Invoke(ResetComReferences);
            return;
        }

        var toRelease = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (object? item in _calElementCache.Values)
        {
            if (item != null)
                toRelease.Add(item);
        }
        _calElementCache.Clear();

        try { ReleaseMeasureDataItemCache(); }
        catch (InvalidComObjectException) { }
        catch (COMException) { }
        catch { }

        foreach (object? item in _measElementCache.Values)
        {
            if (item != null)
                toRelease.Add(item);
        }
        _measElementCache.Clear();

        _activeMeasureLabels.Clear();
        _slowSkipCounter.Clear();
        _slowBackoffLevel.Clear();
        _lastActiveLabelsRefreshUtc = DateTime.MinValue;
        _cleanNameToIncaFullName.Clear();

        object? expEnvObj = (object?)_expEnvironment;
        object? expObj = (object?)_experiment;
        object? incaObj = (object?)_inca;
        _expEnvironment = null;
        _experiment = null;
        _inca = null;

        if (expEnvObj != null) toRelease.Add(expEnvObj);
        if (expObj != null) toRelease.Add(expObj);
        if (incaObj != null) toRelease.Add(incaObj);

        foreach (object comObj in toRelease)
        {
            try { SafeReleaseCom(comObj); }
            catch (InvalidComObjectException) { }
            catch (COMException) { }
            catch { }
        }

        _boundExperimentName = string.Empty;
        _consecutiveValidateFails = 0;
        _consecutiveAliveFails = 0;
        _connectedUtc = DateTime.MinValue;
        _lastSaveAsSourcePath = string.Empty;
        _lastSaveAsTimestampUtc = DateTime.MinValue;
        Interlocked.Exchange(ref _datasetOpInProgress, 0);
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

        ResetComReferences();
    }

    private static bool IsComDisconnectException(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            int hr = cur.HResult;
            if (hr == unchecked((int)0x80010001) || hr == unchecked((int)0x8001010A))
                return false; // 暫時性 COM 忙碌 (RPC_E_CALL_REJECTED / RETRYLATER)

            if (cur is COMException ||
                hr == unchecked((int)0x800706BA) || // RPC_S_SERVER_UNAVAILABLE
                hr == unchecked((int)0x80010108) || // RPC_E_DISCONNECTED
                hr == unchecked((int)0x800401FD) || // CO_E_OBJNOTCONNECTED
                hr == 4501)
                return true;
        }
        return false;
    }

    private static string TryReadActiveExperimentNameFromDb(dynamic? incaApp)
    {
        if (incaApp == null) return string.Empty;
        object? dbObj = null;
        object? activeHw = null;
        object? assignedExp = null;
        try
        {
            dbObj = incaApp.GetCurrentDataBase();
            if (dbObj == null) return string.Empty;
            activeHw = ((dynamic)dbObj).GetActiveHardwareConfiguration();
            if (activeHw == null) return string.Empty;
            assignedExp = ((dynamic)activeHw).GetAssignedExperimentEnvironment();
            return TryReadComObjectName(assignedExp);
        }
        catch { return string.Empty; }
        finally
        {
            SafeReleaseCom(assignedExp);
            SafeReleaseCom(activeHw);
            SafeReleaseCom(dbObj);
        }
    }

    /// <summary>確保快取秒連完成後，同步取得並保存目前 INCA 的 GetOpenedExperiment() 參考與真實 Experiment 名稱。</summary>
    public void RefreshOpenedExperimentBinding()
    {
        if (!_sta.IsOnStaThread)
        {
            _sta.Invoke(RefreshOpenedExperimentBinding);
            return;
        }

        object? opened = null;
        try
        {
            dynamic incaApp = _inca ?? EnsureIncaAppOnSta();
            opened = incaApp.GetOpenedExperiment();
            if (opened == null) return;

            string realName = TryReadComObjectName(opened);
            if (string.IsNullOrWhiteSpace(realName))
                realName = TryReadActiveExperimentNameFromDb(incaApp);
            if (!string.IsNullOrWhiteSpace(realName))
            {
                ExperimentName = realName;
                _boundExperimentName = realName;
            }

            if (_experiment == null)
            {
                _experiment = opened;
            }
            _consecutiveAliveFails = 0;
            _consecutiveValidateFails = 0;
        }
        catch { }
    }

    public int CurrentStaThreadId => _sta.StaThreadId;

    /// <summary>不等待卡死的 STA 佇列，立即將連線旗標清為離線並重建新的 STA 排程器供下次連線使用。</summary>
    public void ForceDetachAndRotateSta()
    {
        IsConnected = false;
        IsWorkingPage = true;
        IsMeasuring = false;
        IsMonitoring = false;
        IsIncaRecording = false;
        ExperimentName = string.Empty;
        WorkspaceName = string.Empty;
        DeviceNames.Clear();

        var oldSta = _sta;
        int oldTid = oldSta.StaThreadId;
        _sta = new StaThreadDispatcher("IncaComStaWorker");
        int newTid = _sta.StaThreadId;
        try { oldSta.Dispose(); } catch { }
        _expEnvironment = null;
        _experiment = null;
        _inca = null;
        _boundExperimentName = string.Empty;
        _consecutiveValidateFails = 0;
        _consecutiveAliveFails = 0;
        _connectedUtc = DateTime.MinValue;
        LogHeartbeatTrace(nameof(ForceDetachAndRotateSta), "RotatedSta", $"oldStaTid={oldTid}; newStaTid={newTid}");
    }

    internal static void LogHeartbeatTraceExternal(string funcName, string condition, string detail, Exception? ex = null)
        => LogHeartbeatTrace(funcName, condition, detail, ex);

    private static void LogHeartbeatTrace(string funcName, string condition, string detail, Exception? ex = null)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "inca_heartbeat_trace.log");
            int tid = Environment.CurrentManagedThreadId;
            var apt = Thread.CurrentThread.GetApartmentState();
            string exInfo = ex == null
                ? "None"
                : $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}";
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Thread={tid} ({apt}) | Func={funcName} | Cond={condition} | {detail} | Ex={exInfo}";

            var lines = new List<string>();
            if (File.Exists(logPath))
            {
                lines.AddRange(File.ReadAllLines(logPath, Encoding.UTF8));
            }
            lines.Add(entry);
            if (lines.Count > 100)
                lines = lines.Skip(lines.Count - 100).ToList();

            using var sw = new StreamWriter(logPath, append: false, Encoding.UTF8);
            foreach (string line in lines)
                sw.WriteLine(line);
            sw.Flush();
        }
        catch { }
    }

    /// <summary>依官方 CHM 規範於 STA 執行緒檢查目前開啟中的 Experiment 是否仍存活（含 3 秒寬限期與連續 2 次確認）。</summary>
    public bool IsExperimentStillAlive(out string reason)
    {
        if (!_sta.IsOnStaThread)
        {
            string r = string.Empty;
            bool ok = _sta.Invoke(() => IsExperimentStillAlive(out r));
            reason = r;
            return ok;
        }

        reason = string.Empty;
        if (!IsConnected)
        {
            LogHeartbeatTrace(nameof(IsExperimentStillAlive), "IsConnected==false", $"_incaNull={_inca == null}");
            reason = "偵測到 INCA Experiment 已關閉，已自動斷線。";
            return false;
        }

        if (_connectedUtc != DateTime.MinValue && (DateTime.UtcNow - _connectedUtc).TotalSeconds < 3.0)
            return true;

        object? activeExpObj = null;
        try
        {
            dynamic incaApp = _inca ?? EnsureIncaAppOnSta();
            activeExpObj = incaApp.GetOpenedExperiment();
            if (activeExpObj == null)
            {
                int fails = ++_consecutiveAliveFails;
                LogHeartbeatTrace(nameof(IsExperimentStillAlive), "GetOpenedExperiment()==null", $"fails={fails}");
                if (fails < 2)
                    return true;
                reason = "偵測到 INCA Experiment 已關閉，已自動斷線。";
                return false;
            }

            // 官方 CHM: GetOpenedExperimentView() 在 Experiment 視窗關閉時回傳 null
            bool viewClosed = false;
            try
            {
                object? viewObj = incaApp.GetOpenedExperimentView();
                if (viewObj == null)
                    viewClosed = true;
            }
            catch { }
            if (viewClosed)
            {
                int fails = ++_consecutiveAliveFails;
                LogHeartbeatTrace(nameof(IsExperimentStillAlive), "GetOpenedExperimentView()==null", $"fails={fails}");
                if (fails < 2)
                    return true;
                reason = "偵測到 INCA Experiment 已關閉，已自動斷線。";
                return false;
            }

            // 官方 CHM: 僅呼叫 Experiment.IsExperiment() 驗證有效，不在心跳中額外呼叫 IsMeasurementRunning() 以免關閉瞬間觸發 4501
            bool isExp = Convert.ToBoolean(((dynamic)activeExpObj).IsExperiment());
            if (!isExp)
            {
                int fails = ++_consecutiveAliveFails;
                LogHeartbeatTrace(nameof(IsExperimentStillAlive), "IsExperiment()==false", $"fails={fails}");
                if (fails < 2)
                    return true;
                reason = "偵測到 INCA Experiment 已關閉，已自動斷線。";
                return false;
            }

            if (_experiment == null)
            {
                _experiment = activeExpObj;
            }

            _consecutiveAliveFails = 0;
            LogHeartbeatTrace(nameof(IsExperimentStillAlive), "Alive", $"name={ExperimentName}");
            return true;
        }
        catch (Exception ex)
        {
            bool is4501 = ex.Message.Contains("4501", StringComparison.OrdinalIgnoreCase) ||
                          ex.Message.Contains("experiment is not valid", StringComparison.OrdinalIgnoreCase);
            if (is4501)
            {
                LogHeartbeatTrace(nameof(IsExperimentStillAlive), "Com4501ImmediateDisconnect", "4501 detected", ex);
                reason = "偵測到 INCA Experiment 已關閉 (4501)，已自動斷線。";
                return false;
            }
            if (IsComDisconnectException(ex))
            {
                int fails = ++_consecutiveAliveFails;
                LogHeartbeatTrace(nameof(IsExperimentStillAlive), "ComDisconnectException", $"fails={fails}", ex);
                if (fails >= 2)
                {
                    reason = "偵測到 INCA Experiment 已關閉，已自動斷線。";
                    return false;
                }
            }
            else
            {
                LogHeartbeatTrace(nameof(IsExperimentStillAlive), "TransientOrNonComException", $"fails={_consecutiveAliveFails}", ex);
            }

            return true;
        }
    }

    private int _validateTickCounter;

    /// <summary>檢查原本綁定的 Experiment 是否仍開啟且有效；若使用者在 INCA 關閉 Experiment，連續 3 次確認後安全釋放。</summary>
    public bool ValidateBoundExperiment(out string reason)
    {
        if (!_sta.IsOnStaThread)
        {
            string r = string.Empty;
            bool ok = _sta.Invoke(() => ValidateBoundExperiment(out r));
            reason = r;
            return ok;
        }

        reason = string.Empty;
        if (!IsConnected || _experiment is null)
            return false;

        bool inGracePeriod = _connectedUtc != DateTime.MinValue && (DateTime.UtcNow - _connectedUtc).TotalSeconds < 3.0;
        object? activeExpObj = null;
        try
        {
            // 1. 每輪先透過 Application.GetOpenedExperiment() 確認前景 Experiment 未關閉，避免後續誤觸已失效的 _experiment 造成卡死
            if (_inca is not null)
            {
                dynamic incaApp = _inca;
                activeExpObj = incaApp.GetOpenedExperiment();
                if (activeExpObj == null)
                {
                    if (inGracePeriod || ++_consecutiveValidateFails < 2)
                        return false; // 暫停本輪 GetIncaLiveStatus/CheckMemoryPageStatus，避免對關閉中的 COM 呼叫卡死
                    LogHeartbeatTrace(nameof(ValidateBoundExperiment), "exp==null (2x)", $"fails={_consecutiveValidateFails}; bound={_boundExperimentName}");
                    reason = "INCA Experiment 已關閉，已自動斷線。";
                    ForceDisconnectSilently();
                    ExperimentDetached?.Invoke(reason);
                    return false;
                }

                // IncaOnlineExperiment_Dispatch 無 GetName() 方法，僅確認物件非 null 且可正常呼叫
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
            if (IsComDisconnectException(ex))
            {
                if (!inGracePeriod && ++_consecutiveValidateFails >= 2)
                {
                    LogHeartbeatTrace(nameof(ValidateBoundExperiment), "ComDisconnectException (2x)", $"fails={_consecutiveValidateFails}", ex);
                    reason = "INCA Experiment 已關閉，已自動斷線。";
                    ForceDisconnectSilently();
                    ExperimentDetached?.Invoke(reason);
                    return false;
                }
            }

            // 一般 C# 例外 (如 0x80131500) 或暫時性 COM 忙碌 (0x80010001 / 0x8001010A) 不切斷連線
            return true;
        }
    }

    private void ForceDisconnectSilently()
    {
        // 偵測到 INCA 端關閉 Experiment 或 COM 中斷時，立即切換旗標並徹底釋放所有 COM 參考
        IsMonitoring = false;
        IsConnected = false;
        IsWorkingPage = true;
        IsMeasuring = false;
        IsIncaRecording = false;
        ExperimentName = string.Empty;
        WorkspaceName = string.Empty;
        DeviceNames.Clear();

        ResetComReferences();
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
                    }
                }
            }
        }
        catch { }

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
                    }
                }
                if (ecuInfos.Count > 0)
                    dsInfo = string.Join(" | ", ecuInfos.Distinct(StringComparer.OrdinalIgnoreCase));
                else if (DeviceNames.Count > 0)
                    dsInfo = string.Join("_", DeviceNames);
            }
        }
        catch { }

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

    /// <summary>
    /// 安全讀取 MeasureElement 的真實物理單位：支援直接字串或 COM Unit 物件 (GetName)，
    /// 依序嘗試 MeasureElement、GetDatabaseObject/GetAsap2Label 與 GetValue，並於首次呼叫輸出診斷資訊。
    /// </summary>
    private static bool _loggedMeasUnitDiag;
    private static bool _compuMethodHasUnit = true;
    private static string _compuMethodUnitMethod = string.Empty;
    private static string TryReadElementUnit(dynamic el)
    {
        if (_loggedMeasUnitDiag && !_compuMethodHasUnit)
            return string.Empty;

        object? lblObj = null;
        object? cmObj = null;
        try
        {
            lblObj = el.GetAsap2Label();
            if (lblObj == null) return string.Empty;

            cmObj = ((dynamic)lblObj).GetCompuMethod();
            if (cmObj == null) return string.Empty;

            if (!_loggedMeasUnitDiag)
            {
                _loggedMeasUnitDiag = true;
                string methods = DumpComMethods(cmObj);
                try
                {
                    File.WriteAllText(
                        Path.Combine(Path.GetTempPath(), "inca_meas_unit_diag.txt"),
                        $"compuMethod methods: {methods}");
                }
                catch { }

                foreach (string candidate in new[] { "GetUnit", "GetPhysicalUnit", "GetPhysUnit", "GetDisplayUnit", "GetUnitName" })
                {
                    if (methods.Contains($"{candidate}(0)", StringComparison.OrdinalIgnoreCase))
                    {
                        _compuMethodUnitMethod = candidate;
                        break;
                    }
                }
                _compuMethodHasUnit = !string.IsNullOrEmpty(_compuMethodUnitMethod);
                if (!_compuMethodHasUnit)
                    return string.Empty;
            }

            object? raw = cmObj.GetType().InvokeMember(
                _compuMethodUnitMethod,
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                cmObj,
                null);
            string unit = Convert.ToString(raw)?.Trim() ?? string.Empty;
            return (string.IsNullOrEmpty(unit) || unit == "-" || unit.Contains("__ComObject", StringComparison.Ordinal))
                ? string.Empty
                : unit;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            SafeReleaseCom(cmObj);
            SafeReleaseCom(lblObj);
        }
    }

    /// <summary>極速版量測清單枚舉：同時讀取 Name、Comment (Description / LongIdentifier) 與 Unit，並即時回報進度。</summary>
    public List<(string Name, string DeviceName, string FullIncaName, string Comment, string Unit)> FetchAllMeasureMetadataFromIncaFast(
        Action<int, int>? onProgress = null)
    {
        var result = new List<(string Name, string DeviceName, string FullIncaName, string Comment, string Unit)>(8192);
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
                        string unit = TryReadElementUnit(el);
                        result.Add((cleanName, devName, fullName, comment, unit));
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
