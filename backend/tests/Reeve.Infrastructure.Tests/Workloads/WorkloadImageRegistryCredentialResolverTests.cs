using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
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

    [Theory]
    [InlineData("registry.example.com:5000", true)]
    [InlineData("registry.example.com", false)]
    [InlineData("other-registry.example.com:5000", false)]
    public async Task The_fallback_credential_reaches_only_the_registry_its_scope_names(string scope, bool resolved)
    {
        var candidates = new[] { new RegistryCredentialCandidate($"{RegistryHost}/reeve/virtual-devices", CredentialId) };
        var store = new FakeCredentialStore { [CredentialId] = "test-pat-super-secret-token", Scope = CredentialScope.Parse(scope) };

        var credential = await Resolver(candidates, store).ResolveAsync(RegistryHost);

        (credential?.Token == "test-pat-super-secret-token").Should().Be(resolved);
        (credential is null).Should().Be(!resolved);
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

        public CredentialScope? Scope { get; init; }

        public Task<RepositoryTokenGrant> GetTokenAsync(Guid credentialId, Uri destination, CancellationToken cancellationToken = default)
        {
            Reads.Add(credentialId);
            if (Scope is { } scope && !scope.Authorizes(destination))
                return Task.FromResult(new RepositoryTokenGrant(null,
                    new RepositoryCredentialWithholding(credentialId, scope.Authority, CredentialScope.Describe(destination))));
            return Task.FromResult(new RepositoryTokenGrant(tokens.TryGetValue(credentialId, out var t) ? t : null, null));
        }

        public Task<RepositoryCredentialDto> CreateAsync(Guid userId, string host, string label, string plaintextToken, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<RepositoryCredentialDto>> ListAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task DeleteAsync(Guid userId, Guid credentialId, Reeve.Application.Configuration.CapabilityCaller caller = Reeve.Application.Configuration.CapabilityCaller.Actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
