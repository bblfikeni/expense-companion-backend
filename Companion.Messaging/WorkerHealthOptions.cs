namespace Companion.Messaging;

public sealed class WorkerHealthOptions
{
    public const string SectionName = "Health";

    public string? WorkerReadyFile { get; set; }

    public void Validate()
    {
        if (string.IsNullOrEmpty(WorkerReadyFile))
            return;

        try
        {
            if (!string.IsNullOrEmpty(Path.GetFileName(WorkerReadyFile)) &&
                !Directory.Exists(Path.GetFullPath(WorkerReadyFile)))
                return;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Report the setting name without the configured path.
        }

        throw new InvalidOperationException("Health:WorkerReadyFile must be a valid file path.");
    }
}
