using System.Diagnostics.CodeAnalysis;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.Canonical;

public static class ChannelMemberKeys
{
    private const string MemberSeparator = "].";

    public static bool TryParse(string key, out string root, out int number, out string member)
    {
        if (CanonicalPropertyKey.TryParseMember(key, out root, out number, out var descriptor))
        {
            member = descriptor.Key[(descriptor.Key.LastIndexOf(MemberSeparator, StringComparison.Ordinal) + MemberSeparator.Length)..];
            return true;
        }

        return CanonicalPropertyKey.TryParse(key, out root, out number, out member);
    }

    public static bool TryParseCatalogued(string key, out string root, out int number, [NotNullWhen(true)] out CanonicalCapabilityDescriptor? descriptor)
    {
        var parsed = CanonicalPropertyKey.TryParseMember(key, out root, out number, out var found);
        descriptor = parsed ? found : null;
        return parsed;
    }

    public static string ListKey(string root) => $"{root}.channels";
}

public static class ChannelMemberDeclarations
{
    public const string IsOnMember = "isOn";

    public static ChannelDeclaration? Find(CapabilityAvailability channels, int number) =>
        channels.Channels?.FirstOrDefault(channel => channel.Number == number);

    public static bool IsDeclared(CapabilityAvailability channels, int number, string member)
    {
        var channel = Find(channels, number);
        if (channel is null)
        {
            return string.Equals(member, IsOnMember, StringComparison.Ordinal)
                && DeclaredChannelNumbersHelper.GetDeclaredNumbers(channels)?.Contains(number) == true;
        }

        return channel.Members is null
            ? string.Equals(member, IsOnMember, StringComparison.Ordinal)
            : channel.Members.Any(declared => string.Equals(declared.Member, member, StringComparison.Ordinal));
    }

    public static bool IsControllable(CapabilityAvailability channels, int number, string member)
    {
        if (!channels.Controllable || !IsDeclared(channels, number, member))
        {
            return false;
        }

        var channel = Find(channels, number);
        return channel?.Members is { } members
            ? members.First(declared => string.Equals(declared.Member, member, StringComparison.Ordinal)).Controllable
            : channel?.Controllable != false;
    }

    public static ChannelMemberDeclaration? Declaration(CapabilityAvailability channels, int number, string member) =>
        Find(channels, number)?.Members?.FirstOrDefault(declared => string.Equals(declared.Member, member, StringComparison.Ordinal));
}
