using Companion.Extraction.Ocr;

namespace Companion.Extraction.Logic;

public static class ReceiptTokenConfidence
{
    internal static IReadOnlyCollection<OcrResult.OcrWordResult>[]? AlignToLines(
        string text, IReadOnlyCollection<OcrResult.OcrWordResult> tokens)
    {
        var lines = text.Split('\n');
        var result = new IReadOnlyCollection<OcrResult.OcrWordResult>[lines.Length];
        using var enumerator = tokens.GetEnumerator();
        for (var index = 0; index < lines.Length; index++)
        {
            var words = lines[index].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var lineTokens = new OcrResult.OcrWordResult[words.Length];
            for (var word = 0; word < words.Length; word++)
            {
                if (!enumerator.MoveNext() || words[word] != enumerator.Current.Text) return null;
                lineTokens[word] = enumerator.Current;
            }
            result[index] = lineTokens;
        }
        return enumerator.MoveNext() ? null : result;
    }

    public static double For(string? evidence, IReadOnlyCollection<OcrResult.OcrWordResult> tokens)
    {
        if (string.IsNullOrWhiteSpace(evidence)) return 0;
        var words = evidence.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = tokens.Where(token => !string.IsNullOrWhiteSpace(token.Text)
            && words.Any(word => string.Equals(word.Trim(':', '=', '.'), token.Text.Trim(':', '=', '.'),
                StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches.Length == 0 ? 0 : matches.Average(token => Math.Clamp(token.Confidence, 0, 1));
    }
}
