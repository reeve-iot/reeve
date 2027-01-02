using System.Text;
using Reeve.Application.Helpers;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal sealed record HelperDeviceUse(int Start, int Length, string Device, string? Helper);

internal sealed record HelperStorageDevices(
    IReadOnlySet<Guid> Live,
    IReadOnlySet<Guid> Visible,
    ILookup<string, Guid> VisibleByName,
    ILookup<(Guid Device, string Name), Guid> Helpers);

internal static class HelperExpressionIds
{
    private static readonly string[] DevicePrefixes = ["device.", "deviceRaw."];

    private const string HelperNamespace = "helper";

    private const int IdLength = 32;

    private abstract record Target
    {
        internal sealed record AsWritten : Target;

        internal sealed record Becomes(Guid Id) : Target;

        internal sealed record Fault(HelperNameFault Reason) : Target;
    }

    private abstract record Owner
    {
        internal sealed record ById(Guid Id) : Owner;

        internal sealed record ByName(Guid Id) : Owner;

        internal sealed record UnknownId : Owner;

        internal sealed record Fault(HelperNameFault Reason) : Owner;
    }

    internal static IReadOnlyList<HelperDeviceUse> DeviceUses(string expressionBody)
    {
        try
        {
            return
            [
                .. new ExpressionLexer(expressionBody).Tokenize()
                    .Where(token => token.Kind == TokenKind.Variable)
                    .Select(UseOf)
                    .OfType<HelperDeviceUse>(),
            ];
        }
        catch (ExpressionSyntaxException)
        {
            return [];
        }
    }

    internal static HelperExpressionStorage Store(
        string expressionBody, IReadOnlyList<HelperDeviceUse> uses, HelperStorageDevices devices)
    {
        var stored = new StringBuilder();
        var copied = 0;
        var replaced = new List<HelperReplacedText>();
        foreach (var use in uses)
        {
            switch (TargetOf(use, devices))
            {
                case Target.AsWritten:
                    break;
                case Target.Becomes becomes:
                    stored.Append(expressionBody, copied, use.Start - copied).Append(becomes.Id.ToString("N"));
                    replaced.Add(new HelperReplacedText(use.Start, use.Length, IdLength));
                    copied = use.Start + use.Length;
                    break;
                case Target.Fault fault:
                    return new HelperExpressionStorage.Refused(new HelperNamedReference(use.Device, use.Helper), fault.Reason, use.Start);
                case var target:
                    throw new InvalidOperationException($"Unknown storage target {target.GetType().Name}.");
            }
        }

        return new HelperExpressionStorage.Stored(
            stored.Append(expressionBody, copied, expressionBody.Length - copied).ToString(),
            replaced.Count == 0 ? null : replaced);
    }

    internal static string ReplaceDevice(string expressionBody, Guid fromId, Guid toId)
    {
        var replacement = toId.ToString("N");
        var rewritten = expressionBody.ToCharArray();
        foreach (var token in new ExpressionLexer(expressionBody).Tokenize().Where(token => token.Kind == TokenKind.Variable))
        {
            if (DeviceIdStart(token.Text, fromId) is { } start)
                replacement.CopyTo(0, rewritten, token.Position + "${".Length + start, IdLength);
        }

        return new string(rewritten);
    }

    private static HelperDeviceUse? UseOf(Token token)
    {
        var path = token.Text;
        var start = token.Position + "${".Length;
        foreach (var prefix in DevicePrefixes)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var end = path.AsSpan(prefix.Length).IndexOfAny('.', '[');
            var length = end < 0 ? path.Length - prefix.Length : end;
            return new HelperDeviceUse(start + prefix.Length, length, path.Substring(prefix.Length, length), null);
        }

        var parts = path.Split('.');
        return parts is [HelperNamespace, var device, var helper] && !path.Contains('[')
            ? new HelperDeviceUse(start + HelperNamespace.Length + 1, path.Length - HelperNamespace.Length - 1, device, helper)
            : null;
    }

    private static Target TargetOf(HelperDeviceUse use, HelperStorageDevices devices) =>
        use.Helper is { } helper ? HelperTargetOf(OwnerOf(use.Device, devices), helper, devices) : DeviceTargetOf(OwnerOf(use.Device, devices));

    private static Target DeviceTargetOf(Owner owner) => owner switch
    {
        Owner.ById or Owner.UnknownId => new Target.AsWritten(),
        Owner.ByName named => new Target.Becomes(named.Id),
        Owner.Fault fault => new Target.Fault(fault.Reason),
        _ => throw new InvalidOperationException($"Unknown owner {owner.GetType().Name}."),
    };

    private static Target HelperTargetOf(Owner owner, string helper, HelperStorageDevices devices) => owner switch
    {
        Owner.ById byId when devices.Visible.Contains(byId.Id) => HelperOf(byId.Id, helper, devices),
        Owner.ByName named => HelperOf(named.Id, helper, devices),
        Owner.ById or Owner.UnknownId => new Target.Fault(HelperNameFault.None),
        Owner.Fault fault => new Target.Fault(fault.Reason),
        _ => throw new InvalidOperationException($"Unknown owner {owner.GetType().Name}."),
    };

    private static Target HelperOf(Guid deviceId, string name, HelperStorageDevices devices) =>
        devices.Helpers[(deviceId, name)].ToArray() switch
        {
            [] => new Target.Fault(HelperNameFault.None),
            [var only] => new Target.Becomes(only),
            _ => new Target.Fault(HelperNameFault.Several),
        };

    private static Owner OwnerOf(string segment, HelperStorageDevices devices)
    {
        var id = HelperIdSegment.Of(segment);
        if (id is { } live && devices.Live.Contains(live))
            return new Owner.ById(live);

        return devices.VisibleByName[segment].ToArray() switch
        {
            [] when id is not null => new Owner.UnknownId(),
            [] => new Owner.Fault(HelperNameFault.None),
            [var only] => new Owner.ByName(only),
            _ => new Owner.Fault(HelperNameFault.Several),
        };
    }

    private static int? DeviceIdStart(string path, Guid id)
    {
        foreach (var prefix in DevicePrefixes)
        {
            var end = prefix.Length + IdLength;
            if (path.StartsWith(prefix, StringComparison.Ordinal)
                && path.Length >= end
                && (path.Length == end || path[end] is '.' or '[')
                && HelperIdSegment.Of(path[prefix.Length..end]) == id)
                return prefix.Length;
        }

        return null;
    }
}
