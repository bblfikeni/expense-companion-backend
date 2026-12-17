using Companion.Configuration;
using Companion.Core.Contact;
using Companion.Messaging;
using Companion.Notification;

var checkRabbitMq = args is ["--check-rabbitmq"];
var builder = Host.CreateApplicationBuilder(checkRabbitMq ? [] : args);
builder.Configuration.AddCompanionAppSettings(builder.Environment);
// The built-in error strategy logs the original delivery body, including OTPs.
// Keep its error-queue handling and log auth delivery failures in NotificationWorker.
builder.Logging.AddFilter("EasyNetQ.Consumer.DefaultConsumeErrorStrategy", LogLevel.None);
builder.Services.AddCompanionMessaging(builder.Configuration);
builder.Services.AddNotificationEmail(builder.Configuration, builder.Environment);
builder.Services.AddNotificationDiscord(builder.Environment);
builder.Services.AddSingleton(new ContactDelivery(builder.Configuration["Contact:Recipient"],
    builder.Configuration["Contact:EncryptionKey"]));
builder.Services.AddSingleton<NotificationTemplateRenderer>();
builder.Services.AddSingleton<WorkerReadiness>();
builder.Services.AddHostedService<NotificationWorker>();

var host = builder.Build();
if (checkRabbitMq)
{
    Environment.ExitCode = await CompanionDependencyProbe.CheckRabbitMqAsync(host.Services);
    return;
}

host.Run();
