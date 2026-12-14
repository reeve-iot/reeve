using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintRepositoryUrlAdmission(
    RepositoryHostPolicy hostPolicy,
    SsrfGuard ssrfGuard,
    IBlockedEgressRecorder blockedEgressRecorder)
{
    public void EnsureAdmissible(AddBlueprintRepositoryRequest request, Guid userId)
    {
        if (request.CredentialId is not null
            && !RepositoryAuthorization.CredentialCanBeScopedTo(request.Url))
            throw new InvalidBlueprintRepositoryUrlException(
                request.Url,
                RepositoryAuthorization.UnscopedCredentialReason,
                RepositoryAuthorization.UnscopedCredentialDetail);

        ValidateTemplate(request.Url, request.RawUrlTemplate);

        EnsureNotBlocked(request.Url, request.Url, userId);

        if ((string.IsNullOrWhiteSpace(request.RawUrlTemplate) || BlueprintRevisionProbe.UsesProviderApi(request.Url))
            && !hostPolicy.IsAllowed(request.Url))
            throw new InvalidBlueprintRepositoryUrlException(request.Url, detail: RepositoryHostPolicy.RefusalDetail(request.Url));

        if (string.IsNullOrWhiteSpace(request.RawUrlTemplate))
            return;

        var resolvedTemplate = request.RawUrlTemplate
            .Replace(BlueprintRepositorySource.BranchPlaceholder, "main", StringComparison.Ordinal)
            .Replace(BlueprintRepositorySource.PathPlaceholder, "reeve-blueprints.json", StringComparison.Ordinal);
        EnsureNotBlocked(resolvedTemplate, request.RawUrlTemplate, userId);
        if (!hostPolicy.IsAllowed(resolvedTemplate))
            throw new InvalidBlueprintRepositoryUrlException(request.RawUrlTemplate, detail: RepositoryHostPolicy.RefusalDetail(resolvedTemplate));
    }

    public static void ValidateTemplate(string url, string? rawUrlTemplate)
    {
        if (string.IsNullOrWhiteSpace(rawUrlTemplate))
            return;

        if (!rawUrlTemplate.Contains(BlueprintRepositorySource.BranchPlaceholder, StringComparison.Ordinal) ||
            !rawUrlTemplate.Contains(BlueprintRepositorySource.PathPlaceholder, StringComparison.Ordinal))
        {
            throw new InvalidBlueprintRepositoryUrlException(url);
        }

        if (!Uri.TryCreate(rawUrlTemplate.Replace(BlueprintRepositorySource.BranchPlaceholder, "main").Replace(BlueprintRepositorySource.PathPlaceholder, "reeve-blueprints.json"), UriKind.Absolute, out _))
            throw new InvalidBlueprintRepositoryUrlException(url);
    }

    private void EnsureNotBlocked(string url, string refusedUrl, Guid userId)
    {
        try { ssrfGuard.ValidateUrl(url); }
        catch (SsrfBlockedException ex)
        {
            RecordBoundaryEgressBlock(ex, url, userId);
            throw new InvalidBlueprintRepositoryUrlException(refusedUrl, detail: ex.RefusalDetail);
        }
    }

    private void RecordBoundaryEgressBlock(SsrfBlockedException ex, string url, Guid actorUserId)
        => blockedEgressRecorder.Record(new BlockedEgressSignal(
            Host: ex.Host,
            Port: ex.Port,
            Scheme: Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Scheme : null,
            ResolvedIp: ex.ResolvedIp?.ToString(),
            Reason: ex.Reason.ToString(),
            Subsystem: "core:blueprints",
            PluginTypeId: null,
            PluginInstanceId: null,
            WorkflowExecutionId: null,
            ActorUserId: actorUserId));
}
