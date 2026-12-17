using EasyNetQ;
using EasyNetQ.ConnectionString;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Companion.Messaging;

public static class CompanionMessagingServiceCollectionExtensions
{
    public static IServiceCollection AddCompanionMessaging(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration.GetSection(CompanionMessagingOptions.SectionName).Get<CompanionMessagingOptions>()
            ?? new CompanionMessagingOptions();

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
            throw new InvalidOperationException(
                "RabbitMq:ConnectionString is required. Set RabbitMq__ConnectionString.");
        if (options.OutboxPollingIntervalMilliseconds <= 0)
            throw new InvalidOperationException("RabbitMq:OutboxPollingIntervalMilliseconds must be positive.");

        services.AddSingleton(options);
        services.AddEasyNetQ(sp =>
        {
            var connection = ParseConnection(sp.GetRequiredService<IConnectionStringParser>(), options.ConnectionString);
            var requiredVirtualHost = options.RequiredVirtualHost;
            if (requiredVirtualHost is not null &&
                (string.IsNullOrWhiteSpace(requiredVirtualHost) || requiredVirtualHost is "/" or "bot" or "prod" ||
                 connection.VirtualHost != requiredVirtualHost))
                throw new InvalidOperationException("RabbitMQ requires the configured Companion-only virtual host.");

            // A successful publish must mean the broker accepted a routed,
            // persistent message, even if the connection string disables these.
            connection.PublisherConfirms = true;
            connection.MandatoryPublish = true;
            connection.PersistentMessages = true;
            return connection;
        }).UseSystemTextJson();
        services.AddSingleton<ICompanionMessageBus, EasyNetQCompanionMessageBus>();

        return services;
    }

    public static void ValidateCompanionMessaging(this IServiceProvider services)
        => _ = services.GetRequiredService<ConnectionConfiguration>();

    private static ConnectionConfiguration ParseConnection(IConnectionStringParser parser, string connectionString)
    {
        ConnectionConfiguration connection;
        try
        {
            connection = parser.Parse(connectionString);
        }
        catch (Exception exception) when (exception is EasyNetQException or ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidOperationException("RabbitMq:ConnectionString must be a valid RabbitMQ connection string.");
        }

        if (connection.Hosts.Count == 0 || connection.Hosts.Any(endpoint => string.IsNullOrWhiteSpace(endpoint.Host)))
            throw new InvalidOperationException("RabbitMq:ConnectionString must specify a RabbitMQ host.");

        return connection;
    }
}
