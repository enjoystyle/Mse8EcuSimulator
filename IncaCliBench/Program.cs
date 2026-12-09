using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace IncaCliBench;

internal static class Program
{
    private const int TargetSignals = 30;
    private const int IterationsPerMode = 300;

    private static readonly string[] KnownActiveNames =
    {
        "nmot_w", "wdkba_w", "tmot", "tans", "fho_w", "fr_w", "psrgwind_w", "zwout",
        "betfr_w", "B_sa", "B_syn", "stpstebs_w", "lamsol", "rl", "rlfgdss_w", "rldkfil_w",
        "B_ll", "B_lr", "usvk1_w", "usdst_w", "tieffr_w", "rl_w", "ml_w", "miist_w",
        "stpssteps_w", "stpsstepi_w", "uwad_w", "ub_w", "v_w", "lambts_w"
    };

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== INCA 7.2.4 32-bit COM 唯讀壓測工具 (IncaCliBench) ===");

        Type? incaType = Type.GetTypeFromProgID("Inca.Inca");
        if (incaType == null)
        {
            Console.WriteLine("錯誤：找不到 Inca.Inca ProgID，請確認已安裝 32-bit INCA 7.2.4 且本工具以 x86 執行。");
            return 1;
        }

        object? incaObj = null;
        object? expObj = null;
        var cachedElements = new List<(string Name, object ComElem)>();

        try
        {
            incaObj = Activator.CreateInstance(incaType)
                ?? throw new InvalidOperationException("無法建立 Inca.Inca COM 執行個體。");
            dynamic inca = incaObj;

            expObj = inca.GetOpenedExperiment();
            if (expObj == null)
            {
                Console.WriteLine("錯誤：INCA 目前未開啟任何 Experiment，請先開啟 Experiment 並啟動量測 (F11) 後重試。");
                return 1;
            }

            dynamic exp = expObj;
            bool isMeas = false;
            try { isMeas = Convert.ToBoolean(exp.IsMeasurementRunning()); } catch { }
            Console.WriteLine($"已唯讀連線開啟中之 Experiment | IsMeasurementRunning = {isMeas}");

            if (args.Any(a => a.Equals("--probe-api", StringComparison.OrdinalIgnoreCase)))
            {
                RunApiProbe(exp);
                return 0;
            }

            var pickedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 先取得 Experiment 實際存在的變數名稱集合，避免對不存在的標籤呼叫 GetMeasureElement 導致 INCA_Monitor.log 報錯
            var availableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            object? measArrObj = null;
            try
            {
                measArrObj = exp.GetAllMeasureElements();
                if (measArrObj is Array arrAll)
                {
                    foreach (object? item in arrAll)
                    {
                        if (item == null) continue;
                        try
                        {
                            string fn = Convert.ToString(((dynamic)item).GetName()) ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(fn))
                            {
                                availableNames.Add(fn);
                                int sIdx = fn.IndexOf('\\');
                                if (sIdx > 0) availableNames.Add(fn[..sIdx].Trim());
                            }
                        }
                        catch { }
                        finally { SafeRelease(item); }
                    }
                }
            }
            catch { }
            finally { SafeRelease(measArrObj); }

            // 僅對確實存在於 Experiment 的常用變數呼叫 exp.GetMeasureElement(...)
            foreach (string cand in KnownActiveNames)
            {
                if (cachedElements.Count >= TargetSignals) break;
                if (availableNames.Count > 0 && !availableNames.Contains(cand)) continue;

                foreach (string tryName in new[] { cand, $"{cand}\\XCP:1" })
                {
                    object? elObj = null;
                    bool keep = false;
                    try
                    {
                        elObj = exp.GetMeasureElement(tryName);
                        if (elObj != null && TryProbeValue(elObj, out long probeMs) && probeMs < 50)
                        {
                            string fullName = Convert.ToString(((dynamic)elObj).GetName()) ?? tryName;
                            if (pickedNames.Add(fullName))
                            {
                                cachedElements.Add((fullName, elObj));
                                keep = true;
                            }
                            break;
                        }
                    }
                    catch { }
                    finally
                    {
                        if (!keep) SafeRelease(elObj);
                    }
                }
            }

            Console.WriteLine($"已選取並快取 {cachedElements.Count} 個有效量測元件（前 5 筆）：");
            for (int i = 0; i < Math.Min(5, cachedElements.Count); i++)
                Console.WriteLine($"  [{i + 1}] {cachedElements[i].Name}");

            if (cachedElements.Count == 0)
            {
                Console.WriteLine("無有效可讀元件（請確認 INCA 已按下 F11 START）。");
                return 1;
            }

            string outCsv = ResolveCsvOutputPath();
            var rows = new List<string>(IterationsPerMode * 2 + 1)
            {
                "Mode,Iteration,Timestamp,SignalCount,ReadMs,GcGen0,GcGen2"
            };

