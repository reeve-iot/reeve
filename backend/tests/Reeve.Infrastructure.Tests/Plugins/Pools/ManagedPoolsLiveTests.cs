using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Tests.Configuration.Managed;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class ManagedPoolsLiveTests : IDisposable
{
    private static readonly string TokenA = PoolTokens.Prefix + new string('a', 43);
    private static readonly string TokenB = PoolTokens.Prefix + new string('b', 43);

    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Item(string id, string token, params string[] types) =>
        "{ \"Id\": \"" + id + "\", \"Name\": \"" + id + "\", " + token + ", \"Types\": ["
        + string.Join(",", types.Select(type => "\"" + type + "\"")) + "] }";

    private static string Plain(string token) => "\"Token\": \"" + token + "\"";

    private static string Document(params string[] items) =>
        "{ \"Managed\": { \"Pools\": { \"Pools\": [" + string.Join(",", items) + "] } } }";

    private async Task BootAsync(string document)
    {
        harness.Write("pools.json", document);
        harness.BootPools();
        await harness.ValidateAsync();
    }

    private IReadOnlyList<string> Types() => harness.Pools.TryGet()!.Pools.SelectMany(pool => pool.Types).ToList();

    [Fact]
    public async Task A_malformed_section_stops_the_start_with_the_sections_name_and_without_the_token()
    {
        harness.Write("pools.json", Document(Item("Bad Id", Plain(TokenA))));
        harness.BootPools();

        var start = () => harness.ValidateAsync();

        var refused = (await start.Should().ThrowAsync<ManagedConfigurationException>()).Which;
        refused.Message.Should().StartWith("Managed:Pools is invalid:").And.Contain("Pools:0:Id");
        refused.Message.Contains(TokenA, StringComparison.Ordinal).Should().BeFalse();
    }

    [Fact]
    public async Task The_declared_pools_are_the_record_and_the_feature_is_managed_and_refuses_writes()
    {
        await BootAsync(Document(Item("garage", Plain(TokenA), "acme-lock")));

        harness.Pools.IsManaged.Should().BeTrue();
        harness.ManagedFeatures.Keys.Should().Contain(FeatureKeys.PluginPools);
        Types().Should().Equal("acme-lock");
        harness.Pools.Invoking(feature => feature.EnsureWritable()).Should().Throw<FeatureManagedException>();
    }

    [Fact]
    public async Task A_Token_FILE_is_read_and_the_token_is_registered_for_redaction()
    {
        harness.Bindings.Add(FeatureKeys.PluginPools, "garage", "Token", ManagedSecretForm.File, "/run/secrets/garage", TokenA);

        await BootAsync(Document(Item("garage", "\"Token_FILE\": \"/run/secrets/garage\"")));

        (harness.Pools.TryGet()!.Pools.Single().Token.Raw == TokenA).Should().BeTrue();
        harness.Secrets.Mask("log " + TokenA).Contains(TokenA, StringComparison.Ordinal).Should().BeFalse();
    }

    [Fact]
    public async Task A_change_after_the_start_is_reported_as_waiting_for_a_restart_and_is_not_applied()
    {
        await BootAsync(Document(Item("garage", Plain(TokenA), "acme-lock")));

        harness.Write("pools.json", Document(Item("garage", Plain(TokenA), "acme-lock", "acme-camera"), Item("attic", Plain(TokenB))));
        harness.Poll();

        Types().Should().Equal("acme-lock");
        harness.Pools.TryGet()!.Pools.Should().HaveCount(1);
        var pending = harness.AwaitingRestart.Should().ContainSingle().Subject;
        pending.Feature.Should().Be(FeatureKeys.PluginPools);
        pending.Reason.Should().Contain("Managed:Pools changed after the start")
            .And.Contain("it is read when the host starts, so the change applies at the next restart");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_change_that_would_be_invalid_after_the_start_is_not_read_and_reports_no_invalid_configuration()
    {
        await BootAsync(Document(Item("garage", Plain(TokenA), "acme-lock")));

        harness.Write("pools.json", Document(Item("Bad Id", Plain(TokenA))));
        harness.Poll();

        Types().Should().Equal("acme-lock");
        harness.Error.Should().BeNull();
        harness.AwaitingRestart.Should().ContainSingle().Which.Feature.Should().Be(FeatureKeys.PluginPools);
    }

    [Fact]
    public async Task A_section_removed_after_the_start_is_reported_as_waiting_for_a_restart()
    {
        await BootAsync(Document(Item("garage", Plain(TokenA), "acme-lock")));

        harness.Delete("pools.json");
        harness.Poll();

        Types().Should().Equal("acme-lock");
        harness.Pools.IsManaged.Should().BeTrue();
        var pending = harness.AwaitingRestart.Should().ContainSingle().Subject;
        pending.Feature.Should().Be(FeatureKeys.PluginPools);
        pending.Reason.Should().Contain("Managed:Pools was removed after the start").And.Contain("next restart");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task Declaring_what_was_read_at_the_start_again_ends_the_wait_without_a_restart()
    {
        await BootAsync(Document(Item("garage", Plain(TokenA), "acme-lock")));
        harness.Write("pools.json", Document(Item("garage", Plain(TokenA))));
        harness.Poll();
        harness.AwaitingRestart.Should().HaveCount(1);

        harness.Write("pools.json", Document(Item("garage", Plain(TokenA), "acme-lock")));
        harness.Poll();

        harness.AwaitingRestart.Should().BeEmpty();
    }

    [Fact]
    public async Task A_feature_read_live_is_still_applied_at_a_change()
    {
        harness.Write("widget.json", "{ \"Managed\": { \"Widget\": { \"Limit\": 1 } } }");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Write("widget.json", "{ \"Managed\": { \"Widget\": { \"Limit\": 2 } } }");
        harness.Poll();

        harness.Config.TryGet()!.Limit.Should().Be(2);
        harness.Applied.Select(widget => widget.Limit).Should().Equal(1, 2);
        harness.AwaitingRestart.Should().BeEmpty();
    }
}
