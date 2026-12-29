using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mse8EcuSimulator.Helpers;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator.Views;

public partial class SamplingListEditorDialog : Window
{
    private readonly WorkstationViewModel _vm;
    private readonly List<string> _allChannelNames;
    private readonly ObservableCollection<string> _selectedVars = new();
    private bool _suppressSelectionChange;
    private string _currentListName = string.Empty;

    public SamplingListEditorDialog(WorkstationViewModel vm)
    {
        InitializeComponent();
        _vm = vm;

        _allChannelNames = _vm.KpiChannelOptions
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) && c.Name != KpiSlotViewModel.NoneChannelId)
            .Select(c => c.Name)
            .Concat(_vm.DaqChannels.Select(c => c.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        SelectedVarsList.ItemsSource = _selectedVars;
        RefreshListDropdown(_vm.SelectedSamplingListName);

        foreach (string v in _vm.CurrentSamplingVariables)
        {
            if (!string.IsNullOrWhiteSpace(v) && !_selectedVars.Contains(v, StringComparer.OrdinalIgnoreCase))
                _selectedVars.Add(v);
        }

        _currentListName = _vm.SelectedSamplingListName ?? string.Empty;
        ApplySearchFilter(string.Empty);
        UpdateCountHint();
        DialogStatusText.Text = $"清單資料夾：{SamplingListStore.ListsDirectory}";
    }

    private void RefreshListDropdown(string? selectName)
    {
        _suppressSelectionChange = true;
        try
        {
            var names = SamplingListStore.ListAvailableNames();
            ListSelectorCombo.ItemsSource = names;
            if (!string.IsNullOrWhiteSpace(selectName))
            {
                string? matched = names.FirstOrDefault(n => string.Equals(n, selectName, StringComparison.OrdinalIgnoreCase));
                ListSelectorCombo.SelectedItem = matched;
            }
            else
            {
                ListSelectorCombo.SelectedItem = null;
            }
        }
        finally
        {
            _suppressSelectionChange = false;
        }
    }

    private void ApplySearchFilter(string keyword)
    {
        string q = (keyword ?? string.Empty).Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allChannelNames.Take(200)
            : _allChannelNames.Where(n => WildcardMatcher.IsMatch(n, q)).Take(250);
        AvailableVarsList.ItemsSource = filtered.ToList();
    }

    private void UpdateCountHint()
    {
        ListCountHint.Text = $"（已選 {_selectedVars.Count} 個變數）";
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        ApplySearchFilter(SearchBox.Text);
    }

    private void AddVariable(string? name)
    {
        string clean = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(clean)) return;
        if (_selectedVars.Any(v => string.Equals(v, clean, StringComparison.OrdinalIgnoreCase)))
        {
            DialogStatusText.Text = $"變數「{clean}」已在清單中。";
            return;
        }
        _selectedVars.Add(clean);
        SelectedVarsList.SelectedItem = clean;
        SelectedVarsList.ScrollIntoView(clean);
        UpdateCountHint();
        DialogStatusText.Text = $"已加入「{clean}」。";
    }

    private void OnAvailableDoubleClick(object sender, MouseButtonEventArgs e)
    {
        AddVariable(AvailableVarsList.SelectedItem as string);
    }

    private void OnAddSelectedClick(object sender, RoutedEventArgs e)
    {
        AddVariable(AvailableVarsList.SelectedItem as string);
    }

    private void OnAddCustomTextClick(object sender, RoutedEventArgs e)
    {
        string text = (SearchBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)) return;
        AddVariable(text);
    }

    private void OnRemoveSelectedClick(object sender, RoutedEventArgs e)
    {
        if (SelectedVarsList.SelectedIndex < 0) return;
        int idx = SelectedVarsList.SelectedIndex;
        _selectedVars.RemoveAt(idx);
        if (_selectedVars.Count > 0)
            SelectedVarsList.SelectedIndex = Math.Min(idx, _selectedVars.Count - 1);
        UpdateCountHint();
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e)
    {
        int idx = SelectedVarsList.SelectedIndex;
        if (idx <= 0) return;
        _selectedVars.Move(idx, idx - 1);
        SelectedVarsList.SelectedIndex = idx - 1;
    }

    private void OnMoveDownClick(object sender, RoutedEventArgs e)
    {
        int idx = SelectedVarsList.SelectedIndex;
        if (idx < 0 || idx >= _selectedVars.Count - 1) return;
        _selectedVars.Move(idx, idx + 1);
        SelectedVarsList.SelectedIndex = idx + 1;
    }

    private void OnClearVarsClick(object sender, RoutedEventArgs e)
    {
        _selectedVars.Clear();
        UpdateCountHint();
    }

    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChange) return;
        string? name = ListSelectorCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(name)) return;

        if (SamplingListStore.TryLoad(name, out var def, out string? err) && def != null)
        {
            _selectedVars.Clear();
            foreach (string v in def.Variables)
                _selectedVars.Add(v);
            _currentListName = name;
            UpdateCountHint();
            DialogStatusText.Text = $"已載入清單「{name}」（{_selectedVars.Count} 個變數）。";
        }
        else
        {
            DialogStatusText.Text = $"⚠️ {err}";
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string targetName = (ListSelectorCombo.SelectedItem as string) ?? _currentListName;
        if (string.IsNullOrWhiteSpace(targetName))
        {
            OnSaveAsClick(sender, e);
            return;
        }

        try
        {
            string saved = SamplingListStore.Save(new SamplingListDefinition
            {
                Name = targetName,
                Variables = _selectedVars.ToList()
            });
            _currentListName = saved;
            RefreshListDropdown(saved);
            DialogStatusText.Text = $"✅ 已儲存清單「{saved}」（{_selectedVars.Count} 個變數）。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"儲存清單失敗：{ex.Message}", "儲存清單", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSaveAsClick(object sender, RoutedEventArgs e)
    {
        string defaultName = string.IsNullOrWhiteSpace(_currentListName) ? "DefaultSamplingList" : $"{_currentListName}_copy";
        string input = Microsoft.VisualBasic.Interaction.InputBox(
            "請輸入新的取值清單名稱（將儲存於 SamplingLists\\{名稱}.json）：",
            "另存取值清單",
            defaultName).Trim();
        if (string.IsNullOrWhiteSpace(input)) return;

        try
        {
            string saved = SamplingListStore.Save(new SamplingListDefinition
            {
                Name = input,
                Variables = _selectedVars.ToList()
            });
            _currentListName = saved;
            RefreshListDropdown(saved);
            DialogStatusText.Text = $"✅ 已另存清單「{saved}」（{_selectedVars.Count} 個變數）。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"另存清單失敗：{ex.Message}", "另存清單", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDeleteListClick(object sender, RoutedEventArgs e)
    {
        string? name = ListSelectorCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(name))
        {
            DialogStatusText.Text = "請先選擇要刪除的清單。";
            return;
        }

        var res = MessageBox.Show(
            this,
            $"確定要刪除取值清單「{name}」嗎？",
            "刪除取值清單",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (res != MessageBoxResult.Yes) return;

        SamplingListStore.Delete(name);
        if (string.Equals(_currentListName, name, StringComparison.OrdinalIgnoreCase))
            _currentListName = string.Empty;
        RefreshListDropdown(null);
        DialogStatusText.Text = $"已刪除清單「{name}」。";
    }

    private void OnApplyAndCloseClick(object sender, RoutedEventArgs e)
    {
        _vm.ApplyEditedSamplingList(_currentListName, _selectedVars.ToList());
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
