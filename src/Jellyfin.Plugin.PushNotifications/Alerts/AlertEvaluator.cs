using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.PushNotifications.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.PushNotifications.Alerts;

/// <summary>The decision for one user.</summary>
public sealed class UserDecision
{
    /// <summary>Gets the user.</summary>
    public required User User { get; init; }

    /// <summary>Gets a value indicating whether this user should be notified.</summary>
    public bool Notify { get; init; }

    /// <summary>Gets the human readable reason (German, shown on the config page).</summary>
    public required string Reason { get; init; }

    /// <summary>Gets the new episodes this user should hear about, in watch order.</summary>
    public IReadOnlyList<Episode> Episodes { get; init; } = Array.Empty<Episode>();
}

/// <summary>The result for one batch of new episodes of a series.</summary>
public sealed class SeriesEvaluation
{
    /// <summary>Gets the series, or null when it could not be found.</summary>
    public Series? Series { get; init; }

    /// <summary>Gets the new episodes that still exist in the library.</summary>
    public IReadOnlyList<Episode> NewEpisodes { get; init; } = Array.Empty<Episode>();

    /// <summary>Gets one decision per user.</summary>
    public IReadOnlyList<UserDecision> Users { get; init; } = Array.Empty<UserDecision>();
}

/// <summary>
/// Decides which users follow a series and should hear about newly added episodes.
/// <para>
/// A user follows a series when they have watched (or started) at least one episode before the new
/// ones. In <see cref="FollowMode.CaughtUp"/> mode they must also have no unwatched older episodes
/// between their last watched one and the new one, so someone who is still in season 3 is not told
/// about season 7.
/// </para>
/// </summary>
public sealed class AlertEvaluator
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly SentLog _sentLog;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlertEvaluator"/> class.
    /// </summary>
    public AlertEvaluator(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        SentLog sentLog)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _sentLog = sentLog;
    }

    /// <summary>Evaluates a batch of new episodes of one series for every user.</summary>
    /// <param name="seriesId">The series.</param>
    /// <param name="newEpisodeIds">The episodes that were just added.</param>
    /// <param name="ignoreSentLog">True to also report users that were already notified (dry runs).</param>
    public SeriesEvaluation Evaluate(Guid seriesId, IReadOnlyCollection<Guid> newEpisodeIds, bool ignoreSentLog = false)
    {
        var config = Plugin.Config;

        if (_libraryManager.GetItemById(seriesId) is not Series series)
        {
            return new SeriesEvaluation();
        }

        // Every real episode of the series. Re-read so the episode numbers parsed after the
        // ItemAdded event are there too.
        var all = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = seriesId,
                Recursive = true,
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                IsVirtualItem = false,
                IsMissing = false,
                DtoOptions = new DtoOptions(false)
            })
            .OfType<Episode>()
            .ToList();

        var newIds = newEpisodeIds.ToHashSet();
        var newEpisodes = all.Where(e => newIds.Contains(e.Id)).ToList();

        // Watch order of the regular episodes. Specials (season 0) and episodes without numbers
        // have no reliable place in it.
        var ordered = all
            .Where(e => e.ParentIndexNumber is > 0 && e.IndexNumber is not null)
            .OrderBy(e => e.ParentIndexNumber)
            .ThenBy(e => e.IndexNumber)
            .ToList();
        var position = new Dictionary<Guid, int>();
        for (var i = 0; i < ordered.Count; i++)
        {
            position[ordered[i].Id] = i;
        }

        var newSpecials = config.IncludeSpecials
            ? newEpisodes.Where(e => e.ParentIndexNumber == 0).ToList()
            : new List<Episode>();

        var decisions = new List<UserDecision>();
        if (newEpisodes.Count == 0)
        {
            return new SeriesEvaluation { Series = series };
        }

        foreach (var user in _userManager.GetUsers())
        {
            decisions.Add(EvaluateUser(user, series, all, ordered, position, newIds, newSpecials, config, ignoreSentLog));
        }

        return new SeriesEvaluation { Series = series, NewEpisodes = newEpisodes, Users = decisions };
    }

    private UserDecision EvaluateUser(
        User user,
        Series series,
        List<Episode> all,
        List<Episode> ordered,
        Dictionary<Guid, int> position,
        HashSet<Guid> newIds,
        List<Episode> newSpecials,
        PluginConfiguration config,
        bool ignoreSentLog)
    {
        if (config.ExcludedUserIds.Contains(user.Id))
        {
            return new UserDecision { User = user, Reason = "Benutzer ist ausgeschlossen" };
        }

        if (config.EpisodeOptOutUserIds.Contains(user.Id))
        {
            return new UserDecision { User = user, Reason = "Neue Folgen in der App ausgeschaltet" };
        }

        if (!series.IsVisibleStandalone(user))
        {
            return new UserDecision { User = user, Reason = "Kein Zugriff auf diese Serie" };
        }

        var data = all.ToDictionary(e => e.Id, e => _userDataManager.GetUserData(user, e));
        bool Played(Episode e) => data[e.Id]?.Played == true;
        bool Started(Episode e) => Played(e) || data[e.Id]?.PlaybackPositionTicks > 0;

        // The furthest episode (in watch order) the user has watched or started, ignoring the new ones.
        var lastIndex = -1;
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            if (!newIds.Contains(ordered[i].Id) && Started(ordered[i]))
            {
                lastIndex = i;
                break;
            }
        }

        if (lastIndex < 0)
        {
            return new UserDecision { User = user, Reason = "Hat die Serie noch nicht geschaut" };
        }

        var candidates = ordered
            .Skip(lastIndex + 1)
            .Where(e => newIds.Contains(e.Id) && !Played(e))
            .ToList();

        // A new season often takes more than a year, so the day limit only applies to episodes
        // that continue a season, not to the start of a new one.
        var startsNewSeason = candidates.Count > 0
            && config.NewSeasonIgnoresDayLimit
            && candidates[0].ParentIndexNumber > ordered[lastIndex].ParentIndexNumber
            && !ordered.Any(e => e.ParentIndexNumber == candidates[0].ParentIndexNumber && e.IndexNumber < candidates[0].IndexNumber);

        var lastWatched = all
            .Select(e => data[e.Id]?.LastPlayedDate)
            .Where(d => d is not null)
            .Max();
        if (config.MaxDaysSinceLastWatched > 0
            && !startsNewSeason
            && (lastWatched is null || lastWatched < DateTime.UtcNow.AddDays(-config.MaxDaysSinceLastWatched)))
        {
            var when = lastWatched?.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "unbekannt";
            return new UserDecision { User = user, Reason = $"Zuletzt geschaut am {when}, länger her als {config.MaxDaysSinceLastWatched} Tage" };
        }

        if (candidates.Count > 0 && config.Mode == FollowMode.CaughtUp)
        {
            var firstNew = position[candidates[0].Id];
            var gap = ordered
                .Skip(lastIndex + 1)
                .Take(firstNew - lastIndex - 1)
                .Count(e => !newIds.Contains(e.Id) && !Played(e));
            if (gap > 0)
            {
                return new UserDecision
                {
                    User = user,
                    Reason = $"Nicht auf dem aktuellen Stand: {gap} ungesehene Folge(n) vor der neuen, zuletzt bei {EpisodeCode(ordered[lastIndex])}"
                };
            }
        }

        candidates.AddRange(newSpecials.Where(e => !Played(e)));
        candidates = candidates.Where(e => e.IsVisibleStandalone(user)).ToList();

        if (candidates.Count == 0)
        {
            return new UserDecision
            {
                User = user,
                Reason = $"Neue Folge(n) liegen vor dem Stand des Benutzers ({EpisodeCode(ordered[lastIndex])}) oder sind schon gesehen"
            };
        }

        if (!ignoreSentLog)
        {
            candidates = candidates.Where(e => !_sentLog.WasSent(user.Id, e)).ToList();
            if (candidates.Count == 0)
            {
                return new UserDecision { User = user, Reason = "Wurde über diese Folge(n) schon benachrichtigt" };
            }
        }

        return new UserDecision
        {
            User = user,
            Notify = true,
            Episodes = candidates,
            Reason = $"Verfolgt die Serie, zuletzt bei {EpisodeCode(ordered[lastIndex])}"
        };
    }

    /// <summary>Formats an episode as S07E07 (or S07E07-E08 for double episodes).</summary>
    public static string EpisodeCode(Episode e)
    {
        var code = string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", e.ParentIndexNumber ?? 0, e.IndexNumber ?? 0);
        if (e.IndexNumberEnd is { } end && end > (e.IndexNumber ?? 0))
        {
            code += string.Format(CultureInfo.InvariantCulture, "-E{0:00}", end);
        }

        return code;
    }
}
