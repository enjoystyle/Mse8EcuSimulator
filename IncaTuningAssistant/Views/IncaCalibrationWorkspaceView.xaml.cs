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
    private WorkstationViewModel? _vm;
    private readonly List<IYAxis> _extraDaqYAxes = new();
    private MapCurvePreviewWindow? _previewWindow;
    private bool _isScopePanelExpanded;
    private double _lastScopeTimeSec;

    public IncaCalibrationWorkspaceView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.ChartPointReceived -= OnChartPointReceived;
            _vm.ChartCleared -= OnChartCleared;
            _vm.MapDataUpdated -= OnMapDataUpdated;
        }

        _vm = e.NewValue as WorkstationViewModel;
        if (_vm != null)
        {
            _vm.ChartPointReceived += OnChartPointReceived;
            _vm.ChartCleared += OnChartCleared;
            _vm.MapDataUpdated += OnMapDataUpdated;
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
            slot.SelectedChannelName = KpiSlotViewModel.NoneChannelId;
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
}
