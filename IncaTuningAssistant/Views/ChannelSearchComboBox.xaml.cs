using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Mse8EcuSimulator.Helpers;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator.Views;

/// <summary>
/// 輕量可複用變數搜尋下拉元件（共用意圖與上方監控格一致）：
/// - 共用單一唯讀 AllChannels 集合，不於 DataTemplate 內各自拷貝數千筆 List
/// - 支援不分大小寫子字串與 * 萬用字元（*nmot*、B_*、tmot）
/// - 120ms 輸入防抖、最多顯示 100 筆並保留目前選取項目、啟用 VirtualizingStackPanel Recycling
/// - 展開／關閉不會清空或誤改既有 SelectedChannelName，也不發出任何 COM 查詢
/// </summary>
public partial class ChannelSearchComboBox : UserControl
{
    private const int MaxDisplayedItems = 100;
    private readonly DispatcherTimer _debounceTimer;
    private bool _isSelecting;

    public static readonly DependencyProperty AllChannelsProperty =
        DependencyProperty.Register(
            nameof(AllChannels),
            typeof(IEnumerable),
            typeof(ChannelSearchComboBox),
            new PropertyMetadata(null, OnChannelSourceChanged));

    public static readonly DependencyProperty SelectedChannelNameProperty =
        DependencyProperty.Register(
            nameof(SelectedChannelName),
            typeof(string),
            typeof(ChannelSearchComboBox),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnSelectedChannelNameChanged));

    public IEnumerable? AllChannels
    {
        get => (IEnumerable?)GetValue(AllChannelsProperty);
        set => SetValue(AllChannelsProperty, value);
    }

    public string SelectedChannelName
    {
        get => (string)GetValue(SelectedChannelNameProperty);
        set => SetValue(SelectedChannelNameProperty, value);
    }

    public ChannelSearchComboBox()
    {
        InitializeComponent();
        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _debounceTimer.Tick += OnDebounceTimerTick;
        IsEnabledChanged += (_, _) => DropdownToggle.IsEnabled = IsEnabled;
        Unloaded += (_, _) => _debounceTimer.Stop();
    }

    private static void OnChannelSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ChannelSearchComboBox ctrl)
            ctrl.UpdateSelectedDisplayLabel();
    }

    private static void OnSelectedChannelNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ChannelSearchComboBox ctrl && !ctrl._isSelecting)
            ctrl.UpdateSelectedDisplayLabel();
    }

    private void UpdateSelectedDisplayLabel()
    {
        string current = (SelectedChannelName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(current) || current == KpiSlotViewModel.NoneChannelId)
        {
            SelectedLabelText.Text = "（未選擇）";
            ToolTip = null;
            return;
        }

        DaqChannelItem? matched = FindChannelByName(current);
        string label = matched != null
            ? (string.IsNullOrWhiteSpace(matched.Unit) || matched.Unit == "-"
                ? matched.Name
                : $"{matched.Name} ({matched.Unit})")
            : current;
        SelectedLabelText.Text = label;
        ToolTip = matched?.FullDisplayLabel ?? current;
    }

    private DaqChannelItem? FindChannelByName(string name)
    {
        if (AllChannels == null || string.IsNullOrWhiteSpace(name))
            return null;

        foreach (object? obj in AllChannels)
        {
            if (obj is DaqChannelItem item &&
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }
        return null;
    }

    private void OnDropdownToggleClick(object sender, RoutedEventArgs e)
    {
        SearchPopup.IsOpen = !SearchPopup.IsOpen;
        DropdownToggle.IsChecked = SearchPopup.IsOpen;
    }

    private void OnPopupOpened(object? sender, EventArgs e)
    {
        DropdownToggle.IsChecked = true;
        _debounceTimer.Stop();
        SearchBox.Text = string.Empty;
        ApplyFilter(string.Empty);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchBox.Focus();
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }), DispatcherPriority.Input);
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        DropdownToggle.IsChecked = false;
        ResultsListBox.ItemsSource = null;
    }

    private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!SearchPopup.IsOpen) return;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void OnDebounceTimerTick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        ApplyFilter(SearchBox.Text);
    }

    private void ApplyFilter(string? rawQuery)
    {
        var source = AllChannels;
        if (source == null)
        {
            ResultsListBox.ItemsSource = null;
            TruncateHintText.Visibility = Visibility.Collapsed;
            return;
        }

        string q = (rawQuery ?? string.Empty).Trim();
        bool hasWildcard = q.Contains('*');
        bool hasNonAscii = q.Any(c => c > 127);
        string currentName = (SelectedChannelName ?? string.Empty).Trim();

        var results = new List<DaqChannelItem>(MaxDisplayedItems + 1);
        DaqChannelItem? currentItem = null;
        bool truncated = false;

        foreach (object? obj in source)
        {
            if (obj is not DaqChannelItem item) continue;
            if (item.Name == KpiSlotViewModel.NoneChannelId) continue;

            if (!string.IsNullOrEmpty(currentName) &&
                string.Equals(item.Name, currentName, StringComparison.OrdinalIgnoreCase))
            {
                currentItem = item;
                continue;
            }

            bool matched;
            if (string.IsNullOrEmpty(q))
            {
                matched = true;
            }
            else if (hasWildcard)
            {
                matched = WildcardMatcher.IsMatch(item.Name, q) ||
                          (hasNonAscii && !string.IsNullOrEmpty(item.Description) && WildcardMatcher.IsMatch(item.Description, q));
            }
            else
            {
                matched = item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                          (hasNonAscii && !string.IsNullOrEmpty(item.Description) && item.Description.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            if (!matched) continue;

            if (results.Count < MaxDisplayedItems)
            {
                results.Add(item);
            }
            else
            {
                truncated = true;
                if (currentItem != null || string.IsNullOrEmpty(currentName))
                    break;
            }
        }

        if (currentItem != null)
            results.Insert(0, currentItem);

        ResultsListBox.ItemsSource = results;
        TruncateHintText.Text = truncated
            ? $"僅顯示前 {MaxDisplayedItems} 筆，請輸入關鍵字或 * 縮小範圍"
            : string.Empty;
        TruncateHintText.Visibility = truncated ? Visibility.Visible : Visibility.Collapsed;

        if (currentItem != null)
            ResultsListBox.SelectedItem = currentItem;
        else if (results.Count > 0)
            ResultsListBox.SelectedIndex = 0;
    }

    private void CommitSelection(DaqChannelItem? item)
    {
        if (item == null || item.Name == KpiSlotViewModel.NoneChannelId)
            return;

        _isSelecting = true;
        try
        {
            SelectedChannelName = item.Name;
            UpdateSelectedDisplayLabel();
        }
        finally
        {
            _isSelecting = false;
        }
        SearchPopup.IsOpen = false;
        DropdownToggle.Focus();
    }

    private void OnResultsListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ResultsListBox.SelectedItem is DaqChannelItem item)
            CommitSelection(item);
    }

    private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
        {
            ResultsListBox.Focus();
            if (ResultsListBox.Items.Count > 0 && ResultsListBox.SelectedIndex < 0)
                ResultsListBox.SelectedIndex = 0;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (ResultsListBox.SelectedItem is DaqChannelItem item)
                CommitSelection(item);
            else if (ResultsListBox.Items.Count > 0 && ResultsListBox.Items[0] is DaqChannelItem first)
                CommitSelection(first);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchPopup.IsOpen = false;
            DropdownToggle.Focus();
            e.Handled = true;
        }
    }

    private void OnResultsListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitSelection(ResultsListBox.SelectedItem as DaqChannelItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchPopup.IsOpen = false;
            DropdownToggle.Focus();
            e.Handled = true;
        }
    }
}
