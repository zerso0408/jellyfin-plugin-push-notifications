using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Requests;

/// <summary>A request as Seerr reports it.</summary>
public sealed class SeerrRequest
{
    /// <summary>Gets or sets the Seerr request id.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the status: 1 pending, 2 approved, 3 declined, 4 failed, 5 completed.</summary>
    public int Status { get; set; }

    /// <summary>Gets or sets the Jellyfin user id of the requester (Jellyseerr / Seerr), if linked.</summary>
    public string? JellyfinUserId { get; set; }

    /// <summary>Gets or sets the requester's names (Jellyfin / Seerr user name, display name, email).</summary>
    public List<string> Names { get; set; } = new();

    /// <summary>Gets or sets the requested seasons. Empty for movies or "all seasons".</summary>
    public List<int> Seasons { get; set; } = new();

    /// <summary>Gets or sets "movie" or "tv".</summary>
    public string? MediaType { get; set; }

    /// <summary>Gets or sets the TMDB id of what was requested.</summary>
    public int? TmdbId { get; set; }

    /// <summary>Gets or sets the Seerr id of the requester.</summary>
    public int? RequestedById { get; set; }

    /// <summary>Gets or sets the Seerr id of whoever changed the request last (approved or declined it).</summary>
    public int? ModifiedById { get; set; }
}

/// <summary>A Seerr user, as far as the plugin needs one: who it is in Jellyfin.</summary>
public sealed class SeerrUser
{
    /// <summary>Gets or sets the Seerr user id.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the linked Jellyfin user id, if any.</summary>
    public string? JellyfinUserId { get; set; }

    /// <summary>Gets or sets the user's names (Jellyfin / Seerr user name, display name, email).</summary>
    public List<string> Names { get; set; } = new();
}

/// <summary>
/// Minimal client for the Seerr (Jellyseerr / Overseerr) API, authenticated with the API key from
/// Seerr → Settings → General.
/// </summary>
public sealed class SeerrClient
{
    /// <summary>Name of the HttpClient registered for Seerr.</summary>
    public const string HttpClientName = "PushNotifications.Seerr";

