using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterCertificateTests
{
    private readonly ReeveApiFactory factory;

    private readonly PoolClusterRig rig;

    public PoolClusterCertificateTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory);
    }

    [Fact]
    public async Task A_certificate_issued_for_one_pool_is_accepted_by_its_own_validators_and_refused_by_those_of_another_pool()
    {
        var garage = await rig.DeployAsync();
        var orchard = await rig.DeployAsync();

        var garageIdentity = await PoolCertificateFetch.FetchAsync(garage.Backend, CancellationToken.None);
        var orchardIdentity = await PoolCertificateFetch.FetchAsync(orchard.Backend, CancellationToken.None);

        garageIdentity.PoolId.Should().Be(garage.Id);
        garageIdentity.Certificate.HasPrivateKey.Should().BeTrue();
        garageIdentity.Certificate.GetNameInfo(X509NameType.SimpleName, false).Should().Be(PoolCertificateSubjects.ForPool(garage.Id));
        garageIdentity.Ca.Thumbprint.Should().Be(orchardIdentity.Ca.Thumbprint);

        garageIdentity.SiloValidator().Validate(garageIdentity.Certificate).Should().Be(new CertificateVerdict.Accepted(PoolCertificateSubjects.ForPool(garage.Id)));
        PoolCertificateValidator.ForBackendClient(garage.Id, garageIdentity.Ca).IsAccepted(garageIdentity.Certificate).Should().BeTrue();
        orchardIdentity.SiloValidator().IsAccepted(garageIdentity.Certificate).Should().BeFalse();
        PoolCertificateValidator.ForBackendClient(orchard.Id, orchardIdentity.Ca).IsAccepted(garageIdentity.Certificate).Should().BeFalse();
    }

    [Fact]
    public async Task The_backend_client_certificate_is_accepted_by_a_silo_and_is_not_a_pool_certificate()
    {
        var pool = await rig.DeployAsync();
        var identity = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        var authority = factory.Services.GetRequiredService<IPoolCertificateAuthority>();

        var issued = await authority.IssueBackendClientAsync(CancellationToken.None);
        using var backend = issued.LoadCertificate();

        backend.GetNameInfo(X509NameType.SimpleName, false).Should().Be(PoolCertificateSubjects.Backend);
        issued.LoadCaCertificate().Thumbprint.Should().Be(identity.Ca.Thumbprint);
        identity.SiloValidator().IsAccepted(backend).Should().BeTrue();
        PoolCertificateValidator.ForBackendClient(pool.Id, identity.Ca).IsAccepted(backend).Should().BeFalse();
    }

    [Fact]
    public async Task Two_replicas_that_start_at_the_same_time_create_one_authority_and_both_read_it()
    {
        await ClearAuthorityAsync();
        var first = NewStore();
        var second = NewStore();

        var created = await Task.WhenAll(first.LoadOrCreateAsync(CancellationToken.None), second.LoadOrCreateAsync(CancellationToken.None));

        created[0].Thumbprint.Should().Be(created[1].Thumbprint);
        (await AuthorityRowCountAsync()).Should().Be(1);
        var later = await NewStore().LoadOrCreateAsync(CancellationToken.None);
        later.Thumbprint.Should().Be(created[0].Thumbprint);
        later.HasPrivateKey.Should().BeTrue();
    }

    [Fact]
    public async Task The_authority_is_stored_encrypted()
    {
        await ClearAuthorityAsync();
        var ca = await NewStore().LoadOrCreateAsync(CancellationToken.None);

        var stored = await StoredAuthorityAsync();

        stored.Should().NotBeNull();
        stored!.Should().NotContain(Convert.ToBase64String(ca.Export(X509ContentType.Pkcs12)));
        stored.Should().NotContain(Convert.ToBase64String(ca.Export(X509ContentType.Cert)));
    }

    private PoolCaStore NewStore() => new(
        factory.Services.GetRequiredService<IServiceScopeFactory>(),
        factory.Services.GetRequiredService<IDataProtectionProvider>(),
        TimeProvider.System);

    private async Task ClearAuthorityAsync()
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await database.IntegrationSettings
            .Where(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey)
            .ExecuteDeleteAsync();
    }

    private async Task<int> AuthorityRowCountAsync()
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await database.IntegrationSettings
            .CountAsync(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey);
    }

    private async Task<string?> StoredAuthorityAsync()
    {
        using var scope = factory.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await database.IntegrationSettings
            .Where(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey)
            .Select(setting => setting.ValueJson)
            .SingleOrDefaultAsync();
    }
}
