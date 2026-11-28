using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Onboarding;

namespace Reeve.Api.IntegrationTests.Fixtures;

/// <summary>A configurable fake onboarding provider implementing BOTH <see cref="IReevePlugin"/> and
/// <see cref="IDeviceOnboardingProvider"/>, recording whether <c>CompleteOnboardingAsync</c> was reached.</summary>
internal sealed class FakeOnboardingPlugin : IReevePlugin, IDeviceOnboardingProvider
{
    private readonly string _nodeId;

    public FakeOnboardingPlugin(
        string onboardingKind = "matter",
        string displayName = "Fake Matter Onboarding",
        string commissionedNodeId = "node-0001")
    {
        OnboardingKind = onboardingKind;
        DisplayName = displayName;
        _nodeId = commissionedNodeId;
    }

    // --- IDeviceOnboardingProvider identity -----------------------------------------------------------------------
    public string OnboardingKind { get; }
    public string DisplayName { get; }

    // --- behaviour knobs ------------------------------------------------------------------------------------------

    /// <summary>When true, <see cref="GetContextAsync"/> throws and the provider is omitted from offers.</summary>
    public bool ThrowOnGetContext { get; set; }

    /// <summary>When true, <see cref="CompleteOnboardingAsync"/> throws, simulating a commission fault.</summary>
    public bool ThrowOnComplete { get; set; }

    /// <summary>Produces the <see cref="CommissionResult"/> returned by <see cref="CompleteOnboardingAsync"/>.
    /// Defaults to a successful result; override to simulate a failed commission.</summary>
    public Func<OnboardingResult, CommissionResult>? CommissionResultFactory { get; set; }

    // --- invocation recording -------------------------------------------------------------------------------------

    /// <summary>How many times <see cref="CompleteOnboardingAsync"/> was invoked (0 proves the provider was never reached).</summary>
    public int CompleteCallCount { get; private set; }

    /// <summary>How many times <see cref="GetContextAsync"/> was invoked. The host persists no context, so the
    /// commission re-asks for one: this is what proves the re-fetch actually happens end to end.</summary>
    public int ContextCallCount { get; private set; }

    /// <summary>The <see cref="OnboardingContext"/> handed to the most recent commission.</summary>
    public OnboardingContext? LastCompleteContext { get; private set; }

    /// <summary>The Thread dataset this provider currently serves; change it between calls to model a mesh that
    /// re-formed while the session was pending.</summary>
    public ThreadOperationalDataset? ContextThread { get; set; }

    /// <summary>The <see cref="OnboardingResult"/> passed to the most recent <see cref="CompleteOnboardingAsync"/> call.</summary>
    public OnboardingResult? LastCompleteResult { get; private set; }

    // --- IDeviceOnboardingProvider --------------------------------------------------------------------------------

    public Task<OnboardingContext> GetContextAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ContextCallCount++;
        if (ThrowOnGetContext)
        {
            throw new InvalidOperationException("Fake provider: GetContextAsync configured to throw.");
        }

        // Empty unless a test sets ContextThread: most cases need no dataset at all.
        return Task.FromResult(new OnboardingContext { Thread = ContextThread });
    }

    public Task<CommissionResult> CompleteOnboardingAsync(
        OnboardingResult result, OnboardingContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CompleteCallCount++;
        LastCompleteResult = result;
        LastCompleteContext = context;

        if (ThrowOnComplete)
        {
            throw new InvalidOperationException("Fake provider: CompleteOnboardingAsync configured to throw.");
        }

        var commission = CommissionResultFactory?.Invoke(result)
            ?? new CommissionResult(_nodeId, "fabric-0001", CommissionStatus.Commissioned);
        return Task.FromResult(commission);
    }

    // --- IReevePlugin lifecycle (no-ops: the fake holds no resources) ----------------------------------------------

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() =>
        new(PluginHealthStatus.Healthy, "Fake onboarding provider.", DateTimeOffset.UtcNow);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
