using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class ConfigViewChangeServiceTests : IDisposable
{
    private sealed class First { }

    private sealed class Second { }

    private readonly FakeGenerationStore store = new();
    private readonly FakeTimeProvider time = new();
    private readonly ServiceProvider provider;
    private readonly ConfigViewChangeService service;
    private readonly IConfigView<First> first;
    private readonly IConfigView<Second> second;

    public ConfigViewChangeServiceTests()
    {
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IClusterGenerations>(store);
        services.AddSingleton(scopes);
        services.AddGenerationReaders().AddConfigView<First>("first").AddConfigView<Second>("second");
        provider = services.BuildServiceProvider();
        service = provider.GetServices<IHostedService>().OfType<ConfigViewChangeService>().Single();
        first = provider.GetRequiredService<IConfigView<First>>();
        second = provider.GetRequiredService<IConfigView<Second>>();
    }

    public void Dispose() => provider.Dispose();

    [Fact]
    public void Current_refuses_before_the_first_load_and_answers_the_state_after_it()
    {
        first.Invoking(view => view.Current).Should().Throw<ConfigurationNotLoadedException>().WithMessage("*First*");

        var state = new First();
        store.Publish(("first", state), ("second", new Second()));

        first.Current.Should().BeSameAs(state);
    }

    [Fact]
    public void Changed_is_raised_once_for_the_type_whose_state_was_replaced_and_for_no_other()
    {
        store.Publish(("first", new First()), ("second", new Second()));
        service.Compare();
        var (firstRaised, secondRaised) = (0, 0);
        first.Changed += () => firstRaised++;
        second.Changed += () => secondRaised++;

        store.Publish(("first", new First()));
        service.Compare();
        service.Compare();

        firstRaised.Should().Be(1);
        secondRaised.Should().Be(0);
    }

    [Fact]
    public void Changed_is_raised_by_the_first_load()
    {
        var raised = 0;
        first.Changed += () => raised++;
        service.Compare();
        raised.Should().Be(0);

        store.Publish(("first", new First()), ("second", new Second()));
        service.Compare();

        raised.Should().Be(1);
    }

    [Fact]
    public void A_state_that_arrives_before_the_replica_serves_is_raised_once_it_can_be_read()
    {
        var generation = Substitute.For<IGeneration>();
        var state = new First();
        generation.Get("first").Returns(state);
        generation.Get<First>("first").Returns(state);
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns(null, generation);
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        var view = new ConfigView<First>(scopes, generations, "first");
        var read = new List<First?>();
        view.Changed += () => read.Add(view.TryGet());

        ((IGenerationView)view).Observe(generation);
        read.Should().BeEmpty();
        ((IGenerationView)view).Observe(generation);

        read.Should().Equal(state);
    }

    [Fact]
    public void A_failing_subscriber_does_not_keep_another_view_from_raising()
    {
        var raised = 0;
        first.Changed += () => throw new InvalidOperationException();
        second.Changed += () => raised++;

        store.Publish(("first", new First()), ("second", new Second()));
        service.Compare();

        raised.Should().Be(1);
    }

    [Fact]
    public async Task The_running_service_raises_a_change_within_its_next_tick()
    {
        store.Publish(("first", new First()), ("second", new Second()));
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Changed += loaded.SetResult;
        await service.StartAsync(TestContext.Current.CancellationToken);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Changed += replaced.SetResult;

        store.Publish(("first", new First()));
        time.Advance(TimeSpan.FromSeconds(1));

        await replaced.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);
    }
}
