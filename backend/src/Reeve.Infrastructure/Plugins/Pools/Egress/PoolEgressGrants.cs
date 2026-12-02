using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed record PoolEgressCredentials(string Username, string Password)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Username = ").Append(Username).Append(", Password = ***");
        return true;
    }
}

internal sealed partial class PoolEgressGrant
{
    private readonly CancellationTokenSource closedSource = new();
    private readonly ILogger logger;
    private int inside;
    private int closing;

    public PoolEgressGrant(Guid instanceId, PluginEgressGate gate, byte[] username, byte[] password, ILogger logger)
    {
        InstanceId = instanceId;
        Gate = gate;
        UsernameBytes = username;
        PasswordBytes = password;
        this.logger = logger;
        Closed = closedSource.Token;
    }

    public Guid InstanceId { get; }

    public PluginEgressGate Gate { get; }

    public CancellationToken Closed { get; }

    internal byte[] UsernameBytes { get; }

    internal byte[] PasswordBytes { get; }

    public bool TryEnter()
    {
        while (true)
        {
            var current = Volatile.Read(ref inside);
            if (Volatile.Read(ref closing) != 0 || current >= PoolEgressLimits.MaxConnectionsPerInstance)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref inside, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void Exit()
    {
        while (true)
        {
            var current = Volatile.Read(ref inside);
            if (current == 0 || Interlocked.CompareExchange(ref inside, current - 1, current) == current)
            {
                return;
            }
        }
    }

    internal void Close()
    {
        if (Interlocked.Exchange(ref closing, 1) == 0)
        {
            _ = CancelAsync();
        }
    }

    private async Task CancelAsync()
    {
        try
        {
            await Task.Run(closedSource.CancelAsync).ConfigureAwait(false);
        }
        catch (AggregateException exception)
        {
            LogCancellationFailed(logger, exception, InstanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback on the closed egress grant of plugin instance {InstanceId} failed.")]
    private static partial void LogCancellationFailed(ILogger logger, Exception exception, Guid instanceId);
}

internal sealed class PoolEgressGrants(ILogger<PoolEgressGrants> logger) : IPooledInstanceCleanup
{
    private const int PasswordBytesLength = 32;

    [SingleNodeState("The credentials of the pooled instances this process supervises, keyed by their binding. Another replica serves its own instances, and a restarted process starts with none because every start of an instance makes new ones.")]
    private readonly ConcurrentDictionary<PooledBinding, PoolEgressGrant> grants = new();

    public PoolEgressCredentials? Open(PooledBinding binding)
    {
        var gate = binding.HostServices.TryGet<PluginEgressGate>();
        if (gate is null)
        {
            return null;
        }

        var username = binding.InstanceId.ToString("N");
        var password = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(PasswordBytesLength));
        var grant = new PoolEgressGrant(
            binding.InstanceId, gate, Encoding.UTF8.GetBytes(username), Encoding.UTF8.GetBytes(password), logger);

        grants.TryRemove(binding, out var replaced);
        grants[binding] = grant;
        replaced?.Close();
        return new PoolEgressCredentials(username, password);
    }

    public void Close(PooledBinding binding)
    {
        if (grants.TryRemove(binding, out var grant))
        {
            grant.Close();
        }
    }

    public void Unbound(PooledBinding binding) => Close(binding);

    public PoolEgressGrant? Authenticate(ReadOnlySpan<byte> username, ReadOnlySpan<byte> password)
    {
        foreach (var grant in grants.Values)
        {
            if (username.SequenceEqual(grant.UsernameBytes)
                && CryptographicOperations.FixedTimeEquals(password, grant.PasswordBytes))
            {
                return grant;
            }
        }

        return null;
    }
}
