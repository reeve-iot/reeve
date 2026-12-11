using System;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallLockKeyTests
{
    private static readonly Guid RepositoryId = Guid.Parse("2f2a1f7e-6d1c-4f5b-9a3e-8c7d6b5a4f30");

    [Theory]
    [InlineData("reeve.example.matter", "REEVE.Example.Matter")]
    [InlineData("matter", " matter ")]
    public void Another_spelling_takes_another_key(string first, string second)
    {
        PluginInstallLocks.InstallLockKey(RepositoryId, first)
            .Should().NotBe(PluginInstallLocks.InstallLockKey(RepositoryId, second),
                "a plugin type id is canonical and the readers of the rows the lock protects compare it exactly");
    }

    [Fact]
    public void The_key_matches_exactly_what_the_grant_readers_call_one_module()
    {
        var grant = new PluginGrant(
            RepositoryId, "reeve.example.matter", Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<string>(), DateTimeOffset.UnixEpoch);

        DeploymentGrantPrecedence.IsFor(grant, RepositoryId, "reeve.example.matter").Should().BeTrue();
        PluginInstallLocks.InstallLockKey(RepositoryId, grant.PluginTypeId)
            .Should().Be(PluginInstallLocks.InstallLockKey(RepositoryId, "reeve.example.matter"));
    }

    [Fact]
    public void The_key_agrees_with_the_grant_readers_in_BOTH_directions()
    {
        string[] stored = ["matter", "matter-i", "matter-ı", "zigbee"];
        string[] candidates =
            ["matter", "MATTER", "Matter", " matter ", "matter-i", "matter-I", "matter-ı", "matter-İ", "zigbee"];

        foreach (var left in stored)
        {
            foreach (var right in candidates)
            {
                var grant = new PluginGrant(
                    RepositoryId, left, Array.Empty<string>(), Array.Empty<string>(),
                    Array.Empty<string>(), DateTimeOffset.UnixEpoch);
                var sameModule = DeploymentGrantPrecedence.IsFor(grant, RepositoryId, right);
                var sameKey = PluginInstallLocks.InstallLockKey(RepositoryId, left)
                    == PluginInstallLocks.InstallLockKey(RepositoryId, right);

                sameKey.Should().Be(sameModule,
                    $"'{left}' and '{right}' must be one module to the lock exactly when they are one module "
                    + "to the readers of the rows it protects");
            }
        }
    }

    [Fact]
    public void Different_plugin_types_in_one_repository_take_different_keys()
    {
        PluginInstallLocks.InstallLockKey(RepositoryId, "matter")
            .Should().NotBe(PluginInstallLocks.InstallLockKey(RepositoryId, "zigbee2mqtt"));
    }

    [Fact]
    public void An_unattended_auto_update_never_queues_for_the_lock()
    {
        PluginInstallLocks.InstallLockWaitFor(isAutoUpdate: true, configuredSeconds: 120)
            .Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(120, 120)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    public void An_operator_install_waits_the_configured_budget(int configured, int expectedSeconds)
    {
        PluginInstallLocks.InstallLockWaitFor(isAutoUpdate: false, configured)
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds), "a negative budget must clamp, not run backwards");
    }

    [Fact]
    public void One_plugin_type_in_two_repositories_takes_different_keys()
    {
        PluginInstallLocks.InstallLockKey(RepositoryId, "matter")
            .Should().NotBe(PluginInstallLocks.InstallLockKey(Guid.NewGuid(), "matter"));
    }
}
