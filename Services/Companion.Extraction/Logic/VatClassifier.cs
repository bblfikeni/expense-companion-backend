using System.Globalization;
using System.Text.RegularExpressions;
using Companion.Extraction.Configuration;

namespace Companion.Extraction.Logic;

public static class VatClassifier
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ZeroRatedPattern = @"\b(?:zero[ -]rated|nulkoers)\b|(?m)^[ \t]*(?:(?:vat|btw)[ \t]*[:=@]?[ \t]*)?(?:0(?:[.,]0+)?[ \t]*%|nil)(?=[ \t]*$|[ \t]+(?:vat|btw)\b|[ \t]+[R0-9])";
    private const string ExemptPattern = @"\b(?:exempt|vrygestel)\b";
    private const string NonVatPattern = @"\b(?:non[ -]vat|not[ \t]+vat[ \t]+registered)\b";
    private const string StandardRatedPattern = @"\bstandard[ -]rated\b";
    private const string PercentagePattern = @"(?<percent>[0-9]{1,2}(?:[.,][0-9]{1,2})?)[ \t]*%";
    private const string VatRatePattern = @"\b(?:vat|btw)[ \t]*[@:=]?[ \t]*" + PercentagePattern + "|" + PercentagePattern + @"[ \t]+(?:vat|btw)\b";

    public static (string? Classification, bool IsConsistent) Classify(
        string? text, long? totalCents, long? vatCents, ExtractionOptions options)
    {
        var rate = EffectiveRate(options, DateOnly.FromDateTime(DateTime.UtcNow));
        return Classify(text ?? "", totalCents, vatCents, rate, options.VatToleranceCents).Result;
    }

    public static (string? Classification, bool IsConsistent) Classify(
        string? text, long? totalCents, long? vatCents, long toleranceCents = 5) =>
        Classify(text, totalCents, vatCents, new ExtractionOptions { VatToleranceCents = toleranceCents });

    internal static (ReceiptSource<string?> Classification, bool Mismatch) Evaluate(
        string text, long? total, long? subtotal, long? vat, DateOnly date, ExtractionOptions options,
        bool useStandardRate, bool comparableCurrencies)
    {
        var rate = useStandardRate ? EffectiveRate(options, date) : null;
        var (result, evidence) = Classify(text, Magnitude(total), Magnitude(vat), rate, options.VatToleranceCents);
        var mismatch = comparableCurrencies && total is { } gross && vat is { } tax &&
            (subtotal is { } net && Math.Abs((decimal)gross - net - tax) > options.VatToleranceCents ||
             rate is { } standard &&
             (result.Classification?.StartsWith("Standard_", StringComparison.Ordinal) == true
                 ? Math.Abs(Math.Abs((decimal)gross) - Math.Abs((decimal)tax) * (100m + standard) / standard) > options.VatToleranceCents
                 : !result.IsConsistent));
        var classification = evidence.Success
            ? new ReceiptSource<string?>(result.Classification, evidence.Value.Trim(), evidence.Index)
            : new ReceiptSource<string?>(result.Classification, null, -1);
        return (classification, mismatch);
    }

    private static long? Magnitude(long? cents) => cents is { } value && value != long.MinValue ? Math.Abs(value) : null;

    private static decimal? EffectiveRate(ExtractionOptions options, DateOnly date) =>
        options.StandardVatRates?.Where(rate => rate.Percent is > 0 and <= 100 &&
                (rate.EffectiveFrom is null || rate.EffectiveFrom <= date))
            .Reverse()
            .OrderByDescending(rate => rate.EffectiveFrom)
            .Select(rate => (decimal?)rate.Percent).FirstOrDefault();

    private static ((string? Classification, bool IsConsistent) Result, Match Evidence) Classify(
        string text, long? total, long? vat, decimal? rate, long tolerance)
    {
        if (tolerance < 0) throw new ArgumentOutOfRangeException(nameof(tolerance));
        var zero = Regex.Match(text, ZeroRatedPattern, Options);
        var exempt = Regex.Match(text, ExemptPattern, Options);
        var nonVat = Regex.Match(text, NonVatPattern, Options);
        var standard = Regex.Match(text, StandardRatedPattern, Options);
        var rateMatch = Regex.Match(text, VatRatePattern, Options);
        var printedRate = rateMatch.Success && decimal.TryParse(rateMatch.Groups["percent"].Value.Replace(',', '.'),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent) ? percent : (decimal?)null;
        var expected = rate is { } percentage && total >= 0 ? (decimal?)total * percentage / (100m + percentage) : null;
        var consistent = total >= 0 && vat >= 0 && (expected is null || vat <= expected + tolerance);

        if (nonVat.Success) return ((vat is null or 0 ? "Not_Claimable" : null, consistent), nonVat);
        if (zero.Success || exempt.Success)
            return (((vat is null or 0) && zero.Success != exempt.Success ? zero.Success ? "Zero_Rated" : "Exempt" : null,
                consistent), zero.Success ? zero : exempt);
        if (rate is null) return ((null, consistent), Match.Empty);
        var rateLabel = "Standard_" + rate.Value.ToString("0.##", CultureInfo.InvariantCulture);
        if (standard.Success || printedRate == rate)
            return ((rateLabel, consistent), standard.Success ? standard : rateMatch);
        if (!consistent || expected is null || vat is null) return ((null, consistent), Match.Empty);
        return ((Math.Abs(vat.Value - expected.Value) <= tolerance ? rateLabel : null, true), Match.Empty);
    }
}
