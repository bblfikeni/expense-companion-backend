using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class ExpenseCaptureRepository(CompanionDbContext db, EntitlementRepository entitlements, TimeProvider clock)
{
    public Task<CaptureInitialization> InitializeAsync(Guid profileId, Guid requestId, Guid? workspaceId, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({requestId.ToString()}, 0))", attemptToken);
            var workspaceIds = await db.WorkspaceMemberships.FromSqlInterpolated($"""
                SELECT m.* FROM workspace_memberships m
                JOIN profiles p ON p.id = m.profile_id
                JOIN workspaces w ON w.id = m.workspace_id
                WHERE p.public_id = {profileId}
                  AND ({workspaceId}::uuid IS NULL OR w.public_id = {workspaceId})
                FOR SHARE OF m
                """)
                .Select(m => m.WorkspaceId)
                .Take(2)
                .ToListAsync(attemptToken);
            if (workspaceIds.Count != 1)
            {
                await transaction.RollbackAsync(attemptToken);
                return new CaptureInitialization(CaptureInitializationOutcome.WorkspaceUnavailable);
            }

            var existing = await db.Expenses.FromSqlInterpolated($"""
                SELECT * FROM expenses WHERE capture_request_id = {requestId} FOR UPDATE
                """).SingleOrDefaultAsync(attemptToken);
            if (existing is not null)
            {
                if (existing.WorkspaceId != workspaceIds[0])
                    return new CaptureInitialization(CaptureInitializationOutcome.RequestUnavailable);
                if (existing.Status == Expense.ExpiredDraftStatus)
                    return new CaptureInitialization(CaptureInitializationOutcome.Expired);

                if (existing.Status is "None" or "Uploaded")
                {
                    existing.DraftLastActivityAt = clock.GetUtcNow();
                    await db.SaveChangesAsync(attemptToken);
                }
                await transaction.CommitAsync(attemptToken);
                return new CaptureInitialization(CaptureInitializationOutcome.Existing, existing);
            }

            if (await entitlements.ReserveExpenseSlotAsync(workspaceIds[0], attemptToken) is not { } now)
                return new CaptureInitialization(CaptureInitializationOutcome.QuotaReached);

            var expense = new Expense
            {
                WorkspaceId = workspaceIds[0],
                CreatedAt = now,
                DraftLastActivityAt = now,
                Status = "None",
                CaptureRequestId = requestId,
            };
            db.Expenses.Add(expense);
            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return new CaptureInitialization(CaptureInitializationOutcome.Created, expense);
        }, ct);

    public Task<CaptureSubmissionOutcome> SubmitAsync(Guid profileId, Guid expenseId, Func<Guid, OutboxMessage> createEvent, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            var expense = await db.Expenses.FromSqlInterpolated($"""
                SELECT e.* FROM expenses e
                JOIN workspace_memberships m ON m.workspace_id = e.workspace_id
                JOIN profiles p ON p.id = m.profile_id
                WHERE e.public_id = {expenseId} AND p.public_id = {profileId}
                FOR UPDATE OF e
                FOR SHARE OF m
                """).SingleOrDefaultAsync(attemptToken);
            if (expense is null)
            {
                await transaction.RollbackAsync(attemptToken);
                return CaptureSubmissionOutcome.NotFound;
            }
            if (expense.Status == Expense.ExpiredDraftStatus)
                return CaptureSubmissionOutcome.Expired;
            if (!await entitlements.CanEditAsync(expense, attemptToken))
                return CaptureSubmissionOutcome.ReadOnly;
            if (expense.Status == "Processing")
            {
                await transaction.CommitAsync(attemptToken);
                return CaptureSubmissionOutcome.AlreadySubmitted;
            }
            if (expense.Status == "Recorded" && await db.ExpenseExtractions
                .AnyAsync(item => item.ExpenseId == expense.Id && item.OcrEngine == ExpenseExtraction.PrimaryEngine, attemptToken))
            {
                await transaction.CommitAsync(attemptToken);
                return CaptureSubmissionOutcome.AlreadyRecorded;
            }
            if (expense.Status is not ("None" or "Uploaded"))
            {
                await transaction.RollbackAsync(attemptToken);
                return CaptureSubmissionOutcome.InvalidStatus;
            }
            if (!await db.ExpenseImages.AnyAsync(i => i.ExpenseId == expense.Id, attemptToken))
            {
                await transaction.RollbackAsync(attemptToken);
                return CaptureSubmissionOutcome.Empty;
            }

            expense.Status = "Processing";
            db.OutboxMessages.Add(createEvent(expense.PublicId));
            await db.SaveChangesAsync(attemptToken);
            await transaction.CommitAsync(attemptToken);
            return CaptureSubmissionOutcome.Queued;
        }, ct);
}

public sealed record CaptureInitialization(CaptureInitializationOutcome Outcome, Expense? Expense = null);
public enum CaptureInitializationOutcome { Created, Existing, WorkspaceUnavailable, RequestUnavailable, QuotaReached, Expired }
public enum CaptureSubmissionOutcome { Queued, AlreadySubmitted, AlreadyRecorded, NotFound, Empty, InvalidStatus, ReadOnly, Expired }
