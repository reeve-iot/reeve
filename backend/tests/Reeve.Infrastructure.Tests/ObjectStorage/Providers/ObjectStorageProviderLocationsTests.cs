using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Providers;

public sealed class ObjectStorageProviderLocationsTests
{
    private static ObjectStorageProviderDefinition Fs(string? path) =>
        new() { Name = "x", Kind = ObjectStorageProviderKind.Filesystem, RootPath = path };

    private static ObjectStorageProviderDefinition S3(string bucket, string? prefix = null, string? endpoint = null) =>
        new() { Name = "x", Kind = ObjectStorageProviderKind.S3, Bucket = bucket, Prefix = prefix, Endpoint = endpoint };

    private static void Overlaps(ObjectStorageProviderDefinition first, ObjectStorageProviderDefinition second, bool expected)
    {
        ObjectStorageProviderLocations.Overlap(first, second).Should().Be(expected);
        ObjectStorageProviderLocations.Overlap(second, first).Should().Be(expected);
    }

    [Fact]
    public void A_filesystem_root_and_a_bucket_never_share_a_location()
    {
        ObjectStorageProviderLocations.Overlap(Fs("/data/a"), S3("data")).Should().BeFalse();
    }

    [Fact]
    public void The_database_never_shares_a_location_with_itself()
    {
        ObjectStorageProviderLocations.Overlap(
            ObjectStorageProviderDefinition.BuiltInDatabase, ObjectStorageProviderDefinition.BuiltInDatabase).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "/data")]
    [InlineData("", "/data")]
    [InlineData("   ", "/data")]
    public void A_filesystem_provider_without_a_root_shares_nothing(string? blank, string other)
    {
        Overlaps(Fs(blank), Fs(other), false);
        Overlaps(Fs(blank), Fs(blank), false);
    }

    [Theory]
    [InlineData("/data/", "/data/a")]
    [InlineData("/data/a/", "/data/a")]
    [InlineData("/", "/data")]
    [InlineData("/data/a", "/data/a/b/../c")]
    public void A_trailing_separator_does_not_hide_a_nested_root(string outer, string inner)
    {
        Overlaps(Fs(outer), Fs(inner), true);
    }

    [Fact]
    public void A_root_that_only_shares_a_name_prefix_with_another_is_not_nested_in_it()
    {
        Overlaps(Fs("/data/a"), Fs("/data/ab"), false);
    }

    [Fact]
    public void Root_paths_differing_only_in_case_are_the_same_folder_only_on_a_case_insensitive_system()
    {
        Overlaps(Fs("/Data/A"), Fs("/data/a"), OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData("logs", "logs2")]
    [InlineData("a/b", "a/bc")]
    [InlineData("logs", "other")]
    public void Prefixes_that_only_share_leading_characters_do_not_overlap(string first, string second)
    {
        Overlaps(S3("b", first), S3("b", second), false);
    }

    [Theory]
    [InlineData("a", "a/b")]
    [InlineData("a/", "a/b")]
    [InlineData("a", "a")]
    [InlineData(null, "a")]
    [InlineData("", "a")]
    [InlineData("/", "a")]
    public void A_prefix_that_holds_another_prefix_overlaps_it(string? first, string? second)
    {
        Overlaps(S3("b", first), S3("b", second), true);
    }

    [Fact]
    public void The_same_prefix_in_two_buckets_does_not_overlap_and_bucket_whitespace_is_ignored()
    {
        Overlaps(S3("one", "p"), S3("two", "p"), false);
        Overlaps(S3(" one ", "p"), S3("one", "p"), true);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(null, "   ")]
    [InlineData("", "https://s3.eu-west-1.amazonaws.com")]
    [InlineData(null, "s3.eu-west-1.amazonaws.com")]
    [InlineData("", "https://bucket.s3.cn-north-1.amazonaws.com.cn")]
    [InlineData("https://s3.us-east-1.amazonaws.com", "https://s3.cn-north-1.amazonaws.com.cn")]
    public void An_unset_endpoint_and_every_amazon_endpoint_reach_the_same_service(string? first, string? second)
    {
        Overlaps(S3("b", endpoint: first), S3("b", endpoint: second), true);
    }

    [Theory]
    [InlineData("minio.local", "https://minio.local")]
    [InlineData("minio.local:9000", "https://minio.local:9000")]
    [InlineData("http://minio.local:9000", "https://minio.local:9000")]
    [InlineData("https://MINIO.local:9000/", "https://minio.local:9000")]
    [InlineData("https://minio.local:9000/ceph/", "https://minio.local:9000/ceph")]
    public void Spellings_of_one_endpoint_reach_the_same_service(string first, string second)
    {
        Overlaps(S3("b", endpoint: first), S3("b", endpoint: second), true);
    }

    [Theory]
    [InlineData("https://minio.local:9000", "https://minio.local:9001")]
    [InlineData("https://minio.local", "https://other.local")]
    [InlineData("https://minio.local:9000/a", "https://minio.local:9000/b")]
    [InlineData("https://minio.local", "")]
    [InlineData("http://minio.local", "https://minio.local")]
    public void Different_endpoints_reach_different_services(string first, string second)
    {
        Overlaps(S3("b", endpoint: first), S3("b", endpoint: second), false);
    }

    [Fact]
    public void An_endpoint_that_is_not_a_url_is_compared_by_its_lowercase_text_without_a_trailing_slash()
    {
        Overlaps(S3("b", endpoint: "http://[Bad/"), S3("b", endpoint: "http://[bad"), true);
        Overlaps(S3("b", endpoint: "http://[bad"), S3("b", endpoint: "http://[worse"), false);
    }

    [Fact]
    public void A_filesystem_location_is_described_by_its_root()
    {
        ObjectStorageProviderLocations.Describe(Fs("/data/a")).Should().Contain("filesystem").And.Contain("/data/a");
    }

    [Fact]
    public void An_s3_location_is_described_by_bucket_endpoint_and_prefix_and_a_blank_endpoint_reads_as_the_default()
    {
        ObjectStorageProviderLocations.Describe(S3("my-bucket", "pre", "https://minio.local:9000"))
            .Should().Contain("S3").And.Contain("'my-bucket'").And.Contain("'https://minio.local:9000'").And.Contain("'pre'");
        foreach (var blank in new string?[] { null, "", "   " })
        {
            ObjectStorageProviderLocations.Describe(S3("my-bucket", "pre", blank)).Should().Contain("'default endpoint'");
        }

        ObjectStorageProviderLocations.Describe(S3("my-bucket", "pre", "minio")).Should().NotContain("default endpoint");
    }

    [Fact]
    public void The_database_is_described_as_the_database()
    {
        ObjectStorageProviderLocations.Describe(ObjectStorageProviderDefinition.BuiltInDatabase).Should().Contain("database");
    }
}
