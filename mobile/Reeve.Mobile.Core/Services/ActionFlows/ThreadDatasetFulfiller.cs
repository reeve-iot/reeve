using System.Globalization;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Core.Services.ActionFlows;

public sealed class ThreadDatasetFulfiller(IThreadCredentialsBoundary credentials) : IClientValueFulfiller, IPlatformPromptSource
{
    public const string ThreadKind = "thread.active-operational-dataset";

    public const string ExtendedPanIdsHint = "extendedPanIds";

    public const string NetworkNamesHint = "networkNames";

    public const string PickTitle = "Which Thread network?";
    public const string ConfirmTitle = "Use this Thread network?";
    public const string ConfirmAccept = "Use it";
    public const string ConfirmCancel = "Cancel";
    public const string NothingSeenByReeve = "Reeve does not see a Thread network right now, so there is nothing to match this phone against.";
    public const string CouldNotReadPhone =
        "This phone could not read its Thread networks. Update Google Play services, make sure you are on the home network, and try again.";

    public const string Waiting = "Asking Google Play services for this phone's Thread networks. This can take a few seconds, and up to half a minute if it is slow.";

    public const string ConsentStillOpen =
        "A Google screen about this phone's Thread networks is still open. Finish or close it, then try again.";

    public string Kind => ThreadKind;

    public string? WaitingText => Waiting;

    public bool IsPromptShowing => credentials.IsConsentShowing;

    public async Task<ClientValueOutcome> FulfilAsync(
        ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct)
    {
        var seen = ParseSeen(request.Hints);
        if (seen.Count == 0)
        {
            return ClientValueOutcome.NothingToOffer(NothingSeenByReeve);
        }

        var answer = await credentials.GetAllActiveCredentialsAsync(ct);
        if (answer.Status == ThreadCredentialsStatus.Failed)
        {
            answer = await credentials.GetPreferredCredentialsAsync(ct);
        }

        if (answer.Status == ThreadCredentialsStatus.Declined)
        {
            return ClientValueOutcome.Declined();
        }

        if (answer.Status == ThreadCredentialsStatus.Busy)
        {
            return ClientValueOutcome.Unavailable(ConsentStillOpen);
        }

        if (answer.Status == ThreadCredentialsStatus.Failed)
        {
            return ClientValueOutcome.Unavailable(CouldNotReadPhone);
        }

        var known = answer.Networks
            .Where(network => network.OperationalDatasetTlv.Length > 0)
            .Select(network => (Network: network, Key: NormalisePanId(network.ExtendedPanId)))
            .DistinctBy(entry => entry.Key)
            .ToList();
        var matches = known.Where(entry => seen.ContainsKey(entry.Key)).Select(entry => entry.Network).ToList();
        credentials.Note(
            $"match: reeve sees {seen.Count} [{string.Join(", ", seen.Keys)}], phone knows {known.Count} "
            + $"[{string.Join(", ", known.Select(entry => entry.Key))}], matched {matches.Count} "
            + $"[{string.Join(", ", matches.Select(match => NormalisePanId(match.ExtendedPanId)))}]");

        if (matches.Count == 0)
        {
            return ClientValueOutcome.NothingToOffer(DescribeMismatch(seen, known.Select(entry => entry.Network)));
        }

        var chosen = matches[0];
        if (matches.Count > 1)
        {
            var index = await chooser.PickAsync(
                PickTitle,
                "This phone knows more than one network Reeve sees.",
                [.. matches.Select(match => new ClientValueChoice(match.NetworkName, Describe(match.ExtendedPanId)))],
                ct);
            if (index is not { } picked || picked < 0 || picked >= matches.Count)
            {
                return ClientValueOutcome.Declined();
            }

            chosen = matches[picked];
        }

        var accepted = await chooser.ConfirmAsync(
            ConfirmTitle,
            $"{chosen.NetworkName}\n{Describe(chosen.ExtendedPanId)}\n\nReeve will receive this network's credentials so it can join it.",
            ConfirmAccept,
            ConfirmCancel,
            ct);

        return accepted ? ClientValueOutcome.Supplied(chosen.OperationalDatasetTlv) : ClientValueOutcome.Declined();
    }

    private static Dictionary<string, string?> ParseSeen(IReadOnlyDictionary<string, string> hints)
    {
        var seen = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!hints.TryGetValue(ExtendedPanIdsHint, out var rawIds))
        {
            return seen;
        }

        var ids = rawIds.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var names = hints.TryGetValue(NetworkNamesHint, out var rawNames)
            ? rawNames.Split(',', StringSplitOptions.TrimEntries)
            : [];

        var paired = names.Length == ids.Length;
        for (var i = 0; i < ids.Length; i++)
        {
            var key = NormalisePanId(ids[i]);
            if (key.Length > 0)
            {
                seen.TryAdd(key, paired && names[i].Length > 0 ? names[i] : null);
            }
        }

        return seen;
    }

    private static string NormalisePanId(string value)
    {
        var trimmed = value.AsSpan().Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }

        return new([.. trimmed.ToString().Where(Uri.IsHexDigit).Select(char.ToUpperInvariant)]);
    }

    private static string Describe(string extendedPanId) =>
        string.Create(CultureInfo.InvariantCulture, $"Extended PAN id {NormalisePanId(extendedPanId)}");

    private static string DescribeMismatch(
        Dictionary<string, string?> seen, IEnumerable<ThreadNetworkInfo> phone)
    {
        var reeve = string.Join(", ", seen.Select(entry => entry.Value is { } name ? $"{name} ({entry.Key})" : entry.Key));
        var phoneList = string.Join(", ", phone.Select(network => $"{network.NetworkName} ({NormalisePanId(network.ExtendedPanId)})"));
        return $"None of the Thread networks this phone knows is one Reeve sees. Reeve sees: {reeve}. "
            + $"This phone knows: {(phoneList.Length == 0 ? "none" : phoneList)}. Nothing was sent.";
    }
}
