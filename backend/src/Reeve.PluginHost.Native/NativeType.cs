using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Native;

internal sealed class NativeType : IPluginBuilds, IPluginBuild, IPluginCode
{
    private readonly NativePluginFile file;
    private readonly IReadOnlyList<OperationGroup> groups;
    private readonly HashSet<string> answered;
    private IReadOnlyList<string> contracts = [];

    private NativeType(PluginTable table, NativePluginFile file, IReadOnlyList<OperationGroup> groups, IPoolCaller pool, TimeProvider clock)
    {
        Clock = clock;
        Table = table;
        Pool = pool;
        this.file = file;
        this.groups = groups;
        answered = table.Operations.ToHashSet(StringComparer.Ordinal);
        Operations = new OperationRegistry(groups);
    }

    public PluginTable Table { get; }

    public OperationRegistry Operations { get; }

    public IPoolCaller Pool { get; }

    public TimeProvider Clock { get; }

    public string PluginTypeId => file.PluginTypeId;

    public PluginDeclaration Declared => file.Declared;

    public static NativeType Open(PluginTable table, NativePluginFile file, IReadOnlyList<OperationGroup> groups, IPoolCaller pool, TimeProvider? clock = null)
    {
        var type = new NativeType(table, file, groups, pool, clock ?? TimeProvider.System);
        type.Check();
        return type;
    }

    public bool Answers(NativeOperation operation) => answered.Contains(operation.Name);

    public Task<TResponse> AskAsync<TRequest, TResponse>(
        NativeOperation<TRequest, TResponse> operation,
        TRequest request,
        IPluginHostServices services,
        CancellationToken cancellationToken,
        Func<NativeError, Exception>? failed = null,
        Action<TResponse>? late = null)
        where TRequest : class
        where TResponse : class =>
        NativeHost.ForType(this, services, cancellationToken).AskAsync(operation, request, failed, late, cancellationToken);

    public Task<TResponse> AskAsync<TRequest, TResponse>(
        NativeOperation<TRequest, TResponse> operation,
        TRequest request,
        WorkflowBlockContext run,
        CancellationToken cancellationToken,
        Func<NativeError, Exception>? failed = null)
        where TRequest : class
        where TResponse : class =>
        NativeHost.ForRun(this, run, cancellationToken).AskAsync(operation, request, failed, null, cancellationToken);

    public async Task<TResponse> WithinAsync<TResponse>(NativeOperation operation, TimeSpan patience, Func<CancellationToken, Task<TResponse>> ask)
    {
        using var limit = new CancellationTokenSource(patience, Clock);
        try
        {
            return await ask(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            throw new TimeoutException($"The plugin did not answer {operation.Name} within {patience.TotalSeconds:0} s.");
        }
    }

    public Task<IPluginBuild> EnsureAsync(string pluginTypeId, string? filesDigest, CancellationToken cancellationToken, string? home = null) =>
        Task.FromResult<IPluginBuild>(this);

    public PluginTypeDescriptor Describe(string entryPath, string pluginTypeId) =>
        new(PluginTypeId, file.Declared.Factory, file.Declared.Parts);

    public IPluginCode Open(string entryPath, string name, ILogger logger) => this;

    public IPluginFactory Factory(string pluginTypeId) =>
        file.Declared.Factory is { } factory
            ? new NativeFactory(this, factory)
            : throw new PoolCallException(PluginCallCodes.TypeNotFound, $"The plugin {PluginTypeId} declares no factory, so it has no instances.");

    public IReadOnlyList<T> Registrations<T>()
        where T : class =>
        groups.SelectMany(group => group.Registrations(this)).OfType<T>().ToArray();

    public IReadOnlyList<PluginAlertSubscriber> AlertSubscribers() =>
        groups.SelectMany(group => group.AlertSubscribers(this)).ToArray();

    public InstanceCapabilities CapabilitiesOf(IReevePlugin plugin)
    {
        var onboards = contracts.Contains(InstanceContracts.Onboarding);
        return new InstanceCapabilities(
            contracts,
            new InstanceFacts(
                contracts.Contains(InstanceContracts.Discovery) ? Table.Facts.DiscoveryProviderType : null,
                onboards ? Table.Facts.OnboardingKind : null,
                onboards ? Table.Facts.OnboardingDisplayName : null,
                file.Version));
    }

    public void Retire()
    {
    }

    private void Check()
    {
        if (!string.Equals(Table.PluginTypeId, PluginTypeId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The program is the plugin '{Table.PluginTypeId}', but its package is '{PluginTypeId}'.");
        }

        if (Table.Operations.FirstOrDefault(name => !Operations.IsAnswered(name)) is { } unknown)
        {
            throw new InvalidOperationException($"The plugin answers the operation '{unknown}', which this version of Reeve does not know.");
        }

        contracts = Operations.ContractsOf(Table.Operations, Table.Facts);
        Require(file.Declared.Parts.Blocks.Count > 0, "workflow blocks", NativeOperations.BlockExecute);
        Require(file.Declared.Parts.AlertSubscribers.Count > 0, "alert subscribers", NativeOperations.AlertSubscribe, NativeOperations.AlertDeliver, NativeOperations.AlertUnsubscribe);
        Require(file.Declared.Factory is { SupportsConfigFlow: true }, "a config flow", NativeOperations.ConfigFlowStart, NativeOperations.ConfigFlowSubmit);
        Require(Answers(NativeOperations.ActionFlowStart), "actions", NativeOperations.ActionFlowSubmit, NativeOperations.MenuGet);
        Require(Table.Facts.RepairFlowIds is { Count: > 0 }, "repair flows", NativeOperations.RepairFlowStart, NativeOperations.RepairFlowSubmit);
        RequireTogether(NativeOperations.CameraSessionOpen, NativeOperations.CameraSessionSignal, NativeOperations.CameraSessionClose);
        RequireTogether(NativeOperations.DrainCapture, NativeOperations.DrainRestore);
        RequireTogether(NativeOperations.OnboardingContext, NativeOperations.OnboardingComplete);
        RequireTogether(NativeOperations.NotificationSend, NativeOperations.NotificationTest);
        if (Answers(NativeOperations.RepairFlowStart) && Table.Facts.RepairFlowIds is null or { Count: 0 })
        {
            throw new InvalidOperationException($"The plugin answers '{NativeOperations.RepairFlowStart.Name}', but its facts name no 'repairFlowIds'.");
        }
    }

    private void RequireTogether(params NativeOperation[] operations)
    {
        if (operations.FirstOrDefault(Answers) is { } answers && operations.FirstOrDefault(operation => !Answers(operation)) is { } missing)
        {
            throw new InvalidOperationException($"The plugin answers '{answers.Name}', but not the operation '{missing.Name}', which belongs to it.");
        }
    }

    private void Require(bool declared, string part, params NativeOperation[] operations)
    {
        if (declared && operations.FirstOrDefault(operation => !Answers(operation)) is { } missing)
        {
            throw new InvalidOperationException($"The plugin declares {part}, but does not answer the operation '{missing.Name}'.");
        }
    }
}
