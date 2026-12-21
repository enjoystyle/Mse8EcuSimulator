using System;
using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator;

public sealed class CellDirtyToBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush CompletedGreenBrush =
        CreateFrozenBrush(134, 239, 172); // 亮綠 (#86EFAC)
    private static readonly System.Windows.Media.Brush ActiveYellowBrush =
        CreateFrozenBrush(253, 224, 71);  // 亮黃 (#FDE047)
    private static readonly System.Windows.Media.Brush DirtyYellowBrush =
        CreateFrozenBrush(254, 249, 195); // 淡黃 (#FEF9C3)

    private static System.Windows.Media.Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4 ||
            values[0] is not DataRowView rowView ||
            values[1] is not DataGridColumn col ||
            values[2] is not CalibrationEditorViewModelBase vm)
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
            values[1] is not CalibrationEditorViewModelBase vm)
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

/// <summary>
/// 專門給「定速多點標定」2D MAP 預覽表格使用的底色高亮轉換器：
/// 淡紫 (#E9D5FF) = 飽和區平推 (Clamp) | 淡藍 (#DBEAFE) = 有實測權重求解區 | 無底色 = 無資料
/// </summary>
public sealed class SteadyPreviewCellBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush SaturatedClampBrush = CreateFrozenBrush(233, 213, 255); // #E9D5FF
    private static readonly System.Windows.Media.Brush SolvedDataBrush = CreateFrozenBrush(219, 234, 254);     // #DBEAFE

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
            values[1] is not CalibrationEditorViewModelBase vm)
        {
            return DependencyProperty.UnsetValue;
        }

        if (cell.DataContext is not DataRowView rowView || cell.Column is not DataGridColumn col)
            return DependencyProperty.UnsetValue;

        int rowIdx = rowView.Row.Table.Rows.IndexOf(rowView.Row);
        int colIdx = col.DisplayIndex - 1;
        if (colIdx < 0) return DependencyProperty.UnsetValue;

        if (vm.SteadyCalibrator.IsCellSaturatedClamped(rowIdx, colIdx))
            return SaturatedClampBrush;

        if (vm.SteadyCalibrator.GetCellAccumulatedWeight(rowIdx, colIdx) > 0.01)
            return SolvedDataBrush;

        return DependencyProperty.UnsetValue;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
