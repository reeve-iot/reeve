using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Authorization;

namespace Reeve.Infrastructure.Authentication;

public sealed class PatAuthenticationOptions : AuthenticationSchemeOptions { }

public sealed partial class PatAuthenticationHandler(
    IOptionsMonitor<PatAuthenticationOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IPersonalAccessTokenService tokenService,
    IAuditWriter auditWriter,
    PatRejectionWindow rejections,
    IServiceScopeFactory scopeFactory) : AuthenticationHandler<PatAuthenticationOptions>(options, loggerFactory, encoder)
{
    private const string BearerScheme = "Bearer";

    private readonly IPersonalAccessTokenService tokenService = tokenService;
    private readonly IAuditWriter auditWriter = auditWriter;
    private readonly IServiceScopeFactory scopeFactory = scopeFactory;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return AuthenticateResult.NoResult();
        }

        if (!TryExtractBearerValue(header, out var rawToken))
        {
            return AuthenticateResult.NoResult();
        }

        if (!rawToken.StartsWith(PatAuthenticationDefaults.TokenPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        var resolution = await tokenService.ResolveAsync(rawToken, Scheme.Name, Context.RequestAborted);
        if (!resolution.Succeeded)
        {
            if (resolution.TokenId == Guid.Empty)
            {
                LogUnknownBearerRefused(Logger, resolution.Reason);
            }
            else
            {
                await EmitRejectionAuditAsync(resolution.Reason!.Value, resolution.TokenId);
            }

            return AuthenticateResult.Fail($"Invalid personal access token ({resolution.Reason}).");
        }

        var ipAllowlistClaim = resolution.Principal!.FindFirst(PatScopeClaims.IpAllowlistJsonClaim)?.Value;
        if (!string.IsNullOrWhiteSpace(ipAllowlistClaim))
        {
            var clientIp = ResolveClientIp();
            if (clientIp is null || !IsIpAllowed(ipAllowlistClaim, clientIp, out var allowlistMatched) || !allowlistMatched)
            {
                await EmitRejectionAuditAsync(PatRejectionReason.IpNotAllowed, resolution.TokenId);
                return AuthenticateResult.Fail("Personal access token rejected (source IP not in allowlist).");
            }
        }

        var tokenId = resolution.TokenId;
        _ = Task.Run(async () =>
        {
            using var scope = scopeFactory.CreateScope();
            var scopedService = scope.ServiceProvider.GetRequiredService<IPersonalAccessTokenService>();
            await scopedService.RecordUsageAsync(tokenId);
        }, CancellationToken.None);

        var ticket = new AuthenticationTicket(resolution.Principal, Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }

    private IPAddress? ResolveClientIp()
    {
        var remote = Context.Features.Get<IHttpConnectionFeature>()?.RemoteIpAddress
            ?? Context.Connection.RemoteIpAddress;
        return remote;
    }

    private static bool IsIpAllowed(string allowlistJson, IPAddress candidate, out bool matched)
    {
        matched = false;
        List<string>? entries;
        try
        {
            entries = JsonSerializer.Deserialize<List<string>>(allowlistJson);
        }
        catch (JsonException)
        {
            return false;
        }

        if (entries is null || entries.Count == 0)
        {
            return false;
        }

        IReadOnlyList<CidrMatcher.CidrRange> ranges;
        try
        {
            ranges = CidrMatcher.ParseAll(entries);
        }
        catch (FormatException)
        {
            return false;
        }

        matched = CidrMatcher.ContainsAny(ranges, candidate);
        return true;
    }

    private async Task EmitRejectionAuditAsync(PatRejectionReason reason, Guid tokenId)
    {
        if (!rejections.Opens(tokenId, reason, out var unrecorded))
        {
            return;
        }

        try
        {
            var metadata = new { reason = ToSnakeCase(reason), tokenId, refusedSincePreviousEntry = unrecorded };

            var action = reason == PatRejectionReason.IpNotAllowed ? "auth.pat.ip-mismatch" : "auth.pat.rejected";

            await auditWriter.WriteAsync(
                new AuditEntry(
                    ActorUserId: null,
                    Action: action,
                    EntityType: "auth",
                    EntityId: tokenId,
                    Metadata: metadata),
                Context.RequestAborted);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to write PAT rejection audit for reason {Reason}.", reason);
        }
    }

    internal static string ToSnakeCase(PatRejectionReason reason) => reason switch
    {
        PatRejectionReason.InvalidFormat => "invalid_format",
        PatRejectionReason.NotFound => "not_found",
        PatRejectionReason.Expired => "expired",
        PatRejectionReason.Revoked => "revoked",
        PatRejectionReason.IpNotAllowed => "ip_not_allowed",
        _ => reason.ToString().ToLowerInvariant()
    };

    private static bool TryExtractBearerValue(string header, out string value)
    {
        value = string.Empty;
        var trimmed = header.AsSpan().TrimStart();
        if (trimmed.Length <= BearerScheme.Length)
        {
            return false;
        }

        if (!trimmed[..BearerScheme.Length].Equals(BearerScheme.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = trimmed[BearerScheme.Length..];
        if (rest.Length == 0 || (rest[0] != ' ' && rest[0] != '\t'))
        {
            return false;
        }

        value = rest.TrimStart().ToString();
        return value.Length > 0;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Refused a bearer value that names no known personal access token ({Reason}).")]
    private static partial void LogUnknownBearerRefused(ILogger logger, PatRejectionReason? reason);
}
