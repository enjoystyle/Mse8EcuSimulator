using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.Views;

public sealed class DatasetDisplayNameConverter : System.Windows.Data.IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (values.Length > 0 && values[0] is IncaComTarget.IncaDatasetEntry ds)
        {
            var proj = values.Length > 1 ? values[1] as IncaComTarget.IncaProjectEntry : null;
            return IncaLauncherDialog.FormatDatasetDisplayName(proj, ds);
        }
        return values.Length > 0 ? (values[0]?.ToString() ?? string.Empty) : string.Empty;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class IncaLauncherDialog : Window
{
    public sealed class CatalogTreeNode
    {
        public string Name { get; set; } = string.Empty;
        public string FolderPath { get; set; } = string.Empty;
        public string FullDbPath { get; set; } = string.Empty;
        public string NodeKind { get; set; } = "Folder"; // Folder | Experiment | Workspace | Project
        public bool IsExpanded { get; set; }
        public IncaComTarget.IncaExperimentEntry? ExperimentEntry { get; set; }
        public IncaComTarget.IncaProjectEntry? ProjectEntry { get; set; }
        public List<CatalogTreeNode> Children { get; set; } = new();

        public string Icon => NodeKind switch
        {
            "Experiment" => "🧪",
            "Workspace" => "🖥",
            "Project" => "📦",
            _ => "📁"
        };

        public string KindBadge => NodeKind == "Folder" ? string.Empty : NodeKind;

        public Visibility BadgeVisibility => NodeKind == "Folder" ? Visibility.Collapsed : Visibility.Visible;

        public FontWeight NameFontWeight => NodeKind == "Folder" ? FontWeights.SemiBold : FontWeights.Normal;

        public string BadgeBg => NodeKind switch
        {
            "Experiment" => "#DCFCE7",
            "Workspace" => "#E0F2FE",
            "Project" => "#FEF3C7",
            _ => "Transparent"
        };

        public string BadgeFg => NodeKind switch
        {
            "Experiment" => "#166534",
            "Workspace" => "#0369A1",
            "Project" => "#92400E",
            _ => "Transparent"
        };
    }

    private readonly IncaComTarget _incaTarget;
    private IncaComTarget.IncaDatabaseTreeInfo? _treeInfo;
    private List<CatalogTreeNode> _fullTreeRoots = new();
    private bool _suppressDbSelectionChanged;
    private bool _suppressWorkspaceExpSelectionChanged;
    private CancellationTokenSource? _scanCts;
    private readonly HashSet<string> _loadedProjectDatasets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _freshFetchedProjectsInSession = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resolvedFolderBindings = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _expFilterDebounceTimer;
    private int _treeSelectionVersion;
    private string? _pendingDefaultDatasetName;
    private string? _activeNodeBoundProject;
    private string? _activeNodeBoundDataset;
    private bool _isBusy;

    public string? SelectedDatabaseName { get; private set; }
    public string? SelectedExperimentPathOrName { get; private set; }
    public string? SelectedExperimentFolderPath { get; private set; }
    public string? SelectedExperimentName { get; private set; }
    public string? SelectedWorkspaceExperimentName { get; private set; }
    public string? SelectedDatasetPathOrName { get; private set; }
    public bool MinimizeIncaWindow => MinimizeIncaCheck.IsChecked == true;

    public IncaLauncherDialog(IncaComTarget incaTarget)
    {
        InitializeComponent();
        _incaTarget = incaTarget;
        Loaded += OnDialogLoaded;
        Closed += (_, _) =>
        {
            _expFilterDebounceTimer?.Stop();
            var cts = _scanCts;
            _scanCts = null;
            try { cts?.Cancel(); cts?.Dispose(); } catch { }
        };
    }

    private async void OnDialogLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnDialogLoaded;
        await InitializeAndScanAsync(targetDb: null, forceRescan: false);
    }

    private async void OnRescanClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? db = DatabaseCombo.SelectedItem as string;
            await InitializeAndScanAsync(targetDb: db, forceRescan: true);
        }
        catch (Exception ex)
        {
            SetBusy(false, $"重新掃描失敗：{ex.Message}");
        }
    }

    private async void OnDatabaseSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDbSelectionChanged) return;
        if (DatabaseCombo.SelectedItem is string db && !string.IsNullOrWhiteSpace(db))
        {
            await InitializeAndScanAsync(targetDb: db, forceRescan: false);
        }
    }

    internal static string GetCatalogCachePath(string dbName)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "IncaMetadataCache");
        Directory.CreateDirectory(dir);
        string normalized = (dbName ?? string.Empty).Trim().ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        string dbHash = Convert.ToHexString(hash)[..12];
        return Path.Combine(dir, $"IncaCatalogCache_{dbHash}.json");
    }

    private sealed record WorkspaceBindingRecord(string ProjectName, string DatasetName, DateTime UpdatedAtUtc, string ExperimentName = "");

    internal static string GetBindingHistoryPath()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "IncaMetadataCache");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "WorkspaceBindingHistory.json");
    }

    private static Dictionary<string, WorkspaceBindingRecord> LoadBindingHistory()
    {
        try
        {
            string path = GetBindingHistoryPath();
            if (!File.Exists(path)) return new Dictionary<string, WorkspaceBindingRecord>(StringComparer.OrdinalIgnoreCase);
            return JsonSerializer.Deserialize<Dictionary<string, WorkspaceBindingRecord>>(File.ReadAllText(path))
                   ?? new Dictionary<string, WorkspaceBindingRecord>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, WorkspaceBindingRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    internal static void RememberWorkspaceBindingInCache(
        string? dbName,
        string? folderPath,
        string? itemName,
        string? openedExpName,
        string? projectName,
        string? datasetName)
    {
        if (string.IsNullOrWhiteSpace(projectName) && string.IsNullOrWhiteSpace(openedExpName))
            return;

        string cleanFolder = (folderPath ?? string.Empty).Trim().Trim('\\', '/');
        try
        {
            // 1. 更新永久記憶檔 WorkspaceBindingHistory.json
            var history = LoadBindingHistory();
            static WorkspaceBindingRecord MergeRecord(WorkspaceBindingRecord? existing, string? proj, string? ds, string? exp) =>
                new(
                    !string.IsNullOrWhiteSpace(proj) ? proj : (existing?.ProjectName ?? string.Empty),
                    !string.IsNullOrWhiteSpace(ds) ? ds : (existing?.DatasetName ?? string.Empty),
                    DateTime.UtcNow,
                    !string.IsNullOrWhiteSpace(exp) ? exp : (existing?.ExperimentName ?? string.Empty));

            if (!string.IsNullOrWhiteSpace(itemName))
            {
                if (!string.IsNullOrWhiteSpace(dbName))
                {
                    string keyDb = $"{dbName.Trim()}|{cleanFolder}|{itemName}";
                    history.TryGetValue(keyDb, out var oldDbRec);
                    history[keyDb] = MergeRecord(oldDbRec, projectName, datasetName, openedExpName);
                }
                string keyRel = $"{cleanFolder}|{itemName}";
                history.TryGetValue(keyRel, out var oldRelRec);
                history[keyRel] = MergeRecord(oldRelRec, projectName, datasetName, openedExpName);
            }
            if (!string.IsNullOrWhiteSpace(openedExpName))
            {
                if (!string.IsNullOrWhiteSpace(dbName))
                {
                    string keyDbExp = $"{dbName.Trim()}|{cleanFolder}|{openedExpName}";
                    history.TryGetValue(keyDbExp, out var oldDbExpRec);
                    history[keyDbExp] = MergeRecord(oldDbExpRec, projectName, datasetName, openedExpName);
                }
                string keyRelExp = $"{cleanFolder}|{openedExpName}";
                history.TryGetValue(keyRelExp, out var oldRelExpRec);
                history[keyRelExp] = MergeRecord(oldRelExpRec, projectName, datasetName, openedExpName);
            }
            File.WriteAllText(GetBindingHistoryPath(), JsonSerializer.Serialize(history, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }

        if (string.IsNullOrWhiteSpace(dbName))
            return;

        try
        {
            string cachePath = GetCatalogCachePath(dbName);
            if (!File.Exists(cachePath)) return;

            var tree = JsonSerializer.Deserialize<IncaComTarget.IncaDatabaseTreeInfo>(File.ReadAllText(cachePath));
            if (tree == null || tree.Experiments.Count == 0) return;

            bool updated = false;
            for (int i = 0; i < tree.Experiments.Count; i++)
            {
                var e = tree.Experiments[i];
                bool matchItem = !string.IsNullOrWhiteSpace(itemName) &&
                                 string.Equals(e.Name, itemName, StringComparison.OrdinalIgnoreCase) &&
                                 (string.IsNullOrWhiteSpace(folderPath) || string.Equals(e.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase));
                bool matchExp = !string.IsNullOrWhiteSpace(openedExpName) &&
                                string.Equals(e.Name, openedExpName, StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrWhiteSpace(folderPath) || string.Equals(e.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase));

                if (matchItem || matchExp)
                {
                    tree.Experiments[i] = e with
                    {
                        DefaultProjectName = !string.IsNullOrWhiteSpace(projectName) ? projectName : e.DefaultProjectName,
                        DefaultDatasetName = !string.IsNullOrWhiteSpace(datasetName) ? datasetName : e.DefaultDatasetName,
                        DefaultExperimentName = string.Equals(e.ItemKind, "Workspace", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(openedExpName)
                            ? openedExpName
                            : e.DefaultExperimentName
                    };
                    updated = true;
                }
            }

            if (updated)
            {
                if (!string.IsNullOrWhiteSpace(tree.CurrentDatabaseName))
                {
                    // 同步更新目錄指紋，避免連線寫回後下次開啟誤判指紋過期
                    try
                    {
                        var dummyTarget = new IncaComTarget(new Models.CalibrationData());
                        string fp = dummyTarget.ComputeDatabaseDirectoryFingerprint(tree.CurrentDatabaseName);
                        if (!string.IsNullOrWhiteSpace(fp))
                            tree.DirectoryFingerprint = fp;
                        dummyTarget.Dispose();
                    }
                    catch { }
                }
                File.WriteAllText(cachePath, JsonSerializer.Serialize(tree, new JsonSerializerOptions { WriteIndented = false }));
            }
        }
        catch { }
    }

    private async Task InitializeAndScanAsync(string? targetDb, bool forceRescan)
    {
        var prevCts = _scanCts;
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }

        string? resolvedActiveDb = null;
        IncaComTarget.IncaDatabaseTreeInfo? resolvedExistingCache = null;
        bool resolvedUsedFastCache = false;
        SetBusy(true, "正在取得 INCA Database 清單...");
        string finalStatus = string.Empty;
        try
        {
            // 1. 快速取得目前 DB 與所有本機 DB 清單並立即填入下拉選單
            var dbInfo = await _incaTarget.RunOnStaAsync(() => _incaTarget.GetIncaDatabaseList());
            if (ct.IsCancellationRequested) return;

            string activeDb = !string.IsNullOrWhiteSpace(targetDb)
                ? targetDb
                : (!string.IsNullOrWhiteSpace(dbInfo.CurrentDatabaseName)
                    ? dbInfo.CurrentDatabaseName
                    : (dbInfo.Databases.FirstOrDefault() ?? string.Empty));

            _suppressDbSelectionChanged = true;
            try
            {
                DatabaseCombo.ItemsSource = dbInfo.Databases;
                if (!string.IsNullOrWhiteSpace(activeDb))
                    DatabaseCombo.SelectedItem = dbInfo.Databases.FirstOrDefault(d => string.Equals(d, activeDb, StringComparison.OrdinalIgnoreCase)) ?? activeDb;
                else if (dbInfo.Databases.Count > 0)
                    DatabaseCombo.SelectedIndex = 0;
            }
            finally
            {
                _suppressDbSelectionChanged = false;
            }

            // 2. 單一快取路徑 + 雙階段秒開體驗：
            //    (a) 若快取存在且版本有效且非強制重掃 -> 0.05 秒直接秒開顯示畫面
            //    (b) 同時在背景比對實體目錄指紋（排除 *.lck / *.tmp / *.swp）：若指紋變更則無感背景增量更新并動態刷新 TreeView
            string cachePath = GetCatalogCachePath(activeDb);

            IncaComTarget.IncaDatabaseTreeInfo? existingCache = null;
            if (File.Exists(cachePath))
            {
                existingCache = await Task.Run(() =>
                {
                    try { return JsonSerializer.Deserialize<IncaComTarget.IncaDatabaseTreeInfo>(File.ReadAllText(cachePath)); }
                    catch { return null; }
                });
            }

            bool cacheValidSchema = existingCache != null &&
                                    existingCache.CacheSchemaVersion >= 9 &&
                                    (existingCache.Experiments.Count > 0 || existingCache.Projects.Count > 0);

            IncaComTarget.IncaDatabaseTreeInfo? tree = null;
            bool usedFastCache = false;

            if (!forceRescan && cacheValidSchema)
            {
                tree = existingCache;
                usedFastCache = true;
                resolvedActiveDb = activeDb;
                resolvedExistingCache = existingCache;
                resolvedUsedFastCache = true;
            }
            else
            {
                IncaComTarget.IncaDatabaseTreeInfo? deltaBase = cacheValidSchema ? existingCache : null;

                StatusText.Text = deltaBase != null
                    ? "正在優先比對最近使用資料夾 (增量差異掃描)..."
                    : "正在首次掃描 INCA 資料庫結構與預設綁定...";

                string progressPrefix = deltaBase != null ? "正在增量比對資料夾" : "正在掃描資料夾";

                tree = await _incaTarget.RunOnStaAsync(() => _incaTarget.ScanIncaDatabaseTree(
                    activeDb,
                    deltaBase,
                    (done, total, expCnt, projCnt, folderName) =>
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            string tag = string.IsNullOrWhiteSpace(folderName) ? string.Empty : $" [{folderName}]";
                            StatusText.Text = $"{progressPrefix} {done}/{total}{tag}（已掃描 {expCnt} 個項目 / {projCnt} 個 Project）...";
                        });
                    },
                    ct,
                    deltaBase?.MruFolders,
                    (mruExps, mruProjs) =>
                    {
                        if (deltaBase == null) return;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            ApplyPartialMruUpdate(mruExps, mruProjs);
                        });
                    },
                    lightweightStructureOnly: forceRescan));

                if (ct.IsCancellationRequested) return;

                if (tree.Experiments.Count > 0 || tree.Projects.Count > 0)
                {
                    var snapshot = tree;
                    await Task.Run(() =>
                    {
                        try
                        {
                            File.WriteAllText(cachePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false }));
                        }
                        catch { }
                    });
                }
            }

            if (ct.IsCancellationRequested || tree == null) return;

            ApplyTreeInfoToUi(tree, resetSelection: true);

            if (usedFastCache)
            {
                finalStatus = $"⚡ 快取秒開：{tree.Experiments.Count} 個 Experiment/Workspace、{tree.Projects.Count} 個 Project（請於左側選擇項目）";
            }
            else if (tree.IsIncrementalResult)
            {
                finalStatus = $"增量掃描完成：僅更新 {tree.DeltaUpdatedCount} 個變更項目（共 {tree.Experiments.Count} 個項目 / {tree.Projects.Count} 個 Project）";
            }
            else
            {
                finalStatus = $"✅ 掃描完成：{tree.Experiments.Count} 個 Experiment/Workspace、{tree.Projects.Count} 個 Project（請於左側選擇項目）";
            }
        }
        catch (Exception ex)
        {
            finalStatus = $"掃描失敗：{ex.Message}";
            MessageBox.Show($"掃描 INCA 資料庫失敗：\n{ex.Message}", "INCA 啟動器", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false, string.IsNullOrEmpty(finalStatus) ? StatusText.Text : finalStatus);
        }

        if (!ct.IsCancellationRequested && resolvedUsedFastCache && resolvedExistingCache != null && !string.IsNullOrWhiteSpace(resolvedActiveDb))
        {
            _ = CheckFingerprintAndDeltaSyncAsync(resolvedActiveDb, resolvedExistingCache, GetCatalogCachePath(resolvedActiveDb), ct);
        }
    }

    private void ApplyTreeInfoToUi(IncaComTarget.IncaDatabaseTreeInfo tree, bool resetSelection)
    {
        var expanded = resetSelection ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : CollectExpandedFolders(_fullTreeRoots);
        var prevSel = !resetSelection && CatalogTreeView.SelectedItem is CatalogTreeNode selNode
            ? (FolderPath: selNode.FolderPath, Name: selNode.Name, Kind: selNode.NodeKind)
            : default;

        _treeInfo = tree;
        _loadedProjectDatasets.Clear();
        _resolvedFolderBindings.Clear();
        foreach (var p in tree.Projects)
        {
            if (p.Datasets.Count > 0)
                _loadedProjectDatasets.Add($"{p.FolderPath}|{p.Name}");
        }
        foreach (var ex in tree.Experiments)
        {
            if (ex.BindingResolved &&
                !string.IsNullOrWhiteSpace(ex.FolderPath) &&
                !(string.Equals(ex.ItemKind, "Workspace", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(ex.DefaultExperimentName)))
            {
                _resolvedFolderBindings.Add(ex.FolderPath.Trim('\\', '/'));
            }
        }

        _fullTreeRoots = BuildFolderHierarchy(tree);
        if (expanded.Count > 0)
            RestoreExpandedFolders(_fullTreeRoots, expanded);

        ApplyTreeFilter();

        if (resetSelection)
        {
            ProjectCombo.ItemsSource = null;
            DatasetList.ItemsSource = null;
        }
        else if (!string.IsNullOrEmpty(prevSel.Name))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                RestoreSelectedTreeNode(CatalogTreeView, prevSel.FolderPath, prevSel.Name, prevSel.Kind);
            });
        }
    }

    private static bool RestoreSelectedTreeNode(
        ItemsControl container,
        string folderPath,
        string name,
        string kind)
    {
        foreach (object item in container.Items)
        {
            if (item is not CatalogTreeNode node) continue;
            if (container.ItemContainerGenerator.ContainerFromItem(item) is TreeViewItem tvi)
            {
                if (string.Equals(node.FolderPath, folderPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(node.NodeKind, kind, StringComparison.OrdinalIgnoreCase))
                {
                    tvi.IsSelected = true;
                    return true;
                }
                if (tvi.Items.Count > 0 && RestoreSelectedTreeNode(tvi, folderPath, name, kind))
                    return true;
            }
        }
        return false;
    }

    private static void LogAutoUpdateTrace(string stage, string detail)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "inca_autoupdate_trace.log");
            using var sw = new StreamWriter(path, append: true, Encoding.UTF8);
            sw.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {stage} | {detail}");
            sw.Flush();
        }
        catch { }
    }

    private async Task CheckFingerprintAndDeltaSyncAsync(
        string activeDb,
        IncaComTarget.IncaDatabaseTreeInfo baseCache,
        string cachePath,
        CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested)
                return;

            LogAutoUpdateTrace("TriggerUnconditionalBgDelta",
                $"db={activeDb}; cachedExps={baseCache.Experiments.Count}; cachedProjs={baseCache.Projects.Count}");
            await RunBackgroundDeltaSyncAsync(activeDb, baseCache, cachePath, ct);
        }
        catch (Exception ex)
        {
            LogAutoUpdateTrace("CheckFingerprint_Error", ex.Message);
        }
    }

    private void ApplyPartialMruUpdate(
        List<IncaComTarget.IncaExperimentEntry> mruExps,
        List<IncaComTarget.IncaProjectEntry> mruProjs)
    {
        if (_treeInfo == null || (mruExps.Count == 0 && mruProjs.Count == 0))
            return;

        var mruFoldersSet = new HashSet<string>(
            mruExps.Select(e => (e.FolderPath ?? string.Empty).Trim().Trim('\\', '/'))
                   .Concat(mruProjs.Select(p => (p.FolderPath ?? string.Empty).Trim().Trim('\\', '/'))),
            StringComparer.OrdinalIgnoreCase);

        var oldExps = _treeInfo.Experiments
            .Where(e => mruFoldersSet.Contains((e.FolderPath ?? string.Empty).Trim().Trim('\\', '/')))
            .Select(e => $"{e.FolderPath}|{e.ItemKind}|{e.Name}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        var newExps = mruExps
            .Select(e => $"{e.FolderPath}|{e.ItemKind}|{e.Name}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        var oldProjs = _treeInfo.Projects
            .Where(p => mruFoldersSet.Contains((p.FolderPath ?? string.Empty).Trim().Trim('\\', '/')))
            .Select(p => $"{p.FolderPath}|{p.Name}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        var newProjs = mruProjs
            .Select(p => $"{p.FolderPath}|{p.Name}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);

        if (oldExps.SequenceEqual(newExps, StringComparer.OrdinalIgnoreCase) &&
            oldProjs.SequenceEqual(newProjs, StringComparer.OrdinalIgnoreCase))
            return;

        _treeInfo.Experiments.RemoveAll(e => mruFoldersSet.Contains((e.FolderPath ?? string.Empty).Trim().Trim('\\', '/')));
        _treeInfo.Experiments.AddRange(mruExps);
        _treeInfo.Projects.RemoveAll(p => mruFoldersSet.Contains((p.FolderPath ?? string.Empty).Trim().Trim('\\', '/')));
        _treeInfo.Projects.AddRange(mruProjs);

        ApplyTreeInfoToUi(_treeInfo, resetSelection: false);
        StatusText.Text = "⚡ 已優先偵測並更新最近使用資料夾變更，背景繼續比對其餘目錄...";
    }

    private async Task RunBackgroundDeltaSyncAsync(
        string activeDb,
        IncaComTarget.IncaDatabaseTreeInfo baseCache,
        string cachePath,
        CancellationToken ct)
    {
        try
        {
            StatusText.Text = "⚡ 快取秒開：正在背景比對 INCA 資料庫變更...";
            await Task.Delay(150, ct);
            if (ct.IsCancellationRequested) return;

            IncaComTarget.IncaDatabaseTreeInfo? updatedTree = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    updatedTree = await _incaTarget.RunOnStaAsync(() => _incaTarget.ScanIncaDatabaseTree(
                        activeDb,
                        baseCache,
                        onProgress: null,
                        ct: ct,
                        mruFolders: baseCache.MruFolders,
                        onMruBatchCompleted: (mruExps, mruProjs) =>
                        {
                            _ = Dispatcher.InvokeAsync(() =>
                            {
                                if (ct.IsCancellationRequested || !IsLoaded) return;
                                ApplyPartialMruUpdate(mruExps, mruProjs);
                            }, System.Windows.Threading.DispatcherPriority.Background);
                        },
                        lightweightStructureOnly: true));
                    break;
                }
                catch (System.Runtime.InteropServices.COMException comEx) when ((uint)comEx.HResult == 0x80010001 && attempt == 0)
                {
                    LogAutoUpdateTrace("BackgroundDeltaSync_BusyRetry", $"0x{comEx.HResult:X8}: {comEx.Message}");
                    await Task.Delay(500, ct);
                }
            }

            if (ct.IsCancellationRequested || updatedTree == null)
            {
                LogAutoUpdateTrace("BackgroundDeltaSync_CancelledOrNull", $"cancelled={ct.IsCancellationRequested}");
                return;
            }

            LogAutoUpdateTrace("BackgroundDeltaSync_Done",
                $"added={updatedTree.DeltaAddedCount}; removed={updatedTree.DeltaRemovedCount}; totalDelta={updatedTree.DeltaUpdatedCount}; exps={updatedTree.Experiments.Count}; projs={updatedTree.Projects.Count}");

            if (updatedTree.DeltaUpdatedCount > 0 && (updatedTree.Experiments.Count > 0 || updatedTree.Projects.Count > 0))
            {
                await Task.Run(() =>
                {
                    try { File.WriteAllText(cachePath, JsonSerializer.Serialize(updatedTree, new JsonSerializerOptions { WriteIndented = false })); }
                    catch { }
                });
            }

            if (ct.IsCancellationRequested || !IsLoaded) return;

            if (updatedTree.DeltaUpdatedCount > 0)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || !IsLoaded) return;
                    ApplyTreeInfoToUi(updatedTree, resetSelection: false);
                    StatusText.Text = $"已自動偵測並更新 INCA 資料庫變更（新增 {updatedTree.DeltaAddedCount} 項 / 移除 {updatedTree.DeltaRemovedCount} 項）。";
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            else
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || !IsLoaded) return;
                    _treeInfo = updatedTree;
                    StatusText.Text = $"⚡ 快取秒開：{updatedTree.Experiments.Count} 個 Experiment/Workspace、{updatedTree.Projects.Count} 個 Project（請於左側選擇項目）";
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
        }
        catch
        {
            // 背景靜默比對失敗時保留既有快取畫面，不干擾使用者操作
        }
    }

    private static HashSet<string> CollectExpandedFolders(List<CatalogTreeNode> nodes)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
        {
            if (n.NodeKind == "Folder" && n.IsExpanded)
                set.Add(n.FolderPath);
            if (n.Children.Count > 0)
            {
                foreach (var sub in CollectExpandedFolders(n.Children))
                    set.Add(sub);
            }
        }
        return set;
    }

    private static void RestoreExpandedFolders(List<CatalogTreeNode> nodes, HashSet<string> expanded)
    {
        foreach (var n in nodes)
        {
            if (n.NodeKind == "Folder" && expanded.Contains(n.FolderPath))
                n.IsExpanded = true;
            if (n.Children.Count > 0)
                RestoreExpandedFolders(n.Children, expanded);
        }
    }

    private void RecordMruFolder(string? folderPath)
    {
        if (_treeInfo == null || string.IsNullOrWhiteSpace(folderPath)) return;
        string clean = folderPath.Trim().Trim('\\', '/');
        if (string.IsNullOrEmpty(clean)) return;

        _treeInfo.MruFolders.RemoveAll(f => string.Equals(f, clean, StringComparison.OrdinalIgnoreCase));
        _treeInfo.MruFolders.Insert(0, clean);
        if (_treeInfo.MruFolders.Count > 20)
            _treeInfo.MruFolders.RemoveRange(20, _treeInfo.MruFolders.Count - 20);
    }

    private static List<CatalogTreeNode> BuildFolderHierarchy(IncaComTarget.IncaDatabaseTreeInfo tree)
    {
        var roots = new List<CatalogTreeNode>();
        var folderMap = new Dictionary<string, CatalogTreeNode>(StringComparer.OrdinalIgnoreCase);

        CatalogTreeNode EnsureFolderNode(string folderPath)
        {
            string normalized = (folderPath ?? string.Empty).Trim().Trim('\\', '/');
            if (string.IsNullOrEmpty(normalized))
                normalized = "Root";

            if (folderMap.TryGetValue(normalized, out var existing))
                return existing;

            string[] parts = normalized.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            CatalogTreeNode? parent = null;
            string runningPath = string.Empty;

            foreach (string part in parts)
            {
                runningPath = string.IsNullOrEmpty(runningPath) ? part : $"{runningPath}\\{part}";
                if (!folderMap.TryGetValue(runningPath, out var node))
                {
                    node = new CatalogTreeNode
                    {
                        Name = part,
                        FolderPath = runningPath,
                        FullDbPath = runningPath,
                        NodeKind = "Folder",
                        IsExpanded = false
                    };
                    folderMap[runningPath] = node;
                    if (parent == null) roots.Add(node);
                    else parent.Children.Add(node);
                }
                parent = node;
            }

            return parent!;
        }

        foreach (var exp in tree.Experiments)
        {
            var folder = EnsureFolderNode(exp.FolderPath);
            folder.Children.Add(new CatalogTreeNode
            {
                Name = exp.Name,
                FolderPath = exp.FolderPath,
                FullDbPath = exp.FullDbPath,
                NodeKind = string.Equals(exp.ItemKind, "Workspace", StringComparison.OrdinalIgnoreCase) ? "Workspace" : "Experiment",
                ExperimentEntry = exp
            });
        }

        static int KindOrder(string kind) => kind switch
        {
            "Folder" => 0,
            "Experiment" => 1,
            "Workspace" => 2,
            "Project" => 3,
            _ => 4
        };

        static void SortRecursive(List<CatalogTreeNode> nodes)
        {
            nodes.Sort((a, b) =>
            {
                int k = KindOrder(a.NodeKind).CompareTo(KindOrder(b.NodeKind));
                return k != 0 ? k : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            foreach (var n in nodes)
                if (n.Children.Count > 0) SortRecursive(n.Children);
        }

        SortRecursive(roots);
        return roots;
    }

    private void OnExpFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_expFilterDebounceTimer == null)
        {
            _expFilterDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            _expFilterDebounceTimer.Tick += (_, _) =>
            {
                _expFilterDebounceTimer.Stop();
                ApplyTreeFilter();
            };
        }
        _expFilterDebounceTimer.Stop();
        _expFilterDebounceTimer.Start();
    }

    private void ApplyTreeFilter()
    {
        string q = (ExpFilterBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q))
        {
            CatalogTreeView.ItemsSource = _fullTreeRoots;
            return;
        }

        var filteredRoots = new List<CatalogTreeNode>();
        foreach (var root in _fullTreeRoots)
        {
            var matched = FilterNodeRecursive(root, q);
            if (matched != null)
                filteredRoots.Add(matched);
        }

        int matchedFolderCount = CountFoldersRecursive(filteredRoots);
        if (q.Length <= 1 || matchedFolderCount > 25)
            CollapseFoldersRecursive(filteredRoots);

        CatalogTreeView.ItemsSource = filteredRoots;
    }

    private static int CountFoldersRecursive(List<CatalogTreeNode> nodes)
    {
        int count = 0;
        foreach (var n in nodes)
        {
            if (n.NodeKind == "Folder")
                count++;
            if (n.Children.Count > 0)
                count += CountFoldersRecursive(n.Children);
        }
        return count;
    }

    private static void CollapseFoldersRecursive(List<CatalogTreeNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n.NodeKind == "Folder")
                n.IsExpanded = false;
            if (n.Children.Count > 0)
                CollapseFoldersRecursive(n.Children);
        }
    }

    private static CatalogTreeNode? FilterNodeRecursive(CatalogTreeNode node, string query)
    {
        bool selfMatches =
            node.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            node.FolderPath.Contains(query, StringComparison.OrdinalIgnoreCase);

        if (node.NodeKind != "Folder")
            return selfMatches ? CloneNode(node, isExpanded: false) : null;

        var matchedChildren = new List<CatalogTreeNode>();
        foreach (var child in node.Children)
        {
            if (selfMatches)
            {
                matchedChildren.Add(CloneSubtree(child, expandFolders: false));
            }
            else
            {
                var sub = FilterNodeRecursive(child, query);
                if (sub != null)
                    matchedChildren.Add(sub);
            }
        }

        if (!selfMatches && matchedChildren.Count == 0)
            return null;

        var copy = CloneNode(node, isExpanded: matchedChildren.Count > 0);
        copy.Children.AddRange(matchedChildren);
        return copy;
    }

    private static CatalogTreeNode CloneNode(CatalogTreeNode src, bool isExpanded) => new()
    {
        Name = src.Name,
        FolderPath = src.FolderPath,
        FullDbPath = src.FullDbPath,
        NodeKind = src.NodeKind,
        IsExpanded = isExpanded,
        ExperimentEntry = src.ExperimentEntry,
        ProjectEntry = src.ProjectEntry
    };

    private static CatalogTreeNode CloneSubtree(CatalogTreeNode src, bool expandFolders)
    {
        var copy = CloneNode(src, expandFolders && src.NodeKind == "Folder");
        foreach (var ch in src.Children)
            copy.Children.Add(CloneSubtree(ch, expandFolders));
        return copy;
    }

    private async void OnCatalogTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_treeInfo == null || e.NewValue is not CatalogTreeNode node)
            return;

        int selVer = Interlocked.Increment(ref _treeSelectionVersion);
        string targetFolder = (node.ExperimentEntry?.FolderPath ?? node.FolderPath ?? string.Empty).Trim().Trim('\\', '/');
        string? db = DatabaseCombo.SelectedItem as string;
        RecordMruFolder(targetFolder);

        // 若此資料夾尚未執行過 OID 綁定與 Dataset 解析，於 STA 執行緒即時解析該單一資料夾 (~0.15s) 並寫回 JSON 快取
        if (!string.IsNullOrWhiteSpace(targetFolder) &&
            node.ExperimentEntry != null &&
            (!node.ExperimentEntry.BindingResolved || (node.NodeKind == "Workspace" && string.IsNullOrWhiteSpace(node.ExperimentEntry.DefaultExperimentName))) &&
            !_resolvedFolderBindings.Contains(targetFolder))
        {
            StatusText.Text = "正在讀取 INCA 關聯設定...";
            if (node.NodeKind == "Workspace")
            {
                WorkspaceExperimentPanel.Visibility = Visibility.Visible;
                WorkspaceExperimentCombo.IsEnabled = false;
                WorkspaceExperimentHintText.Text = "正在讀取 INCA 關聯設定...";
                WorkspaceExperimentHintText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0369A1"));
                OpenAndConnectBtn.IsEnabled = false;
            }
            try
            {
                var resolved = await _incaTarget.RunOnStaAsync(() =>
                    _incaTarget.ResolveSingleFolderBindingsAndDatasets(db, targetFolder));

                if (_treeInfo != null && resolved.FolderFound)
                {
                    _resolvedFolderBindings.Add(targetFolder);
                    MergeResolvedFolderIntoTree(_treeInfo, targetFolder, resolved.Projects, resolved.Experiments);

                    // 同步更新目前選取節點與樹狀結構中的 ExperimentEntry 參考
                    var updatedEntry = _treeInfo.Experiments.FirstOrDefault(x =>
                        string.Equals(x.FolderPath.Trim('\\', '/'), targetFolder, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.Name, node.Name, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.ItemKind, node.NodeKind, StringComparison.OrdinalIgnoreCase));
                    if (updatedEntry != null)
                        node.ExperimentEntry = updatedEntry;

                    UpdateTreeNodesForFolder(_fullTreeRoots, targetFolder, _treeInfo.Experiments);
                    SaveCatalogCacheAsync(db, _treeInfo);
                }
            }
            catch { }
            finally
            {
                WorkspaceExperimentCombo.IsEnabled = true;
            }

            if (selVer != _treeSelectionVersion || _treeInfo == null)
                return;
        }

        var localProjects = FindProjectsInFolderOrParent(_treeInfo.Projects, targetFolder);

        string? defProj = node.ExperimentEntry?.DefaultProjectName;
        string? defDs = node.ExperimentEntry?.DefaultDatasetName;
        string? defExp = node.ExperimentEntry?.DefaultExperimentName;

        // 第三層優先：從 WorkspaceBindingHistory.json 讀取連線後校準紀錄
        var history = LoadBindingHistory();
        if (node.ExperimentEntry != null)
        {
            WorkspaceBindingRecord? rec = null;
            if (!string.IsNullOrWhiteSpace(db))
                history.TryGetValue($"{db.Trim()}|{targetFolder}|{node.ExperimentEntry.Name}", out rec);
            if (rec == null)
                history.TryGetValue($"{targetFolder}|{node.ExperimentEntry.Name}", out rec);

            if (rec != null)
            {
                if (string.IsNullOrWhiteSpace(defProj) && !string.IsNullOrWhiteSpace(rec.ProjectName))
                    defProj = rec.ProjectName;
                if (string.IsNullOrWhiteSpace(defDs) && !string.IsNullOrWhiteSpace(rec.DatasetName))
                    defDs = rec.DatasetName;
                if (string.IsNullOrWhiteSpace(defExp) && !string.IsNullOrWhiteSpace(rec.ExperimentName))
                    defExp = rec.ExperimentName;
            }
        }

        // 若左側選取 Workspace，直接以 INCA 真實設定的 DefaultExperimentName 精準匹配並選中（StringComparison.OrdinalIgnoreCase）
        if (node.NodeKind == "Workspace" && node.ExperimentEntry != null)
        {
            var localExps = FindExperimentsInFolderOrParent(_treeInfo.Experiments, targetFolder);
            string? realIncaExp = !string.IsNullOrWhiteSpace(node.ExperimentEntry.DefaultExperimentName)
                ? node.ExperimentEntry.DefaultExperimentName
                : defExp;
            var matchedExp = !string.IsNullOrWhiteSpace(realIncaExp)
                ? localExps.FirstOrDefault(x => string.Equals(x.Name, realIncaExp, StringComparison.OrdinalIgnoreCase))
                : null;

            _suppressWorkspaceExpSelectionChanged = true;
            try
            {
                WorkspaceExperimentCombo.ItemsSource = localExps;
                WorkspaceExperimentCombo.SelectedItem = matchedExp;
                if (matchedExp != null)
                    WorkspaceExperimentCombo.SelectedIndex = localExps.IndexOf(matchedExp);
            }
            finally
            {
                _suppressWorkspaceExpSelectionChanged = false;
            }
            WorkspaceExperimentPanel.Visibility = Visibility.Visible;
            UpdateWorkspaceExperimentState();
        }
        else
        {
            _suppressWorkspaceExpSelectionChanged = true;
            try
            {
                WorkspaceExperimentPanel.Visibility = Visibility.Collapsed;
                WorkspaceExperimentCombo.ItemsSource = null;
                WorkspaceExperimentCombo.SelectedItem = null;
            }
            finally
            {
                _suppressWorkspaceExpSelectionChanged = false;
            }
            UpdateWorkspaceExperimentState();
        }

        _pendingDefaultDatasetName = defDs;
        _activeNodeBoundProject = node.ExperimentEntry != null ? defProj : null;
        _activeNodeBoundDataset = node.ExperimentEntry != null ? defDs : null;

        ProjectCombo.ItemsSource = localProjects;
        if (localProjects.Count > 0)
        {
            IncaComTarget.IncaProjectEntry? matchedProj = null;
            if (!string.IsNullOrWhiteSpace(defProj))
            {
                matchedProj = localProjects.FirstOrDefault(p =>
                    string.Equals(p.Name, defProj, StringComparison.OrdinalIgnoreCase));
            }
            if (matchedProj == null && node.ExperimentEntry != null)
            {
                // 尚無綁定紀錄時，比對同資料夾下名稱最接近的 Project
                string expName = node.ExperimentEntry.Name;
                matchedProj = localProjects.FirstOrDefault(p =>
                    expName.Contains(p.Name, StringComparison.OrdinalIgnoreCase) ||
                    targetFolder.Contains(p.Name, StringComparison.OrdinalIgnoreCase));
            }
            var targetProj = matchedProj ?? localProjects[0];

            // 若選中同一個 Project，不會觸發 SelectionChanged，仍需依新 Experiment 的 DefaultDatasetName 預選
            if (ReferenceEquals(ProjectCombo.SelectedItem, targetProj))
                ApplyDatasetFilter();
            else
                ProjectCombo.SelectedItem = targetProj;
        }
        else
        {
            DatasetList.ItemsSource = null;
            StatusText.Text = $"目錄「{targetFolder}」底下無對應 Project";
        }
    }

    private void MergeResolvedFolderIntoTree(
        IncaComTarget.IncaDatabaseTreeInfo tree,
        string cleanFolder,
        List<IncaComTarget.IncaProjectEntry> resolvedProjects,
        List<IncaComTarget.IncaExperimentEntry> resolvedExperiments)
    {
        foreach (var rp in resolvedProjects)
        {
            var existing = tree.Projects.FirstOrDefault(p =>
                string.Equals(p.FolderPath.Trim('\\', '/'), cleanFolder, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.Name, rp.Name, StringComparison.OrdinalIgnoreCase));
            if (existing != null && rp.Datasets.Count > 0)
            {
                existing.Datasets.Clear();
                existing.Datasets.AddRange(rp.Datasets);
                _loadedProjectDatasets.Add($"{existing.FolderPath}|{existing.Name}");
            }
        }

        for (int i = 0; i < tree.Experiments.Count; i++)
        {
            var ex = tree.Experiments[i];
            if (!string.Equals(ex.FolderPath.Trim('\\', '/'), cleanFolder, StringComparison.OrdinalIgnoreCase))
                continue;

            var match = resolvedExperiments.FirstOrDefault(r =>
                string.Equals(r.Name, ex.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.ItemKind, ex.ItemKind, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                tree.Experiments[i] = match;
        }
    }

    private static void UpdateTreeNodesForFolder(
        List<CatalogTreeNode> nodes,
        string cleanFolder,
        List<IncaComTarget.IncaExperimentEntry> experiments)
    {
        foreach (var n in nodes)
        {
            if (n.ExperimentEntry != null &&
                string.Equals(n.FolderPath.Trim('\\', '/'), cleanFolder, StringComparison.OrdinalIgnoreCase))
            {
                var match = experiments.FirstOrDefault(e =>
                    string.Equals(e.FolderPath.Trim('\\', '/'), cleanFolder, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.Name, n.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.ItemKind, n.NodeKind, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    n.ExperimentEntry = match;
            }
            if (n.Children.Count > 0)
                UpdateTreeNodesForFolder(n.Children, cleanFolder, experiments);
        }
    }

    private static List<IncaComTarget.IncaExperimentEntry> FindExperimentsInFolderOrParent(
        List<IncaComTarget.IncaExperimentEntry> allEntries,
        string? folderPath)
    {
        if (allEntries.Count == 0)
            return new List<IncaComTarget.IncaExperimentEntry>();

        string current = (folderPath ?? string.Empty).Trim().Trim('\\', '/');
        while (true)
        {
            var matches = allEntries
                .Where(e => string.Equals(e.ItemKind, "Experiment", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals((e.FolderPath ?? string.Empty).Trim().Trim('\\', '/'), current, StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matches.Count > 0)
                return matches;

            if (string.IsNullOrEmpty(current))
                break;

            int sep = current.LastIndexOfAny(new[] { '\\', '/' });
            current = sep <= 0 ? string.Empty : current[..sep];
        }

        return new List<IncaComTarget.IncaExperimentEntry>();
    }

    private void OnWorkspaceExperimentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWorkspaceExpSelectionChanged) return;
        UpdateWorkspaceExperimentState();
    }

    private void UpdateWorkspaceExperimentState()
    {
        bool isWs = CatalogTreeView.SelectedItem is CatalogTreeNode n && n.NodeKind == "Workspace";
        if (!isWs)
        {
            WorkspaceExperimentHintText.Text = string.Empty;
            OpenAndConnectBtn.IsEnabled = !_isBusy;
            return;
        }

        if (WorkspaceExperimentCombo.SelectedItem is IncaComTarget.IncaExperimentEntry selExp)
        {
            WorkspaceExperimentHintText.Text = $"INCA 實際綁定：{selExp.Name}";
            WorkspaceExperimentHintText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#166534"));
            OpenAndConnectBtn.IsEnabled = !_isBusy;
        }
        else
        {
            WorkspaceExperimentHintText.Text = "⚠️ 此 Workspace 尚未綁定 Experiment，請先選擇";
            WorkspaceExperimentHintText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EA580C"));
            OpenAndConnectBtn.IsEnabled = false;
        }
    }

    internal static string FormatDatasetDisplayName(IncaComTarget.IncaProjectEntry? proj, IncaComTarget.IncaDatasetEntry ds)
    {
        if (string.IsNullOrWhiteSpace(ds.FullDbPath))
            return ds.Name;

        string rel = ds.FullDbPath.Trim().Trim('\\', '/').Replace('/', '\\');
        if (proj != null)
        {
            string[] prefixes =
            {
                (proj.FullDbPath ?? string.Empty).Trim().Trim('\\', '/').Replace('/', '\\'),
                string.IsNullOrWhiteSpace(proj.FolderPath)
                    ? string.Empty
                    : $"{proj.FolderPath.Trim().Trim('\\', '/').Replace('/', '\\')}\\{proj.Name}",
                proj.Name
            };

            foreach (string prefix in prefixes)
            {
                if (!string.IsNullOrWhiteSpace(prefix) &&
                    rel.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    rel = rel[(prefix.Length + 1)..];
                    break;
                }
            }
        }

        return string.IsNullOrWhiteSpace(rel) ? ds.Name : rel;
    }

    private static List<IncaComTarget.IncaProjectEntry> FindProjectsInFolderOrParent(
        List<IncaComTarget.IncaProjectEntry> allProjects,
        string? folderPath)
    {
        if (allProjects.Count == 0)
            return new List<IncaComTarget.IncaProjectEntry>();

        // 1. 只篩選與該節點完全相同 FolderPath 底下的 Project；若無才往上一層父資料夾尋找
        string current = (folderPath ?? string.Empty).Trim().Trim('\\', '/');
        while (!string.IsNullOrEmpty(current))
        {
            var matches = allProjects
                .Where(p => string.Equals((p.FolderPath ?? string.Empty).Trim().Trim('\\', '/'), current, StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matches.Count > 0)
                return matches;

            int sep = current.LastIndexOfAny(new[] { '\\', '/' });
            if (sep <= 0) break;
            current = current[..sep];
        }

        return new List<IncaComTarget.IncaProjectEntry>();
    }

    private void OnCatalogTreeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CatalogTreeView.SelectedItem is CatalogTreeNode node && node.ExperimentEntry != null)
            OnOpenAndConnectClick(sender, e);
    }

    private async void OnProjectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProjectCombo.SelectedItem is not IncaComTarget.IncaProjectEntry proj)
        {
            DatasetList.ItemsSource = null;
            return;
        }

        string projKey = $"{proj.FolderPath}|{proj.Name}";
        if (proj.Datasets.Count == 0 && !_loadedProjectDatasets.Contains(projKey))
        {
            string? db = DatabaseCombo.SelectedItem as string;
            StatusText.Text = $"正在讀取 {proj.Name} 的 Dataset (MAP) 清單...";
            try
            {
                var dsList = await _incaTarget.RunOnStaAsync(() =>
                    _incaTarget.FetchProjectDatasets(db, proj.FolderPath, proj.Name, proj.FullDbPath));
                proj.Datasets.Clear();
                proj.Datasets.AddRange(dsList);
                if (dsList.Count > 0)
                {
                    _loadedProjectDatasets.Add(projKey);
                    SaveCatalogCacheAsync(db, _treeInfo);
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"讀取 Dataset 失敗：{ex.Message}";
            }
        }

        ApplyDatasetFilter();
    }

    private void SaveCatalogCacheAsync(string? db, IncaComTarget.IncaDatabaseTreeInfo? snapshot)
    {
        if (string.IsNullOrWhiteSpace(db) || snapshot == null)
            return;

        string cachePath = GetCatalogCachePath(db);
        _ = Task.Run(() =>
        {
            try
            {
                string fp = _incaTarget.ComputeDatabaseDirectoryFingerprint(db);
                if (!string.IsNullOrWhiteSpace(fp))
                    snapshot.DirectoryFingerprint = fp;
                File.WriteAllText(cachePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false }));
            }
            catch { }
        });
    }

    private void OnDatasetFilterChanged(object sender, TextChangedEventArgs e) => ApplyDatasetFilter();

    private void ApplyDatasetFilter()
    {
        if (ProjectCombo.SelectedItem is not IncaComTarget.IncaProjectEntry proj)
        {
            DatasetList.ItemsSource = null;
            return;
        }

        string q = (DatasetFilterBox.Text ?? string.Empty).Trim();
        var list = new List<IncaComTarget.IncaDatasetEntry>
        {
            new("(沿用 Workspace / Experiment 目前 Dataset)", string.Empty)
        };

        var matches = (string.IsNullOrEmpty(q)
            ? proj.Datasets
            : proj.Datasets.Where(d =>
                FormatDatasetDisplayName(proj, d).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.FullDbPath.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => FormatDatasetDisplayName(proj, d).Contains('\\') ? 0 : 1)
            .ThenBy(d => FormatDatasetDisplayName(proj, d), StringComparer.OrdinalIgnoreCase);
        list.AddRange(matches);

        DatasetList.ItemsSource = list;

        IncaComTarget.IncaDatasetEntry selected = list[0];
        int selectedIdx = 0;
        if (!string.IsNullOrWhiteSpace(_pendingDefaultDatasetName))
        {
            string defDs = _pendingDefaultDatasetName.Trim();
            for (int i = 1; i < list.Count; i++)
            {
                var d = list[i];
                string disp = FormatDatasetDisplayName(proj, d);
                if (string.Equals(d.Name, defDs, StringComparison.OrdinalIgnoreCase) ||
                    d.Name.EndsWith("\\" + defDs, StringComparison.OrdinalIgnoreCase) ||
                    d.Name.EndsWith("/" + defDs, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d.FullDbPath, defDs, StringComparison.OrdinalIgnoreCase) ||
                    d.FullDbPath.EndsWith("\\" + defDs, StringComparison.OrdinalIgnoreCase) ||
                    d.FullDbPath.EndsWith("/" + defDs, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(disp, defDs, StringComparison.OrdinalIgnoreCase) ||
                    disp.EndsWith("\\" + defDs, StringComparison.OrdinalIgnoreCase) ||
                    disp.EndsWith("/" + defDs, StringComparison.OrdinalIgnoreCase))
                {
                    selected = d;
                    selectedIdx = i;
                    break;
                }
            }

            if (selectedIdx == 0)
            {
                string projKey = $"{proj.FolderPath}|{proj.Name}";
                if (_freshFetchedProjectsInSession.Add(projKey))
                    _ = RefreshProjectDatasetsForDefaultMatchAsync(proj);
            }
        }

        DatasetList.SelectedIndex = selectedIdx;
        DatasetList.SelectedItem = selected;

        if (!string.IsNullOrWhiteSpace(_activeNodeBoundProject) &&
            string.Equals(proj.Name, _activeNodeBoundProject, StringComparison.OrdinalIgnoreCase))
        {
            string dsDisplay = !string.IsNullOrWhiteSpace(_activeNodeBoundDataset)
                ? _activeNodeBoundDataset
                : "(沿用目前 Dataset)";
            StatusText.Text = $"目前 Workspace 綁定：{_activeNodeBoundProject} / {dsDisplay}";
        }
        else
        {
            StatusText.Text = $"Project「{proj.Name}」共 {proj.Datasets.Count} 個 Dataset";
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (DatasetList.Items.Contains(selected))
            {
                DatasetList.SelectedItem = selected;
                DatasetList.ScrollIntoView(selected);
            }
            else if (DatasetList.Items.Count > 0)
            {
                DatasetList.SelectedIndex = 0;
            }
        });
    }

    private async Task RefreshProjectDatasetsForDefaultMatchAsync(IncaComTarget.IncaProjectEntry proj)
    {
        try
        {
            string? db = DatabaseCombo.SelectedItem as string;
            var dsList = await _incaTarget.RunOnStaAsync(() =>
                _incaTarget.FetchProjectDatasets(db, proj.FolderPath, proj.Name, proj.FullDbPath));
            if (dsList.Count == 0)
                return;

            proj.Datasets.Clear();
            proj.Datasets.AddRange(dsList);
            _loadedProjectDatasets.Add($"{proj.FolderPath}|{proj.Name}");
            SaveCatalogCacheAsync(db, _treeInfo);

            if (ReferenceEquals(ProjectCombo.SelectedItem, proj))
                ApplyDatasetFilter();
        }
        catch { }
    }

    private void OnOpenAndConnectClick(object sender, RoutedEventArgs e)
    {
        if (CatalogTreeView.SelectedItem is not CatalogTreeNode node || node.ExperimentEntry == null)
        {
            MessageBox.Show("請先在左側結構樹選擇一個 Experiment 或 Workspace 節點。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var exp = node.ExperimentEntry;
        if (node.NodeKind == "Workspace" && WorkspaceExperimentCombo.SelectedItem is not IncaComTarget.IncaExperimentEntry)
        {
            MessageBox.Show("此 Workspace 尚未綁定 Experiment，請先在右側選擇關聯 Experiment。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectedDatabaseName = DatabaseCombo.SelectedItem as string;
        SelectedExperimentPathOrName = string.IsNullOrWhiteSpace(exp.FullDbPath) ? exp.Name : exp.FullDbPath;
        SelectedExperimentFolderPath = exp.FolderPath;
        SelectedExperimentName = exp.Name;
        SelectedWorkspaceExperimentName = node.NodeKind == "Workspace" && WorkspaceExperimentCombo.SelectedItem is IncaComTarget.IncaExperimentEntry wsExp
            ? wsExp.Name
            : null;

        if (DatasetList.SelectedItem is IncaComTarget.IncaDatasetEntry ds && !string.IsNullOrWhiteSpace(ds.FullDbPath))
            SelectedDatasetPathOrName = ds.FullDbPath;
        else
            SelectedDatasetPathOrName = null;

        RecordMruFolder(exp.FolderPath);
        if (!string.IsNullOrWhiteSpace(SelectedDatabaseName) && _treeInfo != null)
        {
            string cachePath = GetCatalogCachePath(SelectedDatabaseName);
            var snapshot = _treeInfo;
            _ = Task.Run(() =>
            {
                try { File.WriteAllText(cachePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false })); }
                catch { }
            });
        }

        DialogResult = true;
        Close();
    }

    private void SetBusy(bool busy, string message)
    {
        _isBusy = busy;
        DatabaseCombo.IsEnabled = !busy;
        RescanBtn.IsEnabled = !busy;
        RefreshProjectBtn.IsEnabled = !busy;
        StatusText.Text = message;
        if (busy)
            OpenAndConnectBtn.IsEnabled = false;
        else
            UpdateWorkspaceExperimentState();
    }

    private void OnCatalogTreePreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? dep = e.OriginalSource as DependencyObject;
        while (dep != null && dep is not TreeViewItem)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is TreeViewItem tvi)
        {
            tvi.IsSelected = true;
            tvi.Focus();
        }
    }

    private void OnCatalogTreeContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (CatalogTreeView.SelectedItem is not CatalogTreeNode node || node.NodeKind != "Folder")
            e.Handled = true;
    }

    private async void OnRescanSingleFolderClick(object sender, RoutedEventArgs e)
    {
        if (_treeInfo == null || CatalogTreeView.SelectedItem is not CatalogTreeNode folderNode || folderNode.NodeKind != "Folder")
            return;

        string folderPath = (folderNode.FolderPath ?? string.Empty).Trim().Trim('\\', '/');
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        string? db = DatabaseCombo.SelectedItem as string;
        SetBusy(true, $"正在局部重新掃描資料夾「{folderPath}」...");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var resolved = await _incaTarget.RunOnStaAsync(() =>
                _incaTarget.ResolveSingleFolderBindingsAndDatasets(db, folderPath));

            if (!resolved.FolderFound)
            {
                SetBusy(false, $"⚠️ 無法於 INCA 定位資料夾「{folderPath}」，已保留原有項目。");
                return;
            }

            _resolvedFolderBindings.Add(folderPath);
            RecordMruFolder(folderPath);

            // 局部替換快取中該資料夾的 Project 與 Experiment/Workspace 清單（支援新增與刪除同步）
            _treeInfo.Projects.RemoveAll(p =>
                string.Equals((p.FolderPath ?? string.Empty).Trim().Trim('\\', '/'), folderPath, StringComparison.OrdinalIgnoreCase));
            _treeInfo.Projects.AddRange(resolved.Projects);
            foreach (var rp in resolved.Projects)
                _loadedProjectDatasets.Add($"{rp.FolderPath}|{rp.Name}");

            _treeInfo.Experiments.RemoveAll(x =>
                string.Equals((x.FolderPath ?? string.Empty).Trim().Trim('\\', '/'), folderPath, StringComparison.OrdinalIgnoreCase));
            _treeInfo.Experiments.AddRange(resolved.Experiments);

            _fullTreeRoots = BuildFolderHierarchy(_treeInfo);
            ExpandFolderPathRecursive(_fullTreeRoots, folderPath);
            ApplyTreeFilter();

            if (!string.IsNullOrWhiteSpace(db))
            {
                string cachePath = GetCatalogCachePath(db);
                var snapshot = _treeInfo;
                await Task.Run(() =>
                {
                    try { File.WriteAllText(cachePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false })); }
                    catch { }
                });
            }

            sw.Stop();
            SetBusy(false, $"✅ 已局部重掃「{folderPath}」（{resolved.Experiments.Count} 項目 / {resolved.Projects.Count} Project，耗時 {sw.ElapsedMilliseconds} ms）");
        }
        catch (Exception ex)
        {
            SetBusy(false, $"局部重掃失敗：{ex.Message}");
        }
    }

    private static bool ExpandFolderPathRecursive(List<CatalogTreeNode> nodes, string targetFolderPath)
    {
        foreach (var n in nodes)
        {
            if (n.NodeKind != "Folder") continue;
            string nPath = (n.FolderPath ?? string.Empty).Trim().Trim('\\', '/');
            if (string.Equals(nPath, targetFolderPath, StringComparison.OrdinalIgnoreCase))
            {
                n.IsExpanded = true;
                return true;
            }
            if (targetFolderPath.StartsWith(nPath + "\\", StringComparison.OrdinalIgnoreCase) &&
                ExpandFolderPathRecursive(n.Children, targetFolderPath))
            {
                n.IsExpanded = true;
                return true;
            }
        }
        return false;
    }

    private async void OnRefreshProjectClick(object sender, RoutedEventArgs e)
    {
        if (_treeInfo == null || ProjectCombo.SelectedItem is not IncaComTarget.IncaProjectEntry proj)
            return;

        string? db = DatabaseCombo.SelectedItem as string;
        SetBusy(true, $"正在重整 Project「{proj.Name}」的 Dataset 清單...");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var dsList = await _incaTarget.RunOnStaAsync(() =>
                _incaTarget.FetchProjectDatasets(db, proj.FolderPath, proj.Name, proj.FullDbPath));

            proj.Datasets.Clear();
            proj.Datasets.AddRange(dsList);
            _loadedProjectDatasets.Add($"{proj.FolderPath}|{proj.Name}");

            if (!string.IsNullOrWhiteSpace(db))
            {
                string cachePath = GetCatalogCachePath(db);
                var snapshot = _treeInfo;
                await Task.Run(() =>
                {
                    try { File.WriteAllText(cachePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false })); }
                    catch { }
                });
            }

            ApplyDatasetFilter();
            sw.Stop();
            SetBusy(false, $"✅ 已重整 Project「{proj.Name}」共 {dsList.Count} 個 Dataset（耗時 {sw.ElapsedMilliseconds} ms）");
        }
        catch (Exception ex)
        {
            SetBusy(false, $"重整 Project 失敗：{ex.Message}");
        }
    }
}
