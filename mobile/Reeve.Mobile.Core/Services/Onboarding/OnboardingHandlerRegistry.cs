namespace Reeve.Mobile.Core.Services.Onboarding;

public interface IOnboardingHandlerRegistry
{
    IOnboardingHandler? Resolve(string kind);

    Task ResumeAllPendingAsync(CancellationToken ct = default);
}

public sealed class OnboardingHandlerRegistry : IOnboardingHandlerRegistry
{
    private readonly IReadOnlyList<IOnboardingHandler> allHandlers;
    private readonly Dictionary<string, IOnboardingHandler> byKind;

    public OnboardingHandlerRegistry(IEnumerable<IOnboardingHandler> handlers)
    {
        allHandlers = handlers.ToList();
        byKind = allHandlers
            .GroupBy(handler => handler.Kind, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
    }

    public IOnboardingHandler? Resolve(string kind)
    {
        return !string.IsNullOrWhiteSpace(kind) && byKind.TryGetValue(kind, out var handler)
            ? handler
            : null;
    }

    public async Task ResumeAllPendingAsync(CancellationToken ct = default)
    {
        foreach (var handler in allHandlers)
        {
            try
            {
                await handler.ResumePendingAsync(ct);
            }
            catch
            {
            }
        }
    }
}
