using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PushNotifications.Configuration;

/// <summary>When a user counts as "following" a series.</summary>
public enum FollowMode
{
    /// <summary>
    /// Only when the user has watched everything up to the new episode, i.e. the new episode is
    /// their next one (NCIS: stopped after S07E06, S07E07 arrives).
    /// </summary>
    CaughtUp = 0,

    /// <summary>Whenever the user has watched any episode before the new one.</summary>
    AnyProgress = 1
}

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets a value indicating whether notifications are sent at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets when a user counts as following a series.</summary>
    public FollowMode Mode { get; set; } = FollowMode.CaughtUp;

    /// <summary>
    /// Gets or sets how many days ago the user may have last watched the series and still be
    /// notified. 0 = no limit (default: new seasons and anime mid-season breaks can take years,
    /// and the CaughtUp mode already skips series the user dropped). See <see cref="NewSeasonIgnoresDayLimit"/>.
    /// </summary>
    public int MaxDaysSinceLastWatched { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the first episode of a new season is announced no
    /// matter how long ago the user last watched (a new season can take years).
    /// </summary>
    public bool NewSeasonIgnoresDayLimit { get; set; } = true;

    /// <summary>
    /// Gets or sets how long to wait after the last added episode of a series before notifying.
    /// Collects a whole season into one notification and gives metadata time to arrive.
    /// </summary>
    public int DelaySeconds { get; set; } = 120;

    /// <summary>Gets or sets a value indicating whether notifications go to Streamyfin devices.</summary>
    public bool SendToStreamyfin { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether notifications go to JellyTV devices.</summary>
    public bool SendToJellyTv { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether episode notifications ("new episode of a series you watch") are sent.</summary>
    public bool EpisodeAlertsEnabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Seerr requesters are notified.</summary>
    public bool SeerrEnabled { get; set; }

    /// <summary>Gets or sets the Seerr URL, e.g. http://192.168.1.10:5055.</summary>
    public string SeerrUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Seerr API key (Seerr → Settings → General).</summary>
    public string SeerrApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the title for an available movie request. Placeholders: {title}, {year}.</summary>
    public string RequestMovieTitleTemplate { get; set; } = "{title}";

    /// <summary>Gets or sets the body for an available movie request.</summary>
    public string RequestMovieBodyTemplate { get; set; } = "Deine Anfrage ist jetzt verfügbar.";

    /// <summary>Gets or sets the title for an available series request. Placeholders: {series}, {seasons}, {count}, {code}, {title}.</summary>
    public string RequestSeriesTitleTemplate { get; set; } = "{series}";

    /// <summary>Gets or sets the body for an available series request.</summary>
    public string RequestSeriesBodyTemplate { get; set; } = "Deine Anfrage ist jetzt verfügbar: {seasons}";

    /// <summary>Gets or sets how many days the notification history is kept.</summary>
    public int HistoryDays { get; set; } = 30;

    /// <summary>Gets or sets a value indicating whether specials (season 0) trigger notifications.</summary>
    public bool IncludeSpecials { get; set; }

    /// <summary>Gets or sets the users that never get notifications.</summary>
    public Guid[] ExcludedUserIds { get; set; } = Array.Empty<Guid>();

    /// <summary>Gets or sets the users that turned new-episode notifications off themselves, in the app.</summary>
    public Guid[] EpisodeOptOutUserIds { get; set; } = Array.Empty<Guid>();

    /// <summary>Gets or sets the users that turned request notifications off themselves, in the app.</summary>
    public Guid[] RequestOptOutUserIds { get; set; } = Array.Empty<Guid>();

    /// <summary>Gets or sets the administrators that turned new-request notifications off, in the app.</summary>
    public Guid[] NewRequestOptOutUserIds { get; set; } = Array.Empty<Guid>();

    /// <summary>Gets or sets the users that turned watchlist notifications off, in the app.</summary>
    public Guid[] WatchlistOptOutUserIds { get; set; } = Array.Empty<Guid>();

    /// <summary>Gets or sets a value indicating whether requesters hear when Seerr approves or declines their request.</summary>
    public bool RequestStatusEnabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether administrators hear about each new Seerr request.</summary>
    public bool AdminNewRequestsEnabled { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a title arriving that is on someone's Seerr watchlist tells them.</summary>
    public bool WatchlistEnabled { get; set; } = true;

    /// <summary>Gets or sets how often Seerr is asked for changed requests, in minutes.</summary>
    public int SeerrPollMinutes { get; set; } = 5;

    /// <summary>Gets or sets the notification title. Placeholders: see <see cref="Alerts.NotificationText"/>.</summary>
    public string TitleTemplate { get; set; } = "{series}";

    /// <summary>Gets or sets the body for a single new episode.</summary>
    public string BodySingleTemplate { get; set; } = "Neue Folge verfügbar: {code} – {title}";

    /// <summary>Gets or sets the body for several new episodes at once.</summary>
    public string BodyMultipleTemplate { get; set; } = "{count} neue Folgen verfügbar, ab {code}";
}
