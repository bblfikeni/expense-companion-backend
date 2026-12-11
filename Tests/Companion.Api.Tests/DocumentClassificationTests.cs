using Companion.Extraction.Configuration;
using Companion.Extraction.Localization;
using Companion.Extraction.Logic;

namespace Companion.Api.Tests;

public class DocumentClassificationTests
{
    private static readonly (string Name, DocumentType Expected, string Text)[] Fixtures =
    [
        ("tax invoice with EFT footer", DocumentType.TaxInvoice,
            "Demo Supply\nTAX INVOICE\nDate 01/11/2026\nTotal R115.00\n\n\n\n\nBanking details\nEFT\nBeneficiary Demo Supply\nPayment Reference INV-10"),
        ("till slip with card section", DocumentType.Receipt,
            "Demo Store\nTILL SLIP\nTotal R115.00\nCardholder\nApproved\nAuth Code 123456\nTerminal 124\nSettlement\nMerchant Copy"),
        ("invoice with quote reference", DocumentType.TaxInvoice,
            "Demo Supply\nTax Invoice\nAs per quote #123\nEstimated delivery 20/11/2026\nTotal R115.00"),
        ("ordinary invoice with quote reference", DocumentType.Receipt,
            "Invoice 2026-82\nAs per quote #123\nEstimated delivery 20/11/2026\nTotal R115.00"),
        ("spaced heading", DocumentType.TaxInvoice, "Supplïer\nT A X  I N V O I C E\nTotal R115.00"),
        ("single-space heading", DocumentType.TaxInvoice, "T A X I N V O I C E"),
        ("normalized heading", DocumentType.TaxInvoice, "  vÀt\t  iñvoice  "),
        ("invoice with payment cues above heading", DocumentType.TaxInvoice,
            "Payment Confirmation\nAuth Code 1234\nTAX INV. / RECEIPT\nApproved"),
        ("Afrikaans quote", DocumentType.Quote, "Demo Winkel\nKWOTASIE #123\nBedrag R115,00"),
        ("quote wins over tax invoice", DocumentType.Quote, "TAX INVOICE\nPro–forma faktuur #05\nTotal R115.00"),
        ("EFT heading", DocumentType.EftConfirmation,
            "EFT CONFIRMATION\nBeneficiary: Demo Company\nAccount No 1234567890\nAmount paid R115.00"),
        ("Afrikaans payment advice", DocumentType.EftConfirmation, "Betalingsadvies\nBankoorplasing\nBegunstigde: Demo"),
        ("provider card slip", DocumentType.CardSlip, "iKhokha\nPOS\nPIN verified\nContactless\nApproved"),
        ("card slip heading", DocumentType.CardSlip, "Cardholder copy\nYoco\nApproved"),
        ("credit note", DocumentType.CreditNote, "Demo Supply\nKredietnota CN-10\nTotal -R115.00"),
        ("refund receipt", DocumentType.CreditNote, "Refund Receipt\nTotal -R115.00"),
        ("abridged", DocumentType.AbridgedTaxInvoice, "Abridged Tax Invoice\nTotal R115.00"),
        ("proof of payment", DocumentType.ProofOfPayment, "Proof of Payment\nBeneficiary Demo Supply\nCardholder\nAmount R115.00"),
        ("statement", DocumentType.Statement, "Account Summary\nStatement Period November\nAmount Due R115.00"),
        ("delivery note", DocumentType.DeliveryNoteOrOrder, "Delivery Note DN-82\nDate 02/11/2026"),
        ("bank statement", DocumentType.BankStatement, "Bank statement\nAccount: 1234567890\nOpening Balance R500.00\nEFT Payment Confirmation"),
        ("bank statement listing a tax payment", DocumentType.BankStatement,
            "Current Account Statement\nStatement\nTax Invoice 112\nAccount: 1234567890"),
        ("fuel receipt", DocumentType.DomainSlip, "Fuel receipt\nDiesel\nR115.00"),
        ("toll slip", DocumentType.DomainSlip, "Toll slip\nDate 02/11/2026"),
        ("parking ticket", DocumentType.DomainSlip, "Parking ticket\nTotal R40.00"),
        ("ride receipt", DocumentType.DomainSlip, "Trip receipt\nTrip Fare R115.00"),
        ("word boundaries", DocumentType.Unknown, "Deposit\nPosition\nPostal\nLeft"),
        ("bare payment cues", DocumentType.Unknown, "EFT\nPOS"),
        ("account label is not a statement", DocumentType.Unknown, "Rekening: 1234567890"),
        ("account without separator on an invoice", DocumentType.TaxInvoice, "Tax Invoice No. 13\nRekening 1234567890"),
        ("weak cues do not get fallback boost", DocumentType.Unknown, "POS\nAmount R115.00\n01/11/2026"),
        ("fallback", DocumentType.Receipt, "Demo Supply\nR115.00\n01/11/2026"),
        ("headings outside first eight lines", DocumentType.Unknown, "Demo Supply\n\n\n\n\n\n\n\nTAX INVOICE"),
        ("equal payment heading scores", DocumentType.Unknown, "Card Slip\nEFT Confirmation"),
        ("equal payment heading scores reversed", DocumentType.Unknown, "EFT Confirmation\nCard Slip"),
    ];

