using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

public static class ReceiptFieldSelector
{
    internal const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ValueSeparator = @"[ \t]*[:=]?[ \t]*(?:\r?\n[ \t]*)?";
    private const string SameLineSeparator = @"[ \t]*[:=]?[ \t]*";
    private static readonly string NextLineSeparator = @"\r?\n(?:[ \t]*(?:(?<currency>" + AmountParser.CurrencyPattern +
        @")|[-=*_]+)?[ \t]*\r?\n)?[ \t]*";
    private const string LineStart = @"(?m)^[ \t]*";
    private const string LineEnd = @"[ \t]*\r?$";
    private const string InvoiceDateLabelPattern =
        @"\b(?:(?:invoice|transaction|receipt|purchase|sale)[ \t]+date|date[ \t]+(?:of[ \t]+purchase|issued)|tax[ \t]+point|faktuurdatum|transaksiedatum|aankoopdatum|datum)\b";
    private const string InvoiceDatePattern = InvoiceDateLabelPattern + ValueSeparator + "(" + DateParser.ValuePattern + ")";
    private const string PaymentDatePattern =
        LineStart + @"(?:(?:payment|transfer|transaction)[ \t]+date|date[ \t]+(?:paid|of[ \t]+payment)|betaaldatum|betalingsdatum|transaksiedatum|date|datum)\b" +
        ValueSeparator + "(" + DateParser.ValuePattern + ")";
    private const string OtherDateLabelPattern =
        @"\b(?:due|expiry|expiration|delivery|payment|vervaldatum|afleweringsdatum|betaaldatum)\b";
    internal const string SupplierPartyLabelPattern =
        @"(?:supplier|vendor|merchant|seller|verskaffer|verkoper|sold[ \t]+by)";
    internal const string SupplierLabelPattern = "(?:" + SupplierPartyLabelPattern +
        @"|trading[ \t]+as|t/a|registered[ \t]+name)";
    internal const string CustomerLabelPattern =
        @"(?:customer|buyer|purchaser|recipient|bill[ \t]+to|sold[ \t]+to|klant|kli[eë]nt|koper)";
    internal const string PartyHeadingPattern = LineStart + "(?<supplier>" + SupplierPartyLabelPattern + @")\b|^[ \t]*" + CustomerLabelPattern + @"\b";
    internal const string SupplierPartyPattern = "^" + SupplierPartyLabelPattern + "$";
    private const string VatNumberLabel =
        @"(?:(?:vat|btw)[ \t]*(?:[-\u2010\u2011][ \t]*)?(?:(?:reg(?:istration)?\.?|registrasie|vendor)[ \t]*)?(?:number|no\.?|nr\.?|nommer|#)|vendor[ \t]+(?:number|no\.?|#))";
    private const string VatPartyLabel = "(?:" + SupplierPartyLabelPattern + "|" + CustomerLabelPattern + @")[ \t]*[:=-]?[ \t]*";
    private const string VatNumberPattern = @"(?m)(?:^[ \t]*|(?<!\S)(?=" + VatPartyLabel + VatNumberLabel +
        "))(?:(?<party>" + SupplierPartyLabelPattern + "|" + CustomerLabelPattern +
        @")[ \t]*[:=-]?[ \t]*)?" + VatNumberLabel + ValueSeparator + "(?<number>" + NumericOcr.Digit +
        "(?:[ \t-]*" + NumericOcr.Digit + "){9})(?=" + LineEnd + @"|[ \t]+" + VatPartyLabel + VatNumberLabel + ")";
    private const string ReferenceValuePattern = @"([A-Z0-9][A-Z0-9._/-]{0,254})";
    private const string InvoiceReferencePattern = LineStart +
        @"(?:(?:invoice|inv\.?|receipt|slip|transaction|credit[ \t]+(?:note|memo)|refund)[ \t]*(?:number|no\.?|nr\.?|#|reference)|(?:faktuur|kwitansie|kredietnota|strokie)[ \t]*(?:nommer|nr\.?))" +
        ValueSeparator + ReferenceValuePattern + LineEnd;
    private const string GeneralReferencePattern = LineStart + @"(?:reference|verwysing)(?:[ \t]+(?:number|no\.?|nommer))?" +
        ValueSeparator + ReferenceValuePattern + LineEnd;
    private const string DetailedTotalLabels =
        @"grand[ \t]+total|invoice[ \t]+total|sale[ \t]+total|total[ \t]+\(?incl(?:\.|uding)?[ \t]+vat\)?|totaal[ \t]+inkl\.?[ \t]+btw|groottotaal|faktuurtotaal";
    private const string TotalLabels = @"total(?:[ \t]+amount)?|totaal";
    private const string PayableTotalLabels =
        @"total[ \t]+(?:due|payable)|amount[ \t]+(?:due|payable)|balance[ \t]+due|(?:totaal|bedrag)[ \t]+(?:betaalbaar|verskuldig)";
    private const string PaidTotalLabels =
        @"amount[ \t]+paid|payment[ \t]+amount|amount[ \t]+transferred|bedrag[ \t]+betaal|betalingsbedrag";
    private const string SubtotalLabels =
        @"sub[ \t]*total|subtotaal|net[ \t]+(?:amount|total)|(?:total|subtotal)[ \t]+excl(?:\.|uding)?[ \t]+vat|totaal[ \t]+ekskl\.?[ \t]+btw";
    private static readonly string[] TotalLabelGroups = [DetailedTotalLabels, TotalLabels, PayableTotalLabels];
    private const string SummaryVatColumn = @"(?:vat|btw|tax)";
    private const string SummaryTotalColumn = @"(?:total|totaal)";
    private const string SummaryColumnsPattern =
        @"(?m)^[ \t]*(?<subtotal>(?:sub[ \t]*total|subtotaal)[ \t]+)?(?:(?<vatFirst>" +
        SummaryVatColumn + @"[ \t]+" + SummaryTotalColumn + ")|" + SummaryTotalColumn + @"[ \t]+" +
        SummaryVatColumn + @")[ \t]*\r?\n(?<values>[^\r\n]+)";
    private const string ColumnSpacingPattern = @"(?:[ \t]*\t[ \t]*| {2,})";
    private const string SingleSpacingPattern = @"[ \t]+";
    private const string LinePattern = @"[^\r\n]+";

