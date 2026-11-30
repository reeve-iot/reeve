using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginArtifactStoreReconcilerTests
{
    [Fact]
    public async Task Populates_every_coordinate_and_counts_the_ones_that_stored()
    {
        var populator = Substitute.For<IPluginStoredArtifactPopulator>();
        var stored = new PluginArtifactCoordinate(Guid.NewGuid(), "alpha", "1.0.0");
        var owedNothing = new PluginArtifactCoordinate(Guid.NewGuid(), "beta", "2.3.4");
        populator.TryPopulateStoredArtifactAsync(stored.RepositoryId, "1.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        populator.TryPopulateStoredArtifactAsync(owedNothing.RepositoryId, "2.3.4", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));

        var count = await PluginArtifactStoreReconciler.PopulateStoredArtifactsAsync(
            populator, new[] { stored, owedNothing }, new RecordingLogger(), CancellationToken.None);

        count.Should().Be(1, "an artifact the cluster already held was not stored by this pass");
        await populator.Received(1).TryPopulateStoredArtifactAsync(
            stored.RepositoryId, "1.0.0", Arg.Any<CancellationToken>());
        await populator.Received(1).TryPopulateStoredArtifactAsync(
            owedNothing.RepositoryId, "2.3.4", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Continues_past_a_throwing_record_and_excludes_it_from_the_count()
    {
        var populator = Substitute.For<IPluginStoredArtifactPopulator>();
        var offline = new PluginArtifactCoordinate(Guid.NewGuid(), "offline-plugin", "1.0.0");
        var healthy = new PluginArtifactCoordinate(Guid.NewGuid(), "healthy-plugin", "2.0.0");
        populator.TryPopulateStoredArtifactAsync(offline.RepositoryId, "1.0.0", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("source offline"));
        populator.TryPopulateStoredArtifactAsync(healthy.RepositoryId, "2.0.0", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));

        var logger = new RecordingLogger();
        var count = await PluginArtifactStoreReconciler.PopulateStoredArtifactsAsync(
            populator, new[] { offline, healthy }, logger, CancellationToken.None);

        count.Should().Be(1);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain("offline-plugin");
        await populator.Received(1).TryPopulateStoredArtifactAsync(
            healthy.RepositoryId, "2.0.0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Does_nothing_at_all_in_safe_mode()
    {
        var populator = Substitute.For<IPluginStoredArtifactPopulator>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var safeMode = Substitute.For<ISafeModeState>();
        safeMode.IsActive.Returns(true);
        var reconciler = new PluginArtifactStoreReconciler(
            scopeFactory, populator, safeMode, NullLogger<PluginArtifactStoreReconciler>.Instance);

        var result = await reconciler.RunCycleAsync(CancellationToken.None);

        result.Should().Be(default(PluginArtifactStoreReconcileResult));
        scopeFactory.DidNotReceive().CreateScope();
        await populator.DidNotReceiveWithAnyArgs().TryPopulateStoredArtifactAsync(default, default!, default);
    }

    [Fact]
    public async Task Stops_when_cancelled()
    {
        var populator = Substitute.For<IPluginStoredArtifactPopulator>();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => PluginArtifactStoreReconciler.PopulateStoredArtifactsAsync(
            populator,
            new[] { new PluginArtifactCoordinate(Guid.NewGuid(), "alpha", "1.0.0") },
            new RecordingLogger(),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await populator.DidNotReceiveWithAnyArgs().TryPopulateStoredArtifactAsync(default, default!, default);
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> entries = new();

        public IReadOnlyList<string> Warnings
        {
            get { lock (entries) return entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