            Console.WriteLine("開始執行 FullSpeed (300 輪) 與 Paced20ms (300 輪) 壓測...");
            var fullSpeedMs = RunBenchmark("FullSpeed", 0, cachedElements, rows);
            var paced20Ms = RunBenchmark("Paced20ms", 20, cachedElements, rows);

            File.WriteAllLines(outCsv, rows, Encoding.UTF8);
            Console.WriteLine($"\n已輸出壓測明細至：{outCsv}");
            PrintSummary("FullSpeed (0ms 延遲)", fullSpeedMs);
            PrintSummary("Paced20ms (固定 20ms 間隔)", paced20Ms);
            return 0;
        }
        finally
        {
            foreach (var (_, comEl) in cachedElements)
                SafeRelease(comEl);
            cachedElements.Clear();
            SafeRelease(expObj);
            SafeRelease(incaObj);
        }
    }

    private static void RunApiProbe(dynamic exp)
    {
        var sw = Stopwatch.StartNew();
        object? labelsObj = null;
        var activeLabels = new List<string>();
        try
        {
            labelsObj = exp.GetAllActiveMeasureLabels();
            if (labelsObj is Array arr)
            {
                foreach (var x in arr)
                {
                    string s = Convert.ToString(x) ?? "";
                    if (!string.IsNullOrWhiteSpace(s)) activeLabels.Add(s);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetAllActiveMeasureLabels 失敗: {ex.Message}");
        }
        sw.Stop();
        Console.WriteLine($"GetAllActiveMeasureLabels: {activeLabels.Count} 個 (耗時 {sw.ElapsedMilliseconds} ms)");

        var activeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in activeLabels)
        {
            activeSet.Add(l);
            int idx = l.IndexOf('\\');
            if (idx > 0) activeSet.Add(l[..idx]);
        }

        // 檢查使用者 8x3 與常見訊號的 State / AcquisitionRate / PhysType / 讀取耗時
        string[] testNames =
        {
            "nmot_w", "wdkba_w", "tmot", "tans", "fho_w", "fr_w", "psrgwind_w", "zwout",
            "betfr_w", "B_sa", "B_syn", "stpstebs_w", "lamsol", "rl", "rlfgdss_w", "rldkfil_w",
            "B_ll", "B_lr", "usvk1_w", "usdst_w", "ml_w", "fri", "frp", "B_rladap"
        };

        var liveItems = new List<(string Name, object Item)>();
        try
        {
            foreach (var name in testNames)
            {
                bool inActive = activeSet.Contains(name);
                object? el = null;
                object? di = null;
                var tSw = Stopwatch.StartNew();
                try
                {
                    el = exp.GetMeasureElement(name);
                    if (el == null)
                    {
                        Console.WriteLine($"  {name,-14} inActive={inActive,-5} -> GetMeasureElement=null");
                        continue;
                    }
                    di = ((dynamic)el).GetValue();
                    long getValMs = tSw.ElapsedMilliseconds;
                    if (di == null)
                    {
                        Console.WriteLine($"  {name,-14} inActive={inActive,-5} -> GetValue=null ({getValMs}ms)");
                        continue;
                    }
                    string state = "";
                    string rate = "";
                    string pType = "";
                    try { state = Convert.ToString(exp.GetStateOf(di)) ?? ""; } catch { }
                    try { rate = Convert.ToString(((dynamic)di).GetCurrentAcquisitionRate()) ?? ""; } catch { }
                    try { pType = Convert.ToString(((dynamic)di).GetPhysType()) ?? ""; } catch { }
                    long metaMs = tSw.ElapsedMilliseconds;

                    if (inActive)
                    {
                        double val = double.NaN;
                        string err = "";
                        var rSw = Stopwatch.StartNew();
                        try { val = Convert.ToDouble(((dynamic)di).GetDoublePhysValue()); }
                        catch (Exception ex1)
                        {
                            try { val = Convert.ToDouble(((dynamic)di).GetImplValue()); err = $"ImplFallback({ex1.GetType().Name})"; }
                            catch (Exception ex2) { err = ex2.Message.Split('\n')[0]; }
                        }
                        rSw.Stop();
                        Console.WriteLine($"  {name,-14} active=Y state={state,-19} rate={rate,-14} pType={pType,-8} meta={metaMs}ms read={rSw.ElapsedMilliseconds}ms val={val} {err}");
                        if (string.IsNullOrEmpty(err) && rSw.ElapsedMilliseconds < 50 && liveItems.Count < 15)
                        {
                            liveItems.Add((name, di));
                            di = null; // keep for live test
                        }
                    }
                    else
                    {
                        Console.WriteLine($"  {name,-14} active=N state={state,-19} rate={rate,-14} pType={pType,-8} meta={metaMs}ms (SKIPPED read!)");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  {name,-14} inActive={inActive,-5} EX: {ex.Message.Split('\n')[0]} ({tSw.ElapsedMilliseconds}ms)");
                }
                finally
                {
                    SafeRelease(di);
                    SafeRelease(el);
                }
            }

            // 驗證快取 MeasureDataItem 是否會回傳即時變動值 (隔 1 秒讀 20 次 psrgwind_w / usvk1_w 等)
            if (liveItems.Count > 0)
            {
                Console.WriteLine($"\n驗證 {liveItems.Count} 個快取 MeasureDataItem 在 1.2 秒內的即時更新與耗時:");
                var first = new double[liveItems.Count];
                var minV = new double[liveItems.Count];
                var maxV = new double[liveItems.Count];
                for (int k = 0; k < liveItems.Count; k++) { minV[k] = double.MaxValue; maxV[k] = double.MinValue; }
                var roundMs = new List<double>();
                for (int r = 0; r < 24; r++)
                {
                    var rSw = Stopwatch.StartNew();
                    for (int k = 0; k < liveItems.Count; k++)
                    {
                        double v = Convert.ToDouble(((dynamic)liveItems[k].Item).GetDoublePhysValue());
                        if (r == 0) first[k] = v;
                        if (v < minV[k]) minV[k] = v;
                        if (v > maxV[k]) maxV[k] = v;
                    }
                    rSw.Stop();
                    roundMs.Add(rSw.Elapsed.TotalMilliseconds);
                    Thread.Sleep(50);
                }
                PrintSummary($"Cached MeasureDataItem ({liveItems.Count} sigs, 50ms paced)", roundMs);
                for (int k = 0; k < liveItems.Count; k++)
                {
                    if (Math.Abs(maxV[k] - minV[k]) > 1e-9)
                        Console.WriteLine($"  LIVE CHANGE CONFIRMED: {liveItems[k].Name} min={minV[k]} max={maxV[k]}");
                }
            }
        }
        finally
        {
            foreach (var (_, di) in liveItems) SafeRelease(di);
        }
    }

    private static bool TryProbeValue(object comEl, out long elapsedMs)
    {
        var sw = Stopwatch.StartNew();
        object? vObj = null;
        try
        {
            vObj = ((dynamic)comEl).GetValue();
            if (vObj == null) { elapsedMs = sw.ElapsedMilliseconds; return false; }
            _ = Convert.ToDouble(((dynamic)vObj).GetDoublePhysValue());
            elapsedMs = sw.ElapsedMilliseconds;
            return true;
        }
        catch
        {
            elapsedMs = sw.ElapsedMilliseconds;
            return false;
        }
        finally
        {
            SafeRelease(vObj);
        }
    }

    private static List<double> RunBenchmark(
        string modeName,
        int intervalMs,
        List<(string Name, object ComElem)> elements,
        List<string> csvRows)
    {
        var samples = new List<double>(IterationsPerMode);
        var swIter = new Stopwatch();

        for (int iter = 1; iter <= IterationsPerMode; iter++)
        {
            swIter.Restart();
            int okCount = 0;

            foreach (var (_, comEl) in elements)
            {
                object? valObj = null;
                try
                {
                    valObj = ((dynamic)comEl).GetValue();
                    if (valObj != null)
                    {
                        _ = Convert.ToDouble(((dynamic)valObj).GetDoublePhysValue());
                        okCount++;
                    }
                }
                catch { }
                finally
                {
                    SafeRelease(valObj);
                }
            }

            swIter.Stop();
            double readMs = swIter.Elapsed.TotalMilliseconds;
            samples.Add(readMs);
            csvRows.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{modeName},{iter},{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff},{okCount},{readMs:F3},{GC.CollectionCount(0)},{GC.CollectionCount(2)}"));

            if (intervalMs > 0)
            {
                int rem = intervalMs - (int)readMs;
                if (rem > 0) Thread.Sleep(rem);
            }
        }

        return samples;
    }

    private static void PrintSummary(string label, List<double> msList)
    {
        var sorted = msList.OrderBy(x => x).ToList();
        double min = sorted[0];
        double avg = sorted.Average();
        double p95 = sorted[(int)Math.Min(sorted.Count - 1, Math.Ceiling(sorted.Count * 0.95) - 1)];
        double max = sorted[^1];
        int over50 = sorted.Count(x => x > 50.0);

        Console.WriteLine($"[{label}] Min={min:F2} ms | Avg={avg:F2} ms | P95={p95:F2} ms | Max={max:F2} ms | >50ms 次數={over50}/{sorted.Count}");
    }

    private static string ResolveCsvOutputPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mse8EcuSimulator.csproj")))
                return Path.Combine(dir.FullName, "cli_bench_trace.csv");
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "cli_bench_trace.csv");
    }

    private static void SafeRelease(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }
}
