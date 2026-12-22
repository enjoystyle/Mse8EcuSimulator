using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.Parsers;

public sealed record A2lMeasureEntry(string Name, string Description, string Unit)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Description)
        ? Name
        : $"{Name} — {Description}";
}

public sealed record A2lCharEntry(string Name, DcmBlockKind Kind, string Description);

public static class A2lMeasurementIndex
{
    // 1. 提取 COMPU_METHOD 單位 (/begin COMPU_METHOD <name> "<longId>" <type> "<format>" "<unit>")
    private static readonly Regex CompuMethodUnitRegex = new(
        @"/begin\s+COMPU_METHOD\s+""?([^\s""/]+)""?\s+""[^""]*""\s+[A-Z_]+\s+""[^""]*""\s+""([^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 2. 提取即時量測變數 (/begin MEASUREMENT) — 確保收錄所有變數含 BIT_MASK / VIRTUAL / B_ 狀態旗標並提取 conversion 以反查 UNIT
    private static readonly Regex MeasBlockRegex = new(
        @"/begin\s+MEASUREMENT\s+""?([^\s""/]+)""?(?:\s+""([^""]*)"")?(?:\s+[^\s""/]+)?(?:\s+""?([^\s""/]+)""?)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 3. 提取標定參數 MAP / Curve / Scalar (/begin CHARACTERISTIC)
    private static readonly Regex CharBlockRegex = new(
        @"/begin\s+CHARACTERISTIC\s+([^\s""/]+)\s+""([^""]*)""\s+([A-Z_]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<A2lMeasureEntry> ParseMeasurements(string a2lFilePath, out int characteristicCount)
    {
        var meas = ParseAll(a2lFilePath, out var chars);
        characteristicCount = chars.Count;
        return meas;
    }

    public static List<A2lMeasureEntry> ParseAll(string a2lFilePath, out List<A2lCharEntry> characteristics)
    {
        var results = new List<A2lMeasureEntry>(8192);
        var seenMeas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var charList = new List<A2lCharEntry>(4096);
        var charZhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var compuMethodUnits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string content = File.ReadAllText(a2lFilePath, Encoding.GetEncoding(1252));

        foreach (Match cm in CompuMethodUnitRegex.Matches(content))
        {
            string cmName = cm.Groups[1].Value.Trim();
            string unit = cm.Groups[2].Value.Trim();
            if (!string.IsNullOrEmpty(cmName) && !string.IsNullOrEmpty(unit) && unit != "-")
                compuMethodUnits[cmName] = unit;
        }

        foreach (Match m in MeasBlockRegex.Matches(content))
        {
            string varName = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(varName) || !seenMeas.Add(varName))
                continue;

            string rawEnDesc = m.Groups[2].Value.Trim();
            string convName = m.Groups[3].Value.Trim();
            string unit = (!string.IsNullOrEmpty(convName) && compuMethodUnits.TryGetValue(convName, out string? foundUnit))
                ? foundUnit
                : string.Empty;
            string zhDesc = EcuVariableChineseDictionary.ResolveChineseDescription(varName, rawEnDesc);
            results.Add(new A2lMeasureEntry(varName, zhDesc, unit));
        }

        foreach (Match m in CharBlockRegex.Matches(content))
        {
            string paramName = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(paramName) || charZhMap.ContainsKey(paramName))
                continue;

            string rawEnDesc = m.Groups[2].Value.Trim();
            string typeStr = m.Groups[3].Value.Trim().ToUpperInvariant();
            DcmBlockKind kind = typeStr switch
            {
                "MAP" => DcmBlockKind.Kennfeld,
                "CURVE" => DcmBlockKind.Kennlinie,
                "VAL_BLK" => DcmBlockKind.Festwerteblock,
                "ASCII" => DcmBlockKind.Textstring,
                _ => DcmBlockKind.Festwert
            };

            string zhDesc = EcuVariableChineseDictionary.ResolveChineseDescription(paramName, rawEnDesc);
            charZhMap[paramName] = zhDesc;
            charList.Add(new A2lCharEntry(paramName, kind, rawEnDesc));
        }

        EcuVariableChineseDictionary.RegisterBulkA2lDescriptions(charZhMap);

        results.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        charList.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        characteristics = charList;
        return results;
    }
}
