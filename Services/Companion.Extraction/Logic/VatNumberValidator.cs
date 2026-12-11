using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

public static class VatNumberValidator
{
    private const string SeparatorPattern = @"[\s-]+";

    public static bool IsValid(string? value) => Normalize(value) is not null;

    internal static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var digits = Regex.Replace(NumericOcr.NormalizeValue(value), SeparatorPattern, "");
        return digits.Length == 10 && digits[0] == '4' && digits.All(char.IsAsciiDigit) ? digits : null;
    }
}
