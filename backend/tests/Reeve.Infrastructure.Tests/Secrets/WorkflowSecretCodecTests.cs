using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Secrets;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Secrets;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class WorkflowSecretCodecTests
{
    private const string Reference = "ref:vault:app/key#value";
    private static readonly Guid WorkflowA = Guid.NewGuid();
    private static readonly Guid WorkflowB = Guid.NewGuid();

    private readonly Guid userId = Guid.NewGuid();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly IKnownSecretRegistry knownSecrets = Substitute.For<IKnownSecretRegistry>();
    private readonly IAuditWriteConfirmation audit = Substitute.For<IAuditWriteConfirmation>();
    private readonly ISecretResolver inner = Substitute.For<ISecretResolver>();
    private readonly CollectingLogger logger = new();
    private readonly SecretReferenceOptions referenceOptions = new();
    private readonly IDataProtectionProvider keyRing = new EphemeralDataProtectionProvider();
    private WorkflowSecretCodec? codec;

    private WorkflowSecretCodec Codec => codec ??= Build(providers: true);

    private WorkflowSecretCodec Build(bool providers)
    {
        var registry = providers ? Registry() : new SecretProviderRegistry([]);
        var services = new ServiceCollection().AddSingleton(audit).BuildServiceProvider();
        var resolver = new CachedSecretResolver(inner, knownSecrets,
            new SecretResolutionFailureAuditor(services.GetRequiredService<IServiceScopeFactory>()));
        var monitor = Substitute.For<IOptionsMonitor<SecretReferenceOptions>>();
        monitor.CurrentValue.Returns(referenceOptions);
        return new WorkflowSecretCodec(keyRing, registry, resolver, knownSecrets, authorization, monitor, logger);
    }

    private static ISecretProviderRegistry Registry()
    {
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.SupportsVersions.Returns(true);
        return new SecretProviderRegistry([provider]);
    }

    private static WorkflowSecretSite Site(Guid workflowId, string key = "Authorization") =>
        new(workflowId, "", "http1", "Headers", key);

    private WorkflowSecretSave Save() => new(userId, WorkflowA, WorkflowDefinitionOrigin.Edited);

    private void Denied() =>
        authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PermissionDeniedException(PermissionCodes.SecretsBind)));

    [Theory]
    [InlineData("enc:CfDJ8abc", WorkflowSecretForm.Protected)]
    [InlineData("ref:vault:app/key#value", WorkflowSecretForm.Reference)]
    [InlineData("Bearer abc", WorkflowSecretForm.Plain)]
    [InlineData("", WorkflowSecretForm.Plain)]
    [InlineData("ENC:abc", WorkflowSecretForm.Plain)]
    public void Classification_is_by_prefix(string value, WorkflowSecretForm expected) =>
        Codec.Classify(value).Should().Be(expected);

    [Fact]
    public async Task A_reference_is_admitted_for_a_user_who_may_bind_inside_the_allowed_prefixes()
    {
        await Codec.AdmitReferencesAsync(Save(), [Reference], [], default);

        await authorization.Received(1).EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reference_is_refused_without_secrets_bind()
    {
        Denied();

        var act = async () => await Codec.AdmitReferencesAsync(Save(), [Reference], [], default);

        (await act.Should().ThrowAsync<WorkflowSecretRefusedException>()).Which.Message.Should().Contain("secrets.bind");
    }

    [Fact]
    public async Task Dropping_a_stored_reference_needs_secrets_bind_as_unbinding_a_plugin_field_does()
    {
        Denied();

        var act = async () => await Codec.AdmitReferencesAsync(Save(), [], [Reference], default);

        await act.Should().ThrowAsync<WorkflowSecretRefusedException>();
    }

    [Theory]
    [InlineData("ref:vault:other/key#value")]
    [InlineData("ref:missing:app/key#value")]
    [InlineData("ref:not-a-reference")]
    [InlineData("ref:vault:app/key#value@v2")]
    public async Task A_reference_outside_the_allowed_prefixes_or_malformed_is_refused(string reference)
    {
        var act = async () => await Codec.AdmitReferencesAsync(Save(), [reference], [], default);

        await act.Should().ThrowAsync<WorkflowSecretRefusedException>();
    }

    [Fact]
    public async Task One_bad_reference_among_good_ones_refuses_the_save()
    {
        var act = async () => await Codec.AdmitReferencesAsync(Save(), [Reference, "ref:vault:other/key#value"], [], default);

        await act.Should().ThrowAsync<WorkflowSecretRefusedException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_bad_reference_refuses_the_save_wherever_it_stands_among_the_bound(int badAt)
    {
        var bound = new List<string> { Reference, Reference, Reference };
        bound[badAt] = "ref:vault:other/key#value";

        var act = async () => await Codec.AdmitReferencesAsync(Save(), bound, [], default);

        await act.Should().ThrowAsync<WorkflowSecretRefusedException>();
    }

    [Fact]
    public async Task A_stored_reference_outside_todays_prefixes_can_still_be_dropped_by_a_user_who_may_bind()
    {
        await Codec.AdmitReferencesAsync(Save(), [], ["ref:vault:other/key#value", "ref:gone:app/key#value"], default);

        await authorization.Received(1).EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_names_no_part_of_a_pasted_value()
    {
        var act = async () => await Codec.AdmitReferencesAsync(Save(), ["ref:vault:other/hunter2#value"], [], default);

        (await act.Should().ThrowAsync<WorkflowSecretRefusedException>()).Which.Message.Should().NotContain("hunter2");
    }

    [Fact]
    public async Task A_protected_value_reveals_in_its_own_workflow_and_not_in_another()
    {
        var stored = await Codec.ProtectAsync(Site(WorkflowA), "Bearer token-a", default);

        stored.Should().StartWith("enc:").And.NotContain("token-a");
        (await Codec.RevealAsync(Site(WorkflowA), stored, default)).Should().Be("Bearer token-a");
        var act = async () => await Codec.RevealAsync(Site(WorkflowB), stored, default);
        await act.Should().ThrowAsync<WorkflowSecretUnresolvedException>();
    }

    [Fact]
    public async Task Protecting_an_enc_value_from_another_workflow_protects_that_text_it_never_passes_it_through()
    {
        var fromA = await Codec.ProtectAsync(Site(WorkflowA), "token-a", default);

        var inB = await Codec.ProtectAsync(Site(WorkflowB), fromA, default);

        inB.Should().NotBe(fromA);
        (await Codec.RevealAsync(Site(WorkflowB), inB, default)).Should().Be(fromA);
        (await Codec.RevealAsync(Site(WorkflowB), inB, default)).Should().NotBe("token-a");
    }

    [Fact]
    public async Task A_value_that_is_not_ciphertext_does_not_reveal_and_the_log_holds_neither_value()
    {
        var act = async () => await Codec.RevealAsync(Site(WorkflowA), "enc:not-really-ciphertext-xyz", default);

        await act.Should().ThrowAsync<WorkflowSecretUnresolvedException>();
        logger.Text.Should().NotContain("not-really-ciphertext-xyz");
    }

    [Fact]
    public async Task A_plain_value_has_nothing_to_reveal()
    {
        var act = async () => await Codec.RevealAsync(Site(WorkflowA), "Bearer abc", default);

        await act.Should().ThrowAsync<WorkflowSecretUnresolvedException>();
    }

    [Fact]
    public async Task With_require_references_on_a_protected_value_is_refused_and_a_reference_passes()
    {
        referenceOptions.RequireReferences = true;

        var protect = async () => await Codec.ProtectAsync(Site(WorkflowA), "token", default);

        await protect.Should().ThrowAsync<WorkflowSecretRefusedException>();
        await Codec.AdmitReferencesAsync(Save(), [Reference], [], default);
    }

    [Fact]
    public async Task With_require_references_on_but_no_provider_configured_a_value_is_still_protected()
    {
        referenceOptions.RequireReferences = true;

        var stored = await Build(providers: false).ProtectAsync(Site(WorkflowA), "token", default);

        stored.Should().StartWith("enc:");
    }

    [Fact]
    public async Task A_revealed_value_is_registered_under_its_site_key()
    {
        var site = new WorkflowSecretSite(WorkflowA, "loop/Body", "http1", "Headers", "Authorization");

        await Codec.RevealAsync(site, await Codec.ProtectAsync(site, "token-a", default), default);

        knownSecrets.Received(1).Register($"workflow:{WorkflowA:D}:loop/Body:http1:Authorization", "token-a");
    }

    [Fact]
    public async Task A_reference_reveals_through_the_resolver_and_registers_under_the_site_key()
    {
        inner.ResolveAsync("vault:app/key#value", Arg.Any<CancellationToken>()).Returns(new SecretValue("s3cret"));

        var revealed = await Codec.RevealAsync(Site(WorkflowA), Reference, default);

        revealed.Should().Be("s3cret");
        knownSecrets.Received(1).Register($"workflow:{WorkflowA:D}::http1:Authorization", "s3cret");
    }

    [Fact]
    public async Task A_reference_revealed_twice_asks_the_provider_once()
    {
        inner.ResolveAsync("vault:app/key#value", Arg.Any<CancellationToken>()).Returns(new SecretValue("s3cret"));

        await Codec.RevealAsync(Site(WorkflowA), Reference, default);
        var again = await Codec.RevealAsync(Site(WorkflowA), Reference, default);

        again.Should().Be("s3cret");
        await inner.Received(1).ResolveAsync("vault:app/key#value", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reference_that_does_not_resolve_is_unresolved_and_audited_by_the_resolver_once_per_episode()
    {
        audit.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        inner.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(SecretProviderFailureKind.NotFound, "no value"));

        for (var run = 0; run < 2; run++)
        {
            var act = async () => await Codec.RevealAsync(Site(WorkflowA), Reference, default);
            await act.Should().ThrowAsync<WorkflowSecretUnresolvedException>();
        }

        await audit.Received(1).TryWriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"
                && System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Contains("vault:app/key#value")),
            Arg.Any<CancellationToken>());
        knownSecrets.DidNotReceive().Register(Arg.Is<string>(key => key.StartsWith("workflow:", StringComparison.Ordinal)), Arg.Any<string?>());
    }

    private sealed class CollectingLogger : ILogger<WorkflowSecretCodec>
    {
        private readonly List<string> lines = [];

        public string Text => string.Join('\n', lines);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception) + (exception is null ? "" : "\n" + exception));
    }
}
