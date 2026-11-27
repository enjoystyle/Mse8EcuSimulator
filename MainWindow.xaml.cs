using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.ViewModels;
using ScottPlot;

namespace Mse8EcuSimulator;

public partial class MainWindow : Window
{
    private const double WindowSpanSec = 15.0;
    private const int MaxPoints = 450; // 25Hz * 18s 緩衝

    private readonly MainViewModel _vm;

    private readonly List<double> _xs = new(MaxPoints);
    private readonly List<double> _rpm = new(MaxPoints);
    private readonly List<double> _targetRpm = new(MaxPoints);
    private readonly List<double> _zwout = new(MaxPoints);
    private readonly List<double> _iscDuty = new(MaxPoints);
    private readonly List<double> _loadRl = new(MaxPoints);
    private readonly List<double> _o2Volt = new(MaxPoints);
    private readonly List<double> _o2Fr = new(MaxPoints);
    private readonly List<IYAxis> _extraDaqYAxes = new();

    public MainWindow()
    {
        InitializeComponent();

        _vm = new MainViewModel();
        DataContext = _vm;

        InitializePlots();

        _vm.ChartPointReceived += OnChartPointReceived;
        _vm.ChartCleared += OnChartCleared;
    }

    private static void ApplyChineseFont(ScottPlot.WPF.WpfPlot wpfPlot, string title, string yLabel)
    {
        wpfPlot.Plot.Title(title);
        wpfPlot.Plot.YLabel(yLabel);

        string fontName = Fonts.Detect(title);
        string msjhPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "msjh.ttc");

        if (System.IO.File.Exists(msjhPath))
        {
            Fonts.AddFontFile("Microsoft JhengHei", msjhPath, bold: false, italic: false);
            Fonts.AddFontFile("Microsoft JhengHei", msjhPath, bold: true, italic: false);
            fontName = "Microsoft JhengHei";
        }

