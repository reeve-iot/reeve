namespace Reeve.PluginHost.Protocol.Python;

public sealed record PythonChoice(string Name, Version? Minor)
{
    public const string None = "none";

    public static IReadOnlyList<PythonChoice> All { get; } =
    [
        new("recommended", new Version(3, 14)),
        new("latest", null),
        new("3.15", new Version(3, 15)),
        new("3.14", new Version(3, 14)),
        new("3.13", new Version(3, 13)),
        new("3.12", new Version(3, 12)),
    ];

    public static PythonChoice? Find(string? name) => All.FirstOrDefault(choice => choice.Name == name);

    public bool Accepts(Version version) => Minor is null || (version.Major == Minor.Major && version.Minor == Minor.Minor);

    public override string ToString() => Minor is null ? "the latest Python" : $"Python {Minor}";
}
