using System;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.ViewModels;

public sealed partial class KpiSlotViewModel : ObservableObject
{
    public const string NoneChannelId = "__NONE__";
    private static readonly Brush DefaultTextBrush = CreateFrozenBrush(Color.FromRgb(15, 23, 42));
    private static readonly Brush DisabledBgBrush = CreateFrozenBrush(Color.FromRgb(241, 245, 249));
    private static readonly Brush DisabledTextBrush = CreateFrozenBrush(Color.FromRgb(100, 116, 139));

    private readonly Func<string, DaqChannelItem?> _channelLookup;

    [ObservableProperty] private string _selectedChannelName;
    [ObservableProperty] private string _title = "-";
    [ObservableProperty] private string _valueText = "-";
    [ObservableProperty] private string _subInfoText = "Min: - | Max: -";
    [ObservableProperty] private string _accentColor = "#1565C0";
    [ObservableProperty] private bool _isSlotDisabled;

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

    public KpiSlotViewModel(string defaultChannelName, string accentColor, Func<string, DaqChannelItem?> channelLookup)
    {
        _selectedChannelName = defaultChannelName;
        _accentColor = accentColor;
        _channelLookup = channelLookup;
        Refresh();
    }

    partial void OnSelectedChannelNameChanged(string value) => Refresh();

    public void Refresh()
    {
        if (string.IsNullOrWhiteSpace(SelectedChannelName) || SelectedChannelName == NoneChannelId)
        {
            IsSlotDisabled = true;
            Title = "（不使用）";
            ValueText = "—";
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
            SubInfoText = "未找到此變數";
            CardBackground = Brushes.White;
            ValueForeground = DefaultTextBrush;
            return;
        }

        double val = ch.CurrentValue;
        Title = $"{ch.Description} ({ch.Name})";
        ValueText = $"{val:G5} {ch.Unit}";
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
        else
        {
            CardBackground = Brushes.White;
            ValueForeground = DefaultTextBrush;
        }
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
