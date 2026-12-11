using System.Globalization;
using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

public static class AmountParser
{
    private static readonly string[] CommonCurrencyCodes = ["ZAR", "USD", "EUR", "GBP"];
    internal static readonly string CurrencyPattern = BuildCurrencyPattern();
    internal static readonly string ValuePattern =
        @"\(?[ \t]*[-−]?[ \t]*(?:" + CurrencyPattern + @"[ \t]*)?[-−]?[ \t]*" + NumericOcr.Digit +
        "(?:[" + NumericOcr.Digits + @" ,.\u00A0\u202F]*" + NumericOcr.Digit + @")?[ \t]*(?:" +
        CurrencyPattern + @"[ \t]*)?[-−]?[ \t]*\)?";
    private static readonly string SignedAmountPattern =
        @"^(?<open>\()?[ \t]*(?<leading>[-−])?[ \t]*(?:(?<currency>" + CurrencyPattern +
        @")[ \t]*)?(?<afterCurrency>[-−])?[ \t]*(?<amount>" + NumericOcr.Digit + "[" + NumericOcr.Digits +
        @" ,.]*?)[ \t]*(?:(?<suffixCurrency>" + CurrencyPattern + @")[ \t]*)?(?<trailing>[-−])?[ \t]*(?<close>\))?$";
    private const string WholeAmountPattern = @"^(?:[0-9]+|[0-9]{1,3}(?:[ ,.][0-9]{3})+)$";
    private const string FractionPattern = @"^[0-9]{2}$";
    private const string SplitCentsPattern = @"^(?<whole>[0-9]{1,3}(?: [0-9]{3})*) (?<cents>[0-9]{2})$";

    private static string BuildCurrencyPattern()
    {
        var codes = CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Where(culture => culture.Name.Length != 0)
            .Select(culture => new RegionInfo(culture.Name).ISOCurrencySymbol)
            .Where(code => code.Length == 3 && code != "XXX" && code.All(char.IsAsciiLetterUpper))
            .Concat(CommonCurrencyCodes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return @"(?:US\$|[€£$]|" + string.Join('|', codes) + "|R)";
    }

    internal static string? ReadCurrency(string? value)
    {
        if (value is null) return null;
        var match = Regex.Match(value.Trim(), SignedAmountPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var symbol = (match.Groups["currency"].Success ? match.Groups["currency"] : match.Groups["suffixCurrency"]).Value;
        return symbol.ToUpperInvariant() switch
        {
            "" => null, "R" => "ZAR", "€" => "EUR", "£" => "GBP", "US$" => "USD", _ => symbol.ToUpperInvariant(),
        };
    }

    public static long? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var amount = Regex.Match(value.Trim().Replace('\u00A0', ' ').Replace('\u202F', ' '),
            SignedAmountPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!amount.Success || amount.Groups["open"].Success != amount.Groups["close"].Success ||
            amount.Groups["currency"].Success && amount.Groups["suffixCurrency"].Success) return null;
        var signCount = new[] { "open", "leading", "afterCurrency", "trailing" }
            .Count(group => amount.Groups[group].Success);
        if (signCount > 1) return null;
        var text = NumericOcr.NormalizeValue(amount.Groups["amount"].Value.TrimEnd());
        var splitCents = Regex.Match(text, SplitCentsPattern, RegexOptions.CultureInvariant);
        if (splitCents.Success) text = splitCents.Groups["whole"].Value + "." + splitCents.Groups["cents"].Value;

        var lastSeparator = Math.Max(text.LastIndexOf('.'), text.LastIndexOf(','));
        var hasDecimals = lastSeparator >= 0 && text.Length - lastSeparator - 1 == 2;
        var whole = hasDecimals ? text[..lastSeparator] : text;
        var fraction = hasDecimals ? text[(lastSeparator + 1)..] : "00";
        if (!Regex.IsMatch(whole, WholeAmountPattern, RegexOptions.CultureInvariant)
            || !Regex.IsMatch(fraction, FractionPattern, RegexOptions.CultureInvariant)) return null;
        var digits = whole.Replace(" ", "").Replace(",", "").Replace(".", "") + fraction;
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var cents)
            ? signCount == 1 ? -cents : cents
            : null;
    }
}
