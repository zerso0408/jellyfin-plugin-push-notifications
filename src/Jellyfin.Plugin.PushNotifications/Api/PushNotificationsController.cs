using Jellyfin.Plugin.PushNotifications.Alerts;
using Jellyfin.Plugin.PushNotifications.History;
using Jellyfin.Plugin.PushNotifications.Push;
using Jellyfin.Plugin.PushNotifications.Requests;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.PushNotifications.Api;

/// <summary>Body of the Seerr connection test.</summary>
public sealed class SeerrTestRequest
{
    /// <summary>Gets or sets the Seerr URL.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Gets or sets the API key. Empty = use the saved one.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>
/// Status, test notification, Seerr test, history and dry run for the config page. Administrators only.
/// </summary>
[ApiController]
[Authorize(Roles = "Administrator")]
[Route("PushNotifications")]
[Produces("application/json")]
public class PushNotificationsController : ControllerBase
{
    private readonly StreamyfinDevices _streamyfin;
    private readonly JellyTvPush _jellyTv;
    private readonly NotificationSender _sender;
    private readonly NotificationHistory _history;
    private readonly SeerrClient _seerr;
    private readonly AlertDispatcher _dispatcher;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="PushNotificationsController"/> class.
    /// </summary>
    public PushNotificationsController(
        StreamyfinDevices streamyfin,
        JellyTvPush jellyTv,
        NotificationSender sender,
        NotificationHistory history,
        SeerrClient seerr,
        AlertDispatcher dispatcher,
        ILibraryManager libraryManager,
        IUserManager userManager)
    {
        _streamyfin = streamyfin;
        _jellyTv = jellyTv;
        _sender = sender;
        _history = history;
        _seerr = seerr;
        _dispatcher = dispatcher;
        _libraryManager = libraryManager;
        _userManager = userManager;
    }

    /// <summary>Whether Streamyfin / JellyTV are there and which users have devices registered.</summary>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> Status()
    {
        var devices = _streamyfin.GetAllDevices();
        var users = _userManager.GetUsers()
            .Select(u => new
            {
                id = u.Id.ToString("N"),
                name = u.Username,
                devices = devices.Count(d => d.UserId == u.Id),
                jellyTvDevices = _jellyTv.CountDevices(u.Id)
            })
            .OrderBy(u => u.name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new
        {
            streamyfinVersion = _streamyfin.StreamyfinVersion,
            jellyTvVersion = _jellyTv.JellyTvVersion,
            totalDevices = devices.Count,
            totalJellyTvDevices = users.Sum(u => u.jellyTvDevices),
            users
        };
    }

    /// <summary>Sends a test notification to all devices of a user.</summary>
    [HttpPost("Test")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> Test([FromQuery] Guid userId, CancellationToken cancellationToken)
    {
        var user = _userManager.GetUserById(userId);
        var (streamyfin, jellyTv) = _sender.CountDevices(userId);
        if (user is null || streamyfin + jellyTv == 0)
        {
            return new { devices = 0, reached = 0, jellyTvDevices = 0, jellyTvSent = false };
        }

        var results = await _sender.SendAsync(
            new[]
            {
                new OutgoingNotification
                {
                    UserId = userId,
                    UserName = user.Username,
                    Kind = "Test",
                    Title = "Push Notifications",
                    Body = "Test: Benachrichtigungen kommen an."
                }
            },
            cancellationToken).ConfigureAwait(false);

        var r = results[0];
        return new { devices = r.StreamyfinDevices, reached = r.StreamyfinDelivered, jellyTvDevices = r.JellyTvDevices, jellyTvSent = r.JellyTvSent };
    }

    /// <summary>Checks a Seerr URL and API key.</summary>
    [HttpPost("Seerr/Test")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> TestSeerr([FromBody] SeerrTestRequest request, CancellationToken cancellationToken)
    {
        var key = string.IsNullOrWhiteSpace(request.ApiKey) ? Plugin.Config.SeerrApiKey : request.ApiKey;
        if (string.IsNullOrWhiteSpace(request.Url) || string.IsNullOrWhiteSpace(key))
        {
            return new { ok = false, message = "Bitte Adresse und API-Schlüssel eintragen." };
        }

        var (ok, message) = await _seerr.TestAsync(request.Url, key, cancellationToken).ConfigureAwait(false);
        return new { ok, message };
    }

    /// <summary>The notification history, newest first.</summary>
    [HttpGet("History")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<HistoryEntry>> GetHistory([FromQuery] Guid? userId) => Ok(_history.Get(userId));

    /// <summary>Deletes the whole history.</summary>
    [HttpDelete("History")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult ClearHistory()
    {
        _history.Clear();
        return NoContent();
    }

    /// <summary>
    /// Evaluates an episode or movie as if it had just been added. With <paramref name="send"/> = false
    /// (default) nothing is sent; the report shows who would be notified and why.
    /// </summary>
    [HttpPost("Simulate")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AlertReport>> Simulate([FromQuery] Guid itemId, [FromQuery] bool send, CancellationToken cancellationToken)
    {
        return _libraryManager.GetItemById(itemId) switch
        {
            Episode episode => await _dispatcher.RunSeriesAsync(episode.SeriesId, new[] { episode.Id }, dryRun: !send, cancellationToken).ConfigureAwait(false),
            Movie movie => await _dispatcher.RunMovieAsync(movie.Id, dryRun: !send, cancellationToken).ConfigureAwait(false),
            _ => NotFound("Keine Folge und kein Film mit dieser ID gefunden.")
        };
    }
}
