using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class S3BackendConfigReaderTests
{
    [Fact]
    public void A_fixed_config_is_returned_as_given()
    {
        var config = BuildConfig("pfx", "bucket");

        new S3BackendConfigReader(config).GetConfig().Should().BeSameAs(config);
    }

    [Fact]
    public void A_catalog_reader_follows_the_definition_installed_for_its_provider()
    {
        var catalog = EmptyCatalog();
        var reader = new S3BackendConfigReader("cold", catalog);

        catalog.Install(new ObjectStorageConfig([ObjectStorageProviderDefinition.BuiltInDatabase, Cold("bucket-a")]));
        var before = reader.GetConfig();
        catalog.Install(new ObjectStorageConfig([ObjectStorageProviderDefinition.BuiltInDatabase, Cold("bucket-b")]));
        var after = reader.GetConfig();

        before.Bucket.Should().Be("bucket-a");
        after.Bucket.Should().Be("bucket-b");
        after.Region.Should().Be("us-east-1", "a definition without a region reads as the default region");
    }

    [Fact]
    public void A_catalog_reader_for_a_provider_without_a_definition_refuses()
    {
        var reader = new S3BackendConfigReader("missing", EmptyCatalog());

        var act = () => reader.GetConfig();

        act.Should().Throw<InvalidOperationException>();
    }

    private static ObjectStorageProviderDefinition Cold(string bucket) => new()
    {
        Name = "cold", Kind = ObjectStorageProviderKind.S3, Bucket = bucket, AccessKey = "ak", SecretKey = "sk",
    };

    private static ObjectStorageProviderCatalog EmptyCatalog() => new(new SettableConfigView<ObjectStorageConfig>(), Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None);

    private static S3ConnectionConfig BuildConfig(string prefix, string bucket) => new(
        Endpoint: null,
        Region: "us-east-1",
        Bucket: bucket,
        AccessKey: "test",
        SecretKey: "test",
        Prefix: prefix,
        ForcePathStyle: false);
}

public sealed class S3ObjectStorageBackendTests
{
    [Fact]
    public void Name_is_s3()
    {
        var backend = BuildBackend(BuildConfig("reeve", "reeve-bucket"));
        backend.Name.Should().Be("s3");
    }

    [Fact]
    public void MaxObjectSizeBytes_defaults_to_5GB()
    {
        var backend = BuildBackend(BuildConfig("reeve", "reeve-bucket"));
        backend.MaxObjectSizeBytes.Should().Be(ObjectStorageLimitDefaults.DefaultS3MaxObjectSizeBytes);
    }

    [Theory]
    [InlineData("", "matter-plugin", "fabric/abc", "matter-plugin/fabric%2Fabc")]
    [InlineData("reeve", "matter-plugin", "fabric/abc", "reeve/matter-plugin/fabric%2Fabc")]
    [InlineData("reeve/", "matter-plugin", "fabric/abc", "reeve/matter-plugin/fabric%2Fabc")]
    [InlineData("reeve", "core:blueprint-cache", "rep/blueprint/manifest", "reeve/core%3Ablueprint-cache/rep%2Fblueprint%2Fmanifest")]
    [InlineData("reeve", "p1", "blob.bin", "reeve/p1/blob.bin")]
    public void BuildObjectKey_lays_out_as_spec(string prefix, string ns, string key, string expected)
    {
        S3ObjectStorageBackend.BuildObjectKey(prefix, ns, key).Should().Be(expected);
    }

    [Fact]
    public void BuildObjectKey_with_empty_prefix_strips_leading_slash()
    {
        S3ObjectStorageBackend.BuildObjectKey("", "p1", "key").Should().Be("p1/key");
        S3ObjectStorageBackend.BuildObjectKey("/", "p1", "key").Should().Be("p1/key");
    }

    private static S3ConnectionConfig BuildConfig(string prefix, string bucket) => new(
        Endpoint: null,
        Region: "us-east-1",
        Bucket: bucket,
        AccessKey: "test",
        SecretKey: "test",
        Prefix: prefix,
        ForcePathStyle: false);

    private static S3ObjectStorageBackend BuildBackend(S3ConnectionConfig config)
    {
        var capReader = BackendCapReader.CreateForTests();
        var configReader = new S3BackendConfigReader(config);
        var dpp = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        var encryptor = new ObjectStorageEncryptor(dpp);
        return new S3ObjectStorageBackend(
            configReader,
            encryptor,
            capReader,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<S3ObjectStorageBackend>.Instance,
            timeProvider: TimeProvider.System,
            clientFactory: new ThrowingS3ClientFactory());
    }

    private sealed class ThrowingS3ClientFactory : IS3ClientFactory
    {
        public Amazon.S3.IAmazonS3 Create(S3ConnectionConfig config)
            => throw new InvalidOperationException("S3ObjectStorageBackend should not contact S3 in this test.");
    }
}
