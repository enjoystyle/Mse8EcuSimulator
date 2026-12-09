using System;
using System.IO;
using System.Windows;

namespace Mse8EcuSimulator;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (s, e) =>
        {
            LogStartupError("DispatcherUnhandledException", e.Exception);
            MessageBox.Show(e.Exception.ToString(), "啟動/UI 例外", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            LogStartupError("UnhandledException", e.ExceptionObject as Exception);
            MessageBox.Show(e.ExceptionObject?.ToString() ?? "未知錯誤", "嚴重例外", MessageBoxButton.OK, MessageBoxImage.Error);
        };
    }

    private static void LogStartupError(string kind, Exception? ex)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "startup_error.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {kind}: {ex}\r\n");
        }
        catch { }
    }
}
