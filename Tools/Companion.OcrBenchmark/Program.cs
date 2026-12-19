using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Companion.Extraction;
using Companion.Extraction.Configuration;
using Companion.Extraction.Ocr;

if (args is ["import-synthetic"])
    return await DatabaseBenchmark.ImportAsync();
if (args is ["rerun", var origin])
    return await DatabaseBenchmark.RunAsync(origin, RunTesseractAsync);

if (args is not [var labelsPath, var paddleOrigin, var outcomePath])
{
    Console.Error.WriteLine("Usage: Companion.OcrBenchmark import-synthetic | rerun <PaddleOCR origin> | <labels.json> <PaddleOCR origin> <report.json>");
    return 2;
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
var fixtures = JsonSerializer.Deserialize<ReceiptLabel[]>(await File.ReadAllTextAsync(labelsPath), json)
    ?? throw new InvalidDataException("The label manifest must contain receipts.");
if (fixtures.Length == 0 || fixtures.Select(receipt => receipt.File).Distinct().Count() != fixtures.Length)
    throw new InvalidDataException("The manifest must contain unique receipt filenames.");

var directory = Path.GetDirectoryName(Path.GetFullPath(labelsPath))!;
var paddleOptions = new PaddleShadowOptions { Endpoint = paddleOrigin };
paddleOptions.Validate();
using var paddle = new PaddleOcrEngine(PaddleOcrEngine.CreateClient(), paddleOptions);
using (var readinessTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
{
    while (!await paddle.IsReadyAsync(readinessTimeout.Token))
        await Task.Delay(TimeSpan.FromSeconds(1), readinessTimeout.Token);
}
var extraction = new ExtractionOptions();
var samples = new List<Sample>();
var first = Path.Combine(directory, fixtures[0].File);
await RunTesseractAsync(first);
await paddle.ExtractMeasuredAsync(await File.ReadAllBytesAsync(first), CancellationToken.None);

for (var index = 0; index < fixtures.Length; index++)
{
    var label = fixtures[index];
    var file = Path.Combine(directory, label.File);
    foreach (var engine in index % 2 == 0
        ? new[] { ExpenseExtraction.PrimaryEngine, ExpenseExtraction.ShadowEngine }
        : [ExpenseExtraction.ShadowEngine, ExpenseExtraction.PrimaryEngine])
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var measured = engine == ExpenseExtraction.PrimaryEngine
                ? await RunTesseractAsync(file)
                : await RunPaddleAsync(file);
            var receipt = ReceiptExtractionProcessor.Summarize(
                [ReceiptExtractionProcessor.AnalyzePage(1, null, measured.Ocr)],
                DateOnly.FromDateTime(DateTime.UtcNow), extraction);
            samples.Add(new Sample(label.File, label.Group, label.Language, engine,
                Match(label, receipt), measured.CpuMilliseconds, measured.PeakRssKiB,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, null));
        }
        catch (Exception exception) when (exception is OcrProcessException or OcrTimeout or InvalidDataException or OperationCanceledException)
        {
            samples.Add(new Sample(label.File, label.Group, label.Language, engine, new(false, false, false, false, false),
                null, null, Stopwatch.GetElapsedTime(started).TotalMilliseconds, exception.GetType().Name));
        }
    }
}

var report = new
{
    count = fixtures.Length,
    overall = samples.GroupBy(sample => sample.Engine).Select(group => Summary(group.Key, group)),
    byGroup = samples.GroupBy(sample => new { sample.Group, sample.Engine })
        .Select(group => new { group.Key.Group, summary = Summary(group.Key.Engine, group) }),
    byLanguage = samples.GroupBy(sample => new { sample.Language, sample.Engine })
        .Select(group => new { group.Key.Language, summary = Summary(group.Key.Engine, group) }),
    samples,
};
await File.WriteAllTextAsync(outcomePath, JsonSerializer.Serialize(report, json) + "\n");
return 0;

async Task<Measurement> RunPaddleAsync(string image)
{
    var measured = await paddle.ExtractMeasuredAsync(await File.ReadAllBytesAsync(image), CancellationToken.None);
    return new Measurement(measured.Result, measured.CpuMilliseconds, measured.PeakRssKiB);
}

static async Task<Measurement> RunTesseractAsync(string image)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var metrics = Path.GetTempFileName();
    try
    {
        var start = new ProcessStartInfo("/usr/bin/time")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        start.Environment["OMP_THREAD_LIMIT"] = "1";
        start.Environment["LC_ALL"] = "C";
        foreach (var argument in new[] { "-o", metrics, "-f", "%U %S %M", "tesseract", image,
                     "stdout", "-l", "eng+afr", "--psm", "6", "tsv" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new OcrProcessException("Tesseract failed to start.");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try
        {
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw new OcrTimeout();
        }
        if (process.ExitCode != 0)
            throw new OcrProcessException("Tesseract failed on a benchmark fixture.");
        var values = (await File.ReadAllTextAsync(metrics)).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != 3 || !double.TryParse(values[0], CultureInfo.InvariantCulture, out var user) ||
            !double.TryParse(values[1], CultureInfo.InvariantCulture, out var system) ||
            !long.TryParse(values[2], CultureInfo.InvariantCulture, out var memory))
            throw new InvalidDataException("GNU time did not produce the requested benchmark measurements.");
        return new Measurement(TesseractTsv.Parse(await output, timeout.Token), (user + system) * 1000, memory);
    }
    finally { File.Delete(metrics); }
}

static FieldMatches Match(ReceiptLabel label, ExtractionResult actual) => new(
    NormalizeVendor(label.Vendor) == NormalizeVendor(actual.Vendor),
    label.Date == actual.Date, label.TotalCents == actual.TotalCents, label.VatCents == actual.VatAmountCents,
    label.VatNumber == actual.VatNumber);

static string? NormalizeVendor(string? value)
    => value is null ? null : string.Join(' ', value.Normalize(NormalizationForm.FormKC).ToUpperInvariant()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

static object Summary(string engine, IEnumerable<Sample> group)
{
    var items = group.ToArray();
    var measured = items.Where(sample => sample.Failure is null).ToArray();
    return new
    {
        engine, total = items.Length, failures = items.Length - measured.Length,
        vendorCorrect = items.Count(item => item.Matches.Vendor), dateCorrect = items.Count(item => item.Matches.Date),
        totalCorrect = items.Count(item => item.Matches.Total), vatCorrect = items.Count(item => item.Matches.Vat),
        vatNumberCorrect = items.Count(item => item.Matches.VatNumber),
        p50WallMilliseconds = Percentile(measured.Select(item => item.WallMilliseconds), 0.50),
        p95WallMilliseconds = Percentile(measured.Select(item => item.WallMilliseconds), 0.95),
        meanCpuMilliseconds = measured.Select(item => item.CpuMilliseconds).Average(),
        peakRssKiB = measured.Select(item => item.PeakRssKiB).Max(),
    };
}

static double? Percentile(IEnumerable<double> values, double percentile)
{
    var sorted = values.Order().ToArray();
    return sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];
}

internal sealed record ReceiptLabel(string File, string Group, string Language, string? Vendor, DateOnly? Date,
    long? TotalCents, long? VatCents, string? VatNumber);
internal sealed record FieldMatches(bool Vendor, bool Date, bool Total, bool Vat, bool VatNumber);
internal sealed record Measurement(OcrResult Ocr, double CpuMilliseconds, long PeakRssKiB);
internal sealed record Sample(string File, string Group, string Language, string Engine, FieldMatches Matches,
    double? CpuMilliseconds, long? PeakRssKiB, double WallMilliseconds, string? Failure);
