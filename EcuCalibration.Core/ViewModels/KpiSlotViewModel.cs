using System;
using System.Collections;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Mse8EcuSimulator.Helpers;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.ViewModels;

public sealed partial class KpiSlotViewModel : ObservableObject
{
    public const string NoneChannelId = "__NONE__";
    private static readonly Brush DefaultTextBrush = CreateFrozenBrush(Color.FromRgb(15, 23, 42));
    private static readonly Brush DisabledBgBrush = CreateFrozenBrush(Color.FromRgb(241, 245, 249));
    private static readonly Brush DisabledTextBrush = CreateFrozenBrush(Color.FromRgb(100, 116, 139));
    private static readonly Brush FlagActiveGreenBg = CreateFrozenBrush(Color.FromRgb(0xDC, 0xFC, 0xE7));
    private static readonly Brush FlagActiveGreenFg = CreateFrozenBrush(Color.FromRgb(0x16, 0x65, 0x34));
    private static readonly Brush FlagActiveOrangeBg = CreateFrozenBrush(Color.FromRgb(0xFF, 0xED, 0xD5));
    private static readonly Brush FlagActiveOrangeFg = CreateFrozenBrush(Color.FromRgb(0x9A, 0x34, 0x12));

    public bool EnableFlagTint { get; set; } = true;

    private readonly Func<string, DaqChannelItem?> _channelLookup;

