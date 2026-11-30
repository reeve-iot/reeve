using AwesomeAssertions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests;

public sealed class PasswordHasherTests
{
    [Fact]
    public void HashPassword_creates_hash_that_can_be_verified()
    {
        var hasher = new Pbkdf2PasswordHasher();

        var hash = hasher.HashPassword("Secret!123");

        hash.Should().StartWith("v1.");
        hasher.VerifyPassword("Secret!123", hash).Should().BeTrue();
        hasher.VerifyPassword("Wrong!123", hash).Should().BeFalse();
    }

    [Fact]
    public void VerifyPassword_returns_false_for_invalid_hash_format()
    {
        var hasher = new Pbkdf2PasswordHasher();

        hasher.VerifyPassword("Secret!123", "invalid").Should().BeFalse();
        hasher.VerifyPassword("Secret!123", "v1.invalid.salt.hash").Should().BeFalse();
    }

    [Fact]
    public void HashPassword_throws_for_blank_password()
    {
        var hasher = new Pbkdf2PasswordHasher();
        var action = () => hasher.HashPassword(" ");

        action.Should().Throw<ArgumentException>();
    }
}
