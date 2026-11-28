using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Secrets;
using Reeve.Domain.Permissions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Secrets;

public sealed class WorkflowSecretCodec(
    IDataProtectionProvider dataProtection,
    ISecretProviderRegistry providers,
    CachedSecretResolver resolver,
    IKnownSecretRegistry knownSecrets,
    IAuthorizationService authorization,
    IOptionsMonitor<SecretReferenceOptions> options,
    ILogger<WorkflowSecretCodec> logger) : IWorkflowSecretCodec
{
    private const string Purpose = "Reeve.Automations.WorkflowSecrets.v1";
    private const string ProtectedPrefix = "enc:";

    public WorkflowSecretForm Classify(string value) =>
        value.StartsWith(ProtectedPrefix, StringComparison.Ordinal) ? WorkflowSecretForm.Protected
        : SecretReferenceParser.IsReference(value) ? WorkflowSecretForm.Reference
        : WorkflowSecretForm.Plain;

    public ValueTask<string> ProtectAsync(WorkflowSecretSite site, string plaintext, CancellationToken cancellationToken)
    {
        try
        {
            RequireSecretReferencesPolicy.ValidateWorkflowSecretProtection(options.CurrentValue.RequireReferences, providers);
        }
        catch (ArgumentException exception)
        {
            throw new WorkflowSecretRefusedException(exception.Message);
        }

        return ValueTask.FromResult(ProtectedPrefix + ProtectorOf(site.WorkflowId).Protect(plaintext));
    }

    public async ValueTask AdmitReferencesAsync(
        WorkflowSecretSave save, IReadOnlyList<string> bound, IReadOnlyList<string> unbound, CancellationToken cancellationToken)
    {
        if (bound.Count == 0 && unbound.Count == 0)
            return;

        try
        {
            await authorization.EnsurePermissionAsync(save.UserId, PermissionCodes.SecretsBind, cancellationToken).ConfigureAwait(false);
        }
        catch (PermissionDeniedException)
        {
            throw new WorkflowSecretRefusedException("Binding or dropping a secret reference needs the secrets.bind permission.");
        }

        foreach (var reference in bound)
        {
            try
            {
                SecretReferenceBindingPolicy.ValidateReference(reference, providers);
            }
            catch (SecretReferenceRefusedException exception)
            {
                throw new WorkflowSecretRefusedException(exception.Message);
            }
        }
    }

    public async ValueTask<string> RevealAsync(WorkflowSecretSite site, string stored, CancellationToken cancellationToken)
    {
        string revealed;
        switch (Classify(stored))
        {
            case WorkflowSecretForm.Protected:
                revealed = Unprotect(site, stored);
                break;
            case WorkflowSecretForm.Reference:
                revealed = await ResolveAsync(site, stored, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new WorkflowSecretUnresolvedException();
        }

        knownSecrets.Register($"workflow:{site.WorkflowId:D}:{site.CanvasPath}:{site.NodeId}:{site.Key}", revealed);
        return revealed;
    }

    private string Unprotect(WorkflowSecretSite site, string stored)
    {
        try
        {
            return ProtectorOf(site.WorkflowId).Unprotect(stored[ProtectedPrefix.Length..]);
        }
        catch (CryptographicException)
        {
            logger.LogWarning(
                "A protected header of workflow {WorkflowId} node {NodeId} cannot be read by this key ring: the key was lost, or the value was stored for another workflow.",
                site.WorkflowId, site.NodeId);
            throw new WorkflowSecretUnresolvedException();
        }
    }

    private async Task<string> ResolveAsync(WorkflowSecretSite site, string stored, CancellationToken cancellationToken)
    {
        try
        {
            var resolved = await resolver.ResolveAuditedAsync(stored[SecretReferenceParser.ReferencePrefix.Length..], cancellationToken)
                .ConfigureAwait(false);
            return resolved.Value.Value;
        }
        catch (SecretProviderException exception)
        {
            logger.LogWarning(
                "A secret reference of workflow {WorkflowId} node {NodeId} did not resolve ({FailureKind}).",
                site.WorkflowId, site.NodeId, exception.Kind);
            throw new WorkflowSecretUnresolvedException();
        }
    }

    private IDataProtector ProtectorOf(Guid workflowId) => dataProtection.CreateProtector(Purpose, workflowId.ToString("N"));
}
