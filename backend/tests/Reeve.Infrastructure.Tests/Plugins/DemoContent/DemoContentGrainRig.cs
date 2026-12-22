using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.DemoContent;

namespace Reeve.Infrastructure.Tests.Plugins.DemoContent;

internal sealed class DemoContentGrainRig : IAsyncDisposable
{
    public static readonly DemoContentTarget Target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ManageFavorites: true);

    private readonly ServiceProvider main;
    private readonly CancellationTokenSource stopping = new();

    public DemoContentGrainRig()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(lifetime);
        services.AddSingleton<IDemoContentSeeder>(Seeder);
        services.AddSingleton(Substitute.For<IAuditWriter>());
        services.AddScoped<DemoContentRunner>();
        main = services.BuildServiceProvider();
    }

    public StoredRun Stored { get; } = new();

    public ScriptedSeeder Seeder { get; } = new();

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    public async Task<DemoContentGrain> ActivateAsync()
    {
        var grain = new DemoContentGrain(
            Stored.Load(),
            new ApplicationScopes(main.GetRequiredService<IServiceScopeFactory>()),
            new ApplicationClock(Time),
            NullLogger<DemoContentGrain>.Instance);
        await grain.OnActivateAsync(CancellationToken.None);
        return grain;
    }

    public Task StopApplicationAsync() => stopping.CancelAsync();

    public async ValueTask DisposeAsync()
    {
        await main.DisposeAsync();
        stopping.Dispose();
    }
}

internal sealed class StoredRun
{
    public DemoContentRun? Latest { get; set; }

    public Exception? WriteFault { get; set; }

    public IPersistentState<DemoContentState> Load() => new Loaded(this);

    private sealed class Loaded(StoredRun store) : IPersistentState<DemoContentState>
    {
        public DemoContentState State { get; set; } = new() { Latest = store.Latest };

        public string? Etag => null;

        public bool RecordExists => store.Latest is not null;

        public Task ClearStateAsync() => throw new NotSupportedException();

        public Task ReadStateAsync() => throw new NotSupportedException();

        public Task WriteStateAsync()
        {
            if (store.WriteFault is { } fault)
            {
                return Task.FromException(fault);
            }

            store.Latest = State.Latest;
            return Task.CompletedTask;
        }
    }
}
