using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Companion.Api.Services;
using Companion.Api.Tests.Infrastructure;
using Companion.Core.Contact;
using Companion.Data;
using Companion.Events;
using Companion.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Companion.Api.Tests;

[Collection(PostgresCollection.Name)]
public sealed class ContactApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task AnonymousContact_QueuesEncryptedMessageAndLimitsRequests()
    {
        var delivery = new ContactDelivery("support@example.test", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        await using var factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync(),
            services => services.AddSingleton(delivery));
        using var client = factory.CreateClient();
        var contact = new ContactMessage("Test Visitor", "visitor@example.test", "Please help with my account.");

        using var rejected = await client.PostAsJsonAsync("/api/contact", contact with { Email = "Name <visitor@example.test>" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        using var response = await client.PostAsJsonAsync("/api/contact", contact);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var reference = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetGuid();

        for (var request = 0; request < 3; request++)
        {
            using var invalid = await client.PostAsJsonAsync("/api/contact", contact with { Message = " " });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var limited = await client.PostAsJsonAsync("/api/contact", contact);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);

        await using var scope = factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<CompanionDbContext>().OutboxMessages.SingleAsync();
        Assert.Equal(nameof(ContactMessageSubmittedEvent), row.Type);
        Assert.Equal(reference, row.EventId);
        Assert.DoesNotContain(contact.Email, row.Payload);
        Assert.DoesNotContain(contact.Message, row.Payload);
        var submission = JsonSerializer.Deserialize<ContactMessageSubmittedEvent>(row.Payload, JsonSerializerOptions.Web)!;
        Assert.Equal(reference, submission.EventId);
        Assert.Equal(contact, delivery.Unprotect(submission.EventId, submission.ProtectedMessage));
        Assert.ThrowsAny<CryptographicException>(() => delivery.Unprotect(Guid.NewGuid(), submission.ProtectedMessage));
    }

    [Fact]
    public async Task UnconfiguredContact_DoesNotAcceptMessages()
    {
        await using var factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync(),
            services => services.AddSingleton(new ContactDelivery(null, null)));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/contact",
            new ContactMessage("Test Visitor", "visitor@example.test", "Hello"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<CompanionDbContext>().OutboxMessages.AnyAsync());
    }

    [Fact]
    public async Task SameSubmission_QueuesOneMessageAndKeepsReferenceAfterPublication()
    {
        var delivery = NewDelivery();
        await using var factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync(),
            services => services.AddSingleton(delivery));
        using var client = factory.CreateClient();
        var submissionId = Guid.NewGuid();
        var contact = new { name = "Test Visitor", email = "visitor@example.test", message = "Hello", submissionId };
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync("/api/contact", contact)));
        foreach (var response in responses)
        {
            using (response)
                await AssertAcceptedAsync(response, submissionId);
        }

        var bus = new ContactBus();
        using var publisher = new OutboxPublisher(factory.Services.GetRequiredService<IServiceScopeFactory>(), bus,
            new CompanionMessagingOptions { OutboxPollingIntervalMilliseconds = 10 }, TimeProvider.System,
            NullLogger<OutboxPublisher>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await publisher.StartAsync(timeout.Token);
        try
        {
            var published = await bus.Event.Task.WaitAsync(timeout.Token);
            Assert.Equal(submissionId, published.EventId);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CompanionDbContext>();
            while (!await db.OutboxMessages.AnyAsync(row => row.EventId == submissionId && row.PublishedAt != null, timeout.Token))
                await Task.Delay(10, timeout.Token);

            using var retry = await client.PostAsJsonAsync("/api/contact", contact, timeout.Token);
            await AssertAcceptedAsync(retry, submissionId);
            var row = await db.OutboxMessages.SingleAsync(timeout.Token);
            Assert.Equal(submissionId, row.EventId);
            Assert.Equal("{}", row.Payload);
            Assert.NotNull(row.PublishedAt);
        }
        finally { await publisher.StopAsync(default); }
    }

    [Fact]
    public async Task OutboxMigration_RecoversPendingContactReferencesWithoutRewritingPayloads()
    {
        using var host = CompanionHosts.Build(await postgres.CreateEmptyDatabaseAsync());
        await using var db = await host.Services.GetRequiredService<IDbContextFactory<CompanionDbContext>>().CreateDbContextAsync();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261210091935_AddExpenseExtractionStatuses");

        var reference = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ContactMessageSubmittedEvent(reference, DateTimeOffset.UtcNow,
            "legacy-correlation", "encrypted-fixture"), JsonSerializerOptions.Web);
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO outbox_messages (type, payload, created_at, attempts)
            VALUES ({{nameof(ContactMessageSubmittedEvent)}}, CAST({{payload}} AS jsonb), now(), 0),
                   ({{nameof(ContactMessageSubmittedEvent)}}, '{}'::jsonb, now(), 0),
                   ({{nameof(ContactMessageSubmittedEvent)}}, '{"eventId":"invalid"}'::jsonb, now(), 0)
            """);

        await migrator.MigrateAsync();

        var rows = await db.OutboxMessages.OrderBy(row => row.Id).ToListAsync();
        Assert.Equal(reference, rows[0].EventId);
        Assert.Contains("encrypted-fixture", rows[0].Payload);
        Assert.All(rows.Skip(1), row => Assert.Null(row.EventId));
    }

    [Theory]
    [InlineData("192.0.2.10", true, HttpStatusCode.BadRequest)]
    [InlineData("192.0.2.11", false, HttpStatusCode.TooManyRequests)]
    [InlineData("192.0.2.11", true, HttpStatusCode.ServiceUnavailable)]
    public async Task ForwardedContactRateLimit_UsesVisitorAddressOnlyFromTrustedProxy(
        string peer, bool requireForwardedClient, HttpStatusCode otherVisitorStatus)
    {
        await using var factory = new CompanionApiFactory(await postgres.CreateEmptyDatabaseAsync(), services =>
        {
            services.AddSingleton(NewDelivery());
            services.AddSingleton<IStartupFilter>(new RemotePeerFilter(IPAddress.Parse(peer)));
        });
        using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ReverseProxy:TrustedProxyAddresses", "192.0.2.10, 192.0.2.12");
            builder.UseSetting("Contact:RequireForwardedClientAddress", requireForwardedClient.ToString());
        });
        using var client = configured.CreateClient();
        if (otherVisitorStatus == HttpStatusCode.ServiceUnavailable)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await SendForwardedAsync(client, "198.51.100.3"));
            return;
        }

        for (var index = 0; index < 5; index++)
            Assert.Equal(HttpStatusCode.BadRequest, await SendForwardedAsync(client, "198.51.100.3"));

        Assert.Equal(HttpStatusCode.TooManyRequests, await SendForwardedAsync(client, "198.51.100.3"));
        Assert.Equal(otherVisitorStatus, await SendForwardedAsync(client, "198.51.100.4"));
    }

    private static async Task AssertAcceptedAsync(HttpResponseMessage response, Guid reference)
    {
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(reference, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetGuid());
    }

    private static async Task<HttpStatusCode> SendForwardedAsync(HttpClient client, string visitor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/contact")
        {
            Content = JsonContent.Create(new ContactMessage("Test Visitor", "visitor@example.test", " ")),
        };
        request.Headers.Add("X-Forwarded-For", visitor);
        request.Headers.Add("X-Original-For", "192.0.2.10:443");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static ContactDelivery NewDelivery()
        => new("support@example.test", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    private sealed class RemotePeerFilter(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = peer;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class ContactBus : ICompanionMessageBus
    {
        public TaskCompletionSource<ContactMessageSubmittedEvent> Event { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default) where T : class
        {
            Event.SetResult(Assert.IsType<ContactMessageSubmittedEvent>(message));
            return Task.CompletedTask;
        }

        public Task<IAsyncDisposable> SubscribeAsync<T>(string subscriptionId, Func<T, CancellationToken, Task> handler,
            CancellationToken cancellationToken = default) where T : class => throw new NotSupportedException();
    }
}
