using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

public sealed class AuthenticationRepository(CompanionDbContext db)
{
    // Identity and OTP resolve the same scoped context and take part in this transaction.
    public Task<T> WithAccountTransactionAsync<T>(string email, Func<CancellationToken, Task<T>> action, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({email}, 0))", token);
            var result = await action(token);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return result;
        }, ct);

    public Task<List<LoginCandidate>> FindLoginCandidatesAsync(string identifier, string normalized, CancellationToken ct)
        => db.Users.AsNoTracking()
            .Where(user => user.NormalizedEmail == normalized || user.NormalizedUserName == normalized ||
                user.PhoneNumberConfirmed && user.PhoneNumber == identifier)
            .Select(user => new LoginCandidate(user.Id, user.Email))
            .Take(2).ToListAsync(ct);

    public Task<Profile?> FindByIdAsync(int id, CancellationToken ct)
        => db.Users.SingleOrDefaultAsync(user => user.Id == id, ct);

    public Task<bool> HasSecurityStampAsync(Guid id, string stamp, CancellationToken ct)
        => db.Users.AsNoTracking().AnyAsync(profile => profile.PublicId == id &&
            profile.SecurityStamp == stamp && !profile.IsAnonymized, ct);

    public Task<Profile?> FindByPublicIdAsync(Guid id, CancellationToken ct)
        => db.Users.FirstOrDefaultAsync(user => user.PublicId == id, ct);

    public Task<Profile?> FindByEmailAsync(string normalized, CancellationToken ct)
        => db.Users.FirstOrDefaultAsync(user => user.NormalizedEmail == normalized, ct);

    public Task<bool> ProfileExistsAsync(string normalized, CancellationToken ct)
        => db.Users.AnyAsync(user => user.NormalizedEmail == normalized, ct);

    public Task<DateTimeOffset?> GetLastOtpCreatedAtAsync(int profileId, OtpPurpose purpose, CancellationToken ct)
        => db.OtpCodes.Where(otp => otp.ProfileId == profileId && otp.Purpose == purpose)
            .MaxAsync(otp => (DateTimeOffset?)otp.CreatedAt, ct);

    public void QueueAccountEvent(OutboxMessage message) => db.OutboxMessages.Add(message);

    public Task UpdateDisplayNameAsync(Profile profile, string name, CancellationToken ct)
    {
        profile.FullName = name;
        return db.SaveChangesAsync(ct);
    }

    public Task<bool> HasWorkspaceAsync(int profileId, CancellationToken ct)
        => db.WorkspaceMemberships.AnyAsync(member => member.ProfileId == profileId, ct);

    public Task AssignDefaultWorkspaceAsync(Profile profile, CancellationToken ct)
    {
        var workspace = new Workspace { PublicId = Guid.NewGuid(), Name = profile.FullName?.Trim() ?? "User", BillingProfile = profile };
        db.Workspaces.Add(workspace);
        db.WorkspaceMemberships.Add(new WorkspaceMembership { Workspace = workspace, Profile = profile });
        return db.SaveChangesAsync(ct);
    }

    public async Task<List<string?>> GetPermissionClaimsAsync(IList<string> roleNames, CancellationToken ct)
    {
        var roleIds = await db.Roles.Where(role => roleNames.Contains(role.Name!)).Select(role => role.Id).ToListAsync(ct);
        return await db.RoleClaims.Where(claim => roleIds.Contains(claim.RoleId) && claim.ClaimType == Role.PermissionClaimType)
            .Select(claim => claim.ClaimValue).ToListAsync(ct);
    }

    public Task<T?> RenewSessionAsync<T>(string hash, TimeProvider clock,
        Func<Profile, RefreshToken, CancellationToken, Task<T>> renew, CancellationToken ct) where T : class
        => db.Database.CreateExecutionStrategy().ExecuteAsync<T?>(async attemptToken =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            var now = clock.GetUtcNow();
            var session = await db.RefreshTokens.Include(token => token.Profile)
                .FirstOrDefaultAsync(token => token.Token == hash && !token.Consumed && token.ExpiresAt > now, attemptToken);
            if (session?.Profile is not { EmailConfirmed: true, IsAnonymized: false, PopiaConsentGiven: true } profile ||
                session.SecurityStamp != profile.SecurityStamp)
                return null;

            await LockSessionAsync(session.SessionId, attemptToken);
            now = clock.GetUtcNow();
            var consumed = await db.RefreshTokens.Where(token => token.Id == session.Id && !token.Consumed && token.ExpiresAt > now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.Consumed, true)
                    .SetProperty(token => token.ConsumedAt, now), attemptToken);
            if (consumed != 1)
                return null;

            var result = await renew(profile, session, attemptToken);
            await transaction.CommitAsync(attemptToken);
            return result;
        }, ct);

    public Task RevokeSessionAsync(string hash, TimeProvider clock, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async attemptToken =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(attemptToken);
            var sessionId = await db.RefreshTokens.Where(token => token.Token == hash)
                .Select(token => (Guid?)token.SessionId).SingleOrDefaultAsync(attemptToken);
            if (sessionId is not { } id)
                return;

            await LockSessionAsync(id, attemptToken);
            var now = clock.GetUtcNow();
            await db.RefreshTokens.Where(token => token.SessionId == id && !token.Consumed)
                .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.Consumed, true)
                    .SetProperty(token => token.ConsumedAt, now), attemptToken);
            await transaction.CommitAsync(attemptToken);
        }, ct);

    public async Task SaveSessionAsync(RefreshToken token, CancellationToken ct)
    {
        await db.RefreshTokens.Where(session => session.ProfileId == token.ProfileId && session.ExpiresAt <= token.CreatedAt)
            .ExecuteDeleteAsync(ct);
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync(ct);
    }

    private Task<int> LockSessionAsync(Guid sessionId, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({sessionId.ToString("N")}, 1))", ct);

    public sealed record LoginCandidate(int Id, string? Email);
}
