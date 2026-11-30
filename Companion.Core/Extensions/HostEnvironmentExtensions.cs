using Microsoft.Extensions.Hosting;

namespace Companion.Core.Extensions;

public static class HostEnvironmentExtensions
{
    /// <summary>Checks the configured host environment using a case-insensitive comparison.</summary>
    public static bool IsCompanionEnvironment(this IHostEnvironment environment, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        return environment.IsEnvironment(environmentName);
    }
}