    public static (string? Evidence, long? Value) Total(string text, bool credit = false)
    {
        var result = SelectTotal(text, credit);
        return (result.Text, result.Value);
    }

    internal static ReceiptSource<long?> SelectTotal(string text, bool credit)
    {
        foreach (var separated in new[] { false, true })
        {
            foreach (var labels in TotalLabelGroups)
            {
                if (!separated && labels == PayableTotalLabels &&
                    SummaryColumns(text) is { } summary && IsTotal(summary.Total.Value!.Value, credit))
                    return summary.Total;
                var total = Amounts(text, labels, separated).Reverse()
                    .FirstOrDefault(candidate => IsTotal(candidate.Value!.Value, credit));
                if (total.Value.HasValue) return total;
            }
        }
        return default;
    }

    internal static ReceiptSource<long?> SelectPaidTotal(string text)
    {
        foreach (var separated in new[] { false, true })
        {
            var paid = Amounts(text, PaidTotalLabels, separated).LastOrDefault(candidate => IsTotal(candidate.Value!.Value, false));
            if (paid.Value.HasValue) return paid;
        }

        return SelectTotal(text, credit: false);
    }

    internal static ReceiptSource<long?> Subtotal(string text)
    {
        foreach (var separated in new[] { false, true })
        {
            var subtotal = Amounts(text, SubtotalLabels, separated).LastOrDefault();
            if (subtotal.Value.HasValue) return subtotal;
        }
        return SummaryColumns(text)?.Subtotal ?? default;
    }

    internal static IEnumerable<ReceiptSource<long?>> Amounts(string text, string labels, bool separated)
    {
        var afterLabel = separated
            ? SameLineSeparator + "(?:(?<currency>" + AmountParser.CurrencyPattern + @")[ \t]*)?" + NextLineSeparator
            : SameLineSeparator;
        var pattern = LineStart + "(?:" + labels + ")" + afterLabel + "(?<value>" + AmountParser.ValuePattern + ")" + LineEnd;
        foreach (Match match in Regex.Matches(text, pattern, Options))
        {
            var capture = match.Groups["value"];
            var evidence = capture.Value.Trim();
            var currency = match.Groups["currency"];
            if (currency.Captures.Count > 1) continue;
            var candidate = currency.Success ? currency.Value + " " + evidence : evidence;
            if (AmountParser.Parse(candidate) is { } value)
                yield return new ReceiptSource<long?>(value, evidence, capture.Index, AmountParser.ReadCurrency(candidate));
        }
    }

    private static bool IsTotal(long value, bool credit) =>
        value is > 0 and <= 999_999_999_999 || credit && value is < 0 and >= -999_999_999_999;

    public static (string? Evidence, DateOnly? Value) Date(string text, DateOnly today)
    {
        var date = SelectDate(text, today);
        return (date.Text, date.Value);
    }

    internal static ReceiptSource<DateOnly?> SelectDate(string text, DateOnly today, bool paymentProof = false)
    {
        var datePattern = paymentProof ? PaymentDatePattern : InvoiceDatePattern;
        foreach (Match match in Regex.Matches(text, datePattern, Options))
        {
            var group = match.Groups[1];
            if (DateParser.Parse(group.Value, today) is { } date)
                return new(date, group.Value, group.Index);
        }

        var nextLineBelongsToOtherDate = false;
        foreach (Match line in Regex.Matches(text, LinePattern))
        {
            var otherDate = Regex.IsMatch(line.Value, OtherDateLabelPattern, Options);
            var dates = Regex.Matches(line.Value, DateParser.ValuePattern, Options);
            if (!otherDate && !nextLineBelongsToOtherDate)
            {
                foreach (Match match in dates)
                    if (DateParser.Parse(match.Value, today) is { } date)
                        return new(date, match.Value, line.Index + match.Index);
            }
            nextLineBelongsToOtherDate = otherDate && dates.Count == 0;
        }
        return default;
    }

