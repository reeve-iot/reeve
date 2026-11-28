using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiBackgroundServiceHost : IBackgroundServiceHost
{
#if ANDROID
    public BackgroundJobs Running => Platforms.Android.ReeveBackgroundService.Running;

    public void Apply(BackgroundJobs jobs) =>
        Platforms.Android.ReeveBackgroundService.Apply(global::Android.App.Application.Context, jobs);
#else
    public BackgroundJobs Running { get; private set; }

    public void Apply(BackgroundJobs jobs) => Running = jobs;
#endif
}
