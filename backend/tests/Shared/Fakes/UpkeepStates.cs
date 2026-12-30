using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Tests.Shared;

internal static class UpkeepStates
{
    public static UpkeepState Of(
        bool operationsOpen = false,
        bool grantsStaged = false,
        IReadOnlyList<PluginUpdateEnded>? endedUpdates = null,
        bool onboardingOpen = false,
        TrustedKeysConfig? trustedKeys = null) =>
        new(operationsOpen, grantsStaged, endedUpdates ?? [], onboardingOpen, trustedKeys ?? TrustedKeysConfig.Empty);
}