    public static string? VatNumber(string text) => SelectVatNumbers(text).Supplier.Value;

    internal static (ReceiptSource<string?> Supplier, bool BuyerPresent) SelectVatNumbers(string text, int vendorIndex = -1)
    {
        var headings = Regex.Matches(text, PartyHeadingPattern, Options);
        var candidates = new List<(ReceiptSource<string?> Source, bool? Supplier, int Distance, bool Explicit)>();
        var headingIndex = 0;
        Match? section = null;
        foreach (Match match in Regex.Matches(text, VatNumberPattern, Options))
        {
            while (headingIndex < headings.Count && headings[headingIndex].Index <= match.Index)
                section = headings[headingIndex++];
            var capture = match.Groups["number"];
            var number = VatNumberValidator.Normalize(capture.Value);
            if (number is null || !ReceiptSource.IsSafeValue(text, capture.Value, capture.Index)) continue;
            var party = match.Groups["party"];
            bool? ownedBySupplier = party.Success ? Regex.IsMatch(party.Value, SupplierPartyPattern, Options) :
                section?.Groups["supplier"].Success;
            var anchor = ownedBySupplier == true && section is not null ? section.Index : vendorIndex;
            var distance = anchor < 0 ? int.MaxValue : Math.Abs(capture.Index - anchor);
            candidates.Add((new(number, capture.Value, capture.Index), ownedBySupplier, distance, party.Success));
        }

        var distinct = candidates.Select(candidate => candidate.Source.Value).Distinct().Count();
        var buyer = candidates.Any(candidate => candidate.Supplier == false) || distinct > 1;
        var supplier = candidates.Where(candidate => candidate.Supplier == true)
            .OrderByDescending(candidate => candidate.Explicit).ThenBy(candidate => candidate.Distance)
            .Select(candidate => candidate.Source).FirstOrDefault();
        if (supplier.Value is not null) return (supplier, buyer);

        var unlabelled = candidates.Where(candidate => candidate.Supplier is null)
            .OrderBy(candidate => candidate.Distance).ToArray();
        if (unlabelled.Length == 0) return (default, buyer);
        if (unlabelled.Select(candidate => candidate.Source.Value).Distinct().Count() == 1)
            return (unlabelled[0].Source, buyer);

        // A VAT number in the vendor header can break a tie. Leave ambiguous numbers blank.
        var closest = unlabelled[0];
        if (vendorIndex < 0 || closest.Source.Index < vendorIndex ||
            text.AsSpan(vendorIndex, closest.Source.Index - vendorIndex).Count('\n') > 3 ||
            unlabelled.Any(candidate => candidate.Distance == closest.Distance && candidate.Source.Value != closest.Source.Value))
            return (default, buyer);
        return (closest.Source, buyer);
    }

    public static string? InvoiceReference(string text) => SelectInvoiceReference(text).Value;

    internal static ReceiptSource<string?> SelectInvoiceReference(string text)
    {
        foreach (var pattern in new[] { InvoiceReferencePattern, GeneralReferencePattern })
        {
            foreach (Match match in Regex.Matches(text, pattern, Options))
            {
                var group = match.Groups[1];
                var value = group.Value;
                if (pattern == GeneralReferencePattern && !value.Any(char.IsAsciiDigit)) continue;
                if (ReceiptSource.IsSafeValue(text, value, group.Index)) return new(value, value, group.Index);
            }
        }
        return default;
    }

    public static string? VatAmount(string text) => VatAmountExtractor.Select(text).Evidence;

    internal static ReceiptSource<long?> SummaryVat(string text) => SummaryColumns(text)?.Vat ?? default;

    private static (ReceiptSource<long?> Vat, ReceiptSource<long?> Total, ReceiptSource<long?> Subtotal)? SummaryColumns(string text)
    {
        foreach (var match in Regex.Matches(text, SummaryColumnsPattern, Options).Reverse())
        {
            var count = match.Groups["subtotal"].Success ? 3 : 2;
            var capture = match.Groups["values"];
            var line = capture.Value.Trim();
            var cells = Regex.Split(line, ColumnSpacingPattern);
            if (cells.Length != count) cells = Regex.Split(line, SingleSpacingPattern);
            if (cells.Length != count || cells.Any(cell => AmountParser.Parse(cell) is null)) continue;
            var vatFirst = match.Groups["vatFirst"].Success;
            var vat = cells[vatFirst ? ^2 : ^1];
            var total = cells[vatFirst ? ^1 : ^2];
            return (new(AmountParser.Parse(vat), vat, capture.Index), new(AmountParser.Parse(total), total, capture.Index),
                count == 3 ? new(AmountParser.Parse(cells[0]), cells[0], capture.Index) : default);
        }
        return null;
    }
}
