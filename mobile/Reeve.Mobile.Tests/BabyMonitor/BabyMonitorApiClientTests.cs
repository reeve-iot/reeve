using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorApiClientTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid Profile = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Session = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid Episode = Guid.Parse("cccccccc-0000-0000-0000-000000000003");

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return await responder(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object? body = null) => new(status)
    {
        Content = new StringContent(body is null ? string.Empty : JsonSerializer.Serialize(body, Web), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Raw(HttpStatusCode status, string text) => new(status)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json"),
    };

    private static BabyMonitorStateResponse SomeState() =>
        new(Profile, DateTimeOffset.Parse("2026-10-08T02:00:00Z"), null, null, ["motion-stuck"], []);

    private static (BabyMonitorApiClient Client, StubHandler Handler, FakeSessionManager Session, FakeTimeProvider Time) Build(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        var handler = new StubHandler(responder);
        var session = new FakeSessionManager();
        var time = new FakeTimeProvider();
        return (new BabyMonitorApiClient(new HttpClient(handler), session, time), handler, session, time);
    }

    private static (BabyMonitorApiClient Client, StubHandler Handler, FakeSessionManager Session, FakeTimeProvider Time) Build(
        Func<HttpResponseMessage> responder) => Build((_, _) => Task.FromResult(responder()));

    [Fact]
    public async Task Each_method_uses_its_verb_and_path_and_start_sends_the_installation_id()
    {
        var (client, handler, _, _) = Build(() => Json(HttpStatusCode.OK, new BabyMonitorSessionResponse(Session, 30, 90, SomeState())));

        await client.GetMyProfilesAsync(default);
        await client.StartSessionAsync(Profile, "install-1", default);
        await client.HeartbeatAsync(Profile, Session, default);
        await client.EndSessionAsync(Profile, Session, default);
        await client.GetStateAsync(Profile, default);
        await client.AcknowledgeAsync(Profile, Episode, default);
        await client.RequestTestAlertAsync(Profile, Session, default);

        var root = "/api/baby-monitor/profiles";
        handler.Seen.Select(s => (s.Method.Method, s.Path)).Should().Equal(
            ("GET", $"{root}/mine"),
            ("POST", $"{root}/{Profile}/sessions"),
            ("PUT", $"{root}/{Profile}/sessions/{Session}/heartbeat"),
            ("DELETE", $"{root}/{Profile}/sessions/{Session}"),
            ("GET", $"{root}/{Profile}/state"),
            ("POST", $"{root}/{Profile}/episodes/{Episode}/acknowledge"),
            ("POST", $"{root}/{Profile}/sessions/{Session}/test-alert"));
        using var body = JsonDocument.Parse(handler.Seen[1].Body!);
        body.RootElement.GetProperty("installationId").GetString().Should().Be("install-1");
    }

    [Fact]
    public async Task A_good_answer_is_read_into_the_contract_records()
    {
        var profile = new BabyMonitorMyProfileResponse(Profile, "Nursery", Guid.NewGuid(), "Cot cam", true, false);
        var (profiles, _, _, _) = Build(() => Json(HttpStatusCode.OK, new[] { profile }));
        var (start, _, _, _) = Build(() => Json(HttpStatusCode.Created, new BabyMonitorSessionResponse(Session, 30, 90, SomeState())));
        var (state, _, _, _) = Build(() => Json(HttpStatusCode.OK, SomeState()));

        var mine = await profiles.GetMyProfilesAsync(default);
        var started = await start.StartSessionAsync(Profile, "i", default);
        var read = await state.GetStateAsync(Profile, default);

        mine.Kind.Should().Be(ApiOutcomeKind.Ok);
        mine.Value.Should().ContainSingle().Which.Should().Be(profile);
        started.Value!.SessionId.Should().Be(Session);
        started.Value.State.Health.Should().Equal("motion-stuck");
        read.Value!.ProfileId.Should().Be(Profile);
    }

    [Theory]
    [InlineData(409, "baby-monitor-disabled", ApiOutcomeKind.Disabled)]
    [InlineData(404, "baby-monitor-session-unknown", ApiOutcomeKind.SessionUnknown)]
    [InlineData(403, "baby-monitor-access-revoked", ApiOutcomeKind.AccessRevoked)]
    [InlineData(503, "baby-monitor-unavailable", ApiOutcomeKind.Unavailable)]
    [InlineData(409, "baby-monitor-session-limit", ApiOutcomeKind.SessionLimit)]
    [InlineData(409, "baby-monitor-episode-not-current", ApiOutcomeKind.EpisodeNotCurrent)]
    [InlineData(429, "baby-monitor-test-rate-limited", ApiOutcomeKind.RateLimited)]
    public async Task The_servers_problem_details_map_to_their_outcomes(int status, string errorCode, ApiOutcomeKind expected)
    {
        var problem = new Dictionary<string, object> { ["type"] = "about:blank", ["title"] = "x", ["status"] = status, ["errorCode"] = errorCode };
        var (client, _, _, _) = Build(() => Json((HttpStatusCode)status, problem));

        (await client.HeartbeatAsync(Profile, Session, default)).Kind.Should().Be(expected);
        (await client.AcknowledgeAsync(Profile, Episode, default)).Should().Be(expected);
        (await client.EndSessionAsync(Profile, Session, default)).Should().Be(expected);
    }

    [Fact]
    public async Task A_body_less_404_on_start_means_the_profile_is_gone_but_on_a_heartbeat_it_is_a_failure()
    {
        var (client, _, _, _) = Build(() => new HttpResponseMessage(HttpStatusCode.NotFound));

        (await client.StartSessionAsync(Profile, "i", default)).Kind.Should().Be(ApiOutcomeKind.ProfileGone);
        (await client.HeartbeatAsync(Profile, Session, default)).Kind.Should().Be(ApiOutcomeKind.OtherFailure);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1,2]")]
    [InlineData("{\"errorCode\": 7}")]
    public async Task A_problem_body_that_is_not_the_expected_json_gives_no_code(string text)
    {
        var (client, _, _, _) = Build(() => Raw(HttpStatusCode.Conflict, text));

        (await client.HeartbeatAsync(Profile, Session, default)).Kind.Should().Be(ApiOutcomeKind.OtherFailure);
    }

    [Fact]
    public async Task A_401_tells_the_session_once_and_returns_unauthorized()
    {
        var (client, _, session, _) = Build(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var outcome = await client.HeartbeatAsync(Profile, Session, default);

        outcome.Kind.Should().Be(ApiOutcomeKind.Unauthorized);
        session.UnauthorizedNotifications.Should().Be(1);
    }

    [Fact]
    public async Task A_transport_failure_is_a_network_failure_not_an_exception()
    {
        var (client, _, _, _) = Build((_, _) => throw new HttpRequestException("no route"));

        (await client.HeartbeatAsync(Profile, Session, default)).Kind.Should().Be(ApiOutcomeKind.NetworkFailure);
        (await client.EndSessionAsync(Profile, Session, default)).Should().Be(ApiOutcomeKind.NetworkFailure);
    }

    [Fact]
    public async Task A_call_that_hangs_past_the_budget_is_a_network_failure()
    {
        var (client, _, _, time) = Build(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var pending = client.HeartbeatAsync(Profile, Session, default);
        pending.IsCompleted.Should().BeFalse();
        time.Advance(BabyMonitorApiClient.CallBudget - TimeSpan.FromSeconds(1));
        await Task.Yield();
        pending.IsCompleted.Should().BeFalse("one second before the budget");
        time.Advance(TimeSpan.FromSeconds(1));

        (await pending).Kind.Should().Be(ApiOutcomeKind.NetworkFailure);
    }

    [Fact]
    public async Task A_cancellation_by_the_caller_is_not_swallowed()
    {
        var (client, _, _, _) = Build(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource();

        var pending = client.HeartbeatAsync(Profile, Session, cts.Token);
        cts.Cancel();

        await pending.Invoking(p => p).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_success_with_an_empty_or_unreadable_body_is_a_failure_for_calls_that_need_one()
    {
        var (empty, _, _, _) = Build(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) });
        var (garbled, _, _, _) = Build(() => Raw(HttpStatusCode.OK, "{ nope"));

        (await empty.HeartbeatAsync(Profile, Session, default)).Kind.Should().Be(ApiOutcomeKind.OtherFailure);
        (await garbled.StartSessionAsync(Profile, "i", default)).Kind.Should().Be(ApiOutcomeKind.OtherFailure);
        (await empty.GetMyProfilesAsync(default)).Kind.Should().Be(ApiOutcomeKind.OtherFailure);
    }

    [Fact]
    public async Task A_success_with_no_body_is_fine_for_calls_that_return_nothing()
    {
        var (client, _, _, _) = Build(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        (await client.EndSessionAsync(Profile, Session, default)).Should().Be(ApiOutcomeKind.Ok);
        (await client.AcknowledgeAsync(Profile, Episode, default)).Should().Be(ApiOutcomeKind.Ok);
    }
}