    [ObservableProperty] private string _selectedChannelName;
    [ObservableProperty] private string _selectedDisplayLabel = "（不使用）";
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _title = "-";
    [ObservableProperty] private string _valueText = "-";
    [ObservableProperty] private string _valueNumberText = "-";
    [ObservableProperty] private string _unitText = string.Empty;
    [ObservableProperty] private string _subInfoText = "Min: - | Max: -";
    [ObservableProperty] private string _accentColor = "#1565C0";
    [ObservableProperty] private bool _isSlotDisabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDecimalAuto))]
    [NotifyPropertyChangedFor(nameof(IsDecimal0))]
    [NotifyPropertyChangedFor(nameof(IsDecimal1))]
    [NotifyPropertyChangedFor(nameof(IsDecimal2))]
    [NotifyPropertyChangedFor(nameof(IsDecimal3))]
    [NotifyPropertyChangedFor(nameof(IsDecimal4))]
    private int? _decimalPlacesOverride;

    public bool IsDecimalAuto => !DecimalPlacesOverride.HasValue;
    public bool IsDecimal0 => DecimalPlacesOverride == 0;
    public bool IsDecimal1 => DecimalPlacesOverride == 1;
    public bool IsDecimal2 => DecimalPlacesOverride == 2;
    public bool IsDecimal3 => DecimalPlacesOverride == 3;
    public bool IsDecimal4 => DecimalPlacesOverride == 4;

    partial void OnDecimalPlacesOverrideChanged(int? value) => Refresh();

    // 4 段警示數值與獨立配色 (BgHex|TextHex)
    [ObservableProperty] private double? _highAlarmLimit;
    [ObservableProperty] private string _highAlarmColorTag = "#FEE2E2|#B91C1C"; // 紅

    [ObservableProperty] private double? _highWarnLimit;
    [ObservableProperty] private string _highWarnColorTag = "#FEF3C7|#B45309";  // 橘黃

    [ObservableProperty] private double? _lowWarnLimit;
    [ObservableProperty] private string _lowWarnColorTag = "#DBEAFE|#1D4ED8";   // 藍

    [ObservableProperty] private double? _lowAlarmLimit;
    [ObservableProperty] private string _lowAlarmColorTag = "#F3E8FF|#6D28D9";  // 紫

    [ObservableProperty] private Brush _cardBackground = Brushes.White;
    [ObservableProperty] private Brush _valueForeground = DefaultTextBrush;

    private IList _allOptions = Array.Empty<DaqChannelItem>();
    [ObservableProperty] private ICollectionView _availableOptionsView = null!;

    public KpiSlotViewModel(string defaultChannelName, string accentColor, IList sharedOptions, Func<string, DaqChannelItem?> channelLookup)
    {
        _selectedChannelName = defaultChannelName;
        _accentColor = accentColor;
        _channelLookup = channelLookup;
        SetOptionsFast(sharedOptions);
        Refresh();
    }

    private int _matchCount;
    private bool _isSyncingText;
    private bool _isSelectingItem;
    public bool SuspendFilterRefresh { get; set; }

    public void ResetFilterAfterDropDownClosed()
    {
        if (!string.IsNullOrEmpty(SearchText))
        {
            _isSyncingText = true;
            SearchText = string.Empty;
            _isSyncingText = false;
        }
        _matchCount = 0;
        AvailableOptionsView.Refresh();
    }

    public void SetOptionsFast(IList sharedList)
    {
        _allOptions = sharedList;
        _matchCount = 0;
        AvailableOptionsView = new ListCollectionView(sharedList)
        {
            Filter = FilterOption
        };
        UpdateSelectedDisplayLabel(SelectedChannelName);
    }

    public void RefreshFilter()
    {
        _matchCount = 0;
        AvailableOptionsView.Refresh();
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_isSyncingText || _isSelectingItem) return;
        _matchCount = 0;
        AvailableOptionsView.Refresh();
    }

    private bool FilterOption(object obj)
    {
        if (obj is not DaqChannelItem item) return false;
        if (item.Name == NoneChannelId)
        {
            _matchCount = 0;
            return true;
        }

        // 永遠保留目前選中項目，避免因顯示上限而被過濾掉導致 SelectedValue 遺失
        if (!string.IsNullOrEmpty(SelectedChannelName) &&
            string.Equals(item.Name, SelectedChannelName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string q = SearchText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q))
            return ++_matchCount <= 150;

        // 1. 只比對純變數代號 (item.Name)，不被 [A2L] / [ECU] 前綴與英文長說明干擾
        bool matched = WildcardMatcher.IsMatch(item.Name, q);

        // 2. 僅當使用者輸入中文或非純英數符號時，才額外搜尋中文說明
        if (!matched && q.Any(c => c > 127))
        {
            matched = !string.IsNullOrEmpty(item.Description) &&
                      item.Description.Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        if (!matched)
            return false;

        return ++_matchCount <= 300;
    }

    private void UpdateSelectedDisplayLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == NoneChannelId)
        {
            SelectedDisplayLabel = "（不使用）";
            return;
        }

        DaqChannelItem? matched = _channelLookup(value);
        if (matched == null)
        {
            foreach (object? obj in _allOptions)
            {
                if (obj is DaqChannelItem item && string.Equals(item.Name, value, StringComparison.OrdinalIgnoreCase))
                {
                    matched = item;
                    break;
                }
            }
        }

        SelectedDisplayLabel = matched?.FullDisplayLabel ?? value;
    }

    partial void OnSelectedChannelNameChanged(string value)
    {
        // 避免 ComboBox 選取同步空窗期將 null 誤蓋回 (不使用)
        if (value == null)
            return;

        UpdateSelectedDisplayLabel(value);
        Refresh();
    }

    public void ApplySelectionSafe(string? channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName))
            return;

        _isSelectingItem = true;
        try
        {
            SelectedChannelName = channelName;
        }
        finally
        {
            _isSelectingItem = false;
        }
    }

    public readonly record struct KpiSlotState(
        string SelectedChannelName,
        string AccentColor,
        double? HighAlarmLimit,
        string HighAlarmColorTag,
        double? HighWarnLimit,
        string HighWarnColorTag,
        double? LowWarnLimit,
        string LowWarnColorTag,
        double? LowAlarmLimit,
        string LowAlarmColorTag,
        int? DecimalPlacesOverride = null);

    public KpiSlotState CaptureState() => new(
        SelectedChannelName,
        AccentColor,
        HighAlarmLimit,
        HighAlarmColorTag,
        HighWarnLimit,
        HighWarnColorTag,
        LowWarnLimit,
        LowWarnColorTag,
        LowAlarmLimit,
        LowAlarmColorTag,
        DecimalPlacesOverride);

    public void ApplyState(KpiSlotState state)
    {
        _isSelectingItem = true;
        _isSyncingText = true;
        SuspendFilterRefresh = true;
        try
        {
            SelectedChannelName = state.SelectedChannelName;
            AccentColor = state.AccentColor;
            HighAlarmLimit = state.HighAlarmLimit;
            HighAlarmColorTag = state.HighAlarmColorTag;
            HighWarnLimit = state.HighWarnLimit;
            HighWarnColorTag = state.HighWarnColorTag;
            LowWarnLimit = state.LowWarnLimit;
            LowWarnColorTag = state.LowWarnColorTag;
            LowAlarmLimit = state.LowAlarmLimit;
            LowAlarmColorTag = state.LowAlarmColorTag;
            DecimalPlacesOverride = state.DecimalPlacesOverride;
            SearchText = string.Empty;

            UpdateSelectedDisplayLabel(SelectedChannelName);
            RefreshFilter();
            Refresh();
        }
        finally
        {
            _isSelectingItem = false;
            _isSyncingText = false;
            SuspendFilterRefresh = false;
        }
    }

    public void SwapWith(KpiSlotViewModel other)
    {
        if (other == null || ReferenceEquals(this, other))
            return;

        KpiSlotState myState = CaptureState();
        ApplyState(other.CaptureState());
        other.ApplyState(myState);
    }

    public void Refresh()
    {
        if (string.IsNullOrWhiteSpace(SelectedChannelName) || SelectedChannelName == NoneChannelId)
        {
            IsSlotDisabled = true;
            Title = "（不使用）";
            ValueText = "—";
            ValueNumberText = "—";
            UnitText = string.Empty;
            SubInfoText = "已停用";
            CardBackground = DisabledBgBrush;
            ValueForeground = DisabledTextBrush;
            return;
        }

        IsSlotDisabled = false;
        var ch = _channelLookup(SelectedChannelName);
        if (ch == null)
        {
            Title = SelectedChannelName;
            ValueText = "-";
            ValueNumberText = "-";
            UnitText = string.Empty;
            SubInfoText = "未找到此變數";
            CardBackground = Brushes.White;
            ValueForeground = DefaultTextBrush;
            return;
        }

        double val = ch.CurrentValue;
        Title = $"{ch.Description} ({ch.Name})";
        bool hasUnit = !string.IsNullOrWhiteSpace(ch.Unit) && ch.Unit.Trim() != "-";
        string unitStr = hasUnit ? ch.Unit.Trim() : string.Empty;
        int decimals = ResolveDecimalPlaces(ch);
        string numText = val.ToString($"F{decimals}", System.Globalization.CultureInfo.InvariantCulture);
        ValueNumberText = numText;
        UnitText = unitStr;
        ValueText = hasUnit ? $"{numText} {unitStr}" : numText;
        SubInfoText = $"Min:{ch.MinText} Max:{ch.MaxText}";

        // 判斷優先順序：超出上限 -> 超出下限 -> 注意上限 -> 注意下限
        string? activeColorTag = null;
        if (HighAlarmLimit.HasValue && val > HighAlarmLimit.Value)
            activeColorTag = HighAlarmColorTag;
        else if (LowAlarmLimit.HasValue && val < LowAlarmLimit.Value)
            activeColorTag = LowAlarmColorTag;
        else if (HighWarnLimit.HasValue && val > HighWarnLimit.Value)
            activeColorTag = HighWarnColorTag;
        else if (LowWarnLimit.HasValue && val < LowWarnLimit.Value)
            activeColorTag = LowWarnColorTag;

        if (!string.IsNullOrEmpty(activeColorTag))
        {
            ApplyColorTag(activeColorTag);
        }
        else if (EnableFlagTint && IsFlagChannel(ch) && Math.Abs(val) >= 0.5)
        {
            if (IsWarningTypeFlag(ch))
            {
                CardBackground = FlagActiveOrangeBg;
                ValueForeground = FlagActiveOrangeFg;
            }
            else
            {
                CardBackground = FlagActiveGreenBg;
                ValueForeground = FlagActiveGreenFg;
            }
        }
        else
        {
            CardBackground = Brushes.White;
            ValueForeground = DefaultTextBrush;
        }
    }

    private int ResolveDecimalPlaces(DaqChannelItem ch)
    {
        if (DecimalPlacesOverride.HasValue)
            return Math.Clamp(DecimalPlacesOverride.Value, 0, 4);

        if (ch.DefaultDecimalPlaces.HasValue)
            return Math.Clamp(ch.DefaultDecimalPlaces.Value, 0, 4);

        if (IsFlagChannel(ch))
            return 0;

        string unit = (ch.Unit ?? string.Empty).Trim();
        if (string.Equals(unit, "step", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "steps", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "cnt", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "count", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "idx", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "enum", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "gear", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return 2;
    }

    private static bool IsFlagChannel(DaqChannelItem ch)
    {
        string unit = (ch.Unit ?? string.Empty).Trim();
        if (unit.Contains("0/1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "bool", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "boolean", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "flag", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "bit", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "0..1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unit, "0~1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string desc = ch.Description ?? string.Empty;
        if (desc.Contains("[0/1]", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("(0/1)", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return (ch.Name ?? string.Empty).StartsWith("B_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWarningTypeFlag(DaqChannelItem ch)
    {
        string name = ch.Name ?? string.Empty;
        return name.StartsWith("B_sa", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("fuelcut", StringComparison.OrdinalIgnoreCase) ||
               (ch.Description ?? string.Empty).Contains("斷油", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyColorTag(string tag)
    {
        var parts = tag.Split('|');
        if (parts.Length == 2)
        {
            CardBackground = ParseBrush(parts[0], Color.FromRgb(254, 226, 226));
            ValueForeground = ParseBrush(parts[1], Color.FromRgb(185, 28, 28));
        }
    }

    private static Brush CreateFrozenBrush(Color c)
    {
        var br = new SolidColorBrush(c);
        br.Freeze();
        return br;
    }

    private static Brush ParseBrush(string hex, Color fallback)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
                return CreateFrozenBrush(c);
        }
        catch { }
        return CreateFrozenBrush(fallback);
    }
}
