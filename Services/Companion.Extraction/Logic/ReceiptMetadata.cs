using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

internal static class ReceiptMetadata
{
    private static readonly string CurrencyLabel = @"(?m)^[ \t]*(?:currency|geldeenheid)[ \t]*[:=]?[ \t]*(" + AmountParser.CurrencyPattern + @")[ \t]*\r?$";
    private const string CashPattern = @"cash|kontant";
    private const string CardPattern = @"(?:credit[ \t]+|debit[ \t]+)?card|visa|mastercard|maestro|amex|kaart";
    private const string EftPattern = @"eft|bank[ \t]+transfer|electronic[ \t]+funds?[ \t]+transfer|bankoorplasing";
    private const string PaymentPattern =
        @"(?m)^[ \t]*(?:(?<label>payment[ \t]+method|paid[ \t]+by|tender[ \t]+type|betaalmetode)[ \t]*[:=]?[ \t]*)?" +
        "(?:(?<cash>" + CashPattern + ")|(?<card>" + CardPattern + ")|(?<eft>" + EftPattern + @"))\b";

    internal static ReceiptSource<string?> DeclaredCurrency(string text)
    {
        var match = Regex.Match(text, CurrencyLabel, ReceiptFieldSelector.Options);
        if (!match.Success) return default;
        var group = match.Groups[1];
        return new(AmountParser.ReadCurrency(group.Value + " 0"), group.Value, group.Index);
    }

    internal static ReceiptSource<string?> Payment(string text)
    {
        var matches = Regex.Matches(text, PaymentPattern, ReceiptFieldSelector.Options);
        var explicitMethod = matches.Any(match => match.Groups["label"].Success);
        var candidates = matches.Where(match => !explicitMethod || match.Groups["label"].Success)
            .Select(match =>
            {
                var group = new[] { "cash", "card", "eft" }.First(name => match.Groups[name].Success);
                var value = group switch { "cash" => "Cash", "card" => "Card", _ => "EFT" };
                return new ReceiptSource<string?>(value, match.Groups[group].Value, match.Groups[group].Index);
            }).ToArray();
        return candidates.Select(candidate => candidate.Value).Distinct().Count() == 1 ? candidates[0] : default;
    }
}
