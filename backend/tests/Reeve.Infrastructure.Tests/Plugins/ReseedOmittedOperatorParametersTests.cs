using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ReseedOmittedOperatorParametersTests
{
    private static IReadOnlyDictionary<string, string?> Reseed(
        IReadOnlyDictionary<string, string?> submitted, params IReadOnlyDictionary<string, string?>[] stored)
        => WorkloadDeploymentParameters.ReseedOmittedOperatorParameters(
            stored.Select((values, i) => ($"w{i}", values)).ToList(),
            submitted,
            NullLogger.Instance);

    private static Dictionary<string, string?> Stored(params (string Key, string? Value)[] values)
        => values.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

    [Fact]
    public void An_update_that_omits_the_operators_user_and_groups_keeps_them()
    {
        var stored = Stored(("security.runAsUser", "2000"), ("security.runAsGroup", "2000"), ("security.fsGroup", "2001"));

        var reseeded = Reseed(new Dictionary<string, string?>(), stored, stored);

        reseeded.Should().Contain("security.runAsUser", "2000")
            .And.Contain("security.runAsGroup", "2000")
            .And.Contain("security.fsGroup", "2001");
    }

    [Fact]
    public void An_update_that_omits_a_read_only_root_keeps_it_on()
        => Reseed(new Dictionary<string, string?>(), Stored(("security.readOnlyRootFilesystem", "true")))
            .Should().Contain("security.readOnlyRootFilesystem", "true");

    [Fact]
    public void A_read_only_root_that_was_off_is_not_carried()
        => Reseed(new Dictionary<string, string?>(), Stored(("security.readOnlyRootFilesystem", "false")))
            .Should().NotContainKey("security.readOnlyRootFilesystem");

    [Fact]
    public void A_submitted_user_wins_over_the_stored_one()
        => Reseed(
                new Dictionary<string, string?> { ["security.runAsUser"] = "0" },
                Stored(("security.runAsUser", "2000")))
            .Should().Contain("security.runAsUser", "0");

    [Fact]
    public void Workloads_that_stored_different_users_carry_none()
        => Reseed(
                new Dictionary<string, string?>(),
                Stored(("security.runAsUser", "2000")),
                Stored(("security.runAsUser", "3000")))
            .Should().NotContainKey("security.runAsUser");
}
