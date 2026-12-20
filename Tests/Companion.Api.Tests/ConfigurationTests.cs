using Companion.Api.Options;
using Companion.Configuration;
using Companion.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Companion.Api.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"companion-config-{Guid.NewGuid():N}");
    private readonly PhysicalFileProvider _files;

    public ConfigurationTests()
    {
        Directory.CreateDirectory(_contentRoot);
        _files = new PhysicalFileProvider(_contentRoot);
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.json"),
            """{"Layered":"base","BaseOnly":"fallback","EnvWins":"base","CliWins":"base"}""");
    }

    [Theory]
    [InlineData("Logging:LogLevel:Default", "invalid-level")]
    [InlineData("Logging:Console:LogLevel:Microsoft", "99")]
    public void LoggingValidation_RejectsInvalidDefaultAndProviderLevels(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [key] = value,
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(configuration.ValidateCompanionLogging);
        Assert.Contains(key, error.Message);
    }

    [Fact]
    public void AllowedHostsValidation_RejectsUrl()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "https://example.test",
        }).Build();

        Assert.Contains("AllowedHosts", Assert.Throws<InvalidOperationException>(configuration.ValidateCompanionAllowedHosts).Message);
    }

    [Fact]
    public void PostgresValidation_RejectsMalformedConnectionStringWithoutLoggingCredentials()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CompanionDb"] = "Host=localhost;Password=test-private-value;Port=invalid",
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCompanionPostgres(configuration));
        Assert.Contains("ConnectionStrings:CompanionDb", error.Message);
        Assert.DoesNotContain("test-private-value", error.ToString());
    }

    [Theory]
    [InlineData("host=localhost;password=test-private-value;port=invalid", null, "RabbitMq:ConnectionString")]
    [InlineData("host=localhost;virtualHost=unexpected", "companion", "Companion-only virtual host")]
    public void RabbitMqValidation_RejectsInvalidConfigurationWithoutLoggingCredentials(
        string connectionString, string? virtualHost, string setting)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:ConnectionString"] = connectionString,
            ["RabbitMq:RequiredVirtualHost"] = virtualHost,
        });
        builder.Services.AddCompanionMessaging(builder.Configuration);
        using var host = builder.Build();

        var error = Assert.Throws<InvalidOperationException>(host.Services.ValidateCompanionMessaging);
        Assert.Contains(setting, error.Message);
        Assert.DoesNotContain("test-private-value", error.ToString());
    }

    [Theory]
    [InlineData("http://localhost:5173", true)]
    [InlineData("https://example.test/path/..", false)]
    [InlineData("https://user:password@example.test", false)]
    public void CorsValidation_RejectsInvalidOrigins(string origin, bool production)
    {
        var settings = new CorsSettings { AllowedOrigins = origin };

        var error = Assert.Throws<InvalidOperationException>(() => settings.GetAllowedOrigins(production));
        Assert.Contains("Cors:AllowedOrigins", error.Message);
        Assert.DoesNotContain(origin, error.Message);
    }

    [Fact]
    public void SeqValidation_RejectsCredentialsInTheServerUrl()
    {
        var settings = new SeqOptions { ServerUrl = "https://user:test-private-value@seq.example.test" };

        var error = Assert.Throws<InvalidOperationException>(settings.Validate);
        Assert.Contains("Seq:ServerUrl", error.Message);
        Assert.DoesNotContain("test-private-value", error.ToString());
    }

    [Fact]
    public void WorkerReadinessValidation_RejectsADirectory()
    {
        var settings = new WorkerHealthOptions { WorkerReadyFile = _contentRoot };

        Assert.Contains("Health:WorkerReadyFile", Assert.Throws<InvalidOperationException>(settings.Validate).Message);
    }

    [Fact]
    public async Task AuthRegistration_SharesTheBoundOptionsWithAuthenticationConsumers()
    {
        var builder = WebApplication.CreateBuilder();
        var key = Convert.ToBase64String(new byte[32]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:Jwt:Issuer"] = "test-issuer",
            ["Auth:Jwt:Audience"] = "test-audience",
            ["Auth:Jwt:SigningKey"] = key,
            ["Auth:Otps:Pepper"] = key,
            ["Auth:Turnstile:SecretKey"] = "test-turnstile-secret",
            ["Auth:Turnstile:RequestTimeoutSeconds"] = "4",
            ["Cors:AllowedOrigins"] = "https://example.test",
        });
        builder.Services.AddAuthenticationServices(builder.Configuration, builder.Environment);
        await using var app = builder.Build();

        var auth = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
        Assert.Same(auth, app.Services.GetRequiredService<AuthOptions>());
        Assert.Equal("test-turnstile-secret", auth.Turnstile.SecretKey);
        Assert.Equal(4, auth.Turnstile.RequestTimeoutSeconds);
    }

    [Theory]
    [InlineData("development", "Development")]
    [InlineData("staging", "Staging")]
    [InlineData("production", "Production")]
    [InlineData("Testing", "Testing")]
    public void EnvironmentFile_OverridesDefaults_WhilePreservingOtherDefaultValues(string environmentName, string fileEnvironment)
    {
        File.WriteAllText(Path.Combine(_contentRoot, $"appsettings.{fileEnvironment}.json"),
            """{"Layered":"environment"}""");
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
            .AddCompanionAppSettings(EnvironmentFor(environmentName)).Build();

        Assert.Equal("environment", configuration["Layered"]);
        Assert.Equal("fallback", configuration["BaseOnly"]);
    }

    [Theory]
    [InlineData("Development", "local")]
    [InlineData("Production", "base")]
    public void PrivateDevelopmentOverrides_AreDevelopmentOnly(string environmentName, string expected)
    {
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.Development.json"),
            """{"Layered":"shared-development"}""");
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.Development.Local.json"),
            """{"Layered":"local"}""");

        using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
            .AddCompanionAppSettings(EnvironmentFor(environmentName)).Build();

        Assert.Equal(expected, configuration["Layered"]);
    }

    [Fact]
    public void PrivateDevelopmentOverrides_WinOverCaseInsensitiveHostDefaults()
    {
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.development.json"),
            """{"Layered":"host-development"}""");
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.Development.Local.json"),
            """{"Layered":"local"}""");
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = _contentRoot,
            EnvironmentName = "development",
        });
        using var configuration = builder.Configuration;
        configuration.AddCompanionAppSettings(builder.Environment);

        Assert.Equal("local", configuration["Layered"]);
    }

    [Fact]
    public void MissingEnvironmentFile_IsOptional()
    {
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
            .AddCompanionAppSettings(EnvironmentFor("Development")).Build();
        Assert.Equal("base", configuration["Layered"]);
    }

    [Fact]
    public void MissingDefaultFile_FailsWithTheMissingFilename()
    {
        File.Delete(Path.Combine(_contentRoot, "appsettings.json"));
        var exception = Assert.Throws<FileNotFoundException>(() => new ConfigurationBuilder()
            .AddCompanionAppSettings(EnvironmentFor("Development")).Build());
        Assert.Contains("appsettings.json", exception.Message);
    }

    [Fact]
    public void EnvironmentVariablesAndCommandLine_OverrideJson_EvenWhenRegisteredBeforeTheExtension()
    {
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.Development.json"),
            """{"EnvWins":"environment-file","CliWins":"environment-file"}""");
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.Development.Local.json"),
            """{"EnvWins":"local-file","CliWins":"local-file"}""");
        var prefix = $"COMPANION_CONFIG_TEST_{Guid.NewGuid():N}_";
        Environment.SetEnvironmentVariable(prefix + "EnvWins", "environment-variable");
        Environment.SetEnvironmentVariable(prefix + "CliWins", "environment-variable");
        try
        {
            using var configuration = (ConfigurationRoot)new ConfigurationBuilder()
                .AddEnvironmentVariables(prefix)
                .AddCommandLine(["--CliWins=command-line"])
                .AddCompanionAppSettings(EnvironmentFor("Development")).Build();
            Assert.Equal("environment-variable", configuration["EnvWins"]);
            Assert.Equal("command-line", configuration["CliWins"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "EnvWins", null);
            Environment.SetEnvironmentVariable(prefix + "CliWins", null);
        }
    }

    [Fact]
    public void HostDefaults_AreReused_WithoutDuplicatingSourcesOrOverridingHostSettings()
    {
        File.WriteAllText(Path.Combine(_contentRoot, "appsettings.Development.json"),
            """{"Layered":"environment"}""");
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = _contentRoot,
            EnvironmentName = "Development",
            Args = ["--Layered=command-line"],
        });
        using var configuration = builder.Configuration;
        var count = configuration.Sources.Count;
        configuration.AddCompanionAppSettings(builder.Environment);
        configuration.AddCompanionAppSettings(builder.Environment);

        Assert.Equal(count + 1, configuration.Sources.Count);
        Assert.Equal("command-line", configuration["Layered"]);
    }

    [Fact]
    public void ProductionSecrets_LoadSharedAndServiceValues_BelowEnvironmentOverrides()
    {
        var secretsPath = Path.Combine(_contentRoot, "secret.json");
        File.WriteAllText(secretsPath, """
            {
                "Shared": { "Layered": "shared", "SharedOnly": "shared", "Database": { "ApplyMigrationsOnStartup": true } },
                "Api": { "Layered": "api-secret", "ApiOnly": "api-secret" },
                "Extraction": { "Layered": "extraction-secret", "ExtractionOnly": "extraction-secret" }
            }
            """);
        var previousPath = Environment.GetEnvironmentVariable("SECRETS_FILE_PATH");
        var prefix = $"COMPANION_CONFIG_TEST_{Guid.NewGuid():N}_";
        var migrationSetting = prefix + "Database__ApplyMigrationsOnStartup";
        Environment.SetEnvironmentVariable("SECRETS_FILE_PATH", secretsPath);
        Environment.SetEnvironmentVariable(migrationSetting, "false");
        try
        {
            var production = EnvironmentFor("production");
            using var config = (ConfigurationRoot)new ConfigurationBuilder()
                .AddEnvironmentVariables(prefix)
                .AddCompanionAppSettings(production)
                .AddCompanionProductionSecrets(production, "Api")
                .Build();

            Assert.Equal("api-secret", config["Layered"]);
            Assert.Equal("shared", config["SharedOnly"]);
            Assert.Equal("false", config["Database:ApplyMigrationsOnStartup"]);
            Assert.Null(config["ExtractionOnly"]);
            Assert.Null(config["Api:ApiOnly"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SECRETS_FILE_PATH", previousPath);
            Environment.SetEnvironmentVariable(migrationSetting, null);
        }
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    [InlineData("Testing")]
    public void ProductionSecrets_AreIgnoredOutsideProduction_EvenIfExplicitlyMounted(string environmentName)
    {
        var secretsPath = Path.Combine(_contentRoot, "secret.json");
        File.WriteAllText(secretsPath, """{"Api":{"Layered":"production-only"}}""");
        var previousPath = Environment.GetEnvironmentVariable("SECRETS_FILE_PATH");
        Environment.SetEnvironmentVariable("SECRETS_FILE_PATH", secretsPath);
        try
        {
            var environment = EnvironmentFor(environmentName);
            using var config = (ConfigurationRoot)new ConfigurationBuilder()
                .AddCompanionAppSettings(environment)
                .AddCompanionProductionSecrets(environment, "Api")
                .Build();

            Assert.Equal("base", config["Layered"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SECRETS_FILE_PATH", previousPath);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"Api":{"Secret":"private-value",}} invalid""")]
    public void ProductionSecrets_RejectAnUnavailableOrMalformedMountWithoutPrintingValues(string? contents)
    {
        var secretsPath = Path.Combine(_contentRoot, "secret.json");
        if (contents is not null)
            File.WriteAllText(secretsPath, contents);
        var previousPath = Environment.GetEnvironmentVariable("SECRETS_FILE_PATH");
        Environment.SetEnvironmentVariable("SECRETS_FILE_PATH", secretsPath);
        try
        {
            var production = EnvironmentFor("Production");
            var error = Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder()
                .AddCompanionAppSettings(production)
                .AddCompanionProductionSecrets(production, "Api"));
            Assert.Contains("SECRETS_FILE_PATH", error.Message);
            Assert.DoesNotContain("private-value", error.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SECRETS_FILE_PATH", previousPath);
        }
    }

    private IHostEnvironment EnvironmentFor(string environmentName) => new TestEnvironment
    {
        EnvironmentName = environmentName,
        ContentRootPath = _contentRoot,
        ContentRootFileProvider = _files,
    };

    public void Dispose()
    {
        _files.Dispose();
        Directory.Delete(_contentRoot, recursive: true);
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "ConfigurationTests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
