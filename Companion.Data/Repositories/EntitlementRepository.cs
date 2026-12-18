using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public enum EntitlementTier { Free, Trial, Premium }
public enum SubscriptionState { Pending, Active, Dunning, PaymentFailed, Cancelled }
public enum MembershipChange { Saved, NotFound, UpgradeRequired, SeatLimit }

public sealed record WorkspaceEntitlement(EntitlementTier Tier, DateTimeOffset? TrialEndsAt, SubscriptionState? BillingState)
{
    public const int FreeExpenseLimit = 20;
    public const int PremiumMemberLimit = 5;
    public bool HasPremiumFeatures => Tier is EntitlementTier.Premium or EntitlementTier.Trial;
}

public sealed class EntitlementRepository(CompanionDbContext db, EntitlementOptions options, BillingEnvironment billing, TimeProvider clock)
{
    private static readonly TimeZoneInfo WorkspaceTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg");

    public static SubscriptionState State(DateTimeOffset? paidThrough, bool cancelled, DateTimeOffset now, int dunningDays)
        => cancelled ? SubscriptionState.Cancelled
            : paidThrough is null ? SubscriptionState.Pending
            : paidThrough > now ? SubscriptionState.Active
            : paidThrough.Value.AddDays(dunningDays) > now ? SubscriptionState.Dunning
            : SubscriptionState.PaymentFailed;

    public async Task<WorkspaceEntitlement?> FindAsync(Guid profileId, Guid workspaceId, CancellationToken ct)
    {
        var id = await MemberWorkspace(profileId).Where(m => m.Workspace.PublicId == workspaceId)
            .Select(m => (int?)m.WorkspaceId).SingleOrDefaultAsync(ct);
        return id is int workspace ? await ResolveAsync(workspace, clock.GetUtcNow(), ct) : null;
    }

    public async Task<bool?> CanEditAsync(Guid profileId, Guid expenseId, CancellationToken ct)
    {
        var expense = await db.Expenses.AsNoTracking().Where(e => e.PublicId == expenseId && e.Status != Expense.ExpiredDraftStatus &&
                MemberWorkspace(profileId).Any(m => m.WorkspaceId == e.WorkspaceId))
            .Select(e => new { e.Id, e.WorkspaceId, e.CreatedAt }).SingleOrDefaultAsync(ct);
        if (expense is null)
            return null;

        return await CanEditAsync(expense.WorkspaceId, expense.Id, expense.CreatedAt, ct);
    }

    internal Task<bool> CanEditAsync(Expense expense, CancellationToken ct)
        => CanEditAsync(expense.WorkspaceId, expense.Id, expense.CreatedAt, ct);

    private async Task<bool> CanEditAsync(int workspaceId, int expenseId, DateTimeOffset createdAt, CancellationToken ct)
    {
        var plan = await ResolveAsync(workspaceId, clock.GetUtcNow(), ct);
        if (plan.HasPremiumFeatures)
            return true;

        var month = Month(createdAt);
        return !await db.Expenses.Where(e => e.WorkspaceId == workspaceId && e.CreatedAt >= month.Start &&
                e.CreatedAt < month.End && e.Id < expenseId).OrderBy(e => e.Id).Skip(WorkspaceEntitlement.FreeExpenseLimit - 1).AnyAsync(ct);
    }

    internal async Task<DateTimeOffset?> ReserveExpenseSlotAsync(int workspaceId, CancellationToken ct)
    {
        await LockWorkspaceAsync(workspaceId, ct);
        var now = clock.GetUtcNow();
        if ((await ResolveAsync(workspaceId, now, ct)).HasPremiumFeatures)
            return now;

        var month = Month(now);
        var atLimit = await db.Expenses.Where(e => e.WorkspaceId == workspaceId && e.CreatedAt >= month.Start &&
                e.CreatedAt < month.End).OrderBy(e => e.Id).Skip(WorkspaceEntitlement.FreeExpenseLimit - 1).AnyAsync(ct);
        return atLimit ? null : now;
    }

