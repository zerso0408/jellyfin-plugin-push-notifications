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

    private List<(Guid UserId, string Token)> ReadTokens(string method, Guid? userId)
    {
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
