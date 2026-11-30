using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests.Workloads;

public sealed class WorkloadTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);

    private const string ValidHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ValidPrefix = "rwt_ab12";

    [Fact]
    public void Create_populates_fields_and_defaults_expiry_revoked_to_null()
    {
        var id = Guid.NewGuid();
        var instanceId = Guid.NewGuid();

        var token = WorkloadToken.Create(id, instanceId, ValidHash, ValidPrefix, Now);

        token.Id.Should().Be(id);
        token.InstanceId.Should().Be(instanceId);
        token.TokenHash.Should().Be(ValidHash);
        token.Prefix.Should().Be(ValidPrefix);
        token.CreatedAtUtc.Should().Be(Now);
        token.ExpiresAtUtc.Should().BeNull();
        token.RevokedAtUtc.Should().BeNull();
    }

    [Fact]
    public void Create_rejects_empty_instance_id()
    {
        var act = () => WorkloadToken.Create(Guid.NewGuid(), Guid.Empty, ValidHash, ValidPrefix, Now);

        act.Should().Throw<ArgumentException>().WithParameterName("instanceId");
    }

    [Fact]
    public void Create_rejects_empty_id()
    {
        var act = () => WorkloadToken.Create(Guid.Empty, Guid.NewGuid(), ValidHash, ValidPrefix, Now);

        act.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tooshort")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    public void Create_rejects_hash_that_is_not_64_chars(string badHash)
    {
        var act = () => WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), badHash, ValidPrefix, Now);

        act.Should().Throw<ArgumentException>().WithParameterName("tokenHash");
    }

    [Theory]
    [InlineData("rwt_")]
    [InlineData("rwt_abcd1")]
    public void Create_rejects_prefix_that_is_not_8_chars(string badPrefix)
    {
        var act = () => WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, badPrefix, Now);

        act.Should().Throw<ArgumentException>().WithParameterName("prefix");
    }

    [Fact]
    public void Create_rejects_expiry_at_or_before_creation()
    {
        var act = () => WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now, expiresAtUtc: Now);

        act.Should().Throw<ArgumentException>().WithParameterName("expiresAtUtc");
    }

    [Fact]
    public void IsActive_true_for_fresh_non_expiring_token()
    {
        var token = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now);

        token.IsActive(Now).Should().BeTrue();
    }

    [Fact]
    public void IsActive_false_after_expiry_instant()
    {
        var token = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now, expiresAtUtc: Now.AddHours(1));

        token.IsActive(Now.AddMinutes(59)).Should().BeTrue();
        token.IsActive(Now.AddHours(1)).Should().BeFalse();
        token.IsActive(Now.AddHours(2)).Should().BeFalse();
    }

    [Fact]
    public void IsActive_false_once_revoked_even_before_expiry()
    {
        var token = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now, expiresAtUtc: Now.AddDays(30));

        token.Revoke(Now.AddMinutes(5));

        token.IsActive(Now.AddMinutes(6)).Should().BeFalse();
    }

    [Fact]
    public void Revoke_is_idempotent_first_timestamp_wins()
    {
        var token = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now);
        var first = Now.AddMinutes(5);

        token.Revoke(first);
        token.Revoke(Now.AddMinutes(10));

        token.RevokedAtUtc.Should().Be(first);
    }

    [Fact]
    public void IsNearExpiry_true_only_inside_window()
    {
        var window = TimeSpan.FromMinutes(10);
        var token = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now, expiresAtUtc: Now.AddHours(1));

        token.IsNearExpiry(Now.AddMinutes(49), window).Should().BeFalse();
        token.IsNearExpiry(Now.AddMinutes(50), window).Should().BeTrue();
        token.IsNearExpiry(Now.AddMinutes(55), window).Should().BeTrue();
    }

    [Fact]
    public void IsNearExpiry_false_for_non_expiring_token()
    {
        var token = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now);

        token.IsNearExpiry(Now.AddYears(10), TimeSpan.FromDays(365)).Should().BeFalse();
    }

    [Fact]
    public void IsNearExpiry_false_for_already_expired_or_revoked_token()
    {
        var expired = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now, expiresAtUtc: Now.AddMinutes(1));
        expired.IsNearExpiry(Now.AddMinutes(2), TimeSpan.FromMinutes(10)).Should().BeFalse();

        var revoked = WorkloadToken.Create(Guid.NewGuid(), Guid.NewGuid(), ValidHash, ValidPrefix, Now, expiresAtUtc: Now.AddHours(1));
        revoked.Revoke(Now.AddMinutes(5));
        revoked.IsNearExpiry(Now.AddMinutes(55), TimeSpan.FromMinutes(10)).Should().BeFalse();
    }
}
