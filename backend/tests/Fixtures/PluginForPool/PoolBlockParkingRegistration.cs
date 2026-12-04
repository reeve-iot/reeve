using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolBlockParkingRegistration : IWorkflowBlockRegistration
{
    public const string ProbeMark = "POOL_BLOCK_PARKING_PROBE";

    public PoolBlockParkingRegistration()
    {
        var probe = Environment.GetEnvironmentVariable(ProbeMark);
        if (probe is null)
        {
            return;
        }

        File.AppendAllText(probe, "constructing\n");
        FixtureGates.WaitForFile(probe + ".go", FixtureGates.Bound);
    }

    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [];
}
