using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.PushNotifications.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.PushNotifications.Tests;

public class ExpoPushClientTests
{
    private const string JellyMaxToken = "ExponentPushToken[UyJ-XFFa7zC4xiovp000UG]";
    private const string StreamyfinToken = "ExponentPushToken[evzDZ-P1SHHBsYCaQosgSW]";

    private static readonly Dictionary<string, string> s_projects = new()
    {
        [JellyMaxToken] = "@maxrubs-team/jellymax",
        [StreamyfinToken] = "@fredrikburmester/streamyfin",
        ["ExponentPushToken[other-jellymax]"] = "@maxrubs-team/jellymax",
        ["ExponentPushToken[other-streamyfin]"] = "@fredrikburmester/streamyfin",
    };

    [Fact]
    public async Task OnePersonOnTwoAppsGetsBoth()
    {
        // The server log of 2026-12-20: one person, a JellyMax and a Streamyfin device, 0 of 2.
        var expo = new FakeExpo(s_projects);
        var client = new ExpoPushClient(expo, NullLogger<ExpoPushClient>.Instance);

        var accepted = await client.SendAsync([Message(JellyMaxToken, StreamyfinToken)]);

        Assert.Equal([2], accepted);
    }

    [Fact]
    public async Task PeopleOnDifferentAppsInOneBatchAllGetTheirs()
    {
        var expo = new FakeExpo(s_projects);
        var client = new ExpoPushClient(expo, NullLogger<ExpoPushClient>.Instance);

        var accepted = await client.SendAsync(
        [
            Message(JellyMaxToken),
            Message(StreamyfinToken),
            Message("ExponentPushToken[other-jellymax]", "ExponentPushToken[other-streamyfin]"),
        ]);

        Assert.Equal([1, 1, 2], accepted);
    }

    [Fact]
    public async Task ASecondSendGroupsByWhatTheFirstLearned()
    {
        var expo = new FakeExpo(s_projects);
        var client = new ExpoPushClient(expo, NullLogger<ExpoPushClient>.Instance);
        await client.SendAsync([Message(JellyMaxToken, StreamyfinToken)]);
        expo.Requests.Clear();

        var accepted = await client.SendAsync([Message(JellyMaxToken, StreamyfinToken)]);

        Assert.Equal([2], accepted);
        Assert.Equal(2, expo.Requests.Count);
        Assert.Equal(0, expo.Refused);
    }

    [Fact]
    public async Task EachDeviceGetsTheMessageOnce()
    {
        var expo = new FakeExpo(s_projects);
        var client = new ExpoPushClient(expo, NullLogger<ExpoPushClient>.Instance);

        await client.SendAsync([Message(JellyMaxToken, StreamyfinToken)]);

        var delivered = expo.Requests.Where(r => !r.Refused).SelectMany(r => r.Tokens).ToList();
        Assert.Equal(new[] { JellyMaxToken, StreamyfinToken }.Order(StringComparer.Ordinal), delivered.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnotherRefusalIsNotRetried()
    {
        var expo = new FakeExpo(s_projects) { RefuseEverything = true };
        var client = new ExpoPushClient(expo, NullLogger<ExpoPushClient>.Instance);

        var accepted = await client.SendAsync([Message(JellyMaxToken, StreamyfinToken)]);

        Assert.Equal([0], accepted);
        Assert.Single(expo.Requests);
    }

    private static ExpoMessage Message(params string[] tokens) =>
        new() { To = tokens.ToList(), Title = "Push Notifications", Body = "Test" };

    /// <summary>Answers as Expo does: one project per request, a ticket per token.</summary>
    private sealed class FakeExpo(IReadOnlyDictionary<string, string> projects) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(List<string> Tokens, bool Refused)> Requests { get; } = new();

        public int Refused => Requests.Count(r => r.Refused);

        public bool RefuseEverything { get; init; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var tokens = body.RootElement.EnumerateArray()
                .SelectMany(m => m.GetProperty("to").EnumerateArray().Select(t => t.GetString()!))
                .ToList();

            if (RefuseEverything)
            {
                Requests.Add((tokens, true));
                return Answer(HttpStatusCode.BadRequest, """{"errors":[{"code":"VALIDATION_ERROR","message":"no"}]}""");
            }

            var byProject = tokens.GroupBy(t => projects[t]).ToDictionary(g => g.Key, g => g.ToList());
            if (byProject.Count > 1)
            {
                Requests.Add((tokens, true));
                var error = new
                {
                    errors = new[]
                    {
                        new
                        {
                            code = "PUSH_TOO_MANY_EXPERIENCE_IDS",
                            type = "USER",
                            message = "All push notification messages in the same request must be for the same project; check the details field to investigate conflicting tokens.",
                            details = byProject,
                            isTransient = false,
                        },
                    },
                };
                return Answer(HttpStatusCode.BadRequest, JsonSerializer.Serialize(error));
            }

            Requests.Add((tokens, false));
            var tickets = new { data = tokens.Select(_ => new { status = "ok", id = Guid.NewGuid() }) };
            return Answer(HttpStatusCode.OK, JsonSerializer.Serialize(tickets));
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
