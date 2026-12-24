using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PushNotifications.Push;

/// <summary>One Expo push message. Same shape the Streamyfin plugin sends.</summary>
public sealed class ExpoMessage
{
    /// <summary>Gets or sets the Expo push tokens of the recipient's devices.</summary>
    [JsonPropertyName("to")]
    public List<string> To { get; set; } = new();

    /// <summary>Gets or sets the title.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Gets or sets the body.</summary>
    [JsonPropertyName("body")]
    public string Body { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the payload for the Streamyfin app. <c>id</c> + <c>type</c> ("Episode"/"Movie")
    /// opens the item on tap; <c>seriesId</c> / <c>seasonIndex</c> are used for several episodes.
    /// </summary>
    [JsonPropertyName("data")]
    public Dictionary<string, object?> Data { get; set; } = new();

    /// <summary>Gets or sets the sound (iOS).</summary>
    [JsonPropertyName("sound")]
    public string Sound { get; set; } = "default";

    /// <summary>Gets or sets the priority.</summary>
    [JsonPropertyName("priority")]
    public string Priority { get; set; } = "default";

    /// <summary>Gets or sets the iOS interruption level.</summary>
    [JsonPropertyName("interruptionLevel")]
    public string InterruptionLevel { get; set; } = "active";

    /// <summary>
    /// Gets or sets the number on the app icon (iOS): what the user has not seen in the app's
    /// notification list, this one included. Left out, the icon keeps its number.
    /// </summary>
    [JsonPropertyName("badge")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Badge { get; set; }
}

/// <summary>Sends messages to Expo's push service, which delivers them to the Streamyfin app.</summary>
/// <remarks>
/// Expo takes the messages of one request for one project only. The Streamyfin plugin holds the
/// tokens of every app that registers with it: the official Streamyfin app's
/// (<c>@fredrikburmester/streamyfin</c>) and JellyMax's (<c>@maxrubs-team/jellymax</c>). A request
/// with both is refused whole (<c>PUSH_TOO_MANY_EXPERIENCE_IDS</c>), so nobody in it got anything,
/// even a person whose devices all run the same app. A token does not say its project; the refusal
/// does, so it is read, remembered, and every project is sent on its own.
/// </remarks>
public sealed class ExpoPushClient
{
    /// <summary>Name of the HttpClient registered for Expo.</summary>
    public const string HttpClientName = "PushNotifications.Expo";

    private const string MixedProjectsCode = "PUSH_TOO_MANY_EXPERIENCE_IDS";

    // Expo takes at most 100 messages per request.
    private const int MaxMessagesPerRequest = 100;

    // A token whose project no refusal named yet.
    private const string UnknownProject = "";

    private static readonly Uri s_endpoint = new("https://exp.host/--/api/v2/push/send");
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ExpoPushClient> _logger;

    // What the refusals named, for as long as the server runs: after one, the tokens it named are
    // grouped before they are sent, and only a new token costs a refused request.
    private readonly ConcurrentDictionary<string, string> _projectByToken = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="ExpoPushClient"/> class.
    /// </summary>
    public ExpoPushClient(IHttpClientFactory httpClientFactory, ILogger<ExpoPushClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Sends the messages. Returns, per message (same order), how many of its devices Expo accepted.
    /// </summary>
    public async Task<int[]> SendAsync(IReadOnlyList<ExpoMessage> messages, CancellationToken cancellationToken = default)
    {
        var accepted = new int[messages.Count];
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var indexed = messages.Select((m, i) => (Message: m, Index: i)).Where(x => x.Message.To.Count > 0).ToList();

        foreach (var group in GroupByProject(indexed))
        {
            await SendGroupAsync(client, group, accepted, mayRegroup: true, cancellationToken).ConfigureAwait(false);
        }

        return accepted;
    }

    private async Task SendGroupAsync(
        HttpClient client,
        IReadOnlyList<(ExpoMessage Message, int Index)> group,
        int[] accepted,
        bool mayRegroup,
        CancellationToken cancellationToken)
    {
        foreach (var chunk in group.Chunk(MaxMessagesPerRequest))
        {
            try
            {
                using var response = await client.PostAsJsonAsync(s_endpoint, chunk.Select(c => c.Message), cancellationToken).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    // Once only: what comes back from a regrouped send is not split again.
                    if (mayRegroup && ReadProjects(text) is { Count: > 0 } projects)
                    {
                        foreach (var (token, project) in projects)
                        {
                            _projectByToken[token] = project;
                        }

                        _logger.LogInformation(
                            "PushNotifications: Expo takes one project per request; sending to {Projects} separately.",
                            string.Join(", ", projects.Values.Distinct()));
                        foreach (var regrouped in GroupByProject(chunk))
                        {
                            await SendGroupAsync(client, regrouped, accepted, mayRegroup: false, cancellationToken).ConfigureAwait(false);
                        }

                        continue;
                    }

                    _logger.LogError("PushNotifications: Expo returned {Status}: {Body}", (int)response.StatusCode, text);
                    continue;
                }

                var tickets = ParseTickets(text);

                // One ticket per token, in message order.
                var t = 0;
                foreach (var (message, index) in chunk)
                {
                    for (var k = 0; k < message.To.Count; k++, t++)
                    {
                        var ok = t >= tickets.Count || tickets[t];
                        if (ok)
                        {
                            accepted[index]++;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "PushNotifications: sending to Expo failed.");
            }
        }
    }

    /// <summary>
    /// The messages split into one list per project, as far as it is known. A message whose tokens
    /// belong to several projects becomes one copy per project, each with its own tokens; the copy
    /// keeps the index of the message it came from.
    /// </summary>
    private List<List<(ExpoMessage Message, int Index)>> GroupByProject(IEnumerable<(ExpoMessage Message, int Index)> messages)
    {
        var groups = new Dictionary<string, List<(ExpoMessage, int)>>(StringComparer.Ordinal);
        foreach (var (message, index) in messages)
        {
            var byProject = message.To.GroupBy(token => _projectByToken.TryGetValue(token, out var project) ? project : UnknownProject);
            foreach (var tokens in byProject)
            {
                var part = tokens.Count() == message.To.Count ? message : CopyFor(message, tokens.ToList());
                if (!groups.TryGetValue(tokens.Key, out var group))
                {
                    groups[tokens.Key] = group = new List<(ExpoMessage, int)>();
                }

                group.Add((part, index));
            }
        }

        return groups.Values.ToList();
    }

    private static ExpoMessage CopyFor(ExpoMessage message, List<string> tokens) => new()
    {
        To = tokens,
        Title = message.Title,
        Body = message.Body,
        Data = message.Data,
        Sound = message.Sound,
        Priority = message.Priority,
        InterruptionLevel = message.InterruptionLevel,
        Badge = message.Badge,
    };

    // Expo answers a request with two projects with
    // {"errors":[{"code":"PUSH_TOO_MANY_EXPERIENCE_IDS","details":{"@owner/slug":["ExponentPushToken[...]"]}}]}
    private static Dictionary<string, string>? ReadProjects(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var error in errors.EnumerateArray())
            {
                if (!error.TryGetProperty("code", out var code) || code.GetString() != MixedProjectsCode
                    || !error.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var project in details.EnumerateObject())
                {
                    if (project.Value.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var token in project.Value.EnumerateArray())
                    {
                        if (token.GetString() is { Length: > 0 } value)
                        {
                            result[value] = project.Name;
                        }
                    }
                }

                return result;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    // Expo answers {"data":[{"status":"ok"},{"status":"error","message":...,"details":{"error":"DeviceNotRegistered"}}]}
    private List<bool> ParseTickets(string json)
    {
        var result = new List<bool>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data))
            {
                return result;
            }

            var tickets = data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().ToList() : new List<JsonElement> { data };
            foreach (var ticket in tickets)
            {
                var ok = ticket.TryGetProperty("status", out var status) && status.GetString() == "ok";
                if (!ok)
                {
                    _logger.LogWarning("PushNotifications: Expo rejected a message: {Ticket}", ticket.GetRawText());
                }

                result.Add(ok);
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }
}
