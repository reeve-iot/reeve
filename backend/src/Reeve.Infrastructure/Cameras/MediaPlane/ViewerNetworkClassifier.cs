using System.Net;
using Reeve.Application.Cameras.MediaPlane;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public static class ViewerNetworkClassifier
{
    public static bool HasCandidateType(string? sdp, string type) =>
        Candidates(sdp).Any(candidate => string.Equals(candidate.Type, type, StringComparison.Ordinal));

    public static bool HasPublicHostCandidate(string? sdp) =>
        Candidates(sdp).Any(candidate => candidate.Type == "host" && IsPublic(candidate.Address));

    public static ViewerNetwork Classify(string? viewerSdp, string? planeSdp)
    {
        var viewer = Candidates(viewerSdp).Where(candidate => candidate.Type == "srflx").ToArray();
        return Classify(viewer.Select(candidate => candidate.Address), planeSdp);
    }

    public static ViewerNetwork Classify(IEnumerable<IPAddress> viewerSrflxAddresses, string? planeSdp)
    {
        var viewer = viewerSrflxAddresses.ToArray();
        var plane = Candidates(planeSdp).Where(candidate =>
            candidate.Type == "srflx" || candidate.Type == "host" && IsPublic(candidate.Address)).ToArray();
        if (viewer.Length == 0 || plane.Length == 0)
        {
            return ViewerNetwork.Unknown;
        }

        if (viewer.Any(candidate => plane.Any(address => address.Address.Equals(candidate))))
        {
            return ViewerNetwork.Home;
        }

        return viewer.Any(candidate => plane.Any(address => address.Address.AddressFamily == candidate.AddressFamily))
            ? ViewerNetwork.Outside
            : ViewerNetwork.Unknown;
    }

    private static IEnumerable<(IPAddress Address, string Type)> Candidates(string? sdp)
    {
        if (string.IsNullOrWhiteSpace(sdp))
        {
            yield break;
        }

        foreach (var line in sdp.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.StartsWith("a=candidate:", StringComparison.Ordinal) ? line[2..]
                : line.StartsWith("candidate:", StringComparison.Ordinal) ? line : null;
            if (candidate is null)
            {
                continue;
            }

            var fields = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var typeIndex = Array.FindIndex(fields, field => field == "typ");
            var addressIndex = typeIndex - 2;
            if (typeIndex >= 0 && addressIndex >= 0 && typeIndex + 1 < fields.Length
                && IPAddress.TryParse(fields[addressIndex], out var address))
            {
                yield return (address, fields[typeIndex + 1]);
            }
        }
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                return IsPublic(address.MapToIPv4());
            }

            var v6 = address.GetAddressBytes();
            return v6[0] is >= 0x20 and <= 0x3F
                && !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0D && v6[3] == 0xB8);
        }

        var bytes = address.GetAddressBytes();
        return IsOutsidePrivateRanges(bytes)
            && IsOutsideReserved192Range(bytes)
            && IsOutsideTestNetworks(bytes)
            && IsRoutableUnicast(bytes);
    }

    private static bool IsOutsidePrivateRanges(byte[] bytes)
        => bytes[0] != 10 && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
            && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31);

    private static bool IsOutsideReserved192Range(byte[] bytes)
        => !(bytes[0] == 192 && (bytes[1] == 168
            || bytes[1] == 0 && bytes[2] is 0 or 2
            || bytes[1] == 88 && bytes[2] == 99));

    private static bool IsOutsideTestNetworks(byte[] bytes)
        => !(bytes[0] == 198 && (bytes[1] is 18 or 19 || bytes[1] == 51 && bytes[2] == 100))
            && !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);

    private static bool IsRoutableUnicast(byte[] bytes)
        => bytes[0] != 127 && bytes[0] != 0 && !(bytes[0] == 169 && bytes[1] == 254)
            && bytes[0] < 224;
}
