using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ClusterAnswerHandlerTests
{
    [Theory]
    [InlineData("GET", false)]
    [InlineData("POST", true)]
    public async Task Admission_refusal_retries_once_after_header_and_resends_body(string method, bool hasBody)
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        string? sentBody = null;
        string? requestHeader = null;
        using var client = Client(clock, async (request, ct) =>
        {
            calls++;
            requestHeader = request.Headers.GetValues("X-Request-Proof").SingleOrDefault();
            if (hasBody) sentBody = await request.Content!.ReadAsStringAsync(ct);
            return calls == 1 ? Refusal("replica_fenced", "00:00:05") : new(HttpStatusCode.OK);
        });
        using var request = new HttpRequestMessage(new HttpMethod(method), "https://reeve.test/api/devices");
        request.Headers.Add("X-Request-Proof", "same-request");
        if (hasBody) request.Content = new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json");
        var sending = client.SendAsync(request);
        calls.Should().Be(1);
        clock.Advance(TimeSpan.FromMilliseconds(4900));
        calls.Should().Be(1, "the five second Retry-After has not elapsed");
        clock.Advance(TimeSpan.FromMilliseconds(100));
        using var response = await sending;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        calls.Should().Be(2);
        requestHeader.Should().Be("same-request");
        if (hasBody) sentBody.Should().Be("{\"enabled\":true}");
    }

    [Fact]
    public async Task The_refused_response_is_disposed_before_the_retry_is_sent()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        TrackedResponse? first = null;
        var firstDisposedAtRetry = false;
        using var client = Client(clock, (_, _) =>
        {
            if (++calls == 1)
            {
                first = new TrackedResponse(Refusal("replica_fenced"));
                return Task.FromResult<HttpResponseMessage>(first);
            }

            firstDisposedAtRetry = first!.Disposed;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var sending = client.GetAsync("https://reeve.test");
        clock.Advance(TimeSpan.FromSeconds(1));
        using var response = await sending;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        firstDisposedAtRetry.Should().BeTrue();
    }

    [Fact]
    public async Task Missing_retry_after_waits_one_second_and_second_refusal_is_returned_without_third_attempt()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        using var client = Client(clock, (_, _) => { calls++; return Task.FromResult(Refusal("replica_behind")); });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://reeve.test");
        var sending = client.SendAsync(request);
        calls.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var response = await sending;
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task Http_date_retry_after_is_honoured()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        using var client = Client(clock, (_, _) =>
        {
            calls++;
            var response = calls == 1 ? Refusal("replica_fenced") : new HttpResponseMessage(HttpStatusCode.OK);
            if (calls == 1) response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(4));
            return Task.FromResult(response);
        });
        var sending = client.GetAsync("https://reeve.test");
        clock.Advance(TimeSpan.FromSeconds(3));
        await Task.Yield();
        calls.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var response = await sending;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task Refusal_retries_only_once_and_write_outcomes_are_typed()
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        using var client = Client(clock, (_, _) => Task.FromResult(++calls <= 2 ? Refusal("replica_not_serving", "00:00:00") : new(HttpStatusCode.OK)));
        using var response = await client.GetAsync("https://reeve.test");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        calls.Should().Be(2);

        using var writes = Client(clock, (_, _) => Task.FromResult(Problem(HttpStatusCode.ServiceUnavailable, "write_refused")));
        var act = () => writes.GetAsync("https://reeve.test");
        var refused = await act.Should().ThrowAsync<WriteRefusedException>();
        refused.Which.Should().BeAssignableTo<ApiException>().Which.StatusCode.Should().Be(503);
        refused.Which.ErrorCode.Should().Be("write_refused");
    }


    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "write_refused")]
    [InlineData(HttpStatusCode.Accepted, "write_unconfirmed")]
    public async Task Retried_response_uses_the_same_write_classification(HttpStatusCode status, string code)
    {
        var clock = new FakeTimeProvider();
        var calls = 0;
        using var client = Client(clock, (_, _) => Task.FromResult(++calls == 1
            ? Refusal("replica_behind", "00:00:00")
            : Problem(status, code)));
        var act = () => client.PostAsync("https://reeve.test", new StringContent("{}"));
        if (code == "write_refused") await act.Should().ThrowAsync<WriteRefusedException>();
        else await act.Should().ThrowAsync<WriteUnconfirmedException>();
        calls.Should().Be(2);
    }

    [Fact]
    public async Task Unconfirmed_response_is_typed_and_unrecognized_response_is_unchanged()
    {
        using var client = Client(new FakeTimeProvider(), (_, _) => Task.FromResult(Problem(HttpStatusCode.Accepted, "write_unconfirmed")));
        var act = () => client.GetAsync("https://reeve.test");
        await act.Should().ThrowAsync<WriteUnconfirmedException>();

        var calls = 0;
        using var plain = Client(new FakeTimeProvider(), (_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("not json") });
        });
        using var response = await plain.GetAsync("https://reeve.test");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Be("not json");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task Api_problem_parser_populates_code_and_retry_after()
    {
        using var response = Problem(HttpStatusCode.ServiceUnavailable, "replica_fenced", "00:00:03");
        var exception = await ApiProblemDetails.CreateExceptionAsync(response, CancellationToken.None);
        exception.ErrorCode.Should().Be("replica_fenced");
        exception.RetryAfter.Should().Be(TimeSpan.FromSeconds(3));

        using var dated = Problem(HttpStatusCode.ServiceUnavailable, "replica_fenced");
        dated.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(10));
        (await ApiProblemDetails.CreateExceptionAsync(dated, CancellationToken.None)).RetryAfter.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task Cancellation_during_admission_wait_is_observed()
    {
        var clock = new FakeTimeProvider();
        using var client = Client(clock, (_, _) => Task.FromResult(Refusal("replica_fenced")));
        using var cts = new CancellationTokenSource();
        var sending = client.GetAsync("https://reeve.test", cts.Token);
        cts.Cancel();
        await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
    }

    private static HttpClient Client(FakeTimeProvider clock, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new ClusterAnswerHandler(clock) { InnerHandler = new DelegateHandler(send) });

    private static HttpResponseMessage Refusal(string code, string? retryAfter = null) =>
        Problem(HttpStatusCode.ServiceUnavailable, code, retryAfter);

    private static HttpResponseMessage Problem(HttpStatusCode status, string code, string? retryAfter = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent($"{{\"title\":\"refused\",\"errorCode\":\"{code}\"}}", Encoding.UTF8, "application/problem+json")
        };
        if (retryAfter is not null) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Parse(retryAfter));
        return response;
    }

    private sealed class TrackedResponse : HttpResponseMessage
    {
        public TrackedResponse(HttpResponseMessage from) : base(from.StatusCode)
        {
            Content = from.Content;
            foreach (var header in from.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
