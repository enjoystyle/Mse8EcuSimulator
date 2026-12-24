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
/// - 開啟誤差熱區且檢視模式為「建議修正 %」時，顯示低飽和度漸層（±10% 達最深：淡藍 ↔ 白 ↔ 淡紅）；
/// - 開啟誤差熱區且檢視模式為「套用後預估數值」時，維持白底；
/// - 否則維持既有淡紫 (#E9D5FF = 飽和平推) / 淡藍 (#DBEAFE = 實測求解區)。
/// </summary>
public sealed class SteadyPreviewCellBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush SaturatedClampBrush = CreateFrozenBrush(233, 213, 255); // #E9D5FF
    private static readonly System.Windows.Media.Brush SolvedDataBrush = CreateFrozenBrush(219, 234, 254);     // #DBEAFE
    private static readonly System.Windows.Media.Brush[] BlueHeatmapBrushes = CreateGradientTable(191, 219, 254); // #FFFFFF -> #BFDBFE
    private static readonly System.Windows.Media.Brush[] RedHeatmapBrushes = CreateGradientTable(254, 202, 202);  // #FFFFFF -> #FECACA

    private static System.Windows.Media.Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static System.Windows.Media.Brush[] CreateGradientTable(byte targetR, byte targetG, byte targetB)
    {
        const int steps = 10;
        var arr = new System.Windows.Media.Brush[steps];
        for (int i = 0; i < steps; i++)
        {
            double t = (i + 1) / (double)steps;
            byte r = (byte)Math.Round(255 + (targetR - 255) * t);
            byte g = (byte)Math.Round(255 + (targetG - 255) * t);
            byte b = (byte)Math.Round(255 + (targetB - 255) * t);
            arr[i] = CreateFrozenBrush(r, g, b);
        }
        return arr;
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

        if (vm.EnableMapErrorHeatmap)
        {
            if (vm.SteadyMapPreviewModeIndex == (int)SteadyMapPreviewMode.SuggestedDeltaPct)
            {
                double deltaPct = vm.SteadyCalibrator.GetCellSuggestedDeltaPct(rowIdx, colIdx);
                if (Math.Abs(deltaPct) < 1e-4)
                    return DependencyProperty.UnsetValue;

                double t = Math.Clamp(Math.Abs(deltaPct) / 10.0, 0.0, 1.0);
                int step = Math.Clamp((int)Math.Ceiling(t * 10.0) - 1, 0, 9);
                return deltaPct < 0 ? BlueHeatmapBrushes[step] : RedHeatmapBrushes[step];
            }

            if (vm.SteadyMapPreviewModeIndex == (int)SteadyMapPreviewMode.PredictedNewValue)
                return DependencyProperty.UnsetValue;
        }

        if (vm.SteadyCalibrator.IsCellSaturatedClamped(rowIdx, colIdx))
            return SaturatedClampBrush;

        if (vm.SteadyCalibrator.GetCellAccumulatedWeight(rowIdx, colIdx) > 0.01)
            return SolvedDataBrush;

        return DependencyProperty.UnsetValue;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 「定速多點標定」2D MAP 預覽表格即時追蹤外框色彩轉換器（僅改變 BorderBrush，不覆蓋底色）。
/// </summary>
public sealed class SteadyPreviewCellBorderBrushConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly System.Windows.Media.Brush DefaultBorderBrush = CreateFrozenBrush(0xE2, 0xE8, 0xF0);
    private static readonly System.Windows.Media.Brush TrackingBorderBrush = CreateFrozenBrush(0xEA, 0x58, 0x0C); // #EA580C

    private static System.Windows.Media.Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 3 &&
            values[0] is DataGridCell cell &&
            values[1] is CalibrationEditorViewModelBase vm &&
            vm.IsSteadyLiveTrackingVisible &&
            cell.DataContext is DataRowView rowView &&
            cell.Column is DataGridColumn col)
        {
            int rowIdx = rowView.Row.Table.Rows.IndexOf(rowView.Row);
            int colIdx = col.DisplayIndex - 1;
            if (colIdx >= 0 && rowIdx == vm.SteadyLiveHitRow && colIdx == vm.SteadyLiveHitCol)
                return TrackingBorderBrush;
        }
        return DefaultBorderBrush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 「定速多點標定」2D MAP 預覽表格即時追蹤外框粗細轉換器（僅改變 BorderThickness，不覆蓋底色）。
/// </summary>
public sealed class SteadyPreviewCellBorderThicknessConverter : System.Windows.Data.IMultiValueConverter
{
    private static readonly Thickness DefaultThickness = new(0, 0, 1, 1);
    private static readonly Thickness TrackingThickness = new(2.5);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 3 &&
            values[0] is DataGridCell cell &&
            values[1] is CalibrationEditorViewModelBase vm &&
            vm.IsSteadyLiveTrackingVisible &&
            cell.DataContext is DataRowView rowView &&
            cell.Column is DataGridColumn col)
        {
            int rowIdx = rowView.Row.Table.Rows.IndexOf(rowView.Row);
            int colIdx = col.DisplayIndex - 1;
            if (colIdx >= 0 && rowIdx == vm.SteadyLiveHitRow && colIdx == vm.SteadyLiveHitCol)
                return TrackingThickness;
        }
        return DefaultThickness;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
