using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEgressPathRedactionTests
{
    private const string WebhookId = "1122334455667788990";
    private const string Token = "Zq9-webhookSecret_AbCdEf0123456789xyzTOKEN";
    private const string WebhookUrl = $"https://discord.com/api/webhooks/{WebhookId}/{Token}";

    private readonly CapturingLogger _logger = new();
    private readonly List<BlockedEgressSignal> _blocked = new();

    [Fact]
    public async Task A_successful_call_logs_the_host_and_status_but_not_the_token()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.PostAsync(WebhookUrl, new StringContent("{}"));

        var line = _logger.Entries.Should().ContainSingle().Subject;
        line.Message.Should().Contain("POST").And.Contain("discord.com").And.Contain("204");
        AssertNothingCarries(Token);
        AssertNothingCarries(WebhookId);
    }

    [Fact]
    public async Task A_faulted_call_logs_its_failure_without_the_token()
    {
        using var client = Egress(["discord.com"], _ => throw new HttpRequestException("connection reset"));

        await ((Func<Task>)(() => client.PostAsync(WebhookUrl, new StringContent("{}"))))
            .Should().ThrowAsync<HttpRequestException>();

        _logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("discord.com"));
        AssertNothingCarries(Token);
    }

    [Fact]
    public async Task A_denied_call_records_its_blocked_egress_row_without_the_token()
    {
        using var client = Egress(["api.example.com"], _ => new HttpResponseMessage(HttpStatusCode.OK));

        await ((Func<Task>)(() => client.PostAsync(WebhookUrl, new StringContent("{}"))))
            .Should().ThrowAsync<PluginEgressNotAllowedException>();

        _blocked.Should().ContainSingle().Which.Host.Should().Be("discord.com");
        AssertNothingCarries(Token);
    }

    [Fact]
    public async Task A_redirect_hop_to_a_token_bearing_path_is_logged_without_the_token()
    {
        using var client = Egress(["cdn.example.com"], request =>
        {
            if (request.RequestUri!.AbsolutePath != "/start") return new HttpResponseMessage(HttpStatusCode.OK);
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri($"https://cdn.example.com/files/{Token}");
            return redirect;
        });

        await client.GetAsync("https://cdn.example.com/start");

        _logger.Entries.Should().HaveCount(2);
        AssertNothingCarries(Token);
    }

    [Fact]
    public async Task A_path_template_the_plugin_names_is_logged_in_place_of_the_path()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookUrl);
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, "/api/webhooks/{id}/{token}");

        await client.SendAsync(request);

        _logger.Entries.Should().ContainSingle().Which.Message
            .Should().Contain("discord.com/api/webhooks/{id}/{token}");
        AssertNothingCarries(Token);
    }

    [Fact]
    public async Task A_path_template_cannot_smuggle_a_query_or_a_forged_log_line()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookUrl);
        request.Options.Set(PluginHttpRequestOptions.PathTemplate,
            "api/webhooks/{id}\r\nPlugin HTTP GET forged -> 200?token=smuggled");

        await client.SendAsync(request);

        var message = _logger.Entries.Should().ContainSingle().Subject.Message;
        message.Should().Contain("discord.com/api/webhooks/{id}");
        message.Should().NotContain("\r").And.NotContain("\n").And.NotContain("smuggled");
        AssertNothingCarries(Token);
    }

    [Fact]
    public async Task A_path_template_cannot_fake_a_line_break_or_a_status()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookUrl);
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, "/api/webhooks\u2028Plugin HTTP GET x -> 200 \u202e{id}");

        await client.SendAsync(request);

        _logger.Entries.Should().ContainSingle().Which.Values["Path"].Should().Be("/api/webhooksPluginHTTPGETx-200{id}");
    }

    [Fact]
    public async Task A_template_interpolated_by_mistake_is_replaced_by_the_fingerprint()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookUrl);
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, $"/api/webhooks/{{id}}/{Token}");

        await client.SendAsync(request);

        _logger.Entries.Should().ContainSingle().Which.Values["Path"].Should().BeOfType<string>()
            .Which.Should().StartWith("/<redacted:");
        AssertNothingCarries(Token);
    }

    [Fact]
    public async Task A_template_naming_a_long_route_word_of_the_path_is_kept()
    {
        using var client = Egress(["api.spotify.com"], _ => new HttpResponseMessage(HttpStatusCode.OK));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/currently-playing");
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, "/v1/me/player/currently-playing");

        await client.SendAsync(request);

        _logger.Entries.Should().ContainSingle().Which.Values["Path"].Should().Be("/v1/me/player/currently-playing");
    }

    [Fact]
    public async Task A_token_interpolated_past_the_length_cut_is_still_caught()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var request = new HttpRequestMessage(HttpMethod.Post, WebhookUrl);
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, "/" + new string('a', 185) + "/" + Token);

        await client.SendAsync(request);

        _logger.Entries.Should().ContainSingle().Which.Values["Path"].Should().BeOfType<string>()
            .Which.Should().StartWith("/<redacted:");
        AssertNothingCarries(Token[..10]);
    }

    [Fact]
    public async Task Calls_to_one_path_share_a_fingerprint_that_another_path_does_not()
    {
        using var client = Egress(["discord.com"], _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.PostAsync(WebhookUrl, new StringContent("{}"));
        await client.PostAsync(WebhookUrl, new StringContent("{}"));
        await client.PostAsync($"https://discord.com/api/webhooks/{WebhookId}/another-token", new StringContent("{}"));

        var paths = _logger.Entries.Select(e => e.Values["Path"]).ToList();
        paths[0].Should().Be(paths[1]);
        paths[2].Should().NotBe(paths[0]);
    }

    private void AssertNothingCarries(string secret)
    {
        foreach (var entry in _logger.Entries)
        {
            entry.Message.Should().NotContain(secret);
            entry.Values.Values.Select(v => v?.ToString() ?? string.Empty).Should().NotContain(v => v.Contains(secret));
        }
        _blocked.Should().NotContain(s => (s.Host + s.Reason + s.ResolvedIp).Contains(secret));
    }

    private HttpClient Egress(string[] grantedHosts, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var blocked = Substitute.For<IBlockedEgressRecorder>();
        blocked.When(b => b.Record(Arg.Any<BlockedEgressSignal>())).Do(call => _blocked.Add(call.Arg<BlockedEgressSignal>()));

        var sink = new PluginHttpCallSink(_logger, new Reeve.Infrastructure.Security.OpenEgressAlerts(), "acme.discord", Guid.NewGuid(), blocked);
        var egress = new PooledHttpEgress(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens(grantedHosts)), "acme.discord", _logger, sink,
            new StubHandler(respond), _ => throw new InvalidOperationException("no pinning in these tests"),
            new PluginEgressOptions().MaxResponseContentBufferBytes);
        return egress.CreateHttpClient();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    internal sealed record LogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Values);

    private sealed class CapturingLogger : ILogger
    {
        private readonly List<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries { get { lock (_entries) return _entries.ToList(); } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.ToDictionary(p => p.Key, p => p.Value)
                : new Dictionary<string, object?>();
            lock (_entries) _entries.Add(new LogEntry(logLevel, formatter(state, exception), values));
        }
    }
}
