using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class ServiceTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Id = "44444444-4444-4444-4444-444444444444";
    private const string Notification = $$"""{"instanceId":"{{Id}}","title":"Door","message":"It is open","level":"warning","userId":"55555555-5555-5555-5555-555555555555"}""";

    [Fact]
    public async Task Scenes_are_listed_and_activated() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.Scenes];
            plugin.Host.Answer(SceneTargets.List, _ => new { scenes = new[] { Scene("Evening", "Dims the lights"), Scene("Night", null) } });
            await plugin.StartAsync();
            await plugin.HostAsync("scenes.list");
            await plugin.HostAsync("scenes.activate", $$"""{"sceneId":"{{Id}}"}""");
        })).Should().Contain(line => line.Contains("Evening") && line.Contains("Night"))
            .And.Contain(line => line.StartsWith($"host {SceneTargets.Activate}") && line.Contains(Id));

    [Fact]
    public async Task Push_devices_are_listed_and_deleted() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.PushDevices];
            plugin.Host.Answer(PushTargets.List, _ => new { devices = new[] { new { id = Id, platform = "android", token = "push-token" } } });
            await plugin.StartAsync();
            await plugin.HostAsync("push.list", $$"""{"userId":"{{Id}}"}""");
            await plugin.HostAsync("push.delete", $$"""{"pushDeviceId":"{{Id}}"}""");
        })).Should().Contain(line => line.Contains("push-token"))
            .And.Contain(line => line.StartsWith($"host {PushTargets.Delete}") && line.Contains(Id));

    [Fact]
    public async Task The_tokens_of_an_instance_are_given_or_left_out() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.OAuthTokens];
            plugin.Host.Answer(OAuthTargets.TokensGet, _ => new { tokens = (object?)null });
            await plugin.StartAsync();
            await plugin.HostAsync("oauth.tokens", $$"""{"instanceId":"{{Id}}"}""");
            plugin.Host.Answer(OAuthTargets.TokensGet, _ => new { tokens = new { accessToken = "access", refreshToken = (string?)null, expiresAt = DateTimeOffset.UnixEpoch, scopeSpaceSeparated = "read" } });
            await plugin.HostAsync("oauth.tokens", $$"""{"instanceId":"{{Id}}"}""");
        })).Where(line => line.StartsWith("answer") && line.Contains("200")).Should().SatisfyRespectively(
            none => none.Should().NotContain("tokens"),
            given => given.Should().Contain("access"));

    [Fact]
    public async Task An_issue_is_raised_with_all_it_says_and_cleared() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HostAsync("issue.raise", """{"code":"offline","severity":"Warning","message":"The bridge is offline.","fixHint":"Restart it.","repairFlowId":"restart","metadata":{"last":null,"names":["a","b"],"since":3},"subject":"bridge-1","docsUrl":"https://docs.example/bridge"}""");
            await plugin.HostAsync("issue.raise", """{"code":"offline","severity":"Error","message":"The bridge is offline."}""");
            await plugin.HostAsync("issue.clear", """{"code":"offline","subject":"bridge-1"}""");
            await plugin.HostAsync("issue.clear", """{"code":"offline"}""");
        })).Where(line => line.StartsWith("host host.issue")).Should().HaveCount(4)
            .And.Contain(line => line.Contains("""["a","b"]""") && line.Contains("https://docs.example/bridge"));

    [Fact]
    public async Task An_audit_entry_is_written_with_and_without_details() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HostAsync("audit.write", $$"""{"action":"unlock","entityType":"door","entityId":"{{Id}}","actorUserId":"{{Id}}","metadata":{"by":"code"} }""");
            await plugin.HostAsync("audit.write", """{"action":"unlock","entityType":"door"}""");
        })).Where(line => line.StartsWith($"host {BaselineTargets.Audit}")).Should().HaveCount(2).And.Contain(line => line.Contains("""{"by":"code"}"""));

    [Fact]
    public async Task Outputs_are_listed_and_take_notifications() =>
        (await SameAsync(async plugin =>
        {
            plugin.Host.Outputs[Side.PluginTypeId] =
            [
                new PoolOutput(Guid.Parse(Id), true, new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch)),
                new PoolOutput(Side.ScopeId, false, new PluginHealthReport(PluginHealthStatus.Degraded, "Slow", DateTimeOffset.UnixEpoch)),
            ];
            plugin.Host.Answer(SinkTargets.Notify, _ => new { });
            plugin.Host.Answer(SinkTargets.TestNotify, _ => new { results = new object[] { new { channelName = "mail", success = true, errorMessage = (string?)null }, new { channelName = "chat", success = false, errorMessage = "No answer" } } });
            await plugin.StartAsync();
            await plugin.HostAsync("notify.outputs");
            await plugin.HostAsync("notify.send", Notification);
            await plugin.HostAsync("notify.test", Notification);
        })).Should().Contain(line => line.Contains("Slow"))
            .And.Contain(line => line.StartsWith($"host {SinkTargets.Notify}") && line.Contains("It is open"))
            .And.Contain(line => line.StartsWith("answer") && line.Contains("No answer"));

    [Fact]
    public async Task A_notification_that_no_output_takes_is_refused() =>
        (await SameAsync(async plugin =>
        {
            plugin.Host.Outputs[Side.PluginTypeId] = [new PoolOutput(Guid.Parse(Id), false, new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch))];
            await plugin.StartAsync();
            await plugin.HostAsync("notify.send", Notification);
            await plugin.HostAsync("notify.test", Notification.Replace(Id, Side.ScopeId.ToString(), StringComparison.Ordinal));
        })).Where(line => line.Contains("takes notifications")).Should().HaveCount(2);

    [Fact]
    public async Task A_sink_that_fails_says_why() =>
        (await SameAsync(async plugin =>
        {
            plugin.Host.Outputs[Side.PluginTypeId] = [new PoolOutput(Guid.Parse(Id), true, new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch))];
            plugin.Host.Answer(SinkTargets.Notify, _ => throw new PoolCallException(PluginCallCodes.PluginFailed, "The mail server refused it."));
            await plugin.StartAsync();
            await plugin.HostAsync("notify.send", Notification);
        })).Should().Contain(line => line.StartsWith("answer") && line.Contains("The mail server refused it."));

    [Theory]
    [InlineData("scenes.list", "{}")]
    [InlineData("scenes.activate", $$"""{"sceneId":"{{Id}}"}""")]
    [InlineData("push.list", $$"""{"userId":"{{Id}}"}""")]
    [InlineData("push.delete", $$"""{"pushDeviceId":"{{Id}}"}""")]
    [InlineData("oauth.tokens", $$"""{"instanceId":"{{Id}}"}""")]
    [InlineData("connection.acquire", """{"resourceId":"gateway"}""")]
    [InlineData("connection.command", """{"resourceId":"gateway","sourceId":"lamp-1","commandName":"press","payloadJson":"{}"}""")]
    [InlineData("connection.resync", """{"resourceId":"gateway"}""")]
    [InlineData("egress.proxy", "{}")]
    [InlineData("tls.trust", "{}")]
    [InlineData("tls.accepted", """{"host":"cloud.example","port":443}""")]
    [InlineData("tls.rejected", """{"host":"cloud.example","port":443,"problems":["ChainErrors"],"issuer":"CN=Unknown"}""")]
    public async Task A_service_that_was_not_given_is_named(string operation, string request) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.HostAsync(operation, request);
        })).Should().Contain(line => line.Contains("SERVICE_UNAVAILABLE"));

    [Theory]
    [InlineData("scenes.list", "{}", HostFacades.Scenes, SceneTargets.List)]
    [InlineData("scenes.activate", $$"""{"sceneId":"{{Id}}"}""", HostFacades.Scenes, SceneTargets.Activate)]
    [InlineData("push.list", $$"""{"userId":"{{Id}}"}""", HostFacades.PushDevices, PushTargets.List)]
    [InlineData("push.delete", $$"""{"pushDeviceId":"{{Id}}"}""", HostFacades.PushDevices, PushTargets.Delete)]
    [InlineData("oauth.tokens", $$"""{"instanceId":"{{Id}}"}""", HostFacades.OAuthTokens, OAuthTargets.TokensGet)]
    [InlineData("issue.raise", """{"code":"offline","severity":"Error","message":"Offline."}""", null, BaselineTargets.RaiseIssue)]
    [InlineData("issue.clear", """{"code":"offline"}""", null, BaselineTargets.ClearIssue)]
    [InlineData("audit.write", """{"action":"unlock","entityType":"door"}""", null, BaselineTargets.Audit)]
    public async Task A_refusal_of_the_host_reaches_the_plugin(string operation, string request, string? facade, string target) =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = facade is null ? [] : [facade];
            await plugin.StartAsync();
            plugin.Host.Answer(target, _ => throw new PoolCallException(
                HostFaultCodes.PermissionDenied, "Refused.", new Dictionary<string, string> { [HostFaultData.Permission] = "the.permission" }));
            await plugin.HostAsync(operation, request);
            plugin.Host.Answer(target, _ => throw new PoolCallException(HostFaultCodes.ArgumentInvalid, "The host knows no such thing."));
            await plugin.HostAsync(operation, request);
        })).Should().Contain(line => line.Contains("PERMISSION_DENIED") && line.Contains("the.permission"))
            .And.Contain(line => line.Contains("INVALID_ARGUMENT: The host knows no such thing."));

    private static object Scene(string name, string? description) => new
    {
        id = Id,
        name,
        description,
        isEnabled = true,
        actionCount = 2,
        lastActivatedAtUtc = (DateTimeOffset?)null,
        createdAtUtc = DateTimeOffset.UnixEpoch,
        updatedAtUtc = DateTimeOffset.UnixEpoch,
        modelFindingCount = 0,
        modelWarningCount = 0,
        missingDeviceActionCount = 0,
    };
}
