using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SpecVerificationTests
{
    private const string TypeId = "verified-type";
    private const string Pool = "pool-a";
    private const string Sha = "a1b2c3";

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly List<PooledTypeRefusal> raised = [];
    private readonly PooledTypeVerification verification;
    private PoolClientResult clientResult = new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>());

    public SpecVerificationTests()
    {
        var clients = Substitute.For<IPoolClients>();
        clients.For(Pool).Returns(_ => clientResult);
        var callers = new Reeve.Infrastructure.Plugins.Pools.Envelope.GrainPoolCallers(clients, new PooledBindings(), TimeProvider.System);
        var provider = new ServiceCollection().AddSingleton(Substitute.For<IAuditWriter>()).BuildServiceProvider();
        verification = new PooledTypeVerification(
            TimeProvider.System,
            new Reeve.Infrastructure.Plugins.Pools.PoolFailures(),
            Substitute.For<Reeve.Infrastructure.Plugins.Builds.IPluginBuilds>(),
            () => TestPluginRuntimeRecords.Create(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            () => callers,
            () => throw new InvalidOperationException("A judgement registers nothing."),
            "test-replica",
            NullLogger<PooledTypeVerification>.Instance);
        verification.Refused += raised.Add;
    }

    [Fact]
    public void A_description_that_matches_the_declaration_passes_and_raises_nothing()
    {
        var check = () => SpecVerification.Check(verification, Request(Described(PooledFactories.MinimalDeclaration)), Read(caughtUp: true), Source(), Pool);

        check.Should().NotThrow();
        raised.Should().BeEmpty();
    }

    [Fact]
    public void A_description_that_differs_is_refused_for_good_at_a_head_that_has_caught_up_and_is_raised_once()
    {
        var other = Described(PooledFactories.MinimalDeclaration with { Factory = PooledFactories.MinimalDeclaration.Factory with { DisplayName = "Another" } });
        var request = Request(other);

        var first = Record.Exception(() => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool));
        var second = Record.Exception(() => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool));

        first.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(InstanceFaults.NotStartable);
        second.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(InstanceFaults.NotStartable);
        raised.Should().ContainSingle().Which.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
    }

    [Fact]
    public void A_description_that_differs_is_only_retried_while_the_backend_is_behind_the_requested_generation()
    {
        var other = Described(PooledFactories.MinimalDeclaration with { Factory = PooledFactories.MinimalDeclaration.Factory with { DisplayName = "Another" } });

        var check = () => SpecVerification.Check(verification, Request(other), Read(caughtUp: false), Source(), Pool);

        check.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.SpecUnavailable);
    }

    [Fact]
    public void A_start_whose_build_is_not_the_build_this_replica_holds_is_retried_before_anything_is_compared()
    {
        var request = Request(Described(PooledFactories.MinimalDeclaration)) with { AssemblySha256 = "another-build" };

        var check = () => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool);

        check.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.SpecUnavailable);
        raised.Should().BeEmpty();
    }

    [Fact]
    public void A_start_that_carries_no_description_is_refused_for_good_at_any_head()
    {
        var caughtUp = () => SpecVerification.Check(verification, Request(null), Read(caughtUp: true), Source(), Pool);
        var behind = () => SpecVerification.Check(verification, Request(null), Read(caughtUp: false), Source(), Pool);

        caughtUp.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.NotStartable);
        behind.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.NotStartable);
    }

    [Fact]
    public void A_refusal_ends_when_a_later_description_of_the_same_build_matches_again()
    {
        var other = Described(PooledFactories.MinimalDeclaration with { Factory = PooledFactories.MinimalDeclaration.Factory with { DisplayName = "Another" } });
        Record.Exception(() => SpecVerification.Check(verification, Request(other), Read(caughtUp: true), Source(), Pool));

        var check = () => SpecVerification.Check(verification, Request(Described(PooledFactories.MinimalDeclaration)), Read(caughtUp: true), Source(), Pool);

        check.Should().NotThrow();
    }

    [Fact]
    public void A_type_the_assembly_does_not_export_is_refused_for_good_as_type_not_found_with_the_text_of_the_registration_refusal_raised_once()
    {
        var request = Request(null) with { Refused = new DescribeRefusal(PluginCallCodes.TypeNotFound, "The assembly Verified exports no plugin type 'verified-type'.") };

        var first = Record.Exception(() => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool));
        var second = Record.Exception(() => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool));

        var refusal = raised.Should().ContainSingle().Subject;
        refusal.Code.Should().Be(PluginCallCodes.TypeNotFound);
        refusal.Problem.Should().Be("The assembly Verified exports no plugin type 'verified-type'. Refused by the pool 'pool-a'.");
        foreach (var answer in new[] { first, second })
        {
            var exception = answer.Should().BeOfType<PoolCallException>().Subject;
            exception.Code.Should().Be(InstanceFaults.TypeNotFound);
            exception.Message.Should().Be("type_not_found: The assembly Verified exports no plugin type 'verified-type'. Refused by the pool 'pool-a'.");
        }
    }

    [Fact]
    public void A_type_the_assembly_does_not_export_is_only_retried_while_the_backend_is_behind_the_requested_generation()
    {
        var request = Request(null) with { Refused = new DescribeRefusal(PluginCallCodes.TypeNotFound, "The assembly exports no such type.") };

        var check = () => SpecVerification.Check(verification, request, Read(caughtUp: false), Source(), Pool);

        check.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.SpecUnavailable);
    }

    [Fact]
    public void A_description_failure_that_judges_no_build_is_refused_as_not_startable_and_raises_nothing()
    {
        var request = Request(null) with { Refused = new DescribeRefusal(PoolCallCodes.SessionEnded, "cut") };

        var check = () => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool);

        check.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.NotStartable);
        raised.Should().BeEmpty();
    }

    private static readonly PoolBuildDifference Difference = new("1.6.0+new", "1.5.0+old");

    private void RunsTwoBuilds() =>
        clientResult = new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>())
        {
            Builds = new PoolBuildSpread.MixedSince(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero), Difference),
        };

    [Fact]
    public void A_description_that_differs_while_the_pool_runs_two_builds_is_retried_and_kept_by_no_one()
    {
        RunsTwoBuilds();
        var other = Described(PooledFactories.MinimalDeclaration with { Factory = PooledFactories.MinimalDeclaration.Factory with { DisplayName = "Another" } });

        var check = () => SpecVerification.Check(verification, Request(other), Read(caughtUp: true), Source(), Pool);
        var between = check.Should().Throw<PoolCallException>().Which;
        between.Code.Should().Be(InstanceFaults.SpecUnavailable);
        between.Message.Should().Contain("runs a build other than this replica's").And.Contain("next ensure repeats it").And.NotContain("Reinstall");
        clientResult = new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>());
        var later = () => SpecVerification.Check(verification, Request(Described(PooledFactories.MinimalDeclaration)), Read(caughtUp: true), Source(), Pool);

        raised.Should().BeEmpty();
        later.Should().NotThrow();
    }

    [Fact]
    public void A_description_failure_that_judges_the_build_while_the_pool_runs_two_builds_is_retried_and_kept_by_no_one()
    {
        RunsTwoBuilds();
        var request = Request(null) with { Refused = new DescribeRefusal(PoolCallCodes.MalformedResponse, "does not fit") };

        var check = () => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool);
        var between = check.Should().Throw<PoolCallException>().Which;
        between.Code.Should().Be(InstanceFaults.SpecUnavailable);
        between.Message.Should().Contain("runs a build other than this replica's").And.Contain("next ensure repeats it");
        clientResult = new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>());
        var again = () => SpecVerification.Check(verification, request, Read(caughtUp: true), Source(), Pool);

        again.Should().Throw<PoolCallException>().Which.Code.Should().Be(InstanceFaults.NotStartable);
        raised.Should().ContainSingle();
    }

    private InstanceSpecRequest Request(PluginTypeDescriptor? described) => new(instanceId, TypeId, 5, Sha, described, null);

    private static SpecRow Read(bool caughtUp)
    {
        var generation = Substitute.For<Reeve.Cluster.IGeneration>();
        generation.Head.Returns(caughtUp ? 5L : 4L);
        return new SpecRow(generation, new PluginInstanceRow(TypeId, true, 1));
    }

    private static PooledTypeSource Source() => new(TypeId, "1.2.0", new PluginBuildRef.InDirectory("/plugins/verified/Verified.dll"), Sha, PooledFactories.MinimalDeclaration);

    private static PluginTypeDescriptor Described(PluginDeclaration declaration) => new(TypeId, declaration.Factory, declaration.Parts);
}
