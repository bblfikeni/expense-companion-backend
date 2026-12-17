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
        if (checkPostgres || checkRabbitMq)
        {
            if (!enabled)
                return 1;

            return checkPostgres
                ? await host.Services.GetRequiredService<ExtractionDatabaseProbe>()
                    .CheckAsync(builder.Configuration.GetConnectionString("ExtractionDb")!)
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

        var extractionEnabled = builder.Configuration.GetValue("Extraction:Enabled", false);
        var extractionOptions = builder.Services.AddOptions<ExtractionOptions>()
            .Bind(builder.Configuration.GetSection("Extraction"));
        if (extractionEnabled)
        {
            extractionOptions
                .Validate(options => ExtractionOptions.HasCompatibleImageLimit(options.MaxImagesPerExpense),
                    $"Extraction:MaxImagesPerExpense must equal the gateway limit of {ExtractionOptions.ApiMaximumImagesPerExpense}.")
                .Validate(options => options.MessageTimeoutSeconds is > 0 and <= ExtractionOptions.MaxMessageTimeoutSeconds &&
                                     options.OcrTimeoutSeconds is > 0 and <= 4_294_967 &&
                                     options.OcrMaxConcurrency > 0 &&
                                     options.OcrPageSegmentationMode is >= 0 and <= 13 &&
                                     !string.IsNullOrWhiteSpace(options.OcrExecutablePath),
                    "Extraction requires positive timeouts and concurrency, a Tesseract executable, and a page segmentation mode between 0 and 13.")
                .ValidateOnStart();
            builder.Services.AddCompanionPostgres(builder.Configuration, connectionStringName: "ExtractionDb");
            builder.Services.AddSingleton<ExtractionAccessRepository>();
            builder.Services.AddSingleton<ExtractionDatabaseProbe>();
            builder.Services.AddSingleton<ReceiptExtractionRepository>();
            builder.Services.AddCompanionMessaging(builder.Configuration);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<IOcrEngine, TesseractOcrEngine>();
            builder.Services.AddSingleton<ReceiptExtractionProcessor>();
            builder.Services.AddSingleton<IReceiptExtractionProcessor>(sp => sp.GetRequiredService<ReceiptExtractionProcessor>());
            builder.Services.AddSingleton<WorkerReadiness>();
            builder.Services.AddHostedService<ExtractionWorker>();
            builder.Services.AddHostedService<ReceiptRecoveryWorker>();
        }

    }
}
