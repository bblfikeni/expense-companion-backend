using Companion.Extraction.Configuration;
using Companion.Extraction.Logic;
using Companion.Extraction.Ocr;

namespace Companion.Api.Tests;

public class FieldParserTests
{
    private static readonly DateOnly Today = new(2026, 11, 26);

    private static ParsedReceipt Parse(string text) => FieldParser.Parse(text,
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => new OcrResult.OcrWordResult { Text = word, Confidence = 0.8 }).ToArray(),
        Today, new ExtractionOptions());

    [Theory]
    [InlineData("Corner Shop\nTax Invoice\nDate 2026-01-02\nVAT No 4123456789\nTotal R115.00\nVAT R15.00", "Corner Shop", 11500, 1500)]
    [InlineData("Fuel Station\nTax Invoice\nDate 02/01/2026\nTotal R230.00\nVAT R30.00", "Fuel Station", 23000, 3000)]
    [InlineData("Winkel Naam\nBelastingfaktuur\nDatum 02 Mrt 2026\nBTW nr 4123456789\nTotaal R115,00\nBTW R15,00", "Winkel Naam", 11500, 1500)]
    public void ExtractsReceiptFields(string text, string vendor, long total, long vat)
    {
        var result = Parse(text);
        Assert.Equal(vendor, result.Vendor);
        Assert.NotNull(result.Date);
        Assert.Equal(total, result.TotalCents);
        Assert.Equal(vat, result.VatAmountCents);
        Assert.True(result.IsValidTaxInvoice);
        Assert.Equal("Standard_15", result.VatClassification);
        Assert.Equal(0.8, result.VendorConfidence, 5);
        Assert.Equal(0.8, result.DateConfidence, 5);
        Assert.Equal(0.8, result.TotalConfidence, 5);
        Assert.Equal(0.8, result.VatAmountConfidence, 5);
        Assert.Equal(0.8, result.DocumentValidityConfidence, 5);
    }

    [Theory]
    [InlineData("Pro-forma Tax Invoice")]
    [InlineData("Quote")]
    public void RejectsNonInvoices(string wording) => Assert.False(Parse($"Shop Name\n{wording}").IsValidTaxInvoice);

    [Fact]
    public void GarbledReceiptHasNoExtractedFields()
    {
        var result = Parse("??\n123");
        Assert.Null(result.Vendor);
        Assert.Null(result.Date);
        Assert.Null(result.TotalCents);
        Assert.Null(result.IsValidTaxInvoice);
        Assert.Equal(0, result.DocumentValidityConfidence);
    }

    [Theory]
    [InlineData("zero-rated", "R0.00", 0, "Zero_Rated")]
    [InlineData("mixed-rate receipt", "R5.00", 500, null)]
    public void HandlesZeroAndMixedRates(string description, string vat, long cents, string? classification)
    {
        var result = Parse($"Shop Name\nTax Invoice\n{description}\nTotal R115.00\nVAT {vat}");
        Assert.Equal(cents, result.VatAmountCents);
        Assert.Equal(classification, result.VatClassification);
        Assert.Equal(0.8, result.VatAmountConfidence, 5);
        Assert.True(result.IsValidTaxInvoice);
    }

    [Fact]
    public void MissingVatIsNotDerived()
    {
        var result = Parse("Shop Name\nTotal R115.00");
        Assert.Null(result.VatAmountCents);
        Assert.Equal(0, result.VatAmountConfidence);
    }

    [Theory]
    [InlineData("2027-01-01")]
    [InlineData("2020-01-01")]
    public void RejectsOutOfRangeDates(string date) => Assert.Null(Parse($"Shop Name\nDate {date}").Date);

    [Fact]
    public void RejectsBadVatNumber() => Assert.Null(Parse("Shop Name\nVAT No 3123456789").VatNumber);

    [Fact]
    public void UsesMatchingTokenConfidenceForVatNumber()
    {
        var result = FieldParser.Parse("Shop Name\nVAT No 4123456789", [
            new() { Text = "Shop", Confidence = 0.1 },
            new() { Text = "4123456789", Confidence = 0.9 }
        ], Today, new ExtractionOptions());
        Assert.Equal("4123456789", result.VatNumber);
        Assert.Equal(0.9, result.VatNumberConfidence, 5);
    }

    [Theory]
    [InlineData("R1 234,50")]
    [InlineData("R1,234.50")]
    public void ParsesEquivalentTotals(string total) => Assert.Equal(123450, Parse($"Shop Name\nTotal {total}").TotalCents);

    [Fact]
    public void PrefersInvoiceDateAndPayableTotalLabels()
    {
        var result = Parse("Shop Name\nDue 31/12/2026\nInvoice Date 01/11/2026\nTotal R100.00\nGrand Total R115.00\nAmount Due R0.00");
        Assert.Equal(new DateOnly(2026, 11, 1), result.Date);
        Assert.Equal(11500, result.TotalCents);
    }

    [Fact]
    public void TriesLaterValidCandidatesAndSkipsDueDates()
    {
        var result = Parse("Shop Name\nGrand Total R1,15,2\nTotal R90.00\nDue Date 10/11/2026\nDate 31/02/2026\nDate 01   Nov 2026");
        Assert.Equal(new DateOnly(2026, 11, 1), result.Date);
        Assert.Equal(9000, result.TotalCents);
        Assert.Null(Parse("Due Date 10/11/2026").Date);
    }

    [Theory]
    [InlineData("Supermarket\nTill receipt\n8/11/2026\nReceipt No. T-02\nSubtotal R100.00\nTotal (Incl. VAT) ZAR 115.00\nCash Tendered R200.00\nChange R85.00", "T-02", 11500)]
    [InlineData("Fuel Station\nFuel receipt\n08-11-2026\nInvoice No. F/12\nAmount Payable\nR115.00", "F/12", 11500)]
    [InlineData("Restaurant\n08 Nov 26\nReference R-54\nSUBTOTAL VAT TOTAL\n100.00 15.00 115.00\nAmount Paid R120.00", "R-54", 11500)]
    [InlineData("Restaurant\n08 Nov 26\nReference R-54\nTOTAL VAT\n115.00 15.00", "R-54", 11500)]
    [InlineData("Online Shop\nInvoice Date\n8 November 2026\nInvoice No. WEB_001\nInvoice Total R115.00\nBalance Due R0.00", "WEB_001", 11500)]
    [InlineData("Winkel Naam\nFaktuurdatum 8 November 2026\nFaktuurnommer ABC-42\nBedrag Betaalbaar R115,00", "ABC-42", 11500)]
    [InlineData("Demo Supply\nTax invoice\n8 November 2026\nReference C20\nInvoice No. INV-77\nBalance Due R115.00", "INV-77", 11500)]
    public void ExtractsExpandedReceiptLayouts(string text, string reference, long total)
    {
        var result = Parse(text);
        Assert.Equal(new DateOnly(2026, 11, 8), result.Date);
        Assert.Equal(reference, result.InvoiceReference);
        Assert.Equal(total, result.TotalCents);
    }

    [Fact]
    public void PrefersSupplierVatOverTheCustomerVat()
    {
        const string text = "Customer: Example Buyer\nVAT Registration Number 4234567890\nSupplier Name: Demo Supply\nBTW Registrasienommer: 4 123 456 789";
        var result = Parse(text);
        Assert.Equal("Demo Supply", result.Vendor);
        Assert.Equal("4123456789", result.VatNumber);
        Assert.Null(Parse("Customer VAT Reg. No. 4234567890").VatNumber);
    }

    [Theory]
    [InlineData("Credit Note", "(R115.00)", "(R15.00)")]
    [InlineData("Refund Receipt", "ZAR 115.00", "R15.00")]
    [InlineData("Kredietnota", "-R115,00", "-R15,00")]
    public void CreditNotesUseNegativeLedgerAmounts(string heading, string total, string vat)
    {
        var result = Parse($"Demo Supply\n{heading}\nCredit Note No. CN-42\nTotal {total}\nTotal VAT {vat}");
        Assert.Equal("credit_note", result.SuggestedDocumentType);
        Assert.Equal("CN-42", result.InvoiceReference);
        Assert.Equal(-11500, result.TotalCents);
        Assert.Equal(-1500, result.VatAmountCents);
        Assert.Equal("Standard_15", result.VatClassification);
        Assert.Null(Parse("Demo Supply\nInvoice\nTotal -R115.00").TotalCents);
    }
}
