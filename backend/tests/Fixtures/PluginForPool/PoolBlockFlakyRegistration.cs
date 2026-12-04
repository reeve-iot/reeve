using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolBlockFlakyRegistration : IWorkflowBlockRegistration
{
    public const string RegistrationMark = "POOL_BLOCK_REGISTRATION_MARK";

    public PoolBlockFlakyRegistration()
    {
        if (Environment.GetEnvironmentVariable(RegistrationMark) is not null)
        {
            throw new InvalidOperationException("Fixture: constructing this block registration throws.");
        }
    }

    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [];
}
