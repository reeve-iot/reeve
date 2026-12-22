using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestTriggerConfigProtector
{
    public static TriggerConfigProtector Instance { get; } = new(
        new EphemeralDataProtectionProvider(), NullLogger<TriggerConfigProtector>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
}
