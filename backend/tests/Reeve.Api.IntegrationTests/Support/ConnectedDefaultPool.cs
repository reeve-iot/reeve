using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

internal sealed class ConnectedDefaultPool : IAsyncDisposable
{
    private static readonly TimeSpan Admission = TimeSpan.FromSeconds(60);

    private readonly WebApplicationFactory<Program> backend;
    private readonly PoolReplicaBridge bridge;
    private readonly ConnectedPoolProcess process;

    private ConnectedDefaultPool(WebApplicationFactory<Program> backend, PoolReplicaBridge bridge, ConnectedPoolProcess process)
    {
        this.backend = backend;
        this.bridge = bridge;
        this.process = process;
    }

    public static async Task<ConnectedDefaultPool> StartAsync(WebApplicationFactory<Program> backend) =>
        await StartAsync(backend, await SetTokenAsync(backend));

    public static async Task<GeneratedPoolToken> SetTokenAsync(WebApplicationFactory<Program> backend)
    {
        var token = PoolTokens.Generate();
        using var scope = backend.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.PluginPools.SingleAsync(pool => pool.Id == PoolSeeding.DefaultPoolId);
        row.ReplaceTokenHash(token.Hash);
        await db.SaveChangesAsync();
        return token;
    }

    public static async Task<ConnectedDefaultPool> StartAsync(WebApplicationFactory<Program> backend, GeneratedPoolToken token)
    {
        var bridge = await PoolReplicaBridge.StartAsync(backend.Server);
        var process = ConnectedPoolProcess.Start(new Dictionary<string, string>
        {
            [ConnectedPoolProcess.PoolIdVariable] = PoolSeeding.DefaultPoolId,
            [ConnectedPoolProcess.UrlVariable] = bridge.Address.ToString(),
            [ConnectedPoolProcess.TokenVariable] = token.Raw,
        });
        var connected = new ConnectedDefaultPool(backend, bridge, process);
        try
        {
            await process.WaitForErrorAsync("accepted the handshake", bound: Admission);
            await backend.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(PoolSeeding.DefaultPoolId, CancellationToken.None).WaitAsync(Admission);
            return connected;
        }
        catch
        {
            await connected.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await EndSessionAsync();
        await process.DisposeAsync();
        await bridge.DisposeAsync();
    }

    private async Task EndSessionAsync()
    {
        var replica = backend.Services.GetRequiredService<IPoolReplicas>().TryGetLocal(PoolSeeding.DefaultPoolId);
        if (replica is null)
        {
            return;
        }

        var graceEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => graceEnded.TrySetResult());
        await backend.Services.GetRequiredService<IExternalPoolSessions>().CloseAsync(PoolSeeding.DefaultPoolId, "the test ended");
        await graceEnded.Task.WaitAsync(Admission);
    }
}
