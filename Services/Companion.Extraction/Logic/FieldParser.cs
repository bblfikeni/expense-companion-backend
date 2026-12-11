using Companion.Extraction.Configuration;
using Companion.Extraction.Localization;
using Companion.Extraction.Ocr;

namespace Companion.Extraction.Logic;

public static class FieldParser
{
    private const double MismatchConfidenceMultiplier = 0.5;
    private const string TotalVatMismatch = "TotalVatMismatch";
    private const string BuyerVatNumberPresent = "BuyerVatNumberPresent";
    private const string NoInvoiceNumber = "NoInvoiceNumber";
    private const string ForeignCurrency = "ForeignCurrency";

    public static ParsedReceipt Parse(string text, IReadOnlyCollection<OcrResult.OcrWordResult> tokens,
        DateOnly today, ExtractionOptions options)
    {
        var documentClassification = DocClassifier.ClassifyDocument(text, extractionOptions: options);
        var paymentProof = documentClassification.IsPaymentProof;
        var redact = documentClassification.SuppressesEvidence;
        var vendor = redact ? default : VendorExtractor.Select(text);
        var date = ReceiptFieldSelector.SelectDate(text, today, paymentProof);
        var credit = documentClassification.DocumentType == DocumentType.CreditNote;
        var total = paymentProof ? ReceiptFieldSelector.SelectPaidTotal(text)
            : Signed(ReceiptFieldSelector.SelectTotal(text, credit), credit);
        var subtotal = Signed(ReceiptFieldSelector.Subtotal(text), credit);
        var vat = paymentProof || redact ? default : Signed(VatAmountExtractor.SelectAmount(text), credit);
        var (vatNumber, buyerPresent) = paymentProof || redact
            ? default
            : ReceiptFieldSelector.SelectVatNumbers(text, vendor.Text is null ? -1 : vendor.Index);
        var invoiceReference = redact ? default : ReceiptFieldSelector.SelectInvoiceReference(text);
        var payment = ReceiptMetadata.Payment(text);
        var document = TaxInvoiceDetector.Select(text, documentClassification);

        var currencies = new[] { CurrencyOf(total), ReceiptMetadata.DeclaredCurrency(text), CurrencyOf(subtotal), CurrencyOf(vat) }
            .Where(candidate => candidate.Value is not null).ToArray();
        var currency = currencies.FirstOrDefault();
        var foreign = currencies.Any(candidate => candidate.Value != "ZAR");
        var comparableCurrencies = currencies.Select(candidate => candidate.Value).Distinct().Count() <= 1;
        var (classification, mismatch) = paymentProof
            ? (new ReceiptSource<string?>("Not_Claimable", null, -1), false)
            : redact ? default : VatClassifier.Evaluate(text, total.Value, subtotal.Value, vat.Value,
                date.Value ?? today, options, useStandardRate: !foreign, comparableCurrencies);

        var evidence = new Dictionary<string, ReceiptFieldEvidence>();
        var confidences = new Dictionary<string, double>();
        var lineTokens = ReceiptTokenConfidence.AlignToLines(text, tokens);
        void Score<T>(string field, ReceiptSource<T> source, bool penalize = false)
        {
            var match = ReceiptSource.Evidence(text, source.Text, source.Index);
            if (!redact && match is not null) evidence[field] = match;
            var sourceTokens = match is not null && lineTokens is not null ? lineTokens[match.LineIndex] : tokens;
            var confidence = ReceiptTokenConfidence.For(source.Text, sourceTokens);
            confidences[field] = mismatch && penalize ? confidence * MismatchConfidenceMultiplier : confidence;
        }

        Score(nameof(ParsedReceipt.Vendor), vendor);
        Score(nameof(ParsedReceipt.Date), date);
        Score(nameof(ParsedReceipt.TotalCents), total, penalize: true);
        Score(nameof(ParsedReceipt.VatAmountCents), vat, penalize: true);
        Score(nameof(ParsedReceipt.VatNumber), vatNumber);
        Score(nameof(ParsedReceipt.IsValidTaxInvoice), document);
        var overall = confidences.Values.Average();

        Score(nameof(ParsedReceipt.SubtotalCents), subtotal, penalize: true);
        Score(nameof(ParsedReceipt.InvoiceReference), invoiceReference);
        Score(nameof(ParsedReceipt.PaymentMethod), payment);
        Score(nameof(ParsedReceipt.Currency), currency);
        if (classification.Value is not null && classification.Text is null)
            classification = classification with { Text = vat.Text, Index = vat.Index };
        Score(nameof(ParsedReceipt.VatClassification), classification, penalize: true);

        var flags = new List<string>(documentClassification.Flags);
        if (mismatch) flags.Add(TotalVatMismatch);
        if (buyerPresent) flags.Add(BuyerVatNumberPresent);
        if (invoiceReference.Value is null) flags.Add(NoInvoiceNumber);
        if (foreign) flags.Add(ForeignCurrency);

        return new ParsedReceipt(vendor.Value, date.Value, total.Value, vat.Value, vatNumber.Value, classification.Value,
            document.Value,
            confidences[nameof(ParsedReceipt.Vendor)],
            confidences[nameof(ParsedReceipt.Date)],
            confidences[nameof(ParsedReceipt.TotalCents)],
            confidences[nameof(ParsedReceipt.VatAmountCents)],
            confidences[nameof(ParsedReceipt.VatNumber)],
            confidences[nameof(ParsedReceipt.IsValidTaxInvoice)],
            invoiceReference.Value, credit ? "credit_note" : null)
        {
            DocumentClassification = documentClassification,
            SubtotalCents = subtotal.Value,
            Currency = currency.Value == "$" ? null : currency.Value,
            PaymentMethod = payment.Value,
            ValidationFlags = flags,
            FieldEvidence = evidence,
            FieldConfidences = confidences,
            OverallConfidence = overall,
        };
    }

    private static ReceiptSource<long?> Signed(ReceiptSource<long?> source, bool credit)
    {
        if (credit && source.Value > 0) return source with { Value = -source.Value };
        return !credit && source.Value < 0 ? default : source;
    }

    private static ReceiptSource<string?> CurrencyOf(ReceiptSource<long?> amount) =>
        new(amount.Currency ?? AmountParser.ReadCurrency(amount.Text), amount.Text, amount.Index);
}
