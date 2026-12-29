using System;
using System.Data;
using System.Linq;
using System.Windows;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.Views;

public partial class RouteColumnMappingDialog : Window
{
    public int SelectedTimeColumnIndex { get; private set; } = -1;
    public int SelectedSpeedColumnIndex { get; private set; } = -1;
    public string SelectedTimeColumnName { get; private set; } = string.Empty;
    public string SelectedSpeedColumnName { get; private set; } = string.Empty;

    private readonly string[] _headers;

    public RouteColumnMappingDialog(
        RouteFileInspection inspection,
        string? rememberedTimeCol,
        string? rememberedSpeedCol)
    {
        InitializeComponent();
        _headers = inspection.Headers;

        FileInfoText.Text = $"檔案：{System.IO.Path.GetFileName(inspection.FilePath)}（偵測到 {inspection.ColumnCount} 欄，預覽前 {inspection.PreviewRows.Count} 列）";

        var displayLabels = _headers.Select((h, i) => $"[{i + 1}] {h}").ToList();
        TimeColumnCombo.ItemsSource = displayLabels;
        SpeedColumnCombo.ItemsSource = displayLabels;

        int timeIdx = FindBestColumnIndex(
            _headers,
            rememberedTimeCol,
            new[] { "time", "sec", "時間", "zeit", "t_s" },
            fallbackIndex: 0);

        int speedIdx = FindBestColumnIndex(
            _headers,
            rememberedSpeedCol,
            new[] { "target", "ref", "demand", "目標", "標準", "soll", "set", "speed" },
            fallbackIndex: Math.Min(1, _headers.Length - 1));

        if (speedIdx == timeIdx && _headers.Length > 1)
            speedIdx = timeIdx == 0 ? 1 : 0;

        TimeColumnCombo.SelectedIndex = timeIdx;
        SpeedColumnCombo.SelectedIndex = speedIdx;

        BuildPreviewTable(inspection);
    }

    private static int FindBestColumnIndex(string[] headers, string? rememberedName, string[] keywords, int fallbackIndex)
    {
        if (!string.IsNullOrWhiteSpace(rememberedName))
        {
            for (int i = 0; i < headers.Length; i++)
            {
                if (string.Equals(headers[i], rememberedName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        foreach (string kw in keywords)
        {
            for (int i = 0; i < headers.Length; i++)
            {
                if (headers[i].Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        return Math.Clamp(fallbackIndex, 0, Math.Max(0, headers.Length - 1));
    }

    private void BuildPreviewTable(RouteFileInspection inspection)
    {
        var dt = new DataTable();
        for (int c = 0; c < inspection.ColumnCount; c++)
        {
            string header = c < inspection.Headers.Length ? inspection.Headers[c] : $"Col{c + 1}";
            dt.Columns.Add(new DataColumn($"C{c}", typeof(string)) { Caption = $"[{c + 1}] {header}" });
        }

        foreach (var rowTokens in inspection.PreviewRows)
        {
            var row = dt.NewRow();
            for (int c = 0; c < inspection.ColumnCount; c++)
                row[c] = c < rowTokens.Length ? rowTokens[c] : string.Empty;
            dt.Rows.Add(row);
        }

        PreviewGrid.AutoGeneratingColumn += (_, e) =>
        {
            if (dt.Columns.Contains(e.PropertyName))
                e.Column.Header = dt.Columns[e.PropertyName]?.Caption ?? e.PropertyName;
        };
        PreviewGrid.ItemsSource = dt.DefaultView;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (TimeColumnCombo.SelectedIndex < 0 || SpeedColumnCombo.SelectedIndex < 0)
        {
            MessageBox.Show(this, "請選擇時間欄與目標車速欄。", "欄位對應", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (TimeColumnCombo.SelectedIndex == SpeedColumnCombo.SelectedIndex)
        {
            MessageBox.Show(this, "時間欄與目標車速欄不可相同。", "欄位對應", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SelectedTimeColumnIndex = TimeColumnCombo.SelectedIndex;
        SelectedSpeedColumnIndex = SpeedColumnCombo.SelectedIndex;
        SelectedTimeColumnName = _headers[SelectedTimeColumnIndex];
        SelectedSpeedColumnName = _headers[SelectedSpeedColumnIndex];
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
