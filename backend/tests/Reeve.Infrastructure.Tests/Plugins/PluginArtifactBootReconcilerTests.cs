using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginArtifactBootReconcilerTests
{
    [Fact]
    public async Task EnsureArtifactsPresentAsync_repulls_every_coordinate_and_counts_successes()
    {
        var rePull = Substitute.For<IPluginArtifactRePull>();
        var c1 = new PluginArtifactCoordinate(Guid.NewGuid(), "alpha", "1.0.0");
        var c2 = new PluginArtifactCoordinate(Guid.NewGuid(), "beta", "2.3.4");

        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { c1, c2 }, NullLogger.Instance, CancellationToken.None);

        restored.Should().Be(2);
        await rePull.Received(1).EnsureArtifactPresentAsync(c1.RepositoryId, "1.0.0", Arg.Any<CancellationToken>());
        await rePull.Received(1).EnsureArtifactPresentAsync(c2.RepositoryId, "2.3.4", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnsureArtifactsPresentAsync_continues_past_a_failing_repull_and_excludes_it_from_the_count()
    {
        var rePull = Substitute.For<IPluginArtifactRePull>();
        var offline = new PluginArtifactCoordinate(Guid.NewGuid(), "offline-plugin", "1.0.0");
        var ok = new PluginArtifactCoordinate(Guid.NewGuid(), "healthy-plugin", "2.0.0");
        rePull.EnsureArtifactPresentAsync(offline.RepositoryId, "1.0.0", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("source offline"));
        rePull.EnsureArtifactPresentAsync(ok.RepositoryId, "2.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("/restored/dir"));

        var logger = new RecordingLogger();
        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { offline, ok }, logger, CancellationToken.None);

        restored.Should().Be(1);
        await rePull.Received(1).EnsureArtifactPresentAsync(ok.RepositoryId, "2.0.0", Arg.Any<CancellationToken>());
        logger.Errors.Should().BeEmpty();
        logger.AllText.Should().Contain("until its source is reachable");
    }

    [Fact]
    public async Task A_repull_that_fails_on_a_transient_reason_stays_in_the_warning_lane()
    {
        var rePull = Substitute.For<IPluginArtifactRePull>();
        var coordinate = new PluginArtifactCoordinate(Guid.NewGuid(), "matter", "1.4.2");
        rePull.EnsureArtifactPresentAsync(coordinate.RepositoryId, "1.4.2", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("oci_pull_failed", "registry returned 503"));
        var logger = new RecordingLogger();

        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { coordinate }, logger, CancellationToken.None);

        restored.Should().Be(0);
        logger.Errors.Should().BeEmpty();
        logger.AllText.Should().Contain("until its source is reachable").And.Contain("matter");
    }

    [Fact]
    public async Task A_repull_refused_because_the_repository_is_gone_is_reported_as_permanent()
    {
        var deletedRepositoryId = Guid.NewGuid();
        var coordinate = new PluginArtifactCoordinate(deletedRepositoryId, "orphaned-plugin", "1.4.2");
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(deletedRepositoryId, "1.4.2", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("repository_not_found", "the repository was deleted"));
        var logger = new RecordingLogger();

        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { coordinate }, logger, CancellationToken.None);

        restored.Should().Be(0);
        logger.Errors.Should().ContainSingle().Which.Should()
            .Contain(deletedRepositoryId.ToString()).And.Contain("repository_not_found")
            .And.Contain("orphaned-plugin")
            .And.Contain("does NOT recover on its own");
        logger.AllText.Should().NotContain("until its source is reachable",
            "the repository is gone for good — nothing an operator waits for will bring it back");
    }

    [Fact]
    public async Task A_repull_refused_because_the_release_is_gone_is_reported_as_permanent()
    {
        var coordinate = new PluginArtifactCoordinate(Guid.NewGuid(), "matter", "1.4.2");
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(coordinate.RepositoryId, "1.4.2", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("release_not_found", "the index no longer carries 1.4.2"));
        var logger = new RecordingLogger();

        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { coordinate }, logger, CancellationToken.None);

        restored.Should().Be(0);
        logger.Errors.Should().ContainSingle().Which.Should()
            .Contain("1.4.2").And.Contain("release_not_found").And.Contain("does NOT recover on its own");
        logger.AllText.Should().NotContain("until its source is reachable");
    }

    [Fact]
    public async Task A_pre_split_install_is_reported_with_its_reason_and_the_remedy_not_as_an_unreachable_source()
    {
        var coordinate = new PluginArtifactCoordinate(Guid.NewGuid(), "bluetooth", "1.2.0");
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(coordinate.RepositoryId, "1.2.0", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("signature_retired", "signed before the SDK split"));
        var healthy = new PluginArtifactCoordinate(Guid.NewGuid(), "healthy", "2.0.0");
        rePull.EnsureArtifactPresentAsync(healthy.RepositoryId, "2.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("/restored/dir"));
        var logger = new RecordingLogger();

        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { coordinate, healthy }, logger, CancellationToken.None);

        restored.Should().Be(1, "boot continues past the refused plugin");
        logger.AllText.Should().Contain("signature_retired").And.Contain("bluetooth").And.Contain("Update the plugin");
        logger.AllText.Should().NotContain("until its source is reachable");
        logger.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_folder_that_cannot_be_written_is_reported_with_the_refusal_not_as_an_unreachable_source()
    {
        var coordinate = new PluginArtifactCoordinate(Guid.NewGuid(), "matter", "1.4.2");
        var healthy = new PluginArtifactCoordinate(Guid.NewGuid(), "healthy", "2.0.0");
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(coordinate.RepositoryId, "1.4.2", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException(
                PluginInstallFailedException.PluginDirectoryNotWritableReason, "The plugin folder '/data/plugins' cannot be written"));
        rePull.EnsureArtifactPresentAsync(healthy.RepositoryId, "2.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("/restored/dir"));
        var logger = new RecordingLogger();

        var restored = await PluginArtifactBootReconciler.EnsureArtifactsPresentAsync(
            rePull, new[] { coordinate, healthy }, logger, CancellationToken.None);

        restored.Should().Be(1, "boot continues past the refused plugin");
        logger.AllText.Should().Contain("matter").And.Contain("'/data/plugins' cannot be written");
        logger.AllText.Should().NotContain("until its source is reachable");
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> _entries = new();

        public string AllText
        {
            get { lock (_entries) return string.Join("\n", _entries.Select(e => e.Text)); }
        }

        public IReadOnlyList<string> Errors
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception) + " " + exception));
        }
    }
}
