using Microsoft.Extensions.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

public sealed class ManagedFeatureBinding<TSection, TConfig>(
    string section,
    Func<TSection, IReadOnlyList<string>> validate,
    Func<TSection, TConfig> build,
    Func<IServiceProvider, Action<TConfig>> changed,
    Func<IConfigurationSection, ManagedSecretBindings, TSection>? bind = null,
    Func<IServiceProvider, Action>? applied = null,
    bool readAtStartOnly = false)
    where TSection : class, new()
    where TConfig : class
{
    public string Section { get; } = section;

    public bool ReadAtStartOnly { get; } = readAtStartOnly;

    public Func<TSection, IReadOnlyList<string>> Validate { get; } = validate;

    public Func<TSection, TConfig> Build { get; } = build;

    public Func<IServiceProvider, Action<TConfig>> Changed { get; } = changed;

    public Func<IServiceProvider, Action>? Applied { get; } = applied;

    public Func<IConfigurationSection, ManagedSecretBindings, TSection> Bind { get; } = bind ?? ((section, _) => section.Get<TSection>() ?? new TSection());
}
