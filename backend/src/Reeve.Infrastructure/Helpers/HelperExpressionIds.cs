using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal static class HelperExpressionIds
{
    private static readonly string[] DevicePrefixes = ["device.", "deviceRaw."];

    private const int IdLength = 32;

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
