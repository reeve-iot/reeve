using Reeve.Contracts;

namespace Reeve.Application.Users;

public interface IOnboardingService
{
    Task<OnboardingStatusResponse> GetStatusAsync(Guid userId, string? acceptLanguage, string? acceptTimezone, CancellationToken cancellationToken = default);
    Task<CompleteOnboardingResponse> CompleteAsync(Guid userId, CompleteOnboardingRequest request, CancellationToken cancellationToken = default);
    Task SkipAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<DemoContentSeedStatusResponse> SeedDemoContentAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<DemoContentSeedStatusResponse> GetLatestDemoContentRunAsync(CancellationToken cancellationToken = default);

    Task<DemoContentPreflightResponse> GetDemoContentPreflightAsync(CancellationToken cancellationToken = default);
}
