using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Companion.Api.Features.Contact;

internal sealed class ContactRateLimitPolicy : IRateLimiterPolicy<string>
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    public RateLimitPartition<string> GetPartition(HttpContext context)
        => RateLimitPartition.GetSlidingWindowLimiter(
            context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown",
            _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = Window,
                SegmentsPerWindow = 5,
                QueueLimit = 0,
            });

    public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected => (context, _) =>
    {
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var delay) ? delay : Window;
        context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return new ValueTask(Results.Problem(statusCode: 429, title: "Too many contact submissions.")
            .ExecuteAsync(context.HttpContext));
    };
}
