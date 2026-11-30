using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.RateLimiting;

public sealed class RateLimitingStorageOptionsTests
{
    private static IList<ValidationResult> Validate(RateLimitingStorageOptions options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void The_defaults_are_valid()
    {
        Validate(new RateLimitingStorageOptions()).Should().BeEmpty();
    }

    [Fact]
    public void KeyPrefix_rejects_special_characters()
    {
        var results = Validate(new RateLimitingStorageOptions { KeyPrefix = "bad prefix!" });

        results.Should().ContainSingle(r =>
            r.MemberNames.Contains(nameof(RateLimitingStorageOptions.KeyPrefix)));
    }
}
