using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.HealthAlerts;

namespace Reeve.Infrastructure.Tests.HealthAlerts;

public sealed class HealthAlertPassTests : IAsyncDisposable
{
    private readonly Runs runs = new();
    private readonly ServiceProvider services;
    private readonly HealthAlertPass pass;

    public HealthAlertPassTests()
    {
        services = new ServiceCollection().AddSingleton(runs)
            .AddHealthAlertCheck<Failing>().AddHealthAlertCheck<HalfMinute>().AddHealthAlertCheck<TwoMinutes>()
            .BuildServiceProvider(validateScopes: true);
        pass = new HealthAlertPass(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetServices<HealthAlertCheckRegistration>(), NullLogger<HealthAlertPass>.Instance);
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();

    [Fact]
    public async Task A_failing_check_does_not_keep_the_others_from_running()
    {
        await pass.RunAsync(0, CancellationToken.None);

        runs.Names.Should().Equal(nameof(Failing), nameof(HalfMinute), nameof(TwoMinutes));
    }

    [Fact]
    public async Task Each_check_keeps_its_own_interval()
    {
        for (var number = 0; number < 8; number++)
        {
            await pass.RunAsync(number, CancellationToken.None);
        }

        runs.Names.Count(name => name == nameof(HalfMinute)).Should().Be(8);
        runs.Names.Count(name => name == nameof(TwoMinutes)).Should().Be(2);
    }

    [Fact]
    public async Task Stopping_ends_the_pass()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        var run = () => pass.RunAsync(0, stopped.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        runs.Names.Should().Equal(nameof(Failing));
    }

    private sealed class Runs
    {
        public List<string> Names { get; } = [];
    }

    private sealed class Failing(Runs runs) : IHealthAlertCheck
    {
        public string Name => nameof(Failing);

        public TimeSpan Every => TimeSpan.FromSeconds(30);

        public Task RunAsync(CancellationToken cancellationToken)
        {
            runs.Names.Add(Name);
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("this check always fails");
        }
    }

    private sealed class HalfMinute(Runs runs) : IHealthAlertCheck
    {
        public string Name => nameof(HalfMinute);

        public TimeSpan Every => TimeSpan.FromSeconds(30);

        public Task RunAsync(CancellationToken cancellationToken)
        {
            runs.Names.Add(Name);
            return Task.CompletedTask;
        }
    }

    private sealed class TwoMinutes(Runs runs) : IHealthAlertCheck
    {
        public string Name => nameof(TwoMinutes);

        public TimeSpan Every => TimeSpan.FromMinutes(2);

        public Task RunAsync(CancellationToken cancellationToken)
        {
            runs.Names.Add(Name);
            return Task.CompletedTask;
        }
    }
}
