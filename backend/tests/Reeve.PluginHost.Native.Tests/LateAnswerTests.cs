using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AwesomeAssertions;
using Reeve.PluginNative;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class LateAnswerTests
{
    private static readonly TaskCompletionSource<nint> Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task An_answer_that_comes_while_the_call_is_being_cancelled_is_handed_over_as_late()
    {
        var late = new TaskCompletionSource<CameraMediaOriginResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var givingUp = new CancellationTokenSource();
        nint reply = 0;
        var caller = new AsyncLocal<bool>(change =>
        {
            if (change.CurrentValue && reply != 0)
            {
                NativeReply.TrySettle(reply, new NativeAnswer("{}", null));
            }
        });

        var asking = AskAs(caller, late, givingUp.Token);
        reply = await Asked.Task;
        await givingUp.CancelAsync();

        await FluentActions.Awaiting(() => asking).Should().ThrowAsync<OperationCanceledException>();
        (await late.Task.WaitAsync(TimeSpan.FromSeconds(60))).Origin.Should().BeNull();
    }

    private static async Task AskAs(AsyncLocal<bool> caller, TaskCompletionSource<CameraMediaOriginResponse> late, CancellationToken cancellationToken)
    {
        caller.Value = true;
        await Plugin().AskAsync(NativeOperations.CameraMediaOrigin, new CameraSourceRequest("door"), null!, cancellationToken, late: late.SetResult);
    }

    private static unsafe NativeType Plugin()
    {
        var operations = stackalloc byte*[] { Text("camera.media_origin"), null };
        var plugin = new ReevePlugin
        {
            StructSize = (uint)sizeof(ReevePlugin),
            PluginTypeId = Text("suite"),
            Operations = operations,
            Create = &Create,
            Start = &Answer,
            Stop = &Answer,
            Destroy = &Destroy,
            Call = &Call,
        };
        var parts = new PluginPartsDescriptor([], []);
        var file = new NativePluginFile("suite", "1.0.0", "suite", PluginDeclarations.Of(new PluginTypeDescriptor("suite", null, parts)));
        return NativeType.Open(PluginTable.Read(&plugin), file, OperationGroups.All, null!);
    }

    private static unsafe byte* Text(string value) => (byte*)Marshal.StringToCoTaskMemUTF8(value);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Create(void* user, nint host, byte* config, void** instance) => NativeStatus.Failed;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Answer(void* instance, nint reply)
    {
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Destroy(void* instance)
    {
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Call(void* user, void* instance, nint host, byte* operation, byte* request, nint reply) => Asked.SetResult(reply);
}
