using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class BackendCapReaderTests
{
    [Fact]
    public void Returns_per_backend_defaults_when_no_overrides()
    {
        var reader = BackendCapReader.CreateForTests();

        reader.GetCap("db").Should().Be(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
        reader.GetCap("fs").Should().Be(ObjectStorageLimitDefaults.DefaultFsMaxObjectSizeBytes);
        reader.GetCap("s3").Should().Be(ObjectStorageLimitDefaults.DefaultS3MaxObjectSizeBytes);
    }

    [Fact]
    public void Test_overrides_replace_defaults_per_backend()
    {
        var reader = BackendCapReader.CreateForTests(new Dictionary<string, long>
        {
            ["db"] = 1024,
            ["fs"] = 2048,
        });

        reader.GetCap("db").Should().Be(1024);
        reader.GetCap("fs").Should().Be(2048);
        reader.GetCap("s3").Should().Be(ObjectStorageLimitDefaults.DefaultS3MaxObjectSizeBytes);
    }

    [Fact]
    public void Unknown_backend_falls_back_to_the_default_constant()
    {
        var reader = BackendCapReader.CreateForTests();

        reader.GetCap("not-registered").Should().Be(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
    }

    [Fact]
    public void Invalidate_reloads_snapshot_on_next_call()
    {
        var reader = BackendCapReader.CreateForTests();
        reader.GetCap("db");
        reader.Invalidate();
        reader.GetCap("db").Should().Be(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
    }
}
