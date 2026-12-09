using System;
using System.Windows;
using Mse8EcuSimulator.ViewModels;

namespace Mse8EcuSimulator;

public partial class MainWindow : Window
{
    private readonly SimulatorViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new SimulatorViewModel();
        DataContext = _vm;
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
    }
}
