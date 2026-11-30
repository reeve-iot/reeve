using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class ExternalGatewayParityTests
{
    private static readonly string?[] UrlList =
    [
        null,
        "",
        "   ",
        "not a url",
        "gw.example",
        "/relative/path",
        "file:///srv/gateway",
        "mailto:ops@example.com",
        "wss://gw.example",
        "  ws://gw.example:8080/p  ",
        "http://gw.example",
        "https://GW.Example:443/",
        "WSS://gw.example/ws/workloads",
        "ftp://gw.example",
        "ws://[::1]:8080",
        "ws://reeve-backend.reeve.svc.cluster.local",
        "wss://x.ns.svc",
        "wss://X.NS.SVC:8443",
        "wss://a.svc.b.example",
        "wss://svc.example",
        "wss://mysvc.example",
    ];

    public static TheoryData<string?> Urls()
    {
        var data = new TheoryData<string?>();
        foreach (var url in UrlList)
        {
            data.Add(url);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Urls))]
    public void The_validation_is_the_reference_validation(string? url)
    {
        var actual = ExternalGatewayUrlValidation.Validate(url);

        var recorded = JsonSerializer.Serialize(new
        {
            actual.Errors, actual.Warnings, actual.NormalizedUrl, actual.Ok, actual.FirstError,
        });
        ValidationTable.Should().ContainKey(Key(url));
        recorded.Should().Be(ValidationTable[Key(url)]);
    }

    [Theory]
    [MemberData(nameof(Urls))]
    public void The_manual_preflight_checks_are_the_reference_checks(string? url)
    {
        var recorded = JsonSerializer.Serialize(ManualGatewayPreflightChecks.For(url));

        PreflightTable.Should().ContainKey(Key(url));
        recorded.Should().Be(PreflightTable[Key(url)]);
    }

    [Fact]
    public void The_tables_cover_the_urls_and_nothing_else()
    {
        var keys = UrlList.Select(Key).ToList();
        ValidationTable.Keys.Should().BeEquivalentTo(keys);
        PreflightTable.Keys.Should().BeEquivalentTo(keys);
    }

    public static TheoryData<string, string, bool, bool?> Gateways() => new()
    {
        { FakeGateway.Upgrade, "ws://127.0.0.1:{port}", true, true },
        { FakeGateway.Upgrade, "ws://127.0.0.1:{port}/base/", true, true },
        { FakeGateway.Upgrade, "http://127.0.0.1:{port}", true, true },
        { FakeGateway.PlainHttpAtOnce, "https://127.0.0.1:{port}", false, false },
        { FakeGateway.PlainHttpAtOnce, "wss://127.0.0.1:{port}", false, false },
        { FakeGateway.Upgrade, "ftp://127.0.0.1:{port}", false, false },
        { "401 Unauthorized", "ws://127.0.0.1:{port}", true, true },
        { "403 Forbidden", "ws://127.0.0.1:{port}", true, true },
        { "404 Not Found", "ws://127.0.0.1:{port}", true, null },
        { "200 OK", "http://127.0.0.1:{port}", true, null },
        { "502 Bad Gateway", "ws://127.0.0.1:{port}", true, null },
        { FakeGateway.Silent, "ws://127.0.0.1:{port}", false, false },
        { "closed", "ws://127.0.0.1:{port}", false, false },
        { "closed", "ws://reeve-backend.reeve.svc.cluster.local:{port}", false, false },
        { "closed", "  ", false, false },
    };

    [Theory]
    [MemberData(nameof(Gateways))]
    public async Task The_manual_probe_gives_the_recorded_verdict(string answer, string urlTemplate, bool reachable, bool? upgrade)
    {
        await using var gateway = answer == "closed" ? null : FakeGateway.Start(answer);
        var url = urlTemplate.Replace("{port}", (gateway?.Port ?? FakeGateway.Closed()).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var time = new FakeTimeProvider();
        var probing = Probe(time).ProbeAsync(url, CancellationToken.None);
        if (answer == FakeGateway.Silent)
        {
            await gateway!.HandshakeRead.WaitAsync(TimeSpan.FromSeconds(30));
            time.Advance(ClientWebSocketGatewayUpgradeProbe.DefaultTimeout);
        }

        var actual = await probing.WaitAsync(TimeSpan.FromSeconds(30));

        actual.GatewayReachable.Should().Be(reachable, actual.Message);
        actual.WebSocketUpgradeSupported.Should().Be(upgrade);
    }

    [Fact]
    public async Task A_callers_cancellation_escapes()
    {
        await using var gateway = FakeGateway.Start(FakeGateway.Silent);
        var url = $"ws://127.0.0.1:{gateway.Port}";
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Probe(new FakeTimeProvider()).Invoking(p => p.ProbeAsync(url, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    private static ManualGatewayProbe Probe(TimeProvider time) => new(
        new ClientWebSocketGatewayUpgradeProbe(
            NullLogger<ClientWebSocketGatewayUpgradeProbe>.Instance, ClientWebSocketGatewayUpgradeProbe.DefaultTimeout,
            Reeve.Infrastructure.Security.HostTlsTrust.None, time),
        NullLogger<ManualGatewayProbe>.Instance);

    private static string Key(string? url) => url is null ? "(null)" : "[" + url + "]";

    private static readonly IReadOnlyDictionary<string, string> ValidationTable = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["(null)"] = "{\"Errors\":[\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\"}",
        ["[   ]"] = "{\"Errors\":[\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\"}",
        ["[  ws://gw.example:8080/p  ]"] = "{\"Errors\":[],\"Warnings\":[\"externalGatewayUrl \\u0027ws://gw.example:8080/p\\u0027 uses a non-TLS scheme (\\u0027ws://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\"],\"NormalizedUrl\":\"ws://gw.example:8080/p\",\"Ok\":true,\"FirstError\":null}",
        ["[/relative/path]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027/relative/path\\u0027 has no host \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027/relative/path\\u0027 has no host \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you).\"}",
        ["[WSS://gw.example/ws/workloads]"] = "{\"Errors\":[],\"Warnings\":[],\"NormalizedUrl\":\"wss://gw.example/ws/workloads\",\"Ok\":true,\"FirstError\":null}",
        ["[]"] = "{\"Errors\":[\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\"}",
        ["[file:///srv/gateway]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027file:///srv/gateway\\u0027 has no host \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027file:///srv/gateway\\u0027 has no host \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you).\"}",
        ["[ftp://gw.example]"] = "{\"Errors\":[],\"Warnings\":[\"externalGatewayUrl \\u0027ftp://gw.example\\u0027 uses a non-TLS scheme (\\u0027ftp://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\"],\"NormalizedUrl\":\"ftp://gw.example/\",\"Ok\":true,\"FirstError\":null}",
        ["[gw.example]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027gw.example\\u0027 is not a valid absolute URL \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you) (scheme \\u002B host).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027gw.example\\u0027 is not a valid absolute URL \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you) (scheme \\u002B host).\"}",
        ["[http://gw.example]"] = "{\"Errors\":[],\"Warnings\":[\"externalGatewayUrl \\u0027http://gw.example\\u0027 uses a non-TLS scheme (\\u0027http://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\"],\"NormalizedUrl\":\"http://gw.example/\",\"Ok\":true,\"FirstError\":null}",
        ["[https://GW.Example:443/]"] = "{\"Errors\":[],\"Warnings\":[],\"NormalizedUrl\":\"https://gw.example/\",\"Ok\":true,\"FirstError\":null}",
        ["[mailto:ops@example.com]"] = "{\"Errors\":[],\"Warnings\":[\"externalGatewayUrl \\u0027mailto:ops@example.com\\u0027 uses a non-TLS scheme (\\u0027mailto://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\"],\"NormalizedUrl\":\"mailto:ops@example.com\",\"Ok\":true,\"FirstError\":null}",
        ["[not a url]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027not a url\\u0027 is not a valid absolute URL \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you) (scheme \\u002B host).\"],\"Warnings\":[],\"NormalizedUrl\":null,\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027not a url\\u0027 is not a valid absolute URL \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you) (scheme \\u002B host).\"}",
        ["[ws://[::1]:8080]"] = "{\"Errors\":[],\"Warnings\":[\"externalGatewayUrl \\u0027ws://[::1]:8080\\u0027 uses a non-TLS scheme (\\u0027ws://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\"],\"NormalizedUrl\":\"ws://[::1]:8080/\",\"Ok\":true,\"FirstError\":null}",
        ["[ws://reeve-backend.reeve.svc.cluster.local]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027ws://reeve-backend.reeve.svc.cluster.local\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027reeve-backend.reeve.svc.cluster.local\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"],\"Warnings\":[\"externalGatewayUrl \\u0027ws://reeve-backend.reeve.svc.cluster.local\\u0027 uses a non-TLS scheme (\\u0027ws://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\"],\"NormalizedUrl\":\"ws://reeve-backend.reeve.svc.cluster.local/\",\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027ws://reeve-backend.reeve.svc.cluster.local\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027reeve-backend.reeve.svc.cluster.local\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"}",
        ["[wss://X.NS.SVC:8443]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027wss://X.NS.SVC:8443\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027x.ns.svc\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"],\"Warnings\":[],\"NormalizedUrl\":\"wss://x.ns.svc:8443/\",\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027wss://X.NS.SVC:8443\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027x.ns.svc\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"}",
        ["[wss://a.svc.b.example]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027wss://a.svc.b.example\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027a.svc.b.example\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"],\"Warnings\":[],\"NormalizedUrl\":\"wss://a.svc.b.example/\",\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027wss://a.svc.b.example\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027a.svc.b.example\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"}",
        ["[wss://gw.example]"] = "{\"Errors\":[],\"Warnings\":[],\"NormalizedUrl\":\"wss://gw.example/\",\"Ok\":true,\"FirstError\":null}",
        ["[wss://mysvc.example]"] = "{\"Errors\":[],\"Warnings\":[],\"NormalizedUrl\":\"wss://mysvc.example/\",\"Ok\":true,\"FirstError\":null}",
        ["[wss://svc.example]"] = "{\"Errors\":[],\"Warnings\":[],\"NormalizedUrl\":\"wss://svc.example/\",\"Ok\":true,\"FirstError\":null}",
        ["[wss://x.ns.svc]"] = "{\"Errors\":[\"externalGatewayUrl \\u0027wss://x.ns.svc\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027x.ns.svc\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"],\"Warnings\":[],\"NormalizedUrl\":\"wss://x.ns.svc/\",\"Ok\":false,\"FirstError\":\"externalGatewayUrl \\u0027wss://x.ns.svc\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027x.ns.svc\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\"}",
    };

    private static readonly IReadOnlyDictionary<string, string> PreflightTable = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["(null)"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[   ]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[  ws://gw.example:8080/p  ]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027ws://gw.example:8080/p\\u0027 is valid and externally addressable.\",\"FixSnippet\":null},{\"Id\":\"external-gateway-url-tls\",\"Severity\":1,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027ws://gw.example:8080/p\\u0027 uses a non-TLS scheme (\\u0027ws://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\",\"FixSnippet\":\"Use a \\u0027wss://\\u0027 / \\u0027https://\\u0027 URL for a real deployment.\"}]",
        ["[/relative/path]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027/relative/path\\u0027 has no host \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[WSS://gw.example/ws/workloads]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027wss://gw.example/ws/workloads\\u0027 is valid and externally addressable.\",\"FixSnippet\":null}]",
        ["[]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl required before any artifact renders \\u2014 set the externally-reachable base URL of the Reeve backend/gateway (Workloads settings \\u2192 manual.externalGatewayUrl).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[file:///srv/gateway]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027file:///srv/gateway\\u0027 has no host \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[ftp://gw.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027ftp://gw.example/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null},{\"Id\":\"external-gateway-url-tls\",\"Severity\":1,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027ftp://gw.example\\u0027 uses a non-TLS scheme (\\u0027ftp://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\",\"FixSnippet\":\"Use a \\u0027wss://\\u0027 / \\u0027https://\\u0027 URL for a real deployment.\"}]",
        ["[gw.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027gw.example\\u0027 is not a valid absolute URL \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you) (scheme \\u002B host).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[http://gw.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027http://gw.example/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null},{\"Id\":\"external-gateway-url-tls\",\"Severity\":1,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027http://gw.example\\u0027 uses a non-TLS scheme (\\u0027http://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\",\"FixSnippet\":\"Use a \\u0027wss://\\u0027 / \\u0027https://\\u0027 URL for a real deployment.\"}]",
        ["[https://GW.Example:443/]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027https://gw.example/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null}]",
        ["[mailto:ops@example.com]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027mailto:ops@example.com\\u0027 is valid and externally addressable.\",\"FixSnippet\":null},{\"Id\":\"external-gateway-url-tls\",\"Severity\":1,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027mailto:ops@example.com\\u0027 uses a non-TLS scheme (\\u0027mailto://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\",\"FixSnippet\":\"Use a \\u0027wss://\\u0027 / \\u0027https://\\u0027 URL for a real deployment.\"}]",
        ["[not a url]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027not a url\\u0027 is not a valid absolute URL \\u2014 it must be a full URL such as \\u0027wss://gateway.example.com\\u0027 (scheme \\u002B host, no path \\u2014 the /ws/workloads/{id} endpoint path is appended for you) (scheme \\u002B host).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[ws://[::1]:8080]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027ws://[::1]:8080/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null},{\"Id\":\"external-gateway-url-tls\",\"Severity\":1,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027ws://[::1]:8080\\u0027 uses a non-TLS scheme (\\u0027ws://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\",\"FixSnippet\":\"Use a \\u0027wss://\\u0027 / \\u0027https://\\u0027 URL for a real deployment.\"}]",
        ["[ws://reeve-backend.reeve.svc.cluster.local]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027ws://reeve-backend.reeve.svc.cluster.local\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027reeve-backend.reeve.svc.cluster.local\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"},{\"Id\":\"external-gateway-url-tls\",\"Severity\":1,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027ws://reeve-backend.reeve.svc.cluster.local\\u0027 uses a non-TLS scheme (\\u0027ws://\\u0027). Rendered artifacts must use \\u0027wss://\\u0027 / \\u0027https://\\u0027 for a real deployment \\u2014 plain \\u0027ws://\\u0027 / \\u0027http://\\u0027 is acceptable only for a local/lab setup.\",\"FixSnippet\":\"Use a \\u0027wss://\\u0027 / \\u0027https://\\u0027 URL for a real deployment.\"}]",
        ["[wss://X.NS.SVC:8443]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027wss://X.NS.SVC:8443\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027x.ns.svc\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[wss://a.svc.b.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027wss://a.svc.b.example\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027a.svc.b.example\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
        ["[wss://gw.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027wss://gw.example/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null}]",
        ["[wss://mysvc.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027wss://mysvc.example/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null}]",
        ["[wss://svc.example]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":0,\"Passed\":true,\"Message\":\"External gateway URL \\u0027wss://svc.example/\\u0027 is valid and externally addressable.\",\"FixSnippet\":null}]",
        ["[wss://x.ns.svc]"] = "[{\"Id\":\"external-gateway-url\",\"Severity\":2,\"Passed\":false,\"Message\":\"externalGatewayUrl \\u0027wss://x.ns.svc\\u0027 points at a cluster-internal Kubernetes Service address (\\u0027x.ns.svc\\u0027). The manually-deployed sidecar runs OUTSIDE the cluster and cannot resolve cluster-internal \\u0027.svc\\u0027 DNS \\u2014 use the externally-reachable ingress/reverse-proxy URL instead (typically the same https:// origin the Reeve UI/API already use).\",\"FixSnippet\":\"Set an externally-reachable gateway URL in Workloads settings \\u2192 manual.externalGatewayUrl (typically the same https:// origin the Reeve UI/API already use).\"}]",
    };
}
