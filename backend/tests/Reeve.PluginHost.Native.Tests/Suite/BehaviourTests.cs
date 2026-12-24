using AwesomeAssertions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

public abstract class BehaviourTests(NativeBuild build)
{
    private protected async Task<IReadOnlyList<string>> SameAsync(Func<Side, Task> scenario, bool inAnyOrder = false, string leftOut = NativeBuild.UsuallyLeftOut)
    {
        var twin = PlayAsync(new TwinSide(), scenario);
        var native = PlayAsync(await NativeSide.StartAsync(build, leftOut: leftOut), scenario);
        Text(await native).Should().Be(Text(await twin));
        return await native;

        string Text(IReadOnlyList<string> lines) => string.Join("\n", inAnyOrder ? lines.Order(StringComparer.Ordinal) : lines);
    }

    private protected Task<NativeSide> StartNativeAsync(PluginTypeDescriptor? declared = null, string leftOut = NativeBuild.UsuallyLeftOut) =>
        NativeSide.StartAsync(build, declared, leftOut);

    private protected async Task<IReadOnlyList<string>> SameAsync(Func<Side, Side, Task> scenario)
    {
        var twin = PlayAsync(new TwinSide(), new TwinSide(), scenario);
        var native = PlayAsync(await NativeSide.StartAsync(build), await NativeSide.StartAsync(build), scenario);
        string.Join("\n", await native).Should().Be(string.Join("\n", await twin));
        return await native;
    }

    private static async Task<IReadOnlyList<string>> PlayAsync(Side first, Side second, Func<Side, Side, Task> scenario)
    {
        await using (second)
        {
            await PlayAsync(first, side => scenario(side, second));
            return [.. first.Lines, "the second process", .. second.Lines];
        }
    }

    private static async Task<IReadOnlyList<string>> PlayAsync(Side side, Func<Side, Task> scenario)
    {
        await using (side)
        {
            await scenario(side);
            return side.Lines;
        }
    }
}
