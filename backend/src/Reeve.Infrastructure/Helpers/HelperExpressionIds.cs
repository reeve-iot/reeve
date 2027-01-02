using System.Text;
using Reeve.Application.Helpers;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal abstract record HelperNameUse(int Start, int Length)
{
    internal sealed record OfDevice(int Start, int Length, string Device) : HelperNameUse(Start, Length);

    internal sealed record OfDeviceHelper(int Start, int Length, string Device, string Helper) : HelperNameUse(Start, Length);

    internal sealed record OfStandalone(int Start, int Length, string Name) : HelperNameUse(Start, Length);
}

internal sealed record HelperStorageDevices(
    IReadOnlySet<Guid> Live,
    IReadOnlySet<Guid> Visible,
    ILookup<string, Guid> VisibleByName,
    ILookup<(Guid Device, string Name), Guid> Helpers,
    IReadOnlyDictionary<string, Guid> Standalone);

internal sealed record HelperExpressionConversion(
    string Body,
    IReadOnlyList<HelperReplacedText> Replaced,
    IReadOnlyList<HelperExpressionStorage.Refused> Refusals);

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

    internal static IReadOnlyList<HelperNameUse> NameUses(string expressionBody)
    {
        try
        {
            return
            [
                .. new ExpressionLexer(expressionBody).Tokenize()
                    .Where(token => token.Kind == TokenKind.Variable)
                    .Select(UseOf)
                    .OfType<HelperNameUse>(),
            ];
        }
        catch (ExpressionSyntaxException)
        {
            return [];
        }
    }

    internal static HelperExpressionStorage Store(
        string expressionBody, IReadOnlyList<HelperNameUse> uses, HelperStorageDevices devices)
    {
        var converted = Convert(expressionBody, uses, devices);
        return converted.Refusals is [var first, ..]
            ? first
            : new HelperExpressionStorage.Stored(converted.Body, converted.Replaced.Count == 0 ? null : converted.Replaced);
    }

    internal static HelperExpressionConversion Convert(
        string expressionBody, IReadOnlyList<HelperNameUse> uses, HelperStorageDevices devices)
    {
        var stored = new StringBuilder();
        var copied = 0;
        var replaced = new List<HelperReplacedText>();
        var refusals = new List<HelperExpressionStorage.Refused>();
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
                    refusals.Add(new HelperExpressionStorage.Refused(NamedBy(use), fault.Reason, use.Start));
                    break;
                case var target:
                    throw new InvalidOperationException($"Unknown storage target {target.GetType().Name}.");
            }
        }

        return new HelperExpressionConversion(
            stored.Append(expressionBody, copied, expressionBody.Length - copied).ToString(), replaced, refusals);
    }

    internal static string NameStandalone(string expressionBody, Func<Guid, string?> nameOf)
    {
        var written = new StringBuilder();
        var copied = 0;
        foreach (var use in NameUses(expressionBody).OfType<HelperNameUse.OfStandalone>())
        {
            if (HelperIdSegment.Of(use.Name) is not { } id || nameOf(id) is not { } name)
                continue;
            written.Append(expressionBody, copied, use.Start - copied).Append(name);
            copied = use.Start + use.Length;
        }

        return written.Append(expressionBody, copied, expressionBody.Length - copied).ToString();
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

    private static HelperNameUse? UseOf(Token token)
    {
        var path = token.Text;
        var start = token.Position + "${".Length;
        foreach (var prefix in DevicePrefixes)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var end = path.AsSpan(prefix.Length).IndexOfAny('.', '[');
            var length = end < 0 ? path.Length - prefix.Length : end;
            return new HelperNameUse.OfDevice(start + prefix.Length, length, path.Substring(prefix.Length, length));
        }

        var helperStart = start + HelperNamespace.Length + 1;
        var helperLength = path.Length - HelperNamespace.Length - 1;
        return path.Contains('[') ? null : path.Split('.') switch
        {
            [HelperNamespace, var name] => new HelperNameUse.OfStandalone(helperStart, helperLength, name),
            [HelperNamespace, var device, var helper] => new HelperNameUse.OfDeviceHelper(helperStart, helperLength, device, helper),
            _ => null,
        };
    }

    private static Target TargetOf(HelperNameUse use, HelperStorageDevices devices) => use switch
    {
        HelperNameUse.OfDevice read => DeviceTargetOf(OwnerOf(read.Device, devices)),
        HelperNameUse.OfDeviceHelper read => HelperTargetOf(OwnerOf(read.Device, devices), read.Helper, devices),
        HelperNameUse.OfStandalone read => devices.Standalone.TryGetValue(read.Name, out var id)
            ? new Target.Becomes(id)
            : new Target.AsWritten(),
        _ => throw new InvalidOperationException($"Unknown name use {use.GetType().Name}."),
    };

    private static HelperNamedReference NamedBy(HelperNameUse use) => use switch
    {
        HelperNameUse.OfDevice read => new HelperNamedReference(read.Device, null),
        HelperNameUse.OfDeviceHelper read => new HelperNamedReference(read.Device, read.Helper),
        _ => throw new InvalidOperationException($"A {use.GetType().Name} is never refused."),
    };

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
