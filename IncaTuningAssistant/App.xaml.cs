using System;
using System.IO;
using System.Windows;

namespace Mse8EcuSimulator;

public partial class App : Application
{
    public static int AutoDiagSeconds { get; private set; }
    public static string? VerifyMapQuery { get; private set; }

    public App()
    {
        DispatcherUnhandledException += (s, e) =>
        {
            LogStartupError("DispatcherUnhandledException", e.Exception);
            if (AutoDiagSeconds <= 0)
                MessageBox.Show(e.Exception.ToString(), "啟動/UI 例外", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
            if (AutoDiagSeconds > 0)
                Shutdown(1);
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            LogStartupError("UnhandledException", e.ExceptionObject as Exception);
            if (AutoDiagSeconds <= 0)
                MessageBox.Show(e.ExceptionObject?.ToString() ?? "未知錯誤", "嚴重例外", MessageBoxButton.OK, MessageBoxImage.Error);
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        Helpers.ComMessageFilter.Register();
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (string.Equals(e.Args[i], "--auto-diag", StringComparison.OrdinalIgnoreCase))
            {
                int secs = 30;
                if (i + 1 < e.Args.Length && int.TryParse(e.Args[i + 1], out int parsed) && parsed > 0)
                    secs = parsed;
                AutoDiagSeconds = secs;
                break;
            }
            if (string.Equals(e.Args[i], "--verify-map", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                VerifyMapQuery = e.Args[i + 1];
                break;
            }
        }
        base.OnStartup(e);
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
