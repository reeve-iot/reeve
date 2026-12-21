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

    public static CapabilityAvailability Instance(
        CapabilityAvailability channels, int number, string member, string key, CanonicalCapabilityDescriptor memberEntry)
    {
        var declaration = Declaration(channels, number, member);
        return new CapabilityAvailability(
            key, memberEntry.Kind, Controllable: true, memberEntry.Label,
            AllowedTokens: declaration?.AllowedTokens, Unit: memberEntry.Unit,
            Min: declaration?.Min, Max: declaration?.Max, Step: declaration?.Step);
    }

    public static IEnumerable<(string Key, CapabilityKind Kind)> DeclaredMemberKeys(CapabilityAvailability channels)
    {
        if (channels.Kind != CapabilityKind.Channel) yield break;
        foreach (var number in DeclaredChannelNumbersHelper.GetDeclaredNumbers(channels) ?? new HashSet<int>())
        {
            var members = Find(channels, number)?.Members?.Select(declared => declared.Member) ?? [IsOnMember];
            foreach (var member in members)
            {
                var key = $"{channels.Key}[{number}].{member}";
                if (CanonicalPropertyKey.TryParseMember(key, out _, out _, out var entry))
                    yield return (key, entry.Kind);
                else if (member == IsOnMember)
                    yield return (key, CapabilityKind.Toggle);
            }
        }
    }
}
