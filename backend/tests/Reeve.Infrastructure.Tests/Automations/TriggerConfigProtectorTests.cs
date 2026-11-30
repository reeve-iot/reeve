using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerConfigProtectorTests
{
    private static TriggerConfigProtector Create(IDataProtectionProvider? provider = null) =>
        new(provider ?? new EphemeralDataProtectionProvider(),
            new TriggerPluginRegistry([new WebhookTriggerPluginFactory(Substitute.For<IWebhookTriggerService>())], []),
            NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());

    private const string Plain = """{"webhookId":"hook-1","secret":"hunter2-secret"}""";

    [Fact]
    public void A_stored_secret_is_not_plaintext_and_round_trips()
    {
        var protector = Create();

        var stored = protector.ProtectNew("Webhook", Plain);

        stored.Should().NotContain("hunter2-secret");
        stored.Should().Contain("hook-1", "only the Sensitive field is encrypted");
        protector.Unprotect("Webhook", stored).Should().Be(Plain);
    }

    [Fact]
    public void Protecting_a_stored_value_again_keeps_the_same_secret()
    {
        var protector = Create();
        var stored = protector.ProtectNew("Webhook", Plain);

        protector.ProtectEdited(Guid.NewGuid(), "Webhook", stored, stored).Should().Be(stored, "an edit restores the stored ciphertext, which must not be wrapped twice");
    }

    [Fact]
    public void A_plaintext_row_written_before_encryption_still_reads_as_its_secret()
    {
        Create().Unprotect("Webhook", Plain).Should().Be(Plain);
    }

    [Fact]
    public void A_secret_that_cannot_be_decrypted_never_reads_as_no_secret_or_as_its_ciphertext()
    {
        var stored = Create().ProtectNew("Webhook", Plain);

        var read = Create().Unprotect("Webhook", stored);

        using var doc = System.Text.Json.JsonDocument.Parse(read);
        var secret = doc.RootElement.GetProperty("secret").GetString();
        secret.Should().NotBeNullOrEmpty("a missing secret would let every caller in");
        stored.Should().NotContain(secret!);
        secret.Should().NotStartWith("enc:", "the ciphertext must not double as the password");
    }

    [Fact]
    public void ProtectNew_encrypts_a_new_secret_that_starts_with_the_envelope_prefix()
    {
        var protector = Create();
        const string config = """{"webhookId":"hook-1","secret":"enc:user-entered-value"}""";

        var stored = protector.ProtectNew("Webhook", config);

        stored.Should().NotContain("enc:user-entered-value");
        protector.Unprotect("Webhook", stored).Should().Contain("enc:user-entered-value");
    }

    [Fact]
    public void An_unreadable_envelope_fails_closed_and_the_log_names_the_trigger_but_never_the_secret()
    {
        var logger = new CapturingLogger<TriggerConfigProtector>();
        var registry = new TriggerPluginRegistry([new WebhookTriggerPluginFactory(Substitute.For<IWebhookTriggerService>())], []);
        var protector = new TriggerConfigProtector(new EphemeralDataProtectionProvider(), registry, logger, new KnownSecretRegistry());
        const string plaintextSecret = "enc:plaintext-secret";

        var triggerId = Guid.NewGuid();

        var read = protector.Unprotect("Webhook", $$"""{"webhookId":"hook-plain","secret":"{{plaintextSecret}}"}""", triggerId);

        read.Should().NotContain(plaintextSecret);
        logger.Messages.Should().ContainSingle(message => message.Contains(triggerId.ToString(), StringComparison.Ordinal)
            && message.Contains("Webhook", StringComparison.Ordinal));
        logger.Messages.Should().NotContain(message => message.Contains(plaintextSecret, StringComparison.Ordinal));
    }

    [Fact]
    public void Editing_a_trigger_with_an_unreadable_stored_secret_requires_reentry()
    {
        var original = Create().ProtectNew("Webhook", Plain);
        var otherKeyRing = Create();
        var edit = System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject();
        edit["webhookId"] = "renamed-hook";

        var triggerId = Guid.NewGuid();
        var act = () => otherKeyRing.ProtectEdited(triggerId, "Webhook", edit.ToJsonString(), original);

        var error = act.Should().Throw<ArgumentException>().Which;
        error.Message.Should().Contain(triggerId.ToString()).And.Contain("Webhook").And.Contain("Re-enter the secret");
        error.Message.Should().NotContain("hunter2-secret");
    }

    [Fact]
    public void Protector_can_be_activated_by_constructor_injection()
    {
        var registry = new TriggerPluginRegistry(
            [new WebhookTriggerPluginFactory(Substitute.For<IWebhookTriggerService>())], []);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton(registry);
        services.AddSingleton<IKnownSecretRegistry>(new KnownSecretRegistry());
        services.AddSingleton<Func<TriggerPluginRegistry>>(provider =>
            () => provider.GetRequiredService<TriggerPluginRegistry>());
        services.AddSingleton<TriggerConfigProtector>();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<TriggerConfigProtector>().Should().NotBeNull();
    }

    [Fact]
    public void A_configuration_without_a_secret_is_returned_untouched()
    {
        const string json = """{"webhookId":"hook-1"}""";
        var protector = Create();

        protector.ProtectNew("Webhook", json).Should().BeSameAs(json);
        protector.Unprotect("Webhook", json).Should().BeSameAs(json);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
