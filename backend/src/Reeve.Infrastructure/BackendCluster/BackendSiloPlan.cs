using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Orleans.Hosting;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed record BackendSiloPlan(
    string SiloName,
    IPAddress Address,
    int SiloPort,
    string ConnectionString,
    X509Certificate2 Certificate,
    X509Certificate2 Ca,
    IServiceProvider Main,
    IReadOnlyCollection<Type> Forwarded,
    ILoggerFactory Loggers,
    IReadOnlyCollection<Assembly> GrainAssemblies,
    Action<ISiloBuilder>? Extend = null);
