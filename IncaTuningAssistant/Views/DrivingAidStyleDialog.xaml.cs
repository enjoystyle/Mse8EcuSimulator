using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mse8EcuSimulator.Services;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator.Views;

public partial class DrivingAidStyleDialog : Window
{
    private readonly WorkstationViewModel _vm;
    private bool _suppressPreview;

    public DrivingAidStyleDialog(WorkstationViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        LoadFromSettings(_vm.RideStyle);
    }

    private void LoadFromSettings(DrivingAidStyleSettings s)
    {
        _suppressPreview = true;
        try
        {
            TxtPanelBgColor.Text = s.PanelBgColor;
            TxtGridColor.Text = s.GridColor;
            TxtGridWidth.Text = s.GridWidth.ToString("F1", CultureInfo.InvariantCulture);
            TxtTargetColor.Text = s.TargetColor;
            TxtTargetWidth.Text = s.TargetWidth.ToString("F1", CultureInfo.InvariantCulture);
            TxtToleranceColor.Text = s.ToleranceColor;
            TxtToleranceWidth.Text = s.ToleranceWidth.ToString("F1", CultureInfo.InvariantCulture);
            TxtTrailInColor.Text = s.TrailInColor;
            TxtTrailInWidth.Text = s.TrailInWidth.ToString("F1", CultureInfo.InvariantCulture);
            TxtBaselineColor.Text = s.BaselineColor;
            TxtBaselineWidth.Text = s.BaselineWidth.ToString("F1", CultureInfo.InvariantCulture);
            TxtOverviewFillColor.Text = s.OverviewFillColor;
            TxtOverviewWindowColor.Text = s.OverviewWindowColor;

            ChkPriorityPoll.IsChecked = s.PriorityPollEnabled;
            SelectComboByTag(CmbPollInterval, s.PriorityPollIntervalMs.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(CmbFilterMode, ((int)s.SpeedFilterMode).ToString(CultureInfo.InvariantCulture));
            TxtSmaWindow.Text = s.SmaWindow.ToString(CultureInfo.InvariantCulture);
            TxtEmaAlpha.Text = s.EmaAlpha.ToString("F2", CultureInfo.InvariantCulture);
            ChkApplyFilterToStats.IsChecked = s.ApplyFilterToStats;
        }
        finally
        {
            _suppressPreview = false;
        }

        UpdateAllColorPreviews();
        UpdateSignalControlStates();
    }

    private static void SelectComboByTag(ComboBox cmb, string tag)
    {
        for (int i = 0; i < cmb.Items.Count; i++)
        {
            if (cmb.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                cmb.SelectedIndex = i;
                return;
            }
        }
        cmb.SelectedIndex = 0;
    }

    private static int ReadComboTagInt(ComboBox cmb, int fallback)
    {
        if (cmb.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return v;
        return fallback;
    }

    private static double ParseWidth(string? text, double fallback)
    {
        if (double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) && v > 0)
            return Math.Round(Math.Clamp(v, 0.5, 6.0), 1);
        return fallback;
    }

    private static int ParseInt(string? text, int min, int max, int fallback)
    {
        if (int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return Math.Clamp(v, min, max);
        return fallback;
    }

    private static double ParseAlpha(string? text, double fallback)
    {
        if (double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v))
            return Math.Round(Math.Clamp(v, 0.10, 1.00), 2);
        return fallback;
    }

    private void ApplyToViewModel()
    {
        var s = new DrivingAidStyleSettings
        {
            PanelBgColor = TxtPanelBgColor.Text,
            GridColor = TxtGridColor.Text,
            GridWidth = ParseWidth(TxtGridWidth.Text, DrivingAidStyleSettings.DefaultGridWidth),
            TargetColor = TxtTargetColor.Text,
            TargetWidth = ParseWidth(TxtTargetWidth.Text, DrivingAidStyleSettings.DefaultTargetWidth),
            ToleranceColor = TxtToleranceColor.Text,
            ToleranceWidth = ParseWidth(TxtToleranceWidth.Text, DrivingAidStyleSettings.DefaultToleranceWidth),
            TrailInColor = TxtTrailInColor.Text,
            TrailInWidth = ParseWidth(TxtTrailInWidth.Text, DrivingAidStyleSettings.DefaultTrailInWidth),
            BaselineColor = TxtBaselineColor.Text,
            BaselineWidth = ParseWidth(TxtBaselineWidth.Text, DrivingAidStyleSettings.DefaultBaselineWidth),
            OverviewFillColor = TxtOverviewFillColor.Text,
            OverviewWindowColor = TxtOverviewWindowColor.Text,
            PriorityPollEnabled = ChkPriorityPoll.IsChecked == true,
            PriorityPollIntervalMs = ReadComboTagInt(CmbPollInterval, 0),
            SpeedFilterMode = (SpeedFilterMode)ReadComboTagInt(CmbFilterMode, 0),
            SmaWindow = ParseInt(TxtSmaWindow.Text, 2, 10, 4),
            EmaAlpha = ParseAlpha(TxtEmaAlpha.Text, 0.50),
            ApplyFilterToStats = ChkApplyFilterToStats.IsChecked == true
        };
        s.Normalize();

        _vm.RideStyle.CopyFrom(s);
        _vm.NotifyRideStyleChanged();
        _vm.MarkLayoutDirty();
    }

    private void UpdateAllColorPreviews()
    {
        SetPreview(PreviewPanelBg, TxtPanelBgColor.Text, Color.FromRgb(0x11, 0x1B, 0x2E));
        SetPreview(PreviewGrid, TxtGridColor.Text, Color.FromArgb(0x55, 0x64, 0x74, 0x8B));
        SetPreview(PreviewTarget, TxtTargetColor.Text, Colors.White);
        SetPreview(PreviewTolerance, TxtToleranceColor.Text, Color.FromRgb(0xEF, 0x44, 0x44));
        SetPreview(PreviewTrailIn, TxtTrailInColor.Text, Color.FromRgb(0x38, 0xBD, 0xF8));
        SetPreview(PreviewBaseline, TxtBaselineColor.Text, Color.FromRgb(0xFA, 0xCC, 0x15));
        SetPreview(PreviewOverviewFill, TxtOverviewFillColor.Text, Color.FromArgb(0x66, 0x22, 0xC5, 0x5E));
        SetPreview(PreviewOverviewWindow, TxtOverviewWindowColor.Text, Color.FromRgb(0x38, 0xBD, 0xF8));
    }

    private static void SetPreview(Border border, string? text, Color fallback)
    {
        Color c = HoribaDrivingAidControl.ParseColor(text, fallback);
        border.Background = new SolidColorBrush(c);
    }

    private void UpdateSignalControlStates()
    {
        CmbPollInterval.IsEnabled = ChkPriorityPoll.IsChecked == true;
        int mode = ReadComboTagInt(CmbFilterMode, 0);
        PanelSma.IsEnabled = mode == (int)SpeedFilterMode.Sma;
        PanelEma.IsEnabled = mode == (int)SpeedFilterMode.Ema;
        ChkApplyFilterToStats.IsEnabled = mode != (int)SpeedFilterMode.Off;
    }

    private void OnColorTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPreview) return;
        UpdateAllColorPreviews();
    }

    private void OnSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        int sep = tag.IndexOf(':');
        if (sep <= 0) return;
        string key = tag[..sep];
        string hex = tag[(sep + 1)..];

        switch (key)
        {
            case "PanelBg": TxtPanelBgColor.Text = hex; break;
            case "Grid": TxtGridColor.Text = hex; break;
            case "Target": TxtTargetColor.Text = hex; break;
            case "Tolerance": TxtToleranceColor.Text = hex; break;
            case "TrailIn": TxtTrailInColor.Text = hex; break;
            case "Baseline": TxtBaselineColor.Text = hex; break;
            case "OverviewFill": TxtOverviewFillColor.Text = hex; break;
            case "OverviewWindow": TxtOverviewWindowColor.Text = hex; break;
        }
    }

    private void OnSignalOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressPreview) return;
        UpdateSignalControlStates();
    }

    private void OnFilterModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPreview) return;
        UpdateSignalControlStates();
    }

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        var defaults = new DrivingAidStyleSettings();
        LoadFromSettings(defaults);
    }

    private void OnApplyClick(object sender, RoutedEventArgs e) => ApplyToViewModel();

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ApplyToViewModel();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
