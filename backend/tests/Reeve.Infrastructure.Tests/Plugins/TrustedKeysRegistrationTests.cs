using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TrustedKeysRegistrationTests
{
    private const string Declared = "kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY=";
    private const string InTable = "MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTI=";

    private static ServiceProvider Compose(bool managed)
    {
        var settings = new Dictionary<string, string?>();
        if (managed) settings["Managed:TrustedKeys:Trusted:0:Key"] = Declared;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var name = "trusted-keys-registration-" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<IClusterBus>(new FakeClusterBus());
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddTrustedKeys(configuration);
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.TrustedSigningKeys.Add(new TrustedSigningKey(Guid.NewGuid(), InTable, "table", Guid.NewGuid(), DateTimeOffset.UnixEpoch, null));
        db.SaveChanges();
        return provider;
    }

    [Fact]
    public async Task Without_the_section_the_table_answers_and_the_feature_is_writable()
    {
        await using var provider = Compose(managed: false);

        var config = await provider.GetRequiredService<ITrustedKeysSource>().ReadAsync();
        var feature = provider.GetRequiredService<IFeatureConfig<TrustedKeysConfig>>();

        config.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(InTable);
        feature.IsManaged.Should().BeFalse();
        feature.Invoking(f => f.EnsureWritable()).Should().NotThrow();
    }

    [Fact]
    public async Task With_the_section_the_declared_list_answers_the_rows_are_ignored_and_the_feature_is_read_only()
    {
        await using var provider = Compose(managed: true);
        var feature = provider.GetRequiredService<IFeatureConfig<TrustedKeysConfig>>();
        await Reeve.Infrastructure.DependencyInjection.StartupOptionsValidation.ValidateAsync(provider);

        var config = await provider.GetRequiredService<ITrustedKeysSource>().ReadAsync();

        config.Trusted.Select(t => t.PublicKeyEd25519).Should().Equal(Declared);
        feature.IsManaged.Should().BeTrue();
        feature.Invoking(f => f.EnsureWritable()).Should().Throw<FeatureManagedException>();
        provider.GetRequiredService<IManagedFeatures>().Keys.Should().Equal(FeatureKeys.TrustedKeys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Either_way_the_revalidation_job_gets_its_ledger_and_its_wake_signal_as_singletons(bool managed)
    {
        var settings = new Dictionary<string, string?>();
        if (managed) settings["Managed:TrustedKeys:Trusted:0:Key"] = Declared;
        var services = new ServiceCollection();

        services.AddTrustedKeys(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        foreach (var service in new[] { typeof(ITrustedKeysRevalidationLedger), typeof(ITrustedKeysRevalidationSignal) })
            services.Should().ContainSingle(d => d.ServiceType == service).Which.Lifetime.Should().Be(ServiceLifetime.Singleton);
    }
}
