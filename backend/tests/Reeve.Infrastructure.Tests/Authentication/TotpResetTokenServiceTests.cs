using AwesomeAssertions;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class TotpResetTokenServiceTests
{
    private readonly InMemoryTotpResetTokenService _sut = new();

    [Fact]
    public async Task IssueResetTokenAsync_returns_non_empty_url_safe_token()
    {
        var adminId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = await _sut.IssueResetTokenAsync(userId, adminId);

        token.Should().NotBeNullOrWhiteSpace();
        token.Should().MatchRegex("^[A-Za-z0-9_-]+$",
            "token must be URL-safe to embed in a path segment");
    }

    [Fact]
    public async Task ResolveAndConsumeAsync_returns_correct_payload()
    {
        var adminId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = await _sut.IssueResetTokenAsync(userId, adminId);
        var resolution = await _sut.ResolveAndConsumeAsync(token);

        resolution.TargetUserId.Should().Be(userId);
        resolution.IssuedByAdminId.Should().Be(adminId);
        resolution.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ResolveAndConsumeAsync_throws_on_unknown_token()
    {
        var act = async () => await _sut.ResolveAndConsumeAsync("non-existent-token");

        await act.Should().ThrowAsync<TotpResetTokenInvalidException>();
    }

    [Fact]
    public async Task ResolveAndConsumeAsync_is_single_use()
    {
        var token = await _sut.IssueResetTokenAsync(Guid.NewGuid(), Guid.NewGuid());

        await _sut.ResolveAndConsumeAsync(token);

        var act = async () => await _sut.ResolveAndConsumeAsync(token);
        await act.Should().ThrowAsync<TotpResetTokenInvalidException>(
            "a reset token must be single-use to prevent replay attacks");
    }

    [Fact]
    public async Task ResolveAndConsumeAsync_throws_on_expired_token()
    {
        var service = new InMemoryTotpResetTokenService(overrideTtl: TimeSpan.FromMilliseconds(-1));

        var token = await service.IssueResetTokenAsync(Guid.NewGuid(), Guid.NewGuid());

        var act = async () => await service.ResolveAndConsumeAsync(token);
        await act.Should().ThrowAsync<TotpResetTokenInvalidException>(
            "an expired token must be rejected");
    }
}

internal sealed class InMemoryTotpResetTokenService(TimeSpan? overrideTtl = null) : ITotpResetTokenService
{
    private readonly Dictionary<string, (Guid TargetUserId, Guid AdminId, DateTimeOffset ExpiresAt)> _store = new();
    private readonly TimeSpan _ttl = overrideTtl ?? TimeSpan.FromMinutes(30);

    public Task<string> IssueResetTokenAsync(Guid targetUserId, Guid issuedByAdminId, CancellationToken cancellationToken = default)
    {
        var raw = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(raw)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        _store[token] = (targetUserId, issuedByAdminId, DateTimeOffset.UtcNow.Add(_ttl));
        return Task.FromResult(token);
    }

    public Task<TotpResetTokenResolution> ResolveAndConsumeAsync(string token, CancellationToken cancellationToken = default)
    {
        if (!_store.TryGetValue(token, out var entry))
        {
            throw new TotpResetTokenInvalidException();
        }
        _store.Remove(token);
        if (entry.ExpiresAt < DateTimeOffset.UtcNow)
        {
            throw new TotpResetTokenInvalidException();
        }
        return Task.FromResult(new TotpResetTokenResolution(entry.TargetUserId, entry.AdminId, entry.ExpiresAt));
    }
}
