using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Application.Plugins;
using Xunit;

namespace Reeve.Application.Tests.Plugins;

public sealed class PluginFacadeRecordMapperEnumTests
{
    public static TheoryData<SkippedSceneActionReason> SkipReasons() => [.. Enum.GetValues<SkippedSceneActionReason>()];

    public static TheoryData<WorkflowSaveOutcome> SaveOutcomes() => [.. Enum.GetValues<WorkflowSaveOutcome>()];

    [Theory]
    [MemberData(nameof(SkipReasons))]
    public void Every_scene_skip_reason_maps_to_an_sdk_reason_of_the_same_name(SkippedSceneActionReason reason)
    {
        var record = PluginFacadeRecordMapper.ToRecord(new SkippedSceneAction(Guid.NewGuid(), "on", reason, null));

        record.Reason.ToString().Should().Be(reason.ToString());
    }

    [Theory]
    [MemberData(nameof(SaveOutcomes))]
    public void Every_workflow_save_outcome_maps_to_an_sdk_status_of_the_same_name(WorkflowSaveOutcome outcome)
    {
        PluginFacadeRecordMapper.ToRecord(outcome).ToString().Should().Be(outcome.ToString());
    }
}
