using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Adapters.Protocol;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginObservation;

namespace Reeve.PluginDev.Tests;

public sealed class ObserveFacadeTests
{
    public static TheoryData<Type> GatedFacades =>
    [
        typeof(IDeviceReadAccess), typeof(IDeviceControlAccess), typeof(IDeviceEventContribution),
        typeof(ISceneControlAccess), typeof(ISettingsStoreAccess), typeof(IOAuthClientTokenAccess),
        typeof(IHttpEgress), typeof(IPluginDistributedCache),
        typeof(IObjectStorageAccess), typeof(IPeerPluginInvoke), typeof(IPushDeviceAccess),
        typeof(IWorkloadCommandSender), typeof(IWorkloadObservationView),
    ];

    public static TheoryData<string> EffectfulMembers => [.. Rows.Select(r => r.Label)];

    private static readonly (string Label, string Member, Func<IPluginHostServices, Task> Call)[] Rows =
    [
        ("audit", "IPluginAuditSink.WriteAsync", h => h.AuditSink.WriteAsync("a", "b")),
        ("discovered", "IDeviceEventSink.DeviceDiscoveredAsync",
            h => h.DeviceEvents.DeviceDiscoveredAsync(null!, default)),
        ("removed", "IDeviceEventSink.DeviceRemovedAsync", h => h.DeviceEvents.DeviceRemovedAsync("d", default)),
        ("state-json", "IDeviceEventSink.DeviceStateChangedAsync",
            h => h.DeviceEvents.DeviceStateChangedAsync("d", "{}", default)),
        ("state-canonical", "IDeviceEventSink.DeviceStateChangedAsync",
            h => h.DeviceEvents.DeviceStateChangedAsync("d", null!, null, default)),
        ("capabilities", "IDeviceEventSink.DeviceCapabilitiesChangedAsync",
            h => h.DeviceEvents.DeviceCapabilitiesChangedAsync("d", null!, default)),
        ("availability", "IDeviceEventSink.DeviceAvailabilityChangedAsync",
            h => h.DeviceEvents.DeviceAvailabilityChangedAsync("d", true, default)),
        ("event", "IDeviceEventSink.DeviceEventOccurredAsync",
            h => h.DeviceEvents.DeviceEventOccurredAsync("d", null!)),
        ("raise-issue", "IPluginIssueRegistry.RaiseIssueAsync",
            h => h.IssueRegistry.RaiseIssueAsync("code", IssueSeverity.Warning, "message")),
        ("raise-issue-report", "IPluginIssueRegistry.RaiseIssueAsync",
            h => h.IssueRegistry.RaiseIssueAsync(new IssueReport { Code = "code", Severity = IssueSeverity.Warning, Message = "message", Subject = "node" }, default)),
        ("clear-issue", "IPluginIssueRegistry.ClearIssueAsync", h => h.IssueRegistry.ClearIssueAsync("code")),
        ("clear-issue-subject", "IPluginIssueRegistry.ClearIssueAsync",
            h => h.IssueRegistry.ClearIssueAsync("code", "node", default)),
        ("metadata-set", "IPluginDeviceMetadata.SetAsync",
            h => Get<IDeviceReadAccess>(h).DeviceMetadata.SetAsync(Guid.NewGuid(), null, default)),
        ("metadata-delete", "IPluginDeviceMetadata.DeleteAsync",
            h => Get<IDeviceReadAccess>(h).DeviceMetadata.DeleteAsync(Guid.NewGuid(), default)),
        ("canonical-command", "IDeviceControlAccess.SendCanonicalCommandAsync",
            h => Get<IDeviceControlAccess>(h).SendCanonicalCommandAsync(Guid.NewGuid(), null!, default)),
        ("raw-properties", "IDeviceControlAccess.SetRawPropertiesAsync",
            h => Get<IDeviceControlAccess>(h).SetRawPropertiesAsync(Guid.NewGuid(), null!, default)),
        ("command-for-user", "IDeviceControlAccess.SendCanonicalCommandForUserAsync",
            h => Get<IDeviceControlAccess>(h).SendCanonicalCommandForUserAsync(Guid.NewGuid(), Guid.NewGuid(), null!, default)),
        ("contribute-event", "IDeviceEventContribution.ContributeEventAsync",
            h => Get<IDeviceEventContribution>(h).ContributeEventAsync(Guid.NewGuid(), null!, null, default)),
        ("activate-scene", "ISceneService.ActivateSceneAsync",
            h => Get<ISceneControlAccess>(h).WithSceneServiceAsync((s, c) => s.ActivateSceneAsync(Guid.NewGuid(), c), default)),
        ("save-config", "IIntegrationSettingsStore.SaveInstanceConfigAsync",
            h => Get<ISettingsStoreAccess>(h).WithSettingsStoreAsync(
                (s, c) => s.SaveInstanceConfigAsync(Guid.NewGuid(), new Dictionary<string, string>(), null, DateTimeOffset.UnixEpoch, c), default)),
        ("delete-config", "IIntegrationSettingsStore.DeleteInstanceConfigAsync",
            h => Get<ISettingsStoreAccess>(h).WithSettingsStoreAsync(
                (s, c) => s.DeleteInstanceConfigAsync(Guid.NewGuid(), c), default)),
        ("save-value", "IIntegrationSettingsStore.SaveValueAsync",
            h => Get<ISettingsStoreAccess>(h).WithSettingsStoreAsync(
                (s, c) => s.SaveValueAsync("k", "s", 1, DateTimeOffset.UnixEpoch, c), default)),
        ("http-client", "IHttpEgress.CreateHttpClient", h => Sync(() => Get<IHttpEgress>(h).CreateHttpClient())),
        ("cache-set", "IPluginDistributedCache.SetAsync",
            h => Get<IPluginDistributedCache>(h).SetAsync("k", "v", null, default)),
        ("cache-get-delete", "IPluginDistributedCache.GetDeleteAsync",
            h => Get<IPluginDistributedCache>(h).GetDeleteAsync("k", default)),
        ("cache-try-set", "IPluginDistributedCache.TrySetAsync",
            h => Get<IPluginDistributedCache>(h).TrySetAsync("k", "v", null, default)),
        ("cache-remove", "IPluginDistributedCache.RemoveAsync",
            h => Get<IPluginDistributedCache>(h).RemoveAsync("k", default)),
        ("object-put-bytes", "IObjectStorage.PutBytesAsync",
            h => Get<IObjectStorageAccess>(h).Storage.PutBytesAsync("k", default)),
        ("object-put-stream", "IObjectStorage.PutStreamAsync",
            h => Get<IObjectStorageAccess>(h).Storage.PutStreamAsync("k", null!)),
        ("object-delete", "IObjectStorage.DeleteAsync", h => Get<IObjectStorageAccess>(h).Storage.DeleteAsync("k")),
        ("peer-invoke", "IPeerPluginInvoke.InvokeAsync", h => Get<IPeerPluginInvoke>(h).InvokeAsync("p", "{}")),
        ("push-delete", "IPushDeviceAccess.DeletePushDeviceAsync",
            h => Get<IPushDeviceAccess>(h).DeletePushDeviceAsync(Guid.NewGuid(), default)),
        ("command-send", "IWorkloadCommandSender.SendAdapterCommandAsync",
            h => Get<IWorkloadCommandSender>(h).SendAdapterCommandAsync("w", null!).AsTask()),
        ("command-await", "IWorkloadCommandSender.SendAdapterCommandAndAwaitAsync",
            h => Get<IWorkloadCommandSender>(h).SendAdapterCommandAndAwaitAsync("w", null!, TimeSpan.FromSeconds(1))),
        ("checkpoint-hint", "IWorkloadObservationView.RequestCheckpointAsync",
            h => Get<IWorkloadObservationView>(h).RequestCheckpointAsync(Guid.NewGuid()).AsTask()),
    ];

