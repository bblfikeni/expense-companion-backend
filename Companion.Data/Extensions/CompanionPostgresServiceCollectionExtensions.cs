using Companion.Data;
using Companion.Data.Extensions;
using Companion.Core.Interfaces;
using Companion.Data.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Persistence registration for the shared PostgreSQL database.
/// <para>
/// Registers the context, its factory, repositories and a health check.
/// It does **not** register Identity and does **not** run migrations. Identity is a
/// gateway concern (<c>AddCompanionIdentity</c>); applying migrations is a startup
/// concern (<c>ApplyCompanionMigrationsAsync</c>). Workers want the database without
/// either, which is why they are kept out of here.
/// </para>
/// </summary>
public static class CompanionPostgresServiceCollectionExtensions
{
    /// <summary>Name of the health check registered by <see cref="AddCompanionPostgres"/>.</summary>
    public const string PostgresHealthCheckName = "postgres";

    public static IServiceCollection AddCompanionPostgres(
        this IServiceCollection services,
        IConfiguration configuration,
        string connectionStringName = "CompanionDb",
        Action<CompanionPostgresOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionStrings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        configuration.GetSection("ConnectionStrings").Bind(connectionStrings);
        connectionStrings.TryGetValue(connectionStringName, out var connectionString);

        // Fail at startup with an actionable message. Without this the first request
        // would surface a bare Npgsql "connection string not specified" instead.
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{connectionStringName}' is missing or empty. " +
                $"Configure 'ConnectionStrings:{connectionStringName}' in the production secret file or local settings, " +
                $"or set the 'ConnectionStrings__{connectionStringName.Replace(":", "__")}' environment variable.");
        }

        ValidateConnectionString(connectionStringName, connectionString);
        var postgresOptions = new CompanionPostgresOptions();
        configure?.Invoke(postgresOptions);
        postgresOptions.Validate();

        services.AddSingleton(postgresOptions);
        services.AddSingleton<PostgresResilience>();
        services.TryAddSingleton<EntitlementOptions>();
        services.TryAddSingleton(new BillingEnvironment(Sandbox: true));
        services.TryAddSingleton(TimeProvider.System);

        // One options action shared by both registrations, so the scoped context
        // and the factory can never describe different databases or models.
        void ConfigureOptions(DbContextOptionsBuilder options)
            => options.UseCompanionDatabase(connectionString, postgresOptions);

        // Factory contexts are owned and disposed by their caller. Singleton options
        // let the factory and scoped request contexts share the same configuration.
        services.AddDbContext<CompanionDbContext>(ConfigureOptions,
            optionsLifetime: ServiceLifetime.Singleton);
        services.AddDbContextFactory<CompanionDbContext>(ConfigureOptions);
        services.AddScoped<PostgresImageStore>();
        services.AddScoped<IImageStore>(sp => sp.GetRequiredService<PostgresImageStore>());
        services.AddScoped<DatabaseSchemaRepository>();
        services.AddScoped<OutboxRepository>();
        services.AddScoped<AuthenticationRepository>();
        services.AddScoped<ExpenseCaptureRepository>();
        services.AddScoped<ExpenseExtractionReadRepository>();
        services.AddScoped<WorkspaceExpenseRepository>();
        services.AddScoped<ExpensePdfRepository>();
        services.AddScoped<PayfastRepository>();
        services.AddScoped<EntitlementRepository>();
        services.AddScoped<OcrBenchmarkRepository>();

        // Connectivity only. It answers "can we reach Postgres", not "is the schema
        // current" — migration gating is a separate, later concern.
        services
            .AddHealthChecks()
            .AddNpgSql(connectionString, name: PostgresHealthCheckName);

        return services;
    }

    private static void ValidateConnectionString(string name, string connectionString)
    {
        NpgsqlConnectionStringBuilder parsed;
        try
        {
            parsed = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidOperationException($"ConnectionStrings:{name} must be a valid PostgreSQL connection string.");
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
            throw new InvalidOperationException($"ConnectionStrings:{name} must specify a PostgreSQL host.");
    }
}
