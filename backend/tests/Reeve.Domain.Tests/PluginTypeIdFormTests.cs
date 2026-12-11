using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class PluginTypeIdFormTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    public static TheoryData<string, Func<string, object>> Rows => new()
    {
        { "installation", id => new PluginInstallation(Guid.NewGuid(), id, "1.0.0", Guid.NewGuid(), Now) },
        { "instance", id => new PluginInstance(Guid.NewGuid(), id, "Kitchen", true, Now) },
        { "grant", id => new PluginGrant(Guid.NewGuid(), id, [], [], [], Now) },
        { "subscription", id => new PluginAutoUpdateSubscription(Guid.NewGuid(), id, Guid.NewGuid(), "1.0.0", PluginAutoUpdateMode.FollowLatestPatch, Now) },
        { "pool assignment", id => new PluginPoolAssignment(id, "edge", Now) },
    };

    [Theory]
    [InlineData("acme-agent")]
    [InlineData("acme.driver_2")]
    public void A_lower_case_id_without_surrounding_whitespace_is_canonical(string id)
    {
        PluginTypeIdForm.IsCanonical(id).Should().BeTrue();
    }

    [Theory]
    [InlineData("Acme-Agent")]
    [InlineData("ACME")]
    [InlineData(" acme-agent")]
    [InlineData("acme-agent ")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void An_id_with_upper_case_or_surrounding_whitespace_is_not_canonical(string? id)
    {
        PluginTypeIdForm.IsCanonical(id).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_row_keyed_by_plugin_type_stores_a_canonical_id_as_given(string row, Func<string, object> create)
    {
        var act = () => create("acme-agent");

        act.Should().NotThrow(row);
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_row_keyed_by_plugin_type_refuses_a_non_canonical_id_and_names_it(string row, Func<string, object> create)
    {
        foreach (var id in new[] { "Acme-Agent", " acme-agent " })
        {
            var act = () => create(id);

            act.Should().Throw<ArgumentException>(row).WithMessage($"*'{id}'*not canonical*");
        }
    }
}
