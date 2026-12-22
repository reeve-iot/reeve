using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginPackaging.Declarations;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using StackExchange.Redis;
using Reeve.Api.Http;

namespace Reeve.Api.E2E;

[ApiController]
[Route("api/test")]
[NoResponseCompression]
public sealed class TestController : ControllerBase
{
    private const string RequestBodyIsRequiredMessage = "Request body is required.";
    private const string DefaultPoolId = "default";

    private readonly E2ETestClock _clock;
    private readonly ReeveDbContext _dbContext;
    private readonly ReeveDatabaseInitializer _initializer;
    private readonly IPluginInstanceManager _pluginInstanceManager;
    private readonly ILogger<TestController> _logger;
    private readonly IConnectionMultiplexer _redis;
    private readonly IMemoryCache _cache;
    private readonly WorkloadsStoreOptions _workloadsStore;
    private readonly WorkloadsDbContext _workloads;
    private readonly Reeve.Infrastructure.Plugins.DeviceIngestViewCache _ingestViews;
    private readonly Reeve.Cluster.IChangeLog _changeLog;
    private readonly Reeve.Cluster.IChangeAck _changeAck;
    private readonly IPluginInstanceOutageDrain _outageDrain;
    private readonly Reeve.Infrastructure.Workloads.HostSettings.IWorkloadSettingsRefresh _workloadSettingsRefresh;
    private readonly Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsChanges _workloadSettingsChanges;

    public TestController(
        E2ETestClock clock,
        ReeveDbContext dbContext,
        ReeveDatabaseInitializer initializer,
        IPluginInstanceManager pluginInstanceManager,
        ILogger<TestController> logger,
        IConnectionMultiplexer redis,
        IMemoryCache cache,
        WorkloadsStoreOptions workloadsStore,
        WorkloadsDbContext workloads,
        Reeve.Infrastructure.Plugins.DeviceIngestViewCache ingestViews,
        Reeve.Cluster.IChangeLog changeLog,
        Reeve.Cluster.IChangeAck changeAck,
        IPluginInstanceOutageDrain outageDrain,
        Reeve.Infrastructure.Workloads.HostSettings.IWorkloadSettingsRefresh workloadSettingsRefresh,
        Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsChanges workloadSettingsChanges)
    {
        _workloadSettingsRefresh = workloadSettingsRefresh;
        _workloadSettingsChanges = workloadSettingsChanges;
        _clock = clock;
        _dbContext = dbContext;
        _initializer = initializer;
        _pluginInstanceManager = pluginInstanceManager;
        _logger = logger;
        _redis = redis;
        _cache = cache;
        _workloadsStore = workloadsStore;
        _workloads = workloads;
        _ingestViews = ingestViews;
        _changeLog = changeLog;
        _changeAck = changeAck;
        _outageDrain = outageDrain;
    }

    [HttpPost("clock")]
    public IActionResult SetClock([FromBody] SetClockRequest request)
    {
        _clock.SetNow(request.NowUtc);
        return Ok();
    }

    [HttpPost("clock/reset")]
    public IActionResult ResetClock()
    {
        _clock.Reset();
        return Ok();
    }

    [HttpPost("time/advance")]
    [ProducesResponseType<TimeAdvancedResponse>(StatusCodes.Status200OK)]
    public IActionResult AdvanceTime([FromQuery] int? seconds, [FromBody] AdvanceTimeRequest? request)
    {
        var amount = seconds ?? request?.Seconds ?? 0;
        if (amount < 0)
            return BadRequest("seconds must be non-negative.");

        _clock.AdvanceTime(TimeSpan.FromSeconds(amount));
        return Ok(new TimeAdvancedResponse(_clock.UtcNow));
    }

    [HttpPost("reset")]
    public async Task<IActionResult> ResetDatabase([FromQuery] string? scope, CancellationToken cancellationToken)
    {
        var preserveSubstrate = !string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);

