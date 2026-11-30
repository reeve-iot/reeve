using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class PluginInstallationPrecedenceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void Pick_matches_the_type_id_without_regard_to_case()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "My-Plugin", "1.0.0", Guid.NewGuid(), Now);

        PluginInstallationPrecedence.Pick(new[] { installation }, "my-plugin").Should().BeSameAs(installation);
    }

    [Fact]
    public void Pick_prefers_the_most_recently_updated_row_when_two_rows_mean_one_type()
    {
        var older = new PluginInstallation(Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), Now);
        var newer = new PluginInstallation(Guid.NewGuid(), "My-Plugin", "2.0.0", Guid.NewGuid(), Now);
        newer.SetInstalledVersion("2.0.0", Now.AddHours(1));

        PluginInstallationPrecedence.Pick(new[] { older, newer }, "my-plugin").Should().BeSameAs(newer);
    }

    [Fact]
    public void Pick_returns_null_when_no_row_speaks_for_the_type()
    {
        var other = new PluginInstallation(Guid.NewGuid(), "other-plugin", "1.0.0", Guid.NewGuid(), Now);

        PluginInstallationPrecedence.Pick(new[] { other }, "my-plugin").Should().BeNull();
    }

    [Fact]
    public void Pick_matches_a_stored_type_id_with_surrounding_whitespace()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), "acme", "1.0.0", Guid.NewGuid(), Now);
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!
            .SetValue(installation, " acme ");

        PluginInstallationPrecedence.Pick(new[] { installation }, "acme").Should().BeSameAs(installation);
    }

    [Fact]
    public void Pick_breaks_a_shared_update_stamp_by_the_lower_repository_id_regardless_of_input_order()
    {
        var repoA = new Guid("00000000-0000-0000-0000-0000000000a1");
        var repoB = new Guid("00000000-0000-0000-0000-0000000000b2");
        var fromB = new PluginInstallation(repoB, "my-plugin", "1.0.0", Guid.NewGuid(), Now);
        var fromA = new PluginInstallation(repoA, "my-plugin", "2.0.0", Guid.NewGuid(), Now);

        var pickedForward = PluginInstallationPrecedence.Pick(new[] { fromB, fromA }, "my-plugin");
        var pickedReversed = PluginInstallationPrecedence.Pick(new[] { fromA, fromB }, "my-plugin");

        pickedForward.Should().BeSameAs(pickedReversed);
        pickedForward.Should().BeSameAs(fromA);
    }
}