    [Fact]
    public void SyntheticConfusionMatrixHasNoOffDiagonalResults()
    {
        var predictions = Fixtures.Select(fixture =>
            (fixture.Name, fixture.Expected, Actual: DocClassifier.ClassifyDocument(fixture.Text).DocumentType)).ToArray();
        var matrix = predictions.GroupBy(row => (row.Expected, row.Actual))
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Name).ToArray());

        var errors = matrix.Where(cell => cell.Key.Expected != cell.Key.Actual)
            .Select(cell => $"{cell.Key.Expected} -> {cell.Key.Actual}: {string.Join(", ", cell.Value)}");
        Assert.True(matrix.Keys.All(cell => cell.Expected == cell.Actual), string.Join(Environment.NewLine, errors));
        Assert.All(Enum.GetValues<DocumentType>(), type => Assert.Contains((type, type), matrix.Keys));
    }

    [Fact]
    public void EvidenceUsesOriginalLineIndicesAndSkipsSensitiveMatches()
    {
        const string text = "Demo Supply\r\n\r\n T A X  I N V O I C E \r\nTax Invoice Card No 4111111111111111\r\nTotal R115.00";
        var result = DocClassifier.ClassifyDocument(text);
        Assert.True(result.IsValidTaxInvoice);
        Assert.InRange(result.Confidence, 0.8, 1.0);
        Assert.Equal(new ReceiptFieldEvidence(2, "T A X  I N V O I C E"), Assert.Single(result.EvidenceLines));

        var fallback = DocClassifier.ClassifyDocument("Demo Supply\nR115.00\n01/11/2026");
        Assert.True(fallback.Confidence < result.Confidence);
        Assert.Equal(new[] { 1, 2 }, fallback.EvidenceLines.Select(line => line.LineIndex));
    }

    [Theory]
    [InlineData("Duplicate Tax Invoice")]
    [InlineData("Tax Invoice\n\n\n\n\n\n\n\nReprint")]
    [InlineData("Tax Invoice Copy")]
    public void DuplicateIsAFlagAndDoesNotChangeDocumentType(string text)
    {
        var result = Parse(text);
        Assert.Equal(DocumentType.TaxInvoice, result.DocumentClassification?.DocumentType);
        Assert.Contains("DuplicateCopy", result.ValidationFlags!);
        Assert.True(result.IsValidTaxInvoice);
    }

    [Theory]
    [InlineData("Credit Note", DocumentType.CreditNote)]
    [InlineData("Rekening", DocumentType.Statement)]
    [InlineData("Purchase Order", DocumentType.DeliveryNoteOrOrder)]
    [InlineData("Bank Statement", DocumentType.BankStatement)]
    public void NonExpenseDocumentsRequireReview(string text, DocumentType expectedType)
    {
        var parsed = Parse(text);
        var classification = Assert.IsType<DocumentClassification>(parsed.DocumentClassification);
        Assert.Equal(expectedType, classification.DocumentType);
        Assert.True(classification.RequiresReview);
        Assert.Contains("NonExpenseDocument", parsed.ValidationFlags!);
        Assert.False(parsed.IsValidTaxInvoice);
    }

    [Theory]
    [InlineData("Card Slip", DocumentType.CardSlip)]
    [InlineData("EFT Confirmation", DocumentType.EftConfirmation)]
    [InlineData("Proof of Payment", DocumentType.ProofOfPayment)]
    public void ProofOfSameAmountAndDateCanLinkAndCannotClaimVat(string heading, DocumentType type)
    {
        const string fields = "\nDate 2026-11-01\nTotal R115.00\nVAT R15.00\nVAT No 4123456789";
        var existingExpenseId = Guid.NewGuid();
        var invoice = DocClassifier.ClassifyDocument("Tax Invoice" + fields, matchingInvoiceId: existingExpenseId);
        Assert.Null(invoice.LinkCandidate);
        Assert.Null(invoice.IsDuplicate);

        var text = heading + "\nDue Date 2026-10-25\n" + fields.Replace("Date ", "Payment Date ", StringComparison.Ordinal)
            .Replace("Total ", "Amount Paid ", StringComparison.Ordinal) + "\nBalance Due R250.00";
        var classification = DocClassifier.ClassifyDocument(text, matchingInvoiceId: existingExpenseId);
        Assert.Equal(type, classification.DocumentType);
        Assert.False(classification.IsValidTaxInvoice);
        Assert.False(classification.IsDuplicate);
        Assert.True(classification.RequiresReview);
        Assert.Equal(existingExpenseId, classification.LinkCandidate);
        Assert.Null(DocClassifier.ClassifyDocument(text, matchingInvoiceId: Guid.Empty).LinkCandidate);

        var parsed = Parse(text);
        Assert.Equal(11500, parsed.TotalCents);
        Assert.Equal(new DateOnly(2026, 11, 1), parsed.Date);
        Assert.Equal("Not_Claimable", parsed.VatClassification);
        Assert.False(parsed.DocumentClassification?.VatClaimable);
        Assert.False(parsed.DocumentClassification?.RequiresVatNumber);
        Assert.Null(parsed.VatNumber);
        Assert.Null(parsed.VatAmountCents);
        Assert.Null(parsed.DocumentClassification?.LinkCandidate);
    }

    [Theory]
    [InlineData("EFT Confirmation")]
    [InlineData("Bank Statement")]
    public void BankAndEftDoNotExposeRawEvidenceOrAccountIdentifiers(string heading)
    {
        var parsed = Parse($"{heading}\nAccount No: 1234567890\nReference 1234567890\nVAT No 4123456789\nTotal R115.00");
        Assert.Empty(parsed.DocumentClassification!.EvidenceLines);
        Assert.Empty(parsed.FieldEvidence!);
        Assert.Null(parsed.Vendor);
        Assert.Null(parsed.InvoiceReference);
        Assert.Null(parsed.VatNumber);
        Assert.Equal(11500, parsed.TotalCents);
    }

    [Fact]
    public void UnknownRequiresConfirmation()
    {
        var parsed = Parse("Postal\nUnreadable");
        Assert.Equal(DocumentType.Unknown, parsed.DocumentClassification?.DocumentType);
        Assert.True(parsed.DocumentClassification?.RequiresReview);
        Assert.Null(parsed.IsValidTaxInvoice);
    }

    [Fact]
    public void ConfiguredDocumentHeadingsAreAppliedInFieldParser()
    {
        var options = new ExtractionOptions
        {
            DocumentClassification = new DocClassifierOptions
            {
                DocumentHeadings = new() { [DocumentType.DeliveryNoteOrOrder] = ["Dispatch Document"] },
            },
        };
        var parsed = FieldParser.Parse("Dispatçh document", [], new DateOnly(2026, 12, 9), options);
        Assert.Equal(DocumentType.DeliveryNoteOrOrder, parsed.DocumentClassification?.DocumentType);
        Assert.False(parsed.IsValidTaxInvoice);
    }

    private static ParsedReceipt Parse(string text) => FieldParser.Parse(text, [], new DateOnly(2026, 12, 9), new());
}