    [Theory]
    [MemberData(nameof(GatedFacades))]
    public void Every_gated_sub_facade_the_guide_lists_is_offered_to_both_copies(Type contract)
    {
        foreach (var owns in new[] { true, false })
        {
            using var host = Host(owns);

            TryGet(host, contract).Should().NotBeNull(
                $"a plugin that fetches {contract.Name} on a replica must reach the kit's facade, not a null");
        }
    }

    [Theory]
    [MemberData(nameof(EffectfulMembers))]
    public async Task Every_effect_causing_member_is_recorded_and_refused_on_the_follower(string label)
    {
        var (_, member, call) = Row(label);
        var effects = new ObserveEffects(refuse: true);
        using var host = new ObserveHostServices("follower", owns: false, NullLogger.Instance, effects);

        var refusal = await Assert.ThrowsAsync<ObserveEffectException>(() => call(host));

        refusal.Member.Should().Be(member);
        effects.First.Should().Be(member, "the record is taken on the facade side, before the refusal is thrown");
    }

    [Theory]
    [MemberData(nameof(EffectfulMembers))]
    public async Task Every_effect_causing_member_is_allowed_on_the_owner_because_the_ingestor_is_meant_to_act(string label)
    {
        var (_, member, call) = Row(label);
        var effects = new ObserveEffects(refuse: false);
        using var host = new ObserveHostServices("owner", owns: true, NullLogger.Instance, effects);

        await call(host);

        effects.First.Should().Be(member);
    }

