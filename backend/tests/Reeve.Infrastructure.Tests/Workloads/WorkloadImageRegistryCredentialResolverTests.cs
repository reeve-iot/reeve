using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Repositories;
using Reeve.Infrastructure.Workloads;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadImageRegistryCredentialResolverTests
{
    private const string RegistryHost = "registry.example.com:5000";
    private static readonly Guid CredentialId = Guid.Parse("0ff1c1a1-0000-4000-8000-000000000001");

    private static WorkloadImageRegistryCredentialResolver Resolver(
        IReadOnlyList<RegistryCredentialCandidate> candidates, IRepositoryCredentialStore store)
        => new(new FixedCandidates(candidates), store, NullLogger<WorkloadImageRegistryCredentialResolver>.Instance);

    [Fact]
    public async Task Matching_host_returns_the_repository_token_as_a_credential()
    {
        var candidates = new[] { new RegistryCredentialCandidate($"{RegistryHost}/reeve/virtual-devices", CredentialId) };

        var store = new FakeCredentialStore { [CredentialId] = "test-pat-super-secret-token" };

        var credential = await Resolver(candidates, store).ResolveAsync(RegistryHost);

        credential.Should().NotBeNull();
        credential!.HostPattern.Should().Be(RegistryHost, "the credential is pinned to the exact image host");
        credential.Token.Should().Be("test-pat-super-secret-token");
        credential.Username.Should().Be("oauth2");
    }

    [Fact]
    public async Task Non_matching_host_returns_null_and_never_leaks_the_token()
    {
        var candidates = new[] { new RegistryCredentialCandidate($"{RegistryHost}/reeve/virtual-devices", CredentialId) };

        var store = new FakeCredentialStore { [CredentialId] = "test-pat-super-secret-token" };
        var resolver = Resolver(candidates, store);

        (await resolver.ResolveAsync("ghcr.io")).Should().BeNull();
        (await resolver.ResolveAsync("registry.example.com")).Should().BeNull();
        (await resolver.ResolveAsync("registry.example.com:6000")).Should().BeNull();
        (await resolver.ResolveAsync("evil-registry.example.com:5000")).Should().BeNull();
        store.Reads.Should().BeEmpty("the token is never even read for a non-matching host");
    }

    [Fact]
    public async Task Prefers_the_official_index_credential_when_two_enabled_repos_share_a_host()
    {
        var operatorCredential = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var candidates = new[]
        {
            new RegistryCredentialCandidate($"{RegistryHost}/operator/mirror", operatorCredential),
            new RegistryCredentialCandidate($"{RegistryHost}/reeve/virtual-devices", CredentialId),
        };

        var store = new FakeCredentialStore
        {
            [operatorCredential] = "test-pat-operator-token",
            [CredentialId] = "test-pat-official-index-token",
        };

        var credential = await Resolver(candidates, store).ResolveAsync(RegistryHost);

        credential.Should().NotBeNull();
        credential!.Token.Should().Be(
            "test-pat-official-index-token",
            "the official-index sentinel credential is preferred over a co-located operator repo");
    }

    [Fact]
    public async Task Empty_or_missing_token_returns_null()
    {
        var candidates = new[] { new RegistryCredentialCandidate($"{RegistryHost}/reeve/virtual-devices", CredentialId) };

        var store = new FakeCredentialStore { [CredentialId] = null };

        (await Resolver(candidates, store).ResolveAsync(RegistryHost)).Should().BeNull();
    }

    [Fact]
    public async Task A_user_colon_secret_token_pins_the_username()
    {
        var candidates = new[] { new RegistryCredentialCandidate($"{RegistryHost}/reeve/virtual-devices", CredentialId) };

        var store = new FakeCredentialStore { [CredentialId] = "deploy-token-user:deploy-token-secret" };

        var credential = await Resolver(candidates, store).ResolveAsync(RegistryHost);

        credential.Should().NotBeNull();
        credential!.Username.Should().Be("deploy-token-user");
        credential.Token.Should().Be("deploy-token-secret");
    }

    private sealed class FixedCandidates(IReadOnlyList<RegistryCredentialCandidate> candidates) : IRegistryCredentialCandidates
    {
        public Task<IReadOnlyList<RegistryCredentialCandidate>> ReadAsync(CancellationToken cancellationToken)
            => Task.FromResult(candidates);
    }

    private sealed class FakeCredentialStore : IRepositoryCredentialStore
    {
        private readonly Dictionary<Guid, string?> tokens = new();
        public List<Guid> Reads { get; } = new();

        public string? this[Guid id] { set => tokens[id] = value; }

        public Task<string?> GetTokenAsync(Guid credentialId, CancellationToken cancellationToken = default)
        {
            Reads.Add(credentialId);
            return Task.FromResult(tokens.TryGetValue(credentialId, out var t) ? t : null);
        }

        public Task<RepositoryCredentialDto> CreateAsync(Guid userId, string host, string label, string plaintextToken, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<RepositoryCredentialDto>> ListAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(Guid userId, Guid credentialId, CancellationToken cancellationToken = default, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor)
            => throw new NotSupportedException();
    }
}
