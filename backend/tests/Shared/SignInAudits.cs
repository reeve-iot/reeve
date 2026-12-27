using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Tests.Shared;

internal static class SignInAudits
{
    internal static SignInAudit Recorded => With(logSensitiveData: true);

    internal static SignInAudit With(bool logSensitiveData) =>
        new(Options.Create(new AuditOptions { LogSensitiveData = logSensitiveData }));
}
