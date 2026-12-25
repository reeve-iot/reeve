using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <param name="HomeAlreadyConfigured">True when another household member already set up shared home
/// settings (name, timezone) — the wizard should render those fields read-only.</param>
public sealed record OnboardingStatusResponse(
    bool ShouldShow,
    string SuggestedTimezone,
    string SuggestedLocale,
    string SuggestedCurrency,
    bool HomeAlreadyConfigured = false);

public sealed record CompleteOnboardingRequest(
    [StringLength(200)] string? HomeName,
    [StringLength(256)] [NoControlCharacters] string Timezone,
    [StringLength(256)] [NoControlCharacters] string Locale,
    [StringLength(256)] [NoControlCharacters] string Currency,
    [StringLength(200)] string? FirstRoomName,
    bool ChoseDemo);

/// <summary>Result of completing onboarding, which never waits for demo content. DemoStatus is "queued" (a demo
/// content run was started, followed through <paramref name="DemoSeed"/>) or "skipped".</summary>
public sealed record CompleteOnboardingResponse(bool DemoRequested, string DemoStatus, DemoContentSeedStatusResponse? DemoSeed = null);

/// <summary>The wire values of <see cref="DemoContentSeedStatusResponse.State"/>.</summary>
public static class DemoContentSeedStates
{
    /// <summary>No run was started in the last 24 hours.</summary>
    public const string None = "none";
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
}

/// <summary>One background demo-content run, readable from any replica. <paramref name="Outcome"/> and
/// <paramref name="Detail"/> are set once the run has ended; Outcome "preflightFailed" means the workload settings need a change.</summary>
public sealed record DemoContentSeedStatusResponse(
    string? RunId,
    string State,
    string? Outcome = null,
    string? Detail = null,
    int DeviceCount = 0);

/// <summary>What stands in the way of demo content when it is not the workload settings.</summary>
public static class DemoContentBlockers
{
    /// <summary>No plugin pool exists; deploying one clears the way.</summary>
    public const string NoPluginPool = "noPluginPool";

    /// <summary>A plugin pool exists, but the demo plugin cannot start in it yet.</summary>
    public const string PluginPoolNotReady = "pluginPoolNotReady";

    /// <summary>The official plugin list is being loaded for the first time; waiting clears the way.</summary>
    public const string PluginListLoading = "pluginListLoading";
}

/// <summary>Whether demo content can be deployed here. When <paramref name="Ready"/> is false, <paramref name="Reason"/>
/// says why, and <paramref name="Blocker"/> names the cause when it is one of <see cref="DemoContentBlockers"/>; without it the
/// workload settings fix it.</summary>
public sealed record DemoContentPreflightResponse(bool Ready, string? Reason = null, string? Blocker = null);
