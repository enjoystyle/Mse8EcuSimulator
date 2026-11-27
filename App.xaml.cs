using System;
using System.Windows;

namespace Mse8EcuSimulator;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (s, e) =>
        {
            MessageBox.Show(e.Exception.ToString(), "啟動/UI 例外", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            MessageBox.Show(e.ExceptionObject?.ToString() ?? "未知錯誤", "嚴重例外", MessageBoxButton.OK, MessageBoxImage.Error);
        };
    }
}