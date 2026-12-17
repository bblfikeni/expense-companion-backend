using Companion.Data.Repositories;

namespace Companion.Extraction;

internal sealed class ExtractionDatabaseProbe(ExtractionAccessRepository repository)
{
    public async Task<int> CheckAsync(string connectionString)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        if (await repository.HasRequiredAccessAsync(connectionString, timeout.Token))
            return 0;

        Console.Error.WriteLine("Extraction PostgreSQL access check failed or timed out.");
        return 1;
    }
}
