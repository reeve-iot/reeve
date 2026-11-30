using AwesomeAssertions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginGenerationGuardTests
{
    private const string Type = "acme.driver";
    private static readonly Guid Instance = Guid.NewGuid();

    private readonly FakeGenerationStore _store = new();
    private readonly IClusterScopeAccessor _scopes = Substitute.For<IClusterScopeAccessor>();
    private int _published;

    public PluginGenerationGuardTests() => _scopes.Current.Returns((IClusterScope?)null);

    private PluginGenerationGuard Guard() => new(_store, _scopes);

    private bool Register(IGeneration? builtOn, bool publishResult = true) =>
        Guard().TryRegister(Instance, builtOn, () => { _published++; return publishResult; });

    private static PluginInstanceState Rows(params (Guid Id, string Type, bool Enabled, long Revision)[] rows) =>
        PluginInstanceState.Build(rows, null);

    private FakeGeneration PublishRow(string type, bool enabled, long revision) =>
        _store.Publish(("plugin_instance", Rows((Instance, type, enabled, revision))), ("plugin_grant", PluginGrantState.Build([], null)));

    [Fact]
    public void A_start_with_no_generation_publishes_without_a_check()
    {
        Register(builtOn: null).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Fact]
    public void A_start_that_began_before_the_first_generation_is_refused_once_there_is_one()
    {
        PublishRow(Type, enabled: true, revision: 1);

        Register(builtOn: null).Should().BeFalse("nothing was read from a generation, so nothing can say it is still current");

        _published.Should().Be(0);
    }

    [Fact]
    public void A_start_built_on_the_row_Current_still_holds_registers()
    {
        PublishRow(Type, enabled: true, revision: 3);

        Register(Guard().BeginBuild()).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("type")]
    [InlineData("disabled")]
    [InlineData("absent")]
    public void A_start_whose_row_changed_since_it_began_is_refused_and_publishes_nothing(string change)
    {
        PublishRow(Type, enabled: true, revision: 3);
        var builtOn = Guard().BeginBuild();
        switch (change)
        {
            case "revision": PublishRow(Type, enabled: true, revision: 4); break;
            case "type": PublishRow("acme.other", enabled: true, revision: 3); break;
            case "disabled": PublishRow(Type, enabled: false, revision: 3); break;
            default: _store.Publish(("plugin_instance", Rows()), ("plugin_grant", PluginGrantState.Build([], null))); break;
        }

        Register(builtOn).Should().BeFalse();

        _published.Should().Be(0, "a copy built from a row the newer generation replaced never enters the running map");
    }

    [Fact]
    public void A_start_the_publish_declines_reports_it_did_not_register()
    {
        PublishRow(Type, enabled: true, revision: 1);

        Register(Guard().BeginBuild(), publishResult: false).Should().BeFalse();
    }

    [Fact]
    public void A_start_refused_only_because_another_instances_row_changed_commits_on_the_newer_generation()
    {
        PublishRow(Type, enabled: true, revision: 1);
        var builtOn = Guard().BeginBuild();
        var other = Guid.NewGuid();
        _store.OnNextCurrentReadOutsideActivation = () =>
            _store.Publish(("plugin_instance", Rows((Instance, Type, true, 1), (other, Type, true, 7))));

        Register(builtOn).Should().BeTrue();

        _published.Should().Be(1, "the supersession was for a key this start does not touch, so it commits once on Current");
        _store.Activations.Should().Be(1);
    }

    [Fact]
    public void A_start_overtaken_by_a_newer_edit_of_its_own_instance_never_registers()
    {
        PublishRow(Type, enabled: true, revision: 1);
        var builtOn = Guard().BeginBuild();
        _store.OnNextCurrentReadOutsideActivation = () =>
            _store.Publish(("plugin_instance", Rows((Instance, Type, true, 2))));

        Register(builtOn).Should().BeFalse();

        _published.Should().Be(0, "the superseding generation names another row, so the retry on it refuses");
    }

    private static PluginGrant Granting(string type, params string[] codes) =>
        new(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), type, codes, [], [], DateTimeOffset.UtcNow);

    private PluginGrantState PublishGrants(PluginGrantState? previous, params PluginGrant[] grants)
    {
        var state = PluginGrantState.Build(grants, previous);
        _store.Publish(("plugin_grant", state));
        return state;
    }

    private bool Arm(IGeneration? builtOn, string type = Type) =>
        Guard().TryArm(type, builtOn, () => { _published++; return true; });

    [Fact]
    public void A_start_built_on_a_grant_that_was_revoked_since_is_refused_and_publishes_nothing()
    {
        PublishRow(Type, enabled: true, revision: 1);
        var first = PublishGrants(null, Granting(Type, "devices.read"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(first, Granting(Type));

        Guard().TryRegister(Instance, builtOn, () => { _published++; return true; }).Should().BeFalse();

        _published.Should().Be(0, "a facade wired with the revoked grant never becomes reachable");
    }

    [Fact]
    public void A_start_built_before_another_types_grant_changed_registers_because_its_own_type_kept_its_state()
    {
        PublishRow(Type, enabled: true, revision: 1);
        var first = PublishGrants(null, Granting(Type, "devices.read"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(first, Granting(Type, "devices.read"), Granting("acme.other", "http.outbound"));

        Guard().TryRegister(Instance, builtOn, () => { _published++; return true; }).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Fact]
    public void A_start_whose_type_had_no_grant_rows_and_still_has_none_registers()
    {
        PublishRow(Type, enabled: true, revision: 1);
        var builtOn = Guard().BeginBuild();
        PublishGrants(_store.Current!.Get<PluginGrantState>("plugin_grant"), Granting("acme.other", "http.outbound"));

        Guard().TryRegister(Instance, builtOn, () => { _published++; return true; }).Should().BeTrue();
    }

    [Fact]
    public void A_start_whose_type_gained_its_first_grant_row_since_it_began_is_refused()
    {
        PublishRow(Type, enabled: true, revision: 1);
        var builtOn = Guard().BeginBuild();
        PublishGrants(_store.Current!.Get<PluginGrantState>("plugin_grant"), Granting(Type, "devices.read"));

        Guard().TryRegister(Instance, builtOn, () => { _published++; return true; }).Should().BeFalse();
    }

    [Fact]
    public void An_arm_built_on_the_grant_Current_still_holds_publishes()
    {
        PublishGrants(null, Granting(Type, "devices.read"));

        Arm(Guard().BeginBuild()).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Fact]
    public void An_arm_built_on_a_grant_that_moved_since_publishes_nothing()
    {
        var first = PublishGrants(null, Granting(Type, "devices.read"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(first, Granting(Type));

        Arm(builtOn).Should().BeFalse();

        _published.Should().Be(0, "the arm is dropped and the next sync cycle arms the trigger on the new grant");
    }

    [Fact]
    public void An_arm_superseded_only_by_another_types_grant_publishes_once_on_the_newer_generation()
    {
        var first = PublishGrants(null, Granting(Type, "devices.read"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(first, Granting(Type, "devices.read"), Granting("acme.other", "http.outbound"));

        Arm(builtOn).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Fact]
    public void An_arm_that_began_before_the_first_generation_is_refused_once_there_is_one()
    {
        Arm(builtOn: null).Should().BeTrue("with no generation anywhere there is nothing to be stale against");

        PublishGrants(null, Granting(Type, "devices.read"));
        Arm(builtOn: null).Should().BeFalse("nothing was read from a generation, and the next build begins on one");
    }

    [Fact]
    public void A_dispatch_with_no_pin_is_refused()
    {
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 1).Should().BeFalse("a replica that is not serving answers not running");
    }

    [Fact]
    public void A_running_instance_on_the_rows_revision_is_admitted()
    {
        PublishRow(Type, enabled: true, revision: 2);
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 2).Should().BeTrue();
    }

    [Fact]
    public void An_instance_ahead_of_the_pinned_row_is_admitted_because_the_pin_is_older_than_its_start()
    {
        PublishRow(Type, enabled: true, revision: 2);
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 3).Should().BeTrue();
    }

    [Fact]
    public void An_instance_behind_the_rows_revision_is_refused()
    {
        PublishRow(Type, enabled: true, revision: 2);
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 1).Should().BeFalse();
    }

    [Fact]
    public void An_instance_with_no_recorded_revision_is_refused()
    {
        PublishRow(Type, enabled: true, revision: 2);
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: null).Should().BeFalse();
    }

    [Fact]
    public void A_disabled_row_refuses_the_dispatch_before_the_stop_completes()
    {
        PublishRow(Type, enabled: false, revision: 2);
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 2).Should().BeFalse();
    }

    [Fact]
    public void An_absent_row_refuses_the_dispatch()
    {
        _store.Publish(("plugin_instance", Rows()), ("plugin_grant", PluginGrantState.Build([], null)));
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 2).Should().BeFalse();
    }

    [Fact]
    public void A_row_of_another_plugin_type_refuses_the_dispatch()
    {
        PublishRow("acme.other", enabled: true, revision: 2);
        using var view = Guard().OpenDispatch();

        view.Admits(Instance, Type, runningConfigRevision: 2).Should().BeFalse();
    }

    [Fact]
    public void A_dispatch_judges_the_generation_it_pinned_not_the_one_published_after()
    {
        PublishRow(Type, enabled: true, revision: 2);
        using var view = Guard().OpenDispatch();

        PublishRow(Type, enabled: false, revision: 2);

        view.Admits(Instance, Type, runningConfigRevision: 2).Should().BeTrue("one call site answers from one generation");
    }

    [Fact]
    public void The_grant_judgement_is_given_the_pinned_row_for_the_source_and_type()
    {
        var repository = Guid.NewGuid();
        _store.Publish(
            ("plugin_instance", Rows()),
            ("plugin_grant", PluginGrantState.Build([new PluginGrant(repository, Type, ["devices.read"], [], [], DateTimeOffset.UtcNow)], null)));
        using var view = Guard().OpenDispatch();

        string[]? seen = null;
        var agreed = view.GrantIsCurrent(repository, Type, "held", (held, stored) =>
        {
            held.Should().Be("held");
            seen = stored?.Codes.ToArray();
            return false;
        });

        agreed.Should().BeFalse("the answer is the caller's judgement of the pinned row");
        seen.Should().Equal("devices.read");
    }

    [Fact]
    public void A_grant_with_no_row_in_the_pinned_state_is_judged_against_no_row()
    {
        _store.Publish(("plugin_instance", Rows()), ("plugin_grant", PluginGrantState.Build([], null)));
        using var view = Guard().OpenDispatch();

        var judged = false;
        view.GrantIsCurrent(Guid.NewGuid(), Type, 0, (_, stored) =>
        {
            judged = stored is null;
            return true;
        });

        judged.Should().BeTrue();
    }

    [Fact]
    public void A_dispatch_outside_any_scope_begins_a_background_scope_and_ends_it_with_the_view()
    {
        var handle = Substitute.For<IClusterScopeHandle>();
        _scopes.BeginBackground().Returns(handle);
        PublishRow(Type, enabled: true, revision: 1);

        var view = Guard().OpenDispatch();
        handle.DidNotReceive().Dispose();
        view.Dispose();

        _scopes.Received(1).BeginBackground();
        handle.Received(1).Dispose();
    }

    [Fact]
    public void A_dispatch_inside_a_scope_begins_no_scope_of_its_own()
    {
        _scopes.Current.Returns(Substitute.For<IClusterScope>());
        PublishRow(Type, enabled: true, revision: 1);

        using var view = Guard().OpenDispatch();

        _scopes.DidNotReceive().BeginBackground();
    }
}
