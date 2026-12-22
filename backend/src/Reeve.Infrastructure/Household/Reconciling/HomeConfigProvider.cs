using Reeve.Application.Configuration;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Household.Reconciling;

public sealed class HomeConfigProvider
{
    private readonly TaskCompletionSource installedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock gate = new();
    private TaskCompletionSource changedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile HomeConfig? installed;

    public HomeConfigProvider(IConfigView<HomeConfig> stored, IManagedFeatures managed)
    {
        if (managed.Keys.Contains(FeatureKeys.Home)) return;
        stored.Changed += () => InstallStored(stored);
        InstallStored(stored);
    }

    public HomeConfig? Current => installed;

    public Task Installed => installedSignal.Task;

    public Task Changed
    {
        get
        {
            lock (gate)
            {
                return changedSignal.Task;
            }
        }
    }

    internal void Install(HomeConfig config)
    {
        TaskCompletionSource? changed = null;
        lock (gate)
        {
            if (!Equals(installed, config))
            {
                installed = config;
                changed = changedSignal;
                changedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        installedSignal.TrySetResult();
        changed?.TrySetResult();
    }

    private void InstallStored(IConfigView<HomeConfig> stored)
    {
        lock (gate)
        {
            if (stored.TryGet() is { } home) Install(home);
        }
    }
}
