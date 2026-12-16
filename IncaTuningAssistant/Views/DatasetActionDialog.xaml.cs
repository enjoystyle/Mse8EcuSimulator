using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.Views;

public partial class DatasetActionDialog : Window
{
    public sealed record DatasetListItem(string DisplayName, IncaComTarget.IncaDatasetEntry Entry);

    private readonly bool _isSaveAsMode;
    private readonly List<DatasetListItem> _allItems = new();
    private bool _confirmed;

    public string NewDatasetName => (NewDatasetNameBox.Text ?? string.Empty).Trim();
    public bool SwitchToWpAfterSave => SwitchAfterSaveCheck.IsChecked == true;
    public bool TargetAsWorkingPage => WpRadio.IsChecked == true;
    public IncaComTarget.IncaDatasetEntry? SelectedDataset => (DatasetListBox.SelectedItem as DatasetListItem)?.Entry;

    public DatasetActionDialog(string currentWpName)
    {
        InitializeComponent();
        _isSaveAsMode = true;
        Title = "💾 另存新 Dataset";
        Height = 230;
        Width = 480;
        SaveAsPanel.Visibility = Visibility.Visible;
        SaveAsHeaderText.Text = string.IsNullOrWhiteSpace(currentWpName)
            ? "另存目前 Working Dataset 為新 Dataset："
            : $"目前 WP：{currentWpName} → 另存為新 Dataset：";
        string baseName = string.IsNullOrWhiteSpace(currentWpName) ? "Dataset" : currentWpName;
        NewDatasetNameBox.Text = $"{baseName}_{DateTime.Now:yyyyMMdd_HHmmss}";
        NewDatasetNameBox.SelectAll();
        NewDatasetNameBox.Focus();
    }

    public DatasetActionDialog(string projectName, List<IncaComTarget.IncaDatasetEntry> datasets, string? currentWpName)
    {
        InitializeComponent();
        _isSaveAsMode = false;
        Title = $"🔀 切換開啟 Dataset — {projectName}";
        SwitchPanel.Visibility = Visibility.Visible;

        var dummyProj = new IncaComTarget.IncaProjectEntry(projectName, string.Empty, string.Empty, datasets);
        _allItems = datasets
            .Select(d =>
            {
                string disp = IncaLauncherDialog.FormatDatasetDisplayName(dummyProj, d);
                return new DatasetListItem(disp, d);
            })
            .OrderBy(x => x.DisplayName.Contains('\\') ? 0 : 1)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ApplyFilter();
        if (!string.IsNullOrWhiteSpace(currentWpName))
        {
            var cur = _allItems.FirstOrDefault(x =>
                string.Equals(x.Entry.Name, currentWpName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.DisplayName, currentWpName, StringComparison.OrdinalIgnoreCase));
            if (cur != null)
            {
                DatasetListBox.SelectedItem = cur;
                DatasetListBox.ScrollIntoView(cur);
            }
        }
    }

    private void OnPageModeChanged(object sender, RoutedEventArgs e)
    {
        if (DatasetListBox != null)
            DatasetListBox.IsEnabled = WpRadio.IsChecked == true;
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        string q = (FilterBox.Text ?? string.Empty).Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allItems
            : _allItems.Where(x => x.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                   x.Entry.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        DatasetListBox.ItemsSource = filtered;
        if (filtered.Count > 0 && DatasetListBox.SelectedItem == null)
            DatasetListBox.SelectedIndex = 0;
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_isSaveAsMode && SelectedDataset != null)
            OnConfirmClick(sender, e);
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_confirmed)
            return;
        if (_isSaveAsMode)
        {
            if (string.IsNullOrWhiteSpace(NewDatasetName))
            {
                MessageBox.Show("請輸入新的 Dataset 名稱。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        else if (TargetAsWorkingPage && SelectedDataset == null)
        {
            MessageBox.Show("請選擇要切換的 Dataset。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _confirmed = true;
        DialogResult = true;
        Close();
    }
}
