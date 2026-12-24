using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Services;

/// <summary>
/// 單一可監控 RAM 變數定義 (對應 INCA Measure 視窗勾選項目)。
/// </summary>
public sealed partial class DaqChannelItem : ObservableObject
{
    public string Name { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    [NotifyPropertyChangedFor(nameof(FullDisplayLabel))]
    private string _unit;
    public string ColorHex { get; }
    public Func<EcuState, double> Getter { get; }
    public bool IsCustomAdded { get; set; } = false;
    public int? DefaultDecimalPlaces { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayLabel))]
    [NotifyPropertyChangedFor(nameof(FullDisplayLabel))]
    private string _description;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isAvailableInA2l = true;
    [ObservableProperty] private double _currentValue;
    [ObservableProperty] private double _minValue = double.NaN;
    [ObservableProperty] private double _maxValue = double.NaN;
    [ObservableProperty] private string _linkStatus = "模擬";
    [ObservableProperty] private int _axisGroupIndex = 0; // 0=自動獨立軸, 1=左軸1, 2=右軸1, 3=左軸2, 4=右軸2
    [ObservableProperty] private string _yMinText = string.Empty; // 留空 = AutoScale
    [ObservableProperty] private string _yMaxText = string.Empty;

    public string MinText => double.IsNaN(MinValue) ? "-" : MinValue.ToString("G5");
    public string MaxText => double.IsNaN(MaxValue) ? "-" : MaxValue.ToString("G5");

    public string DeviceName { get; set; } = "ECU";
    public string DisplayLabel => $"{Name} ({Description}) [{Unit}]";
    public string FullDisplayLabel => Name == "__NONE__" ? "（不使用）" : (string.IsNullOrWhiteSpace(Unit) ? $"{Name} - {Description}" : $"{Name} - {Description} ({Unit})");

    private double _lastValidValue = double.NaN;
    private DateTime _lastValueChangedUtc = DateTime.MinValue;

    [ObservableProperty] private string _speedBadge = "-";
    [ObservableProperty] private string _speedBadgeColor = "#64748B";

    public void UpdateValueWithTiming(double newValue, long comReadMs)
    {
        var now = DateTime.UtcNow;
        bool changed = double.IsNaN(_lastValidValue) || Math.Abs(newValue - _lastValidValue) > 1e-7;

        if (changed)
        {
            if (_lastValueChangedUtc != DateTime.MinValue)
            {
                double intervalMs = (now - _lastValueChangedUtc).TotalMilliseconds;
                double hz = intervalMs > 0 ? 1000.0 / intervalMs : 0;
                SpeedBadge = $"{comReadMs}ms ({hz:F1}Hz)";
                SpeedBadgeColor = comReadMs > 80 ? "#DC2626" : "#15803D";
            }
            else
            {
                SpeedBadge = $"{comReadMs}ms";
                SpeedBadgeColor = "#15803D";
            }
            _lastValueChangedUtc = now;
            _lastValidValue = newValue;
        }
        else
        {
            double staleSec = _lastValueChangedUtc == DateTime.MinValue ? 0 : (now - _lastValueChangedUtc).TotalSeconds;
            SpeedBadge = staleSec >= 2.0 ? $"靜止 {staleSec:F0}s" : $"{comReadMs}ms";
            SpeedBadgeColor = staleSec >= 3.0 ? "#D97706" : "#64748B";
        }

        UpdateLiveSample(newValue, "✔ 線上");
    }

    public void UpdateLiveSample(double val, string status)
    {
        CurrentValue = val;
        LinkStatus = status;
        if (double.IsNaN(MinValue) || val < MinValue) MinValue = val;
        if (double.IsNaN(MaxValue) || val > MaxValue) MaxValue = val;
        OnPropertyChanged(nameof(MinText));
        OnPropertyChanged(nameof(MaxText));
    }

    public void ResetMinMax()
    {
        MinValue = double.NaN;
        MaxValue = double.NaN;
        OnPropertyChanged(nameof(MinText));
        OnPropertyChanged(nameof(MaxText));
    }

    public DaqChannelItem(
        string name, string description, string unit, string colorHex,
        Func<EcuState, double> getter, bool defaultSelected = false)
    {
        Name = name;
        Description = description;
        _unit = unit;
        ColorHex = colorHex;
        Getter = getter;
        _isSelected = defaultSelected;
    }
}

/// <summary>
/// 全域變數 DAQ 錄製器與 CSV 匯出服務。
/// </summary>
public sealed class DaqRecorderService
{
    private readonly object _lock = new();
    private readonly List<double> _timeLog = new(4096);
    private readonly Dictionary<string, List<double>> _channelLogs = new(StringComparer.OrdinalIgnoreCase);

