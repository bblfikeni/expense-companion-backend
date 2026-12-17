using Companion.Extraction.Localization;
using Microsoft.Extensions.Options;

namespace Companion.Extraction.Configuration;

internal sealed class ExtractionOptionsValidator : IValidateOptions<ExtractionOptions>
{
    public ValidateOptionsResult Validate(string? name, ExtractionOptions options)
    {
        if (!options.Enabled)
            return ValidateOptionsResult.Success;

        var errors = new List<string>();
        if (!ExtractionOptions.HasCompatibleImageLimit(options.MaxImagesPerExpense))
            errors.Add($"Extraction:MaxImagesPerExpense must equal the gateway limit of {ExtractionOptions.ApiMaximumImagesPerExpense}.");
        if (options.MessageTimeoutSeconds is <= 0 or > ExtractionOptions.MaxMessageTimeoutSeconds)
            errors.Add($"Extraction:MessageTimeoutSeconds must be between 1 and {ExtractionOptions.MaxMessageTimeoutSeconds}.");
        if (options.OcrTimeoutSeconds is <= 0 or > 4_294_967)
            errors.Add("Extraction:OcrTimeoutSeconds must be between 1 and 4294967.");
        if (options.OcrMaxConcurrency <= 0)
            errors.Add("Extraction:OcrMaxConcurrency must be positive.");
        if (options.OcrPageSegmentationMode is < 0 or > 13)
            errors.Add("Extraction:OcrPageSegmentationMode must be between 0 and 13.");
        if (string.IsNullOrWhiteSpace(options.OcrExecutablePath) || options.OcrExecutablePath.Contains('\0'))
            errors.Add("Extraction:OcrExecutablePath must specify a valid Tesseract executable name or path.");
        if (options.MaxRetries < 0 || options.RetryBackoffBaseSeconds < 0)
            errors.Add("Extraction:MaxRetries and Extraction:RetryBackoffBaseSeconds must be nonnegative.");
        if (options.VatToleranceCents < 0)
            errors.Add("Extraction:VatToleranceCents must be nonnegative.");
        if (options.StandardVatRates?.Any(rate => rate is null || rate.Percent is <= 0 or > 100) == true)
            errors.Add("Extraction:StandardVatRates must contain percentages greater than 0 and at most 100.");
        if (!IsScore(options.AutoQualifyThreshold) || !IsScore(options.NeedsReviewThreshold) ||
            !IsScore(options.CriticalFieldMinimum) || options.NeedsReviewThreshold > options.AutoQualifyThreshold)
            errors.Add("Extraction confidence thresholds must be between 0 and 1, with NeedsReviewThreshold at or below AutoQualifyThreshold.");
        if (!DocClassifier.IsValidWordingPattern(options.TaxInvoiceWordingPattern))
            errors.Add("Extraction:TaxInvoiceWordingPattern must be a valid regular expression.");
        if (!DocClassifier.IsValidWordingPattern(options.NonTaxDocumentWordingPattern))
            errors.Add("Extraction:NonTaxDocumentWordingPattern must be a valid regular expression.");
        if (options.DocumentClassification is { } classification && !HasValidDocumentCues(classification))
            errors.Add("Extraction:DocumentClassification must contain valid document types and non-null cue lists and keywords.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static bool IsScore(double value) => value is >= 0 and <= 1;

    private static bool HasValidDocumentCues(DocClassifierOptions options)
        => AreCueListsValid(options.DocumentHeadings) && AreCueListsValid(options.SupportingCues) &&
           AreWordsValid(options.TaxInvoiceKeywords) && AreWordsValid(options.NonTaxKeywords) &&
           AreWordsValid(options.EftKeywords) && AreWordsValid(options.CardMachineKeywords) &&
           AreWordsValid(options.EnglishMonthNames) && AreWordsValid(options.AfrikaansMonthNames);

    private static bool AreCueListsValid(Dictionary<DocumentType, string[]>? cues)
        => cues is null || cues.All(cue => Enum.IsDefined(cue.Key) && AreWordsValid(cue.Value));

    private static bool AreWordsValid(IEnumerable<string>? words)
        => words is not null && words.All(word => word is not null);
}
