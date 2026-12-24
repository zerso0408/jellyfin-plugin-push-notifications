using System.Collections;
using System.Reflection;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Push;

/// <summary>
/// Reads the Expo push tokens that the Streamyfin app registers with the Streamyfin plugin
/// (<c>POST /Streamyfin/device</c>). Uses reflection on <c>StreamyfinPlugin.Instance.Database</c>,
/// so there is no compile-time dependency on a particular Streamyfin plugin version.
/// </summary>
public sealed class StreamyfinDevices
{
    /// <summary>Id of the Streamyfin plugin.</summary>
    public static readonly Guid StreamyfinPluginId = Guid.Parse("1e9e5d38-6e67-4615-8719-e98a5c34f004");

    private readonly IPluginManager _pluginManager;
    private readonly ILogger<StreamyfinDevices> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamyfinDevices"/> class.
    /// </summary>
    public StreamyfinDevices(IPluginManager pluginManager, ILogger<StreamyfinDevices> logger)
    {
        _pluginManager = pluginManager;
        _logger = logger;
    }

    /// <summary>Gets the installed Streamyfin plugin version, or null when it is missing or not running.</summary>
    public string? StreamyfinVersion =>
        _pluginManager.Plugins.FirstOrDefault(p => p.Id == StreamyfinPluginId && p.Instance is not null)?.Version.ToString();

    /// <summary>Gets the push tokens of all Streamyfin devices the user is signed in on.</summary>
    public IReadOnlyList<string> GetTokens(Guid userId) =>
        ReadTokens("GetUserDeviceTokens", userId).Select(t => t.Token).Distinct().ToList();

    /// <summary>Gets (userId, token) for every registered Streamyfin device.</summary>
    public IReadOnlyList<(Guid UserId, string Token)> GetAllDevices() => ReadTokens("GetAllDeviceTokens", null);

    /// <summary>
    /// Name of the surface JellyMax Core (the Streamyfin fork) keeps stable for this plugin.
    /// </summary>
    private const string BridgeTypeName = "Jellyfin.Plugin.Streamyfin.JellyMax.JellyMaxBridge";

    /// <summary>Gets a value indicating whether the installed Streamyfin plugin offers the stable bridge.</summary>
    public bool HasBridge =>
        _pluginManager.Plugins.FirstOrDefault(p => p.Id == StreamyfinPluginId && p.Instance is not null)
            ?.Instance?.GetType().Assembly.GetType(BridgeTypeName) is not null;

    /// <summary>
    /// Tells JellyMax Core that Expo no longer knows these tokens. Does nothing against the
    /// official Streamyfin plugin, which has no such member.
    /// </summary>
    public int RemoveTokens(IReadOnlyCollection<string> tokens)
    {
        try
        {
            var bridge = _pluginManager.Plugins.FirstOrDefault(p => p.Id == StreamyfinPluginId && p.Instance is not null)
                ?.Instance?.GetType().Assembly.GetType(BridgeTypeName);
            var method = bridge?.GetMethod("RemoveTokens", new[] { typeof(IReadOnlyCollection<string>) });
            return method?.Invoke(null, new object[] { tokens }) is int removed ? removed : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PushNotifications: could not tell JellyMax Core about dead tokens.");
            return 0;
        }
    }

    // The stable bridge first: its names are pinned by a test in JellyMax Core. The official
    // plugin and old forks have none, and fall through to the reflection on the database below.
    private List<(Guid UserId, string Token)>? ReadFromBridge(Guid? userId)
    {
        var instance = _pluginManager.Plugins
            .FirstOrDefault(p => p.Id == StreamyfinPluginId && p.Instance is not null)?.Instance;
        var bridge = instance?.GetType().Assembly.GetType(BridgeTypeName);
        if (bridge is null)
        {
            return null;
        }

        var version = bridge.GetField("ApiVersion", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue();
        if (version is not int v || v != 1)
        {
            _logger.LogWarning("PushNotifications: JellyMax Core offers bridge version {Version}, this plugin speaks 1.", version);
            return null;
        }

        var method = userId is null
            ? bridge.GetMethod("GetAllDevices", Type.EmptyTypes)
            : bridge.GetMethod("GetDevices", new[] { typeof(Guid) });
        if (method?.Invoke(null, userId is null ? Array.Empty<object>() : new object[] { userId.Value }) is not IEnumerable rows)
        {
            return null;
        }

        var result = new List<(Guid, string)>();
        foreach (var row in rows)
        {
            var type = row.GetType();
            var token = type.GetProperty("Token")?.GetValue(row) as string;
            var owner = type.GetProperty("UserId")?.GetValue(row) is Guid g ? g : Guid.Empty;
            if (!string.IsNullOrWhiteSpace(token))
            {
                result.Add((owner, token));
            }
        }

        return result;
    }

    private List<(Guid UserId, string Token)> ReadTokens(string method, Guid? userId)
    {
        try
        {
            if (ReadFromBridge(userId) is { } viaBridge)
            {
                return viaBridge;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: the JellyMax Core bridge failed, trying the database.");
        }

        var result = new List<(Guid, string)>();
        try
        {
            var instance = _pluginManager.Plugins
                .FirstOrDefault(p => p.Id == StreamyfinPluginId && p.Instance is not null)?.Instance;
            if (instance is null)
            {
                return result;
            }

            var database = instance.GetType().GetProperty("Database", BindingFlags.Public | BindingFlags.Instance)?.GetValue(instance);
            if (database is null)
            {
                _logger.LogWarning("PushNotifications: the Streamyfin plugin has no device database (unsupported version?).");
                return result;
            }

            var args = userId is null ? Array.Empty<object>() : new object[] { userId.Value };
            var types = userId is null ? Type.EmptyTypes : new[] { typeof(Guid) };
            var getter = database.GetType().GetMethod(method, types);
            if (getter?.Invoke(database, args) is not IEnumerable rows)
            {
                _logger.LogWarning("PushNotifications: Streamyfin method {Method} not found (unsupported version?).", method);
                return result;
            }

            foreach (var row in rows)
            {
                var type = row.GetType();
                var token = type.GetProperty("Token")?.GetValue(row) as string;
                var owner = type.GetProperty("UserId")?.GetValue(row) is Guid g ? g : Guid.Empty;
                if (!string.IsNullOrWhiteSpace(token))
                {
                    result.Add((owner, token));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PushNotifications: could not read Streamyfin device tokens.");
        }

        return result;
    }
}