    public List<DaqChannelItem> Channels { get; }
    public bool IsRecording { get; set; } = true;
    public int RecordedSampleCount { get { lock (_lock) return _timeLog.Count; } }

    public DaqRecorderService()
    {
        Channels = new List<DaqChannelItem>
        {
            // 轉速與傳動
            new("nmot_w", "引擎轉速", "rpm", "#1565C0", s => s.nmot_w),
            new("nsol_dyn_w", "動態目標怠速", "rpm", "#D32F2F", s => s.nsol_dyn_w),
            new("dn_llr_w", "怠速轉速偏差", "rpm", "#E91E63", s => s.dn_llr_w),
            new("VehV_v", "車速", "km/h", "#3949AB", s => s.VehV_v),
            new("CvtRatio", "CVT 減速比", "-", "#5E35B1", s => s.CvtRatio),

            // 空氣與怠速步進馬達
            new("wdkba_w", "油門開度", "%DK", "#00897B", s => s.wdkba_w),
            new("osllst_w", "ISC 步進馬達占空比", "%", "#2E7D32", s => s.osllst_w),
            new("rl_w", "引擎相對負荷", "%", "#6A1B9A", s => s.rl_w),
            new("ml_w", "總進氣質量流", "kg/h", "#00ACC1", s => s.ml_w),
            new("psxzs_w", "進氣歧管壓力", "hPa", "#546E7A", s => s.psxzs_w),

            // 扭力與點火路徑
            new("zwout", "最終輸出點火角", "deg", "#E65100", s => s.zwout),
            new("etazwist", "實際點火效率", "-", "#FB8C00", s => s.etazwist),
            new("dzw_kr", "爆震退角量", "deg", "#B71C1C", s => s.dzw_kr),
            new("dzw_iat", "高進氣溫保護退角", "deg", "#F4511E", s => s.dzw_iat),
            new("miist_w", "實際指示扭力", "%", "#0277BD", s => s.miist_w),
            new("mibas_w", "空氣路徑基礎扭力", "%", "#039BE5", s => s.mibas_w),
            new("misol_w", "快速點火目標扭力", "%", "#29B6F6", s => s.misol_w),
            new("dmllri_w", "怠速扭力積分項 I", "%", "#7CB342", s => s.dmllri_w),
            new("dmllrp_w", "怠速扭力比例項 P", "%", "#C0CA33", s => s.dmllrp_w),

            // 噴油、過渡油膜與含氧閉環
            new("tieff_w", "有效噴油脈寬", "ms", "#00695C", s => s.tieff_w),
            new("usvkl_w", "前氧感測器電壓", "V", "#AD1457", s => s.usvkl_w),
            new("lambda_ist", "實際排氣 Lambda", "-", "#880E4F", s => s.lambda_ist),
            new("fr_w", "O2 閉環總修正", "-", "#00838F", s => s.fr_w),
            new("fri", "O2 PI 積分器 (I項)", "-", "#0097A7", s => s.fri),
            new("frp", "O2 PI 比例跳階 (P項)", "-", "#26C6DA", s => s.frp),
            new("rkukg_w", "過渡油膜補償總量", "%", "#F57F17", s => s.rkukg_w),
            new("rkukk", "短時油膜補償", "%", "#FBC02D", s => s.rkukk),
            new("rkukl", "長時油膜補償", "%", "#FFB300", s => s.rkukl),
            new("fstns", "冷啟動加濃係數", "-", "#6D4C41", s => s.fstns),
            new("fwl", "暖車加濃係數", "-", "#8D6E63", s => s.fwl),

            // 溫度與狀態旗標 (0/1)
            new("EngDa_tEng", "引擎水溫 ECT", "°C", "#D81B60", s => s.EngDa_tEng),
            new("tans", "進氣溫度 IAT", "°C", "#EC407A", s => s.tans),
            new("B_ll", "怠速旗標", "0/1", "#455A64", s => s.B_ll ? 1.0 : 0.0),
            new("b_lr", "含氧閉環旗標", "0/1", "#1E88E5", s => s.b_lr ? 1.0 : 0.0),
            new("B_sa", "減速斷油旗標", "0/1", "#C62828", s => s.B_sa ? 1.0 : 0.0),
            new("B_vl", "全油門加濃旗標", "0/1", "#EF6C00", s => s.B_vl ? 1.0 : 0.0)
        };

        foreach (var ch in Channels)
            _channelLogs[ch.Name] = new List<double>(4096);
    }

