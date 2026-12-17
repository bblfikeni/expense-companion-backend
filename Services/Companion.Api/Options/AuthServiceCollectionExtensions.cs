using Companion.Data.Repositories;
using System.Security.Claims;
using Companion.Data.Models;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Companion.Api.Middleware;
using Companion.Api.Options;
using Companion.Api.Services;
using Companion.Data;
using Companion.Data.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the gateway authentication services: <see cref="OtpRepository"/>, <see cref="AuthenticationService"/>,
/// JWT Bearer authentication, CORS and ProblemDetails. Called by <c>Companion.Api</c> only.
/// Binds and validates <see cref="AuthOptions"/> during startup.
/// </summary>
public static class AuthenticationServiceCollectionExtensions
{
    public static IServiceCollection AddAuthenticationServices(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var auth = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        var signingKey = ValidateAuthOptions(auth);
        services.AddSingleton(auth);
        services.AddSingleton<IOptions<AuthOptions>>(new OptionsWrapper<AuthOptions>(auth));
        services.TryAddSingleton(TimeProvider.System);

        // ---- OTP repository: pepper from secret config ----
        var pepperRaw = auth.Otps.Pepper
            ?? throw new InvalidOperationException(
                "Auth:Otps:Pepper is required. Set a base64-encoded 32+ byte value, e.g. openssl rand -base64 48.");

        byte[] pepper;
        try
        {
            pepper = Convert.FromBase64String(pepperRaw);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            throw new InvalidOperationException(
                "Auth:Otps:Pepper must be base64-encoded 32+ bytes (256+ bits).", ex);
        }

        if (pepper.Length < 32)
        {
            throw new InvalidOperationException(
                "Auth:Otps:Pepper must be base64-encoded 32+ bytes (256+ bits).");
        }

        services.AddScoped(sp => ActivatorUtilities.CreateInstance<OtpRepository>(sp,
            sp.GetRequiredService<AuthOptions>().Otps, pepper));
        services.AddScoped<IOtpService>(sp => sp.GetRequiredService<OtpRepository>());

        // ---- AuthenticationService ----
        services.AddTransient<IAuthenticationService, AuthenticationService>();
        services.AddSingleton<IGoogleIdTokenValidator, GoogleIdTokenValidator>();
        services.AddHttpClient<ITurnstileValidator, TurnstileValidator>();

        // ---- JWT Bearer ----
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    var subject = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                    var stamp = context.Principal?.FindFirstValue("security_stamp");
                    if (!Guid.TryParse(subject, out var publicId) || string.IsNullOrEmpty(stamp))
                    {
                        context.Fail("Invalid account claims.");
                        return;
                    }
                    var repository = context.HttpContext.RequestServices.GetRequiredService<AuthenticationRepository>();
                    if (!await repository.HasSecurityStampAsync(publicId, stamp, context.HttpContext.RequestAborted))
                        context.Fail("Account credentials have changed.");
                },
            };
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = auth.Jwt.Issuer,
                ValidAudience = auth.Jwt.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(signingKey),
                ClockSkew = TimeSpan.Zero,
            };
        });

        var cors = configuration.GetSection(CorsSettings.SectionName).Get<CorsSettings>() ?? new CorsSettings();
        var corsOrigins = cors.GetAllowedOrigins(environment.IsProduction());

        services.AddCors(options =>
        {
            options.AddPolicy("companion-web", policy =>
            {
                policy.WithOrigins(corsOrigins)
                    .AllowCredentials()
                    .AllowAnyHeader()
                    .WithMethods("GET", "PUT", "POST", "PATCH", "DELETE", "OPTIONS")
                    .WithExposedHeaders("ETag", "Location", RequestTrackingMiddleware.CorrelationHeader);
            });
        });

        // ---- ProblemDetails ----
        services.AddProblemDetails();

        return services;
    }

    private static byte[] ValidateAuthOptions(AuthOptions auth)
    {
        // Validate the JWT signing key as early as possible. A key shorter than 32 bytes
        // cannot provide the required 256-bit strength for signature validation and would
        // otherwise surface as a confusing token validation failure later.
        const string invalidSigningKey = "Auth:Jwt:SigningKey must be base64-encoded 32+ bytes (256+ bits), e.g. a 44-character base64 string. " +
            "Generate one with: openssl rand -base64 48.";
        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(auth.Jwt.SigningKey);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            throw new InvalidOperationException(invalidSigningKey);
        }

        if (keyBytes.Length < 32)
            throw new InvalidOperationException(invalidSigningKey);

        if (string.IsNullOrWhiteSpace(auth.Jwt.Issuer) || string.IsNullOrWhiteSpace(auth.Jwt.Audience))
            throw new InvalidOperationException("Auth:Jwt:Issuer and Auth:Jwt:Audience are required.");
        if (auth.Otps.ExpiresInMinutes <= 0 || auth.Otps.MaxAttempts <= 0 || auth.Otps.ResendCooldownInSeconds < 0)
            throw new InvalidOperationException("Auth:Otps requires positive expiry and attempt limits and a nonnegative resend cooldown.");
        if (auth.Turnstile.RequestTimeoutSeconds <= 0)
            throw new InvalidOperationException("Auth:Turnstile:RequestTimeoutSeconds must be positive.");
        if (!double.IsFinite(auth.Turnstile.ScoreThreshold) || auth.Turnstile.ScoreThreshold is < 0 or > 1)
            throw new InvalidOperationException("Auth:Turnstile:ScoreThreshold must be between 0 and 1.");

        return keyBytes;
    }
}
