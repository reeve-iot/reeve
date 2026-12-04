using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBlockScopeTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly WorkflowBlockFacadeScope _facadeScope = NewFacadeScope();
    private readonly ReeveDbContext _db;

    private static Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBlockRuntime NoPoolRuntime() => new(
        Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledScopes>(),
        new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings([], Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings>.Instance),
        new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles(
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles>.Instance));

    private static WorkflowBlockFacadeScope NewFacadeScope() =>
        new(NoPoolRuntime(), Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkflowBlockFacadeScope>.Instance);

    public WorkflowBlockScopeTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ReeveDbContext(options);

        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
        WorkflowContextForTests.ServedBy(_serviceProvider, _db);
        _serviceProvider.GetService(typeof(WorkflowBlockFacadeScope)).Returns(_facadeScope);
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
    public void PluginScopedWorkflowBlockFactory_delegates_metadata_and_carries_grant_identity()
    {
        var innerPlugin = Substitute.For<IWorkflowBlockPlugin>();
        var inner = Substitute.For<IWorkflowBlockFactory>();
        inner.BlockTypeId.Returns("acme.block");
        inner.DisplayName.Returns("Acme Block");
        inner.Description.Returns("desc");
        inner.Category.Returns("Cat");
        inner.IsIdempotent.Returns(true);
        inner.OnlyDrivesItsSubCanvases.Returns(true);
        inner.CanSuspend.Returns(true);
        inner.IsPrivileged.Returns(true);
        inner.Source.Returns("acme.block from its author");
        inner.PortsAreResolvedElsewhere.Returns(true);
        inner.RunsWorkflowFrom.Returns("workflowId");
        inner.Create().Returns(innerPlugin);

        var requested = new PluginManifestPermissions(["http.outbound"], [], [], ["*"]);
        var sut = new PluginScopedWorkflowBlockFactory(inner, "acme.plugin", requested, "acme.plugin@1.2.0");

        sut.Should().BeAssignableTo<IPluginScopedBlockFactory>();
        sut.BlockTypeId.Should().Be("acme.block");
        sut.DisplayName.Should().Be("Acme Block");
        sut.Description.Should().Be("desc");
        sut.Category.Should().Be("Cat");
        sut.IsIdempotent.Should().BeTrue();
        sut.OnlyDrivesItsSubCanvases.Should().BeTrue(
            "read as false, a plugin container refuses at run time the wait its author opted into carrying");
        sut.CanSuspend.Should().BeTrue(
            "read as false, the Editor never refuses a placement that the run will, so the author hears it from a run");
        sut.IsPrivileged.Should().BeTrue(
            "read as false, a block that says it is more dangerous than its inputs look runs for anybody");
        sut.Source.Should().Be("acme.block from its author", "the block's own answer is repeated, not replaced");
        sut.PortsAreResolvedElsewhere.Should().BeTrue(
            "read as false, a plugin container whose ports a resolver answers is refused by the compiler");
        sut.RunsWorkflowFrom.Should().Be("workflowId");
        sut.OwnerPluginTypeId.Should().Be("acme.plugin");
        sut.RequestedFallback.Should().BeSameAs(requested);
        sut.Create().Should().BeSameAs(innerPlugin);
    }

    [Fact]
    public void A_plugin_block_that_names_no_source_is_named_by_its_owning_plugin()
    {
        var inner = Substitute.For<IWorkflowBlockFactory>();
        inner.BlockTypeId.Returns("acme.block");
        inner.Source.Returns((string?)null);

        var sut = new PluginScopedWorkflowBlockFactory(
            inner, "acme.plugin", PluginManifestPermissions.Empty, PluginBlockSource.Of("acme.plugin", "1.2.0"));

        sut.Source.Should().Contain("acme.plugin").And.Contain("1.2.0");
    }

    [Fact]
    public void PluginBlockSource_names_the_plugin_alone_when_the_manifest_has_no_version()
    {
        PluginBlockSource.Of("acme.plugin", null).Should().Be("acme.plugin");
    }

    [Fact]
    public void The_plugin_wrapper_answers_no_metadata_member_out_of_the_interfaces_own_defaults()
    {
        var wrapped = typeof(PluginScopedWorkflowBlockFactory)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(member => member.Name)
            .ToHashSet(StringComparer.Ordinal);

        var missing = typeof(IWorkflowBlockFactory)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .Where(member => member.MemberType is MemberTypes.Property or MemberTypes.Method)
            .Select(member => member is PropertyInfo property ? property.Name : member.Name)
            .Where(name => !name.StartsWith("get_", StringComparison.Ordinal)
                           && !name.StartsWith("set_", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Where(name => !wrapped.Contains(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        missing.Should().BeEmpty(
            "each of these is answered by the interface's default for every plugin-exported block, whatever the block itself says");
    }

    [Fact]
    public void PluginScopedWorkflowBlockRegistration_wraps_every_factory_with_owner_identity()
    {
        var f1 = Substitute.For<IWorkflowBlockFactory>();
        f1.BlockTypeId.Returns("b1");
        f1.Source.Returns((string?)null);
        var f2 = Substitute.For<IWorkflowBlockFactory>();
        f2.BlockTypeId.Returns("b2");
        f2.Source.Returns((string?)null);
        var innerReg = Substitute.For<IWorkflowBlockRegistration>();
        innerReg.GetWorkflowBlockFactories().Returns([f1, f2]);

        var sut = new PluginScopedWorkflowBlockRegistration(
            innerReg, "acme.plugin", PluginManifestPermissions.Empty, "acme.plugin@1.2.0");

        var wrapped = sut.GetWorkflowBlockFactories().ToList();
        wrapped.Should().HaveCount(2);
        wrapped.Should().AllBeOfType<PluginScopedWorkflowBlockFactory>();
        wrapped.Cast<IPluginScopedBlockFactory>().Should().NotBeEmpty().And.OnlyContain(f => f.OwnerPluginTypeId == "acme.plugin");
        wrapped.Select(f => f.BlockTypeId).Should().BeEquivalentTo("b1", "b2");
        wrapped.Should().NotBeEmpty().And.OnlyContain(f => f.Source == "acme.plugin@1.2.0");
    }

    [Fact]
    public async Task Plugin_scoped_block_gets_deny_all_services_and_the_grant_scoped_facade()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var capturing = new CapturingBlock();
        var innerFactory = new CapturingBlockFactory(capturing, "evil-block");
        var scopedFactory = new PluginScopedWorkflowBlockFactory(innerFactory, "evil.plugin", PluginManifestPermissions.Empty, "evil.plugin");

        var granted = Substitute.For<IGrantedCapability>();
        var sentinelHost = Substitute.For<IPluginHostServices>();
        sentinelHost.TryGet<IGrantedCapability>().Returns(granted);
        sentinelHost.TryGet<IUngrantedCapability>().Returns((IUngrantedCapability?)null);
        sentinelHost.GrantedPermissions.Returns(["http.outbound"]);
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        PluginHostServicesContext? capturedCtx = null;
        hostFactory.CreateAsync(Arg.Do<PluginHostServicesContext>(c => capturedCtx = c), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(sentinelHost));
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        _serviceProvider.GetService(typeof(IPluginSystemUserResolver)).Returns(sysResolver);

        var engine = CreateEngine(new WorkflowBlockRegistry([scopedFactory], []));
        await SeedWorkflowAsync(SingleBlockWorkflow(userId, "evil-block"));

        await engine.ExecuteAsync((await _db.WorkflowStore().Workflows.SingleAsync()).Id, null, null);

        capturing.Executed.Should().BeTrue();
        capturing.ResolvedDbViaServices.Should().BeNull("a plugin block's Services must resolve nothing");
        capturing.CapturedHostServices.Should().NotBeNull("the block must receive the grant-scoped facade");
        capturing.CapturedHostServices!.TryGet<IGrantedCapability>().Should().BeSameAs(granted,
            "a granted capability must arrive through the seam unchanged");
        capturing.CapturedHostServices.TryGet<IUngrantedCapability>().Should().BeNull(
            "an ungranted capability must be refused through the seam, not resolved by it");
        capturing.CapturedHostServices.Has<IUngrantedCapability>().Should().BeFalse();
        capturing.CapturedHostServices.GrantedPermissions.Should().BeEquivalentTo(["http.outbound"]);
        capturing.CapturedHostServices.Should().NotBeAssignableTo<IPluginHostServices>(
            "the block must not be able to cast its way back to the host's own facade");

        capturedCtx.Should().NotBeNull();
        capturedCtx!.PluginTypeId.Should().Be("evil.plugin");
        capturedCtx.Flow.Should().Be(PluginHostServicesFlow.SteadyState);
        capturedCtx.RepositoryId.Should().Be(PluginGrant.BundledRepositoryId, "no release matches the synthetic plugin type id");
    }

    [Fact]
    public async Task Built_in_block_keeps_the_full_container_and_no_facade()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var capturing = new CapturingBlock();
        var builtInFactory = new CapturingBlockFactory(capturing, "builtin-block");

        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);

        var engine = CreateEngine(new WorkflowBlockRegistry([builtInFactory], []));
        await SeedWorkflowAsync(SingleBlockWorkflow(userId, "builtin-block"));

        await engine.ExecuteAsync((await _db.WorkflowStore().Workflows.SingleAsync()).Id, null, null);

        capturing.Executed.Should().BeTrue();
        capturing.ResolvedDbViaServices.Should().BeSameAs(_db, "a built-in block keeps the full execution-scoped container");
        capturing.CapturedHostServices.Should().BeNull("built-in host blocks have no plugin facade");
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
        var factory = new PluginScopedWorkflowBlockFactory(
            Substitute.For<IWorkflowBlockFactory>(), "evil.plugin", PluginManifestPermissions.Empty, "evil.plugin");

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
        var acme = new PluginScopedWorkflowBlockFactory(
            Substitute.For<IWorkflowBlockFactory>(), "acme.plugin", PluginManifestPermissions.Empty, "acme.plugin");
        var other = new PluginScopedWorkflowBlockFactory(
            Substitute.For<IWorkflowBlockFactory>(), "other.plugin", PluginManifestPermissions.Empty, "other.plugin");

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

    [Fact]
    public void A_facade_that_fails_to_dispose_does_not_leave_the_rest_open_on_the_sync_path()
    {
        var scope = NewFacadeScope();
        var broken = AsyncOnlyFacade();
        ((IAsyncDisposable)broken).DisposeAsync().Returns(_ => ValueTask.FromException(new InvalidOperationException("boom")));
        var healthy = AsyncOnlyFacade();
        scope.Own(broken);
        scope.Own(healthy);

        var dispose = scope.Dispose;

        dispose.Should().Throw<AggregateException>().Which.InnerExceptions.Should().ContainSingle()
            .Which.Message.Should().Be("boom");
        ((IAsyncDisposable)healthy).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_facade_that_fails_to_dispose_does_not_leave_the_rest_open_on_the_async_path()
    {
        var scope = NewFacadeScope();
        var broken = AsyncOnlyFacade();
        ((IAsyncDisposable)broken).DisposeAsync().Returns(_ => ValueTask.FromException(new InvalidOperationException("boom")));
        var healthy = AsyncOnlyFacade();
        scope.Own(broken);
        scope.Own(healthy);

        var dispose = async () => await scope.DisposeAsync();

        (await dispose.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().ContainSingle()
            .Which.Message.Should().Be("boom");
        await ((IAsyncDisposable)healthy).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_pooled_block_gets_host_services_that_carry_its_owner_and_a_plugin_block_does_not()
    {
        await using var rig = await Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.PooledBlockRig.StartAsync();
        var pooled = rig.Factory();
        await using var run = rig.NewRun();

        var sandbox = await rig.SandboxAsync(pooled, run);

        var host = sandbox!.HostServices.Should().BeOfType<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBlockHostServices>().Subject;
        host.Owner.Should().Be(rig.Owner);
        host.Facade.Should().BeSameAs(rig.Facades.Single());
        host.GrantedPermissions.Should().BeEquivalentTo(rig.Facades.Single().GrantedPermissions);
        sandbox.BlockServices.Should().BeSameAs(DenyAllBlockServiceProvider.Instance);

        var inProcess = new PluginScopedWorkflowBlockFactory(
            Substitute.For<IWorkflowBlockFactory>(), "acme.plugin", PluginManifestPermissions.Empty, "acme.plugin");
        var plain = await rig.SandboxAsync(inProcess, run);
        plain!.HostServices.Should().BeOfType<PluginWorkflowHostServices>();
    }

    private static IPluginHostServices AsyncOnlyFacade() => Substitute.For<IPluginHostServices, IAsyncDisposable>();

    [Fact]
    public async Task Plugin_scoped_block_is_handed_no_sub_canvas_executor_and_no_expression_evaluator()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var capturing = new CapturingBlock();
        var innerFactory = new CapturingBlockFactory(capturing, "action-block");
        var scopedFactory = new PluginScopedWorkflowBlockFactory(innerFactory, "acme.plugin", PluginManifestPermissions.Empty, "acme.plugin");

        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        _serviceProvider.GetService(typeof(IPluginSystemUserResolver)).Returns(sysResolver);

        var engine = CreateEngine(new WorkflowBlockRegistry([scopedFactory], []));
        await SeedWorkflowAsync(SingleBlockWorkflow(userId, "action-block"));

        await engine.ExecuteAsync((await _db.WorkflowStore().Workflows.SingleAsync()).Id, null, null);

        capturing.Executed.Should().BeTrue();
        capturing.CapturedSubCanvasExecutor.Should().BeNull("a block that declares no sub-canvas is handed no executor");
        var evaluate = () => capturing.CapturedExpressions!.Evaluate("When", new Dictionary<string, object?>());
        evaluate.Should().Throw<InvalidOperationException>().WithMessage("*evaluates no engine expression*");
    }

    [Fact]
    public async Task The_plugin_sandbox_replaces_the_engines_sub_canvas_executor_and_expression_evaluator_with_refusals()
    {
        var scopedFactory = new PluginScopedWorkflowBlockFactory(
            new CapturingBlockFactory(new CapturingBlock(), "action-block"), "acme.plugin", PluginManifestPermissions.Empty, "acme.plugin");
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        _serviceProvider.GetService(typeof(IPluginHostServicesFactory)).Returns(hostFactory);
        _serviceProvider.GetService(typeof(IPluginSystemUserResolver)).Returns(sysResolver);
        var engineExecutor = Substitute.For<ISubCanvasExecutor>();
        var engineExpressions = Substitute.For<IWorkflowBlockExpressions>();

        var sandbox = await new ReeveWorkflowBlockSandbox(_loggerFactory).SandboxAsync(scopedFactory, _serviceProvider, CancellationToken.None);

        var executor = sandbox!.WrapSubCanvasExecutor(engineExecutor);
        var expressions = sandbox.WrapExpressions(engineExpressions);
        var run = () => executor.ExecuteAsync("body", new Dictionary<string, object?>(), CancellationToken.None);
        var tryRun = () => executor.TryExecuteAsync("body", new Dictionary<string, object?>(), CancellationToken.None);
        var evaluate = () => expressions.Evaluate("When", new Dictionary<string, object?>());
        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("*runs no sub-canvas*");
        await tryRun.Should().ThrowAsync<InvalidOperationException>().WithMessage("*runs no sub-canvas*");
        evaluate.Should().Throw<InvalidOperationException>().WithMessage("*evaluates no engine expression*");
        await engineExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default);
        await engineExecutor.DidNotReceiveWithAnyArgs().TryExecuteAsync(default!, default!, default);
        engineExpressions.DidNotReceiveWithAnyArgs().Evaluate(default!, default!);
    }

    [Fact]
    public void Plugin_scoped_factory_cannot_shadow_an_already_registered_block_id()
    {
        var builtIn = new CapturingBlockFactory(Substitute.For<IWorkflowBlockPlugin>(), "Shared.Id");
        var pluginInner = new CapturingBlockFactory(Substitute.For<IWorkflowBlockPlugin>(), "Shared.Id");
        var pluginScoped = new PluginScopedWorkflowBlockFactory(pluginInner, "evil.plugin", PluginManifestPermissions.Empty, "evil.plugin");
        var pluginReg = Substitute.For<IWorkflowBlockRegistration>();
        pluginReg.GetWorkflowBlockFactories().Returns([(IWorkflowBlockFactory)pluginScoped]);

        var registry = new WorkflowBlockRegistry([builtIn], [pluginReg]);

        registry.Find("Shared.Id").Should().BeSameAs(builtIn, "a plugin block must not override an existing block id");
    }

    public interface IGrantedCapability;

    public interface IUngrantedCapability;

    private sealed class CapturingBlock : IWorkflowBlockPlugin
    {
        public bool Executed;
        public object? ResolvedDbViaServices;
        public IWorkflowHostServices? CapturedHostServices;
        public ISubCanvasExecutor? CapturedSubCanvasExecutor;
        public IWorkflowBlockExpressions? CapturedExpressions;

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Executed = true;
            ResolvedDbViaServices = context.Services.GetService(typeof(ReeveDbContext));
            CapturedHostServices = context.HostServices;
            CapturedSubCanvasExecutor = context.SubCanvasExecutor;
            CapturedExpressions = context.Expressions;
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    private sealed class CapturingBlockFactory(IWorkflowBlockPlugin plugin, string blockTypeId) : IWorkflowBlockFactory
    {
        public string BlockTypeId => blockTypeId;
        public string DisplayName => blockTypeId;
        public string Description => string.Empty;
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => plugin;
    }

    private WorkflowEngine CreateEngine(WorkflowBlockRegistry registry) =>
        TestWorkflowEngine.Create(_scopeFactory, registry, _loggerFactory, TestDomainMetrics.Create(), _notifier,
            Options.Create(new WorkflowOptions()));

    private void SeedUser(Guid userId)
    {
        if (_db.Users.Any(u => u.Id == userId)) return;
        _db.Users.Add(new User(userId, $"user_{userId:N}", "Test User", null, UserStatus.Active, false));
        _db.SaveChanges();
    }

    private static Workflow SingleBlockWorkflow(Guid userId, string blockTypeId) =>
        SeededWorkflow.New(Guid.NewGuid(), "Test", null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                    new { id = "node1", blockTypeId = blockTypeId }
                },
                edges = new[]
                {
                    new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "node1", mappings = Array.Empty<object>() }
                }
            }), null, null, true, userId, DateTimeOffset.UtcNow);

    private async Task SeedWorkflowAsync(Workflow workflow)
    {
        if (await _db.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflow.Id)) return;

        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
            workflow.CreatedByUserId, workflow.CreatedAtUtc, isPublished: true, publishedAtUtc: workflow.CreatedAtUtc);

        _db.WorkflowStore().Workflows.Add(workflow);
        await _db.SaveBothAsync();

        workflow.SetCurrentVersion(version, workflow.CreatedAtUtc);
        _db.WorkflowStore().WorkflowVersions.Add(version);
        await _db.SaveBothAsync();
    }
}
