using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        Loaded += OnMainWindowLoaded;
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnMainWindowLoaded;
        if (App.AutoDiagSeconds > 0)
        {
            try
            {
                await _vm.RunAutoDiagnosticAsync(App.AutoDiagSeconds);
            }
            finally
            {
                Close();
                Application.Current?.Shutdown(0);
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
    }
}

public sealed class CellDirtyToBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush CompletedGreenBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(134, 239, 172)); // 亮綠 (#86EFAC)
    private static readonly System.Windows.Media.Brush ActiveYellowBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 224, 71));  // 亮黃 (#FDE047)
    private static readonly System.Windows.Media.Brush DirtyYellowBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(254, 249, 195)); // 淡黃 (#FEF9C3)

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
        int colIdx = col.DisplayIndex - 1;

        if (colIdx >= 0)
        {
            var calState = vm.AutoCalibrator.GetCellState(meta.Name, rowIdx, colIdx);
            if (calState == CellCalState.Completed) return CompletedGreenBrush;
            if (calState is CellCalState.Stabilizing or CellCalState.Adjusting) return ActiveYellowBrush;
        }

        bool isDirty = vm.DiffService.IsTableCellModified(meta, rowIdx, col.DisplayIndex);
        return isDirty ? DirtyYellowBrush : DependencyProperty.UnsetValue;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 專門給「自動基礎油量標定」內嵌 MAP 表格使用的四色狀態高亮轉換器：
/// 亮綠 (#86EFAC) = 已達標 | 亮黃 (#FDE047) = 穩態計時/修正中 | 淺藍 (#BAE6FD) = 目前工況游標 | 白 = 尚未調整
/// </summary>
public sealed class AutoFuelCellBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush CompletedGreenBrush = CreateFrozenBrush(134, 239, 172); // #86EFAC
    private static readonly System.Windows.Media.Brush ActiveYellowBrush = CreateFrozenBrush(253, 224, 71);    // #FDE047
    private static readonly System.Windows.Media.Brush CursorBlueBrush = CreateFrozenBrush(186, 230, 253);     // #BAE6FD

    private static System.Windows.Media.Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3 ||
            values[0] is not DataGridCell cell ||
            values[1] is not MainViewModel vm)
        {
            return DependencyProperty.UnsetValue;
        }

        if (cell.DataContext is not DataRowView rowView || cell.Column is not DataGridColumn col)
            return DependencyProperty.UnsetValue;

        int rowIdx = rowView.Row.Table.Rows.IndexOf(rowView.Row);
        int colIdx = col.DisplayIndex - 1;
        if (colIdx < 0) return DependencyProperty.UnsetValue;

        string mapName = vm.AutoFuelTargetMapName.Trim();
        var calState = vm.AutoCalibrator.GetCellState(mapName, rowIdx, colIdx);
        if (calState == CellCalState.Completed) return CompletedGreenBrush;
        if (calState is CellCalState.Stabilizing or CellCalState.Adjusting) return ActiveYellowBrush;

        var cursor = vm.AutoCalibrator.CurrentCursorCell;
        if (cursor.Row == rowIdx && cursor.Col == colIdx)
            return CursorBlueBrush;

        return DependencyProperty.UnsetValue;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal static class GridEditHelper
{
    public static void ApplyColumnCaption(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (sender is DataGrid dg &&
            dg.ItemsSource is DataView dv &&
            dv.Table?.Columns[e.PropertyName] is DataColumn col &&
            !string.IsNullOrEmpty(col.Caption))
        {
            e.Column.Header = col.Caption;
        }
    }

    public static void ApplyBatchOperation(MainViewModel vm, DataGrid grid, string operandText, string op)
    {
        if (!double.TryParse(operandText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double operand))
        {
            MessageBox.Show("請輸入有效的數字。", "批次運算", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (op == "/" && Math.Abs(operand) < 1e-12)
        {
            MessageBox.Show("除數不可為 0。", "批次運算", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);

        if (grid.SelectedCells.Count == 0)
        {
            MessageBox.Show("請先在表格中拖曳或按住 Shift 圈選要修改的儲存格範圍。", "批次運算", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int modifiedCount = 0;
        var visited = new HashSet<(DataRow Row, int Col)>();

        foreach (DataGridCellInfo cellInfo in grid.SelectedCells)
        {
            if (cellInfo.Item is not DataRowView rowView || cellInfo.Column == null)
                continue;

            int colIdx = cellInfo.Column.DisplayIndex;
            if (colIdx <= 0 || colIdx >= rowView.Row.Table.Columns.Count)
                continue;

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
            vm.ApplySelectedParameterCommand.Execute(null);
            vm.StatusMessage = $"已對選取的 {modifiedCount} 格執行 [{op} {operand:G6}] 並即時寫入目標";
        }
    }

    public static void HandlePreviewKeyDown(MainViewModel vm, DataGrid grid, System.Windows.Input.KeyEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
        {
            if (e.Key == System.Windows.Input.Key.C)
            {
                CopySelectedCells(vm, grid);
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.V)
            {
                PasteToSelectedCells(vm, grid);
                e.Handled = true;
            }
        }
    }

    public static void CopySelectedCells(MainViewModel vm, DataGrid grid)
    {
        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);

        if (grid.SelectedCells.Count == 0 || grid.ItemsSource is not DataView dv || dv.Table == null)
            return;

        var coords = new List<(int RowIdx, int ColIdx, object? Val)>();
        foreach (DataGridCellInfo cell in grid.SelectedCells)
        {
            if (cell.Item is not DataRowView rv || cell.Column == null) continue;
            int colIdx = cell.Column.DisplayIndex;
            if (colIdx <= 0 || colIdx >= rv.Row.Table.Columns.Count) continue;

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

        var sb = new StringBuilder();
        sb.Append(dv.Table.Columns[0].Caption);
        for (int c = minC; c <= maxC; c++)
        {
            sb.Append('\t');
            sb.Append(dv.Table.Columns[c].Caption);
        }
        sb.AppendLine();

        for (int r = minR; r <= maxR; r++)
        {
            sb.Append(dv.Table.Rows[r][0]);
            for (int c = minC; c <= maxC; c++)
            {
                sb.Append('\t');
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
        vm.StatusMessage = $"已連同 X/Y 座標軸複製 {maxR - minR + 1}×{maxC - minC + 1} 區塊至剪貼簿 (可直接貼入 Excel / INCA)";
    }

    public static void PasteToSelectedCells(MainViewModel vm, DataGrid grid)
    {
        if (!Clipboard.ContainsText() || grid.ItemsSource is not DataView dv || dv.Table == null)
            return;

        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);

        if (grid.SelectedCells.Count == 0)
        {
            MessageBox.Show("請先點選要貼上的左上角起始儲存格。", "貼上數值", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int startRow = int.MaxValue;
        int startCol = int.MaxValue;
        foreach (DataGridCellInfo cell in grid.SelectedCells)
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

        int updatedCount = 0;
        int maxRows = dv.Table.Rows.Count;
        int maxCols = dv.Table.Columns.Count;

        for (int rOffset = lineStartIdx; rOffset < lines.Length; rOffset++)
        {
            int targetRow = startRow + (rOffset - lineStartIdx);
            if (targetRow >= maxRows) break;

            string[] tokens = lines[rOffset].Split('\t');
            for (int cOffset = colStartIdx; cOffset < tokens.Length; cOffset++)
            {
                int targetCol = startCol + (cOffset - colStartIdx);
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
            vm.ApplySelectedParameterCommand.Execute(null);
            vm.StatusMessage = $"已貼上並更新 {updatedCount} 格數值至目標";
        }
    }
}
