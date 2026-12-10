using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Tests.Workloads.HealthGate;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Manifest;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed partial class SessionCertificationParityTests
{
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "1.1.0";
    private const string PreviousSpecHash = "sha256:previous-applied";
    private const string CandidateSpecHash = "sha256:candidate-applied";
    private static readonly Guid ControllerId = Guid.Parse("0f8e1a52-6a4c-4d7e-b2f1-3c5d9e7a1b44");
    private static readonly Guid BridgeId = Guid.Parse("7c3d2e19-81b5-4f0a-a6d4-2b9e8c1f5a37");
    private static readonly DateTimeOffset Now = new(2031, 1, 1, 0, 10, 0, TimeSpan.Zero);

    private enum Walk
    {
        Forward,
        Added,
        Rollback,
        UnreadablePrevious,
    }

    private static readonly Dictionary<string, (string? Previous, string? Candidate)> Schemas = new(StringComparer.Ordinal)
    {
        ["equal"] = ("3", "3"),
        ["null"] = (null, null),
        ["changed"] = ("2", "3"),
    };

    private static readonly Dictionary<string, (string Previous, string Candidate)> Protocols = new(StringComparer.Ordinal)
    {
        ["both"] = (Range("2", "1"), Range("2", "2")),
        ["current only"] = (Range("2", "1"), Range("3", "3")),
        ["candidate only"] = (Range("1", "1"), Range("2", "2")),
        ["unparseable candidate"] = (Range("2", "1"), Range("x", "1")),
        ["unparseable current"] = (Range("x", "1"), Range("2", "2")),
        ["not an object"] = (Range("2", "1"), "\"2\""),
    };

    private static readonly string[] Sessions =
        ["answering", "wrong spec hash", "wrong app version", "no apiSchema", "stale", "absent", "store fault"];

    public static TheoryData<string> Rows()
    {
        var rows = new TheoryData<string>();
        foreach (var row in AllRows())
        {
            rows.Add(row.Name);
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Reeve_certifies_every_row_as_the_reference_does(string name)
    {
        var row = AllRows().Single(r => r.Name == name);

        var reeve = await CertifyAsync(row, candidateHeartbeat: 30);

        Format(reeve).Should().Be(Golden[name]);
    }

    [Fact]
    public async Task The_certification_goldens_cover_every_row()
    {
        var actual = new StringBuilder();
        foreach (var row in AllRows())
        {
            var reeve = await CertifyAsync(row, candidateHeartbeat: 30);
            actual.Append("        [\"").Append(row.Name).Append("\"] = \"").Append(Format(reeve).Replace("\"", "\\\""))
                .AppendLine("\",");
        }

        Golden.Keys.Should().BeEquivalentTo(AllRows().Select(r => r.Name), actual.ToString());
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task The_planner_and_gate_end_every_row_as_the_reference_table_records(string name)
    {
        var row = AllRows().Single(r => r.Name == name);

        var tick = await GateAsync(row);

        Format(tick).Should().Be(GateOutcome(Golden[name]));
    }

    public static TheoryData<string> AddedRows()
    {
        var rows = new TheoryData<string>();
        foreach (var row in AllRows().Where(r => r.Walk == Walk.Added))
        {
            rows.Add(row.Name);
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(AddedRows))]
    public async Task An_unreadable_previous_side_certifies_through_the_planner_as_an_added_workload(string name)
    {
        var added = AllRows().Single(r => r.Name == name);

        var asAdded = await GateAsync(added);
        var asUnreadable = await GateAsync(added with { Walk = Walk.UnreadablePrevious });

        Format(asUnreadable).Should().Be(Format(asAdded));
    }

    [Fact]
    public async Task A_manifests_heartbeat_does_not_change_when_a_session_counts_as_stale()
    {
        var row = new Row(Walk.Forward, "equal", "both", "answering", LastHeardSecondsAgo: 120);

        var reeve30 = await CertifyAsync(row, candidateHeartbeat: 30);
        var reeve60 = await CertifyAsync(row, candidateHeartbeat: 60);

        reeve30.Candidate!.Stale.Should().BeTrue();
        reeve60.Candidate!.Stale.Should().BeTrue();
    }

    public static TheoryData<int, int> Cadences() => new()
    {
        { -5, 90 }, { 0, 90 }, { 1, 90 }, { 29, 90 }, { 30, 90 }, { 31, 93 }, { 45, 135 }, { 60, 180 }, { 300, 900 },
    };

    [Theory]
    [MemberData(nameof(Cadences))]
    public void Staleness_matches_the_reference_over_every_cadence_and_boundary(int cadence, int timeoutSeconds)
    {
        int[] secondsAgo = [0, 89, 90, 91, 134, 135, 136, 179, 180, 181, 899, 900, 901];

        HeartbeatPolicy.LivenessTimeout(cadence).Should().Be(TimeSpan.FromSeconds(timeoutSeconds));
        foreach (var ago in secondsAgo)
        {
            HeartbeatPolicy.IsTimedOut(Now.AddSeconds(-ago), Now, cadence)
                .Should().Be(ago > timeoutSeconds, $"cadence {cadence}, {ago}s ago");
        }
    }

    [Theory]
    [InlineData("0", false, true)]
    [InlineData("1", true, false)]
    [InlineData(" 1", true, false)]
    [InlineData("01", true, false)]
    [InlineData("-1", false, false)]
    [InlineData("x", false, false)]
    [InlineData("", false, false)]
    public void A_protocol_token_reads_as_the_reference_reads_it(string token, bool againstOne, bool againstZero)
    {
        WorkloadProtocolPolicy.IsCompatible(new ProtocolRange(token, token), new ProtocolRange("1", "1"))
            .Should().Be(againstOne);
        WorkloadProtocolPolicy.IsCompatible(new ProtocolRange(token, token), new ProtocolRange("0", "0"))
            .Should().Be(againstZero);
    }

    private sealed record Row(Walk Walk, string Schema, string Protocol, string Session, int LastHeardSecondsAgo = 10)
    {
        public string Name => $"{Walk}, schema {Schema}, protocol {Protocol}, session {Session}";
    }

    private static IEnumerable<Row> AllRows()
    {
        Walk[] walks = [Walk.Forward, Walk.Added, Walk.Rollback, Walk.UnreadablePrevious];
        foreach (var walk in walks)
        {
            foreach (var schema in Schemas.Keys)
            {
                foreach (var protocol in Protocols.Keys)
                {
                    yield return new Row(walk, schema, protocol, "answering");
                }
            }

            foreach (var session in Sessions.Skip(1))
            {
                yield return new Row(walk, "equal", "both", session);
            }
        }
    }

    private static async Task<WorkloadHealthGateTickResult> GateAsync(Row row)
    {
        var (previousSchema, candidateSchema) = Schemas[row.Schema];
        var (previousProtocol, candidateProtocol) = Protocols[row.Protocol];
        var previous = row.Walk switch
        {
            Walk.Added => Read(Deployment(Bridge())),
            Walk.UnreadablePrevious => GroupManifestRead.Unreadable,
            _ => Read(Deployment(Controller('a', previousProtocol, previousSchema, 30), Bridge())),
        };
        var manifests = new Dictionary<string, GroupManifestRead>(StringComparer.Ordinal)
        {
            [FromVersion] = previous,
            [ToVersion] = Read(Deployment(Controller('b', candidateProtocol, candidateSchema, 30), Bridge())),
        };
        (Guid, string)[] rows = row.Walk == Walk.Added
            ? [(BridgeId, "bridge")]
            : [(ControllerId, "controller"), (BridgeId, "bridge")];

        using var gate = ReeveGateComposition.Build(manifests, rows, Now);
        var plan = await gate.PlanAsync();
        plan.PreviousUnreadable.Should().Be(row.Walk == Walk.UnreadablePrevious);
        var item = plan.Workloads.Single(w => w.WorkloadId == "controller");
        var request = row.Walk == Walk.Rollback
            ? ReeveGateComposition.Rollback(item)
            : ReeveGateComposition.Forward(item, Now.AddMinutes(-3));

        if (row.Session != "absent" && row.Session != "store fault")
        {
            await gate.Presence.UpsertAsync(Entry(
                row.Session == "wrong spec hash" ? "sha256:other" : request.ExpectedSpecHash,
                row.Session == "wrong app version" ? "9.9.9" : request.ToVersion!,
                row.Session == "no apiSchema" ? null : "3",
                30,
                Now.AddSeconds(row.Session == "stale" ? -91 : -row.LastHeardSecondsAgo),
                item.Reference.InstanceId));
        }

        gate.Presence.FaultReads = row.Session == "store fault";
        return await gate.TickAsync(request);
    }

    private static string GateOutcome(string golden)
    {
        const string waiting = "Pending - clock=running | no qualifying post-apply candidate yet";
        if (golden == "NoCandidate")
        {
            return waiting;
        }

        if (golden == "Unavailable")
        {
            return "Pending - clock=paused | rollout evidence unavailable — clock paused";
        }

        var verdict = CandidateVerdict().Match(golden);
        verdict.Success.Should().BeTrue(golden);
        var (code, stale, detail) = (verdict.Groups[1].Value, verdict.Groups[2].Value, verdict.Groups[3].Value);
        if (code != "-")
        {
            return $"Failed {code} clock=running | {detail}";
        }

        return stale == "True" ? waiting : "Passed - clock=running | ";
    }

    private static string Format(WorkloadHealthGateTickResult tick)
    {
        var clock = tick.NextClockState.PausedSinceUtc is not null ? "paused"
            : tick.NextClockState.ClockStartedAtUtc is not null ? "running"
            : "unstarted";
        return $"{tick.Verdict} {tick.FailureReason ?? "-"} clock={clock} | {HashFree(tick.Detail)}";
    }

    private static GroupManifestRead Read(string deploymentJson) => new(Parse(deploymentJson), Refused: false);

    private static async Task<SessionEvidence> CertifyAsync(Row row, int candidateHeartbeat)
    {
        var (previousSchema, candidateSchema) = Schemas[row.Schema];
        var (previousProtocol, candidateProtocol) = Protocols[row.Protocol];
        var previousJson = row.Walk == Walk.Added
            ? Deployment(Bridge())
            : Deployment(Controller('a', previousProtocol, previousSchema, 30), Bridge());
        var candidateJson = Deployment(Controller('b', candidateProtocol, candidateSchema, candidateHeartbeat), Bridge());

        var rollback = row.Walk == Walk.Rollback;
        var expectedHash = rollback ? PreviousSpecHash : CandidateSpecHash;
        var toVersion = rollback ? FromVersion : ToVersion;

        var store = new WorkloadPresenceStoreFake { FaultReads = row.Session == "store fault" };
        if (row.Session != "absent" && row.Session != "store fault")
        {
            await store.UpsertAsync(Entry(
                row.Session == "wrong spec hash" ? "sha256:other" : expectedHash,
                row.Session == "wrong app version" ? "9.9.9" : toVersion,
                row.Session == "no apiSchema" ? null : "3",
                30,
                Now.AddSeconds(row.Session == "stale" ? -91 : -row.LastHeardSecondsAgo)));
        }

        var candidateExtensions = ControllerOf(candidateJson).Extensions;
        var currentExtensions = row.Walk is Walk.Forward or Walk.Rollback
            ? ControllerOf(previousJson).Extensions
            : candidateExtensions;
        return await new PresenceRolloutCertifier(
                new WorkloadPresenceReader(store, NullLogger<WorkloadPresenceReader>.Instance))
            .CertifyAsync(
                new SessionCertificationRequest
                {
                    InstanceId = ControllerId,
                    ExpectedSpecHash = expectedHash,
                    ToVersion = toVersion,
                    CurrentExtensions = currentExtensions,
                    CandidateExtensions = rollback ? currentExtensions : candidateExtensions,
                },
                Now);
    }

    private static string Format(SessionEvidence evidence)
        => evidence.Candidate is { } c
            ? $"{evidence.Evidence} {c.IdentityFailure ?? "-"} stale={c.Stale} | {HashFree(c.Detail)}"
            : evidence.Evidence.ToString();

    private static string? HashFree(string? detail)
        => detail is null ? null : AppliedHash().Replace(detail, "applied '<hash>'");

    private static string Range(string version, string minSupported)
        => $$"""{"version":"{{version}}","minSupported":"{{minSupported}}"}""";

    private static string Deployment(params string[] workloads)
        => $$"""{"schemaVersion":1,"workloads":[{{string.Join(",", workloads)}}]}""";

    private static string Controller(char digest, string protocol, string? apiSchema, int heartbeat)
    {
        var schema = apiSchema is null ? "" : $$""","apiSchema":"{{apiSchema}}" """;
        return $$"""
            {"id":"controller","displayName":"Controller",
             "image":{"ref":"ghcr.io/acme/controller","digest":"sha256:{{new string(digest, 64)}}"},
             "kind":"service","health":{"mode":"adapter-session","heartbeatSeconds":{{heartbeat}}},
             "extensions":{"reeve":{"protocol":{{protocol}}{{schema}} } } }
            """;
    }

    private static string Bridge() => $$"""
        {"id":"bridge","displayName":"Bridge",
         "image":{"ref":"ghcr.io/acme/bridge","digest":"sha256:{{new string('c', 64)}}"},
         "kind":"service","health":{"mode":"container"},
         "extensions":{"reeve":{"protocol":{"version":"1","minSupported":"1"} } } }
        """;

    private static DeploymentManifest Parse(string deploymentJson)
    {
        using var document = JsonDocument.Parse(deploymentJson);
        var manifest = DeploymentManifestParser.Parse(document.RootElement, [], out var errors);
        errors.Should().BeEmpty();
        return manifest!;
    }

    private static WorkloadManifest ControllerOf(string deploymentJson)
        => Parse(deploymentJson).Workloads.Single(w => w.Id == "controller");

    private static WorkloadPresenceEntry Entry(
        string specHash, string appVersion, string? apiSchema, int heartbeatSeconds, DateTimeOffset lastHeard,
        Guid? instanceId = null)
        => new(
            instanceId ?? ControllerId,
            "replica-a",
            Guid.Parse("3e1f9b2c-0d4a-4b6e-8c7f-1a2b3c4d5e6f"),
            specHash,
            appVersion,
            apiSchema,
            "2",
            "2",
            Now.AddMinutes(-2),
            lastHeard,
            heartbeatSeconds);

    private static readonly Dictionary<string, string> Golden = new(StringComparer.Ordinal)
    {
        ["Forward, schema equal, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Forward, schema equal, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [3..3] (ok=False)",
        ["Forward, schema equal, protocol candidate only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [1..1] (ok=False) and/or module N+1 [2..2] (ok=True)",
        ["Forward, schema equal, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [x..1] (ok=False)",
        ["Forward, schema equal, protocol unparseable current, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [2..2] (ok=True)",
        ["Forward, schema equal, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [..] (ok=False)",
        ["Forward, schema null, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Forward, schema null, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [3..3] (ok=False)",
        ["Forward, schema null, protocol candidate only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [1..1] (ok=False) and/or module N+1 [2..2] (ok=True)",
        ["Forward, schema null, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [x..1] (ok=False)",
        ["Forward, schema null, protocol unparseable current, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [2..2] (ok=True)",
        ["Forward, schema null, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [..] (ok=False)",
        ["Forward, schema changed, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Forward, schema changed, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [3..3] (ok=False)",
        ["Forward, schema changed, protocol candidate only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [1..1] (ok=False) and/or module N+1 [2..2] (ok=True)",
        ["Forward, schema changed, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [x..1] (ok=False)",
        ["Forward, schema changed, protocol unparseable current, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [2..2] (ok=True)",
        ["Forward, schema changed, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [2..1] (ok=True) and/or module N+1 [..] (ok=False)",
        ["Forward, schema equal, protocol both, session wrong spec hash"] = "Candidate SpecHashMismatch stale=False | HELLO specHash 'sha256:other' != applied '<hash>'",
        ["Forward, schema equal, protocol both, session wrong app version"] = "Candidate AppVersionMismatch stale=False | HELLO appVersion '9.9.9' != ToVersion '1.1.0'",
        ["Forward, schema equal, protocol both, session no apiSchema"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '<none>' != the module's declared pair contract '3' (mixed pair — module and sidecar speak different dialects)",
        ["Forward, schema equal, protocol both, session stale"] = "Candidate - stale=True | ",
        ["Forward, schema equal, protocol both, session absent"] = "NoCandidate",
        ["Forward, schema equal, protocol both, session store fault"] = "Unavailable",
        ["Added, schema equal, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Added, schema equal, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [3..3] (ok=False) and/or module N+1 [3..3] (ok=False)",
        ["Added, schema equal, protocol candidate only, session answering"] = "Candidate - stale=False | ",
        ["Added, schema equal, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["Added, schema equal, protocol unparseable current, session answering"] = "Candidate - stale=False | ",
        ["Added, schema equal, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [..] (ok=False) and/or module N+1 [..] (ok=False)",
        ["Added, schema null, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Added, schema null, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [3..3] (ok=False) and/or module N+1 [3..3] (ok=False)",
        ["Added, schema null, protocol candidate only, session answering"] = "Candidate - stale=False | ",
        ["Added, schema null, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["Added, schema null, protocol unparseable current, session answering"] = "Candidate - stale=False | ",
        ["Added, schema null, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [..] (ok=False) and/or module N+1 [..] (ok=False)",
        ["Added, schema changed, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Added, schema changed, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [3..3] (ok=False) and/or module N+1 [3..3] (ok=False)",
        ["Added, schema changed, protocol candidate only, session answering"] = "Candidate - stale=False | ",
        ["Added, schema changed, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["Added, schema changed, protocol unparseable current, session answering"] = "Candidate - stale=False | ",
        ["Added, schema changed, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [..] (ok=False) and/or module N+1 [..] (ok=False)",
        ["Added, schema equal, protocol both, session wrong spec hash"] = "Candidate SpecHashMismatch stale=False | HELLO specHash 'sha256:other' != applied '<hash>'",
        ["Added, schema equal, protocol both, session wrong app version"] = "Candidate AppVersionMismatch stale=False | HELLO appVersion '9.9.9' != ToVersion '1.1.0'",
        ["Added, schema equal, protocol both, session no apiSchema"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '<none>' != the module's declared pair contract '3' (mixed pair — module and sidecar speak different dialects)",
        ["Added, schema equal, protocol both, session stale"] = "Candidate - stale=True | ",
        ["Added, schema equal, protocol both, session absent"] = "NoCandidate",
        ["Added, schema equal, protocol both, session store fault"] = "Unavailable",
        ["Rollback, schema equal, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema equal, protocol current only, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema equal, protocol candidate only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [1..1] (ok=False) and/or module N+1 [1..1] (ok=False)",
        ["Rollback, schema equal, protocol unparseable candidate, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema equal, protocol unparseable current, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["Rollback, schema equal, protocol not an object, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema null, protocol both, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema null, protocol current only, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema null, protocol candidate only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [1..1] (ok=False) and/or module N+1 [1..1] (ok=False)",
        ["Rollback, schema null, protocol unparseable candidate, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema null, protocol unparseable current, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["Rollback, schema null, protocol not an object, session answering"] = "Candidate - stale=False | ",
        ["Rollback, schema changed, protocol both, session answering"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '3' != the module's declared pair contract '2' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema changed, protocol current only, session answering"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '3' != the module's declared pair contract '2' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema changed, protocol candidate only, session answering"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '3' != the module's declared pair contract '2' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema changed, protocol unparseable candidate, session answering"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '3' != the module's declared pair contract '2' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema changed, protocol unparseable current, session answering"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '3' != the module's declared pair contract '2' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema changed, protocol not an object, session answering"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '3' != the module's declared pair contract '2' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema equal, protocol both, session wrong spec hash"] = "Candidate SpecHashMismatch stale=False | HELLO specHash 'sha256:other' != applied '<hash>'",
        ["Rollback, schema equal, protocol both, session wrong app version"] = "Candidate AppVersionMismatch stale=False | HELLO appVersion '9.9.9' != ToVersion '1.0.0'",
        ["Rollback, schema equal, protocol both, session no apiSchema"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '<none>' != the module's declared pair contract '3' (mixed pair — module and sidecar speak different dialects)",
        ["Rollback, schema equal, protocol both, session stale"] = "Candidate - stale=True | ",
        ["Rollback, schema equal, protocol both, session absent"] = "NoCandidate",
        ["Rollback, schema equal, protocol both, session store fault"] = "Unavailable",
        ["UnreadablePrevious, schema equal, protocol both, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema equal, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [3..3] (ok=False) and/or module N+1 [3..3] (ok=False)",
        ["UnreadablePrevious, schema equal, protocol candidate only, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema equal, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["UnreadablePrevious, schema equal, protocol unparseable current, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema equal, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [..] (ok=False) and/or module N+1 [..] (ok=False)",
        ["UnreadablePrevious, schema null, protocol both, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema null, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [3..3] (ok=False) and/or module N+1 [3..3] (ok=False)",
        ["UnreadablePrevious, schema null, protocol candidate only, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema null, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["UnreadablePrevious, schema null, protocol unparseable current, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema null, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [..] (ok=False) and/or module N+1 [..] (ok=False)",
        ["UnreadablePrevious, schema changed, protocol both, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema changed, protocol current only, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [3..3] (ok=False) and/or module N+1 [3..3] (ok=False)",
        ["UnreadablePrevious, schema changed, protocol candidate only, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema changed, protocol unparseable candidate, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [x..1] (ok=False) and/or module N+1 [x..1] (ok=False)",
        ["UnreadablePrevious, schema changed, protocol unparseable current, session answering"] = "Candidate - stale=False | ",
        ["UnreadablePrevious, schema changed, protocol not an object, session answering"] = "Candidate ProtocolIncompatible stale=False | sidecar protocol [2..2] not compatible with module N [..] (ok=False) and/or module N+1 [..] (ok=False)",
        ["UnreadablePrevious, schema equal, protocol both, session wrong spec hash"] = "Candidate SpecHashMismatch stale=False | HELLO specHash 'sha256:other' != applied '<hash>'",
        ["UnreadablePrevious, schema equal, protocol both, session wrong app version"] = "Candidate AppVersionMismatch stale=False | HELLO appVersion '9.9.9' != ToVersion '1.1.0'",
        ["UnreadablePrevious, schema equal, protocol both, session no apiSchema"] = "Candidate ApiSchemaMismatch stale=False | HELLO apiSchema '<none>' != the module's declared pair contract '3' (mixed pair — module and sidecar speak different dialects)",
        ["UnreadablePrevious, schema equal, protocol both, session stale"] = "Candidate - stale=True | ",
        ["UnreadablePrevious, schema equal, protocol both, session absent"] = "NoCandidate",
        ["UnreadablePrevious, schema equal, protocol both, session store fault"] = "Unavailable",
    };

    [GeneratedRegex(@"^Candidate (\S+) stale=(True|False) \| (.*)$")]
    private static partial Regex CandidateVerdict();

    [GeneratedRegex("applied '[^']*'")]
    private static partial Regex AppliedHash();
}
