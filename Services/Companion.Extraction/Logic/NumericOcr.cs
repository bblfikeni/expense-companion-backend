using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

internal static class NumericOcr
{
    internal const string Digit = "[0-9OolLSsBb]";
    internal const string Digits = "0-9OolLSsBb";
    private const string TokenPattern = @"(?<![\p{L}\p{N}])(?=[" + Digits + ".,/-]*[0-9])" + Digit +
        "(?:[" + Digits + ".,/-]*" + Digit + @")?(?![\p{L}\p{N}])";
    private const string ValuePattern = "^[" + Digits + @" .,\t-]+$";

    internal static string Normalize(string value) => Regex.Replace(value, TokenPattern, match =>
        CorrectDigits(match.Value));

    internal static string NormalizeValue(string value) =>
        value.Any(char.IsAsciiDigit) && Regex.IsMatch(value, ValuePattern) ? CorrectDigits(value) : value;

    private static string CorrectDigits(string value) =>
        string.Concat(value.Select(character => character switch
        {
            'O' or 'o' => '0',
            'l' or 'L' => '1',
            'S' or 's' => '5',
            'B' or 'b' => '8',
            _ => character,
        }));
}
