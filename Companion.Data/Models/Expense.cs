namespace Companion.Data.Models;

public class Expense
{
    public const string ExpiredDraftStatus = "Expired";

    public int Id { get; set; }
    public Guid PublicId { get; set; }
    public int WorkspaceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset DraftLastActivityAt { get; set; }
    public Workspace Workspace { get; set; } = null!;
    public string Status { get; set; } = "None";
    public Guid? CaptureRequestId { get; set; }
    public DateOnly? ExpenseDate { get; set; }
    public string? SupplierName { get; set; }
    public string? SupplierVatNumber { get; set; }
    public string? InvoiceReference { get; set; }
    public string? DocumentType { get; set; }
    public long? TotalAmountCents { get; set; }
    public long? VatAmountCents { get; set; }
    public string? CategoryCode { get; set; }
    public string? Notes { get; set; }
}
