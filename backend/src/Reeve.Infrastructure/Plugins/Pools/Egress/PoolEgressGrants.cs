using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal enum PoolEgressListener
{
    Loopback,
    Network,
}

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
    private readonly byte[] usernameBytes;
    private readonly byte[] passwordBytes;
    private int inside;
    private int dialing;
    private int closing;
    private int limitReported;
    private int dialLimitReported;

    public PoolEgressGrant(Guid subjectId, PoolEgressListener listener, PluginEgressGate gate, byte[] username, byte[] password, ILogger logger)
    {
        SubjectId = subjectId;
        Listener = listener;
        Gate = gate;
        usernameBytes = username;
        passwordBytes = password;
        this.logger = logger;
        Closed = closedSource.Token;
    }

    public Guid SubjectId { get; }

    public PoolEgressListener Listener { get; }

    public PluginEgressGate Gate { get; }

    public CancellationToken Closed { get; }

    internal bool Matches(PoolEgressListener listener, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password)
    {
        if (Volatile.Read(ref closing) != 0)
        {
            return false;
        }

        var usernameMatched = CryptographicOperations.FixedTimeEquals(username, usernameBytes);
        var passwordMatched = CryptographicOperations.FixedTimeEquals(password, passwordBytes);
        var listenerMatched = listener == Listener;
        return usernameMatched && passwordMatched && listenerMatched && Volatile.Read(ref closing) == 0;
    }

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
                if (Volatile.Read(ref closing) != 0)
                {
                    Interlocked.Decrement(ref inside);
                    return false;
                }

                return true;
            }
        }
    }

    public bool TryBeginDial()
    {
        if (Interlocked.Increment(ref dialing) <= PoolEgressLimits.MaxDialsPerInstance)
        {
            return true;
        }

        Interlocked.Decrement(ref dialing);
        return false;
    }

    public bool TryMarkDialLimitReported() => Interlocked.Exchange(ref dialLimitReported, 1) == 0;

    public void EndDial()
    {
        Interlocked.Decrement(ref dialing);
        Volatile.Write(ref dialLimitReported, 0);
    }

    public bool TryMarkLimitReported() => Interlocked.Exchange(ref limitReported, 1) == 0;

    public void Exit()
    {
        if (Interlocked.Decrement(ref inside) < 0)
        {
            Interlocked.Increment(ref inside);
            throw new InvalidOperationException("Exit without a matching enter.");
        }

        Volatile.Write(ref limitReported, 0);
    }

    internal void Close()
    {
        if (Interlocked.Exchange(ref closing, 1) == 0)
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            _ = CancelAsync();
        }
    }

    private async Task CancelAsync()
    {
        try
        {
            await closedSource.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException exception)
        {
            LogCancellationFailed(logger, exception, SubjectId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback on the closed egress grant of the binding subject {SubjectId:N} failed.")]
    private static partial void LogCancellationFailed(ILogger logger, Exception exception, Guid subjectId);
}

internal sealed class PoolEgressGrants(ILogger<PoolEgressGrants> logger) : IPooledBindingCleanup
{
    private const int PasswordBytesLength = 32;

    [SingleNodeState("The credentials of the pooled bindings this process supervises, keyed by binding. Another replica serves its own bindings, and a restarted process starts with none because every start of an instance and every open of a scope makes new ones.")]
    private readonly ConcurrentDictionary<PooledBinding, PoolEgressGrant> grants = new();

    internal int Count => grants.Count;

    public PoolEgressCredentials? Open(PooledBinding binding, PoolEgressListener listener)
    {
        var gate = binding.HostServices.TryGet<PluginEgressGate>();
        if (gate is null)
        {
            return null;
        }

        var username = binding.SubjectId.ToString("N");
        var password = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(PasswordBytesLength));
        var grant = new PoolEgressGrant(
            binding.SubjectId, listener, gate, Encoding.UTF8.GetBytes(username), Encoding.UTF8.GetBytes(password), logger);

        if (!grants.TryAdd(binding, grant))
        {
            throw new InvalidOperationException("The binding already has an egress grant.");
        }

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

    public PoolEgressGrant? Authenticate(PoolEgressListener listener, ReadOnlySpan<byte> username, ReadOnlySpan<byte> password)
    {
        foreach (var pair in grants)
        {
            if (pair.Value.Matches(listener, username, password))
            {
                return pair.Value;
            }
        }

        return null;
    }
}
