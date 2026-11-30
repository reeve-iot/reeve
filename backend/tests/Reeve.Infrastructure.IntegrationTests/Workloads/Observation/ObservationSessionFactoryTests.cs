using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationSessionFactoryTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private static readonly DateTimeOffset ReceivedAt = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly ObservationOptIn Replicating =
        ObservationOptIn.From(new HashSet<string> { "vendor" }, ObservedTelemetry.State, "acme/adapter", "1.0.0");

    private readonly IObservationOptInResolver _resolver = Substitute.For<IObservationOptInResolver>();

    private ObservationLocalSessions LocalSessions { get; } = new(TimeProvider.System);

    private static long Applied(IObservationSession session, SessionEnvelope envelope, DateTimeOffset receivedAtUtc)
    {
        var q = session.Assign(envelope, receivedAtUtc);
        session.Completed(q);
        return q;
    }

    [Fact]
    public async Task A_replicating_session_writes_observed_frames_with_their_verbatim_payload_and_closes_at_the_assigned_q()
    {
        Resolves(Replicating);
        await using var session = await CreateAsync(Build(), Guid.NewGuid());
        using var run = new CancellationTokenSource();
        var running = session.RunAsync(run.Token);

        var state = SessionProtocol.CreateData(new DeviceStateMessage("dev", new Dictionary<string, object> { ["on"] = true }));
        const string vendorPayload = """{ "b" : [1, 2] }""";
        Applied(session, state, ReceivedAt).Should().Be(1);
        Applied(session, new SessionEnvelope("m-vendor", SessionFrameType.Data, JsonDocument.Parse(vendorPayload).RootElement, "vendor"),
            ReceivedAt.AddMilliseconds(1)).Should().Be(2);
        Applied(session, new SessionEnvelope("m-absent", SessionFrameType.Data, null, "vendor"), ReceivedAt).Should().Be(3);
        Applied(session, new SessionEnvelope("m-null", SessionFrameType.Data, JsonDocument.Parse("null").RootElement, "vendor"),
            ReceivedAt).Should().Be(4);
        await EventuallyAsync(async () => (await DataEntriesAsync()).Length == 4, "four observations appended");

        var data = await DataEntriesAsync();
        data.Select(e => Field(e, "k")).Should().Equal(SessionDataKinds.State, "vendor", "vendor", "vendor");
        data.Select(e => Field(e, "m")).Should().Equal(state.MessageId, "m-vendor", "m-absent", "m-null");
        Encoding.UTF8.GetString((byte[])data[0]["f"]!).Should().Be(state.Payload!.Value.GetRawText());
        Encoding.UTF8.GetString((byte[])data[1]["f"]!).Should().Be(vendorPayload, "the payload is kept byte for byte");
        Encoding.UTF8.GetString((byte[])data[2]["f"]!).Should().Be("null", "an absent payload reads as JSON null");
        Encoding.UTF8.GetString((byte[])data[3]["f"]!).Should().Be("null");
        Field(data[1], "r").Should().Be(ReceivedAt.AddMilliseconds(1).ToUnixTimeMilliseconds().ToString());
        Field((await EntriesAsync())[0], "opt").Should().Be(Replicating.Opt);

        await run.CancelAsync();
        await session.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);

        Field((await EntriesAsync())[^1], "g").Should().Be("close");
        Field((await EntriesAsync())[^1], "last").Should().Be("4");
    }

    [Fact]
    public async Task A_session_whose_opt_in_is_off_still_opens_and_closes_the_chain()
    {
        Resolves(ObservationOptIn.Off);
        await using var session = await CreateAsync(Build(), Guid.NewGuid());
        using var run = new CancellationTokenSource();
        var running = session.RunAsync(run.Token);
        await EventuallyAsync(async () => (await EntriesAsync()).Length == 1, "the open marker");

        await run.CancelAsync();
        await session.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);

        var entries = await EntriesAsync();
        entries.Select(e => Field(e, "g")).Should().Equal("open", "close");
        Field(entries[0], "opt").Should().Be(ObservationOptIn.OffOpt);
    }

    [Theory]
    [InlineData(61, "0")]
    [InlineData(0, "1")]
    public async Task The_grace_counts_from_the_registration_timestamp_passed_in(int registeredSecondsAgo, string priorClosed)
    {
        var predecessor = Guid.NewGuid();
        await Store.OpenAsync(Instance, predecessor, null, "opt", force: false);
        Resolves(Replicating);
        var session = Guid.NewGuid();
        var registeredAt = TimeProvider.System.GetTimestamp() - registeredSecondsAgo * TimeProvider.System.TimestampFrequency;
        await using var created = await CreateAsync(Build(graceMs: 60_000), session, registeredAt);
        using var run = new CancellationTokenSource();

        var running = created.RunAsync(run.Token);

        if (registeredSecondsAgo == 0)
        {
            await EventuallyAsync(async () => (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "pending") == session.ToString("N"),
                "the session waits for its predecessor within the grace");
            await Store.CloseAsync(Instance, predecessor, lastAssignedQ: 0);
        }

        await EventuallyAsync(async () => (await EntriesAsync()).Any(e => Field(e, "g") == "open" && Field(e, "s") == session.ToString("N")),
            "the session opened");
        Field((await EntriesAsync()).Last(e => Field(e, "g") == "open"), "priorClosed").Should().Be(priorClosed,
            "only a registration older than the grace forces its open");
        await run.CancelAsync();
        await created.CloseAsync(CancellationToken.None);
        await running.WaitAsync(Deadline);
    }

    private void Resolves(ObservationOptIn optIn) =>
        _resolver.ResolveAsync(Instance, Arg.Any<CancellationToken>()).Returns(new ValueTask<ObservationOptIn>(optIn));

    private async Task<IObservationSession> CreateAsync(ObservationSessionFactory factory, Guid session, long? registeredAt = null)
    {
        var registration = await factory.ReserveAsync(Instance, session, registeredAt ?? TimeProvider.System.GetTimestamp(),
            CancellationToken.None);
        return await factory.CreateAsync(registration, _ => Task.FromResult(true), _ => Task.CompletedTask, CancellationToken.None);
    }

    private ObservationSessionFactory Build(int graceMs = 300)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            TotalBudgetBytes = 64 * MiB,
            PerStreamBudgetBytes = 64 * MiB,
            BatchIntervalMilliseconds = 5,
            HeartbeatIntervalMilliseconds = 50,
            OpenRetryMilliseconds = 20,
            HandoverGraceMilliseconds = graceMs,
            CloseFlushMilliseconds = 2_000,
        };
        var mode = ObservationReplicationTestMode.Create(true);
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), wrapped,
            TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        return new ObservationSessionFactory(mode, wrapped, LocalSessions, TimeProvider.System, NullLoggerFactory.Instance,
            () => new ObservationReplicationServices(Store, shares,
                new ObservationDispatchGate(wrapped, TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance), _resolver,
                Substitute.For<IObservationReaders>(), ObservationTestTelemetry.Metrics(), NoObservationAppendHints.Instance));
    }

    private async Task<StreamEntry[]> DataEntriesAsync() => (await EntriesAsync()).Where(e => !e["q"].IsNull).ToArray();

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(10);
        }
    }
}
