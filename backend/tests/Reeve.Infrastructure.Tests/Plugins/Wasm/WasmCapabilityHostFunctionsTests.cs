using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmCapabilityHostFunctionsTests
{
    private const int GuestTimeoutMs = 200;

    private static WasmCapabilityHostFunctions Sut(IPluginHostServices host)
        => new(host, NullLogger.Instance, config: null, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    private static (bool Ok, string? Error, string? Code, JsonElement Value, string? Message) ParseEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ok = root.GetProperty("ok").GetBoolean();
        var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var value = root.TryGetProperty("value", out var v) ? v.Clone() : default;
        var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        return (ok, error, code, value, message);
    }

    private static WasmCapabilityHostFunctions HttpFetchSut(HttpMessageHandler handler)
    {
        var host = Substitute.For<IPluginHostServices>();
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(ci => new HttpClient(handler)
        {
            Timeout = ci.Arg<PluginHttpClientOptions>().Timeout ?? TimeSpan.FromSeconds(100),
        });
        host.TryGet<IHttpEgress>().Returns(egress);
        return Sut(host);
    }

    [Fact]
    public void Secret_protect_then_unprotect_round_trips_via_host_data_protector()
    {
        var host = Substitute.For<IPluginHostServices>();
        var dp = Substitute.For<IPluginDataProtector>();
        dp.Protect(Arg.Any<byte[]>()).Returns(ci => ((byte[])ci[0]).Reverse().ToArray());
        dp.Unprotect(Arg.Any<byte[]>()).Returns(ci => ((byte[])ci[0]).Reverse().ToArray());
        host.DataProtector.Returns(dp);
        var sut = Sut(host);

        var original = Encoding.UTF8.GetBytes("super-secret-token");
        var protectReq = JsonSerializer.Serialize(new { dataB64 = Convert.ToBase64String(original) });

        var protectedEnv = ParseEnvelope(sut.InvokeCapability("secret_protect", protectReq));
        protectedEnv.Ok.Should().BeTrue();
        var protectedB64 = protectedEnv.Value.GetProperty("protectedB64").GetString()!;

        var unprotectReq = JsonSerializer.Serialize(new { protectedB64 });
        var unprotectedEnv = ParseEnvelope(sut.InvokeCapability("secret_unprotect", unprotectReq));
        unprotectedEnv.Ok.Should().BeTrue();
        var roundTripped = Convert.FromBase64String(unprotectedEnv.Value.GetProperty("dataB64").GetString()!);

        roundTripped.Should().Equal(original);
    }

    [Fact]
    public void Audit_write_delegates_to_the_instance_bound_audit_sink()
    {
        var host = Substitute.For<IPluginHostServices>();
        var audit = Substitute.For<IPluginAuditSink>();
        host.AuditSink.Returns(audit);
        var sut = Sut(host);

        var req = JsonSerializer.Serialize(new { action = "sent", entityType = "notification" });
        var env = ParseEnvelope(sut.InvokeCapability("audit_write", req));

        env.Ok.Should().BeTrue();
        audit.Received(1).WriteAsync("sent", "notification", null, null, Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Http_fetch_when_http_outbound_not_granted_returns_permission_denied()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns((IHttpEgress?)null);
        var sut = Sut(host);

        var req = JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/ping" });
        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.HttpOutbound);
    }

    [Fact]
    public void Http_fetch_when_granted_delegates_through_the_ssrf_guarded_egress()
    {
        var host = Substitute.For<IPluginHostServices>();
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>())
            .Returns(new HttpClient(new StubHandler(HttpStatusCode.OK, "pong")));
        host.TryGet<IHttpEgress>().Returns(egress);
        var sut = Sut(host);

        var req = JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/ping" });
        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", req));

        env.Ok.Should().BeTrue();
        env.Value.GetProperty("status").GetInt32().Should().Be(200);
        Encoding.UTF8.GetString(Convert.FromBase64String(env.Value.GetProperty("bodyB64").GetString()!))
            .Should().Be("pong");

        egress.Received().CreateHttpClient(Arg.Is<PluginHttpClientOptions>(o => o.Timeout > TimeSpan.Zero));
    }

    [Fact]
    public void Http_fetch_with_missing_url_returns_invalid_request()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(Substitute.For<IHttpEgress>());
        var sut = Sut(host);

        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", JsonSerializer.Serialize(new { method = "GET" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
    }

    [Fact]
    public void Http_fetch_returns_a_body_of_exactly_the_limit()
    {
        var handler = new ContentHandler(() => new ByteArrayContent(new byte[WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes]));
        var sut = HttpFetchSut(handler);

        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/big" })));

        env.Ok.Should().BeTrue();
        Convert.FromBase64String(env.Value.GetProperty("bodyB64").GetString()!)
            .Should().HaveCount(WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes);
    }

    [Fact]
    public void Http_fetch_refuses_a_body_one_byte_over_the_limit_that_declares_no_length()
    {
        var handler = new ContentHandler(() => new UnknownLengthContent(new byte[WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes + 1]));
        var sut = HttpFetchSut(handler);

        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/big" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Message.Should().Contain(WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Http_fetch_refuses_a_declared_length_over_the_limit_without_reading_the_body()
    {
        var handler = new ContentHandler(() => new DeclaredLengthContent(WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes + 1L));
        var sut = HttpFetchSut(handler);

        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/big" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Message.Should().Contain(WasmCapabilityHostFunctions.MaxHttpFetchBodyBytes.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Http_fetch_head_of_a_resource_over_the_limit_returns_its_status_and_headers()
    {
        var handler = new BodilessHandler(HttpStatusCode.OK, 5 * 1024 * 1024);
        var sut = HttpFetchSut(handler);

        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", JsonSerializer.Serialize(new { method = "HEAD", url = "https://example.test/big" })));

        env.Ok.Should().BeTrue();
        env.Value.GetProperty("status").GetInt32().Should().Be(200);
        env.Value.GetProperty("headers").GetProperty("Content-Length").GetString().Should().Be("5242880");
        env.Value.GetProperty("bodyB64").GetString().Should().BeEmpty();
    }

    [Fact]
    public void Http_fetch_no_content_with_a_declared_length_returns_its_status()
    {
        var handler = new BodilessHandler(HttpStatusCode.NoContent, 5 * 1024 * 1024);
        var sut = HttpFetchSut(handler);

        var env = ParseEnvelope(sut.InvokeCapability("http_fetch", JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/nothing" })));

        env.Ok.Should().BeTrue();
        env.Value.GetProperty("status").GetInt32().Should().Be(204);
    }

    [Fact]
    public async Task Http_fetch_still_times_out_while_reading_the_body()
    {
        var handler = new ContentHandler(() => new StallingContent());
        var sut = HttpFetchSut(handler);

        var req = JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/slow", timeoutMs = 200 });
        var env = ParseEnvelope(await Task.Run(() => sut.InvokeCapability("http_fetch", req)).WaitAsync(TimeSpan.FromSeconds(30)));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
    }

    [Fact]
    public async Task Http_fetch_that_stalls_before_headers_reports_a_timeout()
    {
        var sut = HttpFetchSut(new StallingHandler());

        var req = JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/slow", timeoutMs = GuestTimeoutMs });
        var env = ParseEnvelope(await Task.Run(() => sut.InvokeCapability("http_fetch", req)).WaitAsync(TimeSpan.FromSeconds(30)));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Message.Should().Contain("timed out");
        env.Message.Should().Contain(GuestTimeoutMs.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Http_fetch_lowers_a_guest_timeout_above_the_host_call_deadline()
    {
        var host = Substitute.For<IPluginHostServices>();
        var egress = Substitute.For<IHttpEgress>();
        PluginHttpClientOptions? requested = null;
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(ci =>
        {
            requested = ci.Arg<PluginHttpClientOptions>();
            return new HttpClient(new StallingHandler()) { Timeout = requested.Timeout!.Value };
        });
        host.TryGet<IHttpEgress>().Returns(egress);
        var sut = new WasmCapabilityHostFunctions(
            host, NullLogger.Instance, config: null, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            hostCallDeadline: TimeSpan.FromMilliseconds(150));

        var req = JsonSerializer.Serialize(new { method = "GET", url = "https://example.test/slow", timeoutMs = int.MaxValue });
        var env = ParseEnvelope(await Task.Run(() => sut.InvokeCapability("http_fetch", req)).WaitAsync(TimeSpan.FromSeconds(30)));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        requested!.Timeout.Should().Be(TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public async Task A_host_import_whose_facade_ignores_cancellation_fails_at_the_host_call_deadline()
    {
        var host = Substitute.For<IPluginHostServices>();
        var audit = Substitute.For<IPluginAuditSink>();
        var neverEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        audit.WriteAsync(default!, default!, default, default, default, default).ReturnsForAnyArgs(neverEnds.Task);
        host.AuditSink.Returns(audit);
        var sut = new WasmCapabilityHostFunctions(
            host, NullLogger.Instance, config: null, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry(),
            hostCallDeadline: TimeSpan.FromMilliseconds(150));

        var req = JsonSerializer.Serialize(new { action = "sent", entityType = "notification" });
        var env = ParseEnvelope(await Task.Run(() => sut.InvokeCapability("audit_write", req)).WaitAsync(TimeSpan.FromSeconds(30)));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Message.Should().Contain("did not finish within 150 ms").And.Contain("outcome is unknown");
        neverEnds.TrySetResult();
    }

    [Fact]
    public void A_cancellation_raised_by_the_facade_itself_is_an_ordinary_host_error()
    {
        var host = Substitute.For<IPluginHostServices>();
        var audit = Substitute.For<IPluginAuditSink>();
        audit.WriteAsync(default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new OperationCanceledException("the store gave up")));
        host.AuditSink.Returns(audit);
        var sut = Sut(host);

        var req = JsonSerializer.Serialize(new { action = "sent", entityType = "notification" });
        var env = ParseEnvelope(sut.InvokeCapability("audit_write", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Message.Should().Be("the store gave up");
    }

    [Fact]
    public async Task A_host_import_ends_when_the_guest_call_that_made_it_is_cancelled()
    {
        var host = Substitute.For<IPluginHostServices>();
        var audit = Substitute.For<IPluginAuditSink>();
        var neverEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        audit.WriteAsync(default!, default!, default, default, default, default).ReturnsForAnyArgs(neverEnds.Task);
        host.AuditSink.Returns(audit);
        var sut = Sut(host);
        using var guestCall = new CancellationTokenSource();
        await guestCall.CancelAsync();

        var req = JsonSerializer.Serialize(new { action = "sent", entityType = "notification" });
        var reply = await Task.Run(() => WasmAbi.WithGuestCall(guestCall.Token, () => sut.InvokeCapability("audit_write", req)))
            .WaitAsync(TimeSpan.FromSeconds(10));

        var env = ParseEnvelope(reply);
        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Message.Should().Contain("plugin call ended");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default, default, default, default);
        neverEnds.TrySetResult();
    }

    [Fact]
    public void Devices_list_when_granted_delegates_to_device_read_access()
    {
        var host = Substitute.For<IPluginHostServices>();
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<TypedDeviceSummaryResponse>());
        host.TryGet<IDeviceReadAccess>().Returns(read);
        var sut = Sut(host);

        var env = ParseEnvelope(sut.InvokeCapability("devices_list", "{}"));

        env.Ok.Should().BeTrue();
        env.Value.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public void Devices_control_when_not_granted_returns_permission_denied()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IDeviceControlAccess>().Returns((IDeviceControlAccess?)null);
        var sut = Sut(host);

        var req = JsonSerializer.Serialize(new
        {
            deviceId = Guid.NewGuid().ToString(),
            command = new { deviceType = "Switch", values = Array.Empty<object>() },
        });
        var env = ParseEnvelope(sut.InvokeCapability("devices_control", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.DevicesControl);
    }

    [Fact]
    public void Devices_control_when_facade_denies_out_of_scope_device_returns_permission_denied()
    {
        var host = Substitute.For<IPluginHostServices>();
        var control = Substitute.For<IDeviceControlAccess>();
        control.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginPermissionDeniedException(PluginPermissions.DevicesControl));
        host.TryGet<IDeviceControlAccess>().Returns(control);
        var sut = Sut(host);

        var req = JsonSerializer.Serialize(new
        {
            deviceId = Guid.NewGuid().ToString(),
            command = new { deviceType = "Switch", values = Array.Empty<object>() },
        });
        var env = ParseEnvelope(sut.InvokeCapability("devices_control", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.DevicesControl);
    }

    [Fact]
    public void Unknown_capability_returns_not_supported()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sut = Sut(host);

        var env = ParseEnvelope(sut.InvokeCapability("teleport", "{}"));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("not_supported");
    }

    [Fact]
    public void Plugins_get_peers_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPeerPluginInvoke>().Returns((IPeerPluginInvoke?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_get_peers", "{}"));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.PluginsInvoke);
    }

    [Fact]
    public void Plugins_get_peers_returns_roster_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var peers = Substitute.For<IPeerPluginInvoke>();
        peers.GetPeers().Returns(new[] { new PeerPluginRef(Guid.NewGuid(), "acme.peer") });
        host.TryGet<IPeerPluginInvoke>().Returns(peers);

        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_get_peers", "{}"));

        env.Ok.Should().BeTrue();
        env.Value.EnumerateArray().Should().ContainSingle();
        env.Value[0].GetProperty("pluginTypeId").GetString().Should().Be("acme.peer");
    }

    [Fact]
    public void Plugins_invoke_delegates_to_peer_by_type_and_returns_string_reply()
    {
        var host = Substitute.For<IPluginHostServices>();
        var peers = Substitute.For<IPeerPluginInvoke>();
        peers.InvokeAsync("acme.peer", Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{\"pong\":true}"));
        host.TryGet<IPeerPluginInvoke>().Returns(peers);

        var req = JsonSerializer.Serialize(new { pluginTypeId = "acme.peer", payload = "{\"x\":1}" });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeTrue();
        env.Value.GetString().Should().Be("{\"pong\":true}");
        peers.Received(1).InvokeAsync("acme.peer", "{\"x\":1}", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Plugins_invoke_passes_instanceId_through_when_supplied()
    {
        var host = Substitute.For<IPluginHostServices>();
        var peers = Substitute.For<IPeerPluginInvoke>();
        var instanceId = Guid.NewGuid();
        peers.InvokeAsync("acme.peer", Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("ok"));
        host.TryGet<IPeerPluginInvoke>().Returns(peers);

        var req = JsonSerializer.Serialize(new { pluginTypeId = "acme.peer", payload = "{}", instanceId = instanceId.ToString() });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeTrue();
        peers.Received(1).InvokeAsync("acme.peer", "{}", instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Plugins_invoke_rejects_a_non_guid_instanceId()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPeerPluginInvoke>().Returns(Substitute.For<IPeerPluginInvoke>());

        var req = JsonSerializer.Serialize(new { pluginTypeId = "acme.peer", payload = "{}", instanceId = "not-a-guid" });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
    }

    [Fact]
    public void Plugins_invoke_requires_pluginTypeId()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPeerPluginInvoke>().Returns(Substitute.For<IPeerPluginInvoke>());

        var req = JsonSerializer.Serialize(new { payload = "{}" });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
    }

    [Fact]
    public void Plugins_invoke_maps_unavailable_peer_to_not_supported()
    {
        var host = Substitute.For<IPluginHostServices>();
        var peers = Substitute.For<IPeerPluginInvoke>();
        peers.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PeerPluginNotAvailableException("acme.peer"));
        host.TryGet<IPeerPluginInvoke>().Returns(peers);

        var req = JsonSerializer.Serialize(new { pluginTypeId = "acme.peer", payload = "{}" });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("not_supported");
        env.Code.Should().Be("peer_unavailable");
    }

    [Fact]
    public void Plugins_invoke_maps_ambiguous_to_invalid_request()
    {
        var host = Substitute.For<IPluginHostServices>();
        var peers = Substitute.For<IPeerPluginInvoke>();
        peers.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PeerPluginAmbiguousException("acme.peer", 2));
        host.TryGet<IPeerPluginInvoke>().Returns(peers);

        var req = JsonSerializer.Serialize(new { pluginTypeId = "acme.peer", payload = "{}" });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
        env.Code.Should().Be("peer_ambiguous");
    }

    [Fact]
    public void Plugins_invoke_maps_handler_failure_to_host_error()
    {
        var host = Substitute.For<IPluginHostServices>();
        var peers = Substitute.For<IPeerPluginInvoke>();
        peers.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PeerInvokeException("Peer 'acme.peer' failed to handle the call."));
        host.TryGet<IPeerPluginInvoke>().Returns(peers);

        var req = JsonSerializer.Serialize(new { pluginTypeId = "acme.peer", payload = "{}" });
        var env = ParseEnvelope(Sut(host).InvokeCapability("plugins_invoke", req));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("host_error");
        env.Code.Should().Be("peer_invoke_failed");
    }

    [Fact]
    public void Users_push_list_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPushDeviceAccess>().Returns((IPushDeviceAccess?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "users_push_list", JsonSerializer.Serialize(new { userId = Guid.NewGuid().ToString() })));

        env.Ok.Should().BeFalse();
        env.Code.Should().Be(PluginPermissions.UsersPush);
    }

    [Fact]
    public void Users_push_list_returns_devices_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var push = Substitute.For<IPushDeviceAccess>();
        var userId = Guid.NewGuid();
        push.GetPushDevicesAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<PushDeviceInfo>>(
                new[] { new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "ios", Token = "t" } }));
        host.TryGet<IPushDeviceAccess>().Returns(push);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "users_push_list", JsonSerializer.Serialize(new { userId = userId.ToString() })));

        env.Ok.Should().BeTrue();
        env.Value.EnumerateArray().Should().ContainSingle();
        env.Value[0].GetProperty("platform").GetString().Should().Be("ios");
    }

    [Fact]
    public void Users_push_delete_invokes_facade_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var push = Substitute.For<IPushDeviceAccess>();
        host.TryGet<IPushDeviceAccess>().Returns(push);
        var deviceId = Guid.NewGuid();

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "users_push_delete", JsonSerializer.Serialize(new { deviceId = deviceId.ToString() })));

        env.Ok.Should().BeTrue();
        push.Received(1).DeletePushDeviceAsync(deviceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Scenes_list_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<ISceneControlAccess>().Returns((ISceneControlAccess?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability("scenes_list", "{}"));

        env.Ok.Should().BeFalse();
        env.Code.Should().Be(PluginPermissions.ScenesControl);
    }

    [Fact]
    public void Settings_get_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<ISettingsStoreAccess>().Returns((ISettingsStoreAccess?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "settings_get", JsonSerializer.Serialize(new { integrationKey = "i", settingKey = "k" })));

        env.Ok.Should().BeFalse();
        env.Code.Should().Be(PluginPermissions.Settings);
    }

    [Fact]
    public void Settings_get_delegates_through_the_store_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var settings = Substitute.For<ISettingsStoreAccess>();
        var store = Substitute.For<IIntegrationSettingsStore>();
        store.GetValueAsync<string>("intg", "tok", Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>("v1"));
        settings.WithSettingsStoreAsync(
                Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task<string?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ((Func<IIntegrationSettingsStore, CancellationToken, Task<string?>>)ci[0])(store, CancellationToken.None));
        host.TryGet<ISettingsStoreAccess>().Returns(settings);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "settings_get", JsonSerializer.Serialize(new { integrationKey = "intg", settingKey = "tok" })));

        env.Ok.Should().BeTrue();
        env.Value.GetProperty("value").GetString().Should().Be("v1");
    }

    [Fact]
    public void Storage_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IObjectStorageAccess>().Returns((IObjectStorageAccess?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "storage_get", JsonSerializer.Serialize(new { key = "k" })));

        env.Ok.Should().BeFalse();
        env.Code.Should().Be(PluginPermissions.Storage);
    }

    [Fact]
    public void Storage_put_then_get_round_trips_bytes_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var access = Substitute.For<IObjectStorageAccess>();
        var store = Substitute.For<IObjectStorage>();
        access.Storage.Returns(store);
        host.TryGet<IObjectStorageAccess>().Returns(access);

        byte[]? stored = null;
        store.When(s => s.PutBytesAsync(Arg.Any<string>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>()))
            .Do(ci => stored = ((ReadOnlyMemory<byte>)ci[1]).ToArray());
        store.GetBytesAsync("k", Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(stored));

        var put = ParseEnvelope(Sut(host).InvokeCapability(
            "storage_put", JsonSerializer.Serialize(new { key = "k", dataB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("hi")) })));
        put.Ok.Should().BeTrue();

        var get = ParseEnvelope(Sut(host).InvokeCapability("storage_get", JsonSerializer.Serialize(new { key = "k" })));
        get.Ok.Should().BeTrue();
        Encoding.UTF8.GetString(Convert.FromBase64String(get.Value.GetProperty("dataB64").GetString()!)).Should().Be("hi");
    }

    [Fact]
    public void Device_meta_get_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IDeviceReadAccess>().Returns((IDeviceReadAccess?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "device_meta_get", JsonSerializer.Serialize(new { deviceId = Guid.NewGuid().ToString() })));

        env.Ok.Should().BeFalse();
        env.Code.Should().Be(PluginPermissions.DevicesRead);
    }

    [Fact]
    public void Device_meta_get_returns_metadata_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var read = Substitute.For<IDeviceReadAccess>();
        var meta = Substitute.For<IPluginDeviceMetadata>();
        var id = Guid.NewGuid();
        meta.GetAsync(id, Arg.Any<CancellationToken>()).Returns(Task.FromResult<JsonDocument?>(JsonDocument.Parse("{\"a\":1}")));
        read.DeviceMetadata.Returns(meta);
        host.TryGet<IDeviceReadAccess>().Returns(read);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "device_meta_get", JsonSerializer.Serialize(new { deviceId = id.ToString() })));

        env.Ok.Should().BeTrue();
        env.Value.GetProperty("metadata").GetProperty("a").GetInt32().Should().Be(1);
    }

    [Fact]
    public void Device_emit_state_delegates_to_the_baseline_event_sink()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "device_emit_state", JsonSerializer.Serialize(new { deviceSourceId = "dev-1", stateJson = "{\"on\":true}" })));

        env.Ok.Should().BeTrue();
        sink.Received(1).DeviceStateChangedAsync("dev-1", "{\"on\":true}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Device_emit_state_naming_a_canonical_type_reaches_the_sink_as_that_canonical_record()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);
        CanonicalDevice? captured = null;
        sink.When(s => s.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(ci => captured = (CanonicalDevice)ci[1]);

        var env = ParseEnvelope(Sut(host).InvokeCapability("device_emit_state", JsonSerializer.Serialize(new
        {
            deviceSourceId = "switch-1",
            stateJson = """{"type":"Switch","channels":[{"index":1,"isOn":true}]}""",
        })));

        env.Ok.Should().BeTrue();
        var sw = captured.Should().BeOfType<SwitchDevice>().Subject;
        sw.SourceId.Should().Be("switch-1");
        sw.Channels.Should().ContainSingle().Which.Should().Be(new SwitchChannel(1, IsOn: true));
        sink.DidNotReceive().DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"type":"Switch","channels":"on"}""")]
    [InlineData("""{"type":"Unknown"}""")]
    public void Device_emit_state_naming_a_canonical_type_it_does_not_match_is_refused(string stateJson)
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "device_emit_state", JsonSerializer.Serialize(new { deviceSourceId = "switch-1", stateJson })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be(WasmAbi.ErrorInvalidRequest);
        sink.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void Device_emit_discovered_unknown_kind_registers_the_raw_escape_hatch_device()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        TypedDiscoveredDevice? captured = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(ci => captured = (TypedDiscoveredDevice)ci[0]);

        var env = ParseEnvelope(Sut(host).InvokeCapability("device_emit_discovered", JsonSerializer.Serialize(new
        {
            deviceKind = "unknown",
            sourceId = "dev-7",
            friendlyName = "Hallway Sensor",
            sourceTopic = "z/dev-7",
            unmappedProperties = new[]
            {
                new { key = "temperature", displayName = "Temperature", isControllable = false, valueType = "number", currentValue = "21.5", unit = "°C" },
            },
        })));

        env.Ok.Should().BeTrue();
        captured.Should().BeOfType<DiscoveredUnknownDevice>();
        captured!.SourceId.Should().Be("dev-7");
        captured.FriendlyName.Should().Be("Hallway Sensor");
        captured.SourceTopic.Should().Be("z/dev-7");
        captured.UnmappedProperties.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new DiscoveredUnmappedProperty(
                "temperature", "Temperature", false, "number", CurrentValue: "21.5", Unit: "°C"));
    }

    [Fact]
    public void Device_emit_discovered_maps_a_typed_light_with_its_canonical_features()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        TypedDiscoveredDevice? captured = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(ci => captured = (TypedDiscoveredDevice)ci[0]);

        var env = ParseEnvelope(Sut(host).InvokeCapability("device_emit_discovered", JsonSerializer.Serialize(new
        {
            deviceKind = "light",
            sourceId = "lamp-1",
            friendlyName = "Desk Lamp",
            state = new { stateKey = "state", displayName = "On", isControllable = true },
            brightness = new { stateKey = "brightness", displayName = "Brightness", isControllable = true, minValue = 0.0, maxValue = 254.0 },
        })));

        env.Ok.Should().BeTrue();
        var light = captured.Should().BeOfType<DiscoveredLightDevice>().Subject;
        light.SourceId.Should().Be("lamp-1");
        light.State.Should().BeEquivalentTo(new DiscoveredToggleFeature("state", "On", true));
        light.Brightness.Should().NotBeNull();
        light.Brightness!.StateKey.Should().Be("brightness");
        light.Brightness.MaxValue.Should().Be(254.0);
    }

    [Fact]
    public void Device_emit_discovered_binds_a_typed_device_when_deviceKind_is_not_first()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        TypedDiscoveredDevice? captured = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(ci => captured = (TypedDiscoveredDevice)ci[0]);

        const string outOfOrder =
            "{\"sourceId\":\"lamp-2\",\"brightness\":{\"stateKey\":\"brightness\",\"displayName\":\"Brightness\"," +
            "\"isControllable\":true},\"state\":{\"stateKey\":\"state\",\"displayName\":\"On\",\"isControllable\":true}," +
            "\"friendlyName\":\"Lamp\",\"deviceKind\":\"light\"}";

        var env = ParseEnvelope(Sut(host).InvokeCapability("device_emit_discovered", outOfOrder));

        env.Ok.Should().BeTrue("the discriminator must bind even when it is not the first property");
        captured.Should().BeOfType<DiscoveredLightDevice>();
        captured!.SourceId.Should().Be("lamp-2");
    }

    [Fact]
    public void Device_emit_discovered_falls_back_to_source_id_for_a_blank_friendly_name_and_rejects_a_blank_source_id()
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        TypedDiscoveredDevice? captured = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(ci => captured = (TypedDiscoveredDevice)ci[0]);

        var ok = ParseEnvelope(Sut(host).InvokeCapability(
            "device_emit_discovered", JsonSerializer.Serialize(new { deviceKind = "unknown", sourceId = "dev-8" })));
        ok.Ok.Should().BeTrue();
        captured!.FriendlyName.Should().Be("dev-8", "a blank friendly name falls back to the source id");

        var bad = ParseEnvelope(Sut(host).InvokeCapability(
            "device_emit_discovered", JsonSerializer.Serialize(new { deviceKind = "unknown", friendlyName = "no id" })));
        bad.Ok.Should().BeFalse("a discovery without a source id is an invalid request");
    }

    [Theory]
    [InlineData("{\"deviceKind\":\"wormhole\",\"sourceId\":\"dev-x\",\"friendlyName\":\"Mystery\"}")]
    [InlineData("{\"sourceId\":\"dev-x\",\"friendlyName\":\"Mystery\"}")]
    public void Device_emit_discovered_with_an_unbindable_deviceKind_is_invalid_request_and_never_reaches_the_sink(string body)
    {
        var host = Substitute.For<IPluginHostServices>();
        var sink = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(sink);

        var env = ParseEnvelope(Sut(host).InvokeCapability("device_emit_discovered", body));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request", "an unbindable deviceKind from an untrusted guest is a bad request, not a host fault");
        sink.DidNotReceive().DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Oauth_client_get_token_denied_when_capability_absent()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IOAuthClientTokenAccess>().Returns((IOAuthClientTokenAccess?)null);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "oauth_client_get_token", JsonSerializer.Serialize(new { pluginInstanceId = Guid.NewGuid().ToString() })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.OAuthClient);
    }

    [Fact]
    public void Oauth_client_get_token_returns_token_set_when_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        var oauth = Substitute.For<IOAuthClientTokenAccess>();
        var instanceId = Guid.NewGuid();
        oauth.GetAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<OAuthClientTokenSet?>(
                new OAuthClientTokenSet("acc", "ref", DateTimeOffset.UnixEpoch.AddSeconds(1), "scope.a scope.b")));
        host.TryGet<IOAuthClientTokenAccess>().Returns(oauth);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "oauth_client_get_token", JsonSerializer.Serialize(new { pluginInstanceId = instanceId.ToString() })));

        env.Ok.Should().BeTrue();
        env.Value.GetProperty("accessToken").GetString().Should().Be("acc");
        env.Value.GetProperty("refreshToken").GetString().Should().Be("ref");
        env.Value.GetProperty("scopeSpaceSeparated").GetString().Should().Be("scope.a scope.b");
    }

    [Fact]
    public void Oauth_client_get_token_returns_null_for_foreign_instance_without_leaking()
    {
        var host = Substitute.For<IPluginHostServices>();
        var oauth = Substitute.For<IOAuthClientTokenAccess>();
        oauth.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<OAuthClientTokenSet?>(null));
        host.TryGet<IOAuthClientTokenAccess>().Returns(oauth);

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "oauth_client_get_token", JsonSerializer.Serialize(new { pluginInstanceId = Guid.NewGuid().ToString() })));

        env.Ok.Should().BeTrue();
        (env.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null).Should().BeTrue();
    }

    [Fact]
    public void Oauth_client_get_token_with_bad_instance_id_returns_invalid_request()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IOAuthClientTokenAccess>().Returns(Substitute.For<IOAuthClientTokenAccess>());

        var env = ParseEnvelope(Sut(host).InvokeCapability(
            "oauth_client_get_token", JsonSerializer.Serialize(new { pluginInstanceId = "not-a-guid" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class ContentHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    private sealed class BodilessHandler(HttpStatusCode status, long declaredLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new ByteArrayContent([]) { Headers = { ContentLength = declaredLength } },
            });
    }

    private sealed class StallingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(body, 0, body.Length);
    }

    private sealed class DeclaredLengthContent(long declared) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = declared;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("the body must not be read");

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            throw new InvalidOperationException("the body must not be read");

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("the body must not be read");
    }

    private sealed class StallingContent : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("the body is read through the stream");

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StallingStream());

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new StallingStream());
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("the stalling stream is read asynchronously only");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
