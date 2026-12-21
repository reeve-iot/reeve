using Microsoft.Extensions.Options;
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
using Reeve.Infrastructure.Cluster.HostWindow;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Workloads.DependencyInjection;

var cliSafeMode = args.Contains("--safe-mode", StringComparer.OrdinalIgnoreCase);
var failBootForTesting = args.Contains("--fail-boot", StringComparer.OrdinalIgnoreCase);
var hangStartupForTesting = args.Contains("--hang-startup", StringComparer.OrdinalIgnoreCase);
var rollFromIndex = Array.FindIndex(args, argument => string.Equals(argument, "--roll-from-for-testing", StringComparison.OrdinalIgnoreCase));
if (rollFromIndex >= 0 && (rollFromIndex + 1 >= args.Length || args[rollFromIndex + 1].StartsWith("--", StringComparison.Ordinal)))
{
    throw new ArgumentException("--roll-from-for-testing needs an X.Y.Z value.");
}

var rollFromForTesting = rollFromIndex >= 0 ? args[rollFromIndex + 1] : null;
const string migrateOnlyFlag = "--migrate-only";
var joinsCluster = !args.Contains(migrateOnlyFlag) && !args.Contains(CompilationSweepCommand.Flag);
var sweepReport = args.Contains(CompilationSweepCommand.Flag) ? CompilationSweepCommand.ClaimStandardOutput() : null;
var clusterCommandOutput = ClusterSkipCommand.IsRequested(args) || ClusterFloorCommand.IsRequested(args)
    ? CompilationSweepCommand.ClaimStandardOutput()
    : null;

var builder = WebApplication.CreateBuilder(args);
var managedDirectory = ManagedBootRefusal.Guard(
    () => builder.Configuration.AddManagedDirectory(),
    Console.Error,
    ManagedBootRefusal.ExitsProcess(watchdogEnabled: false),
    Environment.Exit)!;
builder.Services.AddSingleton(managedDirectory);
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
    new RecoveryReplicaIdentity(SafeModeBootstrap.ResolveReplicaId(builder.Configuration)));

var bootstrapOptions = builder.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>()
    ?? new BootstrapOptions();

var startupLogBuffer = new StartupLogBuffer(capacity: 200);
builder.Services.AddSingleton(startupLogBuffer);

var diagnosticsBufferEnabled = !builder.Environment.IsProduction();
var diagMaxLines = builder.Configuration.GetValue<int?>("Diagnostics:LogBuffer:MaxLines")
    ?? DiagnosticsLogBuffer.DefaultMaxLines;
var diagMaxBytes = builder.Configuration.GetValue<long?>("Diagnostics:LogBuffer:MaxBytes")
    ?? DiagnosticsLogBuffer.DefaultMaxBytes;
var diagnosticsLogBuffer = new DiagnosticsLogBuffer(diagMaxLines, diagMaxBytes);
builder.Services.AddSingleton(diagnosticsLogBuffer);
builder.Services.AddHostedService<ReplicaLogsRelayHandler>();

var primaryConnectionString = builder.Configuration.GetConnectionString("PrimaryDatabase");
var postgresWait = PostgresStartupWait.ReadWait(builder.Configuration);
if (!string.IsNullOrWhiteSpace(primaryConnectionString) && clusterCommandOutput is null && sweepReport is null)
{
    try
    {
        await PostgresStartupWait.WaitAsync(primaryConnectionString, postgresWait, Console.Error, TimeProvider.System);
    }
    catch (PostgresStartupWaitExpiredException ex)
    {
        Console.Error.WriteLine($"[safe-mode] Boot failed, not counted toward safe mode: {ex.Message}");
        if (!bootstrapOptions.WatchdogEnabled)
        {
            throw;
        }
        Environment.Exit(75);
    }
}

var bootStateAtStartup = await SafeModeBootstrap.ReadBootStateAtStartupAsync(builder.Configuration);
var autoEngageSafeMode = bootStateAtStartup.ConsecutiveFailures >= bootstrapOptions.AutoEngageThreshold;
var safeModeReason = cliSafeMode
    ? "Engaged via --safe-mode CLI flag."
    : autoEngageSafeMode
        ? $"Auto-engaged after {bootStateAtStartup.ConsecutiveFailures} consecutive boot failures."
        : null;
var safeModeState = new SafeModeState(
    cliSafeMode || autoEngageSafeMode, safeModeReason, autoEngaged: !cliSafeMode && autoEngageSafeMode);
builder.Services.AddSingleton<ISafeModeState>(safeModeState);

if (safeModeState.IsActive)
{
    Console.Error.WriteLine($"[safe-mode] Engaged. {safeModeState.Reason}");
}

builder.AddReeveLogging(startupLogBuffer, diagnosticsBufferEnabled ? diagnosticsLogBuffer : null, knownSecrets);
var prometheusEnabled = builder.Services.AddReeveTelemetry(builder.Configuration, knownSecrets);

builder.Services.AddReeveApi(builder.Configuration);
builder.Services.AddReeveRealtime(builder.Configuration);
ManagedBootRefusal.Guard(
    () => builder.Services.AddInfrastructure(builder.Configuration, builder.Environment, args.Contains(migrateOnlyFlag)),
    Console.Error,
    ManagedBootRefusal.ExitsProcess(bootstrapOptions.WatchdogEnabled),
    Environment.Exit);
