using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Companion.Notification;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Companion.Api.Tests;

public sealed class NotificationDiscordTests
{
    [Theory]
    [InlineData("")]
    [InlineData("/relative-webhook")]
    [InlineData("http://127.0.0.1/hook")]
    [InlineData("https://user:password@example.com/hook")]
    [InlineData("https://example.com/hook#fragment")]
    public async Task EnabledDiscord_RejectsInvalidProductionWebhookAtStartup(string webhookUrl)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        SetDiscordConfiguration(builder.Configuration, "Enabled", webhookUrl);
        builder.Services.AddNotificationDiscord(builder.Environment);
        using var host = builder.Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Discord:WebhookUrl", exception.Message);
    }

    [Fact]
    public async Task DisabledDiscord_StartsWithoutAWebhook()
    {
        var builder = Host.CreateApplicationBuilder();
        SetDiscordConfiguration(builder.Configuration, "Disabled", "");
        builder.Services.AddNotificationDiscord(builder.Environment);
        using var host = builder.Build();

        await host.StartAsync();
        host.Services.GetRequiredService<INotificationDeliveryReporter>().QueueDelivered(Guid.NewGuid(), "Skipped report");
        await host.StopAsync();
    }

    [Fact]
    public async Task Discord_ConfirmsMessagesAndHonorsRateLimitsWithoutBlockingTheQueueWriter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = new ConcurrentQueue<(Guid EventId, string Content, string Query, bool WaitInBody, long Timestamp)>();
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReportArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEventId = Guid.NewGuid();
        var secondEventId = Guid.NewGuid();
        var attempt = 0;
        var webhookBuilder = WebApplication.CreateBuilder();
        webhookBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var webhook = webhookBuilder.Build();
        webhook.MapPost("/hook", async (HttpContext context) =>
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: timeout.Token);
            var body = payload.RootElement;
            var fields = body.GetProperty("embeds")[0].GetProperty("fields");
            var eventId = Guid.Parse(fields[0].GetProperty("value").GetString()!);
            requests.Enqueue((eventId, body.GetProperty("content").GetString()!, context.Request.QueryString.Value!,
                body.TryGetProperty("wait", out _), Stopwatch.GetTimestamp()));
            if (eventId == secondEventId)
            {
                secondReportArrived.TrySetResult();
                return Results.Ok();
            }

            if (Interlocked.Increment(ref attempt) == 1)
            {
                firstRequestStarted.TrySetResult();
                await releaseFirstRequest.Task.WaitAsync(timeout.Token);
                context.Response.Headers.RetryAfter = "0";
                return Results.Json(new { retry_after = 60 }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            return Results.Json(new { retry_after = 0.1 }, statusCode: StatusCodes.Status429TooManyRequests);
        });
        await webhook.StartAsync(timeout.Token);

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        SetDiscordConfiguration(builder.Configuration, "Enabled", $"{webhook.Urls.Single()}/hook?thread_id=123&wait=false");
        builder.Services.AddNotificationDiscord(builder.Environment);
        using var host = builder.Build();
        await host.StartAsync(timeout.Token);
        try
        {
            var reporter = host.Services.GetRequiredService<INotificationDeliveryReporter>();
            reporter.QueueDelivered(firstEventId, "First report");
            await firstRequestStarted.Task.WaitAsync(timeout.Token);
            reporter.QueueDelivered(secondEventId, "Second report");
            Assert.False(secondReportArrived.Task.IsCompleted);
            releaseFirstRequest.SetResult();
            await secondReportArrived.Task.WaitAsync(timeout.Token);

            var received = requests.ToArray();
            Assert.Equal(new[] { firstEventId, firstEventId, firstEventId, secondEventId }, received.Select(item => item.EventId));
            Assert.All(received, item =>
            {
                Assert.Contains("[Companion.Notification]", item.Content);
                Assert.Equal("?thread_id=123&wait=true", item.Query);
                Assert.False(item.WaitInBody);
            });
            Assert.True(Stopwatch.GetElapsedTime(received[1].Timestamp, received[2].Timestamp) >= TimeSpan.FromMilliseconds(90));
            Assert.True(Stopwatch.GetElapsedTime(received[2].Timestamp, received[3].Timestamp) >= TimeSpan.FromMilliseconds(90));
        }
        finally
        {
            releaseFirstRequest.TrySetResult();
            await host.StopAsync(timeout.Token);
        }
    }

    private static void SetDiscordConfiguration(IConfigurationBuilder configuration, string mode, string webhookUrl)
        => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Discord:Mode"] = mode,
            ["Discord:WebhookUrl"] = webhookUrl,
            ["Discord:AuthToken"] = ""
        });
}
