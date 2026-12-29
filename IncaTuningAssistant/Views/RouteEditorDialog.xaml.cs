using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator.Views;

public partial class RouteEditorDialog : Window
{
    private readonly WorkstationViewModel _vm;
    private readonly ObservableCollection<DrivingRoutePoint> _points = new();
    private readonly ObservableCollection<RouteSegmentItem> _segments = new();
    private string? _currentFileName;

    public RouteEditorDialog(WorkstationViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _currentFileName = vm.RideLastRouteFileName;

        foreach (var p in vm.RideEngine.RoutePoints)
            _points.Add(new DrivingRoutePoint(p.TimeSec, p.TargetSpeedKmh));

        if (_points.Count == 0)
        {
            _points.Add(new DrivingRoutePoint(0, 0));
            _points.Add(new DrivingRoutePoint(10, 40));
            _points.Add(new DrivingRoutePoint(25, 40));
            _points.Add(new DrivingRoutePoint(35, 0));
        }

        bool restoredFromSidecar = false;
        if (!string.IsNullOrWhiteSpace(_currentFileName))
        {
            string routePath = Path.IsPathRooted(_currentFileName)
                ? _currentFileName
                : Path.Combine(DrivingRouteStore.RoutesDirectory, _currentFileName);
            if (DrivingRouteStore.TryLoadSegmentsSidecar(routePath, out var loadedSegs))
            {
                foreach (var s in loadedSegs)
                    _segments.Add(s);
                restoredFromSidecar = true;
            }
        }

        if (!restoredFromSidecar)
        {
            _segments.Add(new RouteSegmentItem { Action = RouteSegmentAction.StopZero, DurationSec = 5, TargetSpeedKmh = 0 });
            _segments.Add(new RouteSegmentItem { Action = RouteSegmentAction.RampTo, DurationSec = 10, TargetSpeedKmh = 40 });
            _segments.Add(new RouteSegmentItem { Action = RouteSegmentAction.HoldSpeed, DurationSec = 15, TargetSpeedKmh = 40 });
            _segments.Add(new RouteSegmentItem { Action = RouteSegmentAction.RampTo, DurationSec = 10, TargetSpeedKmh = 0 });
            SegmentHintText.Text = !string.IsNullOrWhiteSpace(_currentFileName)
                ? "無 .segments.json 伴隨檔，可點「由逐秒明細反推」"
                : string.Empty;
        }
        else
        {
            SegmentHintText.Text = $"✔ 已由 {_currentFileName}.segments.json 還原分段指令";
        }

        SegmentsGrid.ItemsSource = _segments;
        RouteGrid.ItemsSource = _points;
        UpdateSummary();
        Dispatcher.BeginInvoke(new Action(UpdateMiniPreview), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateSummary()
    {
        var sorted = DrivingRouteStore.NormalizeSorted(_points);
        double totalSec = sorted.Count > 0 ? sorted[^1].TimeSec : 0.0;
        double distM = DrivingRouteStore.ComputeTheoreticalDistanceMeters(sorted);
        SummaryText.Text = $"點數：{sorted.Count}｜總秒數：{totalSec:F1} s｜理論距離：{distM / 1000.0:F3} km ({distM:F1} m)";
    }

    private void UpdateMiniPreview()
    {
        double w = MiniPreviewCanvas.ActualWidth;
        double h = MiniPreviewCanvas.ActualHeight;
        if (w <= 10 || h <= 10) return;

        var previewPts = DrivingRouteStore.ExpandSegmentsToPerSecond(_segments);
        if (previewPts.Count < 2)
        {
            MiniPreviewLine.Points = new PointCollection();
            MiniPreviewFill.Points = new PointCollection();
            MiniPreviewTitle.Text = "迷你路線預覽（無有效分段）";
            return;
        }

        double maxT = Math.Max(1.0, previewPts[^1].TimeSec);
        double maxV = Math.Max(20.0, previewPts.Max(p => p.TargetSpeedKmh) * 1.1);
        double distM = DrivingRouteStore.ComputeTheoreticalDistanceMeters(previewPts);
        MiniPreviewTitle.Text = $"迷你路線預覽（總秒數 {maxT:F1}s｜理論距離 {distM / 1000.0:F3} km）";

        var linePts = new PointCollection(previewPts.Count);
        var fillPts = new PointCollection(previewPts.Count + 2) { new Point(0, h) };
        foreach (var p in previewPts)
        {
            double x = (p.TimeSec / maxT) * w;
            double y = h - (p.TargetSpeedKmh / maxV) * (h - 4) - 2;
            var pt = new Point(x, y);
            linePts.Add(pt);
            fillPts.Add(pt);
        }
        fillPts.Add(new Point(w, h));
        MiniPreviewLine.Points = linePts;
        MiniPreviewFill.Points = fillPts;
    }

    private void OnMiniPreviewSizeChanged(object sender, SizeChangedEventArgs e) => UpdateMiniPreview();

    private void OnSegmentCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(UpdateMiniPreview), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnSegmentActionChanged(object sender, SelectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(UpdateMiniPreview), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnSegAddClick(object sender, RoutedEventArgs e)
    {
        var item = new RouteSegmentItem { Action = RouteSegmentAction.HoldSpeed, DurationSec = 10, TargetSpeedKmh = 40 };
        _segments.Add(item);
        SegmentsGrid.SelectedItem = item;
        UpdateMiniPreview();
    }

    private void OnSegInsertClick(object sender, RoutedEventArgs e)
    {
        int idx = SegmentsGrid.SelectedIndex;
        var item = new RouteSegmentItem { Action = RouteSegmentAction.RampTo, DurationSec = 5, TargetSpeedKmh = 30 };
        if (idx >= 0 && idx < _segments.Count)
            _segments.Insert(idx, item);
        else
            _segments.Add(item);
        SegmentsGrid.SelectedItem = item;
        UpdateMiniPreview();
    }

    private void OnSegDeleteClick(object sender, RoutedEventArgs e)
    {
        if (SegmentsGrid.SelectedItem is RouteSegmentItem seg)
        {
            _segments.Remove(seg);
            UpdateMiniPreview();
        }
    }

    private void OnSegMoveUpClick(object sender, RoutedEventArgs e)
    {
        int idx = SegmentsGrid.SelectedIndex;
        if (idx <= 0) return;
        _segments.Move(idx, idx - 1);
        SegmentsGrid.SelectedIndex = idx - 1;
        UpdateMiniPreview();
    }

    private void OnSegMoveDownClick(object sender, RoutedEventArgs e)
    {
        int idx = SegmentsGrid.SelectedIndex;
        if (idx < 0 || idx >= _segments.Count - 1) return;
        _segments.Move(idx, idx + 1);
        SegmentsGrid.SelectedIndex = idx + 1;
        UpdateMiniPreview();
    }

    private void OnInferFromPointsClick(object sender, RoutedEventArgs e)
    {
        var inferred = DrivingRouteStore.InferSegmentsFromPoints(_points);
        if (inferred.Count == 0)
        {
            SegmentHintText.Text = "⚠️ 逐秒明細點數不足，無法反推";
            return;
        }
        _segments.Clear();
        foreach (var s in inferred)
            _segments.Add(s);
        UpdateMiniPreview();
        SegmentHintText.Text = $"✔ 已反推 {inferred.Count} 段指令，確認後可修改或重新產生";
    }

    private void OnGeneratePerSecondClick(object sender, RoutedEventArgs e)
    {
        var expanded = DrivingRouteStore.ExpandSegmentsToPerSecond(_segments);
        _points.Clear();
        foreach (var p in expanded)
            _points.Add(p);
        UpdateSummary();
        UpdateMiniPreview();
        EditorTabs.SelectedIndex = 1; // 自動切至「逐秒明細」供檢視或存檔
    }

    private void OnCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(UpdateSummary), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnAddRowClick(object sender, RoutedEventArgs e)
    {
        double nextT = _points.Count > 0 ? _points.Max(p => p.TimeSec) + 5.0 : 0.0;
        double lastV = _points.Count > 0 ? _points[^1].TargetSpeedKmh : 0.0;
        var pt = new DrivingRoutePoint(nextT, lastV);
        _points.Add(pt);
        RouteGrid.SelectedItem = pt;
        RouteGrid.ScrollIntoView(pt);
        UpdateSummary();
    }

    private void OnInsertRowClick(object sender, RoutedEventArgs e)
    {
        int idx = RouteGrid.SelectedIndex;
        if (idx < 0 || idx >= _points.Count)
        {
            OnAddRowClick(sender, e);
            return;
        }
        double t = idx > 0 ? (_points[idx - 1].TimeSec + _points[idx].TimeSec) * 0.5 : Math.Max(0, _points[idx].TimeSec - 1.0);
        double v = _points[idx].TargetSpeedKmh;
        var pt = new DrivingRoutePoint(Math.Round(t, 2), v);
        _points.Insert(idx, pt);
        RouteGrid.SelectedItem = pt;
        UpdateSummary();
    }

    private void OnDeleteRowClick(object sender, RoutedEventArgs e)
    {
        if (RouteGrid.SelectedItem is DrivingRoutePoint pt)
        {
            _points.Remove(pt);
            UpdateSummary();
        }
    }

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        var sorted = DrivingRouteStore.NormalizeSorted(_points);
        _points.Clear();
        foreach (var p in sorted)
            _points.Add(p);
        UpdateSummary();
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        DrivingRouteStore.EnsureDirectory();
        var dlg = new OpenFileDialog
        {
            Title = "匯入路線檔",
            Filter = "路線檔案 (*.csv;*.txt;*.asc;*.ascii)|*.csv;*.txt;*.asc;*.ascii|所有檔案 (*.*)|*.*",
            InitialDirectory = DrivingRouteStore.RoutesDirectory
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var inspection = DrivingRouteStore.InspectFile(dlg.FileName);
            List<DrivingRoutePoint> parsed;
            if (inspection.RequiresMapping)
            {
                var mapDlg = new RouteColumnMappingDialog(inspection, _vm.RideLastTimeColumnName, _vm.RideLastSpeedColumnName)
                {
                    Owner = this
                };
                if (mapDlg.ShowDialog() != true) return;
                _vm.RideLastTimeColumnName = mapDlg.SelectedTimeColumnName;
                _vm.RideLastSpeedColumnName = mapDlg.SelectedSpeedColumnName;
                parsed = DrivingRouteStore.ParseFileWithColumns(dlg.FileName, mapDlg.SelectedTimeColumnIndex, mapDlg.SelectedSpeedColumnIndex);
            }
            else
            {
                parsed = DrivingRouteStore.ParseFile(dlg.FileName);
            }

            _points.Clear();
            foreach (var p in parsed)
                _points.Add(p);
            _currentFileName = Path.GetFileName(dlg.FileName);

            if (DrivingRouteStore.TryLoadSegmentsSidecar(dlg.FileName, out var loadedSegs))
            {
                _segments.Clear();
                foreach (var s in loadedSegs)
                    _segments.Add(s);
                SegmentHintText.Text = "✔ 已自伴隨檔還原分段指令";
            }
            else
            {
                SegmentHintText.Text = "無 .segments.json 伴隨檔，可點「由逐秒明細反推」";
            }

            UpdateSummary();
            UpdateMiniPreview();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"匯入路線失敗：{ex.Message}", "匯入路線", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        DrivingRouteStore.EnsureDirectory();
        var dlg = new SaveFileDialog
        {
            Title = "儲存路線檔",
            Filter = "CSV 路線檔 (*.csv)|*.csv|文字路線檔 (*.txt)|*.txt",
            DefaultExt = ".csv",
            FileName = string.IsNullOrWhiteSpace(_currentFileName) ? "CustomRoute.csv" : _currentFileName,
            InitialDirectory = DrivingRouteStore.RoutesDirectory
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            DrivingRouteStore.SaveToFile(dlg.FileName, _points);
            if (_segments.Count > 0)
                DrivingRouteStore.SaveSegmentsSidecar(dlg.FileName, _segments);
            _currentFileName = Path.GetFileName(dlg.FileName);
            string sidecarHint = _segments.Count > 0
                ? $"\n（已同步寫入伴隨檔：{Path.GetFileName(DrivingRouteStore.GetSegmentsSidecarPath(dlg.FileName))}）"
                : string.Empty;
            MessageBox.Show(this, $"已儲存路線至：{dlg.FileName}{sidecarHint}", "儲存路線", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"儲存路線失敗：{ex.Message}", "儲存路線", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        var sorted = DrivingRouteStore.NormalizeSorted(_points);
        string displayName = string.IsNullOrWhiteSpace(_currentFileName) ? "自訂路線 (未存檔)" : _currentFileName;
        _vm.ApplyRoutePoints(displayName, _currentFileName, sorted);
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
