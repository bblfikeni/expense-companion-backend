using System.Security.Claims;
using Companion.Api.Features.Billing;
using Companion.Api.Features.Images;
using Companion.Data.Models;
using Companion.Data.Repositories;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Companion.Api.Features.Proofs;

internal static class ExpensePdfEndpoints
{
    private const string PdfMediaType = "application/pdf";

    public static void MapExpensePdfEndpoints(this WebApplication app)
    {
        var proofs = app.MapGroup("/api/expenses/{expenseId:guid}/proof/pdf").WithTags("Expense PDF");
        proofs.MapPost("", Upload).RequireAuthorization("images:write")
            .WithMetadata(new RequiresEntitlement(EntitlementAction.EditExpense))
            .Accepts<byte[]>(PdfMediaType).Produces<ExpensePdfMetadata>(201).Produces<ExpensePdfMetadata>()
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(413)
            .ProducesProblem(415).ProducesProblem(422).ProducesProblem(503);

        proofs.MapGet("", async (Guid expenseId, HttpContext context, ExpensePdfRepository repository, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var pdf = await repository.GetMetadataAsync(Profile(context.User), expenseId, ct);
            return pdf is null ? Results.NotFound() : Results.Ok(pdf);
        }).RequireAuthorization("images:read").Produces<ExpensePdfMetadata>().Produces(404);

        proofs.MapGet("/{pdfId:guid}/content", async (Guid expenseId, Guid pdfId, HttpContext context,
            ExpensePdfRepository repository, CancellationToken ct) =>
        {
            var bytes = await repository.GetContentAsync(Profile(context.User), expenseId, pdfId, ct);
            if (bytes is null) return Results.NotFound();

            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(bytes, PdfMediaType, "expense-proof.pdf");
        }).RequireAuthorization("images:read").Produces(200, contentType: PdfMediaType).Produces(404);
    }

    private static async Task<IResult> Upload(Guid expenseId, HttpContext context, ExpensePdfRepository repository,
        PdfInspector inspector, CancellationToken ct)
    {
        var profileId = Profile(context.User);
        var status = await repository.GetExpenseStatusAsync(profileId, expenseId, ct);
        if (status is null) return Results.NotFound();
        if (status != "Recorded") return ManualEntryRequired();

        var request = context.Request;
        if (request.ContentLength > ExpensePdf.MaximumBytes) return TooLarge();
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !contentType.MediaType.Equals(PdfMediaType, StringComparison.OrdinalIgnoreCase))
            return Problem(415, "pdf_content_type", "Send the file as application/pdf.");

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = ExpensePdf.MaximumBytes;

        byte[] bytes;
        try
        {
            using var buffer = new MemoryStream();
            await new LimitedStream(request.Body, ExpensePdf.MaximumBytes).CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }
        catch (ImageLimitException) { return TooLarge(); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge) { return TooLarge(); }

        if (!bytes.AsSpan().StartsWith("%PDF-"u8))
            return Problem(415, "pdf_invalid_signature", "The file does not have a PDF signature.");
        if (!bytes.AsSpan().TrimEnd("\0\t\n\f\r "u8).EndsWith("%%EOF"u8))
            return InspectionError(PdfInspectionOutcome.Corrupt);

        var inspection = await inspector.InspectAsync(bytes, ct);
        if (inspection.Outcome != PdfInspectionOutcome.Valid)
            return InspectionError(inspection.Outcome);

        var result = await repository.SaveAsync(profileId, expenseId, bytes, inspection.PageCount, ct);
        context.Response.Headers.CacheControl = "no-store";
        return result.Outcome switch
        {
            ExpensePdfSaveOutcome.Created =>
                Results.Created($"/api/expenses/{expenseId}/proof/pdf/{result.Pdf!.PdfId}/content", result.Pdf),
            ExpensePdfSaveOutcome.Existing => Results.Ok(result.Pdf),
            ExpensePdfSaveOutcome.AlreadyAttached =>
                Problem(409, "pdf_already_attached", "This expense already has a PDF."),
            ExpensePdfSaveOutcome.NotRecorded => ManualEntryRequired(),
            ExpensePdfSaveOutcome.ReadOnly => EntitlementMiddleware.ReadOnlyExpense(),
            _ => Results.NotFound(),
        };
    }

    private static IResult InspectionError(PdfInspectionOutcome outcome) => outcome switch
    {
        PdfInspectionOutcome.Encrypted => Problem(422, "pdf_encrypted", "Remove PDF encryption before uploading."),
        PdfInspectionOutcome.ZeroPages => Problem(422, "pdf_zero_pages", "The PDF must contain at least one page."),
        PdfInspectionOutcome.TooManyPages => Problem(422, "pdf_page_limit", "The PDF must contain at most 10 pages."),
        PdfInspectionOutcome.TimedOut => Problem(422, "pdf_inspection_timeout", "PDF inspection took too long."),
        PdfInspectionOutcome.Unavailable => Problem(503, "pdf_inspection_unavailable", "PDF inspection is unavailable. Try again."),
        _ => Problem(422, "pdf_corrupt", "The PDF could not be read."),
    };

    private static Guid Profile(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private static IResult TooLarge() => Problem(413, "pdf_too_large", "The PDF must be 10 MiB or smaller.");
    private static IResult ManualEntryRequired() =>
        Problem(409, "pdf_manual_entry_required", "Save the expense manually before attaching a PDF.");

    private static IResult Problem(int status, string code, string title)
        => Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
