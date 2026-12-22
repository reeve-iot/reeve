using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class CachedSecretResolverTests
{
    [Fact]
    public async Task Refresh_reports_changed_values_for_the_references_already_in_use()
    {
        var value = "first-secret-value";
        var inner = Substitute.For<ISecretResolver>();
        inner.ResolveAsync("vault:app/key#token", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new SecretValue(value, "1")));
        var registry = new KnownSecretRegistry();
        var cached = new CachedSecretResolver(inner, registry, new NullSecretResolutionFailureAuditor());

        var initial = await cached.ResolveAsync("vault:app/key#token");
        registry.Mask("before:first-secret-value:after").Should().Be("before:***:after");
        value = "second-secret-value";
        var refreshed = await cached.RefreshAsync(["vault:app/key#token"]);

        initial.Value.Should().Be("first-secret-value");
        refreshed.ChangedReferences.Should().Contain("vault:app/key#token");
        (await cached.ResolveAsync("vault:app/key#token")).Value.Should().Be("second-secret-value");
        registry.Mask("old:first-secret-value new:second-secret-value")
            .Should().Be("old:*** new:***");
    }

    [Fact]
    public async Task Failed_reference_resolution_does_not_register_a_value()
    {
        var inner = Substitute.For<ISecretResolver>();
        inner.ResolveAsync("vault:app/key#token", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline")));
        var registry = new KnownSecretRegistry();
        var cached = new CachedSecretResolver(inner, registry, new NullSecretResolutionFailureAuditor());

        await FluentActions.Awaiting(() => cached.ResolveAsync("vault:app/key#token"))
            .Should().ThrowAsync<SecretProviderException>();
        registry.Mask("offline-secret-value").Should().Be("offline-secret-value");
    }

    [Fact]
    public async Task Read_uses_the_last_good_value_during_an_outage_without_another_provider_read()
    {
        var inner = Substitute.For<ISecretResolver>();
        inner.ResolveAsync("vault:app/key#token", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue("cached-secret")));
        var cached = new CachedSecretResolver(inner, new KnownSecretRegistry(), new NullSecretResolutionFailureAuditor());

        (await cached.ResolveAsync("vault:app/key#token")).Value.Should().Be("cached-secret");
        inner.ClearReceivedCalls();
        (await cached.ResolveAsync("vault:app/key#token")).Value.Should().Be("cached-secret");

        await inner.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }
}
