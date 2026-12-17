namespace Companion.Messaging;

public sealed class CompanionMessagingOptions
{
    public const string SectionName = "RabbitMq";

    public string ConnectionString { get; set; } = string.Empty;

    public string? RequiredVirtualHost { get; set; }

    public int OutboxPollingIntervalMilliseconds { get; set; } = 1000;
}
