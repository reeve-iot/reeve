using AwesomeAssertions;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class StoredSecretMatchGuardTests
{
    [Fact]
    public void Allows_replacement_only_when_the_resolved_value_matches_the_stored_value_verbatim()
    {
        StoredSecretMatchGuard.Evaluate("  secret\n", "  secret\n").Should().Be(StoredSecretMatchOutcome.Match);
        StoredSecretMatchGuard.Evaluate("secret", " secret").Should().Be(StoredSecretMatchOutcome.Mismatch);
        StoredSecretMatchGuard.Evaluate("secret", "secret ").Should().Be(StoredSecretMatchOutcome.Mismatch);
    }

    [Fact]
    public void Refuses_when_the_current_value_is_not_a_stored_secret()
    {
        StoredSecretMatchGuard.Evaluate(null, "secret").Should().Be(StoredSecretMatchOutcome.NotStoredValue);
        StoredSecretMatchGuard.Evaluate("ref:vault:path#key", "secret").Should().Be(StoredSecretMatchOutcome.AlreadyReference);
    }

    [Fact]
    public void Does_not_include_secret_content_or_length_in_its_decision()
    {
        var shortSecret = StoredSecretMatchGuard.Evaluate("a", "b");
        var longSecret = StoredSecretMatchGuard.Evaluate("very-long-secret", "different-long-value");

        shortSecret.Should().Be(StoredSecretMatchOutcome.Mismatch);
        longSecret.Should().Be(StoredSecretMatchOutcome.Mismatch);
    }
}
