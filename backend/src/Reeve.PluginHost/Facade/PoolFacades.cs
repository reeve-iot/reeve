using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed partial class PoolFacades : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly IReadOnlySet<string> granted;
    private readonly Dictionary<Type, Registration> registrations = [];
    private readonly List<object> created = [];
    private readonly ILogger logger;
    private PoolTlsTrust? tlsTrust;
    private PoolTlsReports? tlsReports;
    private bool disposed;

    public PoolFacades(CreateInstanceRequest request, HostCalls calls, TimeProvider timeProvider, ILogger logger, ILogger? pluginLogger = null)
    {
        RequireProxySettings(request);
        granted = request.Facades.ToHashSet(StringComparer.Ordinal);
        this.logger = logger;
        var instanceId = request.InstanceId;
        var instanceLogger = pluginLogger ?? logger;
        PoolTlsTrust Trust() => tlsTrust ??= new PoolTlsTrust(instanceId, calls, instanceLogger);
        PoolTlsReports Reports() => tlsReports ??= new PoolTlsReports(instanceId, calls, timeProvider, instanceLogger);
        Add<IHostTlsTrust>(HostFacades.TlsTrust, Trust);
        if (request.Egress is { } egress)
        {
            Add<IHttpEgress>(
                HostFacades.HttpEgress,
                () => new PoolHttpEgress(instanceId, egress, calls, instanceLogger, Trust(), Reports(), timeProvider));
        }
    }

    internal static void RequireProxySettings(CreateInstanceRequest request)
    {
        if (request.Egress is null && request.Facades.Contains(HostFacades.HttpEgress))
        {
            throw new InvalidOperationException("The backend granted http.egress without proxy settings.");
        }
    }

    public T? TryGet<T>()
        where T : class
    {
        lock (gate)
        {
            if (!registrations.TryGetValue(typeof(T), out var registration) || !granted.Contains(registration.FacadeName))
            {
                return null;
            }

            if (registration.Stub is null)
            {
                if (disposed)
                {
                    return null;
                }

                registration.Stub = registration.Create();
                created.Add(registration.Stub);
            }

            return (T)registration.Stub;
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<object> stubs;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            stubs = created.ToList();
        }

        PoolTlsReports? reports;
        PoolTlsTrust? trust;
        lock (gate)
        {
            reports = tlsReports;
            trust = tlsTrust;
        }

        stubs.Reverse();
        foreach (var stub in stubs)
        {
            try
            {
                switch (stub)
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception exception)
            {
                LogStubDisposeFailed(logger, exception, stub.GetType().Name);
            }
        }

        if (reports is not null)
        {
            await DisposeQuietlyAsync(reports).ConfigureAwait(false);
        }

        trust?.Dispose();
    }

    private async ValueTask DisposeQuietlyAsync(PoolTlsReports reports)
    {
        try
        {
            await reports.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogStubDisposeFailed(logger, exception, nameof(PoolTlsReports));
        }
    }

    internal void Add<T>(string facadeName, Func<T> stub)
        where T : class =>
        registrations.Add(typeof(T), new Registration(facadeName, stub));

    [LoggerMessage(Level = LogLevel.Error, Message = "The facade stub {StubType} failed to dispose.")]
    private static partial void LogStubDisposeFailed(ILogger logger, Exception exception, string stubType);

    private sealed class Registration(string facadeName, Func<object> create)
    {
        public string FacadeName { get; } = facadeName;

        public object? Stub { get; set; }

        public object Create() => create();
    }
}
