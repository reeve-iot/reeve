namespace Reeve.PluginHost.Grains.Supervision;

public static class SupervisorTimings
{
    public const int StepSeconds = 30;
    public const int CaptureSeconds = 5;
    public const int StepsInWorstReload = 9;
    public const int MarginSeconds = 30;
    public const int WorstReloadSeconds = CaptureSeconds + (StepsInWorstReload * StepSeconds);

    public const string LifecycleCeiling = "00:06:00";
    public const string OperateCeiling = "00:11:00";
    public const string SpreadCeiling = "00:00:30";

    public static readonly TimeSpan SpreadBudget = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan EnsureInterval = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan StepBudget = TimeSpan.FromSeconds(StepSeconds);

    public static readonly TimeSpan CaptureBudget = TimeSpan.FromSeconds(CaptureSeconds);

    public static readonly TimeSpan LifecycleBudget = TimeSpan.FromSeconds(WorstReloadSeconds + MarginSeconds);
}
