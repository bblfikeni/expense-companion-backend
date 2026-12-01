using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Companion.Api.Dtos;
using Companion.Api.Options;
using Companion.Data;
using Companion.Data.Interfaces;
using Companion.Data.Models;
using Companion.Events;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Companion.Api.Services;

public sealed class AuthenticationService : IAuthenticationService
{
    private readonly CompanionDbContext _db;
    private readonly IOtpService _otp;
    private readonly UserManager<Profile> _users;
    private readonly SignInManager<Profile> _signInManager;
    private readonly IGoogleIdTokenValidator _googleIdTokenValidator;
    private readonly ITurnstileValidator _turnstileValidator;
    private readonly IOptions<AuthOptions> _auth;
    private readonly TimeProvider _clock;

    public AuthenticationService(
        CompanionDbContext db,
        IOtpService otp,
        UserManager<Profile> users,
        SignInManager<Profile> signInManager,
        IGoogleIdTokenValidator googleIdTokenValidator,
        ITurnstileValidator turnstileValidator,
        IOptions<AuthOptions> auth,
        TimeProvider clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _otp = otp ?? throw new ArgumentNullException(nameof(otp));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _signInManager = signInManager ?? throw new ArgumentNullException(nameof(signInManager));
        _googleIdTokenValidator = googleIdTokenValidator ?? throw new ArgumentNullException(nameof(googleIdTokenValidator));
        _turnstileValidator = turnstileValidator ?? throw new ArgumentNullException(nameof(turnstileValidator));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<RegisterResult> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
    {
        var email = NormalizeEmail(request.Email ?? string.Empty);
        if (!request.PopiaConsent)
            return RegisterResult.ConsentRejected(email);
        if (email.Length == 0 || email.Length > 256 || string.IsNullOrWhiteSpace(request.Password) ||
            string.IsNullOrWhiteSpace(request.FullName) || request.FullName.Trim().Length > 255)
            return RegisterResult.Failed(email);

        return await WithAccountTransactionAsync(email, async ct =>
        {
            var profile = new Profile
            {
                UserName = email,
                Email = email,
                FullName = request.FullName.Trim(),
                PopiaConsentGiven = true,
                PopiaConsentDate = _clock.GetUtcNow(),
            };
            // Apply the same password policy to new and existing addresses so a
            // weak-password request cannot reveal whether an account exists.
            foreach (var validator in _users.PasswordValidators)
            {
                if (!(await validator.ValidateAsync(_users, profile, request.Password)).Succeeded)
                    return RegisterResult.Failed(email);
            }
            if (await ProfileExistsAsync(email, ct))
                return RegisterResult.Already(email);

            var create = await _users.CreateAsync(profile);
            if (!create.Succeeded)
                return RegisterResult.Failed(email);

            // Assign a default workspace to the new account
            await AssignDefaultWorkspaceAsync(profile, ct);

            await QueueCodeAsync(profile, OtpPurpose.EmailVerification, ct);
            return RegisterResult.Fresh(email);
        }, cancellationToken);
    }

    public async Task<VerificationResult> VerifyEmailAsync(string email, string code, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(password))
            return VerificationResult.Failed;

        return await WithAccountTransactionAsync(NormalizeEmail(email), async ct =>
        {
            var profile = await FindByEmailAsync(NormalizeEmail(email), ct);
            if (profile is null || profile.EmailConfirmed || profile.IsAnonymized)
                return VerificationResult.Failed;

            foreach (var validator in _users.PasswordValidators)
            {
                if (!(await validator.ValidateAsync(_users, profile, password)).Succeeded)
                    return VerificationResult.Failed;
            }

            var result = await _otp.VerifyAsync(profile.Id, OtpPurpose.EmailVerification, code, ct);
            if (!result.Success)
                return VerificationResult.Failed;

            // Only the mailbox owner can choose the credential that is activated.
            profile.PasswordHash = _users.PasswordHasher.HashPassword(profile, password);
            profile.SecurityStamp = Guid.NewGuid().ToString("N");
            profile.EmailConfirmed = true;
            return VerificationResult.Succeeded;
        }, cancellationToken);
    }

