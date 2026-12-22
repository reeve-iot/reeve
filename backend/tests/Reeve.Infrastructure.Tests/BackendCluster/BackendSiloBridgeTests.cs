using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloBridgeTests
{
    [Fact]
    public void A_registered_singleton_is_forwarded_and_the_silo_resolves_the_instance_of_the_main_host()
    {
        using var main = MainHost(services =>
        {
            services.AddSingleton<MainSingleton>();
            services.AddBackendSiloService<MainSingleton>();
        });

        var silo = Silo(main);

        silo.GetRequiredService<MainSingleton>().Should().BeSameAs(main.GetRequiredService<MainSingleton>());
    }

    [Fact]
    public void A_service_that_is_not_forwarded_is_not_in_the_silo()
    {
        using var main = MainHost(services => services.AddSingleton<MainSingleton>());

        Silo(main).GetService<MainSingleton>().Should().BeNull();
    }

    [Fact]
    public void Forwarding_a_service_that_is_scoped_or_not_registered_is_refused_naming_the_way_in()
    {
        var scoped = new ServiceCollection();
        scoped.AddScoped<MainSingleton>();
        var missing = new ServiceCollection();

        var forwardScoped = () => scoped.AddBackendSiloService<MainSingleton>();
        var forwardMissing = () => missing.AddBackendSiloService<MainSingleton>();

        forwardScoped.Should().Throw<InvalidOperationException>().WithMessage("*only singletons*IApplicationScopes*");
        forwardMissing.Should().Throw<InvalidOperationException>().WithMessage("*not registered*");
    }

    [Fact]
    public async Task The_scope_wrapper_opens_a_scope_of_the_main_host_for_a_scoped_service()
    {
        using var main = MainHost(services => services.AddScoped<ScopedService>());
        var silo = Silo(main);

        var scopes = silo.GetRequiredService<IApplicationScopes>();
        await using var first = scopes.Open();
        await using var second = scopes.Open();

        var inFirst = first.ServiceProvider.GetRequiredService<ScopedService>();
        inFirst.Should().BeSameAs(first.ServiceProvider.GetRequiredService<ScopedService>());
        inFirst.Should().NotBeSameAs(second.ServiceProvider.GetRequiredService<ScopedService>());
        silo.GetService<ScopedService>().Should().BeNull();
    }

    [Fact]
    public void The_workflow_clock_of_the_main_host_is_forwarded_and_the_silo_keeps_no_main_clock_of_its_own_type()
    {
        var clock = new FakeTimeProvider();
        using var main = MainHost(services => services.AddSingleton<TimeProvider>(clock));

        var silo = Silo(main);

        silo.GetRequiredService<IApplicationClock>().Time.Should().BeSameAs(clock);
        silo.GetService<TimeProvider>().Should().BeNull();
    }

    [Fact]
    public async Task Disposing_the_silo_container_leaves_the_forwarded_singletons_of_the_main_host_alive()
    {
        using var main = MainHost(services =>
        {
            services.AddSingleton<DisposableSingleton>();
            services.AddBackendSiloService<DisposableSingleton>();
        });
        var silo = Silo(main);

        await silo.DisposeAsync();

        main.GetRequiredService<DisposableSingleton>().Disposed.Should().BeFalse();
    }

    private static ServiceProvider MainHost(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        services.TryAddSingleton(TimeProvider.System);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider Silo(ServiceProvider main)
    {
        var silo = new ServiceCollection();
        BackendSiloBridge.Apply(silo, main, main.GetServices<BackendSiloForward>().Select(forward => forward.ServiceType));
        return silo.BuildServiceProvider();
    }

    private sealed class MainSingleton;

    private sealed class ScopedService;

    private sealed class DisposableSingleton : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
