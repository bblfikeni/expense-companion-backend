using System.Globalization;
using System.Text.RegularExpressions;

namespace Companion.Extraction.Logic;

public static class DateParser
{
    private const string HorizontalWhitespacePattern = @"[ \t]+";
    internal const string ValuePattern = @"\b(?:" + NumericOcr.Digit + "{4}-" + NumericOcr.Digit + "{2}-" +
        NumericOcr.Digit + "{2}|" + NumericOcr.Digit + "{1,2}[/.-]" + NumericOcr.Digit + "{1,2}[/.-]" +
        NumericOcr.Digit + @"{2}(?:" + NumericOcr.Digit + "{2})?|" + NumericOcr.Digit +
        @"{1,2}[ \t]+[A-Za-z]{3,12}\.?[ \t]+" + NumericOcr.Digit + "{2}(?:" + NumericOcr.Digit + @"{2})?)\b";
    private const string MonthPattern = @"\b[A-Za-z]{3,12}\.?";
    private static readonly string[] DateFormats =
        ["d/M/yyyy", "d/M/yy", "d-M-yyyy", "d-M-yy", "d.M.yyyy", "d.M.yy",
         "yyyy-MM-dd", "d MMM yyyy", "d MMM yy", "d MMMM yyyy", "d MMMM yy"];
    private static readonly Dictionary<string, string> AfrikaansMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Januarie"] = "Jan", ["Februarie"] = "Feb", ["Maart"] = "Mar", ["Mrt"] = "Mar",
        ["Mei"] = "May", ["Junie"] = "Jun", ["Julie"] = "Jul", ["Augustus"] = "Aug",
        ["Oktober"] = "Oct", ["Okt"] = "Oct", ["Desember"] = "Dec", ["Des"] = "Dec",
        ["Sept"] = "Sep",
    };

    public static DateOnly? Parse(string? value, DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var spacing = Regex.Replace(NumericOcr.Normalize(value.Trim()), HorizontalWhitespacePattern, " ");
        var text = Regex.Replace(spacing, MonthPattern, match =>
        {
            var month = match.Value.TrimEnd('.');
            return AfrikaansMonths.GetValueOrDefault(month, month);
        });
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        culture.DateTimeFormat.Calendar.TwoDigitYearMax = Math.Max(99, today.Year);
        if (!DateOnly.TryParseExact(text, DateFormats, culture,
                DateTimeStyles.None, out var date)) return null;
        return date > today || date < today.AddYears(-5) ? null : date;
    }
}
