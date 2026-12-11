namespace Companion.Extraction.Localization;

/// <summary>
/// Configurable rules for document type classification.
/// All patterns are case-insensitive and applied to OCR text.
/// </summary>
public class DocClassifierOptions
{
    // UNVERIFIED against current SARS VAT guidance. These are OCR cues for document review.
    public Dictionary<DocumentType, string[]>? DocumentHeadings { get; set; } = new()
    {
        [DocumentType.AbridgedTaxInvoice] = ["Abridged Tax Invoice", "Verkorte Belastingfaktuur"],
        [DocumentType.Receipt] = ["Invoice", "Receipt", "Cash Receipt", "Till Receipt", "Till Slip", "Cash Sale",
            "Sales Receipt", "Tax Receipt", "Faktuur", "Kwitansie", "Kasstrokie", "Kontantverkoping", "Official Receipt"],
        [DocumentType.Quote] = ["Quote", "Quotation", "Estimate", "Pro-forma", "Proforma", "Kwotasie",
            "Prysopgawe", "Skatting", "Pro-forma Faktuur"],
        [DocumentType.EftConfirmation] = ["EFT Confirmation", "EFT Payment Confirmation", "Payment Advice", "Betalingsadvies",
            "EFT Transfer", "Bankoorplasing", "Instant Money"],
        [DocumentType.CardSlip] = ["Card Slip", "Card Machine Slip", "Cardholder Copy", "Customer Copy", "Merchant Copy"],
        [DocumentType.ProofOfPayment] = ["Proof of Payment", "Payment Confirmation", "Bewys van Betaling", "Betalingsbewys"],
        [DocumentType.CreditNote] = ["Credit Note", "Credit Memo", "Kredietnota", "Refund", "Return Receipt", "Terugbetalingsbewys"],
        [DocumentType.Statement] = ["Statement", "Rekening", "Account Summary", "Rekeningstaat"],
        [DocumentType.DeliveryNoteOrOrder] = ["Delivery Note", "Packing Slip", "Purchase Order", "Order Confirmation",
            "Afleweringsnota", "Pakstrokie", "Aankoopbestelling", "Bestellingsbevestiging"],
        [DocumentType.BankStatement] = ["Bank Statement", "Bank Account Statement", "Current Account Statement",
            "Savings Account Statement", "Bankstaat", "Bankrekeningstaat"],
        [DocumentType.DomainSlip] = ["Fuel Receipt", "Fuel Slip", "Fuel Sale", "Brandstofstrokie", "Toll Receipt", "Toll Slip",
            "Toll Plaza", "Tolstrokie", "Parking Ticket", "Parking Receipt", "Parkeerstrokie", "Ride Receipt", "Trip Receipt",
            "Ritkwitansie"],
    };

    public Dictionary<DocumentType, string[]>? SupportingCues { get; set; } = new()
    {
        [DocumentType.EftConfirmation] = ["Bankoorplasing", "Beneficiary", "Begunstigde", "Payment Reference",
            "Betalingsverwysing", "Transaction Successful", "Transaksie Suksesvol", "Instant Money"],
        [DocumentType.CardSlip] = ["Cardholder", "Kaarthouer", "PIN Verified", "Contactless", "Kontakloos",
            "Customer Copy", "Merchant Copy", "Yoco", "iKhokha", "SumUp", "SnapScan", "Zapper"],
        [DocumentType.BankStatement] = ["Opening Balance", "Closing Balance", "Available Balance", "Beginsaldo", "Eindsaldo"],
        [DocumentType.DomainSlip] = ["Fuel Grade", "Petrol", "Diesel", "Litres", "Parking Duration", "Toll Plaza", "Trip Fare"],
    };

    /// <summary>Keywords for Tax Invoice (English + Afrikaans).</summary>
    public HashSet<string> TaxInvoiceKeywords { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tax Invoice", "Belastingfaktuur", "fiscal invoice", "official receipt", "receipt tax"
    };

    /// <summary>Keywords for Pro-forma/Quote/Estimate.</summary>
    public HashSet<string> NonTaxKeywords { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Pro-forma", "Proforma", "Quote", "Estimate", "Quotation"
    };

    /// <summary>Keywords for EFT/confirmation.</summary>
    public HashSet<string> EftKeywords { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "EFT", "electronic fund", "bank transfer", "telegraphic transfer", "wire transfer", "payment advice"
    };

    /// <summary>Keywords for card machine slips.</summary>
    public HashSet<string> CardMachineKeywords { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "card machine", "terminal", "POS", "approved", "auth code", "settlement"
    };

    /// <summary>English month names.</summary>
    public HashSet<string> EnglishMonthNames { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"
    };

    /// <summary>Afrikaans month names.</summary>
    public HashSet<string> AfrikaansMonthNames { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Januarie", "Februarie", "Maart", "April", "Mei", "Junie", "Julie", "Augustus", "September", "Oktober", "November", "Desember"
    };
}
