using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestTriggerConfigProtector
{
    private static readonly ConditionalWeakTable<TriggerPluginRegistry, TriggerConfigProtector> PerRegistry = new();

    public static TriggerConfigProtector For(TriggerPluginRegistry registry) =>
        PerRegistry.GetValue(registry, r => new TriggerConfigProtector(
            new EphemeralDataProtectionProvider(), r, NullLogger<TriggerConfigProtector>.Instance, new Reeve.Infrastructure.Observability.KnownSecretRegistry()));
}
