using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.Tests.Observability;

public sealed class KnownSecretMatcherTests
{
    [Fact]
    public void Masks_registered_value()
    {
        const string input = "bearer abcdefgh";
        const string secret = "abcdefgh";
        var matcher = new KnownSecretRegistry(minimumLength: 8);
        matcher.Register(secret);

        matcher.Mask(input).Should().Be("bearer ***");
    }

    [Fact]
    public void Masks_url_encoded_json_escaped_and_base64_forms()
    {
        var matcher = new KnownSecretRegistry(minimumLength: 8);
        matcher.Register("p@ssword-value");
        matcher.Register("p@ss word-value");
        matcher.Register("quote\"value");

        matcher.Mask("p%40ssword-value").Should().Be("***");
        matcher.Mask("p%40ss+word-value").Should().Be("***");
        matcher.Mask("quote\\\"value").Should().Be("***");
        matcher.Mask(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("p@ssword-value"))).Should().Be("***");
    }

    [Fact]
    public void Ignores_short_values_and_matches_overlaps()
    {
        var matcher = new KnownSecretRegistry(minimumLength: 8);
        matcher.Register("1234");
        matcher.Register("abcdefgh");
        matcher.Register("defghijk");

        matcher.Mask("1234 abcdefghijk").Should().Be("1234 ***");
    }

    [Fact]
    public void Keeps_rotated_value_for_retention_then_evicts_it()
    {
        var clock = new FakeTimeProvider();
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 10, clock);
        matcher.Register("setting:key", "abcdefgh");
        matcher.Register("setting:key", "ijklmnop");

        matcher.Mask("abcdefgh").Should().Be("***");
        clock.Advance(TimeSpan.FromHours(1));

        matcher.Mask("abcdefgh").Should().Be("abcdefgh");
        matcher.Mask("ijklmnop").Should().Be("***");
    }

    [Fact]
    public void Rotated_value_survives_an_expiry_sweep_until_its_retention_window_ends()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 10, clock);
        matcher.Register("setting:key", "abcdefgh");
        matcher.Register("setting:key", "ijklmnop");

        clock.Advance(TimeSpan.FromSeconds(31));
        matcher.Mask("abcdefgh").Should().Be("***");

        clock.Advance(TimeSpan.FromHours(1));
        matcher.Mask("abcdefgh").Should().Be("abcdefgh");
        matcher.Mask("ijklmnop").Should().Be("***");
    }

    [Fact]
    public void Does_not_register_short_replacement_but_retains_the_previous_value_temporarily()
    {
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 10, TimeProvider.System);
        matcher.Register("setting:key", "abcdefgh");
        matcher.Register("setting:key", "1234");

        matcher.Mask("abcdefgh").Should().Be("***");
        matcher.Mask("1234").Should().Be("1234");
    }

    [Fact]
    public void Keeps_unrotated_values_and_bounds_their_count()
    {
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 1, TimeProvider.System);
        matcher.Register("abcdefgh");
        matcher.Register("ijklmnop");

        matcher.Mask("abcdefgh").Should().Be("abcdefgh");
        matcher.Mask("ijklmnop").Should().Be("***");
    }

    [Fact]
    public async Task Masks_base64_secrets_at_each_alignment_in_basic_and_jwt_like_payloads()
    {
        const string secret = "secret@value-42";
        var matcher = new KnownSecretRegistry();
        matcher.Register(secret);
        foreach (var prefix in new[] { "", "a", "ab" })
        {
            var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(prefix + ":" + secret));
            var bytes = System.Text.Encoding.UTF8.GetBytes(prefix + secret + ".signature");
            var standard = Convert.ToBase64String(bytes);
            var url = standard.TrimEnd('=').Replace('+', '-').Replace('/', '_');
            matcher.Mask("Basic " + basic).Should().NotBe("Basic " + basic);
            matcher.Mask("header." + url + ".tail").Should().NotBe("header." + url + ".tail");
            matcher.Mask("header." + standard + ".tail").Should().NotBe("header." + standard + ".tail");
        }
        var input = new string('x', 2048);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 300; i++)
                matcher.Mask(input).Should().Be(input);
        })).ToArray();
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 250; i++)
                matcher.Register($"rotation-source-{i}", $"rotating-secret-value-{i}");
        });
        await Task.WhenAll(tasks.Append(writer));
    }

    [Fact]
    public void Masks_base64url_variant_when_base64_core_contains_slash()
    {
        const string secret = "????????";
        var matcher = new KnownSecretRegistry();
        matcher.Register(secret);
        var encodedPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret + "\0\0"));
        var base64Core = encodedPayload[..10];
        var base64UrlCore = base64Core.Replace('+', '-').Replace('/', '_');

        base64Core.Should().Contain("/");
        matcher.Mask(base64UrlCore).Should().Be("***");
    }

    [Fact]
    public void Masks_suffix_prefix_adjacent_and_non_ascii_matches_and_preserves_empty_input_identity()
    {
        var matcher = new KnownSecretRegistry();
        matcher.Register("abcdefghij");
        matcher.Register("bcdefghi");
        matcher.Register("secret-one");
        matcher.Register("secret-two");
        matcher.Register("pässwörd-秘密");
        matcher.Mask("abcdefghiQ").Should().Be("a***Q");
        matcher.Mask("abcdefghij").Should().Be("***");
        matcher.Mask("secret-one secret-two").Should().Be("*** ***");
        matcher.Mask("pässwörd-秘密").Should().Be("***");
        var empty = string.Empty;
        ReferenceEquals(matcher.Mask(empty), empty).Should().BeTrue();
    }

    [Fact]
    public void Source_keyed_current_values_are_not_evicted_by_the_observed_pool_limit()
    {
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 1, TimeProvider.System);
        matcher.Register("old-source", "old-secret-value");
        matcher.Register("new-source", "new-secret-value");
        matcher.Mask("old-secret-value").Should().Be("***");
        matcher.Mask("new-secret-value").Should().Be("***");
    }

    [Fact]
    public void Observed_values_are_evicted_by_the_estimated_memory_budget()
    {
        var matcher = new KnownSecretRegistry(new KnownSecretRegistryOptions
        {
            MinimumLength = 8,
            MaximumValues = 1_000,
            MaximumMemoryBytes = 500_000
        });
        matcher.RegisterPermanent("permanent-secret");
        for (var i = 0; i < 80; i++)
            matcher.Register($"s{i:D7}");

        matcher.Mask("s0000000").Should().Be("s0000000");
        matcher.Mask("s0000079").Should().Be("***");
        matcher.Mask("permanent-secret").Should().Be("***");
    }

    [Fact]
    public void Observed_pool_uses_lru_order_and_refreshes_a_value_when_registered_again()
    {
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 2, TimeProvider.System);
        matcher.Register("first-secret");
        matcher.Register("second-secret");
        matcher.Register("first-secret");
        matcher.Register("third-secret");
        matcher.RegisterPermanent("permanent-secret");

        matcher.Mask("first-secret").Should().Be("***");
        matcher.Mask("second-secret").Should().Be("second-secret");
        matcher.Mask("third-secret").Should().Be("***");
        matcher.Mask("permanent-secret").Should().Be("***");
    }

    [Fact]
    public void Values_already_owned_by_permanent_or_source_registration_do_not_enter_observed_pool()
    {
        var matcher = new KnownSecretRegistry(8, TimeSpan.FromHours(1), 1, TimeProvider.System);
        matcher.RegisterPermanent("permanent-secret");
        matcher.Register("source", "source-secret-value");

        matcher.Register("permanent-secret");
        matcher.Register("source-secret-value");
        matcher.Register("other-secret-value");

        matcher.Mask("permanent-secret").Should().Be("***");
        matcher.Mask("source-secret-value").Should().Be("***");
        matcher.Mask("other-secret-value").Should().Be("***");
    }

    [Fact]
    public void Oversized_observed_value_is_skipped_without_removing_protected_entries()
    {
        var registry = new KnownSecretRegistry(new KnownSecretRegistryOptions { MaximumObservedValueBytes = 16 });
        registry.RegisterPermanent("startup-signing-key-value");
        registry.Register("setting:current", "current-source-secret");
        registry.Register("observed-secret");

        registry.Register(new string('x', 17));

        registry.Mask("key=startup-signing-key-value").Should().Be("key=***");
        registry.Mask("current-source-secret").Should().Be("***");
        registry.Mask("observed-secret").Should().Be("***");
        registry.Mask(new string('x', 17)).Should().Be(new string('x', 17));
    }
}
