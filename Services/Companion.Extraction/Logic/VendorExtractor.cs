using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

public static class VendorExtractor
{
    private const string NonVendorPattern =
        @"\b(?:tax invoice|belastingfaktuur|receipt|vat|btw|date|total|invoice|quote|estimate)\b";
    private const string SupplierNamePattern = @"(?m)^[ \t]*(?<label>" + ReceiptFieldSelector.SupplierLabelPattern +
        @")\b(?:[ \t]+(?:name|naam)\b)?(?:[ \t]*[:=][ \t]*|[ \t]+|[ \t]*\r?\n[ \t]*)(?:[ \t]*\r?\n[ \t]*)?(?<name>[^\r\n]+)";
    private const string BuyerHeadingPattern = @"^[ \t]*" + ReceiptFieldSelector.CustomerLabelPattern + @"\b";
    private const string InlineBuyerPattern = @"\b" + ReceiptFieldSelector.CustomerLabelPattern + @"[ \t]*[:=]";
    private const string LinePattern = @"[^\r\n]+";
    private const string NonNameStartPattern = @"^\s*(?:vat|btw|reg\.?|no\.?|number|address|adres|tel|e-mail)\b";

    public static (string? Vendor, double Confidence) Extract(string? text)
    {
        var vendor = Select(text);
        return (vendor.Value, vendor.Value is null ? 0 : 0.6);
    }

    internal static ReceiptSource<string?> Select(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        foreach (Match match in Regex.Matches(text, SupplierNamePattern, ReceiptFieldSelector.Options))
        {
            var group = match.Groups["name"];
            var candidate = RemoveBuyerField(group.Value);
            if (!Regex.IsMatch(match.Groups["label"].Value, ReceiptFieldSelector.SupplierPartyPattern, ReceiptFieldSelector.Options) &&
                Regex.Matches(text[..match.Index], ReceiptFieldSelector.PartyHeadingPattern, ReceiptFieldSelector.Options)
                    .LastOrDefault() is { } heading && !heading.Groups["supplier"].Success)
                continue;
            if (IsVendorCandidate(candidate) && !Regex.IsMatch(candidate, NonNameStartPattern, ReceiptFieldSelector.Options) &&
                !Regex.IsMatch(candidate, BuyerHeadingPattern, ReceiptFieldSelector.Options) &&
                ReceiptSource.IsSafeValue(text, candidate, group.Index))
                return new(candidate, candidate, group.Index);
        }
        foreach (var line in Regex.Matches(text, LinePattern).Take(5))
        {
            if (Regex.IsMatch(line.Value, BuyerHeadingPattern, ReceiptFieldSelector.Options)) break;
            var candidate = RemoveBuyerField(line.Value);
            if (!IsVendorCandidate(candidate)) continue;
            if (Regex.IsMatch(candidate, NonVendorPattern, ReceiptFieldSelector.Options) ||
                !ReceiptSource.IsSafeValue(text, candidate, line.Index)) continue;
            return new(candidate, candidate, line.Index);
        }
        return default;
    }

    private static bool IsVendorCandidate(string candidate) =>
        candidate.Length is >= 3 and <= 255 && candidate.Count(char.IsLetter) >= 3;

    private static string RemoveBuyerField(string value)
    {
        var buyer = Regex.Match(value, InlineBuyerPattern, ReceiptFieldSelector.Options);
        return (buyer.Success ? value[..buyer.Index] : value).Trim();
    }
}