        var running = await _dbContext.PluginInstances
            .Where(instance => instance.IsEnabled && instance.PluginTypeId != SeedIds.SystemPluginTypeId)
            .Select(instance => instance.Id)
            .ToListAsync(cancellationToken);
        await DisablePluginInstancesAsync(cancellationToken);
        await Task.WhenAll(running.Select(instanceId => StopPluginInstanceAsync(instanceId, cancellationToken)));
        await _outageDrain.WhenAppliedAsync(cancellationToken);

        var workloadInstances = $"'{_workloadsStore.Schema}.workload_instances'";
        var workloadModules = $"'{_workloadsStore.Schema}.workload_modules'";
        var installationIdentity = $"'{_workloadsStore.Schema}.workload_installation'";

        var preserved = preserveSubstrate
            ? $$"""
                  AND format('%I.%I', schemaname, tablename) NOT IN (
                      'core.runtime_settings',
                      {{installationIdentity}},
                      'integration.plugin_repositories',
                      'integration.plugin_repository_releases',
                      'integration.repository_credentials',
                      'integration.plugin_instances',
                      'integration.plugin_grants',
                      -- What a plugin was installed from and at which version: auto-update follows it, and the
                      -- module row is how a workload resolves its manifest (without it: HOLD, and 404 on edits).
                      'integration.plugin_installations',
                      'integration.plugin_pools',
                      'integration.plugin_pool_assignments',
                      'core.workload_applications',
                      'core.workload_application_releases',
                      {{workloadModules}},
                      {{workloadInstances}},
                      'integration.workload_tokens',
                      -- The workload settings rows hold the provider configuration and the gateway URLs, so a reset
                      -- that truncates them removes that configuration.
                      'integration.workload_settings',
                      'integration.integration_settings'
                  )
              """
            : $$"""
                  AND format('%I.%I', schemaname, tablename) NOT IN (
                      'core.runtime_settings',
                      {{installationIdentity}},
                      'integration.integration_settings',
                      'integration.plugin_pools',
                      'integration.plugin_pool_assignments'
                  )
              """;

        await _dbContext.Database.ExecuteSqlRawAsync(
            $$"""
            DO $$
            DECLARE
                targets regclass[];
                target regclass;
                blocker regclass;
            BEGIN
                WITH RECURSIVE selected(relation) AS (
                    SELECT format('%I.%I', schemaname, tablename)::regclass
                    FROM pg_tables
                    WHERE schemaname NOT IN ('pg_catalog', 'information_schema', 'timescaledb_information', '_timescaledb_catalog', '_timescaledb_config', '_timescaledb_internal', '_timescaledb_cache')
                      AND tablename NOT LIKE '\_\_%MigrationsHistory'
                      {{preserved}}
                      AND {{TestResetTablePolicy.ExclusionPredicate}}
                    UNION
                    SELECT referencing.conrelid::regclass
                    FROM pg_constraint AS referencing
                    JOIN selected ON referencing.confrelid = selected.relation
                    WHERE referencing.contype = 'f'
                )
                SELECT array_agg(relation ORDER BY relation::oid) INTO targets FROM selected;

                IF targets IS NULL THEN
                    RETURN;
                END IF;

                LOOP
                    BEGIN
                        FOREACH target IN ARRAY targets LOOP
                            blocker := target;
                            EXECUTE format('LOCK TABLE %s IN ACCESS EXCLUSIVE MODE NOWAIT', target);
                        END LOOP;
                        EXIT;
                    EXCEPTION WHEN lock_not_available THEN
                        NULL;
                    END;

                    BEGIN
                        EXECUTE format('LOCK TABLE %s IN ACCESS EXCLUSIVE MODE', blocker);
                        RAISE EXCEPTION USING ERRCODE = 'RVRST';
                    EXCEPTION WHEN SQLSTATE 'RVRST' THEN
                        NULL;
                    END;
                END LOOP;

                EXECUTE format('TRUNCATE TABLE %s RESTART IDENTITY CASCADE', array_to_string(targets, ', '));
            END $$;
            """,
            cancellationToken);
        await KeepThePoolStackAsync(preserveSubstrate, cancellationToken);

