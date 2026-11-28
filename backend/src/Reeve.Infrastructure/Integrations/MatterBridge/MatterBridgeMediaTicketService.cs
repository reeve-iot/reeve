using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed record MatterBridgeMediaTicket(Guid DeviceId, Guid BridgeUserId, Guid InstanceId);

public interface IMatterBridgeMediaTicketService
{
    string Issue(MatterBridgeMediaTicket ticket, TimeSpan lifetime);

    MatterBridgeMediaTicket? Redeem(string? ticket);
}

public sealed class MatterBridgeMediaTicketService : IMatterBridgeMediaTicketService
{
    private const string Purpose = "Reeve.MatterBridge.MediaTicket.v1";

    private const int PayloadBytes = 48;
    private const int GuidBytes = 16;

    private readonly ITimeLimitedDataProtector _protector;
    private readonly ISystemClock _clock;

    public MatterBridgeMediaTicketService(IDataProtectionProvider dataProtectionProvider, ISystemClock clock)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        ArgumentNullException.ThrowIfNull(clock);
        _protector = dataProtectionProvider.CreateProtector(Purpose).ToTimeLimitedDataProtector();
        _clock = clock;
    }

    public string Issue(MatterBridgeMediaTicket ticket, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "A ticket lifetime must be positive.");
        }

        Span<byte> payload = stackalloc byte[PayloadBytes];
        ticket.DeviceId.TryWriteBytes(payload[..GuidBytes]);
        ticket.BridgeUserId.TryWriteBytes(payload.Slice(GuidBytes, GuidBytes));
        ticket.InstanceId.TryWriteBytes(payload.Slice(2 * GuidBytes, GuidBytes));

        return WebEncoders_Base64UrlEncode(_protector.Protect(payload.ToArray(), _clock.UtcNow.Add(lifetime)));
    }

    public MatterBridgeMediaTicket? Redeem(string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket))
        {
            return null;
        }

        try
        {
            var protectedBytes = WebEncoders_Base64UrlDecode(ticket);
            var payload = _protector.Unprotect(protectedBytes);
            if (payload.Length != PayloadBytes)
            {
                return null;
            }

            var deviceId = new Guid(payload.AsSpan(0, GuidBytes));
            var bridgeUserId = new Guid(payload.AsSpan(GuidBytes, GuidBytes));
            var instanceId = new Guid(payload.AsSpan(2 * GuidBytes, GuidBytes));
            if (deviceId == Guid.Empty || instanceId == Guid.Empty)
            {
                return null;
            }
            return new MatterBridgeMediaTicket(deviceId, bridgeUserId, instanceId);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string WebEncoders_Base64UrlEncode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] WebEncoders_Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            0 => string.Empty,
            _ => throw new FormatException("Not a valid Base64Url string."),
        };
        return Convert.FromBase64String(padded);
    }
}