    public void RecordSample(EcuState state)
    {
        if (!IsRecording) return;

        lock (_lock)
        {
            _timeLog.Add(state.SimTimeSeconds);
            int targetIdx = _timeLog.Count - 1;

            foreach (var ch in Channels)
            {
                // 只錄製使用者勾選的通道，避免上萬個未監控變數耗盡 32-bit 記憶體
                if (!ch.IsSelected) continue;

                if (!_channelLogs.TryGetValue(ch.Name, out var list))
                {
                    list = new List<double>(Math.Max(256, targetIdx + 1));
                    for (int i = 0; i < targetIdx; i++) list.Add(double.NaN);
                    _channelLogs[ch.Name] = list;
                }

                while (list.Count < targetIdx)
                    list.Add(double.NaN);

                list.Add(ch.Getter(state));
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _timeLog.Clear();
            foreach (var list in _channelLogs.Values)
                list.Clear();
        }
    }

    public DaqChannelItem RegisterOrUpdateDynamicChannel(
        string name, string deviceName, string unit = "-", string description = "INCA 量測通道")
    {
        var existing = Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.DeviceName = deviceName;
            return existing;
        }

        string[] palette = { "#0284C7", "#059669", "#D97706", "#DC2626", "#7C3AED", "#DB2777", "#0D9488", "#4F46E5" };
        string color = palette[Channels.Count % palette.Length];

        DaqChannelItem? created = null;
        created = new DaqChannelItem(name, description, unit, color, _ => created!.CurrentValue, defaultSelected: false)
        {
            DeviceName = deviceName,
            LinkStatus = "✔ 線上",
            IsCustomAdded = true
        };

        lock (_lock)
        {
            Channels.Add(created);
        }
        return created;
    }

    public void RemoveChannel(string name)
    {
        lock (_lock)
        {
            var item = Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (item != null)
                Channels.Remove(item);

            var key = _channelLogs.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key != null)
                _channelLogs.Remove(key);
        }
    }

    /// <summary>
    /// 取得最近 windowSec 秒的指定通道陣列，供 ScottPlot 多軸即時繪圖。
    /// </summary>
    public (double[] Times, Dictionary<string, double[]> Series) GetRecentWindow(
        IEnumerable<string> selectedNames, double windowSec = 15.0)
    {
        lock (_lock)
        {
            int total = _timeLog.Count;
            if (total == 0)
                return (Array.Empty<double>(), new Dictionary<string, double[]>());

            double latestT = _timeLog[total - 1];
            double minT = latestT - windowSec;

            int startIdx = total - 1;
            while (startIdx > 0 && _timeLog[startIdx - 1] >= minT)
                startIdx--;

            int count = total - startIdx;
            double[] times = new double[count];
            _timeLog.CopyTo(startIdx, times, 0, count);

            var series = new Dictionary<string, double[]>();
            foreach (var name in selectedNames)
            {
                if (_channelLogs.TryGetValue(name, out var src) && src.Count >= total)
                {
                    double[] arr = new double[count];
                    src.CopyTo(startIdx, arr, 0, count);
                    series[name] = arr;
                }
            }
            return (times, series);
        }
    }

    /// <summary>
    /// 將錄製的完整 DAQ 歷程匯出為 UTF-8 BOM CSV (Excel 直接開啟不亂碼)。
    /// </summary>
    public int ExportCsv(string filePath, bool selectedChannelsOnly)
    {
        List<DaqChannelItem> exportChannels = selectedChannelsOnly
            ? Channels.Where(c => c.IsSelected).ToList()
            : Channels.Where(c => _channelLogs.ContainsKey(c.Name)).ToList();

        if (exportChannels.Count == 0)
            exportChannels = Channels.Where(c => _channelLogs.ContainsKey(c.Name)).ToList();

        var sb = new StringBuilder(1024 * 256);
        sb.Append("Time_s");
        foreach (var ch in exportChannels)
            sb.Append(',').Append(ch.Name);
        sb.AppendLine();

        int rowCount;
        lock (_lock)
        {
            rowCount = _timeLog.Count;
            for (int i = 0; i < rowCount; i++)
            {
                sb.Append(_timeLog[i].ToString("F3", CultureInfo.InvariantCulture));
                foreach (var ch in exportChannels)
                {
                    sb.Append(',');
                    if (_channelLogs.TryGetValue(ch.Name, out var list) && i < list.Count && !double.IsNaN(list[i]))
                        sb.Append(list[i].ToString("G6", CultureInfo.InvariantCulture));
                }
                sb.AppendLine();
            }
        }

        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return rowCount;
    }
}
