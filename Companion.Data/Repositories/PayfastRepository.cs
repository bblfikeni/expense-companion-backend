using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class PayfastRepository(CompanionDbContext db)
{
    public async Task<BillingStatus> GetStatusAsync(Guid profileId, bool sandbox, DateTimeOffset now, CancellationToken ct)
    {
        var query = db.BillingCheckouts.AsNoTracking().Where(item => item.Profile.PublicId == profileId && item.Sandbox == sandbox);
        var current = query.Where(item => item.ReconciledAt == null || item.PaidThrough != null);
        var checkout = await current.OrderByDescending(item => item.PaidThrough != null && item.PaidThrough > now)
            .ThenByDescending(item => item.CreatedAt)
            .Select(item => new BillingStatusCheckout(item.Id, item.Plan, item.PaidThrough, item.Cancelled, item.AmountCents, item.CreatedAt))
            .FirstOrDefaultAsync(ct);
        var reconciliationRequired = await query.AnyAsync(item => item.ReconciledAt != null && item.PaidThrough != null && !item.Cancelled, ct);
        return new BillingStatus(checkout, reconciliationRequired);
    }

    public Task<CheckoutStart> StartCheckoutAsync(Guid publicId, string plan, int configuredAmount, bool sandbox,
        int checkoutTtlMinutes, TimeProvider clock, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(attemptToken);
            var profile = await db.Users.Where(item => item.PublicId == publicId)
                .Select(item => new { item.Id, item.EmailConfirmed }).SingleOrDefaultAsync(attemptToken);
            if (profile is not { EmailConfirmed: true }) return new CheckoutStart(CheckoutStartOutcome.Forbidden);
            await LockProfile(db, profile.Id, attemptToken);
            var now = clock.GetUtcNow();
            var checkouts = db.BillingCheckouts.Where(item => item.ProfileId == profile.Id && item.Sandbox == sandbox);
            if (await checkouts.AnyAsync(item => item.ReconciledAt != null && item.PaidThrough != null && !item.Cancelled, attemptToken))
                return new CheckoutStart(CheckoutStartOutcome.NeedsReconciliation);
            if (await checkouts.AnyAsync(item => item.PaidThrough > now, attemptToken))
                return new CheckoutStart(CheckoutStartOutcome.AlreadyCovered);
            var existing = await checkouts.Where(item => !item.Cancelled && item.ReconciledAt == null)
                .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(attemptToken);
            if (existing?.PaidThrough is not null)
                return new CheckoutStart(CheckoutStartOutcome.ManageSubscription);
            if (existing is not null && existing.CreatedAt.AddMinutes(checkoutTtlMinutes) <= now)
                return new CheckoutStart(CheckoutStartOutcome.Expired);
            if (existing is not null && existing.Plan != plan)
                return new CheckoutStart(CheckoutStartOutcome.DifferentPlan);
            if (existing is null)
            {
                existing = new BillingCheckout { Id = Guid.NewGuid(), ProfileId = profile.Id,
                    Plan = plan, AmountCents = configuredAmount, Sandbox = sandbox, CreatedAt = now };
                db.BillingCheckouts.Add(existing);
                await db.SaveChangesAsync(attemptToken);
            }
            await tx.CommitAsync(attemptToken);
            return new CheckoutStart(CheckoutStartOutcome.Available, existing);
        }, ct);

    public Task<CheckoutReconciliationOutcome> ReconcileAsync(Guid id, Guid reviewer, string reference, bool sandbox,
        int checkoutTtlMinutes, TimeProvider clock, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(attemptToken);
            var profile = await db.BillingCheckouts.Where(item => item.Id == id && item.Sandbox == sandbox)
                .Select(item => (int?)item.ProfileId).SingleOrDefaultAsync(attemptToken);
            if (profile is null) return CheckoutReconciliationOutcome.NotFound;
            await LockProfile(db, profile.Value, attemptToken);
            var checkout = await db.BillingCheckouts.SingleAsync(item => item.Id == id, attemptToken);
            var now = clock.GetUtcNow();
            if (checkout.PaidThrough is not null || checkout.CreatedAt.AddMinutes(checkoutTtlMinutes) > now)
                return CheckoutReconciliationOutcome.Conflict;
            if (checkout.ReconciledAt is null && !checkout.Cancelled)
            {
                checkout.ReconciledAt = now;
                checkout.ReconciledBy = reviewer;
                checkout.ReconciliationReference = reference;
                await db.SaveChangesAsync(attemptToken);
            }
            await tx.CommitAsync(attemptToken);
            return CheckoutReconciliationOutcome.Reconciled;
        }, ct);

    public Task<BillingCheckout?> FindCheckoutAsync(bool sandbox, Guid? id, string? digest, CancellationToken ct)
    {
        var query = db.BillingCheckouts.AsNoTracking().Where(item => item.Sandbox == sandbox);
        return id is { } checkoutId
            ? query.SingleOrDefaultAsync(item => item.Id == checkoutId, ct)
            : query.SingleOrDefaultAsync(item => item.SubscriptionDigest == digest, ct);
    }

    public Task<bool> ApplyNotificationAsync(Guid checkoutId, int profileId, bool sandbox, string status,
        string paymentId, string? digest, TimeProvider clock, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(attemptToken);
            await LockProfile(db, profileId, attemptToken);
            var checkout = await db.BillingCheckouts.SingleAsync(item => item.Id == checkoutId, attemptToken);
            if (checkout.SubscriptionDigest is not null && checkout.SubscriptionDigest != digest) return false;
            if (status == "CANCELLED") checkout.Cancelled = true;
            else if (!await db.BillingPayments.AnyAsync(item => item.Sandbox == sandbox && item.ProviderPaymentId == paymentId, attemptToken))
            {
                var now = clock.GetUtcNow();
                var starts = checkout.PaidThrough is { } paid && paid > now ? paid : now;
                checkout.PaidThrough = starts.AddMonths(checkout.Plan == "monthly" ? 1 : 12);
                checkout.SubscriptionDigest = digest;
                db.BillingPayments.Add(new BillingPayment { Sandbox = sandbox,
                    ProviderPaymentId = paymentId, CheckoutId = checkout.Id, ConfirmedAt = now });
            }
            await db.SaveChangesAsync(attemptToken);
            await tx.CommitAsync(attemptToken);
            return true;
        }, ct);

    private static Task<int> LockProfile(CompanionDbContext db, int profileId, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(617520332, {profileId})", ct);
}

public sealed record BillingStatus(BillingStatusCheckout? Checkout, bool ReconciliationRequired);
public sealed record BillingStatusCheckout(Guid Id, string Plan, DateTimeOffset? PaidThrough, bool Cancelled, int AmountCents, DateTimeOffset CreatedAt);
public sealed record CheckoutStart(CheckoutStartOutcome Outcome, BillingCheckout? Checkout = null);
public enum CheckoutStartOutcome { Available, Forbidden, NeedsReconciliation, AlreadyCovered, ManageSubscription, Expired, DifferentPlan }
public enum CheckoutReconciliationOutcome { Reconciled, NotFound, Conflict }
