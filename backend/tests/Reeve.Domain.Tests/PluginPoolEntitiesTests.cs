using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class PluginPoolEntitiesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = T0.AddHours(1);

    [Theory]
    [InlineData("edge")]
    [InlineData("pool-2")]
    [InlineData("0")]
    [InlineData("a-b-c")]
    public void A_pool_is_created_under_an_id_of_lowercase_letters_digits_and_hyphens(string id)
    {
        var pool = new PluginPool(id, "Edge", "hash", T0);

        pool.Id.Should().Be(id);
        pool.Name.Should().Be("Edge");
        pool.TokenHash.Should().Be("hash");
        pool.CreatedAtUtc.Should().Be(T0);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Edge")]
    [InlineData("edge pool")]
    [InlineData("edge_pool")]
    [InlineData("edge.pool")]
    [InlineData("edge\n")]
    [InlineData("-")]
    [InlineData("a-")]
    [InlineData("-a")]
    [InlineData("-edge-")]
    public void A_pool_id_of_another_shape_is_refused(string id)
    {
        var create = () => new PluginPool(id, "Edge", "hash", T0);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_pool_id_of_sixty_three_characters_is_accepted_and_one_of_sixty_four_is_refused()
    {
        new PluginPool(new string('a', 63), "Edge", "hash", T0).Id.Should().HaveLength(63);

        var create = () => new PluginPool(new string('a', 64), "Edge", "hash", T0);

        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_pool_is_renamed_under_the_rule_of_its_constructor_and_keeps_its_token_and_time()
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        pool.Rename("  The edge  ");

        pool.Name.Should().Be("The edge");
        pool.TokenHash.Should().Be("hash");
        pool.CreatedAtUtc.Should().Be(T0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_pool_is_not_renamed_to_a_blank_name(string name)
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        var rename = () => pool.Rename(name);

        rename.Should().Throw<ArgumentException>();
        pool.Name.Should().Be("Edge");
    }

    [Fact]
    public void A_pool_requires_one_process_unless_told_otherwise()
    {
        new PluginPool("edge", "Edge", "hash", T0).RequiredProcesses.Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_pool_keeps_a_required_process_count_of_none_or_one(int count)
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0, count);
        pool.SetRequiredProcesses(1 - count);

        pool.RequiredProcesses.Should().Be(1 - count);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void A_required_process_count_beyond_none_or_one_is_refused(int count)
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        var create = () => new PluginPool("edge", "Edge", "hash", T0, count);
        var set = () => pool.SetRequiredProcesses(count);

        create.Should().Throw<ArgumentOutOfRangeException>();
        set.Should().Throw<ArgumentOutOfRangeException>();
        pool.RequiredProcesses.Should().Be(1);
    }

    [Fact]
    public void Default_is_an_ordinary_pool_id()
    {
        var pool = new PluginPool("default", "Default", "hash", T0);

        pool.Id.Should().Be("default");
        pool.IsDefault.Should().BeFalse();
    }

    [Fact]
    public void A_pool_becomes_the_default_and_stops_being_it()
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        pool.MakeDefault();
        pool.IsDefault.Should().BeTrue();

        pool.ClearDefault();
        pool.IsDefault.Should().BeFalse();
    }

    [Fact]
    public void An_assignment_keeps_its_type_id_and_its_pool()
    {
        var assignment = new PluginPoolAssignment("acme.driver", "edge", T0);

        assignment.PluginTypeId.Should().Be("acme.driver");
        assignment.PoolId.Should().Be("edge");
        assignment.AssignedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void An_assignment_to_a_pool_named_default_is_an_ordinary_assignment()
    {
        var assignment = new PluginPoolAssignment("acme.driver", "default", T0);

        assignment.PoolId.Should().Be("default");
    }

    [Fact]
    public void Moving_an_assignment_changes_its_pool_and_its_time()
    {
        var assignment = new PluginPoolAssignment("acme.driver", "edge", T0);

        assignment.MoveTo("other", T1);

        assignment.PoolId.Should().Be("other");
        assignment.AssignedAtUtc.Should().Be(T1);
    }

    [Fact]
    public void Moving_an_assignment_to_an_id_of_the_wrong_shape_is_refused_and_leaves_it_as_it_was()
    {
        var assignment = new PluginPoolAssignment("acme.driver", "edge", T0);

        var move = () => assignment.MoveTo("Bad Id", T1);

        move.Should().Throw<ArgumentException>();
        assignment.PoolId.Should().Be("edge");
        assignment.AssignedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void An_assignment_refuses_a_blank_type_id_and_a_malformed_pool_id()
    {
        var blankType = () => new PluginPoolAssignment(" ", "edge", T0);
        var malformedPool = () => new PluginPoolAssignment("acme.driver", "Edge Pool", T0);
        var move = () => new PluginPoolAssignment("acme.driver", "edge", T0).MoveTo("Edge Pool", T1);

        blankType.Should().Throw<ArgumentException>();
        malformedPool.Should().Throw<ArgumentException>();
        move.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Replacing_the_token_hash_keeps_everything_else_of_the_pool()
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        pool.ReplaceTokenHash("other-hash");

        pool.TokenHash.Should().Be("other-hash");
        pool.Id.Should().Be("edge");
        pool.Name.Should().Be("Edge");
        pool.CreatedAtUtc.Should().Be(T0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Replacing_the_token_hash_with_a_blank_one_is_refused_and_keeps_the_hash(string? blank)
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        var replace = () => pool.ReplaceTokenHash(blank!);

        replace.Should().Throw<ArgumentException>();
        pool.TokenHash.Should().Be("hash");
    }

    [Fact]
    public void A_pool_deployed_as_an_application_keeps_its_application_and_its_protected_token()
    {
        var applicationId = Guid.NewGuid();

        var pool = PluginPool.ForApplication("edge", "Edge", "hash", "protected", applicationId, T0);

        pool.ApplicationId.Should().Be(applicationId);
        pool.ProtectedToken.Should().Be("protected");
        pool.TokenHash.Should().Be("hash");
        pool.RequiredProcesses.Should().Be(PluginPool.DefaultRequiredProcesses);
        pool.IsDefault.Should().BeFalse();
    }

    [Fact]
    public void A_pool_deployed_as_an_application_needs_an_application_id_and_a_protected_token()
    {
        var noApplication = () => PluginPool.ForApplication("edge", "Edge", "hash", "protected", Guid.Empty, T0);
        var noToken = () => PluginPool.ForApplication("edge", "Edge", "hash", " ", Guid.NewGuid(), T0);

        noApplication.Should().Throw<ArgumentException>();
        noToken.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Replacing_the_token_of_a_deployed_pool_replaces_its_hash_and_its_protected_copy()
    {
        var pool = PluginPool.ForApplication("edge", "Edge", "hash", "protected", Guid.NewGuid(), T0);

        pool.ReplaceToken("new-hash", "new-protected");

        pool.TokenHash.Should().Be("new-hash");
        pool.ProtectedToken.Should().Be("new-protected");
    }

    [Fact]
    public void A_pool_Reeve_did_not_deploy_has_no_token_of_its_own_to_replace()
    {
        var pool = new PluginPool("edge", "Edge", "hash", T0);

        var act = () => pool.ReplaceToken("new-hash", "new-protected");

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'edge'");
        pool.TokenHash.Should().Be("hash");
        pool.ProtectedToken.Should().BeNull();
    }
}
