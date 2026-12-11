using Companion.Extraction.Logic;

namespace Companion.Extraction.Localization;

public enum DocumentType
{
    Unknown,
    TaxInvoice,
    AbridgedTaxInvoice,
    Receipt,
    Quote,
    CardSlip,
    EftConfirmation,
    ProofOfPayment,
    CreditNote,
    Statement,
    DeliveryNoteOrOrder,
    BankStatement,
    DomainSlip,
}

public sealed record DocumentClassification(
    DocumentType DocumentType,
    double Confidence,
    IReadOnlyList<ReceiptFieldEvidence> EvidenceLines,
    bool? IsValidTaxInvoice,
    IReadOnlyList<string> Flags,
    bool RequiresReview,
    bool? VatClaimable,
    bool? RequiresVatNumber,
    bool? IsDuplicate,
    Guid? LinkCandidate)
{
    internal bool IsPaymentProof => DocumentType is DocumentType.CardSlip or DocumentType.EftConfirmation or DocumentType.ProofOfPayment;
    internal bool SuppressesEvidence => DocumentType is DocumentType.BankStatement or DocumentType.EftConfirmation;
}
