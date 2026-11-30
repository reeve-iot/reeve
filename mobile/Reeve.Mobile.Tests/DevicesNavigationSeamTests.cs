using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class DevicesNavigationSeamTests
{
    [Fact]
    public void Clear_resets_the_pending_room_to_null()
    {
        var state = new DevicesFilterState { PendingRoomId = Guid.NewGuid() };

        state.Clear();

        state.PendingRoomId.Should().BeNull("Clear() must drop the pending pre-selection on sign-out");
    }

    [Fact]
    public void Clear_is_idempotent_on_an_already_empty_state()
    {
        var state = new DevicesFilterState();

        var clear = () => state.Clear();

        clear.Should().NotThrow();
        state.PendingRoomId.Should().BeNull();
    }
}
