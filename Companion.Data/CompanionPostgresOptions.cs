namespace Companion.Data;

/// <summary>
/// Tuning knobs for <c>AddCompanionPostgres</c>. Every property has a production-sane
/// default; the optional <c>configure</c> callback exists so a host can override them
/// without Companion.Data having to know about that host's configuration schema.
/// </summary>
public sealed class CompanionPostgresOptions
{
    /// <summary>
    /// Enables provider retries for EF operations and Polly retries for explicitly
    /// idempotent commands that run outside the EF execution strategy.
    /// </summary>
    public bool EnableRetryOnFailure { get; set; } = true;

    /// <summary>Extra attempts after the initial execution of a retryable command.</summary>
    public int MaxRetryCount { get; set; } = 3;

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Off by default. When on, EF logs SQL parameter values, which for this schema
    /// includes password hashes, tokens and consent data.
    /// </summary>
    public bool EnableSensitiveDataLogging { get; set; }

    public bool EnableDetailedErrors { get; set; }

    internal void Validate()
    {
        if (CommandTimeout < TimeSpan.Zero || CommandTimeout.TotalSeconds > int.MaxValue ||
            CommandTimeout.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new InvalidOperationException("PostgreSQL CommandTimeout must be a nonnegative whole number of seconds within the supported range.");
        if (EnableRetryOnFailure && (MaxRetryCount < 0 || MaxRetryDelay < TimeSpan.Zero))
            throw new InvalidOperationException("PostgreSQL MaxRetryCount and MaxRetryDelay must be nonnegative when retries are enabled.");
    }
}
