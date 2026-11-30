using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageBackendCapProviderTests
{
    [Fact]
    public void Returns_DB_default_cap_for_registered_backend()
    {
        var provider = new DefaultObjectStorageBackendCapProvider(new[] { "db" });

        provider.GetMaxObjectSizeBytes("db").Should().Be(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
    }

    [Fact]
    public void Returns_null_for_unregistered_backend()
    {
        var provider = new DefaultObjectStorageBackendCapProvider(new[] { "db" });

        provider.GetMaxObjectSizeBytes("fs").Should().BeNull();
        provider.GetMaxObjectSizeBytes("s3").Should().BeNull();
        provider.GetMaxObjectSizeBytes("").Should().BeNull();
    }
}

public sealed class StubBackendCapProviderTests
{
    private sealed class TinyCapProvider : IObjectStorageBackendCapProvider
    {
        public long? GetMaxObjectSizeBytes(string backendName) => backendName == "tiny" ? 1L : null;
    }

    [Fact]
    public void Tiny_cap_provider_returns_1_for_named_backend()
    {
        var provider = new TinyCapProvider();
        provider.GetMaxObjectSizeBytes("tiny").Should().Be(1L);
        provider.GetMaxObjectSizeBytes("db").Should().BeNull();
    }
}
