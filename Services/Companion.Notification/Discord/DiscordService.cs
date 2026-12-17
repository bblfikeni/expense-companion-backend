using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Companion.Notification;

internal sealed class DiscordService(
    DiscordDeliveryQueue queue,
    IOptions<DiscordOptions> options,
    ILogger<DiscordService> logger) : BackgroundService
{
    private const string ServiceName = "Companion.Notification";
    private const int MaxAttempts = 3;
    private readonly HttpClient _httpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 64 * 1024
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Mode == DiscordMode.Disabled)
            return;

        var webhook = new UriBuilder(options.Value.WebhookUrl);
        var query = webhook.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        webhook.Query = string.Join("&", query.Where(parameter =>
            !Uri.UnescapeDataString(parameter.Split('=', 2)[0]).Equals("wait", StringComparison.OrdinalIgnoreCase))
            .Append("wait=true"));
        var webhookUri = webhook.Uri;
        var retryAt = DateTimeOffset.MinValue;

        await foreach (var report in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                for (var attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    var delay = retryAt - DateTimeOffset.UtcNow;
                    while (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay, stoppingToken);
                        delay = retryAt - DateTimeOffset.UtcNow;
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Post, webhookUri)
                    {
                        Content = JsonContent.Create(new DiscordWebhookPayload(
                            $"🔔 **[{ServiceName}]** **{report.Subject}** - Email sent",
                            [new DiscordEmbed(report.Subject, 0x00FF00, DateTimeOffset.UtcNow.ToString("o"),
                                [new DiscordEmbedField("Event ID", report.EventId.ToString(), IsInline: true)])]))
                    };

                    if (!string.IsNullOrEmpty(options.Value.AuthToken))
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", options.Value.AuthToken);

                    using var response = await _httpClient.SendAsync(request, stoppingToken);
                    if (response.IsSuccessStatusCode)
                        break;

                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        retryAt = await GetRetryTimeAsync(response, stoppingToken);
                        if (attempt < MaxAttempts)
                            continue;
                    }

                    logger.LogWarning("Discord rejected the delivery report for event {EventId} with HTTP {StatusCode} after {Attempts} attempt(s).",
                        report.EventId, (int)response.StatusCode, attempt);
                    break;
                }
            }
            catch (HttpRequestException exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Discord delivery report for event {EventId} failed with HTTP client error {Error}.",
                    report.EventId, exception.HttpRequestError);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Discord delivery report for event {EventId} timed out.", report.EventId);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        try
        {
            if (ExecuteTask is { } execution)
                await execution.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Discord delivery reporting stopped before the queue could drain.");
        }
        finally
        {
            await base.StopAsync(cancellationToken);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _httpClient.Dispose();
    }

    private static async Task<DateTimeOffset> GetRetryTimeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (response.Headers.RetryAfter?.Date is { } date)
            return date;

        if (response.Headers.RetryAfter?.Delta is { } delta && delta < DateTimeOffset.MaxValue - now)
            return now + delta;

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("retry_after", out var retryAfter) &&
                retryAfter.ValueKind == JsonValueKind.Number && retryAfter.TryGetDouble(out var seconds) &&
                seconds >= 0 && seconds < (DateTimeOffset.MaxValue - now).TotalSeconds)
                return now.AddSeconds(seconds);
        }
        catch (JsonException)
        {
            // Use the default delay if Discord gives no usable retry time.
        }

        return now.AddSeconds(1);
    }

    private sealed record DiscordWebhookPayload(string Content, List<DiscordEmbed> Embeds);

    private sealed record DiscordEmbed(string Title, int Color, string Timestamp, List<DiscordEmbedField> Fields);

    private sealed record DiscordEmbedField(
        string Name,
        string Value,
        [property: JsonPropertyName("inline")] bool IsInline);
}
