namespace Companion.Data.Models;

public sealed class BillingCheckout
{
    public Guid Id { get; set; }
    public int ProfileId { get; set; }
    public Profile Profile { get; set; } = null!;
    public required string Plan { get; set; }
    public int AmountCents { get; set; }
    public bool Sandbox { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PaidThrough { get; set; }
    public string? SubscriptionDigest { get; set; }
    public string? ProtectedSubscriptionToken { get; set; }
    public bool Cancelled { get; set; }
    public DateTimeOffset? ReconciledAt { get; set; }
    public Guid? ReconciledBy { get; set; }
    public string? ReconciliationReference { get; set; }
}

public sealed class BillingPayment
{
    public bool Sandbox { get; set; }
    public required string ProviderPaymentId { get; set; }
    public Guid CheckoutId { get; set; }
    public BillingCheckout Checkout { get; set; } = null!;
    public DateTimeOffset ConfirmedAt { get; set; }
}
