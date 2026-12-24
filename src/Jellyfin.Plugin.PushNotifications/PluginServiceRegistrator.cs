using Jellyfin.Plugin.PushNotifications.Alerts;
using Jellyfin.Plugin.PushNotifications.History;
using Jellyfin.Plugin.PushNotifications.Push;
using Jellyfin.Plugin.PushNotifications.Requests;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PushNotifications;

/// <summary>
/// Registers plugin services into the Jellyfin service provider.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient(ExpoPushClient.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-Plugin-PushNotifications/2.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        serviceCollection.AddHttpClient(SeerrClient.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-Plugin-PushNotifications/2.0");
            client.Timeout = TimeSpan.FromSeconds(20);
        });

        serviceCollection.AddSingleton<SentLog>();
        serviceCollection.AddSingleton<NotificationHistory>();
        serviceCollection.AddSingleton<StreamyfinDevices>();
        serviceCollection.AddSingleton<JellyTvPush>();
        serviceCollection.AddSingleton<ExpoPushClient>();
        serviceCollection.AddSingleton<NotificationSender>();
        serviceCollection.AddSingleton<SeerrClient>();
        serviceCollection.AddSingleton<RequestMatcher>();
        serviceCollection.AddSingleton<WatchlistIndex>();
        serviceCollection.AddSingleton<AlertEvaluator>();
        serviceCollection.AddSingleton<AlertDispatcher>();
        serviceCollection.AddHostedService<LibraryWatcher>();
        serviceCollection.AddHostedService<SeerrRequestWatcher>();
    }
}
