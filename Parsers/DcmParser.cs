using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Mse8EcuSimulator.Models;

namespace Mse8EcuSimulator.Parsers;

/// <summary>
/// ETAS DAMOS / DCM (KONSERVIERUNG_FORMAT 2.0) 完整解析器與匯出器。
/// 支援單行/多行混排、雙引號字串、共用軸標記 (*SST / *SSTX / *SSTY) 及所有 MSE8.0 區塊型別。
/// </summary>
public static class DcmParser
{
    private readonly record struct Token(string Value, bool IsQuoted);

    public static DcmDocument ParseFile(string filePath)
    {
        string content = File.ReadAllText(filePath, Encoding.UTF8);
        return ParseText(content);
    }

    public static DcmDocument ParseText(string content)
    {
        var doc = new DcmDocument();
        var tokens = TokenizeAndExtractHeader(content, doc);

        int pos = 0;
        while (pos < tokens.Count)
        {
            string kw = tokens[pos].Value;

            if (kw.Equals("KONSERVIERUNG_FORMAT", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count)
                {
                    doc.FormatVersion = tokens[pos].Value;
                    pos++;
                }
                continue;
            }

            if (kw.Equals("FUNKTIONEN", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                ParseFunctionsBlock(tokens, ref pos, doc);
                continue;
            }

            if (TryParseBlockKind(kw, out DcmBlockKind kind))
            {
                pos++;
                var param = ParseParameterBlock(kind, tokens, ref pos);
                if (param != null)
                    doc.AddOrReplace(param);
                continue;
            }

            // 略過未識別的頂層 Token，避免非標準註記導致崩潰
            pos++;
        }

        return doc;
    }

    /// <summary>
    /// 掃描原始文字：保留檔頭 '*' 註解，並將其餘語法切分為 Token 流（保留 *SST / *SSTX / *SSTY 標記）。
    /// </summary>
    private static List<Token> TokenizeAndExtractHeader(string content, DcmDocument doc)
    {
        var tokens = new List<Token>(65536);
        bool seenFormatLine = false;
        bool inBody = false;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            // 處理整行註解 (開頭為 '*'，但排除 *SST / *SSTX / *SSTY 關鍵字)
            if (trimmed.StartsWith('*') &&
                !trimmed.StartsWith("*SST", StringComparison.OrdinalIgnoreCase))
            {
                if (!inBody)
                {
                    if (!seenFormatLine)
                        doc.HeaderComments.Add(line);
                    else
                        doc.PostFormatComments.Add(line);
                }
                continue;
            }

            if (trimmed.StartsWith("KONSERVIERUNG_FORMAT", StringComparison.OrdinalIgnoreCase))
            {
                seenFormatLine = true;
            }
            else if (seenFormatLine)
            {
                inBody = true;
            }

            TokenizeLine(line, tokens);
        }

        return tokens;
    }

    private static void TokenizeLine(string line, List<Token> tokens)
    {
        int i = 0;
        int len = line.Length;
        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(line[i])) i++;
            if (i >= len) break;

