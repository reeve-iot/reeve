using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Plugins.OAuth;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed partial class PluginOAuthCallbackPageTests
{
    private const string HostileStepId = "</script><script>alert(1)</script>";
    private const string KnownState = "known-state";

    public static TheoryData<string> PageKinds => new() { "success", "failure" };

    [Theory]
    [MemberData(nameof(PageKinds))]
    public void The_content_security_policy_admits_exactly_the_page_script(string kind)
    {
        var page = Page(kind);

        page.ContentSecurityPolicy.Should().Contain($"script-src 'sha256-{ScriptHash(page.Html)}'").And.NotContain("unsafe-inline");
    }

    [Fact]
    public void The_success_page_announces_its_flow_and_step_to_its_own_origin_by_opener_and_by_channel()
    {
        var page = PluginOAuthCallbackPage.Success("flow-1", HostileStepId);

        ScriptOpening().Count(page.Html).Should().Be(1);
        var announcement = Announcement(InlineScript(page.Html));
        announcement.Message.GetProperty("type").GetString().Should().Be("oauth-complete");
        announcement.Message.GetProperty("flowId").GetString().Should().Be("flow-1");
        announcement.Message.GetProperty("stepId").GetString().Should().Be(HostileStepId);
        announcement.OpenerTarget.Should().Be("window.location.origin");
        announcement.Channel.Should().Be(PluginOAuthCallbackPage.ChannelName);
    }

    [Fact]
    public void The_failure_page_announces_the_error_for_its_flow_and_step_and_encodes_the_provider_text()
    {
        var page = PluginOAuthCallbackPage.Failure("access_denied", HostileStepId, "flow-1", "connect");

        ScriptOpening().Count(page.Html).Should().Be(1);
        var announcement = Announcement(InlineScript(page.Html));
        announcement.Message.GetProperty("type").GetString().Should().Be("oauth-error");
        announcement.Message.GetProperty("flowId").GetString().Should().Be("flow-1");
        announcement.Message.GetProperty("stepId").GetString().Should().Be("connect");
        announcement.OpenerTarget.Should().Be("window.location.origin");
        announcement.Channel.Should().Be(PluginOAuthCallbackPage.ChannelName);
    }

    [Fact]
    public async Task A_provider_error_for_a_pending_state_announces_its_flow_and_step_under_the_page_policy_only()
    {
        var (controller, httpContext, oneTimeTokens) = Controller();

        var result = await controller.Callback(null, KnownState, "access_denied", "The user denied access", null, CancellationToken.None);

        var html = result.Should().BeOfType<ContentResult>().Subject.Content!;
        var announcement = Announcement(InlineScript(html));
        announcement.Message.GetProperty("type").GetString().Should().Be("oauth-error");
        announcement.Message.GetProperty("flowId").GetString().Should().Be("flow-1");
        announcement.Message.GetProperty("stepId").GetString().Should().Be("connect");
        httpContext.Response.Headers.ContentSecurityPolicy.Should().ContainSingle()
            .Which.Should().Contain($"'sha256-{ScriptHash(html)}'");
        await oneTimeTokens.DidNotReceiveWithAnyArgs().TakeAsync(default!, default!, default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown-state")]
    public async Task A_provider_error_without_a_pending_state_announces_nothing(string? state)
    {
        var (controller, httpContext, _) = Controller();

        var result = await controller.Callback(null, state, "access_denied", "The user denied access", null, CancellationToken.None);

        result.Should().BeOfType<ContentResult>().Which.Content.Should().NotContain("<script");
        httpContext.Response.Headers.ContentSecurityPolicy.Should().ContainSingle().Which.Should().NotContain("script-src");
    }

    public static TheoryData<string?, string?, string?> CallbacksNamingNoPendingState => new()
    {
        { null, "unknown-state", new string('e', 5000) },
        { null, null, "access_denied" },
        { null, KnownState, null },
        { "code", null, null },
        { "code", "unknown-state", null },
    };

    [Theory]
    [MemberData(nameof(CallbacksNamingNoPendingState))]
    public async Task A_callback_that_names_no_pending_state_writes_no_audit_entry(string? code, string? state, string? error)
    {
        var audit = Substitute.For<IAuditWriter>();
        var (controller, _, _) = Controller(audit);

        await controller.Callback(code, state, error, new string('d', 5000), null, CancellationToken.None);

        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_provider_error_for_a_pending_state_is_audited_with_bounded_text()
    {
        var audit = Substitute.For<IAuditWriter>();
        var (controller, _, _) = Controller(audit);

        await controller.Callback(null, KnownState, new string('e', 5000), new string('d', 5000), null, CancellationToken.None);

        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.oauth.callback_provider_error"
            && JsonSerializer.Serialize(entry.Metadata, (JsonSerializerOptions?)null).Length < 2 * PluginOAuthCallbackController.MaxEchoedLength + 100),
            Arg.Any<CancellationToken>());
    }

    private static (PluginOAuthCallbackController Controller, HttpContext HttpContext, IOneTimeTokens OneTimeTokens) Controller(IAuditWriter? audit = null)
    {
        var oneTimeTokens = Substitute.For<IOneTimeTokens>();
        oneTimeTokens.PeekAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((byte[]?)null);
        oneTimeTokens.TakeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((byte[]?)null);
        oneTimeTokens.PeekAsync(Arg.Any<string>(), OAuthStepHandler.BuildStateKey(KnownState), Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.SerializeToUtf8Bytes(PendingState(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var handler = new OAuthStepHandler(oneTimeTokens, Options.Create(new PluginOAuthOptions()), Substitute.For<IAuditWriter>(),
            NullLogger<OAuthStepHandler>.Instance, Substitute.For<IPluginOAuthEgress>());
        var httpContext = new DefaultHttpContext();
        httpContext.Response.Headers.Append("Content-Security-Policy", "default-src 'self'; script-src 'self'");
        var controller = new PluginOAuthCallbackController(handler, Substitute.For<IPluginOAuthEgress>(),
            Substitute.For<IDataProtectionProvider>(), audit ?? Substitute.For<IAuditWriter>(),
            NullLogger<PluginOAuthCallbackController>.Instance, Substitute.For<ISecretResolver>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
        return (controller, httpContext, oneTimeTokens);
    }

    private static OAuthStateRecord PendingState() => new()
    {
        State = KnownState,
        FlowId = "flow-1",
        StepId = "connect",
        PluginTypeId = "spotify",
        UserId = Guid.NewGuid(),
        TokenEndpoint = "https://accounts.example.com/token",
        ClientId = "client",
        ClientSecret = "secret",
        Scopes = ["user-read"],
        ExpectedRedirectUri = "https://reeve.example/api/plugins/oauth/callback",
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
    };

    private static PluginOAuthCallbackPage Page(string kind) => kind == "success"
        ? PluginOAuthCallbackPage.Success("flow-1", "connect")
        : PluginOAuthCallbackPage.Failure("access_denied", "The user denied access", "flow-1", "connect");

    private static string ScriptHash(string html)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(InlineScript(html))));

    private static string InlineScript(string html)
        => ScriptBlock().Match(html).Groups["body"].Value;

    private static (JsonElement Message, string OpenerTarget, string Channel) Announcement(string script)
    {
        const string Declaration = "var m = ";
        var bytes = Encoding.UTF8.GetBytes(script[(script.IndexOf(Declaration, StringComparison.Ordinal) + Declaration.Length)..]);
        var reader = new Utf8JsonReader(bytes);
        using var message = JsonDocument.ParseValue(ref reader);
        Encoding.UTF8.GetString(bytes[(int)reader.BytesConsumed..]).Should().StartWith(";");
        var target = PostMessageTarget().Match(script).Groups["target"].Value;
        var channel = BroadcastChannelName().Match(script).Groups["name"].Value;
        return (message.RootElement.Clone(), target, channel.Length == 0 ? string.Empty : JsonSerializer.Deserialize<string>(channel)!);
    }

    [GeneratedRegex("<script>(?<body>.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex ScriptBlock();

    [GeneratedRegex(@"window\.opener\.postMessage\(m,\s*(?<target>[^)]*?)\s*\)")]
    private static partial Regex PostMessageTarget();

    [GeneratedRegex(@"new BroadcastChannel\((?<name>""[^""]*"")\)\s*;\s*c\.postMessage\(m\)")]
    private static partial Regex BroadcastChannelName();

    [GeneratedRegex("<script>")]
    private static partial Regex ScriptOpening();
}
