using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Observability;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class WebhookForTests
{
    public static AutomationTriggerIndexes NothingProjected() =>
        new(TestMatchGate.NothingProjected, NullLogger<AutomationTriggerIndex>.Instance);

    public static TriggerConfigProtector Protector() =>
        new(TestDbContextFactory.DataProtectionProvider, NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());
}
