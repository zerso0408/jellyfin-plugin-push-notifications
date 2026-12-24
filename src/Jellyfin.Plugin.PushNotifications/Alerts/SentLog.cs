using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Alerts;

/// <summary>
/// Remembers which user was told about which episode, so a library rescan or a replaced file
/// (better quality, new item id) does not notify twice. Keyed by series + season + episode number,
/// not by item id. Entries older than a year are dropped.
/// </summary>
public sealed class SentLog
{
    private static readonly TimeSpan s_keep = TimeSpan.FromDays(365);
    private readonly ConcurrentDictionary<string, DateTime> _entries = new();
    private readonly object _fileLock = new();
    private readonly string _path;
    private readonly ILogger<SentLog> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SentLog"/> class.
    /// </summary>
    public SentLog(IApplicationPaths paths, ILogger<SentLog> logger)
    {
        _logger = logger;
        var dir = Path.Combine(paths.PluginConfigurationsPath, "PushNotifications");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "sent.json");

        // Next Episode Alerts kept the same file under its own folder name.
        var legacy = Path.Combine(paths.PluginConfigurationsPath, "NextEpisodeAlerts", "sent.json");
        if (!File.Exists(_path) && File.Exists(legacy))
        {
            try
            {
                File.Copy(legacy, _path);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "PushNotifications: could not take over {Path}.", legacy);
            }
        }

        Load();
    }

    /// <summary>Returns true when the user was already notified about this episode.</summary>
    public bool WasSent(Guid userId, Episode episode) => _entries.ContainsKey(Key(userId, episode));

    /// <summary>Returns true when the given key (e.g. a Seerr request) was already notified.</summary>
    public bool WasSent(string key) => _entries.ContainsKey(key);

    /// <summary>Records that the user was notified about these episodes and saves the log.</summary>
    public void MarkSent(Guid userId, IEnumerable<Episode> episodes) =>
        MarkSent(episodes.Select(e => Key(userId, e)));

    /// <summary>Records the given keys as notified and saves the log.</summary>
    public void MarkSent(IEnumerable<string> keys)
    {
        var now = DateTime.UtcNow;
        foreach (var key in keys)
        {
            _entries[key] = now;
        }

        Save();
    }

    private static string Key(Guid userId, Episode e) =>
        e.ParentIndexNumber is not null && e.IndexNumber is not null
            ? string.Format(CultureInfo.InvariantCulture, "{0:N}:{1:N}:{2}:{3}", userId, e.SeriesId, e.ParentIndexNumber, e.IndexNumber)
            : string.Format(CultureInfo.InvariantCulture, "{0:N}:{1:N}", userId, e.Id);

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var data = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(_path));
            var cutoff = DateTime.UtcNow - s_keep;
            foreach (var (key, when) in data ?? new())
            {
                if (when > cutoff)
                {
                    _entries[key] = when;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: could not read {Path}; starting with an empty log.", _path);
        }
    }

    private void Save()
    {
        try
        {
            var cutoff = DateTime.UtcNow - s_keep;
            foreach (var old in _entries.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
            {
                _entries.TryRemove(old, out _);
            }

            lock (_fileLock)
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
                File.Move(tmp, _path, true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: could not write {Path}.", _path);
        }
    }
}
