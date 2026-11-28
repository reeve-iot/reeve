using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Tests.Shared.Fakes;

public static class LoginAttemptGates
{
    public static LoginAttemptGate InMemory(ISystemClock clock, LoginLockoutOptions? lockout = null) =>
        new(new InMemoryRateLimitStorage(clock), Options.Create(new RateLimitingStorageOptions()),
            Options.Create(lockout ?? new LoginLockoutOptions()), NullLogger<LoginAttemptGate>.Instance);
}
