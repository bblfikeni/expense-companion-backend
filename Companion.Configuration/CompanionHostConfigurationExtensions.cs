using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Companion.Configuration;

public static class CompanionHostConfigurationExtensions
{
    public static void ValidateCompanionLogging(this IConfiguration configuration)
    {
        var logging = configuration.GetSection("Logging");
        ValidateLogLevels(logging.GetSection("LogLevel"));
        foreach (var provider in logging.GetChildren())
            ValidateLogLevels(provider.GetSection("LogLevel"));
    }

    public static void ValidateCompanionAllowedHosts(this IConfiguration configuration)
    {
        var settings = configuration.Get<WebHostSettings>();
        if (string.IsNullOrWhiteSpace(settings?.AllowedHosts))
            return;

        foreach (var host in settings.AllowedHosts.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (host == "*")
                continue;

            var name = host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host;
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown)
                throw new InvalidOperationException("AllowedHosts must contain semicolon-separated host names, IP addresses or wildcard hosts.");
        }
    }

    private static void ValidateLogLevels(IConfigurationSection section)
    {
        var levels = section.Get<Dictionary<string, string?>>();
        if (levels is null)
            return;

        foreach (var (category, level) in levels)
        {
            if (!Enum.TryParse<LogLevel>(level, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                throw new InvalidOperationException($"{section.Path}:{category} must specify a valid logging level.");
        }
    }

    private sealed class WebHostSettings
    {
        public string? AllowedHosts { get; set; }
    }
}
