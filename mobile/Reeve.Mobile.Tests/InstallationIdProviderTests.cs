using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Xunit;

namespace Reeve.Mobile.Tests;

public class InstallationIdProviderTests
{
    private sealed class FakeSecureStorage : ISecureTokenStorage
    {
        private readonly Dictionary<string, string> values = [];

        public bool FailWrites { get; set; }

        public bool FailReads { get; set; }

        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            if (FailWrites) throw new InvalidOperationException("secure storage unavailable");
            values[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(FailReads ? null : values.GetValueOrDefault(key));

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            values.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFallbackStore : IInstallationIdFallbackStore
    {
        public string? Value { get; set; }

        public bool FailWrites { get; set; }

        public Task<string?> GetInstallationIdAsync() => Task.FromResult(Value);

        public Task SetInstallationIdAsync(string installationId)
        {
            if (FailWrites) throw new InvalidOperationException("preferences unavailable");
            Value = installationId;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Mints_an_id_once_and_returns_the_same_value_afterwards()
    {
        var provider = new InstallationIdProvider(new FakeSecureStorage(), new FakeFallbackStore());

        var first = await provider.GetAsync();
        var second = await provider.GetAsync();

        first.Should().NotBeNullOrWhiteSpace();
        second.Should().Be(first);
    }

    [Fact]
    public async Task A_fresh_provider_reads_the_persisted_id_back()
    {
        var secure = new FakeSecureStorage();
        var fallback = new FakeFallbackStore();
        var minted = await new InstallationIdProvider(secure, fallback).GetAsync();

        var afterRestart = await new InstallationIdProvider(secure, fallback).GetAsync();

        afterRestart.Should().Be(minted);
    }

    [Fact]
    public async Task Falls_back_to_preferences_when_secure_storage_cannot_be_read()
    {
        var secure = new FakeSecureStorage();
        var fallback = new FakeFallbackStore();
        var minted = await new InstallationIdProvider(secure, fallback).GetAsync();

        secure.FailReads = true;
        var afterRestart = await new InstallationIdProvider(secure, fallback).GetAsync();

        afterRestart.Should().Be(minted, "the same id must come back from the fallback store");
    }

    [Fact]
    public async Task Recovers_once_storage_starts_working_again()
    {
        var secure = new FakeSecureStorage { FailWrites = true };
        var fallback = new FakeFallbackStore { FailWrites = true };
        var provider = new InstallationIdProvider(secure, fallback);

        (await provider.GetAsync()).Should().BeNull();

        secure.FailWrites = false;
        fallback.FailWrites = false;

        var recovered = await provider.GetAsync();
        recovered.Should().NotBeNullOrWhiteSpace();
        (await provider.GetAsync()).Should().Be(recovered, "and the recovered id must then stay stable");
    }

    [Fact]
    public async Task Returns_null_rather_than_a_throwaway_id_when_nothing_can_persist()
    {
        var secure = new FakeSecureStorage { FailWrites = true };
        var fallback = new FakeFallbackStore { FailWrites = true };

        var id = await new InstallationIdProvider(secure, fallback).GetAsync();

        id.Should().BeNull("an unpersisted GUID would mint a new presence device on every launch");
    }
}
