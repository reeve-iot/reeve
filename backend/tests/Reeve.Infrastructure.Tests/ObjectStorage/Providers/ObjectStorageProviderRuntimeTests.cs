using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Providers;

public sealed class ObjectStorageProviderRuntimeTests
{
    private static ObjectStorageProviderCatalog EmptyCatalog() => new(new SettableConfigView<ObjectStorageConfig>(), ManagedFeatureSet.None);

    private static ObjectStorageConfig ListOf(params ObjectStorageProviderDefinition[] providers) =>
        new([ObjectStorageProviderDefinition.BuiltInDatabase, .. providers]);

    private static ObjectStorageProviderDefinition Fs(string name, string root) =>
        new() { Name = name, Kind = ObjectStorageProviderKind.Filesystem, RootPath = root };

    private static ObjectStorageProviderDefinition S3(string name) =>
        new() { Name = name, Kind = ObjectStorageProviderKind.S3, Bucket = "bucket", AccessKey = "ak", SecretKey = "sk" };

    private static ObjectStorageBackendRegistry Registry(ObjectStorageProviderCatalog catalog) => new(
        catalog,
        new ObjectStorageEncryptor(new EphemeralDataProtectionProvider()),
        BackendCapReader.CreateForTests(),
        Substitute.For<IS3ClientFactory>(),
        NullLoggerFactory.Instance);

    [Fact]
    public void The_catalog_follows_the_stored_list_after_the_one_installed_at_startup()
    {
        var stored = new SettableConfigView<ObjectStorageConfig>();
        var catalog = new ObjectStorageProviderCatalog(stored, ManagedFeatureSet.None);
        catalog.Install(ListOf(S3("boot")));
        var next = ListOf(S3("cold"));

        stored.Set(next);

        catalog.Current.Should().BeSameAs(next);
    }

    [Fact]
    public void A_managed_list_is_not_replaced_by_the_stored_one()
    {
        var stored = new SettableConfigView<ObjectStorageConfig>();
        var catalog = new ObjectStorageProviderCatalog(stored, new ManagedFeatureSet([FeatureKeys.ObjectStorage]));
        var declared = ListOf(S3("declared"));
        catalog.Install(declared);

        stored.Set(ListOf(S3("stored")));

        catalog.Current.Should().BeSameAs(declared);
    }

    [Fact]
    public async Task A_managed_object_storage_list_is_built_without_reading_the_database_and_holds_only_the_database_provider()
    {
        var reconciler = new ObjectStorageReconciler(
            null!,
            new ManagedFeatureSet([FeatureKeys.ObjectStorage]),
            new RuntimeSettingsEncryptor(new EphemeralDataProtectionProvider()),
            NullLogger<ObjectStorageReconciler>.Instance);

        var result = await reconciler.ReconcileAsync(null!, CancellationToken.None);

        result.State.Should().BeOfType<ObjectStorageConfig>().Which.Providers.Select(p => p.Name).Should().Equal("db");
    }

    [Fact]
    public void The_registry_builds_the_backend_of_the_kind_the_name_has_now()
    {
        var catalog = EmptyCatalog();
        using var registry = Registry(catalog);
        catalog.Install(ListOf(Fs("x", "/data/x")));
        var asFilesystem = registry.Resolve(Substitute.For<IServiceProvider>(), "x");
        catalog.Install(ListOf(S3("x")));
        var asS3 = registry.Resolve(Substitute.For<IServiceProvider>(), "x");

        asFilesystem.Should().BeOfType<FilesystemObjectStorageBackend>();
        asS3.Should().BeOfType<S3ObjectStorageBackend>();
    }

    [Fact]
    public void The_registry_keeps_one_instance_per_provider_and_answers_null_for_an_unknown_name()
    {
        var catalog = EmptyCatalog();
        using var registry = Registry(catalog);
        catalog.Install(ListOf(Fs("a", "/data/a"), Fs("b", "/data/b")));
        var scope = Substitute.For<IServiceProvider>();

        registry.Resolve(scope, "a").Should().BeSameAs(registry.Resolve(scope, "a"));
        registry.Resolve(scope, "a").Should().NotBeSameAs(registry.Resolve(scope, "b"));
        registry.Resolve(scope, "ghost").Should().BeNull();
    }
}
