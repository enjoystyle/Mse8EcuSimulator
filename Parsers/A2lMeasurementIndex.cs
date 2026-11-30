using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Mse8EcuSimulator.Services;

namespace Mse8EcuSimulator.Parsers;

public sealed record A2lMeasureEntry(string Name, string Description, string Unit)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Description)
        ? Name
        : $"{Name} — {Description}";
}

public static class A2lMeasurementIndex
{
    // 1. 提取即時量測變數 (/begin MEASUREMENT)
    private static readonly Regex MeasBlockRegex = new(
        @"/begin\s+MEASUREMENT\s+([^\s""/]+)\s+""([^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 2. 提取標定參數 MAP / Curve / Scalar (/begin CHARACTERISTIC)
    private static readonly Regex CharBlockRegex = new(
        @"/begin\s+CHARACTERISTIC\s+([^\s""/]+)\s+""([^""]*)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<A2lMeasureEntry> ParseMeasurements(string a2lFilePath, out int characteristicCount)
    {
        var results = new List<A2lMeasureEntry>(8192);
        var seenMeas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var charZhMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string content = File.ReadAllText(a2lFilePath, Encoding.GetEncoding(1252));

        foreach (Match m in MeasBlockRegex.Matches(content))
        {
            string varName = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(varName) || !seenMeas.Add(varName))
                continue;

            string rawEnDesc = m.Groups[2].Value.Trim();
            string zhDesc = EcuVariableChineseDictionary.ResolveChineseDescription(varName, rawEnDesc);
            results.Add(new A2lMeasureEntry(varName, zhDesc, "-"));
        }

        foreach (Match m in CharBlockRegex.Matches(content))
        {
            string paramName = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(paramName) || charZhMap.ContainsKey(paramName))
                continue;

            string rawEnDesc = m.Groups[2].Value.Trim();
            string zhDesc = EcuVariableChineseDictionary.ResolveChineseDescription(paramName, rawEnDesc);
            charZhMap[paramName] = zhDesc;
        }

        characteristicCount = charZhMap.Count;
        EcuVariableChineseDictionary.RegisterBulkA2lDescriptions(charZhMap);

        results.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return results;
    }
}
