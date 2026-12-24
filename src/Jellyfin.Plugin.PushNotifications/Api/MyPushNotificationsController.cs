using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.PushNotifications.History;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.PushNotifications.Api;

/// <summary>What the signed-in user gets: the app's notification settings read and write this.</summary>
public sealed class MyPushPreferences
{
    /// <summary>Gets or sets a value indicating whether the server sends new-episode notifications at all.</summary>
    public bool EpisodesAvailable { get; set; }

    /// <summary>Gets or sets a value indicating whether the server sends request notifications at all.</summary>
    public bool RequestsAvailable { get; set; }

    /// <summary>Gets or sets a value indicating whether this user gets new-episode notifications.</summary>
    public bool Episodes { get; set; }

    /// <summary>Gets or sets a value indicating whether this user gets request notifications.</summary>
    public bool Requests { get; set; }

    /// <summary>Gets or sets a value indicating whether the server tells this user about new requests (administrators only).</summary>
    public bool NewRequestsAvailable { get; set; }

    /// <summary>Gets or sets a value indicating whether this user gets new-request notifications.</summary>
    public bool NewRequests { get; set; }

    /// <summary>Gets or sets a value indicating whether the server sends watchlist notifications at all.</summary>
    public bool WatchlistAvailable { get; set; }

    /// <summary>Gets or sets a value indicating whether this user gets watchlist notifications.</summary>
    public bool Watchlist { get; set; }
}

/// <summary>One notification the signed-in user was sent, as the app's list shows it.</summary>
public sealed class MyNotification
{
    /// <summary>Gets or sets when it was sent (UTC).</summary>
    public DateTime Time { get; set; }

    /// <summary>Gets or sets the kind, as <see cref="HistoryEntry.Kind"/> lists them.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the body.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Gets or sets the tap data: what the notification opens.</summary>
    public Dictionary<string, string?> Data { get; set; } = new();
}

/// <summary>A change to the signed-in user's preferences; a value left out stays as it is.</summary>
public sealed class MyPushPreferencesUpdate
{
    /// <summary>Gets or sets new-episode notifications on or off.</summary>
    public bool? Episodes { get; set; }

    /// <summary>Gets or sets request notifications on or off.</summary>
    public bool? Requests { get; set; }

    /// <summary>Gets or sets new-request notifications on or off (administrators only).</summary>
    public bool? NewRequests { get; set; }

    /// <summary>Gets or sets watchlist notifications on or off.</summary>
    public bool? Watchlist { get; set; }
}

/// <summary>
/// The signed-in user's own notification preferences. Any signed-in user, for themselves only: the
/// user comes from the token, never from the request, so nobody changes another user's settings.
/// </summary>
[ApiController]
[Authorize]
[Route("PushNotifications/Me")]
[Produces("application/json")]
public class MyPushNotificationsController : ControllerBase
{
    // One writer at a time: two devices saving at once must not drop each other's change.
    private static readonly object SaveLock = new();

    // The most the app's list asks for: a month of a busy server is well under this.
    private const int MaxHistory = 200;

    private readonly IUserManager _userManager;
    private readonly NotificationHistory _history;

    /// <summary>Initializes a new instance of the <see cref="MyPushNotificationsController"/> class.</summary>
    public MyPushNotificationsController(IUserManager userManager, NotificationHistory history)
    {
        _userManager = userManager;
        _history = history;
    }

    /// <summary>
    /// The notifications the signed-in user was sent, newest first. Only their own, and without
    /// the delivery details the administrators' history carries.
    /// </summary>
    [HttpGet("History")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<IReadOnlyList<MyNotification>> GetHistory()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(_history.Get(userId)
            .Where(e => e.Kind != "Test")
            .Take(MaxHistory)
            .Select(e => new MyNotification { Time = e.Time, Kind = e.Kind, Title = e.Title, Body = e.Body, Data = e.Data })
            .ToList());
    }

    /// <summary>
    /// The signed-in user opened the app's list: the number on the app icon counts again from
    /// now, with the next notification.
    /// </summary>
    [HttpPost("History/Seen")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult MarkSeen()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        _history.MarkSeen(userId);
        return NoContent();
    }

    /// <summary>The signed-in user's preferences.</summary>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<MyPushPreferences> Get()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(Describe(userId));
    }

    /// <summary>Turns the signed-in user's notifications on or off.</summary>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<MyPushPreferences> Update([FromBody] MyPushPreferencesUpdate update)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return Ok(Describe(userId));
        }

        lock (SaveLock)
        {
            var config = plugin.Configuration;
            if (update.Episodes is bool episodes)
            {
                config.EpisodeOptOutUserIds = Toggle(config.EpisodeOptOutUserIds, userId, optOut: !episodes);
            }

            if (update.Requests is bool requests)
            {
                config.RequestOptOutUserIds = Toggle(config.RequestOptOutUserIds, userId, optOut: !requests);
            }

            if (update.NewRequests is bool newRequests)
            {
                config.NewRequestOptOutUserIds = Toggle(config.NewRequestOptOutUserIds, userId, optOut: !newRequests);
            }

            if (update.Watchlist is bool watchlist)
            {
                config.WatchlistOptOutUserIds = Toggle(config.WatchlistOptOutUserIds, userId, optOut: !watchlist);
            }

            plugin.SaveConfiguration();
        }

        return Ok(Describe(userId));
    }

    private MyPushPreferences Describe(Guid userId)
    {
        var config = Plugin.Config;
        // An administrator's exclusion wins: the switch would turn nothing on.
        var excluded = config.ExcludedUserIds.Contains(userId);
        var seerr = config.Enabled && config.SeerrEnabled && !excluded;
        var admin = _userManager.GetUserById(userId)?.HasPermission(PermissionKind.IsAdministrator) == true;
        return new MyPushPreferences
        {
            EpisodesAvailable = config.Enabled && config.EpisodeAlertsEnabled && !excluded,
            RequestsAvailable = seerr,
            Episodes = !config.EpisodeOptOutUserIds.Contains(userId),
            Requests = !config.RequestOptOutUserIds.Contains(userId),
            NewRequestsAvailable = seerr && admin && config.AdminNewRequestsEnabled,
            NewRequests = !config.NewRequestOptOutUserIds.Contains(userId),
            WatchlistAvailable = seerr && config.WatchlistEnabled,
            Watchlist = !config.WatchlistOptOutUserIds.Contains(userId),
        };
    }

    private static Guid[] Toggle(Guid[] ids, Guid userId, bool optOut)
        => optOut
            ? ids.Contains(userId) ? ids : [.. ids, userId]
            : ids.Where(id => id != userId).ToArray();

    private bool TryGetUserId(out Guid userId)
    {
        var claim = User.Claims.FirstOrDefault(c => c.Type.Equals("Jellyfin-UserId", StringComparison.OrdinalIgnoreCase))?.Value;
        return Guid.TryParse(claim, out userId) && userId != Guid.Empty && _userManager.GetUserById(userId) is not null;
    }
}
