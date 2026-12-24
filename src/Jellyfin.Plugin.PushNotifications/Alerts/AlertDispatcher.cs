using System.Globalization;
using Jellyfin.Plugin.PushNotifications.Push;
using Jellyfin.Plugin.PushNotifications.Requests;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Alerts;

/// <summary>One line of a run report (shown on the config page for dry runs).</summary>
public sealed class AlertReportLine
{
    /// <summary>Gets or sets the user name.</summary>
    public string User { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the user would be / was notified.</summary>
    public bool Notify { get; set; }

    /// <summary>Gets or sets the kind of notification ("Neue Folge", "Anfrage") or empty.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the reason.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of Streamyfin devices of the user.</summary>
    public int StreamyfinDevices { get; set; }

    /// <summary>Gets or sets the number of JellyTV devices of the user.</summary>
    public int JellyTvDevices { get; set; }

    /// <summary>Gets or sets the notification title.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the notification body.</summary>
    public string? Body { get; set; }
}

/// <summary>The result of one run.</summary>
public sealed class AlertReport
{
    /// <summary>Gets or sets the series or movie name.</summary>
    public string? Item { get; set; }

    /// <summary>Gets or sets the new episodes (as S07E07); empty for a movie.</summary>
    public List<string> Episodes { get; set; } = new();

    /// <summary>Gets or sets one line per user.</summary>
    public List<AlertReportLine> Users { get; set; } = new();

    /// <summary>Gets or sets what Seerr said (for the dry run), or null when Seerr is off.</summary>
    public string? Seerr { get; set; }

    /// <summary>Gets or sets a value indicating whether the item had no TMDB id yet (worth retrying).</summary>
    public bool MissingTmdb { get; set; }

    /// <summary>Gets or sets the number of Streamyfin devices Expo accepted (0 for dry runs).</summary>
    public int DevicesReached { get; set; }

    /// <summary>Gets or sets the number of users sent to through JellyTV (0 for dry runs).</summary>
    public int JellyTvUsersReached { get; set; }
}

/// <summary>
/// Decides who hears about newly added episodes or movies and sends the notifications:
/// <list type="bullet">
///   <item>Episodes: users following the series (<see cref="AlertEvaluator"/>), and users who
///         requested that season in Seerr. A requester gets the request notification only.</item>
///   <item>Movies: users who requested the movie in Seerr.</item>
/// </list>
/// </summary>
public sealed class AlertDispatcher
{
    private const string KindEpisode = "Neue Folge";
    private const string KindRequest = "Anfrage";
    private const string KindWatchlist = "Watchlist";