    public Task<MembershipChange> AddMemberAsync(Guid owner, Guid workspaceId, Guid member, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var workspace = await OwnedWorkspaceAsync(owner, workspaceId, token);
            if (workspace is null)
                return MembershipChange.NotFound;
            await LockWorkspaceAsync(workspace.Value, token);

            if (!(await ResolveAsync(workspace.Value, clock.GetUtcNow(), token)).HasPremiumFeatures)
                return MembershipChange.UpgradeRequired;

            var profile = await db.Users.Where(p => p.PublicId == member && p.EmailConfirmed && !p.IsAnonymized)
                .Select(p => (int?)p.Id).SingleOrDefaultAsync(token);
            if (profile is null)
                return MembershipChange.NotFound;

            var members = db.WorkspaceMemberships.Where(m => m.WorkspaceId == workspace.Value);
            if (await members.AnyAsync(m => m.ProfileId == profile, token))
                return MembershipChange.Saved;
            if (await members.CountAsync(token) >= WorkspaceEntitlement.PremiumMemberLimit)
                return MembershipChange.SeatLimit;

            db.WorkspaceMemberships.Add(new WorkspaceMembership { WorkspaceId = workspace.Value, ProfileId = profile.Value });
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            return MembershipChange.Saved;
        }, ct);

    public async Task<bool> RemoveMemberAsync(Guid owner, Guid workspaceId, Guid member, CancellationToken ct)
    {
        var workspace = await OwnedWorkspaceAsync(owner, workspaceId, ct);
        if (workspace is null || member == owner)
            return false;
        await db.WorkspaceMemberships.Where(m => m.WorkspaceId == workspace && m.Profile.PublicId == member).ExecuteDeleteAsync(ct);
        return true;
    }

    private IQueryable<WorkspaceMembership> MemberWorkspace(Guid profile)
        => db.WorkspaceMemberships.Where(m => m.Profile.PublicId == profile);

    private Task<int?> OwnedWorkspaceAsync(Guid profile, Guid workspace, CancellationToken ct)
        => MemberWorkspace(profile).Where(m => m.Workspace.PublicId == workspace && m.Workspace.BillingProfileId == m.ProfileId)
            .Select(m => (int?)m.WorkspaceId).SingleOrDefaultAsync(ct);

    private async Task<WorkspaceEntitlement> ResolveAsync(int workspace, DateTimeOffset now, CancellationToken ct)
    {
        var owner = await db.Workspaces.Where(w => w.Id == workspace).Select(w => new
        {
            w.BillingProfileId,
            TrialStarted = w.BillingProfile == null ? null : w.BillingProfile.TrialStartedAt,
        }).SingleAsync(ct);
        var trialEnd = owner.TrialStarted?.AddDays(options.TrialDays);
        var checkout = owner.BillingProfileId is int profile
            ? await db.BillingCheckouts.Where(c => c.ProfileId == profile && c.Sandbox == billing.Sandbox && c.PaidThrough != null)
                .OrderByDescending(c => c.PaidThrough > now || (!c.Cancelled && c.PaidThrough > now.AddDays(-options.DunningDays)))
                .ThenByDescending(c => c.PaidThrough)
                .Select(c => new { c.PaidThrough, c.Cancelled }).FirstOrDefaultAsync(ct)
            : null;
        if (checkout is not null)
        {
            var state = State(checkout.PaidThrough, checkout.Cancelled, now, options.DunningDays);
            var covered = checkout.PaidThrough > now || state == SubscriptionState.Dunning;
            return new WorkspaceEntitlement(covered ? EntitlementTier.Premium : EntitlementTier.Free, trialEnd, state);
        }

        return new WorkspaceEntitlement(trialEnd > now ? EntitlementTier.Trial : EntitlementTier.Free, trialEnd, null);
    }

    private Task<int> LockWorkspaceAsync(int workspace, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(617520333, {workspace})", ct);

    private static (DateTimeOffset Start, DateTimeOffset End) Month(DateTimeOffset date)
    {
        var local = TimeZoneInfo.ConvertTime(date, WorkspaceTimeZone);
        var start = new DateTime(local.Year, local.Month, 1);
        return (TimeZoneInfo.ConvertTimeToUtc(start, WorkspaceTimeZone),
            TimeZoneInfo.ConvertTimeToUtc(start.AddMonths(1), WorkspaceTimeZone));
    }
}

