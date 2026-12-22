using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class PrepareStorageSwitchHandlerTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("storage-switch-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public async Task The_replica_refuses_writes_from_its_answer_on()
    {
        var status = ObjectStorageMigrationStatus.Done;
        var states = new ObjectStorageStateCache(_ => Task.FromResult(new ObjectStorageState("db", Guid.NewGuid(), status)));
        states.Get().SwitchOpen.Should().BeFalse();
        status = ObjectStorageMigrationStatus.Copying;

        var answer = await Ask(states, new PrepareStorageSwitch(Guid.NewGuid(), Folder: null, MarkerName: null));

        answer.Should().BeOfType<StorageSwitchReadiness.Ready>();
        states.Get().SwitchOpen.Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_that_sees_the_marker_in_the_folder_is_ready()
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "marker"), "replica-1");

        var answer = await Ask(TestObjectStorageHelpers.StateOf(), new PrepareStorageSwitch(Guid.NewGuid(), folder, "marker"));

        answer.Should().BeOfType<StorageSwitchReadiness.Ready>();
    }

    [Fact]
    public async Task A_folder_without_the_marker_cannot_be_read_as_the_shared_one()
    {
        var answer = await Ask(TestObjectStorageHelpers.StateOf(), new PrepareStorageSwitch(Guid.NewGuid(), folder, "marker"));

        answer.Should().BeOfType<StorageSwitchReadiness.CannotRead>().Which.Reason.Should().Contain(folder);
    }

    [Fact]
    public async Task A_replica_that_cannot_reload_the_state_says_why()
    {
        var states = new ObjectStorageStateCache(
            _ => Task.FromException<ObjectStorageState>(new InvalidOperationException("the database is away")));

        var answer = await Ask(states, new PrepareStorageSwitch(Guid.NewGuid(), Folder: null, MarkerName: null));

        answer.Should().Be(new StorageSwitchReadiness.CannotRead("the database is away"));
    }

    private static async Task<StorageSwitchReadiness> Ask(ObjectStorageStateCache states, PrepareStorageSwitch request)
    {
        await using var replica = new ServiceCollection()
            .AddLogging()
            .AddSingleton(states)
            .AddReplicaRequestHandler<PrepareStorageSwitchHandler, PrepareStorageSwitch, StorageSwitchReadiness>()
            .AddSingleton<ReplicaRequestHandlers>()
            .BuildServiceProvider();
        var answer = await replica.GetRequiredService<ReplicaRequestHandlers>().AnswerAsync(
            ReplicaRequestRoute.NameOf<PrepareStorageSwitch>(), JsonSerializer.Serialize(request, ClusterBus.JsonOptions));
        return JsonSerializer.Deserialize<StorageSwitchReadiness>(answer!, ClusterBus.JsonOptions)!;
    }
}
