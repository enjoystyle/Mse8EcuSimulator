using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Mse8EcuSimulator.Services;

public static class EcuVariableChineseDictionary
{
    private static readonly string CustomDictPath =
        Path.Combine(AppContext.BaseDirectory, "a2l_zh_dict.json");
    public const string AutoActiveMode = "__AUTO__";
    private static readonly string DictionariesDir =
        Path.Combine(AppContext.BaseDirectory, "Dictionaries");
    private static readonly string ActiveDictConfigPath =
        Path.Combine(DictionariesDir, "_active_dict.json");

    // 1. 精準全名對照表 (可持續擴充)
    private static readonly Dictionary<string, string> ExactMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fra_w"] = "乘性混合比長期適應 (O2 乘法學習)",
        ["rka_w"] = "加性混合比短期適應 (O2 加法學習)",
        ["rkukg_w"] = "過渡油膜補償總量",
        ["rkukk"] = "短時油膜補償",
        ["rkukl"] = "長時油膜補償",
        ["fr_w"] = "O2 閉環總修正",
        ["fri"] = "O2 PI 積分器 (I項)",
        ["frp"] = "O2 PI 比例跳階 (P項)",
        ["lambda_ist"] = "實際排氣 Lambda",
        ["lamsol"] = "目標 Lambda",
        ["lamsbg_w"] = "燃燒室基本目標 Lambda",
        ["usvkl_w"] = "前氧感測器電壓",
        ["ushk_w"] = "後氧感測器電壓",
        ["nmot_w"] = "引擎轉速",
        ["nsol_dyn_w"] = "動態目標轉速",
        ["dn_llr_w"] = "怠速轉速偏差",
        ["wdkba_w"] = "節氣門開度",
        ["rl_w"] = "引擎相對負荷",
        ["ml_w"] = "進氣質量流量",
        ["psxzs_w"] = "進氣歧管壓力",
        ["pu_w"] = "大氣環境壓力",
        ["zwout"] = "最終輸出點火角",
        ["zwbas"] = "基本點火提前角",
        ["dzw_kr"] = "爆震退角量",
        ["dzw_iat"] = "高進氣溫保護退角",
        ["etazwist"] = "點火效率",
        ["tieff_w"] = "有效噴油脈寬",
        ["ti_b1"] = "第1缸噴油時間",
        ["EngDa_tEng"] = "引擎水溫 ECT",
        ["tmot"] = "引擎冷卻水溫",
        ["tans"] = "進氣溫度 IAT",
        ["VehV_v"] = "車速",
        ["ub_w"] = "電瓶電壓",
        ["B_ll"] = "怠速狀態旗標",
        ["b_lr"] = "含氧閉環啟用旗標",
        ["B_sa"] = "減速斷油旗標",
        ["B_vl"] = "全油門加濃旗標",
        ["B_stend"] = "啟動完成旗標",
        ["KFRLSN"] = "基礎油量/負荷轉換 MAP",
        ["FKKVS"] = "噴油器非線性修正係數 MAP",
        ["KFLBTS"] = "零件保護目標 Lambda MAP",
        ["KFLAM"] = "基本目標 Lambda MAP",
        ["LAMFA"] = "駕駛需求目標 Lambda MAP",
        ["KFFWL"] = "暖車加濃係數 MAP",
        ["FKSTT"] = "冷啟動噴油加濃曲線",
        ["TVUB"] = "噴油器無效時間 (電壓補償曲線)",
        ["KRKTE"] = "噴油器基本流量換算常數",
        ["KFKHFM"] = "進氣計/壓力感知器修正 MAP",
        ["KFWKSTT"] = "冷啟動後加濃衰減曲線",
        ["KFZW"] = "基本點火提前角 MAP",
        ["KFZW2"] = "第二組基本點火提前角 MAP",
        ["KFZWOP"] = "最佳效率點火角 MAP",
        ["KFZWMN"] = "最低允許點火角 MAP",
        ["KFZWMS"] = "點火角效率特性曲線",
        ["KFDZWKG"] = "爆震退角上限 MAP",
        ["KFDZWIAT"] = "高進氣溫保護退角 MAP",
        ["KFTSRL"] = "點火線圈充磁時間 MAP",
        ["KFMDS"] = "引擎拖曳摩擦損失扭力 MAP",
        ["KFMRES"] = "怠速與近怠速區扭力儲備 MAP",
        ["KFTFNSOL"] = "收油回怠速目標轉速濾波時間常數 MAP",
        ["NLL"] = "靜態目標怠速轉速曲線",
        ["PVDN"] = "怠速快速點火路徑 P 增益曲線 (靜止)",
        ["PVLDN"] = "怠速慢速空氣路徑 P 增益曲線 (靜止)",
        ["KFMSOLLS"] = "怠速步進馬達目標空氣質量流 MAP",
        ["KFWDKMSN"] = "目標空氣質量反推節氣門開度 MAP",
        ["KFPBRK"] = "進氣歧管壓力修正係數 MAP",
        ["FlMA_tLowrThdEngT_C"] = "含氧閉迴路最低引擎水溫門檻",
        ["KFLRKP"] = "含氧閉迴路比例增益 P MAP",
        ["KFLRKI"] = "含氧閉迴路積分增益 I MAP",
        ["KFLRDTV"] = "含氧閉迴路延遲時間 MAP",
        ["AFR_NTK_415"] = "外部寬域空燃比 AFR"
    };

    // 2. Bosch 模組前綴翻譯
    private static readonly (string Prefix, string ZhModule)[] ModulePrefixes =
    {
        ("InjSyG_", "[噴油系統] "),
        ("InjTi_", "[噴油時間] "),
        ("Ign_", "[點火系統] "),
        ("Air_", "[進氣系統] "),
        ("ThrVlv_", "[節氣門] "),
        ("EngDa_", "[引擎狀態] "),
        ("LRA_", "[混合比適應] "),
        ("LR_", "[含氧閉環] "),
        ("O2S_", "[含氧感測器] "),
        ("VehV_", "[車速模組] "),
        ("Fan_", "[風扇控制] "),
        ("FuelP_", "[燃油泵] "),
        ("Can_", "[CAN通訊] "),
        ("Obd_", "[OBD診斷] "),
        ("Batt_", "[電瓶電源] "),
        ("Knk_", "[爆震控制] "),
        ("Idl_", "[怠速控制] ")
    };

    // 3. 英文 Longname 關鍵片語翻譯 (依長度由長到短比對)
    private static readonly (string EnPhrase, string ZhPhrase)[] PhraseReplacements =
    {
        ("multiplicative correction of the mixture adaptation", "乘性混合比適應修正"),
        ("additive correction of the mixture adaptation", "加性混合比適應修正"),
        ("mixture adaptation", "混合比適應學習"),
        ("engine speed", "引擎轉速"),
        ("engine temperature", "引擎水溫"),
        ("coolant temperature", "冷卻水溫"),
        ("intake air temperature", "進氣溫度"),
        ("throttle valve angle", "節氣門開度"),
        ("throttle valve", "節氣門"),
        ("intake manifold pressure", "進氣歧管壓力"),
        ("ambient pressure", "大氣壓力"),
        ("injection time", "噴油時間"),
        ("effective injection", "有效噴油"),
        ("ignition angle", "點火提前角"),
        ("knock control", "爆震控制"),
        ("closed loop", "閉迴路"),
        ("open loop", "開迴路"),
        ("oxygen sensor", "含氧感測器"),
        ("lambda control", "Lambda 閉環控制"),
        ("target value", "目標值"),
        ("actual value", "實際值"),
        ("threshold", "門檻值"),
        ("factor", "係數"),
        ("correction", "修正量"),
        ("offset", "偏移量"),
        ("gradient", "變化梯度"),
        ("filter", "濾波"),
        ("delay", "延遲時間"),
        ("switch", "開關"),
        ("flag", "旗標"),
        ("status", "狀態"),
        ("voltage", "電壓"),
        ("current", "電流"),
        ("torque", "扭力"),
        ("load", "負荷"),
        ("idle", "怠速"),
        ("cold start", "冷啟動"),
        ("warm up", "暖車"),
        ("fuel cut", "斷油"),
        ("vehicle speed", "車速"),
        ("battery", "電瓶")
    };

    // 4. 工程英文單字 / 常見縮寫逐詞字典 (確保所有英文註解都能自動轉為中文)
    private static readonly Dictionary<string, string> WordMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["desired"] = "目標", ["target"] = "目標", ["setpoint"] = "設定目標",
        ["actual"] = "實際", ["current"] = "當前", ["measured"] = "實測",
        ["maximum"] = "最大", ["max"] = "最大", ["upper"] = "上限",
        ["minimum"] = "最小", ["min"] = "最小", ["lower"] = "下限",
        ["limit"] = "限制", ["limitation"] = "限制", ["threshold"] = "門檻",
        ["factor"] = "係數", ["ratio"] = "比例", ["gain"] = "增益",
        ["correction"] = "修正", ["compensation"] = "補償", ["adaptation"] = "適應學習",
        ["offset"] = "偏移", ["deviation"] = "偏差", ["error"] = "誤差",
        ["gradient"] = "變化率", ["rate"] = "速率", ["slope"] = "斜率",
        ["time"] = "時間", ["delay"] = "延遲", ["duration"] = "持續時間", ["period"] = "週期",
        ["filter"] = "濾波", ["constant"] = "常數", ["curve"] = "曲線", ["map"] = "MAP表",
        ["table"] = "查表", ["characteristic"] = "特性", ["axis"] = "座標軸",
        ["enable"] = "啟用", ["disable"] = "停用", ["switch"] = "開關", ["selection"] = "選擇",
        ["condition"] = "條件", ["status"] = "狀態", ["state"] = "狀態", ["mode"] = "模式",
        ["flag"] = "旗標", ["bit"] = "位元", ["mask"] = "遮罩", ["counter"] = "計數器",
        ["engine"] = "引擎", ["speed"] = "轉速", ["rpm"] = "轉速",
        ["temperature"] = "溫度", ["temp"] = "溫度", ["coolant"] = "冷卻水",
        ["intake"] = "進氣", ["air"] = "空氣", ["ambient"] = "環境", ["exhaust"] = "排氣",
        ["pressure"] = "壓力", ["manifold"] = "歧管", ["barometric"] = "大氣",
        ["throttle"] = "節氣門", ["valve"] = "閥門", ["angle"] = "角度", ["position"] = "位置",
        ["fuel"] = "燃油", ["injection"] = "噴油", ["injector"] = "噴油器",
        ["mixture"] = "混合比", ["lambda"] = "Lambda", ["rich"] = "濃", ["lean"] = "稀",
        ["oxygen"] = "含氧", ["sensor"] = "感測器", ["heater"] = "加熱器",
        ["ignition"] = "點火", ["spark"] = "火星塞", ["advance"] = "提前", ["retard"] = "退角",
        ["knock"] = "爆震", ["misfire"] = "失火", ["cylinder"] = "汽缸",
        ["torque"] = "扭力", ["load"] = "負荷", ["mass"] = "質量", ["flow"] = "流量",
        ["idle"] = "怠速", ["start"] = "啟動", ["cold"] = "冷車", ["warm"] = "暖車",
        ["afterstart"] = "啟動後", ["warmup"] = "暖車", ["overrun"] = "收油滑行",
        ["cutoff"] = "斷油", ["full"] = "全負荷", ["part"] = "部分負荷",
        ["vehicle"] = "車輛", ["gear"] = "檔位", ["clutch"] = "離合器", ["brake"] = "煞車",
        ["battery"] = "電瓶", ["voltage"] = "電壓", ["pump"] = "泵浦", ["fan"] = "風扇",
        ["catalyst"] = "觸媒", ["canister"] = "活性碳罐", ["purge"] = "吹洗",
        ["crankshaft"] = "曲軸", ["camshaft"] = "凸輪軸", ["tooth"] = "齒盤", ["sync"] = "同步",
        ["diagnosis"] = "診斷", ["fault"] = "故障", ["healing"] = "故障恢復", ["debounce"] = "去彈跳"
    };

    private static string TranslateEnglishSentence(string sentence)
    {
        string working = sentence;
        foreach (var (en, zh) in PhraseReplacements)
        {
            if (working.Contains(en, StringComparison.OrdinalIgnoreCase))
                working = working.Replace(en, zh, StringComparison.OrdinalIgnoreCase);
        }

        var tokens = System.Text.RegularExpressions.Regex.Split(working, @"([^A-Za-z]+)");
        for (int i = 0; i < tokens.Length; i++)
        {
            string tk = tokens[i];
            if (tk.Length >= 2 && WordMap.TryGetValue(tk, out string? zhWord))
            {
                tokens[i] = zhWord;
            }
        }

        string joined = string.Concat(tokens);
        joined = System.Text.RegularExpressions.Regex.Replace(
            joined, @"\b(of|the|for|in|to|with|at|by|from|and|or|a|an)\b", " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(joined, @"\s+", " ").Trim();
    }

    private static readonly Dictionary<string, string> _bulkA2lMap = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _userOverrides = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, string>> _multiDicts = new(StringComparer.OrdinalIgnoreCase);
    private static string _activeMode = AutoActiveMode;
    private static string _currentProjectContext = string.Empty;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _projectDynamicMap = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    public static void SetCurrentProjectContext(string? a2lOrProjectName)
        => _currentProjectContext = (a2lOrProjectName ?? string.Empty).Trim();

    public static string GetCurrentProjectContext() => _currentProjectContext;

    public static string GetActiveDictionaryMode()
    {
        EnsureLoaded();
        return _activeMode;
    }

    /// <summary>
    /// 切換 Experiment / ECU 版本時清空上一個專案的動態說明字典，
    /// 僅保留使用者於 a2l_zh_dict.json 手動編輯的高優先級覆寫，徹底杜絕跨專案混用。
    /// </summary>
    public static void ResetProjectDynamicDescriptions()
    {
        _projectDynamicMap.Clear();
        _bulkA2lMap.Clear();
    }

    public static void SetProjectDynamicDescription(string varName, string bilingualDesc)
    {
        if (string.IsNullOrWhiteSpace(varName) || string.IsNullOrWhiteSpace(bilingualDesc))
            return;
        _projectDynamicMap[varName.Trim()] = bilingualDesc.Trim();
    }

    public static void LoadProjectDynamicDescriptions(IEnumerable<KeyValuePair<string, string>> entries)
    {
        foreach (var kv in entries)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                _projectDynamicMap[kv.Key.Trim()] = kv.Value.Trim();
        }
    }

    public static void RegisterBulkA2lDescriptions(Dictionary<string, string> entries)
    {
        foreach (var kv in entries)
            _bulkA2lMap[kv.Key] = kv.Value;
    }

    public static int ImportDictionaryFile(string jsonPath)
    {
        EnsureLoaded();
        var imported = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(jsonPath));
        if (imported == null) return 0;

        string targetName = _activeMode != AutoActiveMode && _multiDicts.ContainsKey(_activeMode)
            ? _activeMode
            : (!string.IsNullOrWhiteSpace(_currentProjectContext) ? SanitizeDictName(_currentProjectContext) : "Default_Imported");

        if (!_multiDicts.TryGetValue(targetName, out var targetDict))
        {
            targetDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _multiDicts[targetName] = targetDict;
        }

        int count = 0;
        foreach (var kv in imported)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                string k = kv.Key.Trim();
                string v = kv.Value.Trim();
                targetDict[k] = v;
                _userOverrides[k] = v;
                count++;
            }
        }
        ReplaceDictionaryAndSave(targetName, targetDict);
        return count;
    }

    private static string SanitizeDictName(string raw)
    {
        string s = (raw ?? string.Empty).Trim();
        foreach (char c in Path.GetInvalidFileNameChars())
            s = s.Replace(c, '_');
        return s.Trim();
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;

        try
        {
            Directory.CreateDirectory(DictionariesDir);
            var existingFiles = Directory.GetFiles(DictionariesDir, "*.json")
                .Where(f => !string.Equals(Path.GetFileName(f), "_active_dict.json", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (existingFiles.Count == 0 && File.Exists(CustomDictPath))
            {
                string importedDest = Path.Combine(DictionariesDir, "Default_Imported.json");
                File.Copy(CustomDictPath, importedDest, overwrite: false);
                existingFiles.Add(importedDest);
            }

            _multiDicts.Clear();
            foreach (string file in existingFiles)
            {
                try
                {
                    string dictName = Path.GetFileNameWithoutExtension(file);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
                    _multiDicts[dictName] = dict != null
                        ? new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                catch { }
            }

            if (File.Exists(ActiveDictConfigPath))
            {
                try
                {
                    string rawCfg = File.ReadAllText(ActiveDictConfigPath).Trim();
                    if (rawCfg.StartsWith('{'))
                    {
                        using var doc = JsonDocument.Parse(rawCfg);
                        if (doc.RootElement.TryGetProperty("ActiveDictionary", out var prop))
                        {
                            string? val = prop.GetString();
                            if (!string.IsNullOrWhiteSpace(val))
                                _activeMode = val.Trim();
                        }
                    }
                    else
                    {
                        string? val = JsonSerializer.Deserialize<string>(rawCfg);
                        if (!string.IsNullOrWhiteSpace(val))
                            _activeMode = val.Trim();
                    }
                }
                catch { _activeMode = AutoActiveMode; }
            }
        }
        catch { }

        if (File.Exists(CustomDictPath))
        {
            try
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(CustomDictPath));
                if (dict != null)
                    _userOverrides = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
            }
            catch { }
        }
    }

    public static List<string> GetAvailableDictionaryNames()
    {
        EnsureLoaded();
        return _multiDicts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void SetActiveDictionary(string name)
    {
        EnsureLoaded();
        string clean = string.IsNullOrWhiteSpace(name) ? AutoActiveMode : name.Trim();
        _activeMode = clean;
        try
        {
            Directory.CreateDirectory(DictionariesDir);
            string json = JsonSerializer.Serialize(new { ActiveDictionary = _activeMode }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ActiveDictConfigPath, json);
        }
        catch { }
    }

    public static bool CreateDictionary(string name)
    {
        EnsureLoaded();
        string safe = SanitizeDictName(name);
        if (string.IsNullOrWhiteSpace(safe) ||
            string.Equals(safe, "_active_dict", StringComparison.OrdinalIgnoreCase) ||
            _multiDicts.ContainsKey(safe))
            return false;

        var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _multiDicts[safe] = empty;
        ReplaceDictionaryAndSave(safe, empty);
        return true;
    }

    public static bool RenameDictionary(string oldName, string newName)
    {
        EnsureLoaded();
        string safeOld = SanitizeDictName(oldName);
        string safeNew = SanitizeDictName(newName);
        if (string.IsNullOrWhiteSpace(safeOld) || string.IsNullOrWhiteSpace(safeNew) ||
            string.Equals(safeOld, safeNew, StringComparison.OrdinalIgnoreCase) ||
            !_multiDicts.TryGetValue(safeOld, out var dict) ||
            _multiDicts.ContainsKey(safeNew))
            return false;

        string oldPath = Path.Combine(DictionariesDir, $"{safeOld}.json");
        string newPath = Path.Combine(DictionariesDir, $"{safeNew}.json");
        try
        {
            if (File.Exists(oldPath))
                File.Move(oldPath, newPath);
            else
                File.WriteAllText(newPath, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { return false; }

        _multiDicts.Remove(safeOld);
        _multiDicts[safeNew] = dict;
        if (string.Equals(_activeMode, safeOld, StringComparison.OrdinalIgnoreCase))
            SetActiveDictionary(safeNew);
        return true;
    }

    public static bool DeleteDictionary(string name)
    {
        EnsureLoaded();
        string safe = SanitizeDictName(name);
        if (!_multiDicts.Remove(safe))
            return false;

        try
        {
            string path = Path.Combine(DictionariesDir, $"{safe}.json");
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }

        if (string.Equals(_activeMode, safe, StringComparison.OrdinalIgnoreCase))
            SetActiveDictionary(AutoActiveMode);
        return true;
    }

    public static Dictionary<string, string> GetDictionarySnapshot(string name)
    {
        EnsureLoaded();
        string safe = SanitizeDictName(name);
        return _multiDicts.TryGetValue(safe, out var dict)
            ? new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public static void ReplaceDictionaryAndSave(string name, Dictionary<string, string> entries)
    {
        EnsureLoaded();
        string safe = SanitizeDictName(name);
        if (string.IsNullOrWhiteSpace(safe)) return;

        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in entries)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                normalized[kv.Key.Trim()] = kv.Value.Trim();
        }
        _multiDicts[safe] = normalized;

        try
        {
            Directory.CreateDirectory(DictionariesDir);
            string path = Path.Combine(DictionariesDir, $"{safe}.json");
            string json = JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch { }
    }

    private static string? TryLookupMultiDictionary(string cleanName)
    {
        if (!string.Equals(_activeMode, AutoActiveMode, StringComparison.OrdinalIgnoreCase))
        {
            if (_multiDicts.TryGetValue(_activeMode, out var targetDict) &&
                targetDict.TryGetValue(cleanName, out string? singleZh) &&
                !string.IsNullOrWhiteSpace(singleZh))
                return singleZh;
        }
        else
        {
            IEnumerable<string> orderedNames;
            if (!string.IsNullOrWhiteSpace(_currentProjectContext))
            {
                orderedNames = _multiDicts.Keys
                    .OrderByDescending(dictName =>
                    {
                        if (_currentProjectContext.Contains(dictName, StringComparison.OrdinalIgnoreCase) ||
                            dictName.Contains(_currentProjectContext, StringComparison.OrdinalIgnoreCase))
                        {
                            return Math.Min(_currentProjectContext.Length, dictName.Length);
                        }
                        return 0;
                    })
                    .ThenBy(dictName => dictName, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                orderedNames = _multiDicts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
            }

            foreach (string dictName in orderedNames)
            {
                if (_multiDicts.TryGetValue(dictName, out var dict) &&
                    dict.TryGetValue(cleanName, out string? zh) &&
                    !string.IsNullOrWhiteSpace(zh))
                    return zh;
            }
        }

        if (_userOverrides.TryGetValue(cleanName, out string? legacyZh) && !string.IsNullOrWhiteSpace(legacyZh))
            return legacyZh;
        return null;
    }

    public static void SaveUserOverride(string varName, string zhDesc)
    {
        EnsureLoaded();
        string k = varName.Trim();
        string v = zhDesc.Trim();
        _userOverrides[k] = v;
        if (!string.Equals(_activeMode, AutoActiveMode, StringComparison.OrdinalIgnoreCase) &&
            _multiDicts.TryGetValue(_activeMode, out var activeDict))
        {
            activeDict[k] = v;
            ReplaceDictionaryAndSave(_activeMode, activeDict);
            return;
        }
        SaveDictionaryFile(_userOverrides);
    }

    public static void SaveDictionaryFile(Dictionary<string, string> dict)
    {
        try
        {
            string json = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(CustomDictPath, json);
        }
        catch { }
    }

    /// <summary>
    /// 自動將整份 A2L 的變數名稱與英文 Longname 轉換為完整中文說明。
    /// </summary>
    public static string ResolveChineseDescription(string varName, string a2lDesc)
    {
        EnsureLoaded();
        string cleanName = varName.Trim();

        // 1. 優先使用使用者自訂中文字典 (Dictionaries\*.json / 舊版 a2l_zh_dict.json)
        string? customZh = TryLookupMultiDictionary(cleanName);
        if (!string.IsNullOrWhiteSpace(customZh))
            return customZh;

        // 2. 次優先：目前連線 Experiment 版本專屬的動態字典快取 (DictCache_*.json)
        if (_projectDynamicMap.TryGetValue(cleanName, out string? dynZh) && !string.IsNullOrWhiteSpace(dynZh))
            return dynZh;

        // 3. 若呼叫端傳入 INCA / A2L 原始英文 Comment，優先透過離線術語翻譯器轉為「中文 (原文)」
        string rawComment = a2lDesc?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(rawComment) && rawComment != "INCA 自訂通道")
        {
            string bilingual = EcuDescriptionTranslator.TranslateToBilingual(rawComment);
            if (!string.IsNullOrWhiteSpace(bilingual))
                return bilingual;
        }

        // 4. 精準內建字典命中 (無 A2L Comment 時作為備援)
        if (ExactMap.TryGetValue(cleanName, out string? exactZh))
            return exactZh;

        // 5. 已解析的整份 A2L CHARACTERISTIC/MEASUREMENT 快取字典
        if (_bulkA2lMap.TryGetValue(cleanName, out string? bulkZh))
            return bulkZh;

        // 3. 自動規則翻譯：模組前綴 + 英文 Longname 關鍵詞組 + 字尾特徵
        string moduleTag = "";
        foreach (var (prefix, zhMod) in ModulePrefixes)
        {
            if (cleanName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                moduleTag = zhMod;
                break;
            }
        }

        string translatedDesc = a2lDesc?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(translatedDesc))
        {
            // 若已經包含翻譯分隔符號，避免重複套用
            if (translatedDesc.Contains(" — ", StringComparison.Ordinal))
                return translatedDesc;

            string working = TranslateEnglishSentence(translatedDesc);

            string suffixTag = "";
            if (cleanName.EndsWith("_C", StringComparison.Ordinal)) suffixTag = " [常數]";
            else if (cleanName.EndsWith("_M", StringComparison.Ordinal)) suffixTag = " [MAP]";
            else if (cleanName.EndsWith("_T", StringComparison.Ordinal)) suffixTag = " [曲線]";
            else if (cleanName.StartsWith("B_", StringComparison.Ordinal) || cleanName.StartsWith("b_", StringComparison.Ordinal))
                suffixTag = " [旗標]";

            string prefixOut = (!string.IsNullOrEmpty(moduleTag) && !working.StartsWith(moduleTag, StringComparison.Ordinal))
                ? moduleTag
                : string.Empty;

            return working != translatedDesc
                ? $"{prefixOut}{working}{suffixTag} — {translatedDesc}"
                : $"{prefixOut}{translatedDesc}{suffixTag}";
        }

        return string.IsNullOrEmpty(moduleTag) ? "INCA 量測通道" : $"{moduleTag}量測變數";
    }
}
