using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Makaretu.Dns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Discovery.Mdns;

public sealed partial class MdnsDiscoveryProvider : IDiscoveryProvider
{
    private const string Domain = ".local";
    internal static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(10);
    private readonly MdnsDiscoveryOptions options;
    private readonly PluginRegistry plugins;
    private readonly ILogger<MdnsDiscoveryProvider> logger;
    private readonly TimeProvider timeProvider;
    private readonly Func<IMdnsScanTransport> transportFactory;

    public MdnsDiscoveryProvider(
        IOptions<DiscoveryOptions> options, PluginRegistry plugins, ILogger<MdnsDiscoveryProvider> logger, TimeProvider? timeProvider = null)
        : this(options, plugins, logger, timeProvider ?? TimeProvider.System, static () => new MulticastScanTransport())
    {
    }

    internal MdnsDiscoveryProvider(
        IOptions<DiscoveryOptions> options,
        PluginRegistry plugins,
        ILogger<MdnsDiscoveryProvider> logger,
        TimeProvider timeProvider,
        Func<IMdnsScanTransport> transportFactory)
    {
        this.options = options.Value.Mdns;
        this.plugins = plugins;
        this.logger = logger;
        this.timeProvider = timeProvider;
        this.transportFactory = transportFactory;
    }

    public string ProviderType => "mdns";

    public async Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct)
    {
        var discovered = new ConcurrentDictionary<string, MdnsServiceInfo>(StringComparer.OrdinalIgnoreCase);

        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scanTask = Task.Run(() => RunScanAsync(discovered, budgetCts.Token), budgetCts.Token);
        try
        {
            await scanTask.WaitAsync(ScanBudget, timeProvider, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogScanBudgetElapsed(logger, ScanBudget.TotalSeconds, discovered.Count);
        }
        finally
        {
            await budgetCts.CancelAsync().ConfigureAwait(false);
        }

        return discovered.Values
            .Select(info => BuildCandidate(info))
            .ToList()
            .AsReadOnly();
    }

    private async Task RunScanAsync(ConcurrentDictionary<string, MdnsServiceInfo> discovered, CancellationToken ct)
    {
        using var mdns = transportFactory();

        mdns.AnswerReceived += message => ProcessAnswer(message, discovered);

        try
        {
            mdns.Start();

            foreach (var serviceType in ServiceTypes())
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    mdns.QueryServiceInstances(serviceType);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "mDNS query for service type '{ServiceType}' failed.", serviceType);
                }
            }

            await Task.Delay(ScanBudget, timeProvider, ct).ConfigureAwait(false);
        }
        finally
        {
            try { mdns.Stop(); } catch { }
        }
    }

    private IEnumerable<string> ServiceTypes()
    {
        if (options.ServiceTypes.Length == 0)
        {
            return [];
        }

        return options.ServiceTypes
            .Concat(plugins.MatcherIndex.ServiceTypesOf(ProviderType))
            .Select(serviceType => serviceType.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) ? serviceType[..^Domain.Length] : serviceType)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static void ProcessAnswer(Message message, ConcurrentDictionary<string, MdnsServiceInfo> discovered)
    {
        foreach (var record in message.Answers.Concat(message.AdditionalRecords))
        {
            if (record is SRVRecord srv)
            {
                var key = srv.Name.ToString();
                discovered.AddOrUpdate(key,
                    addKey => new MdnsServiceInfo { InstanceName = addKey, Host = srv.Target.ToString(), Port = srv.Port },
                    (_, existing) =>
                    {
                        existing.Host = srv.Target.ToString();
                        existing.Port = srv.Port;
                        return existing;
                    });
            }
            else if (record is ARecord a)
            {
                foreach (var info in discovered.Values.Where(i => string.Equals(i.Host, record.Name.ToString(), StringComparison.OrdinalIgnoreCase)))
                {
                    info.Addresses.TryAdd(a.Address.ToString(), true);
                }
            }
            else if (record is AAAARecord aaaa)
            {
                foreach (var info in discovered.Values.Where(i => string.Equals(i.Host, record.Name.ToString(), StringComparison.OrdinalIgnoreCase)))
                {
                    info.Addresses.TryAdd(aaaa.Address.ToString(), true);
                }
            }
            else if (record is PTRRecord ptr)
            {
                var instanceFqn = ptr.DomainName.ToString();
                discovered.TryAdd(instanceFqn, new MdnsServiceInfo { InstanceName = instanceFqn });
            }
        }
    }

    internal static DiscoveredCandidate BuildCandidate(MdnsServiceInfo info)
    {
        var metadata = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(info.Host))
        {
            metadata["host"] = info.Host;
        }
        if (info.Port > 0)
        {
            metadata["port"] = (object?)info.Port;
        }
        if (!info.Addresses.IsEmpty)
        {
            metadata["addresses"] = info.Addresses.Keys.Order(StringComparer.Ordinal).ToArray();
        }
        if (info.Addresses.Keys.Where(address => !address.Contains(':', StringComparison.Ordinal)).Min(StringComparer.Ordinal) is { } address)
        {
            metadata["address"] = address;
        }

        var parts = info.InstanceName.Split('.');
        var displayName = parts.Length > 0 ? parts[0] : info.InstanceName;
        metadata["instanceName"] = displayName;
        metadata["serviceType"] = DeriveServiceType(info.InstanceName);

        return new DiscoveredCandidate(
            Type: "mdns",
            Identifier: info.InstanceName,
            SuggestedPluginTypeId: null,
            Metadata: metadata);
    }

    private static string DeriveServiceType(string instanceFqn)
    {
        var dot = instanceFqn.IndexOf('.', StringComparison.Ordinal);
        return dot >= 0 ? instanceFqn[(dot + 1)..] : instanceFqn;
    }

    internal interface IMdnsScanTransport : IDisposable
    {
        event Action<Message>? AnswerReceived;

        void Start();

        void QueryServiceInstances(string serviceType);

        void Stop();
    }

    private sealed class MulticastScanTransport : IMdnsScanTransport
    {
        private readonly MulticastService mdns = new();
        private readonly ServiceDiscovery sd;

        public MulticastScanTransport()
        {
            sd = new ServiceDiscovery(mdns);
            mdns.AnswerReceived += (_, args) => AnswerReceived?.Invoke(args.Message);
        }

        public event Action<Message>? AnswerReceived;

        public void Start() => mdns.Start();

        public void QueryServiceInstances(string serviceType) => sd.QueryServiceInstances(serviceType);

        public void Stop() => mdns.Stop();

        public void Dispose()
        {
            sd.Dispose();
            mdns.Dispose();
        }
    }

    internal sealed class MdnsServiceInfo
    {
        public string InstanceName { get; set; } = string.Empty;
        public string? Host { get; set; }
        public int Port { get; set; }
        public ConcurrentDictionary<string, bool> Addresses { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "mDNS scan budget of {Budget}s elapsed; returning partial results ({Count} discovered).")]
    private static partial void LogScanBudgetElapsed(ILogger logger, double budget, int count);
}
