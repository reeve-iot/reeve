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
    Task RegisterReminderAsync(string name);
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

    public async Task RegisterReminderAsync(string name) =>
        await this.RegisterOrUpdateReminder(name, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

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

    public Task<string> FiredOn(string reminder) => Signal(reminder).Task;

    public void Fired(string reminder, string silo) => Signal(reminder).TrySetResult(silo);

    private TaskCompletionSource<string> Signal(string reminder) =>
        fired.GetOrAdd(reminder, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
}

public static class BridgeProbeServices
{
    public static Action<IServiceCollection, string> For(ProbeRecorder recorder) =>
        (services, siloName) =>
        {
            services.AddSingleton(new MainHostName(siloName));
            services.AddSingleton(recorder);
            services.AddScoped(_ => new ScopedProbe(siloName, Guid.NewGuid()));
            services.AddBackendSiloService<MainHostName>();
            services.AddBackendSiloService<ProbeRecorder>();
        };
}
