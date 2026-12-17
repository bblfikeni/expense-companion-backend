namespace Companion.Notification;

public static class NotificationDiscordServiceCollectionExtensions
{
    public static IServiceCollection AddNotificationDiscord(this IServiceCollection services, IHostEnvironment environment)
    {
        services.AddOptions<DiscordOptions>()
            .BindConfiguration("Discord")
            .Validate(options => Enum.IsDefined(options.Mode), "Discord:Mode must be Disabled or Enabled.")
            .Validate(options => options.Mode == DiscordMode.Disabled ||
                (Uri.TryCreate(options.WebhookUrl, UriKind.Absolute, out var uri) &&
                 uri.UserInfo.Length == 0 &&
                 uri.Fragment.Length == 0 &&
                 (uri.Scheme == Uri.UriSchemeHttps ||
                  (environment.IsDevelopment() && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))),
                "Discord:WebhookUrl must be an absolute HTTPS URL without credentials or a fragment. Development also supports loopback HTTP.")
            .Validate(options => options.Mode == DiscordMode.Disabled ||
                string.IsNullOrEmpty(options.AuthToken) ||
                !options.AuthToken.Any(character => character is < '!' or > '~'),
                "Discord:AuthToken must contain only visible ASCII characters.")
            .ValidateOnStart();

        services.AddSingleton<DiscordDeliveryQueue>();
        services.AddSingleton<INotificationDeliveryReporter>(provider => provider.GetRequiredService<DiscordDeliveryQueue>());
        services.AddHostedService<DiscordService>();
        return services;
    }
}