    public async Task<ResendResult> ResendVerificationAsync(string email, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
            return ResendResult.NotRegistered;

        return await WithAccountTransactionAsync(NormalizeEmail(email), async ct =>
        {
            var profile = await FindByEmailAsync(NormalizeEmail(email), ct);
            if (profile is null || profile.EmailConfirmed)
                return ResendResult.NotRegistered;
            if (await IsCoolingDownAsync(profile.Id, OtpPurpose.EmailVerification, ct))
                return ResendResult.Cooldown;

            await QueueCodeAsync(profile, OtpPurpose.EmailVerification, ct);
            return ResendResult.Accepted;
        }, cancellationToken);
    }

    public async Task<LoginResult> LoginAsync(string email, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
            return LoginResult.Failed;

        var identifier = email.Trim();
        var normalized = identifier.ToUpperInvariant();
        var candidates = await _db.Users.AsNoTracking()
            .Where(user => user.NormalizedEmail == normalized || user.NormalizedUserName == normalized ||
                user.PhoneNumberConfirmed && user.PhoneNumber == identifier)
            .Select(user => new { user.Id, user.Email })
            .Take(2).ToListAsync(cancellationToken);
        if (candidates.Count != 1)
            return LoginResult.Failed;

        var account = candidates[0];
        return await WithAccountTransactionAsync(NormalizeEmail(account.Email ?? identifier), async ct =>
        {
            var profile = await _db.Users.SingleOrDefaultAsync(user => user.Id == account.Id, ct);
            if (profile is not { IsAnonymized: false, PopiaConsentGiven: true, EmailConfirmed: true })
                return LoginResult.Failed;

            var signIn = await _signInManager.CheckPasswordSignInAsync(profile, password, lockoutOnFailure: true);
            if (!signIn.Succeeded)
                return LoginResult.Failed;

            await EnsureDefaultWorkspaceAsync(profile, ct);
            return await CreateSessionAsync(profile, ct);
        }, cancellationToken);
    }

