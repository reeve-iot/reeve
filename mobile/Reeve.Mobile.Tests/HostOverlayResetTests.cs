using System.Threading.Channels;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class HostOverlayResetTests
{
    [Fact]
    public async Task DismissAsync_WithOpenSheet_ClosesTheSheet()
    {
        var stack = new FakeModalStack(initialDepth: 0);
        var sheet = new FakeSheet();

        await HostOverlayReset.DismissAsync(stack, sheet);

        Assert.Equal(1, sheet.CloseCount);
    }

    [Fact]
    public async Task DismissAsync_WithModalAndSheet_DrainsStackAndClosesSheet()
    {
        var stack = new FakeModalStack(initialDepth: 2);
        var sheet = new FakeSheet();

        await HostOverlayReset.DismissAsync(stack, sheet);

        Assert.Equal(0, stack.ModalStackCount);
        Assert.Equal(2, stack.PopCount);
        Assert.Equal(1, sheet.CloseCount);
    }

    [Fact]
    public async Task DismissAsync_WithNothingOpen_IsSafe()
    {
        var stack = new FakeModalStack(initialDepth: 0);
        var sheet = new FakeSheet();

        await HostOverlayReset.DismissAsync(stack, sheet);

        Assert.Equal(0, stack.PopCount);
        Assert.Equal(1, sheet.CloseCount);
    }

    [Fact]
    public async Task DismissAsync_WhenPopsCompleteOffTheUiThread_PopsAndClosesTheSheetOnIt()
    {
        var ui = new UiContext();
        var stack = new DeferredModalStack(ui, depth: 2);

        var dismiss = ui.RunAsync(() => HostOverlayReset.DismissAsync(stack, stack));
        for (var pop = 0; pop < 2; pop++)
        {
            var pending = await stack.Pops.ReadAsync();
            ThreadPool.QueueUserWorkItem(_ => pending.SetResult());
        }

        await dismiss;

        Assert.Equal([("Pop", true), ("Pop", true), ("CloseSheet", true)], stack.Calls);
    }

    private sealed class DeferredModalStack(UiContext ui, int depth) : IModalStackNavigation, ISheetOverlayHost
    {
        private readonly Channel<TaskCompletionSource> pops = Channel.CreateUnbounded<TaskCompletionSource>();

        public List<(string Call, bool OnUi)> Calls { get; } = [];

        public ChannelReader<TaskCompletionSource> Pops => pops.Reader;

        public int ModalStackCount { get; private set; } = depth;

        public Task PopModalAsync()
        {
            Record("Pop");
            ModalStackCount--;
            var pop = new TaskCompletionSource();
            pops.Writer.TryWrite(pop);
            return pop.Task;
        }

        public void CloseSheet() => Record("CloseSheet");

        private void Record(string call) => Calls.Add((call, ReferenceEquals(SynchronizationContext.Current, ui)));
    }

    private sealed class FakeSheet : ISheetOverlayHost
    {
        public int CloseCount { get; private set; }

        public void CloseSheet() => CloseCount++;
    }

    private sealed class FakeModalStack : IModalStackNavigation
    {
        private int count;

        public FakeModalStack(int initialDepth) => count = initialDepth;

        public int PopCount { get; private set; }

        public int ModalStackCount => count;

        public Task PopModalAsync()
        {
            if (count == 0)
            {
                throw new InvalidOperationException("PopModalAsync called on an empty modal stack.");
            }

            count--;
            PopCount++;
            return Task.CompletedTask;
        }
    }
}
