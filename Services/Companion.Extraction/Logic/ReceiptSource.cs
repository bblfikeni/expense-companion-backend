using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

internal readonly record struct ReceiptSource<T>(T Value, string? Text, int Index, string? Currency = null);

internal static class ReceiptSource
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string SensitiveLabelPattern =
        @"\b(?:pan|(?:card|account|acct|acc|rekening|kaart)[ \t]*(?:number|no\.?|nr\.?|nommer|#)|(?:bank|beneficiary)[ \t]+account|(?:last|ending(?:[ \t]+in)?)[ \t]*(?:four|4|\d{4})|cvv|cvc|iban)\b|\b(?:account|acct|rekening)\s*[:=]|\b(?:visa|mastercard|maestro|amex|card)[ \t]*(?:ending\b|[:=]?[ \t]+[0-9]{4}\b)";
    private const string SensitiveNumberPattern =
        @"(?<![0-9])(?:[0-9][ \t-]*){12,19}(?![0-9])|[*x•●]{2,}[ \t-]*[0-9]{2,4}\b";
    private const string BareAccountPattern = @"^[ \t]*(?:[0-9][ \t-]*){4,19}$";

    internal static ReceiptFieldEvidence? Evidence(string document, string? matched, int index)
    {
        if (matched is null || index < 0 || index >= document.Length) return null;
        var indexOfLineStart = index == 0 ? 0 : document.LastIndexOf('\n', index - 1) + 1;
        var lineEnd = document.IndexOf('\n', index);
        if (lineEnd < 0) lineEnd = document.Length;
        var line = document[indexOfLineStart..lineEnd];
        var previousEnd = indexOfLineStart - 1;
        var previousStart = previousEnd > 0 ? document.LastIndexOf('\n', previousEnd - 1) + 1 : 0;
        var previous = previousEnd >= 0 ? document[previousStart..previousEnd] : "";
        var sensitive = Regex.IsMatch(line, SensitiveLabelPattern, Options) ||
                        Regex.IsMatch(NumericOcr.Normalize(line), SensitiveNumberPattern, Options) ||
                        Regex.IsMatch(NumericOcr.Normalize(line).TrimEnd('\r'), BareAccountPattern) &&
                        Regex.IsMatch(previous, SensitiveLabelPattern, Options) ||
                        Regex.IsMatch(matched, SensitiveLabelPattern, Options) ||
                        Regex.IsMatch(NumericOcr.Normalize(matched), SensitiveNumberPattern, Options);
        var lineIndex = document.AsSpan(0, index).Count('\n');
        return new ReceiptFieldEvidence(lineIndex, sensitive ? null : matched);
    }

    internal static bool IsSafeValue(string document, string value, int index) =>
        Evidence(document, value, index)?.MatchedText is not null;
}