    public async Task<LoginResult> GoogleLoginAsync(string idToken, bool popiaConsent, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idToken))
            return LoginResult.Failed;

        var googleIdentity = await _googleIdTokenValidator.ValidateAsync(idToken, cancellationToken);
        if (googleIdentity is null ||
            string.IsNullOrWhiteSpace(googleIdentity.Subject) ||
            string.IsNullOrWhiteSpace(googleIdentity.Email) ||
            !googleIdentity.EmailVerified)
            return LoginResult.Failed;

        var email = NormalizeEmail(googleIdentity.Email);
        if (email.Length > 256)
            return LoginResult.Failed;

        return await WithAccountTransactionAsync(email, async ct =>
        {
            var linkedProfile = await _users.FindByLoginAsync("Google", googleIdentity.Subject);
            if (linkedProfile is not null)
            {
                if (linkedProfile.IsAnonymized || !linkedProfile.PopiaConsentGiven)
                    return LoginResult.Failed;

                await EnsureDefaultWorkspaceAsync(linkedProfile, ct);
                return await CreateSessionAsync(linkedProfile, ct);
            }

            var profile = await FindByEmailAsync(email, ct);
            // An email match is not authorization to attach another credential.
            // This also prevents an unverified, pre-registered password from
            // becoming usable when the mailbox owner signs in with Google.
            if (profile is not null || !googleIdentity.HasAuthoritativeEmail)
                return LoginResult.Failed;

            if (!popiaConsent)
                return LoginResult.ConsentMissing;

            var fullName = string.IsNullOrWhiteSpace(googleIdentity.Name)
                ? googleIdentity.Email.Split('@', 2)[0]
                : googleIdentity.Name.Trim();
            if (fullName.Length > 255)
                fullName = fullName[..255];

            profile = new Profile
            {
                UserName = email,
                Email = email,
                FullName = fullName,
                EmailConfirmed = true,
                PopiaConsentGiven = true,
                PopiaConsentDate = _clock.GetUtcNow(),
            };
            var createResult = await _users.CreateAsync(profile);
            if (!createResult.Succeeded)
                return LoginResult.Failed;

            var addLoginResult = await _users.AddLoginAsync(
                profile,
                new UserLoginInfo("Google", googleIdentity.Subject, "Google"));
            if (!addLoginResult.Succeeded)
            {
                await _users.DeleteAsync(profile);
                return LoginResult.Failed;
            }

            await AssignDefaultWorkspaceAsync(profile, ct);
            return await CreateSessionAsync(profile, ct, isNewUser: true);
        }, cancellationToken);
    }

    public async Task<ForgotResult> ForgotPasswordAsync(string email, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
            return ForgotResult.AlreadySent(string.Empty);

        return await WithAccountTransactionAsync(NormalizeEmail(email), async ct =>
        {
            var profile = await FindByEmailAsync(NormalizeEmail(email), ct);
            if (profile is null || !profile.EmailConfirmed ||
                await IsCoolingDownAsync(profile.Id, OtpPurpose.PasswordReset, ct))
                return ForgotResult.AlreadySent(email);

            await QueueCodeAsync(profile, OtpPurpose.PasswordReset, ct);
            return ForgotResult.Sent(email);
        }, cancellationToken);
    }

    public async Task<ResetResult> ResetPasswordAsync(string email, string code, string newPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(newPassword))
            return ResetResult.Failed;

        return await WithAccountTransactionAsync(NormalizeEmail(email), async ct =>
        {
            var profile = await FindByEmailAsync(NormalizeEmail(email), ct);
            if (profile is null)
                return ResetResult.Failed;

            // Reject weak passwords before consuming the user's valid code.
            foreach (var validator in _users.PasswordValidators)
            {
                if (!(await validator.ValidateAsync(_users, profile, newPassword)).Succeeded)
                    return ResetResult.Failed;
            }

            var verify = await _otp.VerifyAsync(profile.Id, OtpPurpose.PasswordReset, code, ct);
            if (!verify.Success)
                return ResetResult.Failed;

            profile.PasswordHash = _users.PasswordHasher.HashPassword(profile, newPassword);
            profile.SecurityStamp = Guid.NewGuid().ToString("N");
            profile.ConcurrencyStamp = Guid.NewGuid().ToString("N");
            profile.AccessFailedCount = 0;
            profile.LockoutEnd = null;
            return ResetResult.Succeeded;
        }, cancellationToken);
    }

    // Serialize account mutations across gateway instances, including registration
    // where no profile row exists yet. Persist OTP, account and outbox atomically.
    private Task<T> WithAccountTransactionAsync<T>(string email, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        => _db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            // A retry must reload database state after the previous rollback.
            _db.ChangeTracker.Clear();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({email}, 0))", ct);
            var result = await action(ct);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }, cancellationToken);

    private async Task<bool> IsCoolingDownAsync(int profileId, OtpPurpose purpose, CancellationToken ct)
    {
        var lastCode = await _db.OtpCodes
            .Where(o => o.ProfileId == profileId && o.Purpose == purpose)
            .MaxAsync(o => (DateTimeOffset?)o.CreatedAt, ct);
        return lastCode is not null &&
            _clock.GetUtcNow() < lastCode.Value.AddSeconds(_auth.Value.Otps.ResendCooldownInSeconds);
    }

    private async Task QueueCodeAsync(Profile profile, OtpPurpose purpose, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var code = await _otp.GenerateAsync(profile.Id, purpose, ct);
        var eventId = Guid.NewGuid();
        var correlationId = eventId.ToString("D");
        object payload = purpose == OtpPurpose.EmailVerification
            ? new EmailVerificationRequested
            {
                ProfilePublicId = profile.PublicId, Email = profile.Email!, OtpCode = code,
                ExpiresAtUtc = now.AddMinutes(_auth.Value.Otps.ExpiresInMinutes),
                EventId = eventId, OccurredAtUtc = now, CorrelationId = correlationId,
            }
            : new PasswordResetRequested
            {
                ProfilePublicId = profile.PublicId, Email = profile.Email!, OtpCode = code,
                ExpiresAtUtc = now.AddMinutes(_auth.Value.Otps.ExpiresInMinutes),
                EventId = eventId, OccurredAtUtc = now, CorrelationId = correlationId,
            };
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Type = purpose == OtpPurpose.EmailVerification ? nameof(EmailVerificationRequested) : nameof(PasswordResetRequested),
            Payload = JsonSerializer.Serialize(payload, _jsonOptions),
            CorrelationId = correlationId,
            CreatedAt = now,
        });
    }

    public async Task<ProfileResult?> GetProfileAsync(Guid profilePublicId, CancellationToken cancellationToken = default)
    {
        var profile = await _db.Users.FirstOrDefaultAsync(u => u.PublicId == profilePublicId, cancellationToken);
        if (profile is null)
            return ProfileResult.NotFound;

        return ProfileResult.FoundProfile(profile.FullName, profile.PublicId);
    }

    public async Task<ProfileResult> UpdateProfileAsync(Guid profilePublicId, ProfileUpdateRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.FullName))
            return ProfileResult.NotFound;

        var profile = await _db.Users.FirstOrDefaultAsync(u => u.PublicId == profilePublicId, cancellationToken);
        if (profile is null)
            return ProfileResult.NotFound;

        var trimmed = Trim(request.FullName);
        if (trimmed.Length < 1 || trimmed.Length > 255)
            return ProfileResult.NotFound;

        profile.FullName = trimmed;
        await _db.SaveChangesAsync(cancellationToken);

        return ProfileResult.FoundProfile(trimmed, profile.PublicId);
    }

    private static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();

    private static string Trim(string value) => value.Trim();

    private async Task<Profile?> FindByEmailAsync(string normalized, CancellationToken cancellationToken) =>
        await _db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, cancellationToken);

    private async Task<bool> ProfileExistsAsync(string normalized, CancellationToken cancellationToken) =>
        await _db.Users.AnyAsync(u => u.NormalizedEmail == normalized, cancellationToken);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private async Task AssignDefaultWorkspaceAsync(Profile profile, CancellationToken cancellationToken = default)
    {
        var workspaceName = profile.FullName?.Trim() ?? "User";
        var workspace = new Workspace { PublicId = Guid.NewGuid(), Name = workspaceName };
        _db.Workspaces.Add(workspace);
        _db.WorkspaceMemberships.Add(new WorkspaceMembership { Workspace = workspace, Profile = profile });
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureDefaultWorkspaceAsync(Profile profile, CancellationToken ct)
    {
        if (!await _db.WorkspaceMemberships.AnyAsync(member => member.ProfileId == profile.Id, ct))
            await AssignDefaultWorkspaceAsync(profile, ct);
    }

    private async Task<string> BuildTokenAsync(Profile profile, CancellationToken cancellationToken)
    {
        var roleNames = await _users.GetRolesAsync(profile);
        var subject = profile.PublicId.ToString("D");
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, subject),
            new("security_stamp", profile.SecurityStamp!),
            new(ClaimTypes.NameIdentifier, subject),
            new(ClaimTypes.Name, profile.NormalizedEmail ?? profile.Email ?? string.Empty),
        };

        if (profile.EmailConfirmed && profile.PopiaConsentGiven &&
            await _db.WorkspaceMemberships.AnyAsync(member => member.ProfileId == profile.Id, cancellationToken))
        {
            claims.Add(new Claim(Role.PermissionClaimType, "images:read"));
            claims.Add(new Claim(Role.PermissionClaimType, "images:write"));
        }

        foreach (var roleName in roleNames)
        {
            claims.Add(new Claim(ClaimTypes.Role, roleName));
        }

        var roleIds = await _db.Roles
            .Where(r => roleNames.Contains(r.Name!))
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);
        var permissionClaims = await _db.RoleClaims
            .Where(rc => roleIds.Contains(rc.RoleId) && rc.ClaimType == Role.PermissionClaimType)
            .Select(rc => rc.ClaimValue)
            .ToListAsync(cancellationToken);

        foreach (var claimValue in permissionClaims)
        {
            claims.Add(new Claim(Role.PermissionClaimType, claimValue!));
        }

        var signingKey = Convert.FromBase64String(_auth.Value.Jwt.SigningKey);
        var credentials = new SigningCredentials(new SymmetricSecurityKey(signingKey), SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _auth.Value.Jwt.Issuer,
            audience: _auth.Value.Jwt.Audience,
            claims: claims,
            notBefore: _clock.GetUtcNow().UtcDateTime,
            expires: _clock.GetUtcNow().AddMinutes(15).UtcDateTime,
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task<LoginResult> RenewSessionAsync(string value, CancellationToken ct)
    {
        if (value.Length != 64) return LoginResult.Failed;
        var hash = HashSessionToken(value);
        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var now = _clock.GetUtcNow();
            var session = await _db.RefreshTokens.Include(token => token.Profile)
                .FirstOrDefaultAsync(token => token.Token == hash && !token.Consumed && token.ExpiresAt > now, ct);
            if (session?.Profile is not { EmailConfirmed: true, IsAnonymized: false, PopiaConsentGiven: true } profile ||
                session.SecurityStamp != profile.SecurityStamp)
                return LoginResult.Failed;

            await LockSessionAsync(session.SessionId, ct);
            now = _clock.GetUtcNow();
            var consumed = await _db.RefreshTokens
                .Where(token => token.Id == session.Id && !token.Consumed && token.ExpiresAt > now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.Consumed, true)
                    .SetProperty(token => token.ConsumedAt, now), ct);
            if (consumed != 1) return LoginResult.Failed;
            var result = await CreateSessionAsync(profile, ct, expiresAt: session.ExpiresAt, sessionId: session.SessionId);
            await transaction.CommitAsync(ct);
            return result;
        });
    }

    public async Task RevokeSessionAsync(string value, CancellationToken ct)
    {
        if (value.Length != 64) return;
        var hash = HashSessionToken(value);
        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var sessionId = await _db.RefreshTokens.Where(token => token.Token == hash)
                .Select(token => (Guid?)token.SessionId).SingleOrDefaultAsync(ct);
            if (sessionId is not { } id) return;

            await LockSessionAsync(id, ct);
            var now = _clock.GetUtcNow();
            await _db.RefreshTokens.Where(token => token.SessionId == id && !token.Consumed)
                .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.Consumed, true)
                    .SetProperty(token => token.ConsumedAt, now), ct);
            await transaction.CommitAsync(ct);
        });
    }

    private async Task<LoginResult> CreateSessionAsync(
        Profile profile, CancellationToken ct, bool isNewUser = false, DateTimeOffset? expiresAt = null, Guid? sessionId = null)
    {
        var accessToken = await BuildTokenAsync(profile, ct);
        var now = _clock.GetUtcNow();
        await _db.RefreshTokens.Where(session => session.ProfileId == profile.Id && session.ExpiresAt <= now)
            .ExecuteDeleteAsync(ct);
        var value = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var end = expiresAt ?? now.AddDays(30);
        _db.RefreshTokens.Add(new RefreshToken
        {
            ProfileId = profile.Id,
            SessionId = sessionId ?? Guid.NewGuid(),
            Token = HashSessionToken(value),
            SecurityStamp = profile.SecurityStamp!,
            CreatedAt = now,
            ExpiresAt = end,
        });
        await _db.SaveChangesAsync(ct);
        return LoginResult.Authenticated(accessToken, 900, value, end, isNewUser);
    }

    private static string HashSessionToken(string value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private Task<int> LockSessionAsync(Guid sessionId, CancellationToken ct) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({sessionId.ToString("N")}, 1))", ct);
}
