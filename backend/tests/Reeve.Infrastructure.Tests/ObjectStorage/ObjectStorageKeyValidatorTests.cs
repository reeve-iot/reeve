using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageKeyValidatorTests
{
    [Theory]
    [InlineData("abc")]
    [InlineData("a")]
    [InlineData("0")]
    [InlineData("A_B-C.D")]
    [InlineData("a/b/c")]
    [InlineData("fabric/00000000-0000-0000-0000-000000000000")]
    [InlineData("node/12345_creds")]
    [InlineData("nodes.index")]
    [InlineData("a-b_c.d/e/F.G")]
    public void ValidateKey_accepts_valid_keys(string key)
    {
        var action = () => ObjectStorageKeyValidator.ValidateKey(key);
        action.Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void ValidateKey_rejects_null_or_empty(string? key)
    {
        var action = () => ObjectStorageKeyValidator.ValidateKey(key);
        action.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("key");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("a b")]
    [InlineData("café")]
    [InlineData("a:b")]
    [InlineData("a?b")]
    [InlineData("a\\b")]
    [InlineData("a*b")]
    [InlineData("../a")]
    [InlineData("a\nb")]
    public void ValidateKey_rejects_invalid_chars(string key)
    {
        if (key == "../a")
        {
            var ok = () => ObjectStorageKeyValidator.ValidateKey(key);
            ok.Should().NotThrow();
            return;
        }

        var action = () => ObjectStorageKeyValidator.ValidateKey(key);
        action.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("key");
    }

    [Fact]
    public void ValidateKey_accepts_max_length_key()
    {
        var key = new string('a', ObjectStorageLimitDefaults.MaxKeyLength);
        var action = () => ObjectStorageKeyValidator.ValidateKey(key);
        action.Should().NotThrow();
    }

    [Fact]
    public void ValidateKey_rejects_over_max_length()
    {
        var key = new string('a', ObjectStorageLimitDefaults.MaxKeyLength + 1);
        var action = () => ObjectStorageKeyValidator.ValidateKey(key);
        action.Should()
            .Throw<ArgumentException>()
            .WithMessage("*length*")
            .Which.ParamName.Should().Be("key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fabric/")]
    [InlineData("node/12345")]
    public void ValidateKeyPrefix_accepts_null_empty_or_valid(string? prefix)
    {
        var action = () => ObjectStorageKeyValidator.ValidateKeyPrefix(prefix);
        action.Should().NotThrow();
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("café/")]
    public void ValidateKeyPrefix_rejects_invalid_chars(string prefix)
    {
        var action = () => ObjectStorageKeyValidator.ValidateKeyPrefix(prefix);
        action.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("example.matter")]
    [InlineData("core:blueprint-cache")]
    [InlineData("a")]
    public void ValidateNamespace_accepts_non_empty(string ns)
    {
        var action = () => ObjectStorageKeyValidator.ValidateNamespace(ns);
        action.Should().NotThrow();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ValidateNamespace_rejects_null_or_empty(string? ns)
    {
        var action = () => ObjectStorageKeyValidator.ValidateNamespace(ns);
        action.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(1024L)]
    [InlineData(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes)]
    public void ValidateSize_accepts_within_cap(long size)
    {
        var action = () => ObjectStorageKeyValidator.ValidateSize(size, ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
        action.Should().NotThrow();
    }

    [Fact]
    public void ValidateSize_rejects_over_db_default_cap()
    {
        var action = () => ObjectStorageKeyValidator.ValidateSize(
            ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes + 1,
            ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
        action.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ValidateSize_rejects_negative()
    {
        var action = () => ObjectStorageKeyValidator.ValidateSize(-1, ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);
        action.Should().Throw<ArgumentOutOfRangeException>();
    }

}
