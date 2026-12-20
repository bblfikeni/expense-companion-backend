using Companion.Configuration;
using Companion.Data.Repositories;
using Companion.Extraction.Configuration;
using Companion.Extraction.Ocr;
using Companion.Messaging;
using Microsoft.Extensions.Options;

namespace Companion.Extraction;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var checkPostgres = args is ["--check-postgres"];
        var checkRabbitMq = args is ["--check-rabbitmq"];
        var builder = Host.CreateApplicationBuilder(checkPostgres || checkRabbitMq ? [] : args);
        Configure(builder);
        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Companion.Extraction");
        var enabled = host.Services.GetRequiredService<IOptions<ExtractionOptions>>().Value.Enabled;
        if (enabled)
            host.Services.ValidateCompanionMessaging();

        if (checkPostgres || checkRabbitMq)
        {
            if (!enabled)
                return 1;

            return checkPostgres
                ? await host.Services.GetRequiredService<ExtractionDatabaseProbe>().CheckAsync()
                : await CompanionDependencyProbe.CheckRabbitMqAsync(host.Services);
        }

        logger.LogInformation("Extraction service started. Extraction enabled: {Enabled}.", enabled);
        if (!enabled)
            logger.LogInformation("Extraction is disabled; no database, broker or receipt subscription was initialized.");
        host.Run();
        return 0;
    }

    internal static void Configure(HostApplicationBuilder builder)
    {
        builder.Configuration.AddCompanionAppSettings(builder.Environment);
        builder.Configuration.AddCompanionProductionSecrets(builder.Environment, "Extraction");
        builder.Configuration.ValidateCompanionLogging();

        var section = builder.Configuration.GetSection(ExtractionOptions.SectionName);
        var extraction = section.Get<ExtractionOptions>() ?? new ExtractionOptions();
        builder.Services.AddSingleton<IValidateOptions<ExtractionOptions>, ExtractionOptionsValidator>();
        builder.Services.AddOptions<ExtractionOptions>().Bind(section).ValidateOnStart();
        if (extraction.Enabled)
        {
            builder.Services.AddCompanionPostgres(builder.Configuration, connectionStringName: "ExtractionDb");
            builder.Services.AddSingleton<ExtractionAccessRepository>();
            builder.Services.AddSingleton<ExtractionDatabaseProbe>();
            builder.Services.AddSingleton<ReceiptExtractionRepository>();
            builder.Services.AddCompanionMessaging(builder.Configuration);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<IOcrEngine, TesseractOcrEngine>();
            builder.Services.AddSingleton<ReceiptExtractionProcessor>();
            builder.Services.AddSingleton<IReceiptExtractionProcessor>(sp => sp.GetRequiredService<ReceiptExtractionProcessor>());
            var shadow = builder.Configuration.GetSection(PaddleShadowOptions.SectionName).Get<PaddleShadowOptions>()
                ?? new PaddleShadowOptions();
            if (shadow.Enabled)
            {
                shadow.Validate();
                builder.Services.AddSingleton(shadow);
                builder.Services.AddSingleton(_ => new PaddleOcrEngine(PaddleOcrEngine.CreateClient(), shadow));
                builder.Services.AddHostedService<PaddleShadowWorker>();
            }
            var health = builder.Configuration.GetSection(WorkerHealthOptions.SectionName).Get<WorkerHealthOptions>() ?? new WorkerHealthOptions();
            health.Validate();
            builder.Services.AddSingleton(health);
            builder.Services.AddSingleton<WorkerReadiness>();
            builder.Services.AddHostedService<ExtractionWorker>();
            builder.Services.AddHostedService<ReceiptRecoveryWorker>();
        }

    }
}
