using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;
using ScottPlot;

namespace Mse8EcuSimulator.Views;

public partial class IncaCalibrationWorkspaceView : UserControl
{
    private const double WindowSpanSec = 15.0;
    private const string KpiSlotDragFormat = "Mse8.KpiSlotViewModel";
    private WorkstationViewModel? _vm;
    private readonly List<IYAxis> _extraDaqYAxes = new();
    private MapCurvePreviewWindow? _previewWindow;
    private Window? _ridePopOutWindow;
    private bool _isScopePanelExpanded;
    private double _lastScopeTimeSec;
    private const double DefaultExpandedMonitorHeight = 192.0;
    private const double MinExpandedMonitorHeight = 120.0;
    private const double DefaultCollapsedMonitorHeight = 64.0;
    private const double MinCollapsedMonitorHeight = 48.0;
    private const double MinWorkspaceHeight = 200.0;
    private double _lastExpandedNavWidth = 165.0;
    private bool _isUpdatingNavLayout;
    private double _expandedMonitorHeight = DefaultExpandedMonitorHeight;
    private double _collapsedMonitorHeight = DefaultCollapsedMonitorHeight;
    private bool _isUpdatingMonitorLayout;
    private bool _wasMonitorExpanded;
    private enum KpiDropEdge { None, Left, Right, Top, Bottom }
    private Point _kpiDragStartPoint;
    private KpiSlotViewModel? _kpiDragSource;
    private Border? _kpiDragHoveredBorder;
    private Border? _kpiDragIndicator;
    private KpiDropEdge _kpiDragEdge;

