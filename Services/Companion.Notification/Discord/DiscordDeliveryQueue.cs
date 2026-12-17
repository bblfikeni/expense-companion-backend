using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Companion.Notification;

internal sealed class DiscordDeliveryQueue(IOptions<DiscordOptions> options, ILogger<DiscordDeliveryQueue> logger)
    : INotificationDeliveryReporter
{
    private readonly Channel<DiscordDeliveryReport> _reports = Channel.CreateBounded<DiscordDeliveryReport>(
        new BoundedChannelOptions(128) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    public void QueueDelivered(Guid eventId, string subject)
    {
        if (options.Value.Mode == DiscordMode.Enabled && !_reports.Writer.TryWrite(new DiscordDeliveryReport(eventId, subject)))
            logger.LogWarning("Discarded Discord delivery report for event {EventId} because the queue is full or closed.", eventId);
    }

    public void Complete() => _reports.Writer.TryComplete();

    public IAsyncEnumerable<DiscordDeliveryReport> ReadAllAsync(CancellationToken cancellationToken)
        => _reports.Reader.ReadAllAsync(cancellationToken);
}

internal sealed record DiscordDeliveryReport(Guid EventId, string Subject);
