using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Serilog.Context;
using Serilog.Events;

namespace Companion.Api.Middleware;

internal sealed class RequestTrackingMiddleware(RequestDelegate next, Serilog.ILogger logger)
{
    public const string CorrelationHeader = "X-Correlation-Id";
    private readonly Serilog.ILogger _logger = logger.ForContext<RequestTrackingMiddleware>();

    public async Task InvokeAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var correlationId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        using var correlationScope = LogContext.PushProperty("CorrelationId", correlationId);
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[CorrelationHeader] = correlationId;
            return Task.CompletedTask;
        });

        var faulted = false;
        try
        {
            await next(context);
        }
        catch
        {
            faulted = true;
            throw;
        }
        finally
        {
            var exceptionHandler = context.Features.Get<IExceptionHandlerFeature>();
            var endpoint = (exceptionHandler?.Endpoint ?? context.GetEndpoint()) as RouteEndpoint;
            var aborted = context.RequestAborted.IsCancellationRequested;
            int? statusCode = context.Response.StatusCode;
            if (!context.Response.HasStarted)
            {
                if (aborted)
                    statusCode = null;
                else if (faulted)
                    statusCode = StatusCodes.Status500InternalServerError;
            }

            var failed = faulted || exceptionHandler is not null || statusCode >= 500;
            var outcome = aborted ? "Aborted" : failed ? "Failed" : "Completed";
            var level = aborted ? LogEventLevel.Warning : failed ? LogEventLevel.Error :
                statusCode >= 400 ? LogEventLevel.Warning : LogEventLevel.Information;

            // ASP.NET Core's ambient request scope can include the raw path.
            using var suspendedScope = LogContext.Suspend();
            _logger.Write(level,
                "HTTP {RequestMethod} {RoutePattern} returned {StatusCode} in {ElapsedMilliseconds:F2} ms ({Outcome}, {CorrelationId}, {RequestId})",
                context.Request.Method, endpoint?.RoutePattern.RawText, statusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, outcome, correlationId, context.TraceIdentifier);
        }
    }
}
