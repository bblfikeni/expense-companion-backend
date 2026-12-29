using Companion.Configuration;
using System.Security.Claims;
using Companion.Api.Dtos;
using Companion.Api.Features.Auth;
using Companion.Api.Features.Billing;
using Companion.Api.Features.Contact;
using Companion.Api.Features.Expenses;
using Companion.Api.Features.Images;
using Companion.Api.Features.Proofs;
using Companion.Api.Features.OcrBenchmark;
using Companion.Api.Features.Admin;
using Companion.Api.Middleware;
using Companion.Api.Options;
using Companion.Api.Services;
using Companion.Core.Contact;
using Companion.Data;
using Companion.Data.Extensions;
using Companion.Data.Models;
using Companion.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using Serilog.Filters;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting Companion.Api");

    var checkRabbitMq = args is ["--check-rabbitmq"];
    var checkSchema = args is ["--check-schema"];
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = checkRabbitMq || checkSchema ? [] : args,
#if DEBUG
        EnvironmentName = Environments.Development,
#endif
    });

    builder.Configuration.AddCompanionAppSettings(builder.Environment);
    builder.Configuration.AddCompanionProductionSecrets(builder.Environment, "Api");
    builder.Configuration.ValidateCompanionLogging();
    builder.Configuration.ValidateCompanionAllowedHosts();
    var payfast = builder.Configuration.GetSection(PayfastOptions.SectionName).Get<PayfastOptions>() ?? new PayfastOptions();
    payfast.Validate();
    var entitlements = builder.Configuration.GetSection(EntitlementOptions.SectionName).Get<EntitlementOptions>() ?? new EntitlementOptions();
    entitlements.Validate();
    builder.Services.AddSingleton(entitlements);
    builder.Services.AddSingleton(new BillingEnvironment(payfast.Sandbox));
    builder.Services.AddHttpClient(PayfastEndpoints.ConfirmationClient, client => client.Timeout = TimeSpan.FromSeconds(8))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        .AddStandardResilienceHandler(options =>
        {
            // This client only checks a notification with the provider. It does not initiate payment.
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(8);
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(2);
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(200);
            options.Retry.UseJitter = true;
        });
    var reverseProxy = builder.Configuration.GetSection(ReverseProxyOptions.SectionName).Get<ReverseProxyOptions>() ?? new ReverseProxyOptions();
    var trustedProxies = reverseProxy.GetTrustedProxies(payfast.TrustedProxies);
    if (trustedProxies.Count > 0)
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var ip in trustedProxies) options.KnownProxies.Add(ip);
        });

    builder.Host.UseSerilog((context, logger) =>
    {
        logger.Enrich.FromLogContext()
            .Enrich.WithProperty("Service", "Companion.Api")
            .Enrich.WithProperty("Environment", context.HostingEnvironment.EnvironmentName)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
            .WriteTo.Console();

        var seq = context.Configuration.GetSection(SeqOptions.SectionName).Get<SeqOptions>();
        seq?.Validate();
        if (seq is not null && !string.IsNullOrWhiteSpace(seq.ServerUrl))
            logger.WriteTo.Logger(requestLogs => requestLogs
                .Filter.ByIncludingOnly(Matching.FromSource<RequestTrackingMiddleware>())
                .WriteTo.Seq(seq.ServerUrl, apiKey: seq.ApiKey));
    });

    builder.Services.AddOpenApi();

    // Persistence. AddCompanionPostgres owns the connection string, the DbContext, its
    // factory and the Postgres health check, and fails fast with an actionable message
    // if the connection string is missing. It deliberately does not register Identity
    // or run migrations.
    builder.Services.AddCompanionPostgres(builder.Configuration);

    // Identity is a gateway concern. Workers share the schema without it.
    builder.Services.AddCompanionIdentity();

    // Authentication services: OtpService, AuthenticationService, JWT Bearer, CORS, ProblemDetails.
    builder.Services.AddAuthenticationServices(builder.Configuration, builder.Environment);
    builder.Services.AddExceptionHandler<PostgresExceptionHandler>();

    // Shared RabbitMQ integration, used by the transactional outbox publisher below.
    builder.Services.AddCompanionMessaging(builder.Configuration);
    builder.Services.AddHostedService<OutboxPublisher>();

    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("images:read", policy => policy.RequireClaim(Role.PermissionClaimType, "images:read", Role.PlatformPermission));
        options.AddPolicy("images:write", policy => policy.RequireClaim(Role.PermissionClaimType, "images:write", Role.PlatformPermission));
        options.AddPolicy(AdminEndpoints.AdminPolicy, policy => policy.RequireRole(Role.PlatformAdmin)
            .RequireClaim(Role.PermissionClaimType, Role.PlatformPermission));
        options.AddPolicy(OcrBenchmarkEndpoints.Policy, policy => policy.RequireRole(Role.PlatformAdmin)
            .RequireClaim(Role.PermissionClaimType, Role.PlatformPermission));
    });
    builder.Services.AddAuthRateLimiting();
    builder.Services.AddRateLimiter(options => options.AddPolicy<string, ContactRateLimitPolicy>(ContactEndpoints.RateLimitPolicy));
    var contact = builder.Configuration.GetSection(ContactOptions.SectionName).Get<ContactOptions>() ?? new ContactOptions();
    var contactDelivery = new ContactDelivery(contact.Recipient, contact.EncryptionKey);
    if (contactDelivery.Recipient is not null && contact.RequireForwardedClientAddress && trustedProxies.Count == 0)
        throw new InvalidOperationException("Contact:RequireForwardedClientAddress requires at least one trusted reverse proxy.");
    builder.Services.AddSingleton(contactDelivery);
    var images = builder.Configuration.GetSection(ImageOptions.SectionName).Get<ImageOptions>() ?? new ImageOptions();
    images.Validate();
    builder.Services.AddSingleton(images);
    builder.Services.AddHostedService<ImageDraftCleanupWorker>();
    builder.Services.AddSingleton<PdfInspector>();
    var database = builder.Configuration.GetSection(DatabaseStartupOptions.SectionName).Get<DatabaseStartupOptions>() ?? new DatabaseStartupOptions();

    var app = builder.Build();
    app.Services.ValidateCompanionMessaging();

    if (checkRabbitMq)
    {
        Environment.ExitCode = await CompanionDependencyProbe.CheckRabbitMqAsync(app.Services);
        return;
    }

    if (checkSchema)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.EnsureCompanionMigrationsAppliedAsync(maxAttempts: 1, cancellationToken: timeout.Token);
        return;
    }

    // The shared deployment requires a schema provisioned by the database owner.
    if (database.ApplyMigrationsOnStartup)
        await app.ApplyCompanionMigrationsAsync();
    else
        await app.EnsureCompanionMigrationsAppliedAsync(maxAttempts: 1);

    app.UseMiddleware<RequestTrackingMiddleware>();
    if (contact.RequireForwardedClientAddress) app.Use(ContactEndpoints.CaptureOriginalPeerAsync);
    if (trustedProxies.Count > 0) app.UseForwardedHeaders();
    app.UseExceptionHandler();
    app.UseRouting();
    app.MapOpenApi();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "Companion.Api v1"));
    app.UseCors("companion-web");
    if (contact.RequireForwardedClientAddress) app.Use(ContactEndpoints.RequireForwardedClientAsync);
    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseMiddleware<EntitlementMiddleware>();

    // Report database outages through the registered PostgreSQL check.
    app.MapHealthChecks("/health");

    app.MapAuthEndpoints();
    app.MapAdminEndpoints();
    app.MapContactEndpoints();
    app.MapPayfastEndpoints(payfast);
    app.MapExpenseCaptureEndpoints();
    app.MapExpenseExtractionEndpoints();
    app.MapWorkspaceExpenseEndpoints();
    app.MapExpenseExportEndpoints();
    app.MapImageEndpoints(images);
    app.MapExpensePdfEndpoints();
    app.MapOcrBenchmarkEndpoints();

    app.MapGet("/api/profile",
        async (Guid profilePublicId, ClaimsPrincipal user, IAuthenticationService auth, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var subject) || subject != profilePublicId)
                return Results.Forbid();
            var result = await auth.GetProfileAsync(profilePublicId, ct);
            return result?.Found is true
                ? Results.Ok(new { result.DisplayName, result.PublicId })
                : Results.Problem(statusCode: 404, title: "Profile not found");
        })
        .WithName("GetProfile")
        .RequireAuthorization();

    app.MapPut("/api/profile",
        async (Guid profilePublicId, ProfileUpdateRequest request, ClaimsPrincipal user, IAuthenticationService auth, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var subject) || subject != profilePublicId)
                return Results.Forbid();
            if (string.IsNullOrWhiteSpace(request.FullName) || request.FullName.Trim().Length > 255)
                return Results.Problem(statusCode: 400, title: "Invalid display name");
            var result = await auth.UpdateProfileAsync(profilePublicId, request, ct);
            return result.Found
                ? Results.Ok(new { result.DisplayName, result.PublicId })
                : Results.Problem(statusCode: 404, title: "Profile not found");
        })
        .WithName("UpdateProfile")
        .RequireAuthorization();

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Companion.Api terminated unexpectedly");

    // Without this the process would exit 0, so a supervisor or orchestrator
    // would treat a failed migration (or a missing connection string) as a
    // clean shutdown and might never restart the gateway.
    Environment.ExitCode = 1;
}
finally
{
    Log.CloseAndFlush();
}

// Exposed for WebApplicationFactory<Program> in Tests/Companion.Api.Tests.
public partial class Program { }
