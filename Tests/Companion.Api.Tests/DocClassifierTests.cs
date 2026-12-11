using Companion.Extraction.Localization;

namespace Companion.Api.Tests;

public class DocClassifierTests
{
    [Theory]
    [InlineData("TAX INVOICE", true)]
    [InlineData("belastingfaktuur", true)]
    [InlineData("Pro-forma Tax Invoice", false)]
    [InlineData("R100.00 2026-11-26", false)]
    [InlineData("official receipt", false)]
    public void RequiresExplicitTaxInvoiceWording(string text, bool expected)
        => Assert.Equal(expected, DocClassifier.Classify(text, new()).IsTaxInvoice);

    [Theory]
    [InlineData("eft transfer", "EftConfirmation")]
    [InlineData("pos", "Unknown")]
    [InlineData("QUOTE", "Unknown")]
    public void MatchesConfiguredKeywordsIgnoringCase(string text, string expected)
        => Assert.Equal(expected, DocClassifier.Classify(text, new()).DocType);

    [Theory]
    [InlineData("Demo Supply\nTAX INVOICE\nDate 01/12/2026\nDeposit R10.00\nTotal R100.00")]
    [InlineData("Demo Supply\nPlease pay by bank transfer\nTax invoice\nTotal R100.00")]
    [InlineData("Demo Supply\nInvoice 123\nBank transfer\nTotal R100.00")]
    [InlineData("Demo Supply\nQuote reference 987\nTax invoice\nTotal R100.00")]
    [InlineData("Demo Supply\nDEPOSIT R10.00\nAfter discount R100.00 01/12/2026")]
    public void PaymentWordingDoesNotHideAnInvoice(string text)
        => Assert.Equal("TaxInvoiceOrReceipt", DocClassifier.Classify(text, new()).DocType);

    [Theory]
    [InlineData("Fuel receipt\nR115.00", "TaxInvoiceOrReceipt")]
    [InlineData("Cardholder copy\nR115.00 2026-11-26", "CardMachineSlip")]
    [InlineData("EFT Payment Confirmation\nR115.00", "EftConfirmation")]
    [InlineData("Bewys van betaling\nR115.00 2026-11-26", "Unknown")]
    [InlineData("Credit Note CN-02\nR115.00", "TaxInvoiceOrReceipt")]
    [InlineData("Rand Amount R115.00\n8 November 2026", "TaxInvoiceOrReceipt")]
    public void HandlesAdditionalReceiptAndPaymentHeadings(string text, string expected)
        => Assert.Equal(expected, DocClassifier.Classify(text, new()).DocType);
}
