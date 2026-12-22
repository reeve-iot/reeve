using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Alias("reeve.test.IBridgeProbeGrain")]
public interface IBridgeProbeGrain : IGrainWithStringKey
{
    [Alias("Probe")]
    Task<BridgeProbeAnswer> ProbeAsync();

    [Alias("HasReminder")]
    Task<bool> HasReminderAsync(string name);

    [Alias("RegisterReminder")]
    Task RegisterReminderAsync(string name, TimeSpan period);

    [Alias("StartTimer")]
    Task StartTimerAsync(string name, TimeSpan period);
}

[GenerateSerializer, Immutable, Alias("reeve.test.BridgeProbeAnswer")]
public sealed record BridgeProbeAnswer(
    [property: Id(0)] string Silo,
    [property: Id(1)] string MainHost,
    [property: Id(2)] string ScopedHost,
    [property: Id(3)] Guid Scope);

internal sealed class BridgeProbeGrain(
    ILocalSiloDetails silo,
    MainHostName main,
    IApplicationScopes scopes,
    ProbeRecorder recorder) : Grain, IBridgeProbeGrain, IRemindable
{
    public async Task<BridgeProbeAnswer> ProbeAsync()
    {
        await using var scope = scopes.Open();
        var scoped = scope.ServiceProvider.GetRequiredService<ScopedProbe>();
        return new BridgeProbeAnswer(silo.Name, main.Value, scoped.Host, scoped.Scope);
    }

    public async Task<bool> HasReminderAsync(string name) =>
        (await this.GetReminders()).Any(reminder => reminder.ReminderName == name);

    public async Task RegisterReminderAsync(string name, TimeSpan period) =>
        await this.RegisterOrUpdateReminder(name, period, period);

    public Task StartTimerAsync(string name, TimeSpan period)
    {
        this.RegisterGrainTimer(
            () =>
            {
                recorder.Fired(name, silo.Name);
                return Task.CompletedTask;
            },
            new GrainTimerCreationOptions(period, period));
        return Task.CompletedTask;
    }

    public Task ReceiveReminder(string reminderName, TickStatus status)
    {
        recorder.Fired(reminderName, silo.Name);
        return Task.CompletedTask;
    }
}

public sealed record MainHostName(string Value);

public sealed record ScopedProbe(string Host, Guid Scope);

public sealed class ProbeRecorder
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> fired = new(StringComparer.Ordinal);

    public Task<string> FiredOn(string name) => Signal(name).Task;

    public void Fired(string name, string silo) => Signal(name).TrySetResult(silo);

    private TaskCompletionSource<string> Signal(string name) =>
        fired.GetOrAdd(name, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
}

public static class BridgeProbeServices
{
    public static Action<IServiceCollection> For(ProbeRecorder recorder) =>
        services =>
        {
            services.AddSingleton(provider => new MainHostName(provider.GetRequiredService<BackendSiloName>().Format()));
            services.AddSingleton(recorder);
            services.AddScoped(provider => new ScopedProbe(provider.GetRequiredService<BackendSiloName>().Format(), Guid.NewGuid()));
            services.AddBackendSiloService<MainHostName>();
            services.AddBackendSiloService<ProbeRecorder>();
        };
}
