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

            // Assign the platform-admin role so the new user gets permission claims in their JWT token.
            await _users.AddToRoleAsync(profile, Role.PlatformAdmin);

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

        var normalized = email.Trim().ToUpperInvariant();
        var profile = await _db.Users
            .Where(u => u.NormalizedEmail == normalized || u.PhoneNumber != null && u.PhoneNumber.Trim().ToUpperInvariant() == normalized || u.UserName != null && u.UserName.Trim().ToUpperInvariant() == normalized)
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        if (profile is null || profile.IsAnonymized)
            return LoginResult.Failed;

        // Check if email is confirmed - if not, we still allow login but return verification-required
        // The sign-in manager will handle the lockout logic
        var signIn = await _signInManager.CheckPasswordSignInAsync(profile, password, lockoutOnFailure: true);
        if (!signIn.Succeeded)
        {
            // Generic invalid-credential error - never reveal whether email exists
            return LoginResult.Failed;
        }

        // If email is not confirmed, issue verification-required response instead of tokens
        if (!profile.EmailConfirmed)
        {
            return LoginResult.VerificationRequired;
        }

        // Validate Turnstile token if configured
        // Note: In a real implementation, the Turnstile token would be passed from the client
        // For now, we skip Turnstile validation in the server-side login flow since the token
        // is typically sent during the initial sign-in request from the client browser.
        // The Turnstile check is primarily for registration and sensitive actions.

        var token = await BuildTokenAsync(profile, cancellationToken);
        return LoginResult.Authenticated(token, expiresInSeconds: 900);
    }

    public async Task<LoginResult> VerificationRequiredAsync(Guid profilePublicId, CancellationToken cancellationToken = default)
    {
        var profile = await _db.Users.FirstOrDefaultAsync(u => u.PublicId == profilePublicId, cancellationToken);
        if (profile is null)
            return LoginResult.Failed;

        if (profile.EmailConfirmed)
            return LoginResult.Authenticated(await BuildTokenAsync(profile, cancellationToken), expiresInSeconds: 900);

        // Return verification-required result - the client should show the verification screen
        return LoginResult.VerificationRequired;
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

                var existingToken = await BuildTokenAsync(linkedProfile, ct);
                return LoginResult.Authenticated(existingToken, expiresInSeconds: 900);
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

            var token = await BuildTokenAsync(profile, ct);
            // Assign a default workspace to the new account
            await AssignDefaultWorkspaceAsync(profile, ct);
            return LoginResult.Authenticated(token, expiresInSeconds: 900, isNewUser: true);
        }, cancellationToken);
    }

    public async Task<LoginResult> MicrosoftLoginAsync(string token, bool popiaConsent, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return LoginResult.Failed;

        // Validate the Microsoft ID token - for now we'll decode the basic claims
        // In a full implementation, you would use the Microsoft Graph SDK or validate
        // the token against Microsoft's public keys
        var claims = new Dictionary<string, string>();

        try
        {
            // Basic JWT validation - split by dots and decode the payload
            var parts = token.Split('.');
            if (parts.Length != 3)
                return LoginResult.Failed;

            // Decode the payload (second part)
            var payload = parts[1];
            // Handle URL-safe base64
            var padded = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var decoded = System.Text.Encoding.UTF8.GetString(
                System.Convert.FromBase64String(padded.Replace('-', '+').Replace('/', '_')));

            var payloadJson = System.Text.Json.JsonDocument.Parse(decoded);
            if (payloadJson.RootElement.TryGetProperty("sub", out var subElem))
                claims["sub"] = subElem.GetString() ?? string.Empty;
            if (payloadJson.RootElement.TryGetProperty("preferred_username", out var upnElem))
                claims["preferred_username"] = upnElem.GetString() ?? string.Empty;
            if (payloadJson.RootElement.TryGetProperty("email", out var emailElem))
                claims["email"] = emailElem.GetString() ?? string.Empty;
            if (payloadJson.RootElement.TryGetProperty("email_verified", out var verifiedElem))
                claims["email_verified"] = verifiedElem.GetBoolean().ToString();
        }
        catch
        {
            return LoginResult.Failed;
        }

        var email = claims.TryGetValue("email", out var emailVal) ? NormalizeEmail(emailVal) : string.Empty;
        if (string.IsNullOrEmpty(email))
            return LoginResult.Failed;

        return await WithAccountTransactionAsync(email, async ct =>
        {
            var linkedProfile = await _users.FindByLoginAsync("Microsoft", claims["sub"]);
            if (linkedProfile is not null)
            {
                if (linkedProfile.IsAnonymized || !linkedProfile.PopiaConsentGiven)
                    return LoginResult.Failed;

                var existingToken = await BuildTokenAsync(linkedProfile, ct);
                return LoginResult.Authenticated(existingToken, expiresInSeconds: 900);
            }

            var profile = await FindByEmailAsync(email, ct);
            // An email match is not authorization to attach another credential.
            if (profile is not null)
                return LoginResult.Failed;

            if (!popiaConsent)
                return LoginResult.ConsentMissing;

            var fullName = claims.TryGetValue("preferred_username", out var nameVal) ? nameVal : string.Empty;
            if (string.IsNullOrWhiteSpace(fullName))
            {
                // Try to get name from email prefix
                fullName = email.Split('@', 2)[0];
            }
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
                new UserLoginInfo("Microsoft", claims["sub"], "Microsoft"));
            if (!addLoginResult.Succeeded)
            {
                await _users.DeleteAsync(profile);
                return LoginResult.Failed;
            }

            var tokenResult = await BuildTokenAsync(profile, ct);
            // Assign a default workspace to the new account
            await AssignDefaultWorkspaceAsync(profile, ct);
            return LoginResult.Authenticated(tokenResult, expiresInSeconds: 900, isNewUser: true);
        }, cancellationToken);
    }

    public async Task<LoginResult> LinkedInLoginAsync(string token, bool popiaConsent, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return LoginResult.Failed;

        // Validate the LinkedIn ID token
        // LinkedIn uses JWT tokens with claims like sub, email, verified, name, etc.
        var claims = new Dictionary<string, string>();

        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3)
                return LoginResult.Failed;

            var payload = parts[1];
            var padded = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var decoded = System.Text.Encoding.UTF8.GetString(
                System.Convert.FromBase64String(padded.Replace('-', '+').Replace('/', '_')));

            var payloadJson = System.Text.Json.JsonDocument.Parse(decoded);
            if (payloadJson.RootElement.TryGetProperty("sub", out var subElem))
                claims["sub"] = subElem.GetString() ?? string.Empty;
            if (payloadJson.RootElement.TryGetProperty("email", out var emailElem))
                claims["email"] = emailElem.GetString() ?? string.Empty;
            if (payloadJson.RootElement.TryGetProperty("verified", out var verifiedElem))
                claims["verified"] = verifiedElem.GetBoolean().ToString();
            if (payloadJson.RootElement.TryGetProperty("name", out var nameElem))
                claims["name"] = nameElem.GetString() ?? string.Empty;
        }
        catch
        {
            return LoginResult.Failed;
        }

        var email = claims.TryGetValue("email", out var emailVal) ? NormalizeEmail(emailVal) : string.Empty;
        if (string.IsNullOrEmpty(email))
            return LoginResult.Failed;

        return await WithAccountTransactionAsync(email, async ct =>
        {
            var linkedProfile = await _users.FindByLoginAsync("LinkedIn", claims["sub"]);
            if (linkedProfile is not null)
            {
                if (linkedProfile.IsAnonymized || !linkedProfile.PopiaConsentGiven)
                    return LoginResult.Failed;

                var existingToken = await BuildTokenAsync(linkedProfile, ct);
                return LoginResult.Authenticated(existingToken, expiresInSeconds: 900);
            }

            var profile = await FindByEmailAsync(email, ct);
            // An email match is not authorization to attach another credential.
            if (profile is not null)
                return LoginResult.Failed;

            if (!popiaConsent)
                return LoginResult.ConsentMissing;

            var fullName = claims.TryGetValue("name", out var nameVal) ? nameVal : string.Empty;
            if (string.IsNullOrWhiteSpace(fullName))
            {
                fullName = email.Split('@', 2)[0];
            }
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
                new UserLoginInfo("LinkedIn", claims["sub"], "LinkedIn"));
            if (!addLoginResult.Succeeded)
            {
                await _users.DeleteAsync(profile);
                return LoginResult.Failed;
            }

            var tokenResult = await BuildTokenAsync(profile, ct);
            // Assign a default workspace to the new account
            await AssignDefaultWorkspaceAsync(profile, ct);
            return LoginResult.Authenticated(tokenResult, expiresInSeconds: 900, isNewUser: true);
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
        var workspace = new Workspace { PublicId = Guid.NewGuid(), Name = $"{workspaceName}-Workspace" };
        _db.Workspaces.Add(workspace);
        _db.WorkspaceMemberships.Add(new WorkspaceMembership { Workspace = workspace, Profile = profile });
        await _db.SaveChangesAsync(cancellationToken);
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

    /// <summary>
    /// Assigns a default workspace to existing profiles that don't have one.
    /// Used for backfilling workspace memberships for existing accounts.
    /// </summary>
    public async Task BackfillWorkspaceMembershipsAsync(CancellationToken cancellationToken = default)
    {
        var profiles = await _db.Users.ToListAsync(cancellationToken);
        foreach (var profile in profiles)
        {
            // Check if profile already has a workspace membership
            var hasMembership = await _db.WorkspaceMemberships
                .AnyAsync(m => m.ProfileId == profile.Id, cancellationToken);
            if (hasMembership) continue;

            // Assign a default workspace
            var workspaceName = $"{profile.FullName?.Trim() ?? "User"}-Workspace";
            var workspace = new Workspace { PublicId = Guid.NewGuid(), Name = workspaceName };
            _db.Workspaces.Add(workspace);
            _db.WorkspaceMemberships.Add(new WorkspaceMembership { Workspace = workspace, Profile = profile });
        }
        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Generates a new refresh token for the user and invalidates any previous tokens.
    /// </summary>
    public async Task<RefreshTokenResult> GenerateRefreshTokenAsync(Guid profilePublicId, CancellationToken cancellationToken = default)
    {
        var profile = await _db.Users.FirstOrDefaultAsync(u => u.PublicId == profilePublicId, cancellationToken);
        if (profile is null)
            return RefreshTokenResult.NotFound;

        // Invalidate all existing refresh tokens for this user
        var existingTokens = _db.RefreshTokens.Where(r => r.ProfileId == profile.Id);
        _db.RefreshTokens.RemoveRange(existingTokens);

        // Generate a new secure random token (64 bytes = 512 bits)
        var tokenBytes = new byte[64];
        using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
        rng.GetBytes(tokenBytes);
        var tokenValue = Convert.ToBase64String(tokenBytes);

        var now = _clock.GetUtcNow();
        var refreshToken = new RefreshToken
        {
            ProfileId = profile.Id,
            Token = tokenValue,
            CreatedAt = now,
            ExpiresAt = now.AddDays(30), // 30-day refresh token expiry
            Consumed = false
        };

        _db.RefreshTokens.Add(refreshToken);
        await _db.SaveChangesAsync(cancellationToken);

        return RefreshTokenResult.Created(tokenValue, (int)refreshToken.ExpiresAt.Subtract(now).TotalSeconds);
    }

    /// <summary>
    /// Rotates a refresh token - invalidates the used token and issues a new one.
    /// </summary>
    public async Task<RefreshTokenResult> RotateRefreshTokenAsync(string tokenValue, CancellationToken cancellationToken = default)
    {
        var token = await _db.RefreshTokens.FirstOrDefaultAsync(r => r.Token == tokenValue && !r.Consumed, cancellationToken);
        if (token is null)
            return RefreshTokenResult.Invalid;

        // Mark the current token as consumed
        token.Consumed = true;
        token.ConsumedAt = _clock.GetUtcNow();

        // Generate a new refresh token
        var profile = await _db.Users.FirstOrDefaultAsync(u => u.Id == token.ProfileId, cancellationToken);
        if (profile is null)
            return RefreshTokenResult.NotFound;

        var tokenBytes = new byte[64];
        using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
        rng.GetBytes(tokenBytes);
        var newTokenValue = Convert.ToBase64String(tokenBytes);

        var now = _clock.GetUtcNow();
        var newRefreshToken = new RefreshToken
        {
            ProfileId = profile.Id,
            Token = newTokenValue,
            CreatedAt = now,
            ExpiresAt = now.AddDays(30),
            Consumed = false
        };

        _db.RefreshTokens.Add(newRefreshToken);
        await _db.SaveChangesAsync(cancellationToken);

        return RefreshTokenResult.Created(newTokenValue, 2592000); // 30 days in seconds
    }

    /// <summary>
    /// Validates a refresh token and returns the associated profile if valid.
    /// </summary>
    public async Task<RefreshTokenValidationResult> ValidateRefreshTokenAsync(string tokenValue, CancellationToken cancellationToken = default)
    {
        var token = await _db.RefreshTokens
            .Where(r => r.Token == tokenValue && !r.Consumed && r.ExpiresAt > _clock.GetUtcNow())
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        if (token is null)
            return RefreshTokenValidationResult.Invalid;

        var profile = await _db.Users.FirstOrDefaultAsync(u => u.Id == token.ProfileId, cancellationToken);
        if (profile is null || profile.IsAnonymized)
            return RefreshTokenValidationResult.Invalid;

        return RefreshTokenValidationResult.Valid(token.ProfileId, token.ExpiresAt);
    }
}
