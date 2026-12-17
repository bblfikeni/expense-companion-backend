namespace Companion.Notification;

internal sealed class DiscordOptions
{
    public DiscordMode Mode { get; set; } = DiscordMode.Disabled;
    public string WebhookUrl { get; set; } = string.Empty;
    public string AuthToken { get; set; } = string.Empty;
}

internal enum DiscordMode
{
    Disabled,
    Enabled
}
