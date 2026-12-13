using System.Net;

namespace Reeve.Egress;

public sealed class SafeRedirectHandler : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<RedirectDestinationPolicy> DestinationPolicyKey =
        new("Reeve.RedirectDestinationPolicy");

    private const int MaxRedirects = 5;

    private const string GitLabTokenHeader = "PRIVATE-TOKEN";

    private static readonly HashSet<string> CrossHostSafeHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Charset", "Accept-Encoding", "Accept-Language", "User-Agent",
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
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

            if (request.Options.TryGetValue(DestinationPolicyKey, out var policy) && !policy.IsAllowed(target))
            {
                response.Dispose();
                throw new RedirectRefusedException(request.RequestUri!, target, policy.RefusalReason);
            }

            var next = BuildRedirectRequest(request, target);
            if (policy is not null)
                next.Options.Set(DestinationPolicyKey, policy);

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
        foreach (var header in request.Headers)
        {
            if (crossedBoundary && !CrossHostSafeHeaders.Contains(header.Key))
                continue;
            if (!gitLabTokenStays && string.Equals(header.Key, GitLabTokenHeader, StringComparison.OrdinalIgnoreCase))
                continue;
            next.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return next;
    }

    private static bool IsRedirect(HttpStatusCode status) => status switch
    {
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect => true,
        _ => false,
    };
}

public sealed record RedirectDestinationPolicy(Func<Uri, bool> IsAllowed, string RefusalReason);

public sealed class RedirectRefusedException(Uri from, Uri target, string refusalReason)
    : HttpRequestException(
        $"The redirect from {from.Scheme}://{from.Authority} to {target.Scheme}://{target.Authority} was refused: {refusalReason}")
{
    public const string ReasonCode = "redirect_destination_refused";

    public Uri From { get; } = from;

    public Uri Target { get; } = target;
}
