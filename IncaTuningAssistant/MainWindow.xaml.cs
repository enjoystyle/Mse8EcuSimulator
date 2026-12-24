using System;
using System.ComponentModel;
using System.Windows;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator;

public partial class MainWindow : Window
{
    private readonly WorkstationViewModel _vm;
    private bool _skipCloseConfirmation;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new WorkstationViewModel();
        DataContext = _vm;
        Loaded += OnMainWindowLoaded;
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnMainWindowLoaded;
        if (App.AutoDiagSeconds > 0)
        {
            try
            {
                await _vm.RunAutoDiagnosticAsync(App.AutoDiagSeconds);
            }
            finally
            {
                _skipCloseConfirmation = true;
                Close();
                Application.Current?.Shutdown(0);
            }
        }
        else if (!string.IsNullOrWhiteSpace(App.VerifyMapQuery))
        {
            try
            {
                await _vm.ConnectIncaExperimentCommand.ExecuteAsync(null);
                await System.Threading.Tasks.Task.Delay(300);
                // 模擬使用者：先載入第 1 筆 (add_mff_ast_amp)，再輸入搜尋關鍵字觸發 ListBox 清空 -> SelectedItem=null -> 再點選搜尋結果
                _vm.ParameterSearchText = App.VerifyMapQuery;
                await System.Threading.Tasks.Task.Delay(100);
                if (_vm.FilteredParameters.Count > 0)
                {
                    _vm.SelectedParameterItem = _vm.FilteredParameters[0];
                    await System.Threading.Tasks.Task.Delay(500);
                }
                Console.WriteLine($"[VerifyMap] Query='{App.VerifyMapQuery}'");
                Console.WriteLine($"[VerifyMap] SelectedParameterName='{_vm.SelectedParameterName}'");
                Console.WriteLine($"[VerifyMap] IsSelectedScalar={_vm.IsSelectedScalar}");
                Console.WriteLine($"[VerifyMap] SelectedTableView={(_vm.SelectedTableView == null ? "NULL" : $"{_vm.SelectedTableView.Count} rows x {_vm.SelectedTableView.Table?.Columns.Count} cols")}");
                Console.WriteLine($"[VerifyMap] LoadedFileName='{_vm.LoadedFileName}'");
                Console.WriteLine($"[VerifyMap] IncaPageBadge='{_vm.IncaPageBadge}' | WP='{_vm.IncaWpName}' | RP='{_vm.IncaRpName}'");
                Console.WriteLine($"[VerifyMap] StatusMessage='{_vm.StatusMessage}'");
            }
            finally
            {
                _skipCloseConfirmation = true;
                Close();
                Application.Current?.Shutdown(0);
            }
        }
    }

    private void OnToolbarDropdownButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.ContextMenu == null) return;
        btn.ContextMenu.PlacementTarget = btn;
        btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        btn.ContextMenu.DataContext = DataContext;
        btn.ContextMenu.IsOpen = true;
    }

    private void OnStatusBarClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        StatusHistoryPopup.IsOpen = !StatusHistoryPopup.IsOpen;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_skipCloseConfirmation) return;

        string activeOps = _vm.GetActiveOperationsSummaryForClosePrompt();
        string unsaved = _vm.GetUnsavedChangesSummary();
        MessageBoxResult result;
        if (!string.IsNullOrEmpty(activeOps) || !string.IsNullOrEmpty(unsaved))
        {
            var lines = new System.Collections.Generic.List<string>(3);
            if (!string.IsNullOrEmpty(activeOps))
                lines.Add($"目前正在{activeOps}中。");
            if (!string.IsNullOrEmpty(unsaved))
                lines.Add($"尚有未寫入 INCA 或未儲存的變更（{unsaved}）。");
            lines.Add("確定要關閉 INCA Tuning Assistant 嗎？（關閉本程式不會結束外部 INCA）");

            result = MessageBox.Show(
                this,
                string.Join("\n", lines),
                "確認關閉程式",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
        }
        else
        {
            result = MessageBox.Show(
                this,
                "確定要關閉 INCA Tuning Assistant 嗎？",
                "確認關閉程式",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
        }

        if (result != MessageBoxResult.Yes)
            e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
    }
}
