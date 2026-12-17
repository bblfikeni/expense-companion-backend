using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using Polly;
using Polly.Retry;

namespace Companion.Data;

/// <summary>Retries idempotent PostgreSQL operations that do not already use an EF execution strategy.</summary>
public sealed class PostgresResilience
{
    private readonly ResiliencePipeline _pipeline;

    public PostgresResilience(CompanionPostgresOptions options, ILogger<PostgresResilience> logger)
    {
        _pipeline = options.EnableRetryOnFailure && options.MaxRetryCount > 0
            ? new ResiliencePipelineBuilder().AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = options.MaxRetryCount,
                Delay = TimeSpan.FromMilliseconds(200),
                MaxDelay = options.MaxRetryDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = new PredicateBuilder().Handle<NpgsqlException>(exception => exception.IsTransient),
                OnRetry = args =>
                {
                    logger.LogWarning("Retrying PostgreSQL command after transient failure {FailureType}. Retry {RetryAttempt} in {RetryDelayMs} ms.",
                        args.Outcome.Exception?.GetType().Name, args.AttemptNumber + 1, args.RetryDelay.TotalMilliseconds);
                    return default;
                },
            }).Build()
            : ResiliencePipeline.Empty;
    }

    public ValueTask<T> ExecuteAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken ct)
        => _pipeline.ExecuteAsync(operation, ct);

    public static NpgsqlException? FindProviderException(Exception? exception) => exception switch
    {
        NpgsqlException providerException => providerException,
        DbUpdateException or RetryLimitExceededException => FindProviderException(exception.InnerException),
        _ => null,
    };
}
