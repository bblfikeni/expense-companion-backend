using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Companion.Core.Interfaces;
using Companion.Data;
using Companion.Data.Extensions;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Companion.Extraction;
using Companion.Extraction.Configuration;
using Companion.Extraction.Ocr;
using Microsoft.EntityFrameworkCore;

internal static class DatabaseBenchmark
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> ImportAsync()
    {
        using var cancellation = new CommandCancellation();
        var ct = cancellation.Token;
        var directory = Directory.CreateTempSubdirectory("companion-synthetic-");
        try
        {
            var start = new ProcessStartInfo("python3") { UseShellExecute = false };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "generate_corpus.py"));
            start.ArgumentList.Add(directory.FullName);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the synthetic corpus generator.");
            try
            {
                await process.WaitForExitAsync(ct);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException("The synthetic corpus generator failed.");
            return await ImportGeneratedFixturesAsync(Path.Combine(directory.FullName, "labels.json"), ct);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<int> ImportGeneratedFixturesAsync(string manifest, CancellationToken ct)
    {
        var labels = JsonSerializer.Deserialize<ReceiptLabel[]>(await File.ReadAllTextAsync(manifest, ct), Json)
            ?? throw new InvalidDataException("The synthetic manifest is empty.");
        if (labels.Length != 30 || !labels.Select(label => label.File).Order()
            .SequenceEqual(Enumerable.Range(1, 30).Select(index => $"sa-{index:00}.jpg")))
            throw new InvalidDataException("Use the synthetic South African generator manifest.");

        var folder = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var fixtures = new List<(ReceiptLabel Label, byte[] Bytes, string Hash)>();
        foreach (var label in labels)
        {
            var file = new FileInfo(Path.Combine(folder, label.File));
            if (file.LinkTarget is not null || file.Length is <= 2 or > IImageStore.MaximumImageBytes ||
                label.Language is not ("en" or "af") ||
                label.Group is not ("standard" or "thermal" or "crumpled" or "fuel" or "mixed-rate"))
                throw new InvalidDataException("Invalid synthetic JPEG fixture or metadata.");
            var bytes = await File.ReadAllBytesAsync(file.FullName, ct);
            if (bytes.Length is <= 2 or > IImageStore.MaximumImageBytes || bytes[0] != 0xff || bytes[1] != 0xd8)
                throw new InvalidDataException("The fixture must be a JPEG within the image cap.");
            fixtures.Add((label, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        if (fixtures.Select(fixture => fixture.Hash).Distinct().Count() != fixtures.Count)
            throw new InvalidDataException("The synthetic fixtures must have distinct image hashes.");

        await using var db = OpenDatabase();
        var repository = new OcrBenchmarkRepository(db);
        foreach (var (label, bytes, hash) in fixtures)
        {
            var fields = new BenchmarkFields(label.Vendor, label.Date, label.TotalCents, label.VatCents, label.VatNumber);
            await repository.SaveSyntheticFixtureAsync(hash, label.File, label.Group, label.Language, bytes, fields, DateTimeOffset.UtcNow, ct);
        }
        Console.WriteLine($"Processed {labels.Length} synthetic fixtures. Existing labels were preserved.");
        return 0;
    }

    public static async Task<int> RunAsync(string origin, Func<string, Task<Measurement>> tesseract)
    {
        using var cancellation = new CommandCancellation();
        var ct = cancellation.Token;
        await using var db = OpenDatabase();
        var repository = new OcrBenchmarkRepository(db);
        var ids = await repository.FixtureIdsAsync(ct);
        if (ids.Count == 0)
        {
            Console.WriteLine("No flagged benchmark images.");
            return 0;
        }

        var config = new PaddleShadowOptions { Endpoint = origin };
        config.Validate();
        using var paddle = new PaddleOcrEngine(PaddleOcrEngine.CreateClient(), config);
        string? tesseractVersion = null;
        var failures = 0;
        foreach (var id in ids)
        {
            var input = await repository.ImageAsync(id, ct);
            if (input is null) continue;
            // The fixture JPEG is the common normalised input. Each engine owns its copy and result write.
            var primaryInput = input.ToArray();
            var shadowInput = input.ToArray();
            var primary = RunEngineAsync(id, ExpenseExtraction.PrimaryEngine, async () =>
            {
                tesseractVersion ??= await TesseractVersionAsync(ct);
                var name = Path.GetTempFileName();
                try
                {
                    await File.WriteAllBytesAsync(name, primaryInput, ct);
                    var measured = await tesseract(name);
                    return (measured.Ocr, measured.CpuMilliseconds, measured.PeakRssKiB, tesseractVersion);
                }
                finally { File.Delete(name); }
            }, ct);
            var shadow = RunEngineAsync(id, ExpenseExtraction.ShadowEngine, async () =>
            {
                var measured = await paddle.ExtractMeasuredAsync(shadowInput, ct);
                if (string.IsNullOrWhiteSpace(measured.Version))
                    throw new InvalidDataException("The PaddleOCR sidecar did not report its version.");
                return (measured.Result, measured.CpuMilliseconds, measured.PeakRssKiB, measured.Version);
            }, ct);
            failures += (await Task.WhenAll(primary, shadow)).Count(success => !success);
        }
        Console.WriteLine($"Processed {ids.Count} flagged images across two engines. Engine failures: {failures}.");
        return failures == 0 ? 0 : 1;
    }

    private static async Task<bool> RunEngineAsync(Guid id, string engine,
        Func<Task<(OcrResult Ocr, double CpuMs, long PeakRssKiB, string Version)>> run, CancellationToken ct)
    {
        var result = new BenchmarkEngineResult { ImageId = id, Engine = engine, StartedAt = DateTimeOffset.UtcNow };
        var started = Stopwatch.GetTimestamp();
        try
        {
            var sample = await run();
            result.LatencyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            result.Version = sample.Version;
            result.CpuMs = sample.CpuMs;
            result.PeakRssKiB = sample.PeakRssKiB;
            result.RawText = sample.Ocr.Text;
            result.Boxes = JsonSerializer.Serialize(sample.Ocr.Lines.SelectMany(line => line.Words).Select(word => new
            {
                word.Text, word.Confidence, word.BoundingBox.X, word.BoundingBox.Y,
                word.BoundingBox.Width, word.BoundingBox.Height,
            }), Json);
            var page = ReceiptExtractionProcessor.AnalyzePage(1, null, sample.Ocr);
            var parsed = ReceiptExtractionProcessor.Summarize([page],
                DateOnly.FromDateTime(result.StartedAt.UtcDateTime), new ExtractionOptions());
            result.Fields = JsonSerializer.Serialize(new BenchmarkFields(parsed.Vendor, parsed.Date, parsed.TotalCents,
                parsed.VatAmountCents, parsed.VatNumber), Json);
            result.Error = page.FailureReason;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            result.LatencyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            result.Error = exception.GetType().Name;
        }

        await using var db = OpenDatabase();
        await new OcrBenchmarkRepository(db).SaveRunAsync(result, ct);
        return result.Error is null;
    }

    private static async Task<string> TesseractVersionAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var start = new ProcessStartInfo("tesseract", "--version") { RedirectStandardOutput = true, UseShellExecute = false };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Tesseract is unavailable.");
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(output)
                ? output.Split('\n', 2)[0].Trim() : throw new InvalidDataException("Tesseract did not report a version.");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static CompanionDbContext OpenDatabase()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__CompanionDb");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set ConnectionStrings__CompanionDb for the benchmark command.");
        var options = new DbContextOptionsBuilder<CompanionDbContext>();
        options.UseCompanionDatabase(connection, new CompanionPostgresOptions());
        return new CompanionDbContext(options.Options);
    }

    private sealed class CommandCancellation : IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        public CancellationToken Token => _source.Token;
        public CommandCancellation() => Console.CancelKeyPress += Cancel;
        private void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            _source.Cancel();
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= Cancel;
            _source.Dispose();
        }
    }
}