    private const int DeclinedStatus = 3;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SeerrClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrClient"/> class.
    /// </summary>
    public SeerrClient(IHttpClientFactory httpClientFactory, ILogger<SeerrClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether Seerr is switched on and configured.</summary>
    public static bool IsConfigured =>
        Plugin.Config.SeerrEnabled
        && !string.IsNullOrWhiteSpace(Plugin.Config.SeerrUrl)
        && !string.IsNullOrWhiteSpace(Plugin.Config.SeerrApiKey);

    /// <summary>Checks URL and API key. Returns a German message for the config page.</summary>
    public async Task<(bool Ok, string Message)> TestAsync(string url, string apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var baseUri = BaseUri(url);
            var version = "?";
            using (var status = await Send(baseUri, apiKey, "status", cancellationToken).ConfigureAwait(false))
            {
                if (!status.IsSuccessStatusCode)
                {
                    return (false, $"Seerr unter {baseUri} nicht erreichbar (HTTP {(int)status.StatusCode}).");
                }

                using var doc = JsonDocument.Parse(await status.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                version = Str(doc.RootElement, "version") ?? version;
            }

            using var me = await Send(baseUri, apiKey, "auth/me", cancellationToken).ConfigureAwait(false);
            if (!me.IsSuccessStatusCode)
            {
                return (false, $"Seerr {version} erreichbar, aber der API-Schlüssel wird abgelehnt (HTTP {(int)me.StatusCode}).");
            }

            return (true, $"Verbunden mit Seerr {version}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or JsonException)
        {
            return (false, "Verbindung fehlgeschlagen: " + ex.Message);
        }
    }

    /// <summary>
    /// Gets the (not declined) requests for a movie or series by TMDB id. Returns null when Seerr
    /// could not be asked.
    /// </summary>
    /// <param name="mediaType">"movie" or "tv".</param>
    /// <param name="tmdbId">The TMDB id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<List<SeerrRequest>?> GetRequestsAsync(string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        try
        {
            var baseUri = BaseUri(config.SeerrUrl);

            // The media page carries mediaInfo.requests with the requester.
            using (var response = await Send(baseUri, config.SeerrApiKey, $"{mediaType}/{tmdbId}", cancellationToken).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    if (!doc.RootElement.TryGetProperty("mediaInfo", out var media) || media.ValueKind != JsonValueKind.Object)
                    {
                        return new List<SeerrRequest>(); // Seerr does not know it: nobody requested it.
                    }

                    if (media.TryGetProperty("requests", out var requests) && requests.ValueKind == JsonValueKind.Array)
                    {
                        return requests.EnumerateArray().Select(ParseRequest).Where(r => r.Status != DeclinedStatus).ToList();
                    }
                }
                else
                {
                    _logger.LogWarning("PushNotifications: Seerr {Type}/{TmdbId} returned HTTP {Status}.", mediaType, tmdbId, (int)response.StatusCode);
                }
            }

            // Fallback: walk the request list.
            return await SearchRequestListAsync(baseUri, config.SeerrApiKey, mediaType, tmdbId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or JsonException)
        {
            _logger.LogError(ex, "PushNotifications: asking Seerr about {Type} {TmdbId} failed.", mediaType, tmdbId);
            return null;
        }
    }

    /// <summary>
    /// The requests changed last, newest change first, declined ones included. Null when Seerr
    /// could not be asked.
    /// </summary>
    public async Task<List<SeerrRequest>?> GetRecentlyModifiedRequestsAsync(int take, CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        try
        {
            var path = string.Format(CultureInfo.InvariantCulture, "request?take={0}&skip=0&filter=all&sort=modified", take);
            using var response = await Send(BaseUri(config.SeerrUrl), config.SeerrApiKey, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("PushNotifications: Seerr request list returned HTTP {Status}.", (int)response.StatusCode);
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
                ? results.EnumerateArray().Select(ParseRequest).ToList()
                : new List<SeerrRequest>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or JsonException)
        {
            _logger.LogError(ex, "PushNotifications: asking Seerr for its requests failed.");
            return null;
        }
    }

    /// <summary>The title of a movie or the name of a series, or null when Seerr does not answer.</summary>
    public async Task<string?> GetTitleAsync(string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        try
        {
            using var response = await Send(BaseUri(config.SeerrUrl), config.SeerrApiKey, $"{mediaType}/{tmdbId}", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return Str(doc.RootElement, "title") ?? Str(doc.RootElement, "name");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or JsonException)
        {
            _logger.LogWarning(ex, "PushNotifications: asking Seerr for the title of {Type} {TmdbId} failed.", mediaType, tmdbId);
            return null;
        }
    }

    /// <summary>Every Seerr user. Null when Seerr could not be asked.</summary>
    public async Task<List<SeerrUser>?> GetUsersAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        try
        {
            using var response = await Send(BaseUri(config.SeerrUrl), config.SeerrApiKey, "user?take=1000&skip=0", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return new List<SeerrUser>();
            }

            return results.EnumerateArray().Select(u => new SeerrUser
            {
                Id = Int(u, "id") ?? 0,
                JellyfinUserId = Str(u, "jellyfinUserId"),
                Names = Names(u),
            }).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or JsonException)
        {
            _logger.LogError(ex, "PushNotifications: asking Seerr for its users failed.");
            return null;
        }
    }

    /// <summary>
    /// What a Seerr user keeps on their watchlist, as "movie:123" / "tv:456". Null when Seerr
    /// could not be asked.
    /// </summary>
    public async Task<HashSet<string>?> GetWatchlistAsync(int seerrUserId, CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var baseUri = BaseUri(config.SeerrUrl);
            for (var page = 1; page <= 20; page++)
            {
                // The app's own call: Seerr's list, or the Plex one for a Plex user, read as that
                // user. Seerr reads page with Number(), so it is always sent.
                var path = string.Format(CultureInfo.InvariantCulture, "discover/watchlist?page={0}", page);
                using var response = await Send(baseUri, config.SeerrApiKey, path, cancellationToken, actAsUserId: seerrUserId).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return page == 1 ? null : found;
                }

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in results.EnumerateArray())
                    {
                        // Seerr's own rows say mediaType "movie"/"tv", Plex's say type "movie"/"show".
                        var type = Str(item, "mediaType") ?? Str(item, "type");
                        if (Int(item, "tmdbId") is { } tmdbId && type is not null)
                        {
                            found.Add(WatchlistKey(type == "show" ? "tv" : type, tmdbId));
                        }
                    }
                }

                if ((Int(doc.RootElement, "totalPages") ?? 1) <= page)
                {
                    break;
                }
            }

            return found;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or JsonException)
        {
            _logger.LogWarning(ex, "PushNotifications: asking Seerr for the watchlist of user {Id} failed.", seerrUserId);
            return null;
        }
    }

    /// <summary>The key <see cref="GetWatchlistAsync"/> lists a title under.</summary>
    public static string WatchlistKey(string mediaType, int tmdbId) =>
        string.Format(CultureInfo.InvariantCulture, "{0}:{1}", mediaType.ToLowerInvariant(), tmdbId);

    private async Task<List<SeerrRequest>> SearchRequestListAsync(Uri baseUri, string apiKey, string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        const int Take = 100;
        var found = new List<SeerrRequest>();
        for (var skip = 0; skip < 2000; skip += Take)
        {
            var path = string.Format(CultureInfo.InvariantCulture, "request?take={0}&skip={1}&filter=all&sort=added", Take, skip);
            using var response = await Send(baseUri, apiKey, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                break;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var count = 0;
            foreach (var r in results.EnumerateArray())
            {
                count++;
                if (r.TryGetProperty("media", out var media)
                    && Int(media, "tmdbId") == tmdbId
                    && string.Equals(Str(media, "mediaType"), mediaType, StringComparison.OrdinalIgnoreCase))
                {
                    var request = ParseRequest(r);
                    if (request.Status != DeclinedStatus)
                    {
                        found.Add(request);
                    }
                }
            }

            if (count < Take)
            {
                break;
            }
        }

        return found;
    }

    private static SeerrRequest ParseRequest(JsonElement r)
    {
        var request = new SeerrRequest { Id = Int(r, "id") ?? 0, Status = Int(r, "status") ?? 0 };
        if (r.TryGetProperty("requestedBy", out var by) && by.ValueKind == JsonValueKind.Object)
        {
            request.JellyfinUserId = Str(by, "jellyfinUserId");
            request.Names = Names(by);
            request.RequestedById = Int(by, "id");
        }

        if (r.TryGetProperty("modifiedBy", out var modifiedBy) && modifiedBy.ValueKind == JsonValueKind.Object)
        {
            request.ModifiedById = Int(modifiedBy, "id");
        }

        if (r.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object)
        {
            request.MediaType = Str(media, "mediaType");
            request.TmdbId = Int(media, "tmdbId");
        }

        if (r.TryGetProperty("seasons", out var seasons) && seasons.ValueKind == JsonValueKind.Array)
        {
            request.Seasons = seasons.EnumerateArray().Select(s => Int(s, "seasonNumber")).OfType<int>().ToList();
        }

        return request;
    }

    private static List<string> Names(JsonElement user)
    {
        var names = new List<string>();
        foreach (var key in new[] { "jellyfinUsername", "username", "plexUsername", "displayName", "email" })
        {
            var name = Str(user, key);
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private async Task<HttpResponseMessage> Send(Uri baseUri, string apiKey, string path, CancellationToken cancellationToken, int? actAsUserId = null)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, path));
        request.Headers.Add("X-Api-Key", apiKey);
        if (actAsUserId is { } userId)
        {
            request.Headers.Add("X-API-User", userId.ToString(CultureInfo.InvariantCulture));
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>"http://host:5055", "http://host:5055/" or ".../api/v1" → "http://host:5055/api/v1/".</summary>
    private static Uri BaseUri(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/api/v1".Length];
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        return new Uri(trimmed + "/api/v1/");
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
