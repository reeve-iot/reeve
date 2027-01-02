using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneListFindingCountsTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly IDeviceModelFindingQuery findings = Substitute.For<IDeviceModelFindingQuery>();
    private readonly SceneService sut;

    public SceneListFindingCountsTests() => sut = new SceneService(
        db, StoredViews.Devices(db), StoredViews.HeldObjects(db),
        NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISystemClock>(), Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
        findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: findings,
        scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task The_list_carries_each_scenes_error_and_warning_counts_from_one_query_per_severity()
    {
        var owner = Guid.NewGuid();
        var a = await sut.CreateSceneAsync(owner, new CreateSceneRequest("A", null, null, null, true, []));
        var b = await sut.CreateSceneAsync(owner, new CreateSceneRequest("B", null, null, null, true, []));
        var c = await sut.CreateSceneAsync(owner, new CreateSceneRequest("C", null, null, null, true, []));
        findings.CountOpenErrorsByObjectAsync("scene", Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [a.Id] = 2 });
        findings.CountOpenWarningsByObjectAsync("scene", Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [a.Id] = 1, [b.Id] = 3 });
        findings.ClearReceivedCalls();

        var list = (await sut.GetScenesAsync(Guid.Empty)).ToDictionary(scene => scene.Id);

        list[a.Id].Should().Match<SceneSummaryResponse>(scene => scene.ModelFindingCount == 2 && scene.ModelWarningCount == 1);
        list[b.Id].Should().Match<SceneSummaryResponse>(scene => scene.ModelFindingCount == 0 && scene.ModelWarningCount == 3);
        list[c.Id].Should().Match<SceneSummaryResponse>(scene => scene.ModelFindingCount == 0 && scene.ModelWarningCount == 0);
        await findings.Received(1).CountOpenErrorsByObjectAsync("scene", Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 3), Arg.Any<CancellationToken>());
        await findings.Received(1).CountOpenWarningsByObjectAsync("scene", Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_detail_carries_both_counts()
    {
        var scene = await sut.CreateSceneAsync(Guid.NewGuid(),new CreateSceneRequest("A", null, null, null, true, []));
        findings.CountOpenErrorsByObjectAsync("scene", Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [scene.Id] = 1 });
        findings.CountOpenWarningsByObjectAsync("scene", Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [scene.Id] = 4 });

        var detail = await sut.GetSceneAsync(Guid.Empty, scene.Id);

        detail.ModelFindingCount.Should().Be(1);
        detail.ModelWarningCount.Should().Be(4);
    }
}
