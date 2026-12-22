using Reeve.Api;
using Reeve.Api.ClusterHost;
using Reeve.Api.Configuration;
using Reeve.Api.Diagnostics;
using Reeve.Api.Hubs;
using Reeve.Api.Logging;
using Reeve.Api.Registration;
using Reeve.Api.Registration.Boot;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Workloads.DependencyInjection;

StartFailure.EndsProcessOnFault();

const string migrateOnlyFlag = "--migrate-only";
var migrateOnly = args.Contains(migrateOnlyFlag);
var sweepReport = args.Contains(CompilationSweepCommand.Flag) ? CompilationSweepCommand.ClaimStandardOutput() : null;
var skipOutput = ClusterSkipCommand.IsRequested(args) ? CompilationSweepCommand.ClaimStandardOutput() : null;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(builder.Configuration.AddManagedDirectory());
var managedSecrets = builder.Configuration.AddSecretFiles();
builder.Services.AddSingleton(managedSecrets);

builder.Configuration.AddJsonFile("appsettings.override.json", optional: true, reloadOnChange: false);

ThreadPoolFloorOptions.Apply(
    builder.Configuration.GetSection(ThreadPoolFloorOptions.SectionName).Get<ThreadPoolFloorOptions>() ?? new ThreadPoolFloorOptions());

var knownSecrets = new KnownSecretRegistry(
    builder.Configuration.GetSection("Observability:KnownSecrets").Get<KnownSecretRegistryOptions>() ?? new KnownSecretRegistryOptions());
foreach (var bootSecret in managedSecrets.Values) knownSecrets.RegisterPermanent(bootSecret);
using var configuredSecretsRegistration = Reeve.Api.Configuration.ConfiguredSecretRegistration.Track(builder.Configuration, knownSecrets);
builder.Services.AddSingleton(knownSecrets);
builder.Services.AddSingleton<Reeve.Application.Abstractions.IKnownSecretRegistry>(knownSecrets);

builder.Services.AddSingleton<IRecoveryReplicaIdentity>(
    new RecoveryReplicaIdentity(ReplicaIdResolver.Require(builder.Configuration)));

var startupLogBuffer = new StartupLogBuffer(capacity: 200);
builder.Services.AddSingleton(startupLogBuffer);

var diagnosticsBufferEnabled = !builder.Environment.IsProduction();
var diagMaxLines = builder.Configuration.GetValue<int?>("Diagnostics:LogBuffer:MaxLines")
    ?? DiagnosticsLogBuffer.DefaultMaxLines;
var diagMaxBytes = builder.Configuration.GetValue<long?>("Diagnostics:LogBuffer:MaxBytes")
    ?? DiagnosticsLogBuffer.DefaultMaxBytes;
var diagnosticsLogBuffer = new DiagnosticsLogBuffer(diagMaxLines, diagMaxBytes);
builder.Services.AddSingleton(diagnosticsLogBuffer);

var primaryConnectionString = builder.Configuration.GetConnectionString("PrimaryDatabase");
var postgresWait = PostgresStartupWait.ReadWait(builder.Configuration);
if (!string.IsNullOrWhiteSpace(primaryConnectionString) && skipOutput is null && sweepReport is null)
{
    await PostgresStartupWait.WaitAsync(primaryConnectionString, postgresWait, Console.Error, TimeProvider.System);
}

builder.AddReeveLogging(startupLogBuffer, diagnosticsBufferEnabled ? diagnosticsLogBuffer : null, knownSecrets);
var prometheusEnabled = builder.Services.AddReeveTelemetry(builder.Configuration, knownSecrets);

builder.Services.AddReeveApi(builder.Configuration);
builder.Services.AddReeveRealtime(builder.Configuration);
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment, migrateOnly);
E2ESurface.AddWhenDeclared(builder.Services, builder.Environment, AppContext.BaseDirectory);
builder.Services.AddOrleansStore();
builder.Services.AddPoolClusterStore();

builder.Services.AddReeveClusterHost(builder.Configuration, migrateOnly);
builder.Services.AddBackendSilo(builder.Configuration);
builder.Services.AddHubCredentialTracking();
builder.Services.AddScoped<Reeve.Api.Controllers.ISystemStatusWorkloadVolumeStatusReader,
    Reeve.Api.Controllers.SystemStatusWorkloadVolumeStatusReader>();
builder.Services.AddSingleton(sp => new Reeve.Api.Controllers.SystemStatusWorkloadVolumes(
    sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
    sp.GetRequiredService<ILogger<Reeve.Api.Controllers.SystemStatusWorkloadVolumes>>()));

builder.Services.AddSingleton<DiscoveryHealthCheck>();
builder.Services.AddReeveRealtimeNotifiers();
builder.Services.Configure<SecurityHeadersOptions>(builder.Configuration.GetSection(SecurityHeadersOptions.SectionName));

var allowedOrigins = builder.Services.AddReeveCors(builder.Configuration);
builder.Services.AddReeveHealth(builder.Configuration);

var app = builder.Build();

if (migrateOnly)
{
    await DatabaseBoot.PrepareAsync(app);
    Environment.Exit(0);
}

if (ClusterSkipCommand.IsRequested(args))
{
    var skipScope = app.Services.CreateScope();
    using var skipTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Environment.Exit(await ClusterSkipCommand.RunAsync(
        args,
        () => skipScope.ServiceProvider.GetRequiredService<IChangeSkip>(),
        () => skipScope.ServiceProvider.GetRequiredService<IClusterStatus>(),
        skipOutput!,
        Console.Error,
        skipTimeout.Token));
}

if (sweepReport is not null)
{
    Environment.Exit(await CompilationSweepCommand.RunAsync(app, host => DatabaseBoot.PrepareAsync(host, installsStore: false), sweepReport));
}

await StartupOptionsValidation.ValidateThenAsync(app.Services, () => DatabaseBoot.PrepareAsync(app));

app.UseReevePipeline(allowedOrigins);

_ = app.Services.GetRequiredService<PluginRegistry>();
await app.Services.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPartsBoot>()
    .RegisterBootAsync(CancellationToken.None);

app.MapReeveEndpoints(prometheusEnabled);

await Reeve.Infrastructure.Plugins.Pools.UnplacedNativeTypesReport.LogAtBootAsync(app.Services);

await Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderBootCheck.EnforceAsync(app.Services);

await app.Services.RunReeveWorkloadsAsync(runMigrations: false);

await HostRun.RunAsync(app, Console.Error);

public partial class Program
{
    protected Program()
    {
    }
}
