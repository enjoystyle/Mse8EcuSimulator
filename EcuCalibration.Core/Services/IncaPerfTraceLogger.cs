using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Mse8EcuSimulator.Services;

/// <summary>
/// 非同步效能探針紀錄器：將每次 INCA 輪詢耗時與 GC 次數背景寫入專案根目錄 inca_perf_trace.csv，絕不阻塞 UI 執行緒。
/// </summary>
public static class IncaPerfTraceLogger
{
    private static readonly Channel<string> Queue = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private static readonly string TraceFilePath = ResolveTraceFilePath();
    private static int _started;
    private static Task? _writerTask;

    private static string ResolveTraceFilePath()
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "IncaTuningSuite.sln")) ||
                    File.Exists(Path.Combine(dir.FullName, "Mse8EcuSimulator.csproj")))
                    return Path.Combine(dir.FullName, "inca_perf_trace.csv");
                dir = dir.Parent;
            }
        }
        catch { }
        return Path.Combine(AppContext.BaseDirectory, "inca_perf_trace.csv");
    }

    public static void Enqueue(int activeSignalCount, long comReadMs, long uiDispatchMs, long totalLoopMs)
    {
        EnsureStarted();
        string line = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{activeSignalCount},{comReadMs},{uiDispatchMs},{totalLoopMs},{GC.CollectionCount(0)},{GC.CollectionCount(2)}");
        Queue.Writer.TryWrite(line);
    }

    public static void ResetForDiagnosticRun()
    {
        try
        {
            if (File.Exists(TraceFilePath))
                File.WriteAllText(TraceFilePath, "Timestamp,ActiveSignalCount,ComReadMs,UiDispatchMs,TotalLoopMs,GcGen0,GcGen2" + Environment.NewLine, System.Text.Encoding.UTF8);
        }
        catch { }
    }

    public static async Task FlushAndStopAsync()
    {
        Queue.Writer.TryComplete();
        if (_writerTask != null)
            await Task.WhenAny(_writerTask, Task.Delay(2000));
    }

    private static void EnsureStarted()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            return;

        _writerTask = Task.Run(async () =>
        {
            try
            {
                bool needHeader = !File.Exists(TraceFilePath) || new FileInfo(TraceFilePath).Length == 0;
                await using var fs = new FileStream(TraceFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                await using var sw = new StreamWriter(fs, System.Text.Encoding.UTF8) { AutoFlush = true };
                if (needHeader)
                {
                    await sw.WriteLineAsync("Timestamp,ActiveSignalCount,ComReadMs,UiDispatchMs,TotalLoopMs,GcGen0,GcGen2");
                }

                await foreach (string line in Queue.Reader.ReadAllAsync())
                {
                    await sw.WriteLineAsync(line);
                }
            }
            catch (Exception ex)
            {
                try { Console.Error.WriteLine($"[IncaPerfTraceLogger] Error: {ex}"); } catch { }
            }
        });
    }
}
