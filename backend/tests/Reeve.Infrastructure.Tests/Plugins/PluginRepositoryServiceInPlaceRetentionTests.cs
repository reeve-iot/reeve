using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceInPlaceRetentionTests
{
    private static readonly Guid Repository = Guid.NewGuid();

    private static PluginInstallation[] Before(string version, string typeId = "acme") =>
        [new PluginInstallation(Repository, typeId, version, Guid.NewGuid(), DateTimeOffset.UnixEpoch)];

    private static InstallPluginFromRepositoryResponse Response(
        bool requiresRestart = false, Guid? intent = null, string? hostUpgrade = null, string? rejected = null) =>
        new("acme", "1.3.0", "/p/acme.dll", requiresRestart, intent, hostUpgrade, rejected);

    [Fact]
    public void An_update_that_needs_a_restart_still_replaced_the_version_before_it()
    {
        PluginRepositoryService.ReplacedByInPlaceUpdate(Response(requiresRestart: true), Before("1.2.0")).Should().Be("1.2.0");
    }

    [Fact]
    public void An_update_that_took_effect_replaced_the_recorded_version()
    {
        PluginRepositoryService.ReplacedByInPlaceUpdate(Response(), Before("1.2.0")).Should().Be("1.2.0");
    }

    [Fact]
    public void A_padded_stored_type_id_still_names_the_replaced_version()
    {
        var before = Before("1.2.0", "acme ");
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!.SetValue(before[0], "acme ");

        PluginRepositoryService.ReplacedByInPlaceUpdate(Response(), before).Should().Be("1.2.0");
    }

    [Fact]
    public void A_first_install_replaced_nothing()
    {
        PluginRepositoryService.ReplacedByInPlaceUpdate(Response(), []).Should().BeNull();
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("host")]
    [InlineData("rejected")]
    public void An_update_that_did_not_take_effect_here_starts_no_pass(string why)
    {
        var response = why switch
        {
            "intent" => Response(intent: Guid.NewGuid()),
            "host" => Response(hostUpgrade: "needs 9.0"),
            _ => Response(rejected: "bad module"),
        };

        PluginRepositoryService.ReplacedByInPlaceUpdate(response, Before("1.2.0")).Should().BeNull();
    }

    [Fact]
    public async Task An_update_that_needs_a_restart_starts_the_disk_pass_and_the_store_pass()
    {
        var pruner = Substitute.For<IPluginVersionPruner>();
        var retention = Substitute.For<IPluginArtifactRetention>();

        await PluginRepositoryService.StartRetention(
            pruner, retention, NullLogger.Instance, Repository, Response(requiresRestart: true), Before("1.2.0"));

        await pruner.Received(1).PruneAsync(Repository, "acme", "1.3.0", "1.2.0", Arg.Any<CancellationToken>());
        await retention.Received(1).ReclaimAsync(Repository, "acme", "1.3.0", "1.2.0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_that_started_a_walk_starts_no_pass_here()
    {
        var pruner = Substitute.For<IPluginVersionPruner>();
        var retention = Substitute.For<IPluginArtifactRetention>();

        await PluginRepositoryService.StartRetention(
            pruner, retention, NullLogger.Instance, Repository, Response(intent: Guid.NewGuid()), Before("1.2.0"));

        await pruner.DidNotReceiveWithAnyArgs().PruneAsync(default, default!, default!, default, default);
        await retention.DidNotReceiveWithAnyArgs().ReclaimAsync(default, default!, default!, default, default);
    }
}