        wpfPlot.Plot.Axes.Title.Label.FontName = fontName;
        wpfPlot.Plot.Axes.Left.Label.FontName = fontName;
        wpfPlot.Plot.Legend.FontName = fontName;
    }

    private void InitializePlots()
    {
        // 1. 轉速閉環圖
        ApplyChineseFont(PlotRpm, "怠速轉速閉環 (RPM)", "rpm");
        var sRpm = PlotRpm.Plot.Add.Scatter(_xs, _rpm);
        sRpm.LegendText = "nmot_w";
        sRpm.Color = Color.FromHex("#1565C0");
        sRpm.LineWidth = 2;
        sRpm.MarkerSize = 0;

        var sTarget = PlotRpm.Plot.Add.Scatter(_xs, _targetRpm);
        sTarget.LegendText = "nsol_dyn";
        sTarget.Color = Color.FromHex("#D32F2F");
        sTarget.LineWidth = 1.5f;
        sTarget.LinePattern = LinePattern.Dashed;
        sTarget.MarkerSize = 0;
        PlotRpm.Plot.ShowLegend(Alignment.UpperRight);

        // 2. 快速點火路徑圖 (IGA)
        ApplyChineseFont(PlotIgnition, "快速點火路徑 (IGA)", "deg BTDC");
        var sZw = PlotIgnition.Plot.Add.Scatter(_xs, _zwout);
        sZw.LegendText = "zwout";
        sZw.Color = Color.FromHex("#E65100");
        sZw.LineWidth = 2;
        sZw.MarkerSize = 0;
        PlotIgnition.Plot.ShowLegend(Alignment.UpperRight);

        // 3. 慢速空氣路徑圖 (ISC)
        ApplyChineseFont(PlotAir, "慢速空氣路徑 (ISC & Load)", "%");
        var sIsc = PlotAir.Plot.Add.Scatter(_xs, _iscDuty);
        sIsc.LegendText = "osllst_w";
        sIsc.Color = Color.FromHex("#2E7D32");
        sIsc.LineWidth = 2;
        sIsc.MarkerSize = 0;

        var sLoad = PlotAir.Plot.Add.Scatter(_xs, _loadRl);
        sLoad.LegendText = "rl_w";
        sLoad.Color = Color.FromHex("#6A1B9A");
        sLoad.LineWidth = 1.5f;
        sLoad.MarkerSize = 0;
        PlotAir.Plot.ShowLegend(Alignment.UpperRight);

        // 4. 含氧 PI 閉環圖 (O2)
        ApplyChineseFont(PlotO2, "含氧閉環 (O2 Voltage & fr_w)", "V / -");
        var sO2 = PlotO2.Plot.Add.Scatter(_xs, _o2Volt);
        sO2.LegendText = "usvkl_w (V)";
        sO2.Color = Color.FromHex("#AD1457");
        sO2.LineWidth = 2;
        sO2.MarkerSize = 0;

        var sFr = PlotO2.Plot.Add.Scatter(_xs, _o2Fr);
        sFr.LegendText = "fr_w";
        sFr.Color = Color.FromHex("#00838F");
        sFr.LineWidth = 2;
        sFr.MarkerSize = 0;
        PlotO2.Plot.ShowLegend(Alignment.UpperRight);
    }

    private void OnChartPointReceived(SimulationSnapshot s)
    {
        _xs.Add(s.TimeSec);
        _rpm.Add(s.Rpm);
        _targetRpm.Add(s.TargetRpm);
        _zwout.Add(s.IgnitionDeg);
        _iscDuty.Add(s.IscDutyPct);
        _loadRl.Add(s.LoadRlPct);
        _o2Volt.Add(s.O2VoltageV);
        _o2Fr.Add(s.O2CorrectionFr);

        if (_xs.Count > MaxPoints)
        {
            _xs.RemoveAt(0);
            _rpm.RemoveAt(0);
            _targetRpm.RemoveAt(0);
            _zwout.RemoveAt(0);
            _iscDuty.RemoveAt(0);
            _loadRl.RemoveAt(0);
            _o2Volt.RemoveAt(0);
            _o2Fr.RemoveAt(0);
        }

        double xMax = Math.Max(WindowSpanSec, s.TimeSec);
        double xMin = xMax - WindowSpanSec;

        RefreshPlot(PlotRpm, xMin, xMax);
        RefreshPlot(PlotIgnition, xMin, xMax);
        RefreshPlot(PlotAir, xMin, xMax);
        RefreshPlot(PlotO2, xMin, xMax);
        RefreshDaqPlot(s.TimeSec);
    }

    private void RefreshDaqPlot(double currentTimeSec)
    {
        if (PlotDaq == null) return;

        var selected = _vm.DaqChannels.Where(c => c.IsSelected).ToList();
        PlotDaq.Plot.Clear();

        foreach (var ax in _extraDaqYAxes)
            PlotDaq.Plot.Axes.Remove(ax);
        _extraDaqYAxes.Clear();

        if (selected.Count == 0)
        {
            PlotDaq.Refresh();
            return;
        }

        var (times, series) = _vm.DaqRecorder.GetRecentWindow(selected.Select(c => c.Name), WindowSpanSec);
        if (times.Length == 0) return;

        for (int i = 0; i < selected.Count; i++)
        {
            var ch = selected[i];
            if (!series.TryGetValue(ch.Name, out var ys) || ys.Length == 0) continue;

            var color = Color.FromHex(ch.ColorHex);
            var sig = PlotDaq.Plot.Add.Scatter(times, ys);
            sig.LegendText = $"{ch.Name} [{ch.Unit}]";
            sig.Color = color;
            sig.LineWidth = 2;
            sig.MarkerSize = 0;

            IYAxis yAxis;
            if (i == 0)
            {
                yAxis = PlotDaq.Plot.Axes.Left;
            }
            else if (i == 1)
            {
                yAxis = PlotDaq.Plot.Axes.Right;
            }
            else
            {
                var extra = PlotDaq.Plot.Axes.AddLeftAxis();
                _extraDaqYAxes.Add(extra);
                yAxis = extra;
            }

            sig.Axes.YAxis = yAxis;
            yAxis.Label.Text = $"{ch.Name} ({ch.Unit})";
            yAxis.Label.ForeColor = color;
            yAxis.TickLabelStyle.ForeColor = color;
        }

        PlotDaq.Plot.ShowLegend(Alignment.UpperRight);
        PlotDaq.Plot.Axes.AutoScale();
        double xMax = Math.Max(WindowSpanSec, currentTimeSec);
        PlotDaq.Plot.Axes.SetLimitsX(xMax - WindowSpanSec, xMax);
        PlotDaq.Refresh();
    }

    private static void RefreshPlot(ScottPlot.WPF.WpfPlot plot, double xMin, double xMax)
    {
        plot.Plot.Axes.AutoScale();
        plot.Plot.Axes.SetLimitsX(xMin, xMax);
        plot.Refresh();
    }

    private void OnChartCleared()
    {
        _xs.Clear();
        _rpm.Clear();
        _targetRpm.Clear();
        _zwout.Clear();
        _iscDuty.Clear();
        _loadRl.Clear();
        _o2Volt.Clear();
        _o2Fr.Clear();

        PlotRpm.Refresh();
        PlotIgnition.Refresh();
        PlotAir.Refresh();
        PlotO2.Refresh();
    }

    private void OnBatchOpClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string op) return;

        if (!double.TryParse(BatchOperandBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double operand))
        {
            MessageBox.Show("請輸入有效的數字。", "批次運算", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (op == "/" && Math.Abs(operand) < 1e-12)
        {
            MessageBox.Show("除數不可為 0。", "批次運算", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 先結束任何正在編輯中的單一儲存格
        ParamDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ParamDataGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (ParamDataGrid.SelectedCells.Count == 0)
        {
            MessageBox.Show("請先在表格中拖曳或按住 Shift 圈選要修改的儲存格範圍。", "批次運算", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int modifiedCount = 0;
        var visited = new HashSet<(DataRow Row, int Col)>();

        foreach (DataGridCellInfo cellInfo in ParamDataGrid.SelectedCells)
        {
            if (cellInfo.Item is not DataRowView rowView || cellInfo.Column == null)
                continue;

            int colIdx = cellInfo.Column.DisplayIndex;
            if (colIdx <= 0 || colIdx >= rowView.Row.Table.Columns.Count)
                continue; // 略過第 0 欄唯讀 Y 軸座標

            if (!visited.Add((rowView.Row, colIdx)))
                continue;

            double current = rowView.Row[colIdx] is double d
                ? d
                : (double.TryParse(rowView.Row[colIdx]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 0.0);

            double next = op switch
            {
                "=" => operand,
                "+" => current + operand,
                "-" => current - operand,
                "*" => current * operand,
                "/" => current / operand,
                _ => current
            };

            rowView.Row[colIdx] = Math.Round(next, 6);
            modifiedCount++;
        }

        if (modifiedCount > 0)
        {
            // 自動套用至 ICalibrationTarget，模擬器即時生效
            _vm.ApplySelectedParameterCommand.Execute(null);
            _vm.StatusMessage = $"已對選取的 {modifiedCount} 格執行 [{op} {operand:G6}] 並即時寫入目標";
        }
    }

    private void OnParamDataGridPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
        {
            if (e.Key == System.Windows.Input.Key.C)
            {
                CopySelectedCellsToClipboard();
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.V)
            {
                PasteClipboardToSelectedCells();
                e.Handled = true;
            }
        }
    }

    private void OnCopyCellsClick(object sender, RoutedEventArgs e) => CopySelectedCellsToClipboard();
    private void OnPasteCellsClick(object sender, RoutedEventArgs e) => PasteClipboardToSelectedCells();

    private void CopySelectedCellsToClipboard()
    {
        ParamDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ParamDataGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (ParamDataGrid.SelectedCells.Count == 0 || ParamDataGrid.ItemsSource is not DataView dv || dv.Table == null)
            return;

        var coords = new List<(int RowIdx, int ColIdx, object? Val)>();
        foreach (DataGridCellInfo cell in ParamDataGrid.SelectedCells)
        {
            if (cell.Item is not DataRowView rv || cell.Column == null) continue;
            int colIdx = cell.Column.DisplayIndex;
            if (colIdx <= 0 || colIdx >= rv.Row.Table.Columns.Count) continue; // 略過第 0 欄 Y 軸座標

            int rowIdx = dv.Table.Rows.IndexOf(rv.Row);
            if (rowIdx >= 0)
                coords.Add((rowIdx, colIdx, rv.Row[colIdx]));
        }

        if (coords.Count == 0) return;

        int minR = coords.Min(c => c.RowIdx);
        int maxR = coords.Max(c => c.RowIdx);
        int minC = coords.Min(c => c.ColIdx);
        int maxC = coords.Max(c => c.ColIdx);

        var lookup = coords
            .GroupBy(c => (c.RowIdx, c.ColIdx))
            .ToDictionary(g => g.Key, g => g.First().Val);

        var sb = new System.Text.StringBuilder();
        for (int r = minR; r <= maxR; r++)
        {
            for (int c = minC; c <= maxC; c++)
            {
                if (c > minC) sb.Append('\t');
                if (lookup.TryGetValue((r, c), out var val) && val != null)
                {
                    if (val is double d)
                        sb.Append(d.ToString("G9", CultureInfo.InvariantCulture));
                    else
                        sb.Append(val);
                }
            }
            if (r < maxR) sb.AppendLine();
        }

        Clipboard.SetText(sb.ToString());
        _vm.StatusMessage = $"已複製 {maxR - minR + 1}×{maxC - minC + 1} 區塊至剪貼簿 (可直接貼入 Excel / INCA)";
    }

    private void PasteClipboardToSelectedCells()
    {
        if (!Clipboard.ContainsText() || ParamDataGrid.ItemsSource is not DataView dv || dv.Table == null)
            return;

        ParamDataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        ParamDataGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (ParamDataGrid.SelectedCells.Count == 0)
        {
            MessageBox.Show("請先點選要貼上的左上角起始儲存格。", "貼上數值", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 找出目前選取範圍的最左上角作為貼上起點
        int startRow = int.MaxValue;
        int startCol = int.MaxValue;
        foreach (DataGridCellInfo cell in ParamDataGrid.SelectedCells)
        {
            if (cell.Item is not DataRowView rv || cell.Column == null) continue;
            int colIdx = cell.Column.DisplayIndex;
            if (colIdx <= 0) continue;

            int rowIdx = dv.Table.Rows.IndexOf(rv.Row);
            if (rowIdx >= 0 && (rowIdx < startRow || (rowIdx == startRow && colIdx < startCol)))
            {
                startRow = rowIdx;
                startCol = colIdx;
            }
        }

        if (startRow == int.MaxValue || startCol == int.MaxValue) return;

        string rawText = Clipboard.GetText().Replace("\r\n", "\n").TrimEnd('\n');
        string[] lines = rawText.Split('\n');

        int updatedCount = 0;
        int maxRows = dv.Table.Rows.Count;
        int maxCols = dv.Table.Columns.Count;

        for (int rOffset = 0; rOffset < lines.Length; rOffset++)
        {
            int targetRow = startRow + rOffset;
            if (targetRow >= maxRows) break;

            string[] tokens = lines[rOffset].Split('\t');
            for (int cOffset = 0; cOffset < tokens.Length; cOffset++)
            {
                int targetCol = startCol + cOffset;
                if (targetCol >= maxCols) break;

                string cellStr = tokens[cOffset].Trim();
                if (double.TryParse(cellStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                {
                    dv.Table.Rows[targetRow][targetCol] = Math.Round(num, 6);
                    updatedCount++;
                }
            }
        }

        if (updatedCount > 0)
        {
            _vm.ApplySelectedParameterCommand.Execute(null);
            _vm.StatusMessage = $"已貼上並更新 {updatedCount} 格數值至目標";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.ChartPointReceived -= OnChartPointReceived;
        _vm.ChartCleared -= OnChartCleared;
        _vm.Dispose();
        base.OnClosed(e);
    }
}

public sealed class CellDirtyToBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush DirtyBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 245, 157)); // 柔和黃底 (#FFF59D)

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4 ||
            values[0] is not DataRowView rowView ||
            values[1] is not DataGridColumn col ||
            values[2] is not MainViewModel vm)
            return DependencyProperty.UnsetValue;

        if (string.IsNullOrEmpty(vm.SelectedParameterName))
            return DependencyProperty.UnsetValue;

        var meta = vm.CalibrationMetaLookup(vm.SelectedParameterName);
        if (meta == null) return DependencyProperty.UnsetValue;

        int rowIdx = rowView.Row.Table.Rows.IndexOf(rowView.Row);
        bool isDirty = vm.DiffService.IsTableCellModified(meta, rowIdx, col.DisplayIndex);
        return isDirty ? DirtyBrush : DependencyProperty.UnsetValue;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
