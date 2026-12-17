using System.Diagnostics;
using Companion.Data;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Companion.Api.Middleware;

internal sealed class PostgresExceptionHandler(ILogger<PostgresExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var providerError = PostgresResilience.FindProviderException(exception);
        if (ct.IsCancellationRequested || (providerError is null && exception is not (DbUpdateException or RetryLimitExceededException)))
            return false;

        var transient = exception is RetryLimitExceededException || providerError?.IsTransient == true;
        var statusCode = transient ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;
        logger.Log(transient ? LogLevel.Warning : LogLevel.Error,
            "PostgreSQL request failed with {FailureType} and SQL state {SqlState}. Returning HTTP {StatusCode}.",
            providerError?.GetType().Name ?? exception.GetType().Name, (providerError as PostgresException)?.SqlState, statusCode);

        context.Response.Headers.CacheControl = "no-store";
        await Results.Problem(statusCode: statusCode,
            title: transient ? "The service is temporarily unavailable." : "Could not complete the request.",
            extensions: new Dictionary<string, object?>
            {
                ["correlationId"] = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier,
            }).ExecuteAsync(context);
        return true;
    }
}