E2ESurface.AddWhenDeclared(builder.Services, builder.Environment, AppContext.BaseDirectory);
builder.Services.AddOrleansStore();
builder.Services.AddPoolClusterStore();

var startupWatchdog = new StartupWatchdog(TimeProvider.System);
builder.Services.AddSingleton(startupWatchdog);
if (rollFromForTesting is not null)
{
    builder.Services.AddSingleton(sp => new HostWindowIdentity(
        sp.GetRequiredService<Reeve.Application.Versioning.IAppVersionProvider>().InformationalVersion, rollFromForTesting, joinsCluster));
}

builder.Services.AddReeveClusterHost(builder.Configuration, startupWatchdog, args.Contains(migrateOnlyFlag), joinsCluster);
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

builder.Services.AddSingleton<IHostedService>(sp => ActivatorUtilities.CreateInstance<BootStreakReset>(
    sp, bootStateAtStartup.ConsecutiveFailures));
var app = builder.Build();

BootstrapOptions ReadBootstrapOptions() => app.Configuration.GetSection(BootstrapOptions.SectionName).Get<BootstrapOptions>() ?? bootstrapOptions;

if (args.Contains(migrateOnlyFlag))
{
    try
    {
        await DatabaseBoot.InitializeDatabasesAsync(app);
    }
    catch (HostWindowRefusedException ex)
    {
        await DatabaseBoot.RefuseBootAsync(ex, app.Configuration, ReadBootstrapOptions(), record: false);
        throw;
    }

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
        clusterCommandOutput!,
        Console.Error,
        skipTimeout.Token));
}

if (ClusterFloorCommand.IsRequested(args))
{
    var floorScope = app.Services.CreateScope();
    using var floorTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Environment.Exit(await ClusterFloorCommand.RunAsync(
        args,
        () => floorScope.ServiceProvider.GetRequiredService<IClusterFloorCommand>(),
        () => floorScope.ServiceProvider.GetRequiredService<IClusterStatus>(),
        clusterCommandOutput!,
        Console.Error,
        floorTimeout.Token));
}

if (sweepReport is not null)
{
    try
    {
        Environment.Exit(await CompilationSweepCommand.RunAsync(app, host => DatabaseBoot.InitializeDatabasesAsync(host, OrleansStoreMode.Skip), sweepReport));
    }
    catch (HostWindowRefusedException ex)
    {
        await DatabaseBoot.RefuseBootAsync(ex, app.Configuration, ReadBootstrapOptions(), record: false);
        throw;
    }
}

try
{
    await DatabaseBoot.StartAsync(app);
}
catch (HostWindowRefusedException ex)
{
    await DatabaseBoot.RefuseBootAsync(ex, app.Configuration, ReadBootstrapOptions(), record: true);
}
catch (Exception ex)
{
    await DatabaseBoot.FailBootAsync(ex, app.Configuration, ReadBootstrapOptions());
}

app.UseReevePipeline(allowedOrigins);

try
{
    _ = app.Services.GetRequiredService<PluginRegistry>();
    await app.Services.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPartsBoot>()
        .RegisterBootAsync(CancellationToken.None);
}
catch (Exception ex)
{
    await DatabaseBoot.FailBootAsync(ex, app.Configuration, ReadBootstrapOptions());
    throw;
}

app.MapReeveEndpoints(prometheusEnabled);

var capturedConfig = app.Configuration;
var capturedBootstrapOptions = ReadBootstrapOptions();
WatchdogBoot.Start(app.Lifetime, capturedConfig, startupWatchdog, capturedBootstrapOptions);

Exception? postStartFault;
try
{
    if (failBootForTesting)
    {
        throw new InvalidOperationException("--fail-boot was specified on the command line.");
    }
    if (hangStartupForTesting)
    {
        await Task.Delay(TimeSpan.FromSeconds(120));
    }

    if (!app.Services.GetRequiredService<IOptions<DatabaseStartupOptions>>().Value.RunMigrationsOnStartup)
    {
        using var keyScope = app.Services.CreateScope();
        await keyScope.ServiceProvider.GetRequiredService<DataProtectionKeyBootstrapper>().EnsureActiveKeyAsync();
    }

    await Reeve.Infrastructure.Plugins.Pools.UnplacedNativeTypesReport.LogAtBootAsync(app.Services);

    await Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderBootCheck.EnforceAsync(app.Services);

    await app.Services.RunReeveWorkloadsAsync(runMigrations: false);

    postStartFault = await HostRun.RunAsync(app);
}
catch (Exception ex)
{
    await DatabaseBoot.FailBootAsync(ex, capturedConfig, capturedBootstrapOptions);
    throw;
}

if (postStartFault is not null)
{
    Console.Error.WriteLine(
        $"[safe-mode] Post-ApplicationStarted exception (treated as shutdown error, not boot failure): {postStartFault.GetType().Name}: {postStartFault.Message}");
    if (capturedBootstrapOptions.WatchdogEnabled)
    {
        Environment.Exit(0);
    }
}

public partial class Program
{
    protected Program()
    {
    }
}
