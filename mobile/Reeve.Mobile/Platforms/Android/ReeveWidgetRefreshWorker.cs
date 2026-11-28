using Android.Content;
using Android.Runtime;
using AndroidX.Work;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Platforms.Android;

[Register(ComponentClassName)]
public sealed class ReeveWidgetRefreshWorker : Worker
{
    internal const string ComponentClassName = "dev.reeve_iot.mobile.ReeveWidgetRefreshWorker";

    public ReeveWidgetRefreshWorker(Context context, WorkerParameters workerParameters)
        : base(context, workerParameters)
    {
    }

    public ReeveWidgetRefreshWorker(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override Result DoWork()
    {
        try
        {
            var pump = ServiceProviderAccessor.Services?.GetService<WidgetRefreshPump>();
            if (pump is null)
            {
                Log("no WidgetRefreshPump resolved — this tick refreshed nothing.");
                return Result.InvokeSuccess()!;
            }

            pump.OnTickAsync().GetAwaiter().GetResult();
            return Result.InvokeSuccess()!;
        }
        catch (Exception ex)
        {
            Log($"tick failed — {ex.GetType().Name}: {ex.Message}");
            return Result.InvokeRetry()!;
        }
    }

    private static void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"ReeveWidgetRefreshWorker: {message}");
}
