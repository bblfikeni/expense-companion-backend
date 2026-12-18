using System.Text.Json;
using Companion.Extraction.Configuration;
using Companion.Extraction.Logic;
using Companion.Extraction.Ocr;
using Microsoft.Extensions.Configuration;

namespace Companion.Api.Tests;

public sealed class ReceiptFieldHardeningTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);

    [Fact]
    public void LooksAheadTwoLinesOnlyForLabelsWithNoSameLineAmount()
    {
        Assert.Equal(11500, Parse("Total\n------\nR115.00").TotalCents);
        Assert.Equal(11500, Parse("Total ZAR\n\n115.00").TotalCents);
        Assert.Equal("ZAR", Parse("Total\nZAR\n115.00").Currency);
        Assert.Equal(11500, Parse("Total R115.00\nGrand Total\nR999.00").TotalCents);
        Assert.Equal(1500, Parse("Total VAT\n\nR15.00").VatAmountCents);
        Assert.Equal(1500, Parse("VAT R15.00\nVAT\nR60.00").VatAmountCents);
        Assert.Null(Parse("Total\nCash R200.00\nR10.00").TotalCents);
        Assert.Null(Parse("Total\n\n\nR115.00").TotalCents);
    }

    [Fact]
    public void ExcludesOtherTotalsAndDoesNotInterpretAVatRateAsAnAmount()
    {
        const string otherTotals = "Sub Total R100.00\nTotal Excl VAT R100.00\nTotal Savings R5.00\n" +
            "Total Items 2\nTendered R200.00\nCash R200.00\nChange R85.00\nRounding R0.05\nSubtotal excl VAT R100.00";
        Assert.Null(Parse(otherTotals).TotalCents);
        Assert.Null(Parse(otherTotals).VatAmountCents);
        Assert.Null(Parse("VAT @ 15.00%").VatAmountCents);
        Assert.Equal(12345, Parse("VAT 15% 123.45").VatAmountCents);
    }

    [Theory]
    [InlineData("Trading As")]
    [InlineData("T/A")]
    [InlineData("Registered Name")]
    [InlineData("Sold By")]
    [InlineData("Supplier")]
    public void RecognizesSupplierAliases(string label) =>
        Assert.Equal("Demo Market", Parse($"{label}: Demo Market\nTotal R115.00").Vendor);

    [Theory]
    [InlineData("Date Issued: 12 Jan 2026 14:25")]
    [InlineData("Tax Point: l2/Ol/26 14:25")]
    [InlineData("Datum: 12 Januarie 2026 14:25")]
    public void PrefersDateAliasesAndParsesTimeAndNumericOcr(string line) =>
        Assert.Equal(new DateOnly(2026, 1, 12), Parse($"Delivery 2026-01-03\n{line}").Date);

    [Theory]
    [InlineData("Total Amount")]
    [InlineData("Total Payable")]
    [InlineData("Amount Payable")]
    [InlineData("Balance Due")]
    [InlineData("Invoice Total")]
    [InlineData("Sale Total")]
    [InlineData("Total ZAR")]
    [InlineData("Totaal Verskuldig")]
    [InlineData("Totaal Inkl BTW")]
    public void RecognizesTotalAliases(string label) =>
        Assert.Equal(11500, Parse($"{label} 115.00").TotalCents);

    [Theory]
    [InlineData("VAT 15%")]
    [InlineData("15% VAT")]
    [InlineData("Total VAT")]
    [InlineData("Output VAT")]
    [InlineData("Tax")]
    public void RecognizesVatAmountAliases(string label) =>
        Assert.Equal(1500, Parse($"{label} R15.00").VatAmountCents);

    [Theory]
    [InlineData("VAT Reg No")]
    [InlineData("VAT Reg. No.")]
    [InlineData("VAT Registration Number")]
    [InlineData("VAT #")]
    [InlineData("VAT Vendor No")]
    [InlineData("Vendor No.")]
    [InlineData("BTW-nommer")]
    [InlineData("BTW‑nommer")]
    public void RecognizesSupplierVatAliasesAndNormalizesSpaces(string label) =>
        Assert.Equal("4123456789", Parse($"{label} 412 345 6789").VatNumber);

    [Theory]
    [InlineData("VAT 0%", "Zero_Rated")]
    [InlineData("Nil", "Zero_Rated")]
    [InlineData("Non-VAT", "Not_Claimable")]
    [InlineData("Not VAT Registered", "Not_Claimable")]
    public void RecognizesRelevantVatClassificationWording(string wording, string expected) =>
        Assert.Equal(expected, Parse($"Total 100.00\n{wording}").VatClassification);

    [Fact]
    public void UsesSupplierVatAndReportsBuyerVatWithoutExposingIt()
    {
        var result = Parse("Customer: Private Buyer\nTrading As: Private Trading Name\nVAT # 4234567890\n" +
            "Supplier: Demo Market\nVAT Reg No 412 345 6789\nVAT # 4345678901\nTotal R115.00");
        Assert.Equal("Demo Market", result.Vendor);
        Assert.Equal("4123456789", result.VatNumber);
        Assert.Contains("BuyerVatNumberPresent", result.ValidationFlags!);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("4234567890", json);
        Assert.DoesNotContain("Private Buyer", json);
        Assert.DoesNotContain("Private Trading Name", json);
        Assert.Null(Parse("Customer VAT # 4234567890\nTotal R115.00").VatNumber);
        Assert.Null(Parse("Kliënt BTW-nommer 4234567890\nTotaal R115.00").VatNumber);
    }

    [Fact]
    public void SeparatesAdjacentSupplierAndBuyerFields()
    {
        var result = Parse("Supplier: Demo Market    Buyer: Private Company\n" +
            "Supplier VAT # 4123456789    Buyer VAT # 4234567890");
        Assert.Equal("Demo Market", result.Vendor);
        Assert.Equal("4123456789", result.VatNumber);
        Assert.Contains("BuyerVatNumberPresent", result.ValidationFlags!);
        Assert.DoesNotContain("Private Company", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("4234567890", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void ChecksSubtotalAndStandardRateAndPenalizesConfidence()
    {
        const string valid = "Demo Supply\nSubtotal 100.00\nVAT 15.00\nTotal 115.00";
        var exact = Parse(valid);
        var rounded = Parse("Subtotal 100.00\nVAT 15.00\nTotal 115.05");
        var badSubtotal = Parse(valid.Replace("100.00", "99.90"));
        var badStandard = Parse("Standard Rated\nVAT 15.00\nTotal 116.00");
        Assert.DoesNotContain("TotalVatMismatch", exact.ValidationFlags!);
        Assert.DoesNotContain("TotalVatMismatch", rounded.ValidationFlags!);
        Assert.Contains("TotalVatMismatch", badSubtotal.ValidationFlags!);
        Assert.Contains("TotalVatMismatch", badStandard.ValidationFlags!);
        Assert.Equal("Standard_15", badStandard.VatClassification);
        Assert.True(badSubtotal.TotalConfidence < exact.TotalConfidence);
        Assert.True(badSubtotal.OverallConfidence < exact.OverallConfidence);
    }

    [Fact]
    public void UsesTheConfiguredRateInEffectOnTheReceiptDate()
    {
        var options = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["StandardVatRates:0:EffectiveFrom"] = "2024-01-01",
            ["StandardVatRates:0:Percent"] = "14",
            ["StandardVatRates:1:EffectiveFrom"] = "2025-01-01",
            ["StandardVatRates:1:Percent"] = "16",
        }).Build().Get<ExtractionOptions>()!;
        var old = Parse("Date Issued 2024-11-08\nStandard Rated\nTotal 114.00\nVAT 14.00", options);
        var current = Parse("Date Issued 2025-11-08\nStandard Rated\nTotal 116.00\nVAT 16.00", options);
        Assert.Equal("Standard_14", old.VatClassification);
        Assert.Equal("Standard_16", current.VatClassification);
        Assert.DoesNotContain("TotalVatMismatch", old.ValidationFlags!);
        Assert.DoesNotContain("TotalVatMismatch", current.ValidationFlags!);
    }

    [Theory]
    [InlineData("1 234,50")]
    [InlineData("1,234.50")]
    [InlineData("R1234.50")]
    [InlineData("R 1 234 50")]
    [InlineData("R l 234 S0")]
    public void StoresNormalizedMoneyInIntegerCents(string amount) =>
        Assert.Equal(123450, Parse($"Total {amount}").TotalCents);

    [Fact]
    public void HandlesOtherOcrConfusionsAndCreditSigns()
    {
        Assert.Equal(8050, Parse("Total RBO.S0").TotalCents);
        Assert.Equal(-123450, Parse("Credit Note\nTotal R 1 234 50-").TotalCents);
        Assert.Equal("BOSSO TRADING", Parse("Supplier: BOSSO TRADING\nTotal R115.00").Vendor);
    }

    [Theory]
    [InlineData("Invoice No")]
    [InlineData("Inv #")]
    [InlineData("Receipt No")]
    [InlineData("Slip No")]
    [InlineData("Transaction No")]
    [InlineData("Faktuurnommer")]
    public void ExtractsReferenceAliases(string label) =>
        Assert.Equal("BO-123", Parse($"{label}: BO-123").InvoiceReference);

    [Theory]
    [InlineData("Cash", "Cash")]
    [InlineData("Card", "Card")]
    [InlineData("Bank transfer", "EFT")]
    public void ReportsNewFieldsWithoutInventingInvoiceReferences(string wording, string expected)
    {
        var result = Parse($"Subtotal USD 100.00\nTax USD 10.00\nTotal USD 110.00\nPayment Method: {wording}");
        Assert.Equal("USD", result.Currency);
        Assert.Equal(10000, result.SubtotalCents);
        Assert.Equal(expected, result.PaymentMethod);
        Assert.Contains("ForeignCurrency", result.ValidationFlags!);
        Assert.Contains("NoInvoiceNumber", result.ValidationFlags!);
        Assert.DoesNotContain("TotalVatMismatch", result.ValidationFlags!);
    }

    [Theory]
    [InlineData("Total SEK 115.00", "SEK")]
    [InlineData("Total 115.00 EUR", "EUR")]
    [InlineData("Currency: USD\nTotal 115.00", "USD")]
    [InlineData("Total $115.00", null)]
    public void FlagsForeignCurrencyAndLeavesAmbiguousSymbolsUnresolved(string text, string? code)
    {
        var result = Parse(text);
        Assert.Equal(11500, result.TotalCents);
        Assert.Equal(code, result.Currency);
        Assert.Contains("ForeignCurrency", result.ValidationFlags!);
    }

    [Fact]
    public void UsesSelectedSourceLineAndNeverReturnsPaymentIdentifiers()
    {
        var result = Parse("Demo Shop\nTotal R115.00\nTotal R115.00\nPayment Method: Visa 1234\n" +
            "Invoice No: 4111-1111-1111-1111\nAccount No:\n9876543210");
        var total = result.FieldEvidence![nameof(ParsedReceipt.TotalCents)];
        Assert.Equal(2, total.LineIndex);
        Assert.Equal("R115.00", total.MatchedText);
        var payment = result.FieldEvidence[nameof(ParsedReceipt.PaymentMethod)];
        Assert.Equal(3, payment.LineIndex);
        Assert.Null(payment.MatchedText);
        Assert.Equal("Card", result.PaymentMethod);
        Assert.Null(result.InvoiceReference);
        Assert.DoesNotContain("1234", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("4111", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("9876543210", JsonSerializer.Serialize(result));
        Assert.Equal(0.8, result.FieldConfidences![nameof(ParsedReceipt.TotalCents)], 5);
        Assert.Equal(new[] { result.VendorConfidence, result.DateConfidence, result.TotalConfidence, result.VatAmountConfidence,
            result.VatNumberConfidence, result.DocumentValidityConfidence }.Average(), result.OverallConfidence);
    }

    [Fact]
    public void ScoresRepeatedAmountsUsingTheSelectedLineWhenOcrTokensAlign()
    {
        var tokens = new[]
        {
            new OcrResult.OcrWordResult { Text = "Total", Confidence = 1 },
            new OcrResult.OcrWordResult { Text = "R115.00", Confidence = 0.9 },
            new OcrResult.OcrWordResult { Text = "Total", Confidence = 1 },
            new OcrResult.OcrWordResult { Text = "R115.00", Confidence = 0.3 },
        };
        var result = FieldParser.Parse("Total R115.00\nTotal R115.00", tokens, Today, new ExtractionOptions());
        Assert.Equal(1, result.FieldEvidence![nameof(ParsedReceipt.TotalCents)].LineIndex);
        Assert.Equal(0.3, result.TotalConfidence, 5);
    }

    [Fact]
    public void UsesConfiguredInvoiceWording()
    {
        var options = new ExtractionOptions { TaxInvoiceWordingPattern = @"\bfiscal document\b", NonTaxDocumentWordingPattern = null };
        Assert.True(Parse("Demo Supply\nFISCAL DOCUMENT", options).IsValidTaxInvoice);
        Assert.Null(Parse("Demo Supply\nTax invoice", options).IsValidTaxInvoice);
    }

    private static ParsedReceipt Parse(string text, ExtractionOptions? options = null) =>
        FieldParser.Parse(text, text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => new OcrResult.OcrWordResult { Text = word, Confidence = 0.8 }).ToArray(),
            Today, options ?? new ExtractionOptions());
}
