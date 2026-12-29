namespace Companion.Data.Models;

public sealed class ExpensePdf
{
    public const int MaximumBytes = 10 * 1024 * 1024;
    public const int MaximumPages = 10;

    public int ExpenseId { get; set; }
    public Expense Expense { get; set; } = null!;
    public Guid PublicId { get; set; }
    public required string Sha256 { get; set; }
    public int PageCount { get; set; }
    public int SizeBytes { get; set; }
    public required byte[] Content { get; set; }
}
