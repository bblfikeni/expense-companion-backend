using Microsoft.Extensions.Configuration;

namespace Companion.Messaging;

public sealed class WorkerReadiness(IConfiguration configuration) : IDisposable
{
    private readonly string? path = configuration["Health:WorkerReadyFile"];
    private bool marked;

    public WorkerReadiness MarkSubscribed()
    {
        if (!string.IsNullOrEmpty(path))
        {
            File.WriteAllText(path, string.Empty);
            marked = true;
        }

        return this;
    }

    public void Dispose()
    {
        if (marked && path is not null)
        {
            File.Delete(path);
            marked = false;
        }
    }
}
