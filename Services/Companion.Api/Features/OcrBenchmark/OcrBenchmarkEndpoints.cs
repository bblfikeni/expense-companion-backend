using System.Security.Claims;
using System.Text;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace Companion.Api.Features.OcrBenchmark;

public static class OcrBenchmarkEndpoints
{
    public const string Policy = "ocr-benchmark:admin";

    public static void MapOcrBenchmarkEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/ocr-benchmark").RequireAuthorization(Policy);
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        group.MapGet("/access", () => Results.NoContent());
        group.MapGet("/images", async ([AsParameters] Query query, OcrBenchmarkRepository repository, CancellationToken ct) =>
            query.Valid ? Results.Ok(await repository.ListAsync(query.Filter, query.Page ?? 1, query.PageSize ?? 20, ct))
                : Results.BadRequest(new { message = "Invalid benchmark filters or page." }));
        group.MapGet("/images/{id:guid}", async (Guid id, OcrBenchmarkRepository repository, CancellationToken ct) =>
            await repository.DetailAsync(id, ct) is { } detail ? Results.Ok(detail) : Results.NotFound());
        group.MapGet("/images/{id:guid}/preview", async (Guid id, OcrBenchmarkRepository repository, CancellationToken ct) =>
            await repository.ImageAsync(id, ct) is { } image ? Results.File(image, "image/jpeg") : Results.NotFound());
        group.MapPut("/images/{id:guid}/ground-truth", SaveGroundTruthAsync);
        group.MapPut("/images/{id:guid}/verdict", SaveVerdictAsync);
        group.MapGet("/summary", async ([AsParameters] Query query, OcrBenchmarkRepository repository, CancellationToken ct) =>
            query.Valid ? Results.Ok(await repository.SummaryAsync(query.Filter, ct)) : Results.BadRequest());
        group.MapGet("/export.csv", async ([AsParameters] Query query, OcrBenchmarkRepository repository, CancellationToken ct) =>
            query.Valid ? Results.File(Encoding.UTF8.GetBytes(await repository.ExportAsync(query.Filter, ct)),
                "text/csv; charset=utf-8", "ocr-benchmark.csv") : Results.BadRequest());
    }

    private static async Task<IResult> SaveGroundTruthAsync(Guid id, LabelInput input, ClaimsPrincipal user,
        OcrBenchmarkRepository repository, TimeProvider clock, CancellationToken ct)
    {
        if (input.Fields is not { } fields || input.Notes?.Length > 2000 || fields.Vendor?.Length > 255 ||
            fields.VatNumber is { } vat && (vat.Length != 10 || vat[0] != '4' || vat.Any(value => value is < '0' or > '9')))
            return Results.BadRequest(new { message = "Check the receipt fields, ten-digit VAT number and notes." });
        var actor = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        return await repository.SaveLabelAsync(id, fields, input.Notes?.Trim(), actor, clock.GetUtcNow(), ct)
            ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> SaveVerdictAsync(Guid id, VerdictInput input, ClaimsPrincipal user,
        OcrBenchmarkRepository repository, TimeProvider clock, CancellationToken ct)
    {
        if (!IsVerdict(input.Choice) || input.Notes?.Length > 2000 ||
            input.PrimaryAttemptId == Guid.Empty || input.ShadowAttemptId == Guid.Empty)
            return Results.BadRequest(new { message = "Choose a valid verdict for both OCR attempts and keep notes under 2000 characters." });
        var actor = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        return (await repository.SaveVerdictAsync(id, input.Choice!, input.Notes?.Trim(), actor,
            input.PrimaryAttemptId, input.ShadowAttemptId, clock.GetUtcNow(), ct)) switch
        {
            BenchmarkVerdictSave.Saved => Results.NoContent(),
            BenchmarkVerdictSave.AttemptsChanged => Results.Conflict(new { message = "OCR attempts changed. Reload the receipt before saving your verdict." }),
            _ => Results.NotFound(),
        };
    }

    private static bool IsVerdict(string? input) =>
        input is ExpenseExtraction.PrimaryEngine or ExpenseExtraction.ShadowEngine or "tie" or "neither";

    public sealed record LabelInput(BenchmarkFields? Fields, string? Notes);
    public sealed record VerdictInput(string? Choice, string? Notes, Guid PrimaryAttemptId, Guid ShadowAttemptId);
    public sealed record Query([FromQuery] string? Category, [FromQuery] string? Language, [FromQuery] bool? Labelled,
        [FromQuery] string? Verdict, [FromQuery] int? Page, [FromQuery] int? PageSize)
    {
        public bool Valid => (Page is null or >= 1 and <= 100000) && (PageSize is null or >= 1 and <= 100) &&
            Category?.Length is null or <= 40 && Language?.Length is null or <= 10 && (Verdict is null || IsVerdict(Verdict));
        public BenchmarkFilter Filter => new(Category, Language, Labelled, Verdict);
    }
}
