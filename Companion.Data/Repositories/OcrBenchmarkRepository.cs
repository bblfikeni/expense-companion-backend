using System.Text;
using System.Text.Json;
using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class OcrBenchmarkRepository(CompanionDbContext db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private IQueryable<BenchmarkImage> Flagged => db.Set<BenchmarkImage>().AsNoTracking()
        .Where(image => image.IsBenchmark && image.Source == "synthetic");

    public async Task<BenchmarkPage> ListAsync(BenchmarkFilter filter, int page, int pageSize, CancellationToken ct)
    {
        var query = Filter(filter);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(image => image.Name).ThenBy(image => image.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(image => new BenchmarkListItem(image.Id, image.Name, image.Category, image.Language,
                image.GroundTruth != null, image.Verdict == null ? null : image.Verdict.Choice,
                image.Results.Select(result => new BenchmarkRunStatus(result.Engine, result.Error)).ToArray()))
            .ToListAsync(ct);
        return new BenchmarkPage(rows, total, page, pageSize);
    }

    public async Task<BenchmarkDetail?> DetailAsync(Guid id, CancellationToken ct)
    {
        var row = await Flagged.Where(image => image.Id == id)
            .Select(image => new { image.Id, image.Name, image.Category, image.Language, image.Sha256,
                image.GroundTruth, image.Verdict, image.Results }).SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        var truth = row.GroundTruth;
        return new BenchmarkDetail(row.Id, row.Name, row.Category, row.Language, row.Sha256,
            truth is null ? null : new BenchmarkLabel(ReadFields(truth.Fields)!, truth.Labeller, truth.LabelledAt, truth.Notes),
            row.Verdict, row.Results.Select(result => ToRun(result, ReadFields(truth?.Fields))).ToArray());
    }

    public Task<byte[]?> ImageAsync(Guid id, CancellationToken ct) =>
        Flagged.Where(image => image.Id == id).Select(image => image.Jpeg).SingleOrDefaultAsync(ct);

    public Task<List<Guid>> FixtureIdsAsync(CancellationToken ct) => Flagged.OrderBy(image => image.Name)
        .ThenBy(image => image.Id).Select(image => image.Id).ToListAsync(ct);

    public async Task SaveSyntheticFixtureAsync(string sha256, string name, string category, string language,
        byte[] jpeg, BenchmarkFields fields, DateTimeOffset now, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var json = JsonSerializer.Serialize(fields, Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH imported AS (
                INSERT INTO benchmark_images (id, sha256, name, category, language, source, is_benchmark, jpeg, added_at)
                VALUES ({id}, {sha256}, {name}, {category}, {language}, 'synthetic', true, {jpeg}, {now})
                ON CONFLICT (sha256) DO NOTHING
                RETURNING id
            )
            INSERT INTO ground_truth (image_id, fields, labeller, labelled_at, notes)
            SELECT id, CAST({json} AS jsonb), 'fixture-generator', {now}, 'Generated fictional receipt'
            FROM imported
            """, ct);
    }

    public async Task<bool> SaveLabelAsync(Guid id, BenchmarkFields fields, string? notes, Guid user,
        DateTimeOffset now, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(fields, Json);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ground_truth (image_id, fields, labeller, labelled_at, notes)
            SELECT id, CAST({json} AS jsonb), {user.ToString("D")}, {now}, {notes}
            FROM benchmark_images WHERE id = {id} AND is_benchmark AND source = 'synthetic'
            ON CONFLICT (image_id) DO UPDATE SET fields = EXCLUDED.fields, labeller = EXCLUDED.labeller,
                labelled_at = EXCLUDED.labelled_at, notes = EXCLUDED.notes
            """, ct) > 0;
    }

    public async Task<bool> SaveVerdictAsync(Guid id, string choice, string? notes, Guid user,
        DateTimeOffset now, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO benchmark_verdicts (image_id, choice, reviewer, reviewed_at, notes)
            SELECT id, {choice}, {user}, {now}, {notes}
            FROM benchmark_images WHERE id = {id} AND is_benchmark AND source = 'synthetic'
            ON CONFLICT (image_id) DO UPDATE SET choice = EXCLUDED.choice, reviewer = EXCLUDED.reviewer,
                reviewed_at = EXCLUDED.reviewed_at, notes = EXCLUDED.notes
            """, ct) > 0;

    public Task SaveRunAsync(BenchmarkEngineResult run, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO benchmark_engine_results
                (image_id, engine, version, fields, raw_text, boxes, error, latency_ms, cpu_ms, peak_rss_ki_b, started_at)
            SELECT id, {run.Engine}, {run.Version}, CAST({run.Fields} AS jsonb), {run.RawText},
                CAST({run.Boxes} AS jsonb), {run.Error}, {run.LatencyMs}, {run.CpuMs}, {run.PeakRssKiB}, {run.StartedAt}
            FROM benchmark_images WHERE id = {run.ImageId} AND is_benchmark AND source = 'synthetic'
            ON CONFLICT (image_id, engine) DO UPDATE SET version = EXCLUDED.version, fields = EXCLUDED.fields,
                raw_text = EXCLUDED.raw_text, boxes = EXCLUDED.boxes, error = EXCLUDED.error,
                latency_ms = EXCLUDED.latency_ms, cpu_ms = EXCLUDED.cpu_ms, peak_rss_ki_b = EXCLUDED.peak_rss_ki_b,
                started_at = EXCLUDED.started_at
            WHERE benchmark_engine_results.started_at <= EXCLUDED.started_at
            """, ct);

    public async Task<BenchmarkSummary> SummaryAsync(BenchmarkFilter filter, CancellationToken ct)
    {
        var rows = await ScoreRowsAsync(filter, ct);
        var engines = new[] { ExpenseExtraction.PrimaryEngine, ExpenseExtraction.ShadowEngine }.Select(engine =>
        {
            var runs = rows.SelectMany(row => row.Runs.Where(run => run.Engine == engine)
                .Select(run => new { Run = run, Matches = BenchmarkScoring.Compare(ReadFields(row.Truth), ReadFields(run.Fields), run.Error) }))
                .ToArray();
            var measured = runs.Where(item => item.Run.Error is null).ToArray();
            var timings = measured.Select(item => item.Run.LatencyMs).Order().ToArray();
            double? Percentile(double percentile) => timings.Length == 0 ? null : timings[(int)Math.Ceiling(timings.Length * percentile) - 1];
            return new BenchmarkEngineSummary(engine, runs.Length, runs.Count(item => item.Run.Error != null),
                runs.Count(item => item.Matches != null),
                new BenchmarkFieldCounts(runs.Count(item => item.Matches?.Vendor == true), runs.Count(item => item.Matches?.Date == true),
                    runs.Count(item => item.Matches?.TotalCents == true), runs.Count(item => item.Matches?.VatCents == true),
                    runs.Count(item => item.Matches?.VatNumber == true)),
                Percentile(.5), Percentile(.95), measured.Select(item => item.Run.CpuMs).Average(),
                measured.Select(item => item.Run.PeakRssKiB).Max());
        }).ToArray();
        return new BenchmarkSummary(rows.Count, rows.Count(row => row.Truth != null), engines,
            rows.Where(row => row.Verdict != null).GroupBy(row => row.Verdict!).ToDictionary(group => group.Key, group => group.Count()));
    }

    public async Task<string> ExportAsync(BenchmarkFilter filter, CancellationToken ct)
    {
        var rows = await ScoreRowsAsync(filter, ct);
        var csv = new StringBuilder("image_id,name,category,language,engine,version,error,latency_ms,cpu_ms,peak_rss_kib,vendor,date,total_cents,vat_cents,vat_number,truth_vendor,truth_date,truth_total_cents,truth_vat_cents,truth_vat_number,vendor_match,date_match,total_match,vat_match,vat_number_match,verdict\r\n");
        foreach (var row in rows)
        {
            foreach (var engine in new[] { ExpenseExtraction.PrimaryEngine, ExpenseExtraction.ShadowEngine })
            {
                var run = row.Runs.SingleOrDefault(item => item.Engine == engine);
                var truth = ReadFields(row.Truth);
                var fields = ReadFields(run?.Fields);
                var matches = run is null ? null : BenchmarkScoring.Compare(truth, fields, run.Error);
                csv.AppendJoin(',', new object?[] { row.Id, row.Name, row.Category, row.Language, engine, run?.Version,
                    run?.Error, run?.LatencyMs, run?.CpuMs, run?.PeakRssKiB, fields?.Vendor, fields?.Date, fields?.TotalCents,
                    fields?.VatCents, fields?.VatNumber, truth?.Vendor, truth?.Date, truth?.TotalCents, truth?.VatCents,
                    truth?.VatNumber, matches?.Vendor, matches?.Date, matches?.TotalCents, matches?.VatCents,
                    matches?.VatNumber, row.Verdict }.Select(CsvCell)).Append("\r\n");
            }
        }
        return csv.ToString();
    }

    private static string CsvCell(object? value)
    {
        var text = value is DateOnly date ? date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (value is string && (text.StartsWith('\t') || text.StartsWith('\r') || text.StartsWith('\n') ||
            text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private Task<List<ScoreRow>> ScoreRowsAsync(BenchmarkFilter filter, CancellationToken ct) =>
        Filter(filter).OrderBy(image => image.Name).ThenBy(image => image.Id)
            .Select(image => new ScoreRow(image.Id, image.Name, image.Category, image.Language,
                image.GroundTruth == null ? null : image.GroundTruth.Fields, image.Verdict == null ? null : image.Verdict.Choice,
                image.Results.Select(run => new RunScore(run.Engine, run.Version, run.Fields, run.Error,
                    run.LatencyMs, run.CpuMs, run.PeakRssKiB)).ToArray())).ToListAsync(ct);

    private IQueryable<BenchmarkImage> Filter(BenchmarkFilter filter)
    {
        var query = Flagged;
        if (filter.Category is { } category) query = query.Where(image => image.Category == category);
        if (filter.Language is { } language) query = query.Where(image => image.Language == language);
        if (filter.Labelled is { } labelled) query = query.Where(image => (image.GroundTruth != null) == labelled);
        if (filter.Verdict is { } verdict) query = query.Where(image => image.Verdict != null && image.Verdict.Choice == verdict);
        return query;
    }

    private static BenchmarkRun ToRun(BenchmarkEngineResult result, BenchmarkFields? truth)
    {
        var fields = ReadFields(result.Fields);
        return new BenchmarkRun(result.Engine, result.Version, fields, result.RawText,
            result.Boxes is null ? null : JsonSerializer.Deserialize<JsonElement>(result.Boxes, Json),
            result.Error, result.LatencyMs, result.CpuMs, result.PeakRssKiB, result.StartedAt,
            BenchmarkScoring.Compare(truth, fields, result.Error));
    }

    private static BenchmarkFields? ReadFields(string? value) =>
        value is null ? null : JsonSerializer.Deserialize<BenchmarkFields>(value, Json);

    private sealed record ScoreRow(Guid Id, string Name, string Category, string Language,
        string? Truth, string? Verdict, RunScore[] Runs);
    private sealed record RunScore(string Engine, string? Version, string? Fields, string? Error, double LatencyMs,
        double? CpuMs, long? PeakRssKiB);
}

public sealed record BenchmarkFields(string? Vendor, DateOnly? Date, long? TotalCents, long? VatCents, string? VatNumber);
public sealed record BenchmarkMatches(bool Vendor, bool Date, bool TotalCents, bool VatCents, bool VatNumber);
public sealed record BenchmarkFilter(string? Category = null, string? Language = null, bool? Labelled = null, string? Verdict = null);
public sealed record BenchmarkPage(IReadOnlyList<BenchmarkListItem> Items, int Total, int Page, int PageSize);
public sealed record BenchmarkListItem(Guid Id, string Name, string Category, string Language, bool Labelled, string? Verdict,
    IReadOnlyList<BenchmarkRunStatus> Runs);
public sealed record BenchmarkRunStatus(string Engine, string? Error);
public sealed record BenchmarkDetail(Guid Id, string Name, string Category, string Language, string Sha256,
    BenchmarkLabel? GroundTruth, BenchmarkVerdict? Verdict, IReadOnlyList<BenchmarkRun> Runs);
public sealed record BenchmarkLabel(BenchmarkFields Fields, string Labeller, DateTimeOffset LabelledAt, string? Notes);
public sealed record BenchmarkRun(string Engine, string? Version, BenchmarkFields? Fields, string? RawText, JsonElement? Boxes,
    string? Error, double LatencyMs, double? CpuMs, long? PeakRssKiB, DateTimeOffset StartedAt, BenchmarkMatches? Matches);
public sealed record BenchmarkFieldCounts(int Vendor, int Date, int TotalCents, int VatCents, int VatNumber);
public sealed record BenchmarkEngineSummary(string Engine, int Attempted, int Failed, int Scored, BenchmarkFieldCounts Correct,
    double? P50LatencyMs, double? P95LatencyMs, double? MeanCpuMs, long? PeakRssKiB);
public sealed record BenchmarkSummary(int Images, int Labelled, IReadOnlyList<BenchmarkEngineSummary> Engines,
    IReadOnlyDictionary<string, int> Verdicts);

public static class BenchmarkScoring
{
    public static BenchmarkMatches? Compare(BenchmarkFields? expected, BenchmarkFields? actual, string? error)
    {
        if (expected is null) return null;
        if (actual is null || error is not null) return new(false, false, false, false, false);
        return new(NormalizeVendor(expected.Vendor) == NormalizeVendor(actual.Vendor), expected.Date == actual.Date,
            expected.TotalCents == actual.TotalCents, expected.VatCents == actual.VatCents, expected.VatNumber == actual.VatNumber);
    }

    private static string? NormalizeVendor(string? value) => value is null ? null
        : string.Join(' ', value.Normalize(NormalizationForm.FormKC).ToUpperInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
