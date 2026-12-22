using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterCertificateTests : IClassFixture<PoolClusterHost>, IAsyncDisposable
{
    private readonly PoolClusterRig rig;
    private readonly string authorityOfTheRunningSilos;

    public PoolClusterCertificateTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
        authorityOfTheRunningSilos = StoredAuthorityAsync().GetAwaiter().GetResult()!;
    }

    public async ValueTask DisposeAsync()
    {
        using var scope = rig.Host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().IntegrationSettings
            .Where(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey)
            .ExecuteUpdateAsync(update => update.SetProperty(setting => setting.ValueJson, authorityOfTheRunningSilos));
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
        PoolCertificateValidator.ForBackendClient(garage.Id, garageIdentity.TokenFingerprint, garageIdentity.Ca).IsAccepted(garageIdentity.Certificate).Should().BeTrue();
        orchardIdentity.SiloValidator().IsAccepted(garageIdentity.Certificate).Should().BeFalse();
        PoolCertificateValidator.ForBackendClient(orchard.Id, orchardIdentity.TokenFingerprint, orchardIdentity.Ca).IsAccepted(garageIdentity.Certificate).Should().BeFalse();
    }

    [Fact]
    public async Task A_certificate_fetched_before_a_token_rotation_is_refused_by_both_validators_afterwards()
    {
        var pool = await rig.DeployAsync();
        var before = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        var newToken = await rig.RotateTokenAsync(pool.Id);
        var fresh = rig.ClientFor(pool.Id, newToken);
        var after = await PoolCertificateFetch.FetchAsync(fresh.Backend, CancellationToken.None);
        var currentFingerprint = PoolTokenFingerprint.OfHash(PoolTokens.Hash(newToken));

        after.TokenFingerprint.Should().Be(currentFingerprint);
        after.SiloValidator().IsAccepted(after.Certificate).Should().BeTrue();
        PoolCertificateValidator.ForBackendClient(pool.Id, currentFingerprint, after.Ca).IsAccepted(after.Certificate).Should().BeTrue();
        after.SiloValidator().Validate(before.Certificate).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.StaleToken, PoolCertificateSubjects.ForPool(pool.Id)));
        PoolCertificateValidator.ForBackendClient(pool.Id, currentFingerprint, after.Ca).Validate(before.Certificate)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.StaleToken, PoolCertificateSubjects.ForPool(pool.Id)));
    }

    [Fact]
    public async Task Two_leaves_fetched_for_the_same_token_are_interchangeable()
    {
        var pool = await rig.DeployAsync();
        var first = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        var second = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);

        first.Certificate.Thumbprint.Should().NotBe(second.Certificate.Thumbprint);
        first.SiloValidator().IsAccepted(second.Certificate).Should().BeTrue();
    }

    [Fact]
    public async Task The_backend_client_certificate_is_accepted_by_a_silo_and_is_not_a_pool_certificate()
    {
        var pool = await rig.DeployAsync();
        var identity = await PoolCertificateFetch.FetchAsync(pool.Backend, CancellationToken.None);
        var authority = rig.Host.Services.GetRequiredService<IPoolCertificateAuthority>();

        var issued = await authority.IssueBackendClientAsync(CancellationToken.None);
        using var backend = issued.LoadCertificate();

        backend.GetNameInfo(X509NameType.SimpleName, false).Should().Be(PoolCertificateSubjects.Backend);
        issued.LoadCaCertificate().Thumbprint.Should().Be(identity.Ca.Thumbprint);
        identity.SiloValidator().IsAccepted(backend).Should().BeTrue();
        PoolCertificateValidator.ForBackendClient(pool.Id, identity.TokenFingerprint, identity.Ca).IsAccepted(backend).Should().BeFalse();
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
    public async Task A_leaf_never_outlives_the_authority_and_an_expired_authority_refuses_to_issue()
    {
        await ClearAuthorityAsync();
        var clock = new FakeTimeProvider(HostClock.GetUtcNow());
        var authority = new PoolCertificateAuthority(NewStore(clock), clock);
        using var ca = (await authority.IssueBackendClientAsync(CancellationToken.None)).LoadCaCertificate();
        var authorityEnds = new DateTimeOffset(ca.NotAfter.ToUniversalTime());

        using var farFromTheEnd = (await authority.IssueForPoolAsync("garage", "0123456789abcdef", CancellationToken.None)).LoadCertificate();
        clock.SetUtcNow(authorityEnds.AddDays(-10));
        using var nearTheEnd = (await authority.IssueForPoolAsync("garage", "0123456789abcdef", CancellationToken.None)).LoadCertificate();
        clock.SetUtcNow(authorityEnds.AddDays(1));
        var past = () => authority.IssueForPoolAsync("garage", "0123456789abcdef", CancellationToken.None);

        farFromTheEnd.NotAfter.Should().BeBefore(ca.NotAfter);
        nearTheEnd.NotAfter.Should().Be(ca.NotAfter);
        await past.Should().ThrowAsync<PoolCaExpiredException>();
    }

    [Fact]
    public async Task The_backend_silo_leaf_is_issued_on_the_wall_clock_whatever_the_workflow_clock_says()
    {
        await ClearAuthorityAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddYears(30));
        var authority = new PoolCertificateAuthority(NewStore(TimeProvider.System), clock);

        using var leaf = (await authority.IssueBackendSiloAsync(CancellationToken.None)).LoadCertificate();
        var pool = () => authority.IssueForPoolAsync("garage", "0123456789abcdef", CancellationToken.None);

        leaf.NotBefore.ToUniversalTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(10));
        await pool.Should().ThrowAsync<PoolCaExpiredException>();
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

    private TimeProvider HostClock => rig.Host.Services.GetRequiredService<TimeProvider>();

    private PoolCaStore NewStore(TimeProvider? clock = null) => new(
        rig.Host.Services.GetRequiredService<IServiceScopeFactory>(),
        rig.Host.Services.GetRequiredService<IDataProtectionProvider>(),
        clock ?? HostClock);

    private async Task ClearAuthorityAsync()
    {
        using var scope = rig.Host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await database.IntegrationSettings
            .Where(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey)
            .ExecuteDeleteAsync();
    }

    private async Task<int> AuthorityRowCountAsync()
    {
        using var scope = rig.Host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await database.IntegrationSettings
            .CountAsync(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey);
    }

    private async Task<string?> StoredAuthorityAsync()
    {
        using var scope = rig.Host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await database.IntegrationSettings
            .Where(setting => setting.IntegrationKey == PoolCaStore.IntegrationKey && setting.SettingKey == PoolCaStore.SettingKey)
            .Select(setting => setting.ValueJson)
            .SingleOrDefaultAsync();
    }
}
