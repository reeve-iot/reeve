using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Providers;

public sealed class ObjectStorageProviderRuntimeTests
{
    private static ObjectStorageProviderCatalog EmptyCatalog() => new();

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
    public async Task The_deferred_step_installs_the_list_it_reconciled_while_its_generation_is_current()
    {
        var catalog = EmptyCatalog();
        var reconciler = new ObjectStorageReconciler(
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()),
            catalog,
            ManagedFeatureSet.None,
            new RuntimeSettingsEncryptor(new EphemeralDataProtectionProvider()),
            NullLogger<ObjectStorageReconciler>.Instance);
        var state = ListOf(S3("cold"));
        var generation = new FakeGenerationStore().Publish((ObjectStorageReconciler.Type, state));

        await reconciler.ResultOf(state).Deferred!(generation, CancellationToken.None);

        catalog.Current.Should().BeSameAs(state);
        catalog.Find("cold").Should().NotBeNull();
    }

    [Fact]
    public async Task The_deferred_step_installs_nothing_once_a_newer_generation_superseded_its_list()
    {
        var catalog = EmptyCatalog();
        var reconciler = new ObjectStorageReconciler(
            new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()),
            catalog,
            ManagedFeatureSet.None,
            new RuntimeSettingsEncryptor(new EphemeralDataProtectionProvider()),
            NullLogger<ObjectStorageReconciler>.Instance);
        var store = new FakeGenerationStore();
        var older = ListOf(S3("old"));
        var generation = store.Publish((ObjectStorageReconciler.Type, older));
        store.Publish((ObjectStorageReconciler.Type, ListOf(S3("new"))));

        await reconciler.ResultOf(older).Deferred!(generation, CancellationToken.None);

        catalog.Find("old").Should().BeNull();
    }

    [Fact]
    public async Task A_managed_object_storage_list_is_built_without_reading_the_database_and_holds_only_the_database_provider()
    {
        var reconciler = new ObjectStorageReconciler(
            null!,
            EmptyCatalog(),
            new ManagedFeatureSet([FeatureKeys.ObjectStorage]),
            new RuntimeSettingsEncryptor(new EphemeralDataProtectionProvider()),
            NullLogger<ObjectStorageReconciler>.Instance);

        var result = await reconciler.ReconcileAsync(null!, CancellationToken.None);

        result.State.Should().BeOfType<ObjectStorageConfig>().Which.Providers.Select(p => p.Name).Should().Equal("db");
        result.Deferred.Should().BeNull();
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
