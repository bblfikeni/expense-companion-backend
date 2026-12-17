using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Companion.Extraction.Configuration;
using Companion.Extraction.Logic;

namespace Companion.Extraction.Localization;

/// <summary>Scores document headings and supporting language in English and Afrikaans.</summary>
public static class DocClassifier
{
    private const int HeadingLines = 8;
    private const int HeadingScore = 16;
    private const int MinimumScore = 8;
    private const int MinimumMargin = 2;
    private const RegexOptions PatternOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);
    private const string WordStart = @"(?<![\p{L}\p{N}])";
    private const string WordEnd = @"(?![\p{L}\p{N}])";
    private const string SpacedLettersPattern = @"\b[a-z](?:[^\S\r\n][a-z])+\b";
    private const string WhitespacePattern = @"\s+";
    private const string HeadingMetadataPattern = @"^\s*[:#-]?\s*(?:date|datum|ref\.?|reference|verwysing|number|nommer|no\.?|nr\.?|account|rekening|details|policy|terms|applied)\b";
    private const string GenericHeadingMetadataPattern = @"^\s*[:#-]?\s*(?:date|datum|ref\.?|reference|verwysing|details|policy|terms|applied)\b";
    private const string AccountLabelPattern = @"^rekening\s*(?:[:=]|\d)";
    private const string ReprintOnlyPattern = @"^(?:duplicate|copy|reprint|duplikaat|afskrif|herdruk)(?: (?:copy|afskrif))?$";
    private const string ReprintPattern = @"^(?:duplicate|copy|reprint|duplikaat|afskrif|herdruk)\b[\s:–—-]*|\b(?:duplicate|copy|reprint|duplikaat|afskrif|herdruk)$";
    private const string AmountPattern = @"\br\s*[0-9]|(?<![\d.,/\-])\d+(?:[.,]\d{3})*[.,]\d{2}(?![\d.,/\-])";
    private const string DuplicateCopy = "DuplicateCopy";
    private const string NonExpenseDocument = "NonExpenseDocument";

    internal static bool IsValidWordingPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return true;

        try
        {
            _ = new Regex(pattern, PatternOptions, PatternTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static (string DocType, bool IsTaxInvoice, bool IsEftConfirmation, bool IsCardMachineSlip, string? CrossCheckReason)
        Classify(string ocrText, DocClassifierOptions options)
    {
        var result = ClassifyDocument(ocrText, options);
        var type = result.DocumentType;
        var legacyType = type switch
        {
            DocumentType.TaxInvoice or DocumentType.AbridgedTaxInvoice or DocumentType.Receipt or
                DocumentType.CreditNote or DocumentType.DomainSlip => "TaxInvoiceOrReceipt",
            DocumentType.EftConfirmation => "EftConfirmation",
            DocumentType.CardSlip => "CardMachineSlip",
            _ => "Unknown",
        };
        var reason = type == DocumentType.Unknown
            ? result.EvidenceLines.Count == 0 ? null : "Document cues need confirmation"
            : $"Classified as {type}";
        return (legacyType, result.IsValidTaxInvoice == true, type == DocumentType.EftConfirmation,
            type == DocumentType.CardSlip, reason);
    }

    /// <param name="ocrText">OCR text. Evidence indices refer to its original lines.</param>
    /// <param name="options">Optional overrides for document cues.</param>
    /// <param name="extractionOptions">Optional extraction configuration, including tax invoice wording.</param>
    /// <param name="matchingInvoiceId">An existing expense's public ID, supplied by the caller after matching.</param>
    public static DocumentClassification ClassifyDocument(string? ocrText, DocClassifierOptions? options = null,
        ExtractionOptions? extractionOptions = null, Guid? matchingInvoiceId = null)
    {
        extractionOptions ??= new ExtractionOptions();
        options ??= extractionOptions.DocumentClassification ?? new DocClassifierOptions();
        var text = ocrText ?? "";
        var cues = BuildCues(options, extractionOptions);
        var hits = new List<Hit>();
        var duplicate = false;
        var offset = 0;
        var lines = text.Split('\n');

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var normalized = Normalize(line);
            var heading = index < HeadingLines;
            var reprint = Regex.Match(normalized, ReprintPattern, PatternOptions);
            var headingText = normalized;
            if (Regex.IsMatch(normalized, ReprintOnlyPattern, PatternOptions) || heading && reprint.Success)
                duplicate = true;
            if (reprint.Success && reprint.Index == 0 && reprint.Length < normalized.Length)
                headingText = normalized[reprint.Length..];

            foreach (var cue in cues)
            {
                var candidate = cue.IsHeading ? headingText : normalized;
                var match = cue.Pattern.Match(candidate);
                if (!match.Success) continue;
                if (cue.IsHeading && !IsHeadingMatch(cue.Type, candidate, match)) continue;

                var score = cue.IsHeading ? heading ? HeadingScore : 4 : heading ? 3 : 1;
                hits.Add(new Hit(cue.Type, cue.Pattern.ToString(), index, offset, score));
            }
            offset += line.Length + 1;
        }

        // Repeated keywords and overlapping aliases on one line should not multiply the score.
        var ranked = hits.GroupBy(hit => hit.Type)
            .Select(group => new
            {
                Type = group.Key,
                Priority = Priority(group.Key, group.Any(hit => hit.Score == HeadingScore)),
                Score = group.GroupBy(hit => hit.Cue).Select(cue => cue.MaxBy(hit => hit.Score)!)
                    .GroupBy(hit => hit.Line).Sum(line => line.Max(hit => hit.Score)),
            })
            .OrderByDescending(entry => entry.Priority)
            .ThenByDescending(entry => entry.Score)
            .ToArray();

        var winner = ranked.FirstOrDefault();
        var runnerUp = ranked.Skip(1).FirstOrDefault(entry => entry.Priority == winner?.Priority);
        var margin = (winner?.Score ?? 0) - (runnerUp?.Score ?? 0);
        var type = DocumentType.Unknown;
        var confidence = 0d;
        var fallback = false;
        if (winner is { Score: >= MinimumScore } && margin >= MinimumMargin)
        {
            type = winner.Type;
            confidence = Math.Min(0.99, 0.3 + Math.Min(winner.Score, 22) * 0.024 + Math.Min(margin, 8) * 0.015);
        }
        else if (winner is null && Regex.IsMatch(text, AmountPattern, PatternOptions) &&
                 Regex.IsMatch(text, DateParser.ValuePattern, PatternOptions))
        {
            type = DocumentType.Receipt;
            confidence = 0.4;
            fallback = true;
        }

        var proof = type is DocumentType.CardSlip or DocumentType.EftConfirmation or DocumentType.ProofOfPayment;
        var flags = new List<string>();
        if (duplicate) flags.Add(DuplicateCopy);
        if (type is DocumentType.CreditNote or DocumentType.Statement or DocumentType.DeliveryNoteOrOrder or DocumentType.BankStatement)
            flags.Add(NonExpenseDocument);

        var evidence = type is DocumentType.BankStatement or DocumentType.EftConfirmation
            ? []
            : ReadEvidence();

        ReceiptFieldEvidence[] ReadEvidence()
        {
            var sources = hits.Where(hit => type == DocumentType.Unknown || hit.Type == type)
                .Select(hit => (hit.Line, hit.Offset)).ToList();
            if (fallback)
            {
                var start = 0;
                for (var index = 0; index < lines.Length; index++)
                {
                    if (Regex.IsMatch(lines[index], AmountPattern, PatternOptions) ||
                        Regex.IsMatch(lines[index], DateParser.ValuePattern, PatternOptions))
                        sources.Add((index, start));
                    start += lines[index].Length + 1;
                }
            }

            return sources.DistinctBy(source => source.Line).OrderBy(source => source.Line)
                .Select(source => ReceiptSource.Evidence(text, lines[source.Line].Trim(), source.Offset))
                .OfType<ReceiptFieldEvidence>().Where(source => source.MatchedText is not null).ToArray();
        }

        bool? validTaxInvoice = type == DocumentType.Unknown ? null : type is DocumentType.TaxInvoice or DocumentType.AbridgedTaxInvoice;
        return new DocumentClassification(type, confidence, evidence, validTaxInvoice, flags, RequiresReview: true,
            VatClaimable: proof ? false : null, RequiresVatNumber: proof ? false : null,
            IsDuplicate: proof ? false : null, LinkCandidate: proof && matchingInvoiceId != Guid.Empty ? matchingInvoiceId : null);
    }

    private static bool IsHeadingMatch(DocumentType type, string line, Match match)
    {
        if (match.Index != 0) return false;
        var suffix = line[match.Length..];
        if (type == DocumentType.Statement && Regex.IsMatch(line, AccountLabelPattern, PatternOptions))
            return false;
        var metadata = type is DocumentType.TaxInvoice or DocumentType.AbridgedTaxInvoice or DocumentType.CreditNote
            ? GenericHeadingMetadataPattern
            : HeadingMetadataPattern;
        return !Regex.IsMatch(suffix, metadata, PatternOptions);
    }

    private static int Priority(DocumentType type, bool hasHeading)
    {
        if (!hasHeading) return 0;
        return type switch
        {
            DocumentType.Quote => 7,
            DocumentType.BankStatement => 6,
            DocumentType.CreditNote or DocumentType.Statement or DocumentType.DeliveryNoteOrOrder => 5,
            DocumentType.AbridgedTaxInvoice => 4,
            DocumentType.TaxInvoice => 3,
            DocumentType.Receipt or DocumentType.DomainSlip => 2,
            _ => 1,
        };
    }

    private static IReadOnlyList<Cue> BuildCues(DocClassifierOptions options, ExtractionOptions extractionOptions)
    {
        var cues = new List<Cue>();
        void AddWords(DocumentType type, IEnumerable<string> words, bool heading)
        {
            foreach (var word in words.Select(Normalize).Where(word => word.Length > 0).Distinct())
            {
                var phrase = Regex.Escape(word);
                // OCR may use a single space between every letter, even across word boundaries.
                var compact = Regex.Escape(word.Replace(" ", ""));
                var alternatives = phrase == compact ? phrase : $"(?:{phrase}|{compact})";
                cues.Add(new Cue(type, new Regex(WordStart + alternatives + WordEnd, PatternOptions, PatternTimeout), heading));
            }
        }

        if (options.DocumentHeadings is not null)
            foreach (var (type, words) in options.DocumentHeadings)
                AddWords(type, words, heading: true);

        if (options.SupportingCues is not null)
            foreach (var (type, words) in options.SupportingCues)
                AddWords(type, words, heading: false);

        AddWords(DocumentType.EftConfirmation, options.EftKeywords, heading: false);
        AddWords(DocumentType.CardSlip, options.CardMachineKeywords, heading: false);
        AddWords(DocumentType.Quote, options.NonTaxKeywords, heading: true);
        AddWords(DocumentType.Receipt, options.TaxInvoiceKeywords.Where(word =>
            !Regex.IsMatch(word, ExtractionOptions.DefaultTaxInvoiceWordingPattern, PatternOptions)), heading: true);
        AddPattern(DocumentType.TaxInvoice, extractionOptions.TaxInvoiceWordingPattern);
        AddPattern(DocumentType.Quote, extractionOptions.NonTaxDocumentWordingPattern);
        return cues;

        void AddPattern(DocumentType type, string? pattern)
        {
            if (!string.IsNullOrWhiteSpace(pattern))
                cues.Add(new Cue(type, new Regex(pattern, PatternOptions, PatternTimeout), IsHeading: true));
        }
    }

    private static string Normalize(string line)
    {
        var folded = new StringBuilder(line.Length);
        foreach (var character in line.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            folded.Append(character is '–' or '—' or '‑' ? '-' : char.ToLowerInvariant(character));
        }

        var joined = Regex.Replace(folded.ToString(), SpacedLettersPattern,
            match => Regex.Replace(match.Value, WhitespacePattern, ""));
        return Regex.Replace(joined, WhitespacePattern, " ").Trim();
    }

    private sealed record Cue(DocumentType Type, Regex Pattern, bool IsHeading);
    private sealed record Hit(DocumentType Type, string Cue, int Line, int Offset, int Score);
}
