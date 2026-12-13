using System.Net;

namespace Reeve.Egress;

public sealed class SafeRedirectHandler : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<EgressDestinationPolicy> DestinationAllowedKey =
        new("Reeve.RedirectDestinationAllowed");

    public static readonly HttpRequestOptionsKey<Func<Uri, bool>> CredentialScopeKey =
        new("Reeve.RedirectCredentialScope");

    private const int MaxRedirects = 5;

    private const string GitLabTokenHeader = "PRIVATE-TOKEN";

    private static readonly HashSet<string> CrossHostSafeHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Charset", "Accept-Encoding", "Accept-Language", "User-Agent",
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Options.TryGetValue(DestinationAllowedKey, out var destinations)
            && !destinations.IsAllowed(request.RequestUri!))
            throw new EgressDestinationRefusedException(null, request.RequestUri!, destinations.PolicyName);

        var response = await base.SendAsync(request, cancellationToken);

        if (request.Method != HttpMethod.Get)
            return response;


        for (var hop = 0; hop < MaxRedirects && IsRedirect(response.StatusCode); hop++)
        {
            var location = response.Headers.Location;
            if (location is null)
                return response;

            var target = location.IsAbsoluteUri ? location : new Uri(request.RequestUri!, location);
            if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
                return response;
            if (request.RequestUri!.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp)
                return response;

            if (destinations is not null && !destinations.IsAllowed(target))
            {
                response.Dispose();
                throw new EgressDestinationRefusedException(request.RequestUri, target, destinations.PolicyName);
            }

            var next = BuildRedirectRequest(request, target);
            if (destinations is not null)
                next.Options.Set(DestinationAllowedKey, destinations);

            response.Dispose();
            request = next;
            response = await base.SendAsync(next, cancellationToken);
        }

        if (IsRedirect(response.StatusCode))
        {
            response.Dispose();
            throw new HttpRequestException($"Exceeded the maximum of {MaxRedirects} redirects.");
        }

        return response;
    }

    private static HttpRequestMessage BuildRedirectRequest(HttpRequestMessage request, Uri target)
    {
        var next = new HttpRequestMessage(HttpMethod.Get, target);
        if (request.Options.TryGetValue(EgressPathRedaction.RecordedPathKey, out _))
            next.Options.Set(EgressPathRedaction.RecordedPathKey, EgressPathRedaction.Redact(next));
        var current = request.RequestUri!;
        var hostChanged = !string.Equals(target.Host, current.Host, StringComparison.OrdinalIgnoreCase);
        var portChanged = target.Port != current.Port;
        var crossedBoundary = hostChanged || portChanged;
        var gitLabTokenStays = GitLabRedirects.StaysInProject(current, target);
        var credentialScope = request.Options.TryGetValue(CredentialScopeKey, out var scope) ? scope : null;
        if (credentialScope is not null)
            next.Options.Set(CredentialScopeKey, credentialScope);
        var credentialsStay = credentialScope?.Invoke(target) ?? true;
        foreach (var header in request.Headers)
        {
            if (crossedBoundary && !CrossHostSafeHeaders.Contains(header.Key))
                continue;
            if (!gitLabTokenStays && string.Equals(header.Key, GitLabTokenHeader, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!credentialsStay && IsCredentialHeader(header.Key))
                continue;
            next.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return next;
    }

    private static bool IsCredentialHeader(string name) =>
        string.Equals(name, GitLabTokenHeader, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode status) => status switch
    {
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect => true,
        _ => false,
    };
}
