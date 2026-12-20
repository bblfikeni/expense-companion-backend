using Companion.Core.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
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
    /// Loads the shared and service-specific sections of the explicitly mounted
    /// production secret file, before environment and command-line overrides.
    /// </summary>
    public static IConfigurationBuilder AddCompanionProductionSecrets(
        this IConfigurationBuilder configuration,
        IHostEnvironment environment,
        string service)
    {
        if (!environment.IsCompanionEnvironment(Environments.Production))
            return configuration;

        var path = Environment.GetEnvironmentVariable("SECRETS_FILE_PATH");
        if (string.IsNullOrWhiteSpace(path))
            return configuration;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("SECRETS_FILE_PATH must be an absolute path.");

        try
        {
            using var stream = File.OpenRead(path);
            using var secrets = (ConfigurationRoot)new ConfigurationBuilder().AddJsonStream(stream).Build();
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var section in new[] { "Shared", service })
            {
                foreach (var (key, value) in secrets.GetSection(section).AsEnumerable(makePathsRelative: true))
                {
                    if (key.Length > 0 && value is not null)
                        values[key] = value;
                }
            }

            var settings = FindJsonSource(configuration, $"appsettings.{environment.EnvironmentName}.json")
                ?? FindJsonSource(configuration, "appsettings.Production.json")
                ?? FindJsonSource(configuration, "appsettings.json");
            var index = settings is null ? 0 : configuration.Sources.IndexOf(settings) + 1;
            configuration.Sources.Insert(index, new MemoryConfigurationSource { InitialData = values });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("Could not read a valid production secret.json from SECRETS_FILE_PATH.");
        }

        return configuration;
    }
}