            if (line[i] == '"')
            {
                i++; // 跳過起始雙引號
                var sb = new StringBuilder();
                while (i < len)
                {
                    if (line[i] == '"')
                    {
                        // 處理 "" 跳脫引號
                        if (i + 1 < len && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            continue;
                        }
                        i++; // 跳過結束雙引號
                        break;
                    }
                    sb.Append(line[i]);
                    i++;
                }
                tokens.Add(new Token(sb.ToString(), true));
            }
            else
            {
                int start = i;
                while (i < len && !char.IsWhiteSpace(line[i])) i++;
                tokens.Add(new Token(line.Substring(start, i - start), false));
            }
        }
    }

    private static void ParseFunctionsBlock(List<Token> tokens, ref int pos, DcmDocument doc)
    {
        while (pos < tokens.Count)
        {
            string kw = tokens[pos].Value;
            if (kw.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                return;
            }

            if (kw.Equals("FKT", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                string name = pos < tokens.Count ? tokens[pos++].Value : string.Empty;
                string ver = pos < tokens.Count ? tokens[pos++].Value : string.Empty;
                string desc = pos < tokens.Count ? tokens[pos++].Value : string.Empty;
                doc.Functions.Add(new DcmFunctionEntry(name, ver, desc));
            }
            else
            {
                pos++;
            }
        }
    }

    private static CalibrationParameter? ParseParameterBlock(DcmBlockKind kind, List<Token> tokens, ref int pos)
    {
        if (pos >= tokens.Count) return null;

        var param = new CalibrationParameter
        {
            Kind = kind,
            Name = tokens[pos++].Value
        };

        // 解析維度參數
        switch (kind)
        {
            case DcmBlockKind.Festwerteblock:
            case DcmBlockKind.Kennlinie:
            case DcmBlockKind.Festkennlinie:
            case DcmBlockKind.Gruppenkennlinie:
            case DcmBlockKind.Stuetzstellenverteilung:
                if (pos < tokens.Count && int.TryParse(tokens[pos].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sx))
                {
                    param.SizeX = sx;
                    pos++;
                }
                break;

            case DcmBlockKind.Kennfeld:
            case DcmBlockKind.Festkennfeld:
            case DcmBlockKind.Gruppenkennfeld:
                if (pos < tokens.Count && int.TryParse(tokens[pos].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mx))
                {
                    param.SizeX = mx;
                    pos++;
                }
                if (pos < tokens.Count && int.TryParse(tokens[pos].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int my))
                {
                    param.SizeY = my;
                    pos++;
                }
                break;
        }

        var xList = new List<double>();
        var yList = new List<double>();
        var wList = new List<double>();
        var textList = new List<string>();
        var mapRows = new List<List<double>>();
        List<double>? currentRow = null;

        bool isMap = kind is DcmBlockKind.Kennfeld or DcmBlockKind.Festkennfeld or DcmBlockKind.Gruppenkennfeld;

        while (pos < tokens.Count)
        {
            Token tok = tokens[pos];
            string kw = tok.Value;

            if (!tok.IsQuoted && kw.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                break;
            }

            if (!tok.IsQuoted && kw.Equals("LANGNAME", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.LongName = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("FUNKTION", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.Function = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("EINHEIT_X", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.UnitX = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("EINHEIT_Y", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.UnitY = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("EINHEIT_W", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.UnitW = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("*SST", StringComparison.OrdinalIgnoreCase))
            {
                param.IsSharedAxisDef = true;
                pos++;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("*SSTX", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.SharedAxisX = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("*SSTY", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count) param.SharedAxisY = tokens[pos++].Value;
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("ST/X", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                ReadDoublesUntilKeyword(tokens, ref pos, xList);
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("ST/Y", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (pos < tokens.Count && TryParseDouble(tokens[pos].Value, out double yVal))
                {
                    yList.Add(yVal);
                    pos++;
                    if (isMap)
                    {
                        currentRow = new List<double>(Math.Max(param.SizeX, 4));
                        mapRows.Add(currentRow);
                    }
                }
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("WERT", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                if (isMap && currentRow != null)
                    ReadDoublesUntilKeyword(tokens, ref pos, currentRow);
                else
                    ReadDoublesUntilKeyword(tokens, ref pos, wList);
                continue;
            }

            if (!tok.IsQuoted && kw.Equals("TEXT", StringComparison.OrdinalIgnoreCase))
            {
                pos++;
                param.IsTextValue = true;
                while (pos < tokens.Count && tokens[pos].IsQuoted)
                {
                    textList.Add(tokens[pos].Value);
                    pos++;
                }
                continue;
            }

            // 略過區塊內其餘次要關鍵字 (如 DISPLAYNAME / VAR)
            pos++;
        }

        // 組裝解析結果
        param.AxisX = xList.ToArray();
        param.AxisY = yList.ToArray();

        if (kind == DcmBlockKind.Festwert || kind == DcmBlockKind.Textstring)
        {
            if (param.IsTextValue && textList.Count > 0)
                param.TextValue = textList[0];
            else if (wList.Count > 0)
                param.ScalarValue = wList[0];
        }
        else if (kind == DcmBlockKind.Festwerteblock)
        {
            if (param.IsTextValue)
                param.TextArray = textList.ToArray();
            else
                param.Values1D = wList.ToArray();
        }
        else if (kind is DcmBlockKind.Kennlinie or DcmBlockKind.Festkennlinie or DcmBlockKind.Gruppenkennlinie)
        {
            param.Values1D = wList.ToArray();
            if (param.SizeX == 0) param.SizeX = param.AxisX.Length;
        }
        else if (isMap)
        {
            int rows = yList.Count;
            int cols = param.SizeX > 0 ? param.SizeX : xList.Count;
            param.SizeX = cols;
            param.SizeY = rows;
            param.Values2D = new double[rows, cols];

            for (int r = 0; r < rows && r < mapRows.Count; r++)
            {
                var row = mapRows[r];
                for (int c = 0; c < cols && c < row.Count; c++)
                    param.Values2D[r, c] = row[c];
            }
        }

        return param;
    }

    private static void ReadDoublesUntilKeyword(List<Token> tokens, ref int pos, List<double> target)
    {
        while (pos < tokens.Count && !tokens[pos].IsQuoted)
        {
            if (TryParseDouble(tokens[pos].Value, out double val))
            {
                target.Add(val);
                pos++;
            }
            else
            {
                break;
            }
        }
    }

    private static bool TryParseDouble(string text, out double val) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out val);

    private static bool TryParseBlockKind(string keyword, out DcmBlockKind kind)
    {
        switch (keyword.ToUpperInvariant())
        {
            case "FESTWERT": kind = DcmBlockKind.Festwert; return true;
            case "FESTWERTEBLOCK": kind = DcmBlockKind.Festwerteblock; return true;
            case "KENNLINIE": kind = DcmBlockKind.Kennlinie; return true;
            case "FESTKENNLINIE": kind = DcmBlockKind.Festkennlinie; return true;
            case "GRUPPENKENNLINIE": kind = DcmBlockKind.Gruppenkennlinie; return true;
            case "KENNFELD": kind = DcmBlockKind.Kennfeld; return true;
            case "FESTKENNFELD": kind = DcmBlockKind.Festkennfeld; return true;
            case "GRUPPENKENNFELD": kind = DcmBlockKind.Gruppenkennfeld; return true;
            case "STUETZSTELLENVERTEILUNG": kind = DcmBlockKind.Stuetzstellenverteilung; return true;
            case "TEXTSTRING": kind = DcmBlockKind.Textstring; return true;
            default: kind = default; return false;
        }
    }

    // =========================================================================
    // 匯出為標準 ETAS DAMOS / DCM 2.0 格式
    // =========================================================================
    public static void Export(DcmDocument doc, string filePath)
    {
        string text = ExportToString(doc);
        File.WriteAllText(filePath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string ExportToString(DcmDocument doc)
    {
        var sb = new StringBuilder(1024 * 1024);

        foreach (var comment in doc.HeaderComments)
            sb.AppendLine(comment);

        sb.AppendLine($"KONSERVIERUNG_FORMAT {doc.FormatVersion}");

        foreach (var comment in doc.PostFormatComments)
            sb.AppendLine(comment);

        if (doc.Functions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("FUNKTIONEN");
            foreach (var f in doc.Functions)
                sb.AppendLine($"   FKT {f.Name} \"{f.Version}\" \"{f.Description}\"");
            sb.AppendLine("END");
        }

        foreach (var p in doc.OrderedParameters)
        {
            sb.AppendLine();
            WriteParameterBlock(sb, p);
        }

        return sb.ToString();
    }

    private static void WriteParameterBlock(StringBuilder sb, CalibrationParameter p)
    {
        string kw = p.Kind switch
        {
            DcmBlockKind.Festwert => "FESTWERT",
            DcmBlockKind.Festwerteblock => "FESTWERTEBLOCK",
            DcmBlockKind.Kennlinie => "KENNLINIE",
            DcmBlockKind.Festkennlinie => "FESTKENNLINIE",
            DcmBlockKind.Gruppenkennlinie => "GRUPPENKENNLINIE",
            DcmBlockKind.Kennfeld => "KENNFELD",
            DcmBlockKind.Festkennfeld => "FESTKENNFELD",
            DcmBlockKind.Gruppenkennfeld => "GRUPPENKENNFELD",
            DcmBlockKind.Stuetzstellenverteilung => "STUETZSTELLENVERTEILUNG",
            DcmBlockKind.Textstring => "TEXTSTRING",
            _ => "FESTWERT"
        };

        switch (p.Kind)
        {
            case DcmBlockKind.Festwert:
            case DcmBlockKind.Textstring:
                sb.AppendLine($"{kw} {p.Name}");
                WriteCommonMeta(sb, p, includeX: false, includeY: false, includeW: p.Kind == DcmBlockKind.Festwert);
                if (p.IsTextValue || p.Kind == DcmBlockKind.Textstring)
                    sb.AppendLine($"   TEXT \"{p.TextValue}\"");
                else
                    sb.AppendLine($"   WERT {FormatDouble(p.ScalarValue)}");
                sb.AppendLine("END");
                break;

            case DcmBlockKind.Festwerteblock:
                int count = p.IsTextValue ? p.TextArray.Length : p.Values1D.Length;
                sb.AppendLine($"{kw} {p.Name} {count}");
                WriteCommonMeta(sb, p, includeX: false, includeY: false, includeW: true);
                if (p.IsTextValue)
                    WriteTextChunked(sb, "TEXT", p.TextArray, perLine: 6);
                else
                    WriteDoublesChunked(sb, "WERT", p.Values1D, perLine: 6);
                sb.AppendLine("END");
                break;

            case DcmBlockKind.Stuetzstellenverteilung:
                sb.AppendLine($"{kw} {p.Name} {p.AxisX.Length}");
                if (p.IsSharedAxisDef) sb.AppendLine("   *SST");
                WriteCommonMeta(sb, p, includeX: true, includeY: false, includeW: false);
                WriteDoublesChunked(sb, "ST/X", p.AxisX, perLine: 6);
                sb.AppendLine("END");
                break;

            case DcmBlockKind.Kennlinie:
            case DcmBlockKind.Festkennlinie:
            case DcmBlockKind.Gruppenkennlinie:
                sb.AppendLine($"{kw} {p.Name} {p.AxisX.Length}");
                WriteCommonMeta(sb, p, includeX: true, includeY: false, includeW: true);
                if (!string.IsNullOrEmpty(p.SharedAxisX)) sb.AppendLine($"   *SSTX\t{p.SharedAxisX}");
                WriteDoublesChunked(sb, "ST/X", p.AxisX, perLine: 6);
                WriteDoublesChunked(sb, "WERT", p.Values1D, perLine: 6);
                sb.AppendLine("END");
                break;

            case DcmBlockKind.Kennfeld:
            case DcmBlockKind.Festkennfeld:
            case DcmBlockKind.Gruppenkennfeld:
                int cols = p.Values2D.GetLength(1);
                int rows = p.Values2D.GetLength(0);
                sb.AppendLine($"{kw} {p.Name} {cols} {rows}");
                WriteCommonMeta(sb, p, includeX: true, includeY: true, includeW: true);
                if (!string.IsNullOrEmpty(p.SharedAxisX)) sb.AppendLine($"   *SSTX\t{p.SharedAxisX}");
                if (!string.IsNullOrEmpty(p.SharedAxisY)) sb.AppendLine($"   *SSTY\t{p.SharedAxisY}");
                WriteDoublesChunked(sb, "ST/X", p.AxisX, perLine: 6);

                double[] rowBuf = new double[cols];
                for (int r = 0; r < rows; r++)
                {
                    double yVal = r < p.AxisY.Length ? p.AxisY[r] : r;
                    sb.AppendLine($"   ST/Y   {FormatDouble(yVal)}");
                    for (int c = 0; c < cols; c++)
                        rowBuf[c] = p.Values2D[r, c];
                    WriteDoublesChunked(sb, "WERT", rowBuf, perLine: 6);
                }
                sb.AppendLine("END");
                break;
        }
    }

    private static void WriteCommonMeta(StringBuilder sb, CalibrationParameter p, bool includeX, bool includeY, bool includeW)
    {
        sb.AppendLine($"   LANGNAME \"{p.LongName}\"");
        if (!string.IsNullOrEmpty(p.Function))
            sb.AppendLine($"   FUNKTION {p.Function}");
        if (includeX)
            sb.AppendLine($"   EINHEIT_X \"{p.UnitX}\"");
        if (includeY)
            sb.AppendLine($"   EINHEIT_Y \"{p.UnitY}\"");
        if (includeW)
            sb.AppendLine($"   EINHEIT_W \"{p.UnitW}\"");
    }

    private static void WriteDoublesChunked(StringBuilder sb, string prefix, double[] data, int perLine)
    {
        for (int i = 0; i < data.Length; i += perLine)
        {
            sb.Append($"   {prefix}");
            int end = Math.Min(i + perLine, data.Length);
            for (int j = i; j < end; j++)
            {
                sb.Append("   ");
                sb.Append(FormatDouble(data[j]));
            }
            sb.AppendLine();
        }
    }

    private static void WriteTextChunked(StringBuilder sb, string prefix, string[] data, int perLine)
    {
        for (int i = 0; i < data.Length; i += perLine)
        {
            sb.Append($"   {prefix}");
            int end = Math.Min(i + perLine, data.Length);
            for (int j = i; j < end; j++)
            {
                sb.Append("   \"");
                sb.Append(data[j]);
                sb.Append('"');
            }
            sb.AppendLine();
        }
    }

    private static string FormatDouble(double val) =>
        val.ToString("0.0000000000000000", CultureInfo.InvariantCulture);
}
