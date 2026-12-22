using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

internal sealed class RunningConfigReaction<TState> : IAsyncDisposable
    where TState : class
{
    private readonly ServiceProvider services;
    private readonly ConfigReaction<TState> reaction;
    private readonly ReadSignal readSignal;

    private RunningConfigReaction(TState initial, Action<IServiceCollection> register)
    {
        View = new SettableConfigView<TState>(initial);
        readSignal = new ReadSignal(View);
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton(TimeProvider.System);
        register(collection);
        collection.AddSingleton<IConfigView<TState>>(readSignal);
        services = collection.BuildServiceProvider();
        reaction = services.GetServices<IHostedService>().OfType<ConfigReaction<TState>>().Single();
    }

    public SettableConfigView<TState> View { get; }

    public static async Task<RunningConfigReaction<TState>> StartAsync(TState initial, Action<IServiceCollection> register)
    {
        var running = new RunningConfigReaction<TState>(initial, register);
        await running.reaction.StartAsync(CancellationToken.None);
        await running.readSignal.FirstRead.Guarded();
        return running;
    }

    public async ValueTask DisposeAsync()
    {
        await reaction.StopAsync(CancellationToken.None);
        await services.DisposeAsync();
    }

    private sealed class ReadSignal(SettableConfigView<TState> view) : IConfigView<TState>
    {
        private readonly TaskCompletionSource firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action? Changed
        {
            add => view.Changed += value;
            remove => view.Changed -= value;
        }

        public Task FirstRead => firstRead.Task;

        public TState? TryGet()
        {
            var state = view.TryGet();
            firstRead.TrySetResult();
            return state;
        }
    }
}
