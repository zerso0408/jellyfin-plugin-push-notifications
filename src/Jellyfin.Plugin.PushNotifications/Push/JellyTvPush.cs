using System.Collections;
using System.Reflection;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Push;

/// <summary>
/// Sends notifications through the JellyTV plugin (Apple push via the JellyTV relay).
/// <para>
/// Everything goes through reflection, so there is no compile-time dependency on a JellyTV version:
/// <list type="bullet">
///   <item><c>JellyTVPushService.SendCustomAsync(string title, string body, IEnumerable&lt;string&gt; userIds)</c>
///         (a singleton in Jellyfin's service container) sends to all devices of the given users.
///         It does not look at the users' JellyTV notification preferences.</item>
///   <item><c>JellyTVUserStore.GetTokensForUsers(IEnumerable&lt;string&gt;)</c> (static) is only used
///         to count a user's devices.</item>
/// </list>
/// Checked against JellyTV 0.8.0.0.
/// </para>
/// </summary>
public sealed class JellyTvPush
{
    /// <summary>Id of the JellyTV plugin.</summary>
    public static readonly Guid JellyTvPluginId = Guid.Parse("6e2f3159-1f9e-4972-b70c-8a076905f2b3");

    private const string PushServiceType = "Jellyfin.Plugin.JellyTV.Services.JellyTVPushService";
    private const string UserStoreType = "Jellyfin.Plugin.JellyTV.Services.JellyTVUserStore";
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private readonly IPluginManager _pluginManager;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<JellyTvPush> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyTvPush"/> class.
    /// </summary>
    public JellyTvPush(IPluginManager pluginManager, IServiceProvider serviceProvider, ILogger<JellyTvPush> logger)
    {
        _pluginManager = pluginManager;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>Gets the installed JellyTV plugin version, or null when it is missing or not running.</summary>
    public string? JellyTvVersion => FindPlugin()?.Version.ToString();

    /// <summary>Counts the JellyTV devices of a user. 0 when JellyTV is missing or unreadable.</summary>
    public int CountDevices(Guid userId)
    {
        try
        {
            var assembly = FindAssembly();
            var getter = assembly?.GetType(UserStoreType)?.GetMethod("GetTokensForUsers", AnyStatic, new[] { typeof(IEnumerable<string>) });
            if (getter?.Invoke(null, new object[] { new[] { userId.ToString("N") } }) is IEnumerable tokens)
            {
                return tokens.Cast<object>().Count();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PushNotifications: could not count JellyTV devices.");
        }

        return 0;
    }

    /// <summary>Sends a notification to all JellyTV devices of the user. Returns false when JellyTV is unavailable.</summary>
    public async Task<bool> SendAsync(Guid userId, string title, string body)
    {
        try
        {
            var assembly = FindAssembly();
            var type = assembly?.GetType(PushServiceType);
            if (type is null)
            {
                return false;
            }

            var service = _serviceProvider.GetService(type);
            var send = type.GetMethod("SendCustomAsync", new[] { typeof(string), typeof(string), typeof(IEnumerable<string>) });
            if (service is null || send is null)
            {
                _logger.LogWarning("PushNotifications: JellyTV push service not found (unsupported JellyTV version?).");
                return false;
            }

            if (send.Invoke(service, new object[] { title, body, new[] { userId.ToString("N") } }) is Task task)
            {
                await task.ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PushNotifications: sending through JellyTV failed.");
            return false;
        }
    }

    private LocalPlugin? FindPlugin() =>
        _pluginManager.Plugins.FirstOrDefault(p => p.Id == JellyTvPluginId && p.Instance is not null);

    private Assembly? FindAssembly() => FindPlugin()?.Instance?.GetType().Assembly;
}
