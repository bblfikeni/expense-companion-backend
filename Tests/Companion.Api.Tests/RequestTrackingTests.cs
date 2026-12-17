using System.Net;
using System.Net.Http.Headers;
using Companion.Api.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Filters;

namespace Companion.Api.Tests;

public sealed class RequestTrackingTests
{
    [Theory]
    [InlineData("/records/private-path-value", 200, "/records/{id}", "Completed", LogEventLevel.Information)]
    [InlineData("/denied", 401, "/denied", "Completed", LogEventLevel.Warning)]
    [InlineData("/throttled", 429, "/throttled", "Completed", LogEventLevel.Warning)]
    [InlineData("/private-unmatched-value", 404, null, "Completed", LogEventLevel.Warning)]
    [InlineData("/failure/private-path-value", 500, "/failure/{id}", "Failed", LogEventLevel.Error)]
    public async Task RequestTracking_RecordsOutcomeAndSafeRouteMetadata(
        string path, int statusCode, string? routePattern, string outcome, LogEventLevel level)
    {
        var sink = new RequestEventSink();
        using var logger = CreateLogger(sink);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddSerilog(logger);
        builder.Services.AddSingleton<Serilog.ILogger>(logger);
        builder.Services.AddProblemDetails();
        await using var app = builder.Build();
        app.UseMiddleware<RequestTrackingMiddleware>();
        app.UseExceptionHandler();
        app.UseRouting();
        app.MapPost("/records/{id}", () => Results.Ok());
        app.MapPost("/denied", () => Results.Unauthorized());
        app.MapPost("/throttled", () => Results.StatusCode(StatusCodes.Status429TooManyRequests));
        app.MapPost("/failure/{id}", (HttpContext _) => throw new InvalidOperationException("private-error-message"));
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}?value=private-query-value")
        {
            Content = new StringContent("private-body-value")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "private-auth-value");
        using var response = await client.SendAsync(request);
        var requestEvent = await sink.Event.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((HttpStatusCode)statusCode, response.StatusCode);
        Assert.Equal(level, requestEvent.Level);
        Assert.Equal("POST", Property(requestEvent, "RequestMethod"));
        Assert.Equal(statusCode, Property(requestEvent, "StatusCode"));
        Assert.Equal(routePattern, Property(requestEvent, "RoutePattern"));
        Assert.Equal(outcome, Property(requestEvent, "Outcome"));
        Assert.Equal(Assert.Single(response.Headers.GetValues(RequestTrackingMiddleware.CorrelationHeader)),
            Property(requestEvent, "CorrelationId"));
        Assert.False(string.IsNullOrEmpty(Assert.IsType<string>(Property(requestEvent, "RequestId"))));
        Assert.True(Assert.IsType<double>(Property(requestEvent, "ElapsedMilliseconds")) >= 0);
        Assert.Null(requestEvent.Exception);
        Assert.DoesNotContain("private-", requestEvent.RenderMessage());
        Assert.All(requestEvent.Properties.Values, value => Assert.DoesNotContain("private-", value.ToString()));
    }

    [Fact]
    public async Task RequestTracking_RecordsAnAbortWithoutReportingAnUnsentStatus()
    {
        var sink = new RequestEventSink();
        using var serilog = CreateLogger(sink);
        using var abort = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = abort.Token };
        var middleware = new RequestTrackingMiddleware(request =>
        {
            abort.Cancel();
            return Task.FromCanceled(request.RequestAborted);
        }, serilog);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => middleware.InvokeAsync(context));
        var requestEvent = await sink.Event.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Aborted", Property(requestEvent, "Outcome"));
        Assert.Null(Property(requestEvent, "StatusCode"));
        Assert.Equal(LogEventLevel.Warning, requestEvent.Level);
    }

    private static Logger CreateLogger(RequestEventSink sink) => new LoggerConfiguration()
        .Enrich.FromLogContext()
        .Filter.ByIncludingOnly(Matching.FromSource<RequestTrackingMiddleware>())
        .WriteTo.Sink(sink)
        .CreateLogger();

    private static object? Property(LogEvent requestEvent, string key) => Assert.IsType<ScalarValue>(requestEvent.Properties[key]).Value;

    private sealed class RequestEventSink : ILogEventSink
    {
        public TaskCompletionSource<LogEvent> Event { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Emit(LogEvent logEvent) => Event.TrySetResult(logEvent);
    }
}
