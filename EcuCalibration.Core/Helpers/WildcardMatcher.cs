using System.Text.RegularExpressions;

namespace Mse8EcuSimulator.Helpers;

public static class WildcardMatcher
{
    public static bool IsMatch(string? text, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        if (string.IsNullOrEmpty(text)) return false;

        string regexPattern = "^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*");
        return Regex.IsMatch(text, regexPattern, RegexOptions.IgnoreCase);
    }
}
