using Microsoft.AspNetCore.DataProtection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeMediaTicketServiceTests
{
    private static readonly Guid Device = Guid.Parse("11110000-2222-3333-4444-555566660009");
    private static readonly Guid BridgeUser = Guid.Parse("22220000-3333-4444-5555-666677770001");
    private static readonly Guid Instance = Guid.Parse("1f7a9c3e-5b62-4d08-9e14-6a0b8d2c4f51");

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static MatterBridgeMediaTicketService NewService(ISystemClock? clock = null) =>
        new(DataProtectionProvider.Create(nameof(MatterBridgeMediaTicketServiceTests)),
            clock ?? new FixedClock(DateTimeOffset.UtcNow));

    [Fact]
    public void Round_trips_everything_the_route_needs_to_authorise()
    {
        var service = NewService();

        var redeemed = service.Redeem(
            service.Issue(new MatterBridgeMediaTicket(Device, BridgeUser, Instance), TimeSpan.FromMinutes(2)));

        Assert.NotNull(redeemed);
        Assert.Equal(Device, redeemed.DeviceId);
        Assert.Equal(BridgeUser, redeemed.BridgeUserId);
        Assert.Equal(Instance, redeemed.InstanceId);
    }

    [Fact]
    public void Rejects_a_ticket_whose_bytes_were_edited()
    {
        var service = NewService();
        var issued = service.Issue(new MatterBridgeMediaTicket(Device, BridgeUser, Instance), TimeSpan.FromMinutes(2));

        var index = issued.Length / 2;
        var edited = issued[..index] + (issued[index] == 'A' ? 'B' : 'A') + issued[(index + 1)..];

        Assert.Null(service.Redeem(edited));
    }

    [Fact]
    public void Rejects_a_ticket_that_has_expired()
    {
        var service = NewService(new FixedClock(DateTimeOffset.UtcNow.AddMinutes(-5)));
        var issued = service.Issue(
            new MatterBridgeMediaTicket(Device, BridgeUser, Instance),
            TimeSpan.FromMinutes(1));

        Assert.Null(service.Redeem(issued));
    }

    [Fact]
    public void Rejects_a_ticket_minted_by_a_different_backend()
    {
        var mint = NewService();
        var other = new MatterBridgeMediaTicketService(
            DataProtectionProvider.Create("some-other-backend"), new FixedClock(DateTimeOffset.UtcNow));

        var issued = mint.Issue(new MatterBridgeMediaTicket(Device, BridgeUser, Instance), TimeSpan.FromMinutes(2));

        Assert.Null(other.Redeem(issued));
    }

    [Fact]
    public void Rejects_a_ticket_protected_under_a_different_purpose()
    {
        var provider = DataProtectionProvider.Create(nameof(MatterBridgeMediaTicketServiceTests));
        var service = new MatterBridgeMediaTicketService(provider, new FixedClock(DateTimeOffset.UtcNow));
        var foreign = provider.CreateProtector("Reeve.SomethingElse.v1").ToTimeLimitedDataProtector();

        var blob = foreign.Protect(new byte[48], DateTimeOffset.UtcNow.AddMinutes(5));
        var encoded = Convert.ToBase64String(blob).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Null(service.Redeem(encoded));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64url!!")]
    [InlineData("aGVsbG8")]
    public void Returns_null_rather_than_throwing_for_junk(string? ticket)
    {
        var service = NewService();

        var exception = Record.Exception(() => Assert.Null(service.Redeem(ticket)));

        Assert.Null(exception);
    }

    [Fact]
    public void Refuses_to_mint_a_ticket_that_is_already_dead()
    {
        var service = NewService();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.Issue(new MatterBridgeMediaTicket(Device, BridgeUser, Instance), TimeSpan.Zero));
    }

    [Fact]
    public void Produces_a_ticket_safe_to_put_in_a_header()
    {
        var service = NewService();

        var issued = service.Issue(new MatterBridgeMediaTicket(Device, BridgeUser, Instance), TimeSpan.FromMinutes(2));

        Assert.DoesNotContain('+', issued);
        Assert.DoesNotContain('/', issued);
        Assert.DoesNotContain('=', issued);
        Assert.All(issued, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_', $"unexpected char '{c}'"));
    }

    [Fact]
    public void Rejects_an_authentic_blob_of_the_wrong_shape()
    {
        var provider = DataProtectionProvider.Create(nameof(MatterBridgeMediaTicketServiceTests));
        var service = new MatterBridgeMediaTicketService(provider, new FixedClock(DateTimeOffset.UtcNow));
        var same = provider.CreateProtector("Reeve.MatterBridge.MediaTicket.v1").ToTimeLimitedDataProtector();

        var blob = same.Protect(new byte[32], DateTimeOffset.UtcNow.AddMinutes(5));
        var encoded = Convert.ToBase64String(blob).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.Null(service.Redeem(encoded));
    }

    [Fact]
    public void Dates_the_ticket_by_the_injected_clock_rather_than_the_wall_clock()
    {
        var clock = new FixedClock(DateTimeOffset.UtcNow.AddHours(-2));
        var service = NewService(clock);

        var issued = service.Issue(new MatterBridgeMediaTicket(Device, BridgeUser, Instance), TimeSpan.FromMinutes(1));

        Assert.Null(service.Redeem(issued));
    }
}
