using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Authentication;

public sealed class WorkloadRestAuthenticationOptions : AuthenticationSchemeOptions { }

public sealed partial class WorkloadRestAuthenticationHandler(
    IOptionsMonitor<WorkloadRestAuthenticationOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IWorkloadTokenService tokenService,
    IWorkloadInstanceRepository instanceRepository) : AuthenticationHandler<WorkloadRestAuthenticationOptions>(options, loggerFactory, encoder)
{
    private const string BearerScheme = "Bearer";

    private readonly IWorkloadTokenService tokenService = tokenService;
    private readonly IWorkloadInstanceRepository instanceRepository = instanceRepository;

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

        if (!rawToken.StartsWith(WorkloadRestAuthenticationDefaults.TokenPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        var token = await tokenService.ResolveAsync(rawToken, Context.RequestAborted);
        if (token is null)
        {
            Logger.LogDebug("Refused a bearer value that names no active workload token.");
            return AuthenticateResult.Fail("Invalid workload token.");
        }

        var instance = await instanceRepository.GetByIdAsync(token.InstanceId, Context.RequestAborted);
        if (instance is null || instance.State == WorkloadInstanceState.Terminating)
        {
            LogTokenInstanceUnavailable(Logger, token.Id, token.InstanceId, instance is null ? "gone" : "terminating");
            return AuthenticateResult.Fail("Workload instance is not available.");
        }

        var identity = new ClaimsIdentity(WorkloadRestAuthenticationDefaults.SchemeName);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, instance.Id.ToString()));
        identity.AddClaim(new Claim(
            AuthenticationConstants.TokenTypeClaim,
            WorkloadRestAuthenticationDefaults.TokenType));
        identity.AddClaim(new Claim(WorkloadRestClaims.InstanceIdClaim, instance.Id.ToString()));
        identity.AddClaim(new Claim(
            WorkloadRestClaims.PluginInstanceIdClaim,
            instance.GroupInstanceId.ToString()));
        identity.AddClaim(new Claim(WorkloadRestClaims.TokenIdClaim, token.Id.ToString()));

        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }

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

    [LoggerMessage(Level = LogLevel.Debug, Message = "Refused workload token {TokenId}: its instance {InstanceId} is {State}.")]
    private static partial void LogTokenInstanceUnavailable(ILogger logger, Guid tokenId, Guid instanceId, string state);
}