    private readonly AlertEvaluator _evaluator;
    private readonly RequestMatcher _requests;
    private readonly WatchlistIndex _watchlists;
    private readonly NotificationSender _sender;
    private readonly SentLog _sentLog;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<AlertDispatcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlertDispatcher"/> class.
    /// </summary>
    public AlertDispatcher(
        AlertEvaluator evaluator,
        RequestMatcher requests,
        WatchlistIndex watchlists,
        NotificationSender sender,
        SentLog sentLog,
        ILibraryManager libraryManager,
        ILogger<AlertDispatcher> logger)
    {
        _evaluator = evaluator;
        _requests = requests;
        _watchlists = watchlists;
        _sender = sender;
        _sentLog = sentLog;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>The tap data for one or more episodes (same as Streamyfin's own notification).</summary>
    public static Dictionary<string, object?> EpisodeData(Series series, IReadOnlyList<Episode> episodes)
    {
        var data = new Dictionary<string, object?>();
        if (episodes.Count == 1)
        {
            data["id"] = episodes[0].Id.ToString("N");
        }

        data["seriesId"] = series.Id.ToString("N");
        data["seasonIndex"] = episodes[0].ParentIndexNumber;
        data["type"] = "Episode";
        return data;
    }

    /// <summary>Handles new episodes of a series. Unless <paramref name="dryRun"/>, sends.</summary>
    public async Task<AlertReport> RunSeriesAsync(Guid seriesId, IReadOnlyCollection<Guid> newEpisodeIds, bool dryRun, CancellationToken cancellationToken = default)
    {
        var config = Plugin.Config;
        var evaluation = _evaluator.Evaluate(seriesId, newEpisodeIds, ignoreSentLog: dryRun);
        var report = new AlertReport
        {
            Item = evaluation.Series?.Name,
            Episodes = evaluation.NewEpisodes.Select(AlertEvaluator.EpisodeCode).ToList()
        };

        if (evaluation.Series is not { } series || evaluation.NewEpisodes.Count == 0)
        {
            return report;
        }

        // Seerr requesters, per user: the new episodes of the requested seasons + dedupe keys.
        var requested = new Dictionary<Guid, (List<Episode> Episodes, List<string> Keys, RequestMatch Match)>();
        if (SeerrClient.IsConfigured)
        {
            var lookup = await _requests.LookupAsync(series, "tv", cancellationToken).ConfigureAwait(false);
            report.MissingTmdb = lookup.TmdbId is null;
            report.Seerr = DescribeLookup(lookup);

            foreach (var match in lookup.Matches.Where(m => !config.ExcludedUserIds.Contains(m.User.Id) && !config.RequestOptOutUserIds.Contains(m.User.Id)))
            {
                var episodes = evaluation.NewEpisodes
                    .Where(e => match.Seasons.Count == 0 || match.Seasons.Contains(e.ParentIndexNumber ?? -1))
                    .Where(e => e.IsVisibleStandalone(match.User))
                    .OrderBy(e => e.ParentIndexNumber).ThenBy(e => e.IndexNumber)
                    .ToList();
                var keys = episodes
                    .Select(e => e.ParentIndexNumber ?? 0).Distinct()
                    .ToDictionary(s => s, s => string.Format(CultureInfo.InvariantCulture, "req:{0:N}:tv:{1}:{2}", match.User.Id, lookup.TmdbId, s));
                if (!dryRun)
                {
                    episodes = episodes.Where(e => !_sentLog.WasSent(keys[e.ParentIndexNumber ?? 0])).ToList();
                }

                if (episodes.Count > 0)
                {
                    requested[match.User.Id] = (episodes, episodes.Select(e => keys[e.ParentIndexNumber ?? 0]).Distinct().ToList(), match);
                }
            }
        }

        var outgoing = new List<(OutgoingNotification Notification, IReadOnlyList<Episode> Episodes, List<string> Keys)>();
        foreach (var decision in evaluation.Users)
        {
            var line = new AlertReportLine { User = decision.User.Username, Reason = decision.Reason };
            OutgoingNotification? notification = null;
            IReadOnlyList<Episode> episodes = Array.Empty<Episode>();
            var keys = new List<string>();

            if (requested.TryGetValue(decision.User.Id, out var request))
            {
                var (title, body) = NotificationText.BuildSeriesRequest(config, series, request.Episodes);
                notification = new OutgoingNotification { Kind = "Request", Title = title, Body = body, Data = EpisodeData(series, request.Episodes) };
                episodes = request.Episodes;
                keys = request.Keys;
                line.Kind = KindRequest;
                line.Reason = "Hat das in Seerr angefragt (Anfrage #" + string.Join(", #", request.Match.RequestIds) + ")";
            }
            else if (decision.Notify && config.EpisodeAlertsEnabled)
            {
                var (title, body) = NotificationText.Build(config, series, decision.Episodes);
                notification = new OutgoingNotification { Kind = "Episode", Title = title, Body = body, Data = EpisodeData(series, decision.Episodes) };
                episodes = decision.Episodes;
                line.Kind = KindEpisode;
            }
            else if (decision.Notify)
            {
                line.Reason = "Benachrichtigungen über neue Folgen sind ausgeschaltet";
            }

            if (notification is not null)
            {
                AddRecipient(line, notification, decision.User.Id, decision.User.Username);
                if (line.Notify)
                {
                    outgoing.Add((notification, episodes, keys));
                }
            }

            report.Users.Add(line);
        }

        await AddWatchlistAsync(
            report,
            outgoing,
            "tv",
            RequestMatcher.TmdbId(series),
            user => evaluation.NewEpisodes.Any(e => e.IsVisibleStandalone(user)),
            () => NotificationText.BuildWatchlist(series.Name ?? string.Empty, series.ProductionYear),
            EpisodeData(series, evaluation.NewEpisodes.OrderBy(e => e.ParentIndexNumber).ThenBy(e => e.IndexNumber).ToList()),
            dryRun,
            cancellationToken).ConfigureAwait(false);
        await SendAsync(report, outgoing, dryRun, cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>Handles a new movie: notifies the users who requested it in Seerr.</summary>
    public async Task<AlertReport> RunMovieAsync(Guid movieId, bool dryRun, CancellationToken cancellationToken = default)
    {
        var config = Plugin.Config;
        var report = new AlertReport();
        if (_libraryManager.GetItemById(movieId) is not Movie movie)
        {
            return report;
        }

        report.Item = movie.ProductionYear is { } year ? $"{movie.Name} ({year})" : movie.Name;
        if (!SeerrClient.IsConfigured)
        {
            report.Seerr = "Seerr ist nicht eingerichtet. Für Filme gibt es nur Anfrage-Benachrichtigungen.";
            return report;
        }

        var lookup = await _requests.LookupAsync(movie, "movie", cancellationToken).ConfigureAwait(false);
        report.MissingTmdb = lookup.TmdbId is null;
        report.Seerr = DescribeLookup(lookup);

        var outgoing = new List<(OutgoingNotification Notification, IReadOnlyList<Episode> Episodes, List<string> Keys)>();
        foreach (var match in lookup.Matches)
        {
            var line = new AlertReportLine { User = match.User.Username, Kind = KindRequest };
            var key = string.Format(CultureInfo.InvariantCulture, "req:{0:N}:movie:{1}", match.User.Id, lookup.TmdbId);
            if (config.ExcludedUserIds.Contains(match.User.Id))
            {
                line.Reason = "Benutzer ist ausgeschlossen";
            }
            else if (config.RequestOptOutUserIds.Contains(match.User.Id))
            {
                line.Reason = "Anfragen in der App ausgeschaltet";
            }
            else if (!movie.IsVisibleStandalone(match.User))
            {
                line.Reason = "Kein Zugriff auf diesen Film";
            }
            else if (!dryRun && _sentLog.WasSent(key))
            {
                line.Reason = "Wurde über diesen Film schon benachrichtigt";
            }
            else
            {
                line.Reason = "Hat den Film in Seerr angefragt (Anfrage #" + string.Join(", #", match.RequestIds) + ")";
                var (title, body) = NotificationText.BuildMovieRequest(config, movie);
                var notification = new OutgoingNotification
                {
                    Kind = "Request",
                    Title = title,
                    Body = body,
                    Data = new Dictionary<string, object?> { ["id"] = movie.Id.ToString("N"), ["type"] = "Movie" }
                };
                AddRecipient(line, notification, match.User.Id, match.User.Username);
                if (line.Notify)
                {
                    outgoing.Add((notification, Array.Empty<Episode>(), new List<string> { key }));
                }
            }

            report.Users.Add(line);
        }

        foreach (var name in lookup.Unmatched)
        {
            report.Users.Add(new AlertReportLine { User = name, Kind = KindRequest, Reason = "Seerr-Benutzer ohne passenden Jellyfin-Benutzer" });
        }

        await AddWatchlistAsync(
            report,
            outgoing,
            "movie",
            lookup.TmdbId,
            user => movie.IsVisibleStandalone(user),
            () => NotificationText.BuildWatchlist(movie.Name ?? string.Empty, movie.ProductionYear),
            new Dictionary<string, object?> { ["id"] = movie.Id.ToString("N"), ["type"] = "Movie" },
            dryRun,
            cancellationToken).ConfigureAwait(false);
        await SendAsync(report, outgoing, dryRun, cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>
    /// Tells whoever keeps the title on their Seerr watchlist, once per title: unless they hear
    /// about it already (as its requester, or following the series), or turned it off.
    /// </summary>
    private async Task AddWatchlistAsync(
        AlertReport report,
        List<(OutgoingNotification Notification, IReadOnlyList<Episode> Episodes, List<string> Keys)> outgoing,
        string mediaType,
        int? tmdbId,
        Func<Jellyfin.Database.Implementations.Entities.User, bool> canSee,
        Func<(string Title, string Body)> text,
        Dictionary<string, object?> data,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        if (tmdbId is null || !config.WatchlistEnabled || !SeerrClient.IsConfigured)
        {
            return;
        }

        var watchers = await _watchlists.GetWatchersAsync(mediaType, tmdbId.Value, cancellationToken).ConfigureAwait(false);
        foreach (var user in watchers)
        {
            var line = new AlertReportLine { User = user.Username, Kind = KindWatchlist };
            var key = string.Format(CultureInfo.InvariantCulture, "wl:{0:N}:{1}:{2}", user.Id, mediaType, tmdbId);
            if (outgoing.Any(o => o.Notification.UserId == user.Id))
            {
                continue; // Already told, with the more specific notification.
            }

            if (config.ExcludedUserIds.Contains(user.Id))
            {
                line.Reason = "Benutzer ist ausgeschlossen";
            }
            else if (config.WatchlistOptOutUserIds.Contains(user.Id))
            {
                line.Reason = "Watchlist in der App ausgeschaltet";
            }
            else if (!canSee(user))
            {
                line.Reason = "Kein Zugriff auf diesen Titel";
            }
            else if (!dryRun && _sentLog.WasSent(key))
            {
                line.Reason = "Wurde über diesen Titel schon benachrichtigt";
            }
            else
            {
                line.Reason = "Steht auf der Seerr-Watchlist";
                var (title, body) = text();
                var notification = new OutgoingNotification { Kind = "Watchlist", Title = title, Body = body, Data = data };
                AddRecipient(line, notification, user.Id, user.Username);
                if (line.Notify)
                {
                    outgoing.Add((notification, Array.Empty<Episode>(), new List<string> { key }));
                }
            }

            report.Users.Add(line);
        }
    }

    private static string DescribeLookup(RequestLookup lookup)
    {
        if (lookup.TmdbId is null)
        {
            return "Hat (noch) keine TMDB-ID, Seerr kann nicht gefragt werden.";
        }

        if (!lookup.Ok)
        {
            return "Seerr nicht erreichbar, siehe Server-Log.";
        }

        var users = lookup.Matches.Select(m => m.User.Username).Concat(lookup.Unmatched).ToList();
        return users.Count == 0
            ? $"Keine Anfrage in Seerr (TMDB {lookup.TmdbId})."
            : $"Angefragt in Seerr von: {string.Join(", ", users)} (TMDB {lookup.TmdbId}).";
    }

    private void AddRecipient(AlertReportLine line, OutgoingNotification notification, Guid userId, string userName)
    {
        notification.UserId = userId;
        notification.UserName = userName;
        var (streamyfin, jellyTv) = _sender.CountDevices(userId);
        line.StreamyfinDevices = streamyfin;
        line.JellyTvDevices = jellyTv;
        line.Title = notification.Title;
        line.Body = notification.Body;
        line.Notify = streamyfin + jellyTv > 0;
        if (!line.Notify)
        {
            line.Reason += " – hat aber kein Gerät mit Streamyfin- oder JellyTV-Benachrichtigungen";
        }
    }

    private async Task SendAsync(
        AlertReport report,
        List<(OutgoingNotification Notification, IReadOnlyList<Episode> Episodes, List<string> Keys)> outgoing,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "PushNotifications: {Item} {Episodes}: {Count} user(s) to notify{DryRun}.",
            report.Item,
            string.Join(", ", report.Episodes),
            outgoing.Count,
            dryRun ? " (dry run)" : string.Empty);

        if (dryRun || outgoing.Count == 0)
        {
            return;
        }

        var results = await _sender.SendAsync(outgoing.Select(o => o.Notification).ToList(), cancellationToken).ConfigureAwait(false);
        report.DevicesReached = results.Sum(r => r.StreamyfinDelivered);
        report.JellyTvUsersReached = results.Count(r => r.JellyTvSent);

        foreach (var (notification, episodes, keys) in outgoing)
        {
            if (episodes.Count > 0)
            {
                _sentLog.MarkSent(notification.UserId, episodes);
            }

            if (keys.Count > 0)
            {
                _sentLog.MarkSent(keys);
            }
        }
    }
}
