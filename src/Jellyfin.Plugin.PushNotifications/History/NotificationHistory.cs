using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.History;

/// <summary>One sent notification.</summary>
public sealed class HistoryEntry
{
    /// <summary>Gets or sets when it was sent (UTC).</summary>
    public DateTime Time { get; set; }

    /// <summary>Gets or sets the Jellyfin user id.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the user name at the time of sending.</summary>
    public string User { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the kind: "Episode", "Request", "RequestApproved", "RequestDeclined",
    /// "NewRequest", "Watchlist" or "Test".
    /// </summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the body.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Gets or sets the tap data the notification carried, so the app's list opens the same page.</summary>
    public Dictionary<string, string?> Data { get; set; } = new();

    /// <summary>Gets or sets the number of Streamyfin devices addressed.</summary>
    public int StreamyfinDevices { get; set; }

    /// <summary>Gets or sets the number of Streamyfin devices Expo accepted.</summary>
    public int StreamyfinDelivered { get; set; }

    /// <summary>Gets or sets the number of JellyTV devices addressed.</summary>
    public int JellyTvDevices { get; set; }

    /// <summary>Gets or sets a value indicating whether JellyTV accepted the notification.</summary>
    public bool JellyTvSent { get; set; }
}

/// <summary>
/// Keeps a history of sent notifications in <c>plugins/configurations/PushNotifications/history.json</c>.
/// Entries older than <c>HistoryDays</c> (default 30) are deleted automatically. Beside it,
/// <c>seen.json</c> holds when each user last opened the app's list, which the number on the
/// app icon counts from.
/// </summary>
public sealed class NotificationHistory
{
    private const int MaxEntries = 10000;
    private readonly List<HistoryEntry> _entries = new();
    private readonly object _lock = new();
    private readonly Dictionary<Guid, DateTime> _seen = new();
    private readonly string _path;
    private readonly string _seenPath;
    private readonly ILogger<NotificationHistory> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationHistory"/> class.
    /// </summary>
    public NotificationHistory(IApplicationPaths paths, ILogger<NotificationHistory> logger)
    {
        _logger = logger;
        var dir = Path.Combine(paths.PluginConfigurationsPath, "PushNotifications");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "history.json");
        _seenPath = Path.Combine(dir, "seen.json");
        Load();
        LoadSeen();
    }

    /// <summary>Notes that the user opened the app's list now: everything sent so far is seen.</summary>
    public void MarkSeen(Guid userId)
    {
        lock (_lock)
        {
            _seen[userId] = DateTime.UtcNow;
            SaveSeen();
        }
    }

    /// <summary>
    /// How many notifications the user was sent since last opening the app's list, as the list
    /// counts them: tests left out. Before any visit everything kept counts.
    /// </summary>
    public int CountUnseen(Guid userId)
    {
        lock (_lock)
        {
            var seen = _seen.TryGetValue(userId, out var time) ? time : DateTime.MinValue;
            return _entries.Count(e => e.UserId == userId && e.Kind != "Test" && e.Time > seen);
        }
    }

    /// <summary>Adds entries and saves.</summary>
    public void Add(IEnumerable<HistoryEntry> entries)
    {
        lock (_lock)
        {
            _entries.AddRange(entries);
            Prune();
            Save();
        }
    }

    /// <summary>Returns the entries, newest first, optionally only for one user.</summary>
    public IReadOnlyList<HistoryEntry> Get(Guid? userId = null)
    {
        lock (_lock)
        {
            if (Prune())
            {
                Save();
            }

            return _entries
                .Where(e => userId is null || e.UserId == userId)
                .OrderByDescending(e => e.Time)
                .ToList();
        }
    }

    /// <summary>Deletes the whole history.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            Save();
        }
    }

    // Must be called under _lock. Returns true when something was removed.
    private bool Prune()
    {
        var days = Math.Max(1, Plugin.Config.HistoryDays);
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var removed = _entries.RemoveAll(e => e.Time < cutoff);
        if (_entries.Count > MaxEntries)
        {
            _entries.Sort((a, b) => a.Time.CompareTo(b.Time));
            removed += _entries.Count - MaxEntries;
            _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }

        return removed > 0;
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var data = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(_path));
                lock (_lock)
                {
                    _entries.AddRange(data ?? new());
                    Prune();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: could not read {Path}; starting with an empty history.", _path);
        }
    }

    private void LoadSeen()
    {
        try
        {
            if (File.Exists(_seenPath))
            {
                var data = JsonSerializer.Deserialize<Dictionary<Guid, DateTime>>(File.ReadAllText(_seenPath));
                lock (_lock)
                {
                    foreach (var (user, time) in data ?? new())
                    {
                        _seen[user] = time;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: could not read {Path}; every kept notification counts as unseen.", _seenPath);
        }
    }

    // Must be called under _lock.
    private void SaveSeen()
    {
        try
        {
            var tmp = _seenPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_seen));
            File.Move(tmp, _seenPath, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: could not write {Path}.", _seenPath);
        }
    }

    // Must be called under _lock.
    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, _path, true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PushNotifications: could not write {Path}.", _path);
        }
    }
}
