using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBlockScopeTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly WorkflowBlockFacadeScope _facadeScope = NewFacadeScope();
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private static Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBlockRuntime NoPoolRuntime() => new(
        Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.ITypeScopes>(),
        new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings([], Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings>.Instance),
        new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles(
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles>.Instance),
        new TestClock(DateTimeOffset.UnixEpoch));

    private static WorkflowBlockFacadeScope NewFacadeScope() =>
        new(NoPoolRuntime(), Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkflowBlockFacadeScope>.Instance);

    public WorkflowBlockScopeTests()
    {
        _serviceProvider.GetService(typeof(WorkflowBlockFacadeScope)).Returns(_facadeScope);
        _serviceProvider.GetService(typeof(ReeveDbContext)).Returns(_db);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public void DenyAllBlockServiceProvider_resolves_nothing()
    {
        var sut = DenyAllBlockServiceProvider.Instance;

        sut.GetService(typeof(ReeveDbContext)).Should().BeNull();
        sut.GetService(typeof(IServiceProvider)).Should().BeNull();
        sut.GetService(typeof(IServiceScopeFactory)).Should().BeNull();

        var act = () => sut.GetRequiredService<ReeveDbContext>();
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void PluginBlockSource_names_the_plugin_alone_when_the_manifest_has_no_version()
    {
        PluginBlockSource.Of("acme.plugin", null).Should().Be("acme.plugin");
    }

    [Fact]
    public async Task A_built_in_block_is_not_sandboxed_and_builds_no_facade()
    {
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        var builtIn = new BuiltInBlockFactory("builtin-block");

        var sandbox = await new ReeveWorkflowBlockSandbox(_loggerFactory).SandboxAsync(builtIn, _serviceProvider, CancellationToken.None);

        sandbox.Should().BeNull();
        await hostFactory.DidNotReceive().CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_scope_disposes_plugin_facades_synchronously_and_async()
    {
        var disposed = 0;
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var facades = new List<IPluginHostServices>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var facade = Substitute.For<IPluginHostServices, IAsyncDisposable>();
                ((IAsyncDisposable)facade).DisposeAsync().Returns(_ => { disposed++; return ValueTask.CompletedTask; });
                facades.Add(facade);
                return Task.FromResult<IPluginHostServices>(facade);
            });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        services.AddSingleton(hostFactory);
        services.AddSingleton(sysResolver);
        services.AddSingleton<ReeveWorkflowBlockSandbox>();
        services.AddSingleton(NoPoolRuntime());
        services.AddWorkflowBlockFacadeScope();
        await using var provider = services.BuildServiceProvider();
        var factory = PooledBlock("evil.plugin");

        using (var scope = provider.CreateScope())
        {
            var sandbox = scope.ServiceProvider.GetRequiredService<ReeveWorkflowBlockSandbox>();
            (await sandbox.SandboxAsync(factory, scope.ServiceProvider, CancellationToken.None)).Should().NotBeNull();
        }
        disposed.Should().Be(1);

        await using (var scope = provider.CreateAsyncScope())
        {
            var sandbox = scope.ServiceProvider.GetRequiredService<ReeveWorkflowBlockSandbox>();
            (await sandbox.SandboxAsync(factory, scope.ServiceProvider, CancellationToken.None)).Should().NotBeNull();
        }
        disposed.Should().Be(2);
        facades.Should().HaveCount(2);
    }

    [Fact]
    public async Task One_run_builds_one_facade_per_plugin_type_and_the_next_run_builds_its_own()
    {
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var built = new List<(string TypeId, IPluginHostServices Facade)>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var facade = AsyncOnlyFacade();
                built.Add((ci.Arg<PluginHostServicesContext>().PluginTypeId, facade));
                return Task.FromResult(facade);
            });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        services.AddSingleton(hostFactory);
        services.AddSingleton(sysResolver);
        services.AddSingleton<ReeveWorkflowBlockSandbox>();
        services.AddSingleton(NoPoolRuntime());
        services.AddWorkflowBlockFacadeScope();
        await using var provider = services.BuildServiceProvider();
        var acme = PooledBlock("acme.plugin");
        var other = PooledBlock("other.plugin");

        await using (var run = provider.CreateAsyncScope())
        {
            var sandbox = run.ServiceProvider.GetRequiredService<ReeveWorkflowBlockSandbox>();
            for (var node = 0; node < 3; node++)
                await sandbox.SandboxAsync(acme, run.ServiceProvider, CancellationToken.None);
            await sandbox.SandboxAsync(other, run.ServiceProvider, CancellationToken.None);
        }

        built.Select(b => b.TypeId).Should().Equal("acme.plugin", "other.plugin");
        foreach (var (_, facade) in built)
            await ((IAsyncDisposable)facade).Received(1).DisposeAsync();

        await using (var nextRun = provider.CreateAsyncScope())
        {
            var sandbox = nextRun.ServiceProvider.GetRequiredService<ReeveWorkflowBlockSandbox>();
            await sandbox.SandboxAsync(acme, nextRun.ServiceProvider, CancellationToken.None);
        }

        built.Select(b => b.TypeId).Should().Equal("acme.plugin", "other.plugin", "acme.plugin");
    }

    [Fact]
    public async Task Disposing_the_facade_scope_again_disposes_no_facade_twice()
    {
        var scope = NewFacadeScope();
        var first = AsyncOnlyFacade();
        var second = AsyncOnlyFacade();
        scope.Own(first);
        scope.Own(second);

        scope.Dispose();
        await scope.DisposeAsync();
        scope.Dispose();

        await ((IAsyncDisposable)first).Received(1).DisposeAsync();
        await ((IAsyncDisposable)second).Received(1).DisposeAsync();
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static (WorkflowBlockFacadeScope Scope, ILogger Logger) LoggedFacadeScope()
    {
        var logger = Substitute.For<ILogger<WorkflowBlockFacadeScope>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return (new WorkflowBlockFacadeScope(NoPoolRuntime(), logger), logger);
    }

    private static void WarningsLogged(ILogger logger, int count, Type exceptionType) =>
        logger.Received(count).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Is<Exception?>(e => e != null && e.GetType() == exceptionType),
            Arg.Any<Func<object, Exception?, string>>());

    [Fact]
    public async Task A_facade_that_fails_to_dispose_is_logged_and_does_not_leave_the_rest_open_on_the_async_path()
    {
        var (scope, logger) = LoggedFacadeScope();
        var broken = AsyncOnlyFacade();
        ((IAsyncDisposable)broken).DisposeAsync().Returns(_ => ValueTask.FromException(new InvalidOperationException("boom")));
        var healthy = AsyncOnlyFacade();
        scope.Own(broken);
        scope.Own(healthy);

        await scope.DisposeAsync();

        await ((IAsyncDisposable)healthy).Received(1).DisposeAsync();
        WarningsLogged(logger, 1, typeof(InvalidOperationException));
    }

    [Fact]
    public void A_synchronous_facade_that_fails_to_dispose_is_logged_and_does_not_leave_the_rest_open_on_the_sync_path()
    {
        var (scope, logger) = LoggedFacadeScope();
        var broken = Substitute.For<IPluginHostServices, IDisposable>();
        ((IDisposable)broken).When(d => d.Dispose()).Do(_ => throw new InvalidOperationException("boom"));
        var healthy = Substitute.For<IPluginHostServices, IDisposable>();
        var asyncOnly = AsyncOnlyFacade();
        scope.Own(broken);
        scope.Own(healthy);
        scope.Own(asyncOnly);

        var dispose = scope.Dispose;

        dispose.Should().NotThrow();
        ((IDisposable)healthy).Received(1).Dispose();
        ((IAsyncDisposable)asyncOnly).Received(1).DisposeAsync();
        WarningsLogged(logger, 1, typeof(InvalidOperationException));
    }

    [Fact]
    public async Task Disposing_synchronously_does_not_wait_for_an_async_only_facade_and_logs_its_failure()
    {
        var (scope, logger) = LoggedFacadeScope();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.When(l => l.Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(_ => logged.TrySetResult());
        var slow = AsyncOnlyFacade();
        ((IAsyncDisposable)slow).DisposeAsync().Returns(_ => new ValueTask(Release(release.Task)));
        scope.Own(slow);

        scope.Dispose();

        release.SetResult();
        await logged.Task.WaitAsync(Patience);
        WarningsLogged(logger, 1, typeof(InvalidOperationException));

        static async Task Release(Task gate)
        {
            await gate.ConfigureAwait(false);
            throw new InvalidOperationException("boom");
        }
    }

    [Fact]
    public async Task A_facade_built_for_a_plugin_type_that_fails_to_dispose_is_logged_with_that_plugin_type()
    {
        var (scope, logger) = LoggedFacadeScope();
        var broken = AsyncOnlyFacade();
        ((IAsyncDisposable)broken).DisposeAsync().Returns(_ => ValueTask.FromException(new InvalidOperationException("boom")));
        await scope.GetOrBuildAsync("acme.plugin", _ => Task.FromResult(broken), CancellationToken.None);
        var states = new List<string>();
        logger.When(l => l.Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()))
            .Do(call => states.AddRange(((IReadOnlyList<KeyValuePair<string, object?>>)call.ArgAt<object>(2))
                .Select(pair => pair.Value?.ToString() ?? string.Empty)));

        await scope.DisposeAsync();

        states.Should().Contain("acme.plugin");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_facade_whose_async_dispose_throws_before_returning_is_logged_and_the_rest_are_disposed(bool synchronousPath)
    {
        var (scope, logger) = LoggedFacadeScope();
        var broken = AsyncOnlyFacade();
        ((IAsyncDisposable)broken).DisposeAsync().Returns(_ => throw new InvalidOperationException("boom"));
        var healthy = AsyncOnlyFacade();
        scope.Own(broken);
        scope.Own(healthy);

        if (synchronousPath)
            scope.Dispose();
        else
            await scope.DisposeAsync();

        _ = ((IAsyncDisposable)healthy).Received(1).DisposeAsync();
        WarningsLogged(logger, 1, typeof(InvalidOperationException));
    }

    [Fact]
    public async Task A_synchronous_only_facade_that_fails_to_dispose_is_logged_on_the_async_path()
    {
        var (scope, logger) = LoggedFacadeScope();
        var broken = Substitute.For<IPluginHostServices, IDisposable>();
        ((IDisposable)broken).When(d => d.Dispose()).Do(_ => throw new InvalidOperationException("boom"));
        var healthy = Substitute.For<IPluginHostServices, IDisposable>();
        scope.Own(broken);
        scope.Own(healthy);

        await scope.DisposeAsync();

        ((IDisposable)healthy).Received(1).Dispose();
        WarningsLogged(logger, 1, typeof(InvalidOperationException));
    }

    [Fact]
    public async Task A_facade_owned_after_disposal_is_refused()
    {
        var scope = NewFacadeScope();
        await scope.DisposeAsync();

        var own = () => scope.Own(AsyncOnlyFacade());

        own.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task The_sandbox_builds_a_pooled_blocks_facade_for_its_owner_in_steady_state_and_hands_the_block_no_services()
    {
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        PluginHostServicesContext? captured = null;
        hostFactory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        _serviceProvider.GetService(typeof(IPluginSystemUserResolver)).Returns(sysResolver);

        var sandbox = await new ReeveWorkflowBlockSandbox(_loggerFactory).SandboxAsync(PooledBlock("evil.plugin"), _serviceProvider, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.PluginTypeId.Should().Be("evil.plugin");
        captured.Flow.Should().Be(PluginHostServicesFlow.SteadyState);
        captured.RepositoryId.Should().Be(PluginGrant.BundledRepositoryId, "no release matches the synthetic plugin type id");
        sandbox!.BlockServices.Should().BeSameAs(DenyAllBlockServiceProvider.Instance);
    }

    [Fact]
    public async Task A_scoped_block_that_is_not_pooled_is_refused()
    {
        var notPooled = new NotPooledScopedBlock();

        var act = () => new ReeveWorkflowBlockSandbox(_loggerFactory).SandboxAsync(notPooled, _serviceProvider, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*runs in a pool*");
    }

    private static Reeve.Infrastructure.Plugins.Pools.Pooled.PooledWorkflowBlockFactory PooledBlock(string owner) => new(
        new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsOwner(
            owner, new Reeve.Infrastructure.Plugins.Builds.PluginBuildRef.InDirectory("plugin.dll"), "1.0.0", PluginManifestPermissions.Empty,
            Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.NoParts),
        Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.FixtureBlock("pool-fixture.echo"));

    private sealed class NotPooledScopedBlock : IPluginScopedBlockFactory
    {
        public string OwnerPluginTypeId => "acme.plugin";
        public PluginManifestPermissions RequestedFallback => PluginManifestPermissions.Empty;
        public string BlockTypeId => "acme.block";
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    private static IPluginHostServices AsyncOnlyFacade() => Substitute.For<IPluginHostServices, IAsyncDisposable>();

    [Fact]
    public async Task The_plugin_sandbox_replaces_the_expression_evaluator_with_a_refusal()
    {
        var scopedFactory = PooledBlock("acme.plugin");
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        _serviceProvider.GetService(typeof(IPluginSystemUserResolver)).Returns(sysResolver);
        var engineExpressions = Substitute.For<IWorkflowBlockExpressions>();

        var sandbox = await new ReeveWorkflowBlockSandbox(_loggerFactory).SandboxAsync(scopedFactory, _serviceProvider, CancellationToken.None);

        var expressions = sandbox!.WrapExpressions(engineExpressions);
        var evaluate = () => expressions.Evaluate("When", new Dictionary<string, object?>());
        evaluate.Should().Throw<InvalidOperationException>().WithMessage("*evaluates no engine expression*");
        engineExpressions.DidNotReceiveWithAnyArgs().Evaluate(default!, default!);
    }

    [Fact]
    public void Plugin_scoped_factory_cannot_shadow_an_already_registered_block_id()
    {
        var builtIn = new BuiltInBlockFactory("Shared.Id");
        var pluginScoped = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledWorkflowBlockFactory(
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsOwner(
                "evil.plugin", new Reeve.Infrastructure.Plugins.Builds.PluginBuildRef.InDirectory("plugin.dll"), "1.0.0", PluginManifestPermissions.Empty,
                Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.NoParts),
            Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledPartsRig.FixtureBlock("pool-fixture.echo") with { BlockTypeId = "Shared.Id" });
        var pluginReg = Substitute.For<IWorkflowBlockRegistration>();
        pluginReg.GetWorkflowBlockFactories().Returns([(IWorkflowBlockFactory)pluginScoped]);

        var registry = new WorkflowBlockRegistry([builtIn], [pluginReg], true);

        registry.Find("Shared.Id").Should().BeSameAs(builtIn, "a plugin block must not override an existing block id");
    }

    private sealed class BuiltInBlockFactory(string blockTypeId) : IWorkflowBlockFactory
    {
        public string BlockTypeId => blockTypeId;
        public string DisplayName => blockTypeId;
        public string Description => string.Empty;
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }
}
