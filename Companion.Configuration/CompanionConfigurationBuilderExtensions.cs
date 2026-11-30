using Companion.Core.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;

namespace Companion.Configuration;

public static class CompanionConfigurationBuilderExtensions
{
    private static readonly string[] StandardEnvironments =
        [Environments.Development, Environments.Staging, Environments.Production];

    /// <summary>
    /// Loads appsettings.json and optional appsettings.{EnvironmentName}.json
    /// from the host's content root. Development can also load a private local
    /// override. Existing host defaults are reused; later
    /// providers such as user secrets, environment variables and command-line
    /// arguments retain their precedence over these files.
    /// </summary>
    public static IConfigurationBuilder AddCompanionAppSettings(
        this IConfigurationBuilder configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(environment.EnvironmentName);

        var defaults = FindJsonSource(configuration, "appsettings.json");
        if (defaults is null)
        {
            defaults = CreateJsonSource(environment, "appsettings.json", optional: false);
            configuration.Sources.Insert(0, defaults);
        }

        var environmentName = StandardEnvironments.FirstOrDefault(environment.IsCompanionEnvironment)
            ?? environment.EnvironmentName;
        var environmentFile = $"appsettings.{environmentName}.json";
        var hostEnvironmentSettings = FindJsonSource(configuration, $"appsettings.{environment.EnvironmentName}.json");
        var environmentSettings = FindJsonSource(configuration, environmentFile);
        if (environmentSettings is null)
        {
            environmentSettings = CreateJsonSource(environment, environmentFile, optional: true);
            configuration.Sources.Insert(configuration.Sources.IndexOf(defaults) + 1, environmentSettings);
        }

        const string developmentLocalFile = "appsettings.Development.Local.json";
        if (environmentName == Environments.Development && FindJsonSource(configuration, developmentLocalFile) is null)
        {
            var lastEnvironmentSettings = hostEnvironmentSettings ?? environmentSettings;
            configuration.Sources.Insert(configuration.Sources.IndexOf(lastEnvironmentSettings) + 1,
                CreateJsonSource(environment, developmentLocalFile, optional: true));
        }

        return configuration;
    }

    private static JsonConfigurationSource? FindJsonSource(IConfigurationBuilder configuration, string path)
        => configuration.Sources.OfType<JsonConfigurationSource>()
            .FirstOrDefault(source => string.Equals(source.Path, path, StringComparison.Ordinal));

    private static JsonConfigurationSource CreateJsonSource(IHostEnvironment environment, string path, bool optional)
        => new()
        {
            FileProvider = environment.ContentRootFileProvider,
            Path = path,
            Optional = optional,
            ReloadOnChange = true,
        };

    /// <summary>
    /// Adds secrets file(s) to the configuration provider pipeline.
    /// Precedence (lowest to highest):
    ///   - Production: single explicit path /app/secrets.json (configurable via SECRETS_FILE_PATH env var),
    ///     fails startup if missing/unreadable.
    ///   - Development: backend/Secrets/secrets.json (upward search, optional),
    ///     plus backend/Secrets/secrets.{Environment}.json if it exists.
    ///   - Environment variables and command-line arguments (added by the host pipeline)
    ///     always take precedence over these secret file providers.
    /// </summary>
    public static IConfigurationBuilder AddEnvironmentSecrets(
        this IConfigurationBuilder configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        string envName = environment.EnvironmentName;

        if (environment.IsCompanionEnvironment(Environments.Production))
        {
            // Production: load only the explicit path /app/secrets.json
            string? secretsPath = Environment.GetEnvironmentVariable("SECRETS_FILE_PATH");
            if (string.IsNullOrWhiteSpace(secretsPath))
            {
                secretsPath = "/app/secrets.json";
            }

            if (!File.Exists(secretsPath))
            {
                throw new InvalidOperationException(
                    $"Secrets file not found at '{secretsPath}'. " +
                    "Set the SECRETS_FILE_PATH environment variable to point to a valid secrets file, " +
                    "or ensure /app/secrets.json is mounted when running in Docker.");
            }

            // Note: File permission checks are omitted because File.IsReadable is not available
            // on all platforms/.NET versions. The file is assumed readable if it exists.

            var productionSecrets = new JsonConfigurationSource
            {
                Path = secretsPath,
                Optional = false,
            };
            productionSecrets.ResolveFileProvider();

            var settings = FindJsonSource(configuration, $"appsettings.{envName}.json")
                ?? FindJsonSource(configuration, "appsettings.Production.json")
                ?? FindJsonSource(configuration, "appsettings.json");
            var index = settings is null ? 0 : configuration.Sources.IndexOf(settings) + 1;
            configuration.Sources.Insert(index, productionSecrets);
        }
        else
        {
            // Development (or any non-production environment)
            string? devSecretsPath = FindUpwardSecrets(environment.ContentRootPath, "secrets.json");
            if (devSecretsPath != null && File.Exists(devSecretsPath))
            {
                configuration.Sources.Add(new JsonConfigurationSource
                {
                    Path = devSecretsPath,
                    Optional = true,
                });
            }

            // Also try secrets.{Environment}.json if it exists in the same directory
            if (devSecretsPath != null)
            {
                string envSpecificPath = Path.Combine(
                    Directory.GetParent(devSecretsPath)?.FullName ?? "",
                    $"secrets.{envName}.json");
                if (File.Exists(envSpecificPath))
                {
                    configuration.Sources.Add(new JsonConfigurationSource
                    {
                        Path = envSpecificPath,
                        Optional = true,
                    });
                }
            }
        }

        return configuration;
    }

    /// <summary>
    /// Searches upward from the given root path for a secrets file named <paramref name="fileName"/>.
    /// Returns the first match found by traversing parent directories.
    /// </summary>
    private static string? FindUpwardSecrets(string root, string fileName)
    {
        var dir = root;
        while (true)
        {
            var path = Path.Combine(dir, fileName);
            if (File.Exists(path))
            {
                return path;
            }
            var parent = Directory.GetParent(dir);
            if (parent is null || parent.FullName == dir)
            {
                break; // reached filesystem root
            }
            dir = parent.FullName;
        }
        return null;
    }
}
