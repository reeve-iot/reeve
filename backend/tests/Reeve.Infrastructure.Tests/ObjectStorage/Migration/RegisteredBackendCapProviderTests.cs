using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class RegisteredBackendCapProviderTests
{
    [Fact]
    public void Returns_per_backend_cap_for_registered_backend()
    {
        var capReader = BackendCapReader.CreateForTests();
        var provider = new RegisteredBackendCapProvider(capReader, new[] { "db", "fs" });

        provider.GetMaxObjectSizeBytes("db").Should().Be(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
        provider.GetMaxObjectSizeBytes("fs").Should().Be(ObjectStorageLimitDefaults.DefaultFsMaxObjectSizeBytes);
    }

    [Fact]
    public void Returns_null_for_unregistered_backend()
    {
        var capReader = BackendCapReader.CreateForTests();
        var provider = new RegisteredBackendCapProvider(capReader, new[] { "db" });

        provider.GetMaxObjectSizeBytes("fs").Should().BeNull();
        provider.GetMaxObjectSizeBytes("s3").Should().BeNull();
        provider.GetMaxObjectSizeBytes("unknown").Should().BeNull();
        provider.GetMaxObjectSizeBytes("").Should().BeNull();
    }

    [Fact]
    public void Honours_overrides_from_cap_reader()
    {
        var capReader = BackendCapReader.CreateForTests(new Dictionary<string, long> { ["fs"] = 1024 });
        var provider = new RegisteredBackendCapProvider(capReader, new[] { "db", "fs" });

        provider.GetMaxObjectSizeBytes("fs").Should().Be(1024);
    }
}
