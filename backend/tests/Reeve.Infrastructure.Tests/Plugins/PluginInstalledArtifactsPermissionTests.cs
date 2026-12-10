using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstalledArtifactsPermissionTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reeve-artifact-permissions");

    [Fact]
    public void A_directory_whose_permissions_cannot_be_restricted_is_reported_as_a_warning()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var log = new CapturingLog();

        PluginInstalledArtifacts.TrySetRestrictivePosixPermissions(Path.Combine(root.FullName, "missing"), log);

        log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public void A_directory_that_exists_is_restricted_without_a_warning()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var directory = root.CreateSubdirectory("plugin");
        var log = new CapturingLog();

        PluginInstalledArtifacts.TrySetRestrictivePosixPermissions(directory.FullName, log);

        log.Entries.Should().BeEmpty();
        File.GetUnixFileMode(directory.FullName).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => root.Delete(recursive: true);

    private sealed class CapturingLog : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
