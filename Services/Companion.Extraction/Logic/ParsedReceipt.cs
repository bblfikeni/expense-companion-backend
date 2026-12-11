using Companion.Extraction.Localization;

namespace Companion.Extraction.Logic;

public sealed record ParsedReceipt(
    string? Vendor, DateOnly? Date, long? TotalCents, long? VatAmountCents,
    string? VatNumber, string? VatClassification, bool? IsValidTaxInvoice,
    double VendorConfidence, double DateConfidence, double TotalConfidence,
    double VatAmountConfidence, double VatNumberConfidence, double DocumentValidityConfidence,
    string? InvoiceReference = null, string? SuggestedDocumentType = null)
{
    public DocumentClassification? DocumentClassification { get; init; }
    public long? SubtotalCents { get; init; }
    public string? Currency { get; init; }
    public string? PaymentMethod { get; init; }
    public IReadOnlyList<string>? ValidationFlags { get; init; }
    public IReadOnlyDictionary<string, ReceiptFieldEvidence>? FieldEvidence { get; init; }
    public IReadOnlyDictionary<string, double>? FieldConfidences { get; init; }
    public double? OverallConfidence { get; init; }
}
