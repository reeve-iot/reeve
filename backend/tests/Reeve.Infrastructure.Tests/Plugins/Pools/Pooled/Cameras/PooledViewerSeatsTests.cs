using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;

public sealed class PooledViewerSeatsTests
{
    private const string Home = "backend-b";
    private const string TypeId = "fixture.camera";

    private readonly PooledBindings bindings = new();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly PoolReplicaId observer = PoolHostObservers.IdOf(Home, "pool-a");

    private bool registered = true;

    private GrainViewerSeats Seats(int max = 2) =>
        new(bindings, TypeId, instanceId, "pool-a", new ViewerHomes(new Reeve.Infrastructure.Cluster.ReplicaIdentity(Home), _ => registered), max);

    [Fact]
    public void A_seat_is_a_viewer_binding_of_the_instance_in_the_pool_replica_of_this_backend_and_names_this_backend_as_its_home()
    {
        var granted = Seats().Take().Should().BeOfType<ViewerSeat.Granted>().Subject;

        granted.Seat.HomeHint.Should().Be(Home);
        granted.Seat.Binding.Kind.Should().Be(PooledBindingKind.Viewer);
        granted.Seat.Binding.SubjectId.Should().Be(instanceId);
        granted.Seat.Binding.ReplicaId.Should().Be(observer);
        bindings.Find(granted.Seat.Binding.BindingId, observer).Should().BeSameAs(granted.Seat.Binding);
    }

    [Fact]
    public void A_seat_never_replaces_the_instance_binding_of_the_instance()
    {
        var instance = new PooledBinding(PooledBindingKind.Instance, TypeId, instanceId, observer, DenyAll());
        bindings.Bind(instance);

        Seats().Take();

        instance.Ended.IsCancellationRequested.Should().BeFalse();
        bindings.Find(instance.BindingId, observer).Should().BeSameAs(instance);
    }

    [Fact]
    public void Returning_a_seat_ends_its_binding_and_frees_the_place_once()
    {
        var seats = Seats(max: 1);
        var first = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject.Seat;

        seats.Take().Should().BeOfType<ViewerSeat.Full>();
        first.Dispose();
        first.Dispose();
        var second = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject.Seat;

        first.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        bindings.Find(first.Binding.BindingId, observer).Should().BeNull();
        seats.Take().Should().BeOfType<ViewerSeat.Full>("a seat that is returned twice frees one place only");
        second.Binding.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void Releasing_the_viewer_bindings_of_a_pool_replica_ends_every_seat_of_it_and_no_other()
    {
        var seats = Seats();
        var one = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject.Seat;
        var two = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject.Seat;
        var elsewhere = new PooledBinding(PooledBindingKind.Viewer, TypeId, instanceId, PoolHostObservers.IdOf(Home, "pool-b"), DenyAll());
        bindings.Bind(elsewhere);

        bindings.UnbindViewers(observer);

        one.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        two.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        elsewhere.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void Retiring_the_seats_of_a_replaced_proxy_ends_every_open_seat_and_takes_no_more()
    {
        var seats = Seats();
        var open = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject.Seat;
        var released = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject.Seat;
        released.Dispose();

        seats.Dispose();

        open.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        seats.Take().Should().BeOfType<ViewerSeat.NotRunning>();
    }

    [Fact]
    public void No_seat_is_taken_before_the_observer_of_this_replica_is_registered_with_the_pool()
    {
        registered = false;
        var seats = Seats();

        var before = seats.Take();
        registered = true;
        var after = seats.Take();

        before.Should().BeOfType<ViewerSeat.NotRunning>();
        after.Should().BeOfType<ViewerSeat.Granted>();
    }

    [Fact]
    public void The_seats_of_an_instance_binding_name_no_home_and_refuse_when_the_binding_ended_or_is_missing()
    {
        var binding = new PooledBinding(PooledBindingKind.Instance, TypeId, instanceId, observer, DenyAll());
        PooledBinding? current = binding;
        var seats = new InstanceViewerSeats(() => current, 1);

        var granted = seats.Take().Should().BeOfType<ViewerSeat.Granted>().Subject;
        seats.Take().Should().BeOfType<ViewerSeat.Full>();
        granted.Seat.Dispose();
        binding.End();
        var afterEnd = seats.Take();
        current = null;
        var missing = seats.Take();

        granted.Seat.HomeHint.Should().BeNull();
        granted.Seat.Binding.Should().BeSameAs(binding);
        afterEnd.Should().BeOfType<ViewerSeat.NotRunning>();
        missing.Should().BeOfType<ViewerSeat.NotRunning>();
    }

    private static Reeve.PluginAbstractions.IPluginHostServices DenyAll() => NSubstitute.Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>();
}
