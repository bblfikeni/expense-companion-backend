using Companion.Extraction.Localization;

namespace Companion.Extraction.Logic;

public static class TaxInvoiceDetector
{
    public static bool? Detect(string? text) => DocClassifier.ClassifyDocument(text).IsValidTaxInvoice;

    internal static ReceiptSource<bool?> Select(string text, DocumentClassification classification)
    {
        var source = classification.EvidenceLines.FirstOrDefault();
        if (source is null) return new(classification.IsValidTaxInvoice, null, -1);

        var offset = 0;
        for (var line = 0; line < source.LineIndex; line++)
            offset = text.IndexOf('\n', offset) + 1;
        return new(classification.IsValidTaxInvoice, source.MatchedText, offset);
    }
}