        _dbContext.ChangeTracker.Clear();
        _workloads.ChangeTracker.Clear();
        _clock.Reset();
        if (_cache is MemoryCache memoryCache)
        {
            memoryCache.Clear();
        }
        _ingestViews.InvalidateAll();
        await ClearAuthenticationSessionsAsync();
        await _initializer.InitializeAsync(cancellationToken);
        await ResetDeviceStateAsync(cancellationToken);
        if (!preserveSubstrate)
        {
            await _workloadSettingsRefresh.RefreshAsync(cancellationToken);
            await _workloadSettingsChanges.ChangedAsync(cancellationToken);
        }

        return Ok();
    }

    private async Task KeepThePoolStackAsync(bool preserveSubstrate, CancellationToken cancellationToken)
    {
        await _dbContext.IntegrationSettings
            .Where(setting => setting.IntegrationKey != Reeve.Infrastructure.Plugins.Pools.ClusterStore.PoolCaStore.IntegrationKey)
            .ExecuteDeleteAsync(cancellationToken);
        if (preserveSubstrate)
        {
            return;
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        await _dbContext.PluginPoolAssignments.AppendedToChangeLog().ExecuteDeleteAsync(cancellationToken);
        await _dbContext.PluginPools.Where(pool => pool.Id != DefaultPoolId).AppendedToChangeLog().ExecuteDeleteAsync(cancellationToken);
        var seq = await _changeLog.AppendAsync(
            transaction.GetDbTransaction(),
            [
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Plugins.Cluster.PluginPoolAssignmentState.AggregateType),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Plugins.Cluster.PluginPoolState.AggregateType),
            ],
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await _changeAck.WaitAppliedAsync(seq, cancellationToken);
    }

    private async Task StopPluginInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            await _pluginInstanceManager.StopInstanceAsync(instanceId, cancellationToken);
        }
        catch (Exception exception) when (exception is PluginPoolUnreachableException or PluginOperationUnconfirmedException)
        {
            _logger.LogWarning(exception, "The reset could not confirm the stop of plugin instance {InstanceId}.", instanceId);
        }
    }

    private async Task DisablePluginInstancesAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        // The keyless plugin_instance entry appended below covers this write.
        await _dbContext.PluginInstances
            .Where(instance => instance.IsEnabled && instance.PluginTypeId != SeedIds.SystemPluginTypeId).AppendedToChangeLog()
            .ExecuteUpdateAsync(setters => setters.SetProperty(instance => instance.IsEnabled, false), cancellationToken);
        var seq = await _changeLog.AppendAsync(
            transaction.GetDbTransaction(),
            [new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Plugins.Cluster.PluginInstanceStateReconciler.Type)],
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await _changeAck.WaitAppliedAsync(seq, cancellationToken);
    }

    private async Task ResetDeviceStateAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        var seq = await _changeLog.AppendAsync(
            transaction.GetDbTransaction(),
            [
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Devices.Reconciling.DeviceReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Authorization.Reconciling.AccessReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Helpers.Reconciling.HelperReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Automations.Reconciling.AutomationReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Workflows.Reconciling.WorkflowReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Utility.Reconciling.UtilityMeterReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Security.Reconciling.EgressReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Household.Reconciling.HomeReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Authentication.Reconciling.OidcReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Cameras.MediaPlane.Reconciling.MediaPlaneReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Workloads.Reconciling.WorkloadSettingsReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Integrations.MatterBridge.Reconciling.MatterBridgeReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Repositories.Reconciling.IndexesReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Plugins.Cluster.PluginInstanceStateReconciler.Type),
                new Reeve.Cluster.ChangeEntry(Reeve.Infrastructure.Plugins.Cluster.PluginPoolAssignmentState.AggregateType),
            ],
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await _changeAck.WaitAppliedAsync(seq, cancellationToken);
    }

    private static readonly ConcurrentQueue<WebhookReceipt> _webhookReceipts = new();
    private static int _nextWebhookId = 0;

    [HttpPost("webhooks/receive")]
    public async Task<IActionResult> ReceiveWebhook(CancellationToken cancellationToken)
    {
        using var reader = new System.IO.StreamReader(Request.Body, leaveOpen: false);
        var body = await reader.ReadToEndAsync(cancellationToken);

        var headers = Request.Headers
            .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        var id = Interlocked.Increment(ref _nextWebhookId);
        _webhookReceipts.Enqueue(new WebhookReceipt(id, DateTimeOffset.UtcNow, headers, body));

        return NoContent();
    }

    [HttpGet("webhooks/received")]
    [ProducesResponseType<ReceivedWebhooksResponse>(StatusCodes.Status200OK)]
    public IActionResult GetReceivedWebhooks([FromQuery] int since = 0)
    {
        var items = _webhookReceipts.ToArray()
            .Where(r => r.Id > since)
            .OrderBy(r => r.Id)
            .ToArray();

        return Ok(new ReceivedWebhooksResponse(items.Length, items));
    }

    [HttpDelete("webhooks/received")]
    public IActionResult ClearReceivedWebhooks()
    {
        while (_webhookReceipts.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _nextWebhookId, 0);

        return NoContent();
    }

    [HttpPost("repairs/seed-issue")]
    public async Task<IActionResult> SeedRepairsIssue([FromBody] SeedRepairsIssueRequest request, CancellationToken cancellationToken)
    {
        var pluginInstance = await _dbContext.PluginInstances.FirstOrDefaultAsync(p => p.PluginTypeId == request.PluginTypeId, cancellationToken);
        if (pluginInstance is null)
        {
            pluginInstance = new Reeve.Domain.Entities.PluginInstance(
                Guid.NewGuid(),
                request.PluginTypeId,
                request.PluginDisplayName,
                true,
                _clock.UtcNow);
            _dbContext.PluginInstances.Add(pluginInstance);
        }

        if (!Enum.TryParse<Reeve.Domain.Entities.IssueSeverity>(request.Severity, ignoreCase: true, out var severity))
        {
            return BadRequest($"Unknown severity '{request.Severity}'.");
        }

        if (Reeve.Domain.Alerts.PluginIssueAlerts.IsRollIncompleteCode(request.Code.Trim()))
        {
            return BadRequest("A plugin roll alert is keyed by an update intent; seed a different code.");
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        var fingerprint = Reeve.Domain.Alerts.PluginIssueAlerts.FingerprintOf(pluginInstance.Id, request.Code);
        var payload = new Reeve.Domain.Alerts.AlertPayload(request.Message, request.FixHint, null, null, null);
        await HttpContext.RequestServices.GetRequiredService<Reeve.Application.Alerts.IAlertRegistry>().RaiseAsync(
            new Reeve.Application.Alerts.AlertRaiseRequest(fingerprint, severity, payload, _clock.UtcNow), cancellationToken: cancellationToken);
        var alert = await HttpContext.RequestServices.GetRequiredService<Reeve.Application.Alerts.IAlertLookup>()
            .FindAsync(fingerprint.Hash, cancellationToken);
        return Ok(new { issueId = alert?.Id, pluginInstanceId = pluginInstance.Id });
    }

    [HttpPost("plugins/pools/default")]
    public async Task<IActionResult> SeedDefaultPool(CancellationToken cancellationToken)
    {
        var services = HttpContext.RequestServices;
        var token = services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["E2E:PoolToken"];
        if (string.IsNullOrEmpty(token))
            return BadRequest("E2E:PoolToken is not set.");

        var hash = Reeve.Infrastructure.Plugins.Pools.External.PoolTokens.Hash(token);
        var protectedToken = services.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.External.PoolTokenProtector>()
            .Protect(new Reeve.Infrastructure.Plugins.Pools.External.GeneratedPoolToken(token, hash));
        const string poolId = DefaultPoolId;
        var row = await _dbContext.PluginPools.SingleOrDefaultAsync(pool => pool.Id == poolId, cancellationToken);
        if (row is null)
        {
            row = Reeve.Domain.Entities.PluginPool.ForApplication(poolId, "Default", hash, protectedToken, Guid.NewGuid(), _clock.UtcNow);
            _dbContext.PluginPools.Add(row);
        }
        else if (row.ApplicationId is null)
        {
            return Conflict("The default pool row was made before pools became applications. Start the E2E stack on a new database.");
        }
        else if (!string.Equals(row.TokenHash, hash, StringComparison.Ordinal))
        {
            row.ReplaceToken(hash, protectedToken);
        }

        if (!row.IsDefault)
        {
            foreach (var other in await _dbContext.PluginPools.Where(pool => pool.IsDefault && pool.Id != poolId).ToListAsync(cancellationToken))
                other.ClearDefault();
            await _dbContext.SaveChangesAsync(cancellationToken);
            row.MakeDefault();
        }

        var actorUserId = await _dbContext.Users
            .Where(user => user.IsBuiltInAdministrator)
            .Select(user => user.Id)
            .FirstAsync(cancellationToken);
        var unplaced = await services.GetRequiredService<Reeve.Application.Plugins.IPluginPoolService>()
            .ListUnplacedAsync(actorUserId, cancellationToken);
        foreach (var type in unplaced)
            _dbContext.PluginPoolAssignments.Add(new Reeve.Domain.Entities.PluginPoolAssignment(type.PluginTypeId, poolId, _clock.UtcNow));

        await _dbContext.SaveChangesAsync(cancellationToken);
        return Ok(new { poolId, placed = unplaced.Select(type => type.PluginTypeId).ToArray() });
    }

    [HttpPost("plugins/marketplace/seed-repository")]
    public async Task<IActionResult> SeedMarketplaceRepository(
        [FromBody] SeedMarketplaceRepositoryRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return BadRequest(RequestBodyIsRequiredMessage);

        var now = _clock.UtcNow;
        var actorUserId = await _dbContext.Users
            .Where(u => u.IsBuiltInAdministrator)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (actorUserId == Guid.Empty)
        {
            actorUserId = await _dbContext.Users.Select(u => u.Id).FirstOrDefaultAsync(cancellationToken);
        }

        var repoId = Guid.NewGuid();
        _dbContext.PluginRepositories.Add(new Reeve.Domain.Entities.PluginRepository(
            repoId,
            request.Slug,
            string.IsNullOrWhiteSpace(request.DisplayName) ? request.Slug : request.DisplayName,
            request.Description,
            true,
            Reeve.Domain.Entities.PluginRepositoryProvider.GitHub,
            actorUserId,
            now));

        var releaseId = Guid.NewGuid();
        var manifest = BuildMarketplaceManifest(
            pluginTypeId: request.PluginTypeId ?? request.Slug.Replace('/', '-'),
            version: request.Version ?? "1.0.0",
            displayName: string.IsNullOrWhiteSpace(request.DisplayName) ? request.Slug : request.DisplayName,
            description: request.Description ?? $"{request.Slug} description",
            author: request.Author ?? "octocat",
            capability: request.Capability ?? "lighting",
            permissions: request.Permissions,
            deviceTypes: request.DeviceTypes,
            deployment: request.Deployment);

        _dbContext.PluginRepositoryReleases.Add(new Reeve.Domain.Entities.PluginRepositoryRelease(
            releaseId,
            repoId,
            request.Version ?? "1.0.0",
            now,
            manifest,
            $"https://github.com/{request.Slug}/releases/download/v{request.Version ?? "1.0.0"}/HelloWorldPlugin.dll",
            E2EPluginFixture.StubBinarySha256Hex,
            isYanked: false,
            now));

        await _dbContext.SaveChangesAsync(cancellationToken);
        return Ok(new { repositoryId = repoId, releaseId, pluginTypeId = request.PluginTypeId ?? request.Slug.Replace('/', '-') });
    }

    [HttpPost("plugins/marketplace/simulate-upstream-release")]
    public async Task<IActionResult> SimulateUpstreamRelease(
        [FromBody] SimulateUpstreamReleaseRequest request,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return BadRequest(RequestBodyIsRequiredMessage);

        var repo = await _dbContext.PluginRepositories.FirstOrDefaultAsync(r => r.Id == request.RepositoryId, cancellationToken);
        if (repo == null)
            return NotFound($"Repository '{request.RepositoryId}' was not found.");

        var sample = await _dbContext.PluginRepositoryReleases
            .Where(r => r.RepositoryId == request.RepositoryId)
            .OrderByDescending(r => r.ReleasedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        string pluginTypeId = "hello-world";
        if (sample != null)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(sample.ManifestJson);
            if (doc.RootElement.TryGetProperty("pluginTypeId", out var ptid) && ptid.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                pluginTypeId = ptid.GetString()!;
            }
        }

        var manifest = BuildMarketplaceManifest(
            pluginTypeId: pluginTypeId,
            version: request.Version,
            displayName: repo.DisplayName,
            description: $"{repo.Slug} {request.Version}",
            author: "octocat",
            capability: "lighting",
            permissions: request.Permissions,
            deviceTypes: request.DeviceTypes);

        var releaseId = Guid.NewGuid();
        _dbContext.PluginRepositoryReleases.Add(new Reeve.Domain.Entities.PluginRepositoryRelease(
            releaseId,
            repo.Id,
            request.Version,
            _clock.UtcNow.AddSeconds(1),
            manifest,
            $"https://github.com/{repo.Slug}/releases/download/v{request.Version}/HelloWorldPlugin.dll",
            E2EPluginFixture.StubBinarySha256Hex,
            isYanked: false,
            _clock.UtcNow));
        await _dbContext.SaveChangesAsync(cancellationToken);
        return Ok(new { releaseId, pluginTypeId, version = request.Version });
    }

    [HttpPost("plugins/marketplace/trigger-autoupdate/{repositoryId:guid}")]
    public async Task<IActionResult> TriggerAutoUpdate(Guid repositoryId, CancellationToken cancellationToken)
    {
        var repoService = HttpContext.RequestServices.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRepositoryService>();
        await repoService.ProcessAutoUpdateSubscriptionsAsync(repositoryId, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var latestAudit = await _dbContext.AuditEntries
            .Where(a => a.EventType == "plugin.autoupdate.applied")
            .OrderByDescending(a => a.CreatedAtUtc)
            .Select(a => new { a.Id, a.EventType, a.MetadataJson, a.CreatedAtUtc })
            .FirstOrDefaultAsync(cancellationToken);
        return Ok(new { triggered = true, latestAudit });
    }

    [HttpPost("plugins/marketplace/seed-instance")]
    public async Task<IActionResult> SeedMarketplaceInstance(
        [FromBody] SeedMarketplaceInstanceRequest request,
        [FromServices] IOptions<PluginsOptions> pluginsOptions,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return BadRequest(RequestBodyIsRequiredMessage);

        var defaultPoolId = await _dbContext.PluginPools
            .Where(pool => pool.IsDefault)
            .Select(pool => pool.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (defaultPoolId is null)
            return Conflict("There is no default plugin pool to place the seeded type in. Seed it with POST plugins/pools/default first.");

        var instance = new Reeve.Domain.Entities.PluginInstance(
            Guid.NewGuid(),
            request.PluginTypeId,
            request.DisplayName,
            request.IsEnabled,
            _clock.UtcNow);
        _dbContext.PluginInstances.Add(instance);

        _dbContext.PluginInstallCounts.Add(new Reeve.Domain.Entities.PluginInstallCount(
            request.RepositoryId,
            request.Version,
            1));

        var pluginTypeId = request.PluginTypeId;
        if (!await _dbContext.PluginInstallations.AnyAsync(
                row => row.RepositoryId == request.RepositoryId && row.PluginTypeId == pluginTypeId,
                cancellationToken))
        {
            _dbContext.PluginInstallations.Add(new Reeve.Domain.Entities.PluginInstallation(
                request.RepositoryId, pluginTypeId, request.Version, Guid.Empty, _clock.UtcNow));
        }

        if (!await _dbContext.PluginPoolAssignments.AnyAsync(row => row.PluginTypeId == pluginTypeId, cancellationToken))
        {
            _dbContext.PluginPoolAssignments.Add(new Reeve.Domain.Entities.PluginPoolAssignment(pluginTypeId, defaultPoolId, _clock.UtcNow));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        try
        {
            var pluginsRoot = PluginRepositoryService.ResolveInstallRoot(pluginsOptions.Value);

            var versionDir = Path.Combine(pluginsRoot, request.RepositoryId.ToString("D"), request.Version);
            Directory.CreateDirectory(versionDir);

            var manifestJson = BuildMarketplaceManifest(
                pluginTypeId: request.PluginTypeId,
                version: request.Version,
                displayName: request.DisplayName,
                description: $"{request.DisplayName} (seeded)",
                author: "octocat",
                capability: "lighting");

            var manifestPath = Path.Combine(versionDir, "reeve-plugin.json");
            await System.IO.File.WriteAllTextAsync(manifestPath, manifestJson, cancellationToken);
        }
        catch
        {
        }

        return Ok(new { pluginInstanceId = instance.Id });
    }

    [HttpPost("/api/discovery/candidates-seed")]
    public async Task<IActionResult> SeedDiscoveryCandidate(
        [FromBody] SeedDiscoveryCandidateRequest request,
        [FromKeyedServices("core:discovery")] IObjectStorage discoveryStorage,
        [FromServices] IOptions<DiscoveryOptions> discoveryOptions,
        CancellationToken cancellationToken)
    {
        if (request == null)
            return BadRequest(RequestBodyIsRequiredMessage);
        if (string.IsNullOrWhiteSpace(request.Type))
            return BadRequest("type is required.");
        if (string.IsNullOrWhiteSpace(request.Identifier))
            return BadRequest("identifier is required.");

        var now = _clock.UtcNow;
        var ttlMinutes = discoveryOptions.Value.CandidateTtlMinutes;
        var expiresAt = now.AddMinutes(ttlMinutes);

        var existing = await _dbContext.DiscoveredCandidates
            .FirstOrDefaultAsync(
                c => c.Type == request.Type && c.Identifier == request.Identifier,
                cancellationToken);

        Reeve.Domain.Entities.DiscoveredCandidate entity;
        if (existing == null)
        {
            entity = new Reeve.Domain.Entities.DiscoveredCandidate(
                id: Guid.NewGuid(),
                type: request.Type,
                identifier: request.Identifier,
                suggestedPluginTypeId: request.SuggestedPluginTypeId,
                firstSeenUtc: now,
                lastSeenUtc: now,
                expiresAtUtc: expiresAt);
            _dbContext.DiscoveredCandidates.Add(entity);
        }
        else
        {
            existing.UpdateSeen(now, expiresAt, request.SuggestedPluginTypeId);
            entity = existing;
        }

        var metadataJson = string.IsNullOrWhiteSpace(request.MetadataJson) ? "{}" : request.MetadataJson;
        var storageKey = Reeve.Domain.Entities.DiscoveredCandidate.MetadataKey(entity.Type, entity.Identifier);
        await discoveryStorage.PutBytesAsync(
            storageKey,
            Encoding.UTF8.GetBytes(metadataJson),
            options: null,
            ct: cancellationToken);

        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(new { id = entity.Id, type = entity.Type, identifier = entity.Identifier });
    }

    internal static string BuildMarketplaceManifest(
        string pluginTypeId,
        string version,
        string displayName,
        string description,
        string author,
        string capability,
        IReadOnlyList<string>? permissions = null,
        IReadOnlyList<string>? deviceTypes = null,
        System.Text.Json.JsonElement? deployment = null)
    {
        object[] perms = (permissions ?? Array.Empty<string>())
            .Select(p => p.EndsWith('!')
                ? (object)new { code = p.TrimEnd('!'), required = true }
                : p)
            .ToArray();

        object? deploymentSection =
            deployment is { ValueKind: not System.Text.Json.JsonValueKind.Null }
                and { ValueKind: not System.Text.Json.JsonValueKind.Undefined }
                ? deployment.Value
                : null;

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            pluginTypeId,
            version,
            displayName,
            description,
            author,
            capabilities = new[] { capability },
            dllAssetName = "HelloWorldPlugin.dll",
            minSdkVersion = Reeve.Application.Versioning.LoadedSdkVersion.Current.ToString(),
            sha256 = E2EPluginFixture.StubBinarySha256Hex,
            permissions = perms.Length > 0 ? perms : null,
            deviceTypes = (deviceTypes != null && deviceTypes.Count > 0) ? deviceTypes : null,
            deployment = deploymentSection,
            declared = Reeve.PluginPackaging.Declarations.PluginDeclarations.ToNode(
                new Reeve.PluginPackaging.Declarations.PluginDeclaration(
                    Reeve.PluginPackaging.Declarations.PluginDeclarationSchema.Current,
                    new Reeve.PluginPackaging.Declarations.PluginFactoryDescriptor(
                        displayName, description, Reeve.PluginAbstractions.PluginCategory.Output, [], [], [], [], [], false),
                    new Reeve.PluginPackaging.Declarations.PluginPartsDescriptor([], [], []))),
        }, new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
    }

    private async Task ClearAuthenticationSessionsAsync()
    {
        var database = _redis.GetDatabase();
        var endpoints = _redis.GetEndPoints();
        var keys = endpoints
            .SelectMany(endpoint =>
            {
                var server = _redis.GetServer(endpoint);
                return server.Keys(database.Database, "reeve:*session*");
            })
            .Distinct()
            .ToArray();

        if (keys.Length > 0)
        {
            await database.KeyDeleteAsync(keys);
        }
    }
}

public record SetClockRequest(DateTimeOffset NowUtc);
public record AdvanceTimeRequest(int Seconds);
public record TimeAdvancedResponse(DateTimeOffset NowUtc);
public record ReceivedWebhooksResponse(int Count, WebhookReceipt[] Items);
public record SeedRepairsIssueRequest(
    string PluginTypeId,
    string PluginDisplayName,
    string Code,
    string Severity,
    string Message,
    string? FixHint = null);

public record WebhookReceipt(
    int Id,
    DateTimeOffset ReceivedAt,
    Dictionary<string, string> Headers,
    string Body);

public record SeedMarketplaceRepositoryRequest(
    string Slug,
    string? DisplayName = null,
    string? Description = null,
    string? PluginTypeId = null,
    string? Version = null,
    string? Author = null,
    string? Capability = null,
    IReadOnlyList<string>? Permissions = null,
    IReadOnlyList<string>? DeviceTypes = null,
    System.Text.Json.JsonElement? Deployment = null);

public record SimulateUpstreamReleaseRequest(
    Guid RepositoryId,
    string Version,
    IReadOnlyList<string>? Permissions = null,
    IReadOnlyList<string>? DeviceTypes = null);

public record SeedMarketplaceInstanceRequest(Guid RepositoryId, string PluginTypeId, string DisplayName, string Version, bool IsEnabled);

public record SeedDiscoveryCandidateRequest(
    string Type,
    string Identifier,
    string? SuggestedPluginTypeId = null,
    string? MetadataJson = null);
