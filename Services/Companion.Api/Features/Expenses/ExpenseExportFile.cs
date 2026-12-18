using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Companion.Data.Repositories;

namespace Companion.Api.Features.Expenses;

internal enum ExpenseExportFormat { Pdf, Csv, Docx }

internal static class ExpenseExportFile
{
    private const string DocumentNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string ReportTitle = "Companion expense records (ZAR)";
    private static readonly string[] Headings =
    [
        "Date", "Supplier", "Supplier VAT number", "Invoice reference", "Document type", "SARS code",
        "Amount excluding VAT (ZAR)", "VAT amount (ZAR)", "Amount including VAT (ZAR)", "Proof status", "Notes",
    ];

    public static IResult Create(IReadOnlyList<ExpenseRecord> records, ExpenseExportFormat format)
    {
        var rows = records.Select(record => new[]
        {
            record.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), record.SupplierName, record.SupplierVatNumber ?? "",
            record.InvoiceReference ?? "", record.DocumentType, record.CategoryCode,
            Money(record.TotalAmountCents - record.VatAmountCents), Money(record.VatAmountCents), Money(record.TotalAmountCents),
            record.HasProof ? "Attached" : "Missing", record.Notes ?? "",
        });

        return format switch
        {
            ExpenseExportFormat.Csv => Results.File(Csv(rows), "text/csv; charset=utf-8", "expense-records.csv"),
            ExpenseExportFormat.Docx => Results.File(Docx(rows),
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "expense-records.docx"),
            _ => Results.File(Pdf(rows), "application/pdf", "expense-records.pdf"),
        };
    }

    private static string Money(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    private static byte[] Csv(IEnumerable<string[]> rows)
    {
        var csv = new StringBuilder("\uFEFF");
        foreach (var row in rows.Prepend(Headings))
        {
            var cells = row.Select((value, index) =>
            {
                // Currency fields come from typed numeric values and may legitimately be negative.
                if (index is not (6 or 7 or 8) && value.TrimStart() is ['=' or '+' or '-' or '@', ..])
                    value = "'" + value;
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            });
            csv.AppendJoin(',', cells).Append("\r\n");
        }

        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static IEnumerable<string> ReportLines(IEnumerable<string[]> rows)
    {
        foreach (var row in rows)
        {
            yield return $"{row[0]}  {row[1]}";
            yield return $"Supplier VAT: {row[2]}   Invoice: {row[3]}";
            yield return $"Type: {row[4]}   SARS code: {row[5]}   Proof: {row[9]}";
            yield return $"Excl. VAT: {row[6]}   VAT: {row[7]}   Total: {row[8]}";
            if (row[10].Length > 0)
                yield return $"Notes: {row[10]}";
            yield return "";
        }
    }

    private static byte[] Docx(IEnumerable<string[]> rows)
    {
        using var output = new MemoryStream();
        using (var package = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WritePart(package, "[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                </Types>
                """);
            WritePart(package, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);
            using var document = XmlWriter.Create(package.CreateEntry("word/document.xml").Open(),
                new XmlWriterSettings { CloseOutput = true });
            document.WriteStartElement("w", "document", DocumentNamespace);
            document.WriteStartElement("w", "body", DocumentNamespace);
            foreach (var line in ReportLines(rows).Prepend(ReportTitle))
            {
                document.WriteStartElement("w", "p", DocumentNamespace);
                document.WriteStartElement("w", "r", DocumentNamespace);
                document.WriteStartElement("w", "t", DocumentNamespace);
                document.WriteAttributeString("xml", "space", null, "preserve");
                foreach (var rune in line.EnumerateRunes())
                {
                    if (rune.Value > char.MaxValue || XmlConvert.IsXmlChar((char)rune.Value))
                        document.WriteString(rune.ToString());
                }
                document.WriteEndElement();
                document.WriteEndElement();
                document.WriteEndElement();
            }
            document.WriteEndElement();
            document.WriteEndElement();
        }

        return output.ToArray();
    }

    private static void WritePart(ZipArchive package, string name, string xml)
    {
        using var writer = new StreamWriter(package.CreateEntry(name).Open());
        writer.Write(xml);
    }

    private static byte[] Pdf(IEnumerable<string[]> rows)
    {
        // PDF's standard Courier font provides fixed-width wrapping without external font files.
        var pages = ReportLines(rows).SelectMany(WrapPdfLine).DefaultIfEmpty("No expenses in this export.").Chunk(49).ToArray();
        using var output = new MemoryStream();
        var offsets = new List<long> { 0 };

        void Write(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        void WriteObject(string body)
        {
            offsets.Add(output.Position);
            Write($"{offsets.Count - 1} 0 obj\n{body}\nendobj\n");
        }

        Write("%PDF-1.4\n");
        WriteObject("<< /Type /Catalog /Pages 2 0 R >>");
        WriteObject($"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(' ', Enumerable.Range(0, pages.Length).Select(i => $"{4 + i * 2} 0 R"))}] >>");
        WriteObject("<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>");
        foreach (var page in pages)
        {
            var content = new StringBuilder("BT /F1 10 Tf 14 TL 36 805 Td\n");
            foreach (var line in page.Prepend("").Prepend(ReportTitle))
                content.Append('(').Append(PdfLiteral(line)).Append(") Tj T*\n");
            content.Append("ET\n");
            WriteObject($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {offsets.Count + 1} 0 R >>");
            WriteObject($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        }

        var crossReference = output.Position;
        Write($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1))
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Root 1 0 R /Size {offsets.Count} >>\nstartxref\n{crossReference}\n%%EOF\n");
        return output.ToArray();
    }

    private static IEnumerable<string> WrapPdfLine(string line)
    {
        const int width = 86;
        foreach (var part in line.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (part.Length == 0) yield return "";
            for (var index = 0; index < part.Length; index += width)
                yield return part.Substring(index, Math.Min(width, part.Length - index));
        }
    }

    private static string PdfLiteral(string text)
    {
        var literal = new StringBuilder();
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        foreach (var value in encoding.GetBytes(text))
            literal.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
        return literal.ToString();
    }
}
