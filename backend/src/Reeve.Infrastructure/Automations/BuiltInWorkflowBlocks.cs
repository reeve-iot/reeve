using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations;

public sealed class BuiltInWorkflowBlocks(TimeProvider time) : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => new IWorkflowBlockFactory[]
    {
        new GetDevicesBlockFactory(),
        new GetRoomsBlockFactory(),
        new SetPropertyBlockFactory(),
        new GetPropertyBlockFactory(),
        new AdjustPropertyBlockFactory(),
        new AdjustHueBlockFactory(),
        new WaitForPropertyBlockFactory(time),
        new SendNotificationBlockFactory(),
        new GetRawDevicePropertyBlockFactory(),
        new SetRawDevicePropertyBlockFactory(),

        new GetCameraMediaUrlBlockFactory(),
        new SendCameraNotificationBlockFactory(),
        new SetHelperValueBlockFactory(),
        new IncrementHelperBlockFactory(),
        new WaitForTriggerBlockFactory(time),
        new WaitTemplateBlockFactory(time),
        new ActivateSceneBlockFactory(),
    };
}
