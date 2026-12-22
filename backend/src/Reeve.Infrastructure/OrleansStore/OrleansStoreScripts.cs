namespace Reeve.Infrastructure.OrleansStore;

internal static class OrleansStoreScripts
{
    public const string Tag = "10.4.2";

    private static readonly string[] Names = ["PostgreSQL-Main", "PostgreSQL-Clustering", "PostgreSQL-Persistence", "PostgreSQL-Reminders"];

    public static IReadOnlyList<string> InOrder() => Names.Select(Read).ToArray();

    private static string Read(string name)
    {
        using var stream = typeof(OrleansStoreScripts).Assembly.GetManifestResourceStream($"Reeve.OrleansStore.{name}.sql")
            ?? throw new InvalidOperationException($"The Orleans script {name} is not embedded in the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
