using System.Globalization;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.PushNotifications.Requests;

/// <summary>A Jellyfin user who requested an item in Seerr.</summary>
public sealed class RequestMatch
{
    /// <summary>Gets the user.</summary>
    public required User User { get; init; }

    /// <summary>Gets the Seerr request ids.</summary>
    public required IReadOnlyList<int> RequestIds { get; init; }

    /// <summary>Gets the requested seasons; empty = all (or a movie).</summary>
    public required IReadOnlyList<int> Seasons { get; init; }
}

/// <summary>Result of asking Seerr about an item.</summary>
public sealed class RequestLookup
{
    /// <summary>Gets or sets the TMDB id, or null when the item has none (yet).</summary>
    public int? TmdbId { get; set; }

    /// <summary>Gets or sets a value indicating whether Seerr could be asked.</summary>
    public bool Ok { get; set; }

    /// <summary>Gets or sets the users who requested the item.</summary>
    public List<RequestMatch> Matches { get; set; } = new();

    /// <summary>Gets or sets requesters that have no Jellyfin user (for the dry run).</summary>
    public List<string> Unmatched { get; set; } = new();
}

/// <summary>Finds the Jellyfin users that requested a movie or series in Seerr.</summary>
public sealed class RequestMatcher
{
    private readonly SeerrClient _seerr;
    private readonly IUserManager _userManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="RequestMatcher"/> class.
    /// </summary>
    public RequestMatcher(SeerrClient seerr, IUserManager userManager)
    {
        _seerr = seerr;
        _userManager = userManager;
    }

    /// <summary>Gets the TMDB id of an item.</summary>
    public static int? TmdbId(BaseItem item) =>
        int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>Asks Seerr who requested this movie ("movie") or series ("tv").</summary>
    public async Task<RequestLookup> LookupAsync(BaseItem item, string mediaType, CancellationToken cancellationToken)
    {
        var lookup = new RequestLookup { TmdbId = TmdbId(item) };
        if (lookup.TmdbId is null)
        {
            return lookup;
        }

        var requests = await _seerr.GetRequestsAsync(mediaType, lookup.TmdbId.Value, cancellationToken).ConfigureAwait(false);
        if (requests is null)
        {
            return lookup;
        }

        lookup.Ok = true;
        var users = _userManager.GetUsers().ToList();
        var byUser = new Dictionary<Guid, (User User, List<int> Ids, HashSet<int> Seasons, bool All)>();
        foreach (var request in requests)
        {
            var user = FindUser(request, users);
            if (user is null)
            {
                lookup.Unmatched.Add(request.Names.FirstOrDefault() ?? $"Anfrage #{request.Id}");
                continue;
            }

            if (!byUser.TryGetValue(user.Id, out var entry))
            {
                entry = (user, new List<int>(), new HashSet<int>(), false);
            }

            entry.Ids.Add(request.Id);
            entry.Seasons.UnionWith(request.Seasons);
            entry.All |= request.Seasons.Count == 0;
            byUser[user.Id] = entry;
        }

        lookup.Matches = byUser.Values
            .Select(e => new RequestMatch
            {
                User = e.User,
                RequestIds = e.Ids,
                Seasons = e.All ? Array.Empty<int>() : e.Seasons.OrderBy(s => s).ToList()
            })
            .ToList();
        return lookup;
    }

    private static User? FindUser(SeerrRequest request, List<User> users) =>
        FindUser(request.JellyfinUserId, request.Names, users);

    /// <summary>The Jellyfin user a Seerr user is: by the linked id, else by name.</summary>
    public static User? FindUser(string? jellyfinUserId, IEnumerable<string> names, IReadOnlyCollection<User> users)
    {
        if (Guid.TryParse(jellyfinUserId, out var id))
        {
            var byId = users.FirstOrDefault(u => u.Id == id);
            if (byId is not null)
            {
                return byId;
            }
        }

        foreach (var name in names)
        {
            var byName = users.FirstOrDefault(u => string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        return null;
    }
}
