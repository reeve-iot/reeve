using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class ModalStackDrainTests
{
    [Fact]
    public async Task DrainAsync_WithForcedChangePasswordModal_PopsItSoTabsAreNotCovered()
    {
        var stack = new FakeModalStack(initialDepth: 1);

        await ModalStackDrain.DrainAsync(stack);

        Assert.Equal(0, stack.ModalStackCount);
        Assert.Equal(1, stack.PopCount);
    }

    [Fact]
    public async Task DrainAsync_WithMultipleModals_PopsEntireStack()
    {
        var stack = new FakeModalStack(initialDepth: 3);

        await ModalStackDrain.DrainAsync(stack);

        Assert.Equal(0, stack.ModalStackCount);
        Assert.Equal(3, stack.PopCount);
    }

    [Fact]
    public async Task DrainAsync_WithEmptyStack_IsNoOp()
    {
        var stack = new FakeModalStack(initialDepth: 0);

        await ModalStackDrain.DrainAsync(stack);

        Assert.Equal(0, stack.ModalStackCount);
        Assert.Equal(0, stack.PopCount);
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
