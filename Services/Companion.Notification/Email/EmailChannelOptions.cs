namespace Companion.Notification;

internal sealed class EmailChannelOptions
{
    public const string SectionName = "Channels:Email";

    public bool Enabled { get; set; } = true;
    public string? PickupDirectory { get; set; }
}
