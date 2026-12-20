using Companion.Configuration;
using Companion.Core.Contact;
using Companion.Messaging;
using Companion.Notification;
using Microsoft.Extensions.Options;

var checkRabbitMq = args is ["--check-rabbitmq"];
var builder = Host.CreateApplicationBuilder(checkRabbitMq ? [] : args);
builder.Configuration.AddCompanionAppSettings(builder.Environment);
builder.Configuration.AddCompanionProductionSecrets(builder.Environment, "Notification");
builder.Configuration.ValidateCompanionLogging();
// The built-in error strategy logs the original delivery body, including OTPs.
// Keep its error-queue handling and log auth delivery failures in NotificationWorker.
builder.Logging.AddFilter("EasyNetQ.Consumer.DefaultConsumeErrorStrategy", LogLevel.None);
builder.Services.AddCompanionMessaging(builder.Configuration);
builder.Services.AddNotificationEmail(builder.Configuration, builder.Environment);
builder.Services.AddNotificationDiscord(builder.Environment);
var contact = builder.Configuration.GetSection(ContactOptions.SectionName).Get<ContactOptions>() ?? new ContactOptions();
builder.Services.AddSingleton(new ContactDelivery(contact.Recipient, contact.EncryptionKey));
builder.Services.AddSingleton<NotificationTemplateRenderer>();
var health = builder.Configuration.GetSection(WorkerHealthOptions.SectionName).Get<WorkerHealthOptions>() ?? new WorkerHealthOptions();
health.Validate();
builder.Services.AddSingleton(health);
builder.Services.AddSingleton<WorkerReadiness>();
builder.Services.AddHostedService<NotificationWorker>();

var host = builder.Build();
host.Services.ValidateCompanionMessaging();
if (checkRabbitMq)
{
    host.Services.GetService<IStartupValidator>()?.Validate();
    Environment.ExitCode = await CompanionDependencyProbe.CheckRabbitMqAsync(host.Services);
    return;
}

host.Run();
