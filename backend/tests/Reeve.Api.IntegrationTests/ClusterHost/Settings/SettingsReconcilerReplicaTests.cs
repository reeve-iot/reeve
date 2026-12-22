using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Security;

namespace Reeve.Api.IntegrationTests.ClusterHost.Settings;

[Collection("IntegrationTests")]
public sealed class SettingsReconcilerReplicaTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task An_oidc_provider_switching_idp_roles_on_the_host_is_read_on_the_replica_when_acknowledged()
    {
        await PrepareAsync();
        var providerId = Guid.NewGuid();
        (await host.PutAsJsonAsync("api/integrations/oidc", OidcRequest(providerId, useIdpRoles: false))).EnsureSuccessStatusCode();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        (await TakesRolesOnAsync(replica, providerId)).Should().BeFalse("the provider takes no roles from the IdP");

        (await host.PutAsJsonAsync("api/integrations/oidc", OidcRequest(providerId, useIdpRoles: true))).EnsureSuccessStatusCode();

        (await TakesRolesOnAsync(replica, providerId)).Should().BeTrue("the acknowledged write made the provider sync roles");
    }

    [Fact]
    public async Task A_media_plane_switch_flipped_on_the_host_is_declared_on_the_replica_when_acknowledged()
    {
        await PrepareAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        (await DeclaredOnAsync(replica)).Should().Be(new StoredMediaPlaneSwitches(true, true, true), "no row reads all on");

        (await host.PutAsJsonAsync("api/admin/media-plane/switches", new UpdateMediaPlaneSwitchesRequest(false, true, false)))
            .EnsureSuccessStatusCode();

        (await DeclaredOnAsync(replica)).Should().Be(new StoredMediaPlaneSwitches(false, true, false, false));
    }

    [Fact]
    public async Task An_egress_entry_added_on_the_host_reaches_the_replicas_allowlist()
    {
        await PrepareAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        var allowlist = replica.Services.GetRequiredService<IEgressAllowlistProvider>();
        allowlist.Current.AllowedHostPatterns.Should().NotContain(pattern => pattern.MatchesHost("replica-egress.example"));

        (await host.PostAsJsonAsync("api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "replica-egress.example", null)]))).EnsureSuccessStatusCode();

        await EventuallyAsync(async () =>
            allowlist.Current.AllowedHostPatterns.Any(pattern => pattern.MatchesHost("replica-egress.example")));
    }

    [Fact]
    public async Task A_workload_settings_save_on_the_host_is_read_on_the_replica()
    {
        await PrepareAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);
        (await WorkloadGatewayResourceApiTests.SettingsPausedAsync(replica.Client)).Should().BeFalse();

        var saved = await host.PutAsync("api/integrations/workload-orchestrator/reconciliation-paused", new StringContent(
            """{"paused":true}""", Encoding.UTF8, "application/json"));
        saved.EnsureSuccessStatusCode();

        await EventuallyAsync(async () => await WorkloadGatewayResourceApiTests.SettingsPausedAsync(replica.Client) == true);
    }

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-settings", SeedIds.AdministratorRoleId, true);
    }

    internal static UpdateOidcSettingsRequest OidcRequest(Guid providerId, bool useIdpRoles) => new(true, false,
    [
        new OidcProviderConfigurationRequest(providerId, "ReplicaIdP", "https://idp.example.com/",
            "https://idp.example.com/.well-known/openid-configuration", "https://idp.example.com/authorize",
            "https://idp.example.com/token", "my-client", "super-secret", "openid profile email",
            "/api/auth/oidc/callback", false, useIdpRoles, useIdpRoles ? "roles" : null),
    ]);

    internal static async Task<bool> TakesRolesOnAsync(FencedReplica replica, Guid providerId)
    {
        await using var scope = replica.Services.CreateAsyncScope();
        var settings = await scope.ServiceProvider.GetRequiredService<IOidcSettingsReader>().ReadAsync();
        return settings.Providers.Single(provider => provider.Id == providerId).UseIdpRoles;
    }

    private static Task<StoredMediaPlaneSwitches> DeclaredOnAsync(FencedReplica replica)
    {
        var accessor = replica.Services.GetRequiredService<IClusterScopeAccessor>();
        using (accessor.BeginUnitOfWork())
        {
            return replica.Services.GetRequiredService<MediaPlaneSwitches>().DeclaredAsync(CancellationToken.None);
        }
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var bound = new CancellationTokenSource(FencedReplica.Wait);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }
}
