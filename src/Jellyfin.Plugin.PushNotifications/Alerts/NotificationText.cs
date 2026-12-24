using System.Globalization;
using Jellyfin.Plugin.PushNotifications.Configuration;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.PushNotifications.Alerts;

/// <summary>
/// Fills the notification templates. Placeholders:
/// {series}, {title} (episode name), {code} (S07E07), {season}, {episode}, {count}, {lastCode}.
/// For several episodes, {title}/{code}/{season}/{episode} refer to the first one.
/// </summary>
public static class NotificationText
{
    /// <summary>Builds title and body for the given episodes (in watch order).</summary>
    public static (string Title, string Body) Build(PluginConfiguration config, Series series, IReadOnlyList<Episode> episodes)
    {
        var first = episodes[0];
        var last = episodes[^1];
        var values = new Dictionary<string, string>
        {
            ["series"] = series.Name ?? string.Empty,
            ["title"] = first.Name ?? string.Empty,
            ["code"] = AlertEvaluator.EpisodeCode(first),
            ["lastCode"] = AlertEvaluator.EpisodeCode(last),
            ["season"] = (first.ParentIndexNumber ?? 0).ToString(CultureInfo.InvariantCulture),
            ["episode"] = (first.IndexNumber ?? 0).ToString(CultureInfo.InvariantCulture),
            ["count"] = episodes.Count.ToString(CultureInfo.InvariantCulture)
        };

        var bodyTemplate = episodes.Count == 1 ? config.BodySingleTemplate : config.BodyMultipleTemplate;
        return (Fill(config.TitleTemplate, values), Fill(bodyTemplate, values));
    }

    /// <summary>Builds title and body for an available movie request. Placeholders: {title}, {year}.</summary>
    public static (string Title, string Body) BuildMovieRequest(PluginConfiguration config, MediaBrowser.Controller.Entities.Movies.Movie movie)
    {
        var values = new Dictionary<string, string>
        {
            ["title"] = movie.Name ?? string.Empty,
            ["year"] = movie.ProductionYear?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
        };
        return (Fill(config.RequestMovieTitleTemplate, values), Fill(config.RequestMovieBodyTemplate, values));
    }

    /// <summary>
    /// Builds title and body for an available series request.
    /// Placeholders: {series}, {seasons} ("Staffel 2" / "Staffeln 1, 2 und 3"), {count}, {code}, {title}.
    /// </summary>
    public static (string Title, string Body) BuildSeriesRequest(PluginConfiguration config, Series series, IReadOnlyList<Episode> episodes)
    {
        var first = episodes[0];
        var values = new Dictionary<string, string>
        {
            ["series"] = series.Name ?? string.Empty,
            ["seasons"] = SeasonsText(episodes.Select(e => e.ParentIndexNumber ?? 0).Distinct().OrderBy(s => s).ToList()),
            ["count"] = episodes.Count.ToString(CultureInfo.InvariantCulture),
            ["code"] = AlertEvaluator.EpisodeCode(first),
            ["title"] = first.Name ?? string.Empty
        };
        return (Fill(config.RequestSeriesTitleTemplate, values), Fill(config.RequestSeriesBodyTemplate, values));
    }

    /// <summary>Title and body for a request Seerr approved.</summary>
    public static (string Title, string Body) BuildRequestApproved(string title, string mediaType) =>
        ("Anfrage genehmigt", $"„{title}“ ({MediaTypeName(mediaType)}) wird jetzt besorgt. Du bekommst Bescheid, sobald es da ist.");

    /// <summary>Title and body for a request Seerr declined.</summary>
    public static (string Title, string Body) BuildRequestDeclined(string title, string mediaType) =>
        ("Anfrage abgelehnt", $"„{title}“ ({MediaTypeName(mediaType)}) wurde abgelehnt.");

    /// <summary>Title and body for an administrator: someone requested something.</summary>
    public static (string Title, string Body) BuildNewRequest(string requester, string title, string mediaType, bool pending) =>
        ("Neue Anfrage", pending
            ? $"{requester} möchte „{title}“ ({MediaTypeName(mediaType)}). Wartet auf Freigabe."
            : $"{requester} hat „{title}“ ({MediaTypeName(mediaType)}) angefragt.");

    /// <summary>Title and body for a title from the user's watchlist that arrived.</summary>
    public static (string Title, string Body) BuildWatchlist(string title, int? year) =>
        ("Von deiner Watchlist", year is { } y ? $"„{title}“ ({y.ToString(CultureInfo.InvariantCulture)}) ist jetzt da." : $"„{title}“ ist jetzt da.");

    private static string MediaTypeName(string mediaType) =>
        string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase) ? "Serie" : "Film";

    private static string SeasonsText(List<int> seasons)
    {
        string Name(int s) => s == 0 ? "Specials" : s.ToString(CultureInfo.InvariantCulture);
        return seasons.Count switch
        {
            0 => string.Empty,
            1 => seasons[0] == 0 ? "Specials" : "Staffel " + Name(seasons[0]),
            _ => "Staffeln " + string.Join(", ", seasons.Take(seasons.Count - 1).Select(Name)) + " und " + Name(seasons[^1])
        };
    }

    private static string Fill(string? template, Dictionary<string, string> values)
    {
        var text = template ?? string.Empty;
        foreach (var (key, value) in values)
        {
            text = text.Replace("{" + key + "}", value, StringComparison.OrdinalIgnoreCase);
        }

        // An episode without a name leaves a dangling separator ("S07E07 – ").
        return text.Trim().TrimEnd('–', '-', ':').Trim();
    }
}