    [Theory]
    [InlineData(true, WorkloadSessionOwnership.Local)]
    [InlineData(false, WorkloadSessionOwnership.Remote)]
    public async Task Each_copy_is_told_whether_it_holds_the_session(bool owns, WorkloadSessionOwnership expected)
    {
        using var host = Host(owns);

        var ownership = await Get<IWorkloadCommandSender>(host).GetSessionOwnershipAsync("w");

        ownership.Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_scope_facade_runs_its_callback_on_both_copies(bool owns)
    {
        using var host = Host(owns);
        var ran = 0;

        await Get<ISceneControlAccess>(host).WithSceneServiceAsync((_, _) => { ran++; return Task.CompletedTask; }, default);
        await Get<ISettingsStoreAccess>(host).WithSettingsStoreAsync((_, _) => { ran++; return Task.CompletedTask; }, default);
        var answer = await Get<ISceneControlAccess>(host).WithSceneServiceAsync((_, _) => Task.FromResult(7), default);

        ran.Should().Be(2, "a scope that never calls its callback hides whatever the plugin meant to do inside it");
        answer.Should().Be(7);
    }

    private static ObserveHostServices Host(bool owns) =>
        new(owns ? "owner" : "follower", owns, NullLogger.Instance, new ObserveEffects(refuse: !owns));

    private static (string Label, string Member, Func<IPluginHostServices, Task> Call) Row(string label) =>
        Rows.Single(r => r.Label == label);

    private static T Get<T>(IPluginHostServices host) where T : class =>
        host.TryGet<T>() ?? throw new InvalidOperationException($"{typeof(T).Name} is not offered by the facade.");

    private static object? TryGet(IPluginHostServices host, Type contract) =>
        typeof(IPluginHostServices).GetMethod(nameof(IPluginHostServices.TryGet))!
            .MakeGenericMethod(contract).Invoke(host, null);

    private static Task Sync(Action call)
    {
        call();
        return Task.CompletedTask;
    }
}

public sealed class ObserveFacadeCompletenessTests
{
    public static TheoryData<Type> FacadeTypes =>
    [
        typeof(ObserveHostServices),
        .. typeof(ObserveHostServices).GetNestedTypes(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public),
    ];

    [Theory]
    [MemberData(nameof(FacadeTypes))]
    public void Every_facade_member_is_implemented_by_the_recorder(Type type)
    {
        var inherited = type.GetInterfaces()
            .Where(i => i.Assembly.GetName().Name!.StartsWith("Reeve.", StringComparison.Ordinal))
            .SelectMany(i => type.GetInterfaceMap(i).InterfaceMethods.Zip(type.GetInterfaceMap(i).TargetMethods)
                .Where(pair => pair.Second.DeclaringType != type)
                .Select(pair => $"{i.Name}.{pair.First.Name}"))
            .ToList();

        inherited.Should().BeEmpty("a member the recorder leaves to an interface default is an effect it never sees");
    }
}
