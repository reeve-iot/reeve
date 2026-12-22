namespace Reeve.Infrastructure.Secrets;

public sealed record RefreshSecretNames(IReadOnlyList<string> Names);

public sealed record RefreshedSecretNames(IReadOnlyList<string> Changed, IReadOnlyList<string> Unresolved);
