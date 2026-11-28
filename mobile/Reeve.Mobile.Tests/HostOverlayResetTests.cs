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
