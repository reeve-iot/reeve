using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.ActionFlows;

namespace Reeve.Mobile.Tests;

public sealed class ActionFlowApiClientTests
{
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return responder(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (ActionFlowApiClient Client, Stub Handler, FakeSessionManager Session) Sut(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new Stub(responder);
        var session = new FakeSessionManager();
        return (new ActionFlowApiClient(new HttpClient(handler), session), handler, session);
    }

    [Fact]
    public async Task Start_posts_to_the_instance_action_route_and_reads_the_first_step()
    {
        var instance = Guid.NewGuid();
        var (client, handler, _) = Sut(_ => Json(HttpStatusCode.OK,
            """{"flowId":"f1","step":{"id":"s1","title":"T","mode":"ClientValue","clientValueKind":"k","clientValueHints":{"a":"b"}}}"""));

        var started = await client.StartAsync(instance, "phone");

        handler.Requests.Should().ContainSingle().Which.Should().Be((HttpMethod.Post, $"/api/plugins/{instance}/actions/phone/start", (string?)null));
        started.FlowId.Should().Be("f1");
        started.Step.Mode.Should().Be("ClientValue");
        started.Step.ClientValueKind.Should().Be("k");
        started.Step.ClientValueHints.Should().ContainKey("a");
    }

    [Fact]
    public async Task Submit_sends_the_step_id_and_answers_to_the_flow_route()
    {
        var (client, handler, _) = Sut(_ => Json(HttpStatusCode.OK, """{"done":true,"actionResult":{"k":"v"}}"""));

        var response = await client.SubmitAsync("f1", "s1", new Dictionary<string, object?> { ["value"] = "abc" });

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.Path.Should().Be("/api/plugins/config-flow/f1/submit");
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("stepId").GetString().Should().Be("s1");
        body.RootElement.GetProperty("answers").GetProperty("value").GetString().Should().Be("abc");
        response.Done.Should().BeTrue();
        response.ActionResult.Should().ContainKey("k");
    }

    [Fact]
    public async Task Abort_accepts_an_empty_204()
    {
        var (client, handler, _) = Sut(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.AbortAsync("f1");

        handler.Requests.Should().ContainSingle().Which.Path.Should().Be("/api/plugins/config-flow/f1/abort");
    }

    [Fact]
    public async Task A_failure_carries_the_status_and_the_problem_detail()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.TooManyRequests, """{"title":"Too many","detail":"Finish a flow first."}"""));

        var act = () => client.StartAsync(Guid.NewGuid(), "phone");

        var failure = (await act.Should().ThrowAsync<ApiException>()).Which;
        failure.StatusCode.Should().Be(429);
        failure.Message.Should().Be("Finish a flow first.");
    }

    [Fact]
    public async Task A_401_signals_the_session_teardown_and_still_throws()
    {
        var (client, _, session) = Sut(_ => Json(HttpStatusCode.Unauthorized, "{}"));

        var act = () => client.GetInstancesAsync();

        await act.Should().ThrowAsync<ApiException>();
        session.UnauthorizedNotifications.Should().Be(1);
    }
}
