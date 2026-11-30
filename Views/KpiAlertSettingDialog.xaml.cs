using System.Globalization;
using System.Windows;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator.Views;

public partial class KpiAlertSettingDialog : Window
{
    private readonly KpiSlotViewModel _slot;

    public KpiAlertSettingDialog(KpiSlotViewModel slot)
    {
        InitializeComponent();
        _slot = slot;
        TxtHeader.Text = slot.Title;

        TxtHighAlarm.Text = slot.HighAlarmLimit?.ToString("G6", CultureInfo.InvariantCulture) ?? "";
        TxtHighWarn.Text = slot.HighWarnLimit?.ToString("G6", CultureInfo.InvariantCulture) ?? "";
        TxtLowWarn.Text = slot.LowWarnLimit?.ToString("G6", CultureInfo.InvariantCulture) ?? "";
        TxtLowAlarm.Text = slot.LowAlarmLimit?.ToString("G6", CultureInfo.InvariantCulture) ?? "";

        CmbHighAlarm.SelectedValue = slot.HighAlarmColorTag;
        CmbHighWarn.SelectedValue = slot.HighWarnColorTag;
        CmbLowWarn.SelectedValue = slot.LowWarnColorTag;
        CmbLowAlarm.SelectedValue = slot.LowAlarmColorTag;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        TxtHighAlarm.Text = "";
        TxtHighWarn.Text = "";
        TxtLowWarn.Text = "";
        TxtLowAlarm.Text = "";
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (!TryParseNullable(TxtHighAlarm.Text, out double? hiAlarm) ||
            !TryParseNullable(TxtHighWarn.Text, out double? hiWarn) ||
            !TryParseNullable(TxtLowWarn.Text, out double? loWarn) ||
            !TryParseNullable(TxtLowAlarm.Text, out double? loAlarm))
        {
            MessageBox.Show("請輸入有效數字（留空代表停用該項）。", "格式錯誤", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _slot.HighAlarmLimit = hiAlarm;
        _slot.HighWarnLimit = hiWarn;
        _slot.LowWarnLimit = loWarn;
        _slot.LowAlarmLimit = loAlarm;

        if (CmbHighAlarm.SelectedValue is string c1) _slot.HighAlarmColorTag = c1;
        if (CmbHighWarn.SelectedValue is string c2) _slot.HighWarnColorTag = c2;
        if (CmbLowWarn.SelectedValue is string c3) _slot.LowWarnColorTag = c3;
        if (CmbLowAlarm.SelectedValue is string c4) _slot.LowAlarmColorTag = c4;

        _slot.Refresh();
        DialogResult = true;
    }

    private static bool TryParseNullable(string text, out double? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
        {
            result = v;
            return true;
        }
        return false;
    }
}
