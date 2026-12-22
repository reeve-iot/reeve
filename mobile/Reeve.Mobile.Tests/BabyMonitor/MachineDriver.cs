using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

internal sealed class MachineDriver
{
    public static readonly DateTimeOffset ServerOrigin = new(2026, 10, 8, 2, 0, 0, TimeSpan.Zero);

    public MachineDriver(string profileName = "Nursery")
    {
        S = MonitorSession.Off(ProfileId, profileName);
    }

    public Guid ProfileId { get; } = Guid.NewGuid();

    public MonitorTimings T { get; init; } = MonitorTimings.Default;

    public TimeSpan Now { get; set; } = TimeSpan.FromSeconds(100);

    public MonitorSession S { get; private set; }

    public DateTimeOffset ServerNow => ServerOrigin + Now;

    public List<MonitorEffect> Send(MonitorInput input)
    {
        var step = BabyMonitorSessionMachine.Reduce(S, input, Now, T);
        S = step.Session;
        return [.. step.Effects];
    }

    public List<MonitorEffect> At(TimeSpan now)
    {
        Now = now;
        return Send(new Tick());
    }

    public List<MonitorEffect> Advance(TimeSpan by) => At(Now + by);

    public List<MonitorEffect> Start(string? name = null, BabyMonitorHeardEntry? heard = null)
        => Send(new StartRequested(name ?? S.ProfileName) { Heard = heard });

    public Guid StartOk(Guid? sessionId = null, BabyMonitorStateResponse? state = null, int intervalSeconds = 30, int ttlSeconds = 90)
    {
        var id = sessionId ?? Guid.NewGuid();
        Send(new StartAnswered(S.Seq, ApiOutcome<BabyMonitorSessionResponse>.Ok(SessionOk(id, state, intervalSeconds, ttlSeconds))));
        return id;
    }

    public Guid Run(BabyMonitorStateResponse? state = null, int intervalSeconds = 30, int ttlSeconds = 90, BabyMonitorHeardEntry? heard = null)
    {
        Start(heard: heard);
        Advance(TimeSpan.FromSeconds(2));
        return StartOk(null, state, intervalSeconds, ttlSeconds);
    }

    public List<MonitorEffect> Beat(BabyMonitorStateResponse? state = null) => Beat(ApiOutcome<BabyMonitorStateResponse>.Ok(state ?? State()));

    public List<MonitorEffect> BeatFail(ApiOutcomeKind kind) => Beat(ApiOutcome<BabyMonitorStateResponse>.Failed(kind));

    private List<MonitorEffect> Beat(ApiOutcome<BabyMonitorStateResponse> outcome)
    {
        var all = new List<MonitorEffect>();
        if (Now < S.NextRequestAt)
        {
            all.AddRange(At(S.NextRequestAt));
        }

        all.AddRange(Send(new HeartbeatAnswered(S.Seq, outcome)));
        return all;
    }

    public BabyMonitorEpisodeResponse Episode(Guid id, int ringCount = 1, bool acknowledged = false, string trigger = BabyMonitorTriggers.Sound, string? soundClass = "crying")
        => new(id, ServerOrigin, trigger, soundClass, ServerNow, ringCount, acknowledged, null, null);

    public BabyMonitorStateResponse State(
        BabyMonitorEpisodeResponse? episode = null,
        IEnumerable<string>? health = null,
        DateTimeOffset? serverTime = null,
        DateTimeOffset? committed = null,
        bool noCommit = false)
    {
        var at = serverTime ?? ServerNow;
        return new BabyMonitorStateResponse(ProfileId, at, null, episode, (health ?? []).ToArray(), [])
        {
            EvaluatorLastCommittedAtUtc = noCommit ? null : committed ?? at,
        };
    }

    public BabyMonitorSessionResponse SessionOk(Guid sessionId, BabyMonitorStateResponse? state = null, int intervalSeconds = 30, int ttlSeconds = 90)
        => new(sessionId, intervalSeconds, ttlSeconds, state ?? State());

    public BabyMonitorMessage Message(
        string kind,
        Guid? episodeId = null,
        int? ringCount = null,
        string? reason = null,
        string? subject = null,
        Guid? sessionId = null,
        string? trigger = null,
        string? soundClass = null,
        DateTimeOffset? sentAt = null)
        => new(ProfileId, kind, sentAt ?? ServerNow)
        {
            EpisodeId = episodeId, RingCount = ringCount, Reason = reason, SubjectDisplayName = subject,
            SessionId = sessionId, Trigger = trigger, SoundClass = soundClass,
        };

    public List<MonitorEffect> Receive(BabyMonitorMessage message) => Send(new MessageArrived(message));

    public List<MonitorEffect> RunUntil(TimeSpan until, Func<MonitorEffect, MonitorInput?>? respond = null)
    {
        respond ??= OkBeats();
        var all = new List<MonitorEffect>();
        while (Now < until)
        {
            all.AddRange(Pump(At(Now + TimeSpan.FromSeconds(1)), respond));
        }

        return all;
    }

    public List<MonitorEffect> Pump(IEnumerable<MonitorEffect> effects, Func<MonitorEffect, MonitorInput?> respond)
    {
        var all = new List<MonitorEffect>(effects);
        var queue = new Queue<MonitorEffect>(all);
        while (queue.Count > 0)
        {
            var input = respond(queue.Dequeue());
            if (input is null)
            {
                continue;
            }

            var produced = Send(input);
            all.AddRange(produced);
            foreach (var effect in produced)
            {
                queue.Enqueue(effect);
            }
        }

        return all;
    }

    public Func<MonitorEffect, MonitorInput?> OkBeats(Func<BabyMonitorStateResponse>? state = null) => effect => effect switch
    {
        PutHeartbeat beat => new HeartbeatAnswered(beat.Seq, ApiOutcome<BabyMonitorStateResponse>.Ok(state?.Invoke() ?? State())),
        PostSession post => new StartAnswered(post.Seq, ApiOutcome<BabyMonitorSessionResponse>.Ok(SessionOk(Guid.NewGuid(), state?.Invoke()))),
        _ => null,
    };

    public static Func<MonitorEffect, MonitorInput?> Failing(ApiOutcomeKind kind) => effect => effect switch
    {
        PutHeartbeat beat => new HeartbeatAnswered(beat.Seq, ApiOutcome<BabyMonitorStateResponse>.Failed(kind)),
        PostSession post => new StartAnswered(post.Seq, ApiOutcome<BabyMonitorSessionResponse>.Failed(kind)),
        _ => null,
    };
}
