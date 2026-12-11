namespace Companion.Data.Models;

public enum ExpenseExtractionStatus
{
    None,
    Processing,
    RetryPending,
    NeedsReview,
    Failed,
    Qualified,
    Rejected,
}
