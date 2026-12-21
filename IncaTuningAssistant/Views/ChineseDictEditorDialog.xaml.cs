using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.Views;

public partial class ChineseDictEditorDialog : Window
{
    public sealed class DictEntryRow : INotifyPropertyChanged
    {
        private string _name = string.Empty;
        private string _description = string.Empty;

        public string Name
        {
            get => _name;
            set
            {
                if (_name == value) return;
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }

        public string Description
        {
            get => _description;
            set
            {
                if (_description == value) return;
                _description = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly List<DictEntryRow> _allRows = new();
    private readonly ObservableCollection<DictEntryRow> _filteredRows = new();
    private string? _currentDictName;
    private bool _suppressSelectionEvents;

    public ChineseDictEditorDialog()
    {
        InitializeComponent();
        EntriesGrid.ItemsSource = _filteredRows;
        ReloadDictionariesAndMode();
    }

    private void ReloadDictionariesAndMode(string? preferredDict = null)
    {
        _suppressSelectionEvents = true;
        try
        {
            var names = EcuVariableChineseDictionary.GetAvailableDictionaryNames();
            if (names.Count == 0)
            {
                string proj = EcuVariableChineseDictionary.GetCurrentProjectContext();
                string seedName = !string.IsNullOrWhiteSpace(proj) ? proj : "Default";
                EcuVariableChineseDictionary.CreateDictionary(seedName);
                names = EcuVariableChineseDictionary.GetAvailableDictionaryNames();
            }

            DictSelectorCombo.ItemsSource = names;
            string mode = EcuVariableChineseDictionary.GetActiveDictionaryMode();
            bool isAuto = string.Equals(mode, EcuVariableChineseDictionary.AutoActiveMode, StringComparison.OrdinalIgnoreCase);
            ActiveModeCombo.SelectedIndex = isAuto ? 0 : 1;

            string? target = preferredDict;
            if (string.IsNullOrWhiteSpace(target) || !names.Contains(target, StringComparer.OrdinalIgnoreCase))
            {
                if (!isAuto && names.Contains(mode, StringComparer.OrdinalIgnoreCase))
                {
                    target = names.First(n => string.Equals(n, mode, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    string proj = EcuVariableChineseDictionary.GetCurrentProjectContext();
                    target = !string.IsNullOrWhiteSpace(proj)
                        ? names.Where(n => proj.Contains(n, StringComparison.OrdinalIgnoreCase) || n.Contains(proj, StringComparison.OrdinalIgnoreCase))
                               .OrderByDescending(n => n.Length)
                               .FirstOrDefault() ?? names.FirstOrDefault()
                        : names.FirstOrDefault();
                }
            }

            if (target != null)
            {
                DictSelectorCombo.SelectedItem = names.FirstOrDefault(n => string.Equals(n, target, StringComparison.OrdinalIgnoreCase));
                LoadDictionaryEntries(target);
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void LoadDictionaryEntries(string dictName)
    {
        _currentDictName = dictName;
        _allRows.Clear();
        var snap = EcuVariableChineseDictionary.GetDictionarySnapshot(dictName);
        foreach (var kv in snap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            _allRows.Add(new DictEntryRow { Name = kv.Key, Description = kv.Value });

        ApplySearchFilter();
    }

    private void ApplySearchFilter()
    {
        string q = (SearchBox.Text ?? string.Empty).Trim();
        _filteredRows.Clear();
        IEnumerable<DictEntryRow> src = string.IsNullOrEmpty(q)
            ? _allRows
            : _allRows.Where(r =>
                r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Description.Contains(q, StringComparison.OrdinalIgnoreCase));

        foreach (var r in src)
            _filteredRows.Add(r);

        string proj = EcuVariableChineseDictionary.GetCurrentProjectContext();
        string ctxInfo = string.IsNullOrWhiteSpace(proj) ? "離線" : $"目前專案：{proj}";
        StatusInfoText.Text = $"{ctxInfo} | 字典「{_currentDictName}」共 {_allRows.Count:N0} 筆詞條（顯示 {_filteredRows.Count:N0} 筆）";
    }

    private void OnDictSelectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (DictSelectorCombo.SelectedItem is string name && !string.IsNullOrWhiteSpace(name))
        {
            SaveCurrentInMemoryToCurrentDict();
            LoadDictionaryEntries(name);
        }
    }

    private void OnActiveModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        ApplySearchFilter();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => ApplySearchFilter();

    private void OnCreateDictClick(object sender, RoutedEventArgs e)
    {
        string defaultName = EcuVariableChineseDictionary.GetCurrentProjectContext();
        string? input = PromptText("新增中文字典", "請輸入新字典名稱（建議使用 A2L / Project 名稱）：", defaultName);
        if (string.IsNullOrWhiteSpace(input)) return;

        if (!EcuVariableChineseDictionary.CreateDictionary(input))
        {
            MessageBox.Show("字典名稱無效或已存在。", "新增字典", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ReloadDictionariesAndMode(input.Trim());
    }

    private void OnRenameDictClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentDictName)) return;
        string? newName = PromptText("重新命名字典", $"將「{_currentDictName}」改名為：", _currentDictName);
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), _currentDictName, StringComparison.OrdinalIgnoreCase))
            return;

        if (!EcuVariableChineseDictionary.RenameDictionary(_currentDictName, newName))
        {
            MessageBox.Show("改名失敗，目標名稱無效或已存在。", "改名字典", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ReloadDictionariesAndMode(newName.Trim());
    }

    private void OnDeleteDictClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentDictName)) return;
        if (MessageBox.Show($"確定要刪除字典「{_currentDictName}」嗎？", "刪除字典", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        EcuVariableChineseDictionary.DeleteDictionary(_currentDictName);
        ReloadDictionariesAndMode();
    }

    private void OnAddEntryClick(object sender, RoutedEventArgs e)
    {
        var row = new DictEntryRow { Name = "NewVar", Description = "請輸入中文說明" };
        _allRows.Insert(0, row);
        ApplySearchFilter();
        EntriesGrid.SelectedItem = row;
        EntriesGrid.ScrollIntoView(row);
    }

    private void OnDeleteEntryClick(object sender, RoutedEventArgs e) => DeleteSelectedEntries();

    private void OnEntriesGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && EntriesGrid.SelectedItems.Count > 0)
        {
            if (EntriesGrid.CommitEdit(DataGridEditingUnit.Cell, true) &&
                Keyboard.FocusedElement is TextBox)
                return;

            DeleteSelectedEntries();
            e.Handled = true;
        }
    }

    private void DeleteSelectedEntries()
    {
        var selected = EntriesGrid.SelectedItems.OfType<DictEntryRow>().ToList();
        if (selected.Count == 0) return;

        foreach (var r in selected)
            _allRows.Remove(r);
        ApplySearchFilter();
    }

    private void OnImportCsvClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "從 CSV 匯入字典詞條",
            Filter = "CSV 檔案 (*.csv)|*.csv|所有檔案 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var lines = File.ReadAllLines(dlg.FileName, Encoding.UTF8);
            var existingMap = new Dictionary<string, DictEntryRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in _allRows)
            {
                if (!string.IsNullOrWhiteSpace(r.Name))
                    existingMap[r.Name.Trim()] = r;
            }

            int addedOrUpdated = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                var cols = ParseCsvLine(line);
                if (cols.Count < 2) continue;

                // 跳過標題列
                if (i == 0 && (cols[0].Contains("類型", StringComparison.Ordinal) || cols[0].Equals("Name", StringComparison.OrdinalIgnoreCase)))
                    continue;

                string varName;
                string desc;
                if (cols.Count >= 5)
                {
                    // 類型,名稱,裝置,原始說明,翻譯後說明
                    varName = cols[1].Trim();
                    desc = !string.IsNullOrWhiteSpace(cols[4]) ? cols[4].Trim() : cols[3].Trim();
                }
                else
                {
                    varName = cols[0].Trim();
                    desc = cols[1].Trim();
                }

                if (string.IsNullOrWhiteSpace(varName) || string.IsNullOrWhiteSpace(desc))
                    continue;

                if (existingMap.TryGetValue(varName, out var existing))
                {
                    existing.Description = desc;
                }
                else
                {
                    var row = new DictEntryRow { Name = varName, Description = desc };
                    _allRows.Add(row);
                    existingMap[varName] = row;
                }
                addedOrUpdated++;
            }

            ApplySearchFilter();
            MessageBox.Show($"已從 CSV 匯入 / 更新 {addedOrUpdated:N0} 筆詞條。", "CSV 匯入", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"匯入 CSV 失敗：{ex.Message}", "CSV 匯入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveCurrentInMemoryToCurrentDict()
    {
        if (string.IsNullOrWhiteSpace(_currentDictName)) return;
        EntriesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _allRows)
        {
            if (!string.IsNullOrWhiteSpace(r.Name) && !string.IsNullOrWhiteSpace(r.Description))
                dict[r.Name.Trim()] = r.Description.Trim();
        }
        EcuVariableChineseDictionary.ReplaceDictionaryAndSave(_currentDictName, dict);
    }

    private void OnSaveAndApplyClick(object sender, RoutedEventArgs e)
    {
        SaveCurrentInMemoryToCurrentDict();
        bool isSingle = (ActiveModeCombo.SelectedItem as ComboBoxItem)?.Tag as string == "__SINGLE__";
        string modeToSave = isSingle && !string.IsNullOrWhiteSpace(_currentDictName)
            ? _currentDictName
            : EcuVariableChineseDictionary.AutoActiveMode;
        EcuVariableChineseDictionary.SetActiveDictionary(modeToSave);

        DialogResult = true;
        Close();
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else
            {
                if (c == '"')
                    inQuotes = true;
                else if (c == ',')
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }
        }
        result.Add(sb.ToString());
        return result;
    }

    private string? PromptText(string title, string label, string defaultValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 420,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = System.Windows.Media.Brushes.White
        };
        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = defaultValue ?? string.Empty, Padding = new Thickness(6, 4, 6, 4) };
        tb.SelectAll();
        root.Children.Add(tb);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancelBtn = new Button { Content = "取消", IsCancel = true, Width = 80, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 8, 0) };
        var okBtn = new Button { Content = "確定", IsDefault = true, Width = 80, Padding = new Thickness(6, 4, 6, 4) };
        okBtn.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(okBtn);
        root.Children.Add(btns);
        win.Content = root;
        tb.Focus();

        return win.ShowDialog() == true ? tb.Text : null;
    }
}
