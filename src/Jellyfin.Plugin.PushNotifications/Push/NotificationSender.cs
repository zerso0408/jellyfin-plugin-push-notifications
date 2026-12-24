using Jellyfin.Plugin.PushNotifications.History;

namespace Jellyfin.Plugin.PushNotifications.Push;

/// <summary>A notification for one user.</summary>
public sealed class OutgoingNotification
{
    /// <summary>Gets or sets the user id.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the user name (for the history).</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Gets or sets the kind, as <see cref="History.HistoryEntry.Kind"/> lists them.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the body.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Gets or sets the Streamyfin tap data (id, type, seriesId, ...).</summary>
    public Dictionary<string, object?> Data { get; set; } = new();
}

/// <summary>
/// Sends notifications to all devices of a user, through every enabled channel (Streamyfin via
/// Expo, JellyTV via its own push service), and records them in the history.
/// </summary>
public sealed class NotificationSender
{
    private readonly StreamyfinDevices _streamyfin;
    private readonly JellyTvPush _jellyTv;
    private readonly ExpoPushClient _expo;
    private readonly NotificationHistory _history;

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationSender"/> class.
    /// </summary>
    public NotificationSender(StreamyfinDevices streamyfin, JellyTvPush jellyTv, ExpoPushClient expo, NotificationHistory history)
    {
        _streamyfin = streamyfin;
        _jellyTv = jellyTv;
        _expo = expo;
        _history = history;
    }

    /// <summary>Counts the devices of a user on the enabled channels.</summary>
    public (int Streamyfin, int JellyTv) CountDevices(Guid userId)
    {
        var config = Plugin.Config;
        return (
            config.SendToStreamyfin ? _streamyfin.GetTokens(userId).Count : 0,
            config.SendToJellyTv ? _jellyTv.CountDevices(userId) : 0);
    }

    /// <summary>Sends the notifications and records them. Returns one history entry per notification.</summary>
    public async Task<IReadOnlyList<HistoryEntry>> SendAsync(IReadOnlyList<OutgoingNotification> notifications, CancellationToken cancellationToken = default)
    {
        var config = Plugin.Config;
        var entries = new List<HistoryEntry>();
        var expoMessages = new List<ExpoMessage>();

        // The number on the app icon: what the user has not seen in the app's list, with this
        // message and the ones before it in this batch. A test is not in the list, and leaves
        // the number as it is.
        var unseen = new Dictionary<Guid, int>();

        foreach (var n in notifications)
        {
            var tokens = config.SendToStreamyfin ? _streamyfin.GetTokens(n.UserId) : Array.Empty<string>();
            int? badge = null;
            if (n.Kind != "Test" && tokens.Count > 0)
            {
                badge = (unseen.TryGetValue(n.UserId, out var count) ? count : _history.CountUnseen(n.UserId)) + 1;
                unseen[n.UserId] = badge.Value;
            }

            expoMessages.Add(new ExpoMessage { To = tokens.ToList(), Title = n.Title, Body = n.Body, Data = n.Data, Badge = badge });
            entries.Add(new HistoryEntry
            {
                Time = DateTime.UtcNow,
                UserId = n.UserId,
                User = n.UserName,
                Kind = n.Kind,
                Title = n.Title,
                Body = n.Body,
                Data = n.Data.ToDictionary(d => d.Key, d => Convert.ToString(d.Value, System.Globalization.CultureInfo.InvariantCulture)),
                StreamyfinDevices = tokens.Count,
                JellyTvDevices = config.SendToJellyTv ? _jellyTv.CountDevices(n.UserId) : 0
            });
        }

        if (expoMessages.Any(m => m.To.Count > 0))
        {
            var delivered = await _expo.SendAsync(expoMessages, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < entries.Count; i++)
            {
                entries[i].StreamyfinDelivered = delivered[i];
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].JellyTvDevices > 0)
            {
                entries[i].JellyTvSent = await _jellyTv.SendAsync(notifications[i].UserId, notifications[i].Title, notifications[i].Body).ConfigureAwait(false);
            }
        }

        var recorded = entries.Where(e => e.StreamyfinDevices > 0 || e.JellyTvDevices > 0).ToList();
        if (recorded.Count > 0)
        {
            _history.Add(recorded);
        }

        return entries;
    }
}
