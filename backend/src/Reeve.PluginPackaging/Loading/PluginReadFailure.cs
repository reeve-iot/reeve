namespace Reeve.PluginPackaging.Loading;

public static class PluginReadFailure
{
    public static bool Is(Exception ex) =>
        ex is UnauthorizedAccessException or (IOException and not FileLoadException);
}
