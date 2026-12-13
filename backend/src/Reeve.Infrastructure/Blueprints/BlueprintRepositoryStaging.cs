using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal enum BlueprintStagingSyncOutcome
{
    Unchanged,

    Changed,
}

internal readonly record struct BlueprintStagingSyncResult(
    BlueprintStagingSyncOutcome Outcome,
    string? ResolvedSha);

internal sealed class BlueprintRepositoryStaging(
    IHttpClientFactory httpClientFactory,
    IRepositoryCredentialStore credentialStore,
    ISystemClock clock,
    IOptions<BlueprintsOptions> options,
    BlueprintCacheBlobs blobs,
    IServiceScopeFactory scopeFactory,
    RepositoryHostPolicy hostPolicy)
{
    private int MaxManifestSizeBytes => options.Value.EffectiveMaxManifestSizeBytes;

    public async Task<BlueprintStagingSyncResult> SyncToStagingAsync(
        ReeveDbContext dbContext, BlueprintRepository repo, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        repo.MarkSyncInProgress();

        Func<Exception?, Exception>? withheld = null;
        try
        {
            var client = httpClientFactory.CreateClient("blueprints");
            string? token = null;
            if (repo.CredentialId is not null && !RepositoryAuthorization.CredentialCanBeScopedTo(repo.Url))
                withheld = inner => new RepositoryCredentialWithheldException(repo.Url, inner);
            else
            {
                var grant = await RepositoryAuthorization.GrantAsync(credentialStore, repo.CredentialId, repo.Url, cancellationToken);
                token = grant.Token;
                if (grant.Withheld is { } withholding)
                    withheld = withholding.Refusal;
            }

            var source = new SourceAccess(client, repo, token);

            var currentSha = await BlueprintRevisionProbe.GetCurrentCommitShaAsync(source.Client, hostPolicy, repo, source.Token, cancellationToken);

            if (await SettleUnchangedAsync(dbContext, repo, currentSha, fetchWhenRevisionUnknown, withheld, cancellationToken))
                return new BlueprintStagingSyncResult(BlueprintStagingSyncOutcome.Unchanged, repo.LastCommitSha);

            var blueprints = await ReadManifestBlueprintsAsync(source, cancellationToken);

            var now = clock.UtcNow;
            var stagedIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var blueprintEl in blueprints.EnumerateArray())
                await StageBlueprintAsync(dbContext, source, blueprintEl, stagedIds, now, cancellationToken);

            repo.MarkSyncSuccess(repo.LastCommitSha);

            return new BlueprintStagingSyncResult(BlueprintStagingSyncOutcome.Changed, currentSha);
        }
        catch (Exception ex) when (withheld is not null && ex is not OperationCanceledException)
        {
            throw MarkWithheld(repo, ex, withheld);
        }
        catch (Exception ex)
        {
            repo.MarkSyncError(ex.Message);
            throw;
        }
    }

    private readonly record struct SourceAccess(HttpClient Client, BlueprintRepository Repo, string? Token);

    private async Task<bool> SettleUnchangedAsync(
        ReeveDbContext dbContext, BlueprintRepository repo, string? currentSha, bool fetchWhenRevisionUnknown,
        Func<Exception?, Exception>? withheld, CancellationToken cancellationToken)
    {
        if (currentSha == null && withheld is not null)
            throw withheld(null);

        if (currentSha == null && !fetchWhenRevisionUnknown)
        {
            repo.MarkSyncSuccess(repo.LastCommitSha);
            return true;
        }

        if (currentSha != null && currentSha == repo.LastCommitSha &&
            await IsLiveCatalogMaterializedAsync(dbContext, repo.Id, cancellationToken))
        {
            repo.MarkSyncSuccess(currentSha);
            return true;
        }

        return false;
    }

    private async Task<JsonElement> ReadManifestBlueprintsAsync(SourceAccess source, CancellationToken cancellationToken)
    {
        var manifestUrl = BlueprintRepositorySource.ManifestUrl(source.Repo);
        using var manifestResponse = await BlueprintRepositorySource.SendAuthorizedGetAsync(
            source.Client, hostPolicy, manifestUrl, source.Repo.Url, source.Token, cancellationToken);
        manifestResponse.EnsureSuccessStatusCode();

        var manifestContent = await manifestResponse.Content.ReadAsStringAsync(cancellationToken);
        var manifestDoc = JsonDocument.Parse(manifestContent);

        if (!manifestDoc.RootElement.TryGetProperty("schemaVersion", out var schemaVersionEl) ||
            schemaVersionEl.GetInt32() != 1)
        {
            throw new InvalidBlueprintManifestException("schemaVersion must be 1");
        }

        if (!manifestDoc.RootElement.TryGetProperty("blueprints", out var blueprintsEl) ||
            blueprintsEl.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidBlueprintManifestException("blueprints array is required");
        }

        return blueprintsEl;
    }

    private async Task StageBlueprintAsync(
        ReeveDbContext dbContext, SourceAccess source, JsonElement blueprintEl, HashSet<string> stagedIds,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var manifestEntry = ParseManifestEntry(blueprintEl);

        ValidateManifestEntry(manifestEntry);
        if (!stagedIds.Add(manifestEntry.Id))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' is listed more than once");

        var fileUrl = BlueprintRepositorySource.FileUrl(source.Repo, manifestEntry.File);
        using var contentResponse = await BlueprintRepositorySource.SendAuthorizedGetAsync(
            source.Client, hostPolicy, fileUrl, source.Repo.Url, source.Token, cancellationToken);
        contentResponse.EnsureSuccessStatusCode();
        var contentJson = await contentResponse.Content.ReadAsStringAsync(cancellationToken);

        await EnsureContentAdmissibleAsync(manifestEntry.Id, contentJson, cancellationToken);

        var isTampered = !VerifyChecksum(contentJson, manifestEntry.Checksum);

        var stagingEntry = new BlueprintRepositoryReleaseStaging(
            Guid.NewGuid(), source.Repo.Id, manifestEntry.Id, manifestEntry.Version,
            manifestEntry.Checksum, isTampered, now);
        dbContext.BlueprintRepositoryReleasesStagings.Add(stagingEntry);

        await blobs.WriteAsync(stagingEntry.StagingManifestKey, blueprintEl.GetRawText(), cancellationToken);
        await blobs.WriteAsync(stagingEntry.StagingContentKey, contentJson, cancellationToken);
    }

    private static BlueprintManifestEntry ParseManifestEntry(JsonElement blueprintEl)
    {
        BlueprintManifestEntry? manifestEntry;
        try
        {
            manifestEntry = JsonSerializer.Deserialize<BlueprintManifestEntry>(blueprintEl.GetRawText(),
                BlueprintJson.CaseInsensitive);
        }
        catch (JsonException ex)
        {
            throw new InvalidBlueprintManifestException($"a blueprint entry is not a valid manifest entry: {ex.Message}");
        }

        return manifestEntry ?? throw new InvalidBlueprintManifestException("blueprint entry is required");
    }

    private async Task EnsureContentAdmissibleAsync(string blueprintId, string contentJson, CancellationToken cancellationToken)
    {
        if (contentJson.Length > MaxManifestSizeBytes)
        {
            await WriteSchemaRejectedAuditAsync(
                blueprintId, "content exceeds 2 MiB size limit", cancellationToken);
            throw new InvalidBlueprintManifestException(
                $"blueprint '{blueprintId}' content exceeds the 2 MiB size limit");
        }

        try
        {
            using var contentDoc = JsonDocument.Parse(contentJson);
            BlueprintInputSchemaValidator.ValidateAndParse(blueprintId, contentDoc.RootElement);
        }
        catch (InvalidBlueprintInputSchemaException ex)
        {
            await WriteSchemaRejectedAuditAsync(blueprintId, ex.Message, cancellationToken);
            throw new InvalidBlueprintManifestException(ex.Message);
        }
    }

    private static Exception MarkWithheld(BlueprintRepository repo, Exception ex, Func<Exception?, Exception> withheld)
    {
        var refusal = ex is RepositoryCredentialWithheldException or RepositoryCredentialOutOfScopeException ? ex : withheld(ex);
        repo.MarkSyncError(refusal.Message);
        return refusal;
    }

    private async Task WriteSchemaRejectedAuditAsync(string blueprintId, string reason, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var scopedAuditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await scopedAuditWriter.WriteAsync(
            new AuditEntry(null, "blueprint.schema.rejected", "Blueprint", Guid.Empty,
                new { Id = blueprintId, reason }),
            cancellationToken);
    }

    private static void ValidateManifestEntry(BlueprintManifestEntry manifestEntry)
    {
        if (string.IsNullOrWhiteSpace(manifestEntry.Id))
            throw new InvalidBlueprintManifestException("blueprint id is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Name))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' name is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Version))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' version is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.File))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' file is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Checksum))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' checksum is required");
    }

    private static bool VerifyChecksum(string content, string expectedChecksum)
    {
        if (string.IsNullOrWhiteSpace(expectedChecksum))
            return false;

        var expected = expectedChecksum.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? expectedChecksum["sha256:".Length..]
            : expectedChecksum;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        var actual = Convert.ToHexString(bytes).ToLowerInvariant();

        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> IsLiveCatalogMaterializedAsync(
        ReeveDbContext dbContext, Guid repositoryId, CancellationToken ct)
    {
        var entries = await dbContext.BlueprintCacheEntries
            .AsNoTracking()
            .Where(e => e.RepositoryId == repositoryId)
            .ToListAsync(ct);

        if (entries.Count == 0)
            return false;

        foreach (var entry in entries)
        {
            if (!await blobs.Storage.ExistsAsync(entry.ManifestKey, ct))
                return false;
            if (!await blobs.Storage.ExistsAsync(entry.ContentKey, ct))
                return false;
        }

        return true;
    }
}
