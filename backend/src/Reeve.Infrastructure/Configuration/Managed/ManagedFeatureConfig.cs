using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

internal interface IManagedFeatureRuntime
{
    string Feature { get; }

    bool ReadLive => true;

    void Start();
}

internal sealed class ManagedFeatureConfig<TSection, TConfig>(
    string feature,
    ManagedFeatureBinding<TSection, TConfig> binding,
    Action<TConfig> changed,
    Action? applied,
    IConfiguration configuration,
    ManagedDirectoryState directory,
    ManagedSecretBindings secrets,
    IManagedConfigurationReporter reporter,
    TimeProvider timeProvider,
    ILogger logger) : IFeatureConfig<TConfig>, IManagedFeatureRuntime, IDisposable
    where TSection : class, new()
    where TConfig : class
{
    internal static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan LongestRetryDelay = TimeSpan.FromMinutes(5);

    private readonly object gate = new();
    private ITimer? retryTimer;
    private int retries;
    private bool disposed;
    private volatile TConfig? current;
    private string? appliedFingerprint;
    private bool reportedInvalid;
    private bool started;
    private IDisposable? registration;

    public string Feature { get; } = feature;

    public bool ReadLive => !binding.ReadAtStartOnly;

    public bool IsManaged => true;

    public TConfig? TryGet() => current;

    public void EnsureWritable() => throw new FeatureManagedException(Feature);

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            registration?.Dispose();
            retryTimer?.Dispose();
            retryTimer = null;
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (started) return;
            if (ReadLive) registration = ChangeToken.OnChange(configuration.GetReloadToken, OnChanged);
            var outcome = Evaluate();
            if (outcome.Problems.Count > 0)
            {
                registration?.Dispose();
                registration = null;
                throw new ManagedConfigurationException(Feature, binding.Section, outcome.Problems);
            }

            try
            {
                changed(outcome.Config!);
            }
            catch (ManagedChangeRefusedException refused)
            {
                registration?.Dispose();
                registration = null;
                throw new ManagedConfigurationException(Feature, binding.Section, [refused.Reason]);
            }

            current = outcome.Config;
            appliedFingerprint = outcome.Fingerprint;
            started = true;
            applied?.Invoke();
        }
    }

    private void OnChanged()
    {
        lock (gate)
        {
            if (!started) return;
            CancelRetry();
            Reconcile();
        }
    }

    private void Retry()
    {
        lock (gate)
        {
            if (!started || disposed) return;
            Reconcile();
        }
    }

    private void Reconcile()
    {
        var outcome = Evaluate();
        if (!outcome.FileLevel) reporter.Valid(ManagedConfigurationError.FilesRule);
        if (outcome.Problems.Count > 0)
        {
            CancelRetry();
            Invalid(ManagedSections.Summarise(outcome.Problems), outcome.FileLevel);
            return;
        }

        if (!string.Equals(outcome.Fingerprint, appliedFingerprint, StringComparison.Ordinal))
        {
            try
            {
                changed(outcome.Config!);
            }
            catch (ManagedChangeRefusedException refused)
            {
                CancelRetry();
                Invalid(refused.Reason);
                return;
            }
            catch (ManagedChangeDeferredException deferred)
            {
                Invalid($"{deferred.Reason}; retrying");
                ScheduleRetry();
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "The change of the managed feature {Feature} could not be applied.", Feature);
                CancelRetry();
                Invalid("The change could not be applied; it is tried again when the files change.");
                return;
            }

            current = outcome.Config;
            appliedFingerprint = outcome.Fingerprint;
            applied?.Invoke();
        }

        CancelRetry();
        if (reportedInvalid)
        {
            reportedInvalid = false;
            reporter.Valid(Feature);
        }
    }

    private void ScheduleRetry()
    {
        if (disposed) return;
        var delay = TimeSpan.FromTicks(Math.Min(FirstRetryDelay.Ticks << Math.Min(retries, 16), LongestRetryDelay.Ticks));
        retries++;
        retryTimer?.Dispose();
        retryTimer = timeProvider.CreateTimer(_ => Retry(), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void CancelRetry()
    {
        retries = 0;
        retryTimer?.Dispose();
        retryTimer = null;
    }

    private void Invalid(string reason, bool fileLevel = false)
    {
        reportedInvalid = true;
        if (fileLevel)
        {
            reporter.Valid(Feature);
            reporter.Invalid(ManagedConfigurationError.FilesRule, reason);
            return;
        }

        reporter.Invalid(Feature, reason);
    }

    private Evaluation Evaluate()
    {
        if (directory.Fault is { } fault) return Evaluation.Failed(fault, fileLevel: true);
        var snapshot = ManagedSections.Snapshot(configuration, binding.Section);
        if (!snapshot.Present)
            return Evaluation.Failed($"The section {ManagedSections.PathOf(binding.Section)} is no longer present.");
        var unknown = ManagedSections.UnknownKeys(typeof(TSection), snapshot.Section);
        if (unknown.Count > 0)
            return new Evaluation(null, null, unknown.Select(key => $"{key} is not a setting of {ManagedSections.PathOf(binding.Section)}").ToArray());
        try
        {
            var section = binding.Bind(snapshot.Section, secrets);
            var problems = binding.Validate(section);
            if (problems.Count > 0) return new Evaluation(null, null, problems);
            return new Evaluation(binding.Build(section), snapshot.Fingerprint, []);
        }
        catch (Exception exception)
        {
            logger.LogWarning("The section {Section} could not be read ({ExceptionType}).", ManagedSections.PathOf(binding.Section), exception.GetType().Name);
            return Evaluation.Failed($"The section {ManagedSections.PathOf(binding.Section)} could not be read.");
        }
    }

    private sealed record Evaluation(TConfig? Config, string? Fingerprint, IReadOnlyList<string> Problems, bool FileLevel = false)
    {
        public static Evaluation Failed(string reason, bool fileLevel = false) => new(null, null, [reason], fileLevel);
    }
}
