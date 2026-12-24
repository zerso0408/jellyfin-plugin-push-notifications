using System.Globalization;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.PushNotifications.Alerts;
using Jellyfin.Plugin.PushNotifications.Push;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Requests;

/// <summary>
/// Asks Seerr every few minutes for the requests changed last and tells people what changed:
/// the requester when a request was approved or declined, the administrators when someone asked
/// for something. Seerr is asked rather than told: a webhook would need setting up in Seerr.
/// </summary>
/// <remarks>
/// The status each request had at the last look is kept in <c>seerr-requests.json</c>. The first
/// look only records it: everything Seerr held before the plugin watched is old news.
/// </remarks>
public sealed class SeerrRequestWatcher : IHostedService, IDisposable
{
    private const int PendingStatus = 1;
    private const int ApprovedStatus = 2;
    private const int DeclinedStatus = 3;

    // Enough for a busy evening between two looks; a request changed beyond them is missed, not
    // sent twice.
    private const int Take = 50;

    // The statuses of requests no longer among the last changed ones are kept this long, then
    // forgotten: one that changes again after that is new to the watcher and only recorded.
    private const int MaxRemembered = 2000;

    private readonly SeerrClient _seerr;
    private readonly NotificationSender _sender;
    private readonly SentLog _sentLog;
    private readonly IUserManager _userManager;
    private readonly ILogger<SeerrRequestWatcher> _logger;
    private readonly string _path;
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private Dictionary<int, int>? _statuses;
    private Timer? _timer;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeerrRequestWatcher"/> class.
    /// </summary>
    public SeerrRequestWatcher(
        SeerrClient seerr,
        NotificationSender sender,
        SentLog sentLog,
        IUserManager userManager,
        IApplicationPaths paths,
        ILogger<SeerrRequestWatcher> logger)
    {
        _seerr = seerr;
        _sender = sender;
        _sentLog = sentLog;
        _userManager = userManager;
        _logger = logger;
        var dir = Path.Combine(paths.PluginConfigurationsPath, "PushNotifications");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "seerr-requests.json");
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _statuses = Load();
        // A minute after start, so the server is up before Seerr is asked.
        _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromMinutes(1), Interval());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
        _stopping.Dispose();
        _running.Dispose();
    }

    private static TimeSpan Interval() => TimeSpan.FromMinutes(Math.Clamp(Plugin.Config.SeerrPollMinutes, 1, 60));

    private async Task TickAsync()
    {
        // A slow Seerr must not let two looks run at once and send the same change twice.
        if (!await _running.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            _timer?.Change(Interval(), Interval());
            var config = Plugin.Config;
            if (!config.Enabled || !SeerrClient.IsConfigured || (!config.RequestStatusEnabled && !config.AdminNewRequestsEnabled))
            {
                return;
            }

            var requests = await _seerr.GetRecentlyModifiedRequestsAsync(Take, _stopping.Token).ConfigureAwait(false);
            if (requests is null)
            {
                return;
            }

            await HandleAsync(requests, _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "PushNotifications: checking Seerr for changed requests failed.");
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task HandleAsync(List<SeerrRequest> requests, CancellationToken cancellationToken)
    {
        var statuses = _statuses ??= new Dictionary<int, int>();
        var firstLook = !File.Exists(_path);
        var outgoing = new List<(OutgoingNotification Notification, string Key)>();
        var users = _userManager.GetUsers().ToList();
        var titles = new Dictionary<string, string>();

        foreach (var request in requests.Where(r => r.Id > 0))
        {
            var known = statuses.TryGetValue(request.Id, out var before);
            statuses[request.Id] = request.Status;
            if (firstLook || (known && before == request.Status) || request.MediaType is null || request.TmdbId is null)
            {
                continue;
            }

            var requester = RequestMatcher.FindUser(request.JellyfinUserId, request.Names, users);
            var changedBySomeoneElse = request.ModifiedById is not null && request.ModifiedById != request.RequestedById;

            // Approved or declined: since the last look, or before the watcher first saw it, by
            // someone other than the requester. An administrator's own request approves itself.
            if (request.Status is ApprovedStatus or DeclinedStatus
                && ((known && before == PendingStatus) || (!known && changedBySomeoneElse))
                && requester is not null
                && Plugin.Config.RequestStatusEnabled
                && !Plugin.Config.ExcludedUserIds.Contains(requester.Id)
                && !Plugin.Config.RequestOptOutUserIds.Contains(requester.Id))
            {
                var title = await TitleAsync(request, titles, cancellationToken).ConfigureAwait(false);
                var approved = request.Status == ApprovedStatus;
                var (head, body) = approved
                    ? NotificationText.BuildRequestApproved(title, request.MediaType)
                    : NotificationText.BuildRequestDeclined(title, request.MediaType);
                outgoing.Add((
                    new OutgoingNotification
                    {
                        UserId = requester.Id,
                        UserName = requester.Username,
                        Kind = approved ? "RequestApproved" : "RequestDeclined",
                        Title = head,
                        Body = body,
                        Data = SeerrData(request)
                    },
                    Key(request, "status:" + request.Status.ToString(CultureInfo.InvariantCulture), requester.Id)));
            }

            if (!known && Plugin.Config.AdminNewRequestsEnabled)
            {
                var title = await TitleAsync(request, titles, cancellationToken).ConfigureAwait(false);
                var name = requester?.Username ?? request.Names.FirstOrDefault() ?? "Jemand";
                var (head, body) = NotificationText.BuildNewRequest(name, title, request.MediaType, request.Status == PendingStatus);
                foreach (var admin in users.Where(u => u.HasPermission(PermissionKind.IsAdministrator)))
                {
                    if (admin.Id == requester?.Id
                        || Plugin.Config.ExcludedUserIds.Contains(admin.Id)
                        || Plugin.Config.NewRequestOptOutUserIds.Contains(admin.Id))
                    {
                        continue;
                    }

                    outgoing.Add((
                        new OutgoingNotification { UserId = admin.Id, UserName = admin.Username, Kind = "NewRequest", Title = head, Body = body, Data = SeerrData(request) },
                        Key(request, "new", admin.Id)));
                }
            }
        }

        Prune(statuses, requests);
        Save(statuses);

        outgoing = outgoing.Where(o => !_sentLog.WasSent(o.Key) && _sender.CountDevices(o.Notification.UserId) is var (s, j) && s + j > 0).ToList();
        if (outgoing.Count == 0)
        {
            return;
        }

        _logger.LogInformation("PushNotifications: {Count} Seerr request notification(s) to send.", outgoing.Count);
        await _sender.SendAsync(outgoing.Select(o => o.Notification).ToList(), cancellationToken).ConfigureAwait(false);
        _sentLog.MarkSent(outgoing.Select(o => o.Key));
    }

    /// <summary>What a tap opens: the title's Seerr page.</summary>
    private static Dictionary<string, object?> SeerrData(SeerrRequest request) => new()
    {
        ["type"] = "Seerr",
        ["mediaType"] = request.MediaType,
        ["tmdbId"] = request.TmdbId?.ToString(CultureInfo.InvariantCulture)
    };

    private static string Key(SeerrRequest request, string what, Guid userId) =>
        string.Format(CultureInfo.InvariantCulture, "seerr:{0}:{1}:{2:N}", request.Id, what, userId);

    private async Task<string> TitleAsync(SeerrRequest request, Dictionary<string, string> titles, CancellationToken cancellationToken)
    {
        var key = SeerrClient.WatchlistKey(request.MediaType!, request.TmdbId!.Value);
        if (!titles.TryGetValue(key, out var title))
        {
            title = await _seerr.GetTitleAsync(request.MediaType!, request.TmdbId.Value, cancellationToken).ConfigureAwait(false)
                ?? (request.MediaType == "tv" ? "Eine Serie" : "Ein Film");
            titles[key] = title;
        }

        return title;
    }

    private static void Prune(Dictionary<int, int> statuses, List<SeerrRequest> latest)
    {
        if (statuses.Count <= MaxRemembered)
        {
            return;
        }

        // Request ids only grow: the lowest are the oldest, unless one of them just changed.
        var keep = latest.Select(r => r.Id).ToHashSet();
        foreach (var id in statuses.Keys.Where(id => !keep.Contains(id)).OrderBy(id => id).Take(statuses.Count - MaxRemembered).ToList())
        {
            statuses.Remove(id);
        }
    }

    private Dictionary<int, int> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                return JsonSerializer.Deserialize<Dictionary<int, int>>(File.ReadAllText(_path)) ?? new();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "PushNotifications: could not read {Path}; starting over.", _path);
        }

        return new();
    }

    private void Save(Dictionary<int, int> statuses)
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(statuses));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "PushNotifications: could not save {Path}.", _path);
        }
    }
}
