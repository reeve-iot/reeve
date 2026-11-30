using System.Data;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Settings.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class SettingsStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Egress_loads_enabled_rows_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Egress_loads_enabled_rows_only)}-{Guid.NewGuid():N}");
        db.EgressAllowlistEntries.Add(Entry("on.example", true));
        db.EgressAllowlistEntries.Add(Entry("off.example", false));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        var snapshot = await LoadEgressAsync(pass);

        snapshot.AllowedHostPatterns.Should().Contain(pattern => pattern.MatchesHost("on.example"));
        snapshot.AllowedHostPatterns.Should().NotContain(pattern => pattern.MatchesHost("off.example"));
    }

    [Fact]
    public async Task Oidc_reads_its_row_and_an_absent_row_gives_an_empty_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Oidc_reads_its_row_and_an_absent_row_gives_an_empty_state)}-{Guid.NewGuid():N}");
        await using (var empty = await SnapshotPass.BeginAsync(db))
        {
            (await LoadOidcAsync(empty)).Providers.Should().BeEmpty();
        }
        var syncing = Guid.NewGuid();
        db.IntegrationSettings.Add(OidcRow(Provider(syncing, true), Provider(Guid.NewGuid(), false)));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        var state = await LoadOidcAsync(pass);

        state.Providers.Where(provider => provider.UseIdpRoles).Should().ContainSingle().Which.Id.Should().Be(syncing);
        state.Providers.Should().HaveCount(2);
    }

    [Fact]
    public async Task Media_plane_absent_row_reads_all_on()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Media_plane_absent_row_reads_all_on)}-{Guid.NewGuid():N}");

        await using var pass = await SnapshotPass.BeginAsync(db);

        (await LoadMediaAsync(pass)).Should().Be(new StoredMediaPlaneSwitches(true, true, true));
    }

    [Fact]
    public async Task Media_plane_row_without_force_transcode_reads_it_off()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Media_plane_row_without_force_transcode_reads_it_off)}-{Guid.NewGuid():N}");
        db.IntegrationSettings.Add(MediaRow("""{"webRtc":false,"fmp4":true,"transcoding":true}"""));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        var state = await LoadMediaAsync(pass);

        state.Should().Be(new StoredMediaPlaneSwitches(false, true, true, false));
    }

    [Fact]
    public async Task Media_plane_reads_its_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Media_plane_reads_its_row)}-{Guid.NewGuid():N}");
        db.IntegrationSettings.Add(MediaRow("""{"webRtc":true,"fmp4":false,"transcoding":true,"forceTranscode":true}"""));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);

        (await LoadMediaAsync(pass)).Should().Be(new StoredMediaPlaneSwitches(true, false, true, true));
    }

    [Fact]
    public async Task None_sees_a_row_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(None_sees_a_row_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        db.EgressAllowlistEntries.Add(Entry("before.example", true));
        await db.SaveChangesAsync();
        await using var pass = await SnapshotPass.BeginAsync(db);
        (await LoadEgressAsync(pass)).AllowedHostPatterns.Should().Contain(pattern => pattern.MatchesHost("before.example"));
        (await LoadOidcAsync(pass)).Providers.Should().BeEmpty();
        (await LoadMediaAsync(pass)).Should().Be(new StoredMediaPlaneSwitches(true, true, true));

        db.EgressAllowlistEntries.Add(Entry("after.example", true));
        db.IntegrationSettings.Add(OidcRow(Provider(Guid.NewGuid(), true)));
        db.IntegrationSettings.Add(MediaRow("""{"webRtc":false,"fmp4":false,"transcoding":false}"""));
        await db.SaveChangesAsync();

        (await LoadEgressAsync(pass)).AllowedHostPatterns.Should().NotContain(pattern => pattern.MatchesHost("after.example"));
        (await LoadOidcAsync(pass)).Providers.Should().BeEmpty("the oidc row was committed after the snapshot");
        (await LoadMediaAsync(pass)).Should().Be(new StoredMediaPlaneSwitches(true, true, true), "the media_plane row was committed after the snapshot");
    }

    private static async Task<EgressAllowlistSnapshot> LoadEgressAsync(SnapshotPass pass)
    {
        var reconciler = new EgressReconciler(pass.Contexts,
            new EgressAllowlistProvider(),
            Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, NullLogger<EgressReconciler>.Instance);
        return (EgressAllowlistSnapshot)(await reconciler.ReconcileAsync(pass.ContextFor(EgressReconciler.Type), CancellationToken.None)).State;
    }

    private static async Task<OidcConfig> LoadOidcAsync(SnapshotPass pass)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var reconciler = new OidcReconciler(pass.Contexts, cache,
            new OidcSettingsResolver(TestDbContextFactory.DataProtectionProvider, NullLogger.Instance,
                new Reeve.Infrastructure.Observability.KnownSecretRegistry()));
        return (OidcConfig)(await reconciler.ReconcileAsync(pass.ContextFor(OidcReconciler.Type), CancellationToken.None)).State;
    }

    private static async Task<StoredMediaPlaneSwitches> LoadMediaAsync(SnapshotPass pass)
    {
        var reconciler = new MediaPlaneReconciler(pass.Contexts);
        return (StoredMediaPlaneSwitches)(await reconciler.ReconcileAsync(pass.ContextFor(MediaPlaneReconciler.Type), CancellationToken.None)).State;
    }

    private static EgressAllowlistEntry Entry(string host, bool enabled) =>
        new(Guid.NewGuid(), EgressAllowlistEntryKind.Host, host, enabled, null, null, Now, Now);

    private static IntegrationSetting MediaRow(string json) =>
        new(Guid.NewGuid(), "mediaPlane", "switches", json, Now);

    private static IntegrationSetting OidcRow(params IntegrationSettingsStore.StoredOidcProvider[] providers) =>
        new(Guid.NewGuid(), "oidc", "settings",
            JsonSerializer.Serialize(new IntegrationSettingsStore.StoredOidcSettings(true, false, providers), Web), Now);

    private static IntegrationSettingsStore.StoredOidcProvider Provider(Guid id, bool useRoles) =>
        new(id, "provider", "https://" + id.ToString("N") + ".example", string.Empty, "https://auth.example", "https://token.example",
            "client", null, "openid", "/callback", false, useRoles, null);

    private sealed class SnapshotPass : IAsyncDisposable
    {
        private readonly NpgsqlConnection connection;
        private readonly NpgsqlTransaction transaction;
        private readonly ServiceProvider services = ReconcileTestServices.Create();

        private SnapshotPass(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            this.connection = connection;
            this.transaction = transaction;
            Contexts = new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);
        }

        public ReconcileDbContextFactory Contexts { get; }

        public ReconcileContext ContextFor(string type) =>
            new(type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());

        public static async Task<SnapshotPass> BeginAsync(ReeveDbContext source)
        {
            var connection = new NpgsqlConnection(source.Database.GetConnectionString());
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await readOnly.ExecuteNonQueryAsync();
            }

            return new SnapshotPass(connection, transaction);
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
