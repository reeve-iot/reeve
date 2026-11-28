namespace Reeve.Mobile.Infrastructure;

public static class ServiceProviderAccessor
{
    public static IServiceProvider Services { get; set; } = default!;

    public static T GetRequiredService<T>() where T : notnull
    {
        return Services.GetRequiredService<T>();
    }
}