    public IncaCalibrationWorkspaceView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnWorkspaceSizeChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.ChartPointReceived -= OnChartPointReceived;
            _vm.ChartCleared -= OnChartCleared;
            _vm.MapDataUpdated -= OnMapDataUpdated;
            _vm.LayoutResetRequested -= OnLayoutResetRequested;
            _vm.RideVisualUpdated -= OnRideVisualUpdated;
            _vm.RideStyleChanged -= OnRideStyleChanged;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = e.NewValue as WorkstationViewModel;
        if (_vm != null)
        {
            _vm.ChartPointReceived += OnChartPointReceived;
            _vm.ChartCleared += OnChartCleared;
            _vm.MapDataUpdated += OnMapDataUpdated;
            _vm.LayoutResetRequested += OnLayoutResetRequested;
            _vm.RideVisualUpdated += OnRideVisualUpdated;
            _vm.RideStyleChanged += OnRideStyleChanged;
            _vm.PropertyChanged += OnVmPropertyChanged;
            HoribaDrivingChart?.ApplyStyle(_vm.RideStyle);
            HoribaDrivingChart?.UpdateFromViewModel(_vm);
            _lastExpandedNavWidth = Math.Clamp(_vm.NavPanelWidth > 0 ? _vm.NavPanelWidth : 165.0, 130.0, 320.0);
            _expandedMonitorHeight = _vm.MonitorPanelExpandedHeight > 0
                ? Math.Clamp(_vm.MonitorPanelExpandedHeight, MinExpandedMonitorHeight, 900.0)
                : DefaultExpandedMonitorHeight;
            _collapsedMonitorHeight = _vm.MonitorPanelCollapsedHeight > 0
                ? Math.Clamp(_vm.MonitorPanelCollapsedHeight, MinCollapsedMonitorHeight, 600.0)
                : DefaultCollapsedMonitorHeight;
            _wasMonitorExpanded = _vm.IsMonitorExpanded;
            ApplyNavPanelLayout();
            ApplyMonitorPanelLayout();
        }
    }

    private void OnLayoutResetRequested()
    {
        _lastExpandedNavWidth = 165.0;
        _expandedMonitorHeight = DefaultExpandedMonitorHeight;
        _collapsedMonitorHeight = DefaultCollapsedMonitorHeight;
        if (_isScopePanelExpanded)
            OnToggleScopePanelClick(this, new RoutedEventArgs());
        ApplyNavPanelLayout();
        ApplyMonitorPanelLayout();
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_vm == null || _isUpdatingMonitorLayout || ActualHeight <= 0) return;
        double minH = _vm.IsMonitorExpanded ? MinExpandedMonitorHeight : MinCollapsedMonitorHeight;
        double maxAllowed = ComputeMaxAllowedMonitorHeight(minH);
        if (MonitorRow.ActualHeight > maxAllowed)
        {
            _isUpdatingMonitorLayout = true;
            try
            {
                MonitorRow.Height = new GridLength(maxAllowed);
                if (_vm.IsMonitorExpanded)
                    _expandedMonitorHeight = maxAllowed;
                else
                    _collapsedMonitorHeight = maxAllowed;
            }
            finally
            {
                _isUpdatingMonitorLayout = false;
            }
            UpdateKpiFontSizes();
        }
    }

    private double ComputeMaxAllowedMonitorHeight(double minHeight)
    {
        if (ActualHeight <= 0) return 540.0;
        double byRatio = ActualHeight * 0.58;
        double byWorkspace = ActualHeight - MinWorkspaceHeight - 40.0;
        return Math.Max(minHeight, Math.Min(byRatio, byWorkspace));
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_vm == null) return;

        if (!_isUpdatingNavLayout)
        {
            if (e.PropertyName == nameof(WorkstationViewModel.IsNavCollapsed))
            {
                ApplyNavPanelLayout();
            }
            else if (e.PropertyName == nameof(WorkstationViewModel.NavPanelWidth))
            {
                _lastExpandedNavWidth = Math.Clamp(_vm.NavPanelWidth > 0 ? _vm.NavPanelWidth : 165.0, 130.0, 320.0);
                if (!_vm.IsNavCollapsed)
                    ApplyNavPanelLayout();
            }
        }

        if (!_isUpdatingMonitorLayout)
        {
            if (e.PropertyName == nameof(WorkstationViewModel.IsMonitorExpanded))
            {
                ApplyMonitorPanelLayout();
            }
            else if (e.PropertyName == nameof(WorkstationViewModel.MonitorPanelExpandedHeight))
            {
                _expandedMonitorHeight = _vm.MonitorPanelExpandedHeight > 0
                    ? Math.Clamp(_vm.MonitorPanelExpandedHeight, MinExpandedMonitorHeight, 900.0)
                    : DefaultExpandedMonitorHeight;
                if (_vm.IsMonitorExpanded)
                    ApplyMonitorPanelLayout();
            }
            else if (e.PropertyName == nameof(WorkstationViewModel.MonitorPanelCollapsedHeight))
            {
                _collapsedMonitorHeight = _vm.MonitorPanelCollapsedHeight > 0
                    ? Math.Clamp(_vm.MonitorPanelCollapsedHeight, MinCollapsedMonitorHeight, 600.0)
                    : DefaultCollapsedMonitorHeight;
                if (!_vm.IsMonitorExpanded)
                    ApplyMonitorPanelLayout();
            }
            else if (e.PropertyName is nameof(WorkstationViewModel.MonitorColumns) or nameof(WorkstationViewModel.MonitorRows))
            {
                ApplyMonitorPanelLayout();
            }
        }
    }

    private void ApplyMonitorPanelLayout()
    {
        if (_vm == null) return;
        _isUpdatingMonitorLayout = true;
        try
        {
            MonitorSplitterRow.Height = new GridLength(5.0);
            MonitorSplitter.Visibility = Visibility.Visible;

            if (_vm.IsMonitorExpanded)
            {
                if (!_wasMonitorExpanded && MonitorRow.ActualHeight >= MinCollapsedMonitorHeight)
                {
                    _collapsedMonitorHeight = Math.Clamp(MonitorRow.ActualHeight, MinCollapsedMonitorHeight, 600.0);
                    _vm.MonitorPanelCollapsedHeight = _collapsedMonitorHeight;
                }

                double maxAllowed = ComputeMaxAllowedMonitorHeight(MinExpandedMonitorHeight);
                double target = Math.Clamp(
                    _expandedMonitorHeight > 0 ? _expandedMonitorHeight : DefaultExpandedMonitorHeight,
                    MinExpandedMonitorHeight,
                    maxAllowed);

                MonitorRow1Def.Height = new GridLength(1, GridUnitType.Star);
                int extraRows = Math.Max(0, _vm.MonitorRows - 1);
                MonitorRow23Def.Height = extraRows > 0
                    ? new GridLength(extraRows, GridUnitType.Star)
                    : new GridLength(0);
                MonitorRow.MinHeight = MinExpandedMonitorHeight;
                MonitorRow.MaxHeight = double.PositiveInfinity;
                MonitorRow.Height = new GridLength(target);
                _wasMonitorExpanded = true;
            }
            else
            {
                if (_wasMonitorExpanded && MonitorRow.ActualHeight >= MinExpandedMonitorHeight)
                {
                    _expandedMonitorHeight = Math.Clamp(MonitorRow.ActualHeight, MinExpandedMonitorHeight, 900.0);
                    _vm.MonitorPanelExpandedHeight = _expandedMonitorHeight;
                }

                double maxAllowed = ComputeMaxAllowedMonitorHeight(MinCollapsedMonitorHeight);
                double target = Math.Clamp(
                    _collapsedMonitorHeight > 0 ? _collapsedMonitorHeight : DefaultCollapsedMonitorHeight,
                    MinCollapsedMonitorHeight,
                    maxAllowed);

                MonitorRow1Def.Height = new GridLength(1, GridUnitType.Star);
                MonitorRow23Def.Height = new GridLength(0);
                MonitorRow.MinHeight = MinCollapsedMonitorHeight;
                MonitorRow.MaxHeight = double.PositiveInfinity;
                MonitorRow.Height = new GridLength(target);
                _wasMonitorExpanded = false;
            }
        }
        finally
        {
            _isUpdatingMonitorLayout = false;
        }

        Dispatcher.BeginInvoke(new Action(UpdateKpiFontSizes), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnMonitorSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_vm == null) return;
        _isUpdatingMonitorLayout = true;
        try
        {
            if (_vm.IsMonitorExpanded)
            {
                double maxAllowed = ComputeMaxAllowedMonitorHeight(MinExpandedMonitorHeight);
                double h = Math.Clamp(MonitorRow.ActualHeight, MinExpandedMonitorHeight, maxAllowed);
                MonitorRow.Height = new GridLength(h);
                _expandedMonitorHeight = h;
                _vm.MonitorPanelExpandedHeight = h;
            }
            else
            {
                double maxAllowed = ComputeMaxAllowedMonitorHeight(MinCollapsedMonitorHeight);
                double h = Math.Clamp(MonitorRow.ActualHeight, MinCollapsedMonitorHeight, maxAllowed);
                MonitorRow.Height = new GridLength(h);
                _collapsedMonitorHeight = h;
                _vm.MonitorPanelCollapsedHeight = h;
            }
            _vm.MarkLayoutDirty();
        }
        finally
        {
            _isUpdatingMonitorLayout = false;
        }
        UpdateKpiFontSizes();
    }

    private void OnMonitorSplitterDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (_vm.IsMonitorExpanded)
        {
            _expandedMonitorHeight = DefaultExpandedMonitorHeight;
            _vm.MonitorPanelExpandedHeight = DefaultExpandedMonitorHeight;
            _vm.StatusMessage = $"已恢復監控格展開預設高度 ({DefaultExpandedMonitorHeight:F0}px)";
        }
        else
        {
            _collapsedMonitorHeight = DefaultCollapsedMonitorHeight;
            _vm.MonitorPanelCollapsedHeight = DefaultCollapsedMonitorHeight;
            _vm.StatusMessage = $"已恢復監控格精簡預設高度 ({DefaultCollapsedMonitorHeight:F0}px)";
        }
        ApplyMonitorPanelLayout();
        _vm.MarkLayoutDirty();
        e.Handled = true;
    }

    private void OnResetWorkspaceLayoutClick(object sender, RoutedEventArgs e)
    {
        MonitorGridPopup.IsOpen = false;
        _vm?.ResetWorkspaceLayoutCommand.Execute(null);
    }

    private void OnMonitorCardsHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateKpiFontSizes();
    }

    private void OnMonitorGridConfigClick(object sender, RoutedEventArgs e)
    {
        MonitorGridPopup.IsOpen = !MonitorGridPopup.IsOpen;
    }

    private void UpdateKpiFontSizes()
    {
        if (_vm == null) return;
        double hostH = MonitorCardsHost.ActualHeight;
        double hostW = MonitorCardsHost.ActualWidth;
        if (hostH <= 0 || hostW <= 0) return;

        int cols = Math.Max(1, _vm.MonitorColumns);
        int rows = _vm.IsMonitorExpanded ? Math.Max(1, _vm.MonitorRows) : 1;
        double cellH = hostH / rows;
        double cellW = hostW / cols;

        double titleSize = Math.Clamp(Math.Min(cellH * 0.20, cellW * 0.11), 9.5, 28.0);
        double titleBarHeight = titleSize * 1.45 + 8.0;
        double valueAreaH = Math.Max(16.0, cellH - titleBarHeight - 6.0);
        double availW = Math.Max(24.0, cellW - 22.0);
        double valueSize = Math.Clamp(Math.Min(valueAreaH * 0.62, availW / 4.8), 12.0, 120.0);
        double unitSize = Math.Clamp(valueSize * 0.55, 10.0, 64.0);

        if (Math.Abs(_vm.KpiTitleFontSize - titleSize) >= 0.25)
            _vm.KpiTitleFontSize = Math.Round(titleSize, 1);
        if (Math.Abs(_vm.KpiValueFontSize - valueSize) >= 0.25)
            _vm.KpiValueFontSize = Math.Round(valueSize, 1);
        if (Math.Abs(_vm.KpiUnitFontSize - unitSize) >= 0.25)
            _vm.KpiUnitFontSize = Math.Round(unitSize, 1);
    }

    private void ApplyNavPanelLayout()
    {
        if (_vm == null) return;
        _isUpdatingNavLayout = true;
        try
        {
            if (_vm.IsNavCollapsed)
            {
                if (NavPaneCol.ActualWidth >= 130.0)
                {
                    _lastExpandedNavWidth = Math.Clamp(NavPaneCol.ActualWidth, 130.0, 320.0);
                    _vm.NavPanelWidth = _lastExpandedNavWidth;
                }
                NavPaneCol.MinWidth = 28.0;
                NavPaneCol.Width = new GridLength(28.0);
                NavSplitterCol.Width = new GridLength(0);
                NavSplitter.Visibility = Visibility.Collapsed;
            }
            else
            {
                double target = Math.Clamp(_lastExpandedNavWidth > 0 ? _lastExpandedNavWidth : 165.0, 130.0, 320.0);
                NavPaneCol.MinWidth = 130.0;
                NavPaneCol.MaxWidth = 320.0;
                NavPaneCol.Width = new GridLength(target);
                NavSplitterCol.Width = new GridLength(5.0);
                NavSplitter.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _isUpdatingNavLayout = false;
        }
    }

    private void OnNavSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_vm == null || _vm.IsNavCollapsed) return;
        _isUpdatingNavLayout = true;
        try
        {
            double width = Math.Clamp(NavPaneCol.ActualWidth, 130.0, 320.0);
            _lastExpandedNavWidth = width;
            _vm.NavPanelWidth = width;
            _vm.MarkLayoutDirty();
        }
        finally
        {
            _isUpdatingNavLayout = false;
        }
    }

    private void OnMapDataUpdated(string paramName)
    {
        if (_vm == null || _previewWindow == null || !_previewWindow.IsVisible) return;
        RefreshPreviewWindow(paramName);
    }

    private void KpiSearchBox_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is TextBox tb && !tb.IsKeyboardFocused)
        {
            tb.Focus();
            tb.SelectAll();
            e.Handled = true;
        }
    }

    private void KpiComboBox_DropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox cb) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (cb.Template?.FindName("PART_SearchBox", cb) is TextBox tb)
            {
                tb.Focus();
                tb.CaretIndex = tb.Text?.Length ?? 0;
            }
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void KpiComboBox_DropDownClosed(object? sender, EventArgs e)
    {
        if (sender is not ComboBox cb || cb.DataContext is not KpiSlotViewModel slot) return;
        string currentSelection = slot.SelectedChannelName;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            slot.ResetFilterAfterDropDownClosed();
            if (!string.IsNullOrEmpty(currentSelection) && slot.SelectedChannelName != currentSelection)
                slot.ApplySelectionSafe(currentSelection);
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void KpiDragHandle_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not KpiSlotViewModel slot)
            return;

        _kpiDragStartPoint = e.GetPosition(null);
        _kpiDragSource = slot;
    }

    private void KpiDragHandle_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed || _kpiDragSource == null)
            return;

        if (sender is not FrameworkElement fe)
            return;

        Point currentPos = e.GetPosition(null);
        Vector diff = currentPos - _kpiDragStartPoint;
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        KpiSlotViewModel source = _kpiDragSource;
        _kpiDragSource = null;

        try
        {
            var data = new DataObject(KpiSlotDragFormat, source);
            DragDrop.DoDragDrop(fe, data, DragDropEffects.Move);
        }
        finally
        {
            ClearKpiDropHighlight();
        }
    }

    private void KpiCard_DragEnter(object sender, DragEventArgs e) => UpdateKpiDropHighlight(sender, e);

    private void KpiCard_DragOver(object sender, DragEventArgs e) => UpdateKpiDropHighlight(sender, e);

    private void KpiCard_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border border && ReferenceEquals(_kpiDragHoveredBorder, border))
            ClearKpiDropHighlight();
    }

    private void KpiCard_Drop(object sender, DragEventArgs e)
    {
        KpiDropEdge edge = _kpiDragEdge;
        ClearKpiDropHighlight();
        if (_vm == null || sender is not Border border)
            return;

        if (!e.Data.GetDataPresent(KpiSlotDragFormat))
            return;

        var source = e.Data.GetData(KpiSlotDragFormat) as KpiSlotViewModel;
        var target = border.DataContext as KpiSlotViewModel;
        if (source != null && target != null && !ReferenceEquals(source, target))
        {
            if (edge == KpiDropEdge.None)
                edge = ResolveKpiDropEdge(e.GetPosition(border), border.ActualWidth, border.ActualHeight);

            if (edge is KpiDropEdge.Top or KpiDropEdge.Bottom)
                _vm.MoveKpiSlotVertical(source, target, edge == KpiDropEdge.Bottom);
            else
                _vm.MoveKpiSlot(source, target, edge == KpiDropEdge.Right);
        }

        e.Handled = true;
    }

    private static KpiDropEdge ResolveKpiDropEdge(Point pos, double width, double height)
    {
        if (height > 0)
        {
            double ry = pos.Y / height;
            if (ry <= 0.30) return KpiDropEdge.Top;
            if (ry >= 0.70) return KpiDropEdge.Bottom;
        }
        return (width > 0 && pos.X / width >= 0.50) ? KpiDropEdge.Right : KpiDropEdge.Left;
    }

    private void UpdateKpiDropHighlight(object sender, DragEventArgs e)
    {
        if (sender is not Border border || !e.Data.GetDataPresent(KpiSlotDragFormat))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var source = e.Data.GetData(KpiSlotDragFormat) as KpiSlotViewModel;
        var target = border.DataContext as KpiSlotViewModel;
        if (source == null || target == null || ReferenceEquals(source, target))
        {
            e.Effects = DragDropEffects.None;
            ClearKpiDropHighlight();
            e.Handled = true;
            return;
        }

        KpiDropEdge edge = ResolveKpiDropEdge(e.GetPosition(border), border.ActualWidth, border.ActualHeight);
        e.Effects = DragDropEffects.Move;

        if (border.Child is Grid innerGrid)
        {
            string indicatorName = edge switch
            {
                KpiDropEdge.Top => "DropIndicatorTop",
                KpiDropEdge.Bottom => "DropIndicatorBottom",
                KpiDropEdge.Right => "DropIndicatorRight",
                _ => "DropIndicatorLeft"
            };
            var indicator = innerGrid.Children.OfType<Border>().FirstOrDefault(b => b.Name == indicatorName);
            if (!ReferenceEquals(_kpiDragIndicator, indicator) || _kpiDragEdge != edge)
            {
                ClearKpiDropHighlight();
                _kpiDragHoveredBorder = border;
                _kpiDragIndicator = indicator;
                _kpiDragEdge = edge;
                if (_kpiDragIndicator != null)
                    _kpiDragIndicator.Visibility = Visibility.Visible;
            }
        }
        e.Handled = true;
    }

    private void ClearKpiDropHighlight()
    {
        if (_kpiDragIndicator != null)
        {
            _kpiDragIndicator.Visibility = Visibility.Collapsed;
            _kpiDragIndicator = null;
        }
        _kpiDragHoveredBorder = null;
        _kpiDragEdge = KpiDropEdge.None;
    }

    private void OnToggleScopePanelClick(object sender, RoutedEventArgs e)
    {
        _isScopePanelExpanded = !_isScopePanelExpanded;
        if (_isScopePanelExpanded)
        {
            LeftPaneCol.Width = new GridLength(70, GridUnitType.Star);
            SplitterCol.Width = new GridLength(5);
            RightPaneCol.Width = new GridLength(30, GridUnitType.Star);
            RightPaneCol.MinWidth = 260;
            ScopeSplitter.Visibility = Visibility.Visible;
            ScopePanelContent.Visibility = Visibility.Visible;
            ScopePanelToggleText.Text = "▶ 收合";
            if (_vm != null && _vm.IsScopeChartEnabled && _lastScopeTimeSec > 0)
                RefreshDaqPlot(_lastScopeTimeSec);
        }
        else
        {
            LeftPaneCol.Width = new GridLength(1, GridUnitType.Star);
            SplitterCol.Width = new GridLength(0);
            RightPaneCol.MinWidth = 0;
            RightPaneCol.Width = GridLength.Auto;
            ScopeSplitter.Visibility = Visibility.Collapsed;
            ScopePanelContent.Visibility = Visibility.Collapsed;
            ScopePanelToggleText.Text = "◀ 展開波形圖";
        }
    }

    private void OnShowMapCurveChartClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string paramName = _vm.AutoFuelTargetMapName.Trim();
        if (string.IsNullOrWhiteSpace(paramName)) paramName = _vm.SelectedParameterName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(paramName)) return;

        if (_previewWindow == null || !_previewWindow.IsLoaded)
        {
            _previewWindow = new MapCurvePreviewWindow { Owner = Window.GetWindow(this) };
            _previewWindow.Closed += (_, _) => _previewWindow = null;
            _previewWindow.Show();
        }
        else
        {
            _previewWindow.Activate();
        }

        RefreshPreviewWindow(paramName);
    }

    private void RefreshPreviewWindow(string paramName)
    {
        if (_vm == null || _previewWindow == null) return;
        var meta = _vm.CalibrationMetaLookup(paramName);
        if (meta == null) return;

        if (meta.Kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
        {
            _previewWindow.RenderParameter(meta, null, _vm.ReadCurve1DForPreview(meta.Name));
        }
        else if (meta.Kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld)
        {
            _previewWindow.RenderParameter(meta, _vm.ReadMap2DForPreview(meta.Name), null);
        }
    }

    private void OnChartPointReceived(SimulationSnapshot s)
    {
        _lastScopeTimeSec = s.TimeSec;
        if (!_isScopePanelExpanded || _vm == null || !_vm.IsIncaOnlineMode || !_vm.IsScopeChartEnabled) return;
        RefreshDaqPlot(s.TimeSec);
    }

    private void OnChartCleared()
    {
        IncaPlotDaq.Plot.Clear();
        IncaPlotDaq.Refresh();
    }

    private void RefreshDaqPlot(double currentTimeSec)
    {
        if (_vm == null || !_vm.IsScopeChartEnabled) return;

        var selected = _vm.DaqChannels.Where(c => c.IsSelected).ToList();
        IncaPlotDaq.Plot.Clear();

        foreach (var ax in _extraDaqYAxes)
            IncaPlotDaq.Plot.Axes.Remove(ax);
        _extraDaqYAxes.Clear();

        if (selected.Count == 0)
        {
            IncaPlotDaq.Refresh();
            return;
        }

        var (times, series) = _vm.DaqRecorder.GetRecentWindow(selected.Select(c => c.Name), WindowSpanSec);
        if (times.Length == 0) return;

        var groupAxes = new Dictionary<int, IYAxis>();
        var axisLimits = new Dictionary<IYAxis, (double? Min, double? Max)>();
        int autoIdx = 0;

        IYAxis AddExtraLeftAxis()
        {
            var ax = IncaPlotDaq.Plot.Axes.AddLeftAxis();
            _extraDaqYAxes.Add(ax);
            return ax;
        }

        IYAxis AddExtraRightAxis()
        {
            var ax = IncaPlotDaq.Plot.Axes.AddRightAxis();
            _extraDaqYAxes.Add(ax);
            return ax;
        }

        IYAxis GetOrCreateAxis(int groupIdx, Color fallbackColor, string label)
        {
            if (!groupAxes.TryGetValue(groupIdx, out var ax))
            {
                ax = groupIdx switch
                {
                    1 => IncaPlotDaq.Plot.Axes.Left,
                    2 => IncaPlotDaq.Plot.Axes.Right,
                    3 => AddExtraLeftAxis(),
                    _ => AddExtraRightAxis()
                };
                ax.Label.Text = label;
                ax.Label.ForeColor = fallbackColor;
                ax.TickLabelStyle.ForeColor = fallbackColor;
                groupAxes[groupIdx] = ax;
            }
            return ax;
        }

        for (int i = 0; i < selected.Count; i++)
        {
            var ch = selected[i];
            if (!series.TryGetValue(ch.Name, out var ys) || ys.Length == 0) continue;

            var color = Color.FromHex(ch.ColorHex);
            var sig = IncaPlotDaq.Plot.Add.Scatter(times, ys);
            sig.LegendText = $"{ch.Name} [{ch.Unit}]";
            sig.Color = color;
            sig.LineWidth = 2;
            sig.MarkerSize = 0;

            IYAxis yAxis;
            if (ch.AxisGroupIndex is >= 1 and <= 4)
            {
                yAxis = GetOrCreateAxis(ch.AxisGroupIndex, color, $"{ch.Name} ({ch.Unit})");
            }
            else
            {
                if (autoIdx == 0)
                    yAxis = IncaPlotDaq.Plot.Axes.Left;
                else if (autoIdx == 1)
                    yAxis = IncaPlotDaq.Plot.Axes.Right;
                else
                    yAxis = AddExtraLeftAxis();
                autoIdx++;

                yAxis.Label.Text = $"{ch.Name} ({ch.Unit})";
                yAxis.Label.ForeColor = color;
                yAxis.TickLabelStyle.ForeColor = color;
            }

            sig.Axes.YAxis = yAxis;

            double? chMin = double.TryParse(ch.YMinText, NumberStyles.Float, CultureInfo.InvariantCulture, out double pMin) ? pMin : null;
            double? chMax = double.TryParse(ch.YMaxText, NumberStyles.Float, CultureInfo.InvariantCulture, out double pMax) ? pMax : null;
            if (chMin.HasValue || chMax.HasValue)
            {
                axisLimits.TryGetValue(yAxis, out var existing);
                axisLimits[yAxis] = (chMin ?? existing.Min, chMax ?? existing.Max);
            }
        }

        IncaPlotDaq.Plot.ShowLegend(Alignment.UpperRight);
        IncaPlotDaq.Plot.Axes.AutoScale();

        foreach (var kv in axisLimits)
        {
            var ax = kv.Key;
            double curMin = ax.Range.Min;
            double curMax = ax.Range.Max;
            double finalMin = kv.Value.Min ?? curMin;
            double finalMax = kv.Value.Max ?? curMax;
            if (finalMax > finalMin)
                IncaPlotDaq.Plot.Axes.SetLimitsY(finalMin, finalMax, ax);
        }

        double xMax = Math.Max(WindowSpanSec, currentTimeSec);
        IncaPlotDaq.Plot.Axes.SetLimitsX(xMax - WindowSpanSec, xMax);
        IncaPlotDaq.Refresh();
    }

    private void OnAutoGeneratingMapColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        GridEditHelper.ApplyColumnCaption(sender, e);
    }

    private void OnBatchOpClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null || sender is not Button btn || btn.Tag is not string op) return;
        GridEditHelper.ApplyBatchOperation(_vm, IncaParamDataGrid, IncaBatchOperandBox.Text, op);
    }

    private void OnParamDataGridPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_vm == null) return;
        GridEditHelper.HandlePreviewKeyDown(_vm, IncaParamDataGrid, e);
    }

    private void OnCopyCellsClick(object sender, RoutedEventArgs e)
    {
        if (_vm != null) GridEditHelper.CopySelectedCells(_vm, IncaParamDataGrid);
    }

    private void OnPasteCellsClick(object sender, RoutedEventArgs e)
    {
        if (_vm != null) GridEditHelper.PasteToSelectedCells(_vm, IncaParamDataGrid);
    }

    private void OnKpiCardAlertSettingClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: KpiSlotViewModel slot })
        {
            var dlg = new KpiAlertSettingDialog(slot) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
        }
    }

    private void OnKpiCardDisableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: KpiSlotViewModel slot })
        {
            slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;
            _vm?.MarkLayoutDirty();
        }
    }

    private void OnKpiCardDecimalPlacesClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: KpiSlotViewModel slot } mi) return;
        string tag = mi.Tag?.ToString() ?? "AUTO";
        if (string.Equals(tag, "AUTO", StringComparison.OrdinalIgnoreCase))
            slot.DecimalPlacesOverride = null;
        else if (int.TryParse(tag, out int dec))
            slot.DecimalPlacesOverride = Math.Clamp(dec, 0, 4);
        _vm?.MarkLayoutDirty();
    }

    private void OnEditChannelDescriptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: DaqChannelItem ch } && DataContext is WorkstationViewModel vm)
        {
            string input = Microsoft.VisualBasic.Interaction.InputBox(
                $"請輸入變數「{ch.Name}」的中文說明：", "自訂中文說明", ch.Description);

            if (!string.IsNullOrWhiteSpace(input))
            {
                ch.Description = input.Trim();
                vm.OnChannelDescriptionUpdated(ch);
            }
        }
    }

    private void OnA2lSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (DataContext is WorkstationViewModel vm)
        {
            vm.FilterA2lMeasurements(CmbA2lSearch.Text);
            if (!string.IsNullOrWhiteSpace(CmbA2lSearch.Text) && vm.FilteredA2lMeasurements.Count > 0)
            {
                CmbA2lSearch.IsDropDownOpen = true;
            }
        }
    }

    private void OnSteadyPreviewGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (SteadyPreviewDataGrid.ItemsSource is DataView dv && dv.Table != null && dv.Table.Columns.Contains(e.PropertyName))
        {
            e.Column.Header = dv.Table.Columns[e.PropertyName]!.Caption;
            e.Column.IsReadOnly = true;
        }
    }

    private void OnAutoFuelGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (AutoFuelDataGrid.ItemsSource is DataView dv && dv.Table != null && dv.Table.Columns.Contains(e.PropertyName))
        {
            e.Column.Header = dv.Table.Columns[e.PropertyName]!.Caption;
            if (e.PropertyName == "YAxisCol")
                e.Column.IsReadOnly = true;
        }
    }

    private void OnAutoFuelCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction == DataGridEditAction.Commit && DataContext is WorkstationViewModel vm)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    vm.ApplyAutoFuelMapEdits();
                }
                catch (Exception ex)
                {
                    vm.StatusMessage = $"⚠️ 自動標定表寫入失敗：{ex.Message}";
                }
            }));
        }
    }

    private bool TryGetSelectedBounds(out int minR, out int maxR, out int minC, out int maxC)
    {
        minR = int.MaxValue; maxR = int.MinValue;
        minC = int.MaxValue; maxC = int.MinValue;

        if (AutoFuelDataGrid.ItemsSource is not DataView dv || dv.Table == null || AutoFuelDataGrid.SelectedCells.Count == 0)
            return false;

        foreach (DataGridCellInfo cell in AutoFuelDataGrid.SelectedCells)
        {
            if (cell.Item is not DataRowView rv || cell.Column == null) continue;
            int colIdx = cell.Column.DisplayIndex - 1;
            if (colIdx < 0) continue;

            int rowIdx = dv.Table.Rows.IndexOf(rv.Row);
            if (rowIdx < 0) continue;

            if (rowIdx < minR) minR = rowIdx;
            if (rowIdx > maxR) maxR = rowIdx;
            if (colIdx < minC) minC = colIdx;
            if (colIdx > maxC) maxC = colIdx;
        }

        return minR <= maxR && minC <= maxC;
    }

    private void OnSmoothModeAClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkstationViewModel vm) return;
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Row, true);
        bool hasSel = TryGetSelectedBounds(out int minR, out int maxR, out int minC, out int maxC);
        vm.RunSmoothModeA(minR, maxR, minC, maxC, hasSel);
    }

    private void OnSmoothModeBClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not WorkstationViewModel vm) return;
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Row, true);
        bool hasSel = TryGetSelectedBounds(out int minR, out int maxR, out int minC, out int maxC);
        vm.RunSmoothModeB(minR, maxR, minC, maxC, hasSel);
    }

    private void OnAutoFuelGridPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
        {
            if (e.Key == System.Windows.Input.Key.C)
            {
                CopyAutoFuelCells();
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.V)
            {
                PasteAutoFuelCells();
                e.Handled = true;
            }
        }
    }

    private void OnAutoFuelCopyClick(object sender, RoutedEventArgs e) => CopyAutoFuelCells();
    private void OnAutoFuelPasteClick(object sender, RoutedEventArgs e) => PasteAutoFuelCells();

    private void CopyAutoFuelCells()
    {
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (AutoFuelDataGrid.ItemsSource is not DataView dv || dv.Table == null || !TryGetSelectedBounds(out int minR, out int maxR, out int minC, out int maxC))
            return;

        var selectedSet = new HashSet<(int r, int c)>();
        foreach (DataGridCellInfo cell in AutoFuelDataGrid.SelectedCells)
        {
            if (cell.Item is DataRowView rv && cell.Column != null && cell.Column.DisplayIndex > 0)
                selectedSet.Add((dv.Table.Rows.IndexOf(rv.Row), cell.Column.DisplayIndex - 1));
        }

        var sb = new System.Text.StringBuilder();

        // 1. 輸出頂部 X 軸座標列 (左上角帶 Y\X 標題)
        sb.Append(dv.Table.Columns[0].Caption);
        for (int c = minC; c <= maxC; c++)
        {
            sb.Append('\t');
            sb.Append(dv.Table.Columns[c + 1].Caption);
        }
        sb.AppendLine();

        // 2. 輸出每一列：先放 Y 軸座標，再放選取的數值
        for (int r = minR; r <= maxR; r++)
        {
            sb.Append(dv.Table.Rows[r][0]);
            for (int c = minC; c <= maxC; c++)
            {
                sb.Append('\t');
                if (selectedSet.Contains((r, c)) && dv.Table.Rows[r][c + 1] is double d)
                    sb.Append(d.ToString("G9", CultureInfo.InvariantCulture));
            }
            if (r < maxR) sb.AppendLine();
        }

        Clipboard.SetText(sb.ToString());
        if (DataContext is WorkstationViewModel vm)
            vm.StatusMessage = $"已連同 X/Y 座標軸複製 {maxR - minR + 1}×{maxC - minC + 1} 區塊至剪貼簿";
    }

    private void PasteAutoFuelCells()
    {
        if (!Clipboard.ContainsText() || AutoFuelDataGrid.ItemsSource is not DataView dv || dv.Table == null)
            return;

        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        AutoFuelDataGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (!TryGetSelectedBounds(out int startR, out _, out int startC, out _))
            return;

        string[] lines = Clipboard.GetText().Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        int lineStartIdx = 0;
        bool hasAxisHeader = false;
        if (lines.Length > 1)
        {
            string firstToken = lines[0].Split('\t')[0].Trim();
            if (firstToken.Contains('\\') || !double.TryParse(firstToken, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                lineStartIdx = 1;
                hasAxisHeader = true;
            }
        }
        int colStartIdx = hasAxisHeader ? 1 : 0;

        int maxRows = dv.Table.Rows.Count;
        int maxCols = dv.Table.Columns.Count - 1;
        int count = 0;

        for (int rOff = lineStartIdx; rOff < lines.Length; rOff++)
        {
            int tr = startR + (rOff - lineStartIdx);
            if (tr >= maxRows) break;

            string[] tokens = lines[rOff].Split('\t');
            for (int cOff = colStartIdx; cOff < tokens.Length; cOff++)
            {
                int tc = startC + (cOff - colStartIdx);
                if (tc >= maxCols) break;

                if (double.TryParse(tokens[cOff].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                {
                    dv.Table.Rows[tr][tc + 1] = Math.Round(num, 6);
                    count++;
                }
            }
        }

        if (count > 0 && DataContext is WorkstationViewModel vm)
        {
            vm.ApplyAutoFuelMapEdits();
            vm.StatusMessage = $"已貼上 {count} 格並同步寫入目標";
        }
    }

    private void OnOpenSamplingListEditorClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new SamplingListEditorDialog(_vm) { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
    }

    private void OnRideVisualUpdated()
    {
        HoribaDrivingChart?.UpdateFromViewModel(_vm);
    }

    private void OnRideStyleChanged()
    {
        HoribaDrivingChart?.ApplyStyle(_vm?.RideStyle);
    }

    private void OnOpenRideStyleDialogClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new DrivingAidStyleDialog(_vm)
        {
            Owner = Window.GetWindow(sender as DependencyObject ?? this)
        };
        dlg.ShowDialog();
    }

    private void OnOpenRouteEditorClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dlg = new RouteEditorDialog(_vm) { Owner = Window.GetWindow(sender as DependencyObject ?? this) };
        dlg.ShowDialog();
    }

    private void OnImportRideRouteClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        DrivingRouteStore.EnsureDirectory();
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "匯入路線檔案 (.csv / .txt / .asc)",
            Filter = "路線檔案 (*.csv;*.txt;*.asc;*.ascii)|*.csv;*.txt;*.asc;*.ascii|所有檔案 (*.*)|*.*",
            InitialDirectory = DrivingRouteStore.RoutesDirectory
        };
        var owner = Window.GetWindow(sender as DependencyObject ?? this);
        if (dlg.ShowDialog(owner) != true) return;

        try
        {
            var inspection = DrivingRouteStore.InspectFile(dlg.FileName);
            List<DrivingRoutePoint> pts;
            if (inspection.RequiresMapping)
            {
                var mapDlg = new RouteColumnMappingDialog(inspection, _vm.RideLastTimeColumnName, _vm.RideLastSpeedColumnName)
                {
                    Owner = owner
                };
                if (mapDlg.ShowDialog() != true) return;
                _vm.RideLastTimeColumnName = mapDlg.SelectedTimeColumnName;
                _vm.RideLastSpeedColumnName = mapDlg.SelectedSpeedColumnName;
                _vm.MarkLayoutDirty();
                pts = DrivingRouteStore.ParseFileWithColumns(dlg.FileName, mapDlg.SelectedTimeColumnIndex, mapDlg.SelectedSpeedColumnIndex);
            }
            else
            {
                pts = DrivingRouteStore.ParseFile(dlg.FileName);
            }

            if (pts.Count < 2)
            {
                MessageBox.Show(owner, "路線檔有效資料點不足 2 筆，請確認欄位選擇或格式。", "匯入路線", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _vm.ApplyRoutePoints(System.IO.Path.GetFileName(dlg.FileName), System.IO.Path.GetFileName(dlg.FileName), pts);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, $"匯入路線失敗：{ex.Message}", "匯入路線", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnPopOutRideAssistClick(object sender, RoutedEventArgs e)
    {
        if (_ridePopOutWindow != null)
        {
            _ridePopOutWindow.Activate();
            return;
        }

        RideAssistHostContainer.Children.Remove(RideAssistContentRoot);
        RideAssistPoppedPlaceholder.Visibility = Visibility.Visible;
        RidePopOutButton.Visibility = Visibility.Collapsed;

        var win = new Window
        {
            Title = "輔助騎乘（獨立視窗）",
            Width = 1080,
            Height = 680,
            MinWidth = 760,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = RideAssistContentRoot,
            DataContext = _vm
        };
        win.Closed += (_, _) => ReturnRideAssistToMainHost();
        _ridePopOutWindow = win;
        if (_vm != null)
        {
            _vm.IsRidePopOutOpen = true;
            _vm.UpdateRidePriorityPollTimer();
        }
        win.Show();
    }

    private void OnPopInRideAssistClick(object sender, RoutedEventArgs e)
    {
        _ridePopOutWindow?.Close();
    }

    private void ReturnRideAssistToMainHost()
    {
        if (_ridePopOutWindow != null)
        {
            _ridePopOutWindow.Content = null;
            _ridePopOutWindow = null;
        }
        if (_vm != null)
        {
            _vm.IsRidePopOutOpen = false;
            _vm.UpdateRidePriorityPollTimer();
        }

        if (!RideAssistHostContainer.Children.Contains(RideAssistContentRoot))
            RideAssistHostContainer.Children.Add(RideAssistContentRoot);

        RideAssistPoppedPlaceholder.Visibility = Visibility.Collapsed;
        RidePopOutButton.Visibility = Visibility.Visible;
        HoribaDrivingChart?.UpdateFromViewModel(_vm);
    }

    private void OnSamplingRecordsGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (sender is DataGrid dg &&
            dg.ItemsSource is DataView dv &&
            dv.Table != null &&
            dv.Table.Columns.Contains(e.PropertyName))
        {
            string? caption = dv.Table.Columns[e.PropertyName]?.Caption;
            if (!string.IsNullOrWhiteSpace(caption))
                e.Column.Header = caption;
        }
    }
}
