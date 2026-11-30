using EasyNetQ.Producer;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Companion.Messaging;

public static class CompanionDependencyProbe
{
    public static async Task<int> CheckRabbitMqAsync(IServiceProvider services)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var connection = services.GetRequiredService<IProducerConnection>();
            // Opening an authenticated channel checks vhost access without declaring topology.
            await using var channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: false, publisherConfirmationTrackingEnabled: false),
                timeout.Token).WaitAsync(timeout.Token);
            return channel.IsOpen ? 0 : 1;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("RabbitMQ connectivity check failed or timed out.");
            return 1;
        }
    }
}
