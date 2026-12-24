using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Requests;

/// <summary>
/// Who keeps a title on their Seerr watchlist. Seerr has no "who watchlisted this" call, so every
/// linked user's list is read and kept for a few minutes: a season arriving episode by episode asks
/// Seerr once, not once per episode.
/// </summary>
public sealed class WatchlistIndex
{
    private static readonly TimeSpan s_keep = TimeSpan.FromMinutes(10);
    private readonly SeerrClient _seerr;
    private readonly IUserManager _userManager;
    private readonly ILogger<WatchlistIndex> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<(User User, HashSet<string> Titles)>? _lists;
    private DateTime _readAt;

    /// <summary>
    /// Initializes a new instance of the <see cref="WatchlistIndex"/> class.
    /// </summary>
    public WatchlistIndex(SeerrClient seerr, IUserManager userManager, ILogger<WatchlistIndex> logger)
    {
        _seerr = seerr;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>The Jellyfin users with this title on their watchlist. Empty when Seerr is not set up or does not answer.</summary>
    /// <param name="mediaType">"movie" or "tv".</param>
    /// <param name="tmdbId">The TMDB id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<IReadOnlyList<User>> GetWatchersAsync(string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        if (!SeerrClient.IsConfigured || !Plugin.Config.WatchlistEnabled)
        {
            return Array.Empty<User>();
        }

        var key = SeerrClient.WatchlistKey(mediaType, tmdbId);
        var lists = await ListsAsync(cancellationToken).ConfigureAwait(false);
        return lists.Where(l => l.Titles.Contains(key)).Select(l => l.User).ToList();
    }

    private async Task<List<(User User, HashSet<string> Titles)>> ListsAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lists is not null && DateTime.UtcNow - _readAt < s_keep)
            {
                return _lists;
            }

            var lists = new List<(User, HashSet<string>)>();
            var seerrUsers = await _seerr.GetUsersAsync(cancellationToken).ConfigureAwait(false);
            if (seerrUsers is null)
            {
                return lists; // Not cached: the next item asks again.
            }

            var users = _userManager.GetUsers().ToList();
            foreach (var seerrUser in seerrUsers)
            {
                var user = RequestMatcher.FindUser(seerrUser.JellyfinUserId, seerrUser.Names, users);
                if (user is null)
                {
                    continue;
                }

                var titles = await _seerr.GetWatchlistAsync(seerrUser.Id, cancellationToken).ConfigureAwait(false);
                if (titles is { Count: > 0 })
                {
                    lists.Add((user, titles));
                }
            }

            _logger.LogDebug("PushNotifications: read {Count} Seerr watchlist(s).", lists.Count);
            _lists = lists;
            _readAt = DateTime.UtcNow;
            return lists;
        }
        finally
        {
            _lock.Release();
        }
    }
}
