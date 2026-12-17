using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.PluginHost.Tests.Grains;

public sealed class CallResultSerializationTests
{
    private static readonly Serializer<CallResult> Serializer = new ServiceCollection()
        .AddSerializer(builder => builder.AddAssembly(typeof(CallResult).Assembly))
        .BuildServiceProvider()
        .GetRequiredService<Serializer<CallResult>>();

    public static TheoryData<CallResult> Cases() => new()
    {
        new CallResult.Ok(new byte[] { 1, 2, 3, 250 }),
        new CallResult.Ok(ReadOnlyMemory<byte>.Empty),
        new CallResult.Failed(new Fault("plugin.failed", "It broke.", new Dictionary<string, string> { ["device"] = "lamp", ["attempt"] = "2" })),
        new CallResult.Failed(new Fault("plugin.failed", "It broke.", new Dictionary<string, string>())),
        new CallResult.NotRunning(),
        new CallResult.Unreachable(),
        new CallResult.Unconfirmed(),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_result_keeps_its_case_and_its_content_through_the_serializer(CallResult original)
    {
        var restored = Serializer.Deserialize(Serializer.SerializeToArray(original));

        restored.Should().BeOfType(original.GetType());
        Describe(restored).Should().Be(Describe(original));
    }

    private static string Describe(CallResult result) => result switch
    {
        CallResult.Ok ok => $"ok:{Convert.ToHexString(ok.Payload.Span)}",
        CallResult.Failed failed => $"failed:{failed.Fault.Code}:{failed.Fault.Message}:{DescribeData(failed.Fault.Data)}",
        CallResult.NotRunning => "not-running",
        CallResult.Unreachable => "unreachable",
        CallResult.Unconfirmed => "unconfirmed",
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, "The result is not a known case."),
    };

    private static string DescribeData(IReadOnlyDictionary<string, string> data) =>
        string.Join(",", data.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
}
