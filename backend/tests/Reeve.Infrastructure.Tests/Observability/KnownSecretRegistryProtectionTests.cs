using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Observability;

public sealed class KnownSecretRegistryProtectionTests
{
    private const string SigningKey = "startup-jwt-signing-key-0123456789abcdef";

    [Fact]
    public void Startup_secret_survives_one_large_plugin_protect()
    {
        var registry = new KnownSecretRegistry(new KnownSecretRegistryOptions());
        registry.Register("Authentication:Jwt:SigningKey", SigningKey);
        var protector = new PluginInstanceDataProtector(new EphemeralDataProtectionProvider(), "acme.cloud", Guid.NewGuid(), registry);

        protector.Protect(Encoding.UTF8.GetBytes(new string('s', 40_000)));

        registry.Mask("key=" + SigningKey).Should().Be("key=***");
    }

    [Fact]
    public void Startup_secret_survives_a_day_of_hourly_jwt_rotation()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var registry = new KnownSecretRegistry(8, TimeSpan.FromHours(24), 20_000, clock);
        registry.Register("Authentication:Jwt:SigningKey", SigningKey);
        for (var hour = 0; hour < 25; hour++)
        {
            clock.Advance(TimeSpan.FromHours(1));
            registry.Register("plugin-oauth:x:access", $"eyJ{hour:D4}" + new string('a', 1500));
        }

        registry.Mask("key=" + SigningKey).Should().Be("key=***");
    }
}
