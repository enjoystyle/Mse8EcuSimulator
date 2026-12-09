using System;
using System.Windows;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator;

public partial class MainWindow : Window
{
    private readonly WorkstationViewModel _vm;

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
                Close();
                Application.Current?.Shutdown(0);
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
    }
}
