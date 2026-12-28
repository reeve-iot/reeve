using Orleans;

namespace Reeve.Infrastructure.Devices.Grains;

[GenerateSerializer, Immutable, Alias("reeve.device.DeviceReportAnswer")]
internal abstract record DeviceReportAnswer
{
    private protected DeviceReportAnswer()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.device.DeviceReportAnswer.Accepted")]
    public sealed record Accepted(
        [property: Id(0)] long StateVersion,
        [property: Id(1)] string? ReplacedTypedStateJson,
        [property: Id(2)] WaitingRun[] WaitingRuns) : DeviceReportAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.device.DeviceReportAnswer.OlderThanHeld")]
    public sealed record OlderThanHeld : DeviceReportAnswer;

    [GenerateSerializer, Immutable, Alias("reeve.device.DeviceReportAnswer.NotMySource")]
    public sealed record NotMySource : DeviceReportAnswer;
}
