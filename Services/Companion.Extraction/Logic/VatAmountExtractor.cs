namespace Companion.Extraction.Logic;

public static class VatAmountExtractor
{
    private const string PercentagePattern = @"(?:@[ \t]*)?" + NumericOcr.Digit + "{1,2}" +
        @"(?:[.,]" + NumericOcr.Digit + @"{1,2})?[ \t]*%";
    private const string LabelPattern =
        @"(?:total[ \t]+(?:vat|btw)|output[ \t]+vat|tax(?:[ \t]+amount)?|(?:vat|btw)\b(?:[ \t]+(?:amount|bedrag))?)";
    private const string VatAmountLabels = @"(?:" + PercentagePattern + @"[ \t]+" + LabelPattern +
        "|" + LabelPattern + @"(?:[ \t]*" + PercentagePattern + ")?)";

    public static long? Extract(string? text) => SelectAmount(text).Value;

    internal static (string? Evidence, long? Value) Select(string? text)
    {
        var amount = SelectAmount(text);
        return (amount.Text, amount.Value);
    }

    internal static ReceiptSource<long?> SelectAmount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        var amount = ReceiptFieldSelector.Amounts(text, VatAmountLabels, separated: false).FirstOrDefault();
        if (amount.Value.HasValue) return amount;
        amount = ReceiptFieldSelector.SummaryVat(text);
        if (amount.Value.HasValue) return amount;
        return ReceiptFieldSelector.Amounts(text, VatAmountLabels, separated: true).FirstOrDefault();
    }
}
