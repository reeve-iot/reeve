using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Plugins.Mqtt;

internal sealed class MqttConnection : IMqttConnection
{
    private static readonly TimeSpan BaseReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConnectionStabilityWindow = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan FirstSubscribeRetryDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxSubscribeRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IMqttClient _client;
    private readonly MqttClientOptions _clientOptions;
    private readonly MqttClientOptions _leaderClientOptions;
    private readonly MqttConnectionOptions _options;
    private readonly bool _useMqtt5;
    private readonly string _clientId;
    private readonly ILogger _logger;

    private readonly ConcurrentDictionary<string, RegisteredSubscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly object _subscriptionGate = new();
    private RegisteredSubscription[] _subscriptionSnapshot = [];

    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _reconnectSignal = new(0, 1);
    private Task? _connectLoop;
    private int _disposed;

    private readonly ConcurrentDictionary<string, SubscribeRetry> _subscribeRetries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly IHostTlsTrust _hostTlsTrust;
    private readonly MQTTnet.Channel.IMqttClientStreamProvider? _brokerStream;

    private readonly IClusterMutexProvider _availabilityLeaderProvider;
    private readonly bool _leaderGatedAvailability;
    private readonly string? _availabilityLeaderKey;
    private readonly SemaphoreSlim _leaderGate = new(1, 1);
    private IClusterMutex? _availabilityLeaderLock;
    private CancellationTokenRegistration _leaderLostRegistration;

    private volatile bool _speaksForTopic;
    private volatile bool _watchingStatus;
    private int _watchFailures;
    private long _reassertsStarted;
    private long _reassertsFinished;
    private long _passesStarted;
    private long _passesFinished;
    private bool _stepDownLogged;

    public MqttConnection(
        MqttConnectionOptions options,
        string replicaId,
        Guid instanceId,
        ILogger logger,
        IHostTlsTrust hostTlsTrust,
        IClusterMutexProvider availabilityLeaderProvider,
        MQTTnet.Channel.IMqttClientStreamProvider? brokerStream = null)
        : this(options, replicaId, instanceId, logger, new MqttClientFactory().CreateMqttClient(), hostTlsTrust, availabilityLeaderProvider,
            brokerStream: brokerStream)
    {
    }

    internal MqttConnection(
        MqttConnectionOptions options,
        string replicaId,
        Guid instanceId,
        ILogger logger,
        IMqttClient client,
        IHostTlsTrust hostTlsTrust,
        IClusterMutexProvider availabilityLeaderProvider,
        TimeProvider? timeProvider = null,
        MQTTnet.Channel.IMqttClientStreamProvider? brokerStream = null)
    {
        _brokerStream = brokerStream;
        _hostTlsTrust = hostTlsTrust ?? throw new ArgumentNullException(nameof(hostTlsTrust));
        _time = timeProvider ?? TimeProvider.System;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(options.Role))
        {
            throw new ArgumentException("MqttConnectionOptions.Role is required (it names the $share group).", nameof(options));
        }

        if (options.Will is { } willOption && options.Birth is { } birthOption
            && willOption.Topic == birthOption.Topic && willOption.Payload == birthOption.Payload)
        {
            throw new ArgumentException(
                $"MqttConnectionOptions.Birth and Will carry the same payload on '{willOption.Topic}'; the availability leader would answer its own Birth forever.",
                nameof(options));
        }

        _logger = logger;
        _useMqtt5 = options.UseMqtt5;
        _clientId = MqttTopicHelpers.BuildClientId(replicaId, instanceId, options.Role);

        _availabilityLeaderProvider = availabilityLeaderProvider ?? throw new ArgumentNullException(nameof(availabilityLeaderProvider));
        var statusTopic = options.Will?.Topic ?? options.Birth?.Topic;
        _leaderGatedAvailability = statusTopic is not null;
        var (brokerHost, brokerPort) = MqttTopicHelpers.ResolveBroker(options);
        _availabilityLeaderKey = _leaderGatedAvailability ? $"MqttStatus_{brokerHost.ToLowerInvariant()}:{brokerPort}_{statusTopic}_Leader" : null;
        _speaksForTopic = !_leaderGatedAvailability;

        _client = client ?? throw new ArgumentNullException(nameof(client));
        _client.ApplicationMessageReceivedAsync += OnApplicationMessageReceivedAsync;
        _client.ConnectedAsync += OnConnectedAsync;
        _client.DisconnectedAsync += OnDisconnectedAsync;

        _leaderClientOptions = BuildClientOptions(options, withWill: true);
        _clientOptions = _leaderGatedAvailability && options.Will is not null
            ? BuildClientOptions(options, withWill: false)
            : _leaderClientOptions;
    }

    public bool IsConnected => _client.IsConnected;

    public Task ConnectAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (_connectLoop is null)
        {
            _connectLoop = Task.Run(() => RunConnectLoopAsync(_lifetimeCts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var builder = new MqttApplicationMessageBuilder()
            .WithTopic(message.Topic)
            .WithPayload(message.Payload)
            .WithQualityOfServiceLevel(ToMqttQos(message.Reliability))
            .WithRetainFlag(message.Retain);

        if (_useMqtt5 && message.ExpirySeconds is { } expiry && expiry > 0)
        {
            builder.WithMessageExpiryInterval((uint)expiry);
        }

        await _client.PublishAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
    }

    public async Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(subscription.TopicFilter);

        var wireFilter = MqttTopicHelpers.BuildSubscribeFilter(subscription.ConsumeMode, _options.Role, subscription.TopicFilter);
        var registered = new RegisteredSubscription(
            subscription, wireFilter, MqttTopicHelpers.StripSharePrefix(subscription.TopicFilter).Split('/'));
        lock (_subscriptionGate)
        {
            var existingIndex = Array.FindIndex(_subscriptionSnapshot, item => item.WireFilter == wireFilter);
            _subscriptions[wireFilter] = registered;
            if (existingIndex >= 0)
            {
                var next = (RegisteredSubscription[])_subscriptionSnapshot.Clone();
                next[existingIndex] = registered;
                Volatile.Write(ref _subscriptionSnapshot, next);
            }
            else
            {
                var next = new RegisteredSubscription[_subscriptionSnapshot.Length + 1];
                Array.Copy(_subscriptionSnapshot, next, _subscriptionSnapshot.Length);
                next[^1] = registered;
                Volatile.Write(ref _subscriptionSnapshot, next);
            }
        }

        if (_client.IsConnected)
        {
            _subscribeRetries.TryRemove(wireFilter, out _);
            try
            {
                await ApplySubscriptionAsync(wireFilter, subscription.Reliability, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                ScheduleRetry(wireFilter, ex);
                throw;
            }
        }
    }

    public async Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        string[] toRemove;
        lock (_subscriptionGate)
        {
            toRemove = _subscriptionSnapshot
                .Where(item => string.Equals(item.Subscription.TopicFilter, topicFilter, StringComparison.Ordinal))
                .Select(item => item.WireFilter)
                .ToArray();
            foreach (var wireKey in toRemove)
            {
                _subscriptions.TryRemove(wireKey, out _);
            }

            if (toRemove.Length > 0)
            {
                var removed = toRemove.ToHashSet(StringComparer.Ordinal);
                Volatile.Write(ref _subscriptionSnapshot,
                    _subscriptionSnapshot.Where(item => !removed.Contains(item.WireFilter)).ToArray());
            }
        }

        foreach (var wireKey in toRemove)
        {
            _subscribeRetries.TryRemove(wireKey, out _);

            if (_watchingStatus && _options.Will is { } watched && wireKey == watched.Topic)
            {
                continue;
            }

            if (_client.IsConnected)
            {
                var unsub = new MqttClientUnsubscribeOptionsBuilder()
                    .WithTopicFilter(wireKey)
                    .Build();
                await _client.UnsubscribeAsync(unsub, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        if (_connectLoop is not null)
        {
            try
            {
                await _connectLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Mqtt:{ClientId}] connect loop ended with an exception during dispose.", _clientId);
            }
        }

        await _leaderGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var speaks = _speaksForTopic && _client.IsConnected;
            _speaksForTopic = false;
            if (speaks)
            {
                await PublishOfflineAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _leaderGate.Release();
        }

        await DisconnectCleanlyAsync().ConfigureAwait(false);
        _client.Dispose();
        await ReleaseLeadershipAsync().ConfigureAwait(false);

        _lifetimeCts.Dispose();
        _reconnectSignal.Dispose();
        _leaderGate.Dispose();
    }

    private async Task RunConnectLoopAsync(CancellationToken ct)
    {
        var attempt = 0;
        long? connectedAt = null;
        int? lastLoggedStep = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_client.IsConnected)
                {
                    if (connectedAt is not null)
                    {
                        var wasStable = _time.GetElapsedTime(connectedAt.Value) >= ConnectionStabilityWindow;
                        if (wasStable)
                        {
                            attempt = 0;
                            lastLoggedStep = null;
                        }

                        connectedAt = null;

                        await ReleaseLeadershipAsync().ConfigureAwait(false);
                        if (wasStable)
                        {
                            continue;
                        }

                        attempt++;
                        var delay = ComputeBackoff(attempt);
                        var step = Math.Min(attempt, 5);
                        if (lastLoggedStep != step)
                        {
                            _logger.LogWarning("[Mqtt:{ClientId}] connection dropped before becoming stable (attempt {Attempt}); retrying in {Delay:F1}s.",
                                _clientId, attempt, delay.TotalSeconds);
                            lastLoggedStep = step;
                        }

                        await Task.Delay(delay, _time, ct).ConfigureAwait(false);
                        continue;
                    }

                    var leader = !_leaderGatedAvailability || await TryBecomeAvailabilityLeaderAsync(ct).ConfigureAwait(false);
                    _speaksForTopic = leader;
                    var result = await _client.ConnectAsync(leader ? _leaderClientOptions : _clientOptions, ct).ConfigureAwait(false);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                    {
                        throw new MqttConnectRefusedException(result.ResultCode, result.ReasonString);
                    }

                    connectedAt = _time.GetTimestamp();
                    _logger.LogInformation("[Mqtt:{ClientId}] connected (role={Role}).", _clientId, _options.Role);
                }
                else
                {
                    if (connectedAt is { } since && _time.GetElapsedTime(since) >= ConnectionStabilityWindow)
                    {
                        attempt = 0;
                        lastLoggedStep = null;
                    }

                    if (_leaderGatedAvailability && await ReconcileAvailabilityLeadershipAsync(ct).ConfigureAwait(false))
                    {
                        connectedAt = null;
                        continue;
                    }

                    await WatchStatusTopicAsync(ct).ConfigureAwait(false);
                    await RetryDueSubscriptionsAsync(ct).ConfigureAwait(false);
                }

                await IdleAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!_client.IsConnected)
                {
                    await ReleaseLeadershipAsync().ConfigureAwait(false);
                }

                attempt++;
                var delay = ComputeBackoff(attempt);
                var step = Math.Min(attempt, 5);
                if (lastLoggedStep != step || (attempt > 5 && attempt % 20 == 0))
                {
                    _logger.LogWarning(ex, "[Mqtt:{ClientId}] connect failed (attempt {Attempt}); retrying in {Delay:F1}s.",
                        _clientId, attempt, delay.TotalSeconds);
                    lastLoggedStep = step;
                }
                try
                {
                    await Task.Delay(delay, _time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private static TimeSpan ComputeBackoff(int attempt)
    {
        var exp = BaseReconnectDelay.TotalSeconds * Math.Pow(2, Math.Min(attempt - 1, 6));
        var capped = Math.Min(exp, MaxReconnectDelay.TotalSeconds);
        return TimeSpan.FromSeconds(capped + Random.Shared.NextDouble() * 5);
    }

    private Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        if (args.ClientWasConnected && _disposed == 0)
            _logger.LogInformation(args.Exception, "[Mqtt:{ClientId}] disconnected (role={Role}, wasConnected={WasConnected}, reason={Reason}, detail={Detail}).",
                _clientId, _options.Role, args.ClientWasConnected, args.Reason, args.ReasonString);
        WakeLoop();
        return Task.CompletedTask;
    }

    internal void WakeLoop()
    {
        try
        {
            if (_disposed == 0 && _reconnectSignal.CurrentCount == 0)
            {
                _reconnectSignal.Release();
            }
        }
        catch (Exception e) when (e is SemaphoreFullException or ObjectDisposedException)
        {
        }
    }

    private async Task OnConnectedAsync(MqttClientConnectedEventArgs _)
    {
        _watchingStatus = false;
        _watchFailures = 0;
        await ReapplySubscriptionsAsync(_lifetimeCts.Token).ConfigureAwait(false);

        if (_speaksForTopic)
        {
            await PublishBirthAsync(_lifetimeCts.Token).ConfigureAwait(false);
        }

        await WatchStatusTopicAsync(_lifetimeCts.Token).ConfigureAwait(false);
    }

    private async Task PublishBirthAsync(CancellationToken ct)
    {
        if (_options.Birth is not { } birth)
        {
            return;
        }

        try
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(birth.Topic)
                .WithPayload(birth.Payload)
                .WithQualityOfServiceLevel(ToMqttQos(birth.Reliability))
                .WithRetainFlag(birth.Retain)
                .Build();
            await _client.PublishAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] failed to publish birth to {Topic}.", _clientId, birth.Topic);
        }
    }

    private async Task WatchStatusTopicAsync(CancellationToken ct)
    {
        if (!_leaderGatedAvailability || !_speaksForTopic || _watchingStatus || _options.Will is not { } will || _options.Birth is null)
        {
            return;
        }

        try
        {
            await ApplySubscriptionAsync(will.Topic, will.Reliability, ct).ConfigureAwait(false);
            _watchingStatus = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Log(_watchFailures++ == 0 ? LogLevel.Warning : LogLevel.Debug, ex,
                "[Mqtt:{ClientId}] could not watch {Topic}; a late offline there is not answered until it is retried.", _clientId, will.Topic);
        }
    }

    private async Task ReassertOnlineAsync()
    {
        try
        {
            var ct = _lifetimeCts.Token;
            await _leaderGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_speaksForTopic && _client.IsConnected && _availabilityLeaderLock is { } held && await held.IsValidAsync(ct).ConfigureAwait(false))
                {
                    await PublishBirthAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _leaderGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Mqtt:{ClientId}] answering an offline on the status topic did not complete.", _clientId);
        }
    }

    private async Task<bool> TryBecomeAvailabilityLeaderAsync(CancellationToken ct)
    {
        await _leaderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EnsureLeadershipCoreAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] availability-leader acquisition failed; treating as non-leader.", _clientId);
            return false;
        }
        finally
        {
            _leaderGate.Release();
        }
    }

    private async Task<bool> EnsureLeadershipCoreAsync(CancellationToken ct)
    {
        if (_availabilityLeaderLock is { } held)
        {
            if (await held.IsValidAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            await DropLeadershipCoreAsync().ConfigureAwait(false);
        }

        var mutex = await _availabilityLeaderProvider.TryAcquireAsync(_availabilityLeaderKey!, ct).ConfigureAwait(false);
        if (mutex is null)
        {
            return false;
        }

        _availabilityLeaderLock = mutex;
        _leaderLostRegistration = mutex.Lost.UnsafeRegister(static self => ((MqttConnection)self!).WakeLoop(), this);
        return true;
    }

    private async Task DropLeadershipCoreAsync()
    {
        var mutex = _availabilityLeaderLock;
        _availabilityLeaderLock = null;
        _speaksForTopic = false;
        _stepDownLogged = false;
        await _leaderLostRegistration.DisposeAsync().ConfigureAwait(false);
        if (mutex is null)
        {
            return;
        }

        try
        {
            await mutex.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Mqtt:{ClientId}] releasing the availability leadership failed; its slot ends at its time to live.", _clientId);
        }
    }

    private async Task ReleaseLeadershipAsync()
    {
        if (!_leaderGatedAvailability)
        {
            return;
        }

        await _leaderGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await DropLeadershipCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _leaderGate.Release();
        }
    }

    internal bool AnswersIdle => Volatile.Read(ref _reassertsFinished) == Volatile.Read(ref _reassertsStarted);

    internal long LeadershipPassesStarted => Volatile.Read(ref _passesStarted);

    internal long LeadershipPassesFinished => Volatile.Read(ref _passesFinished);

    private async Task<bool> ReconcileAvailabilityLeadershipAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _passesStarted);
        try { return await ReconcileLeadershipPassAsync(ct).ConfigureAwait(false); }
        finally { Interlocked.Increment(ref _passesFinished); }
    }

    private async Task<bool> ReconcileLeadershipPassAsync(CancellationToken ct)
    {
        await _leaderGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_availabilityLeaderLock is { } held)
            {
                if (await held.IsValidAsync(ct).ConfigureAwait(false))
                {
                    if (_speaksForTopic)
                    {
                        return false;
                    }

                    await DisconnectCleanlyAsync().ConfigureAwait(false);
                    return !_client.IsConnected;
                }

                var firstPass = !_stepDownLogged;
                _stepDownLogged = true;
                _logger.Log(firstPass ? LogLevel.Information : LogLevel.Debug,
                    "[Mqtt:{ClientId}] lost the availability leadership; publishing offline and handing over.", _clientId);
                var speaks = _speaksForTopic && _client.IsConnected;
                _speaksForTopic = false;
                if (speaks)
                {
                    await PublishOfflineAsync(ct).ConfigureAwait(false);
                }

                await DisconnectCleanlyAsync().ConfigureAwait(false);
                if (_client.IsConnected)
                {
                    _logger.Log(firstPass ? LogLevel.Warning : LogLevel.Debug,
                        "[Mqtt:{ClientId}] the link that carries the Will would not close; the leadership is kept and the step-down retried.", _clientId);
                    return false;
                }

                await DropLeadershipCoreAsync().ConfigureAwait(false);
                return true;
            }

            if (!await EnsureLeadershipCoreAsync(ct).ConfigureAwait(false))
            {
                return false;
            }

            _logger.LogInformation("[Mqtt:{ClientId}] took over the availability leadership; reconnecting with the Will.", _clientId);
            await DisconnectCleanlyAsync().ConfigureAwait(false);
            return !_client.IsConnected;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] the availability-leadership pass failed; it is retried at the next pass.", _clientId);
            return false;
        }
        finally
        {
            _leaderGate.Release();
        }
    }

    private async Task PublishOfflineAsync(CancellationToken ct)
    {
        if (_options.Will is not { } will)
        {
            return;
        }

        try
        {
            var offline = new MqttApplicationMessageBuilder()
                .WithTopic(will.Topic)
                .WithPayload(will.Payload)
                .WithQualityOfServiceLevel(ToMqttQos(will.Reliability))
                .WithRetainFlag(will.Retain)
                .Build();
            await _client.PublishAsync(offline, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "[Mqtt:{ClientId}] failed to publish offline to {Topic}.", _clientId, will.Topic);
        }
    }

    private async Task DisconnectCleanlyAsync()
    {
        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync(new MqttClientDisconnectOptions(), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private async Task ReapplySubscriptionsAsync(CancellationToken ct)
    {
        foreach (var registered in Volatile.Read(ref _subscriptionSnapshot))
        {
            await TryApplyAsync(registered, ct).ConfigureAwait(false);
        }
    }

    internal async Task RetryDueSubscriptionsAsync(CancellationToken ct)
    {
        var now = _time.GetTimestamp();
        foreach (var (wireFilter, retry) in _subscribeRetries.ToArray())
        {
            if (retry.DueAt > now)
            {
                continue;
            }

            if (!_subscriptions.TryGetValue(wireFilter, out var registered))
            {
                _subscribeRetries.TryRemove(wireFilter, out _);
                continue;
            }

            await TryApplyAsync(registered, ct).ConfigureAwait(false);
        }
    }

    private async Task TryApplyAsync(RegisteredSubscription registered, CancellationToken ct)
    {
        try
        {
            await ApplySubscriptionAsync(registered.WireFilter, registered.Subscription.Reliability, ct).ConfigureAwait(false);
            _subscribeRetries.TryRemove(registered.WireFilter, out _);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ScheduleRetry(registered.WireFilter, ex);
        }
    }

    private void ScheduleRetry(string wireFilter, Exception failure)
    {
        var retry = _subscribeRetries.AddOrUpdate(
            wireFilter,
            _ => new SubscribeRetry(1, DeadlineAfter(SubscribeRetryDelay(1))),
            (_, previous) => new SubscribeRetry(previous.Failures + 1, DeadlineAfter(SubscribeRetryDelay(previous.Failures + 1))));

        _logger.LogWarning("[Mqtt:{ClientId}] failed to subscribe {Filter} (attempt {Attempt}): {Reason} Retrying in {Delay}.",
            _clientId, wireFilter, retry.Failures, failure.Message, SubscribeRetryDelay(retry.Failures));
        _logger.LogDebug(failure, "[Mqtt:{ClientId}] subscribe failure detail for {Filter}.", _clientId, wireFilter);
    }

    private long DeadlineAfter(TimeSpan delay) =>
        _time.GetTimestamp() + (long)(delay.Ticks * ((double)_time.TimestampFrequency / TimeSpan.TicksPerSecond));

    internal static TimeSpan SubscribeRetryDelay(int failures)
    {
        var doubled = FirstSubscribeRetryDelay.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 16));
        return TimeSpan.FromSeconds(Math.Min(doubled, MaxSubscribeRetryDelay.TotalSeconds));
    }

    private async Task IdleAsync(CancellationToken ct)
    {
        using var idle = new CancellationTokenSource(IdleDelay(), _time);
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
        await _reconnectSignal.WaitAsync(wake.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
    }

    private TimeSpan IdleDelay()
    {
        if (_subscribeRetries.IsEmpty)
        {
            return BaseReconnectDelay;
        }

        var due = _subscribeRetries.Values.Min(r => r.DueAt);
        var now = _time.GetTimestamp();
        var untilDue = due > now ? _time.GetElapsedTime(now, due) : TimeSpan.Zero;
        return untilDue < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50)
            : untilDue > BaseReconnectDelay ? BaseReconnectDelay
            : untilDue;
    }

    private async Task ApplySubscriptionAsync(string wireFilter, MqttReliability reliability, CancellationToken ct)
    {
        var subscribe = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(wireFilter, ToMqttQos(reliability))
            .Build();
        var result = await _client.SubscribeAsync(subscribe, ct).ConfigureAwait(false);

        var refused = result?.Items.FirstOrDefault(item => item.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2);
        if (refused is not null)
        {
            throw new InvalidOperationException(
                $"The broker refused the subscription '{wireFilter}' ({refused.ResultCode}); no message on it will be delivered.");
        }
    }

    private async Task OnApplicationMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        string payload;
        try
        {
            payload = args.ApplicationMessage.ConvertPayloadToString() ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Mqtt:{ClientId}] failed to decode payload on {Topic}; dropping message.", _clientId, topic);
            return;
        }

        var inbound = new MqttInboundMessage(topic, payload) { Retain = args.ApplicationMessage.Retain };

        if (topic is null)
        {
            return;
        }

        if (_speaksForTopic && _leaderGatedAvailability && _options.Will is { } will && topic == will.Topic && payload == will.Payload)
        {
            Interlocked.Increment(ref _reassertsStarted);
            _ = Task.Run(async () =>
            {
                try { await ReassertOnlineAsync().ConfigureAwait(false); }
                finally { Interlocked.Increment(ref _reassertsFinished); }
            }, CancellationToken.None);
        }

        foreach (var registered in Volatile.Read(ref _subscriptionSnapshot))
        {
            if (!MqttTopicHelpers.TopicMatches(registered.FilterLevels, topic.AsSpan()))
            {
                continue;
            }

            try
            {
                await registered.Subscription.Handler(inbound, _lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Mqtt:{ClientId}] handler for filter {Filter} threw on topic {Topic}.",
                    _clientId, registered.Subscription.TopicFilter, topic);
            }
        }
    }

    private MqttClientOptions BuildClientOptions(MqttConnectionOptions options, bool withWill)
    {
        var (host, port) = MqttTopicHelpers.ResolveBroker(options);

        var builder = new MqttClientOptionsBuilder()
            .WithClientId(_clientId)
            .WithTcpServer(host, port)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithTimeout(TimeSpan.FromSeconds(15));

        if (_brokerStream is not null)
        {
            builder.WithStreamProvider(_brokerStream);
        }

        if (_useMqtt5)
        {
            builder.WithProtocolVersion(MqttProtocolVersion.V500);
        }

        if (!string.IsNullOrEmpty(options.Username))
        {
            builder.WithCredentials(options.Username, options.Password ?? string.Empty);
        }

        if (options.UseTls)
        {
            builder.WithTlsOptions(o =>
            {
                o.UseTls();
                if (!string.IsNullOrWhiteSpace(options.CaFilePath))
                {
                    var caCert = X509CertificateLoader.LoadCertificateFromFile(options.CaFilePath);
                    o.WithCertificateValidationHandler(ctx => ValidatesAgainstCa(ctx.Certificate, ctx.Chain, ctx.SslPolicyErrors, caCert));
                }
                else
                {
                    o.WithCertificateValidationHandler(ctx =>
                    {
                        if (ctx.Certificate is null || ctx.Certificate is X509Certificate2)
                        {
                            return _hostTlsTrust.IsTrusted(ctx.Certificate as X509Certificate2, ctx.Chain, ctx.SslPolicyErrors);
                        }

                        using var copy = X509CertificateLoader.LoadCertificate(ctx.Certificate.GetRawCertData());
                        return _hostTlsTrust.IsTrusted(copy, ctx.Chain, ctx.SslPolicyErrors);
                    });
                }
            });
        }

        if (options.Will is { } will && withWill)
        {
            builder
                .WithWillTopic(will.Topic)
                .WithWillPayload(will.Payload)
                .WithWillQualityOfServiceLevel(ToMqttQos(will.Reliability))
                .WithWillRetain(will.Retain);
        }

        return builder.Build();
    }

    private static MqttQualityOfServiceLevel ToMqttQos(MqttReliability reliability) => reliability switch
    {
        MqttReliability.AtMostOnce => MqttQualityOfServiceLevel.AtMostOnce,
        MqttReliability.AtLeastOnce => MqttQualityOfServiceLevel.AtLeastOnce,
        MqttReliability.ExactlyOnce => MqttQualityOfServiceLevel.ExactlyOnce,
        _ => MqttQualityOfServiceLevel.AtMostOnce,
    };

    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    internal static bool ValidatesAgainstCa(X509Certificate? certificate, X509Chain? presented, SslPolicyErrors errors, X509Certificate2 caCert)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        using var chain = new X509Chain
        {
            ChainPolicy =
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck,
            },
        };
        chain.ChainPolicy.CustomTrustStore.Add(caCert);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        if (presented is not null)
        {
            chain.ChainPolicy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);
            foreach (var element in presented.ChainElements.Cast<X509ChainElement>().Skip(1))
            {
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        if (certificate is X509Certificate2 serverCert)
        {
            return chain.Build(serverCert);
        }

        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return chain.Build(copy);
    }

    private readonly record struct RegisteredSubscription(MqttSubscription Subscription, string WireFilter, string[] FilterLevels);

    private readonly record struct SubscribeRetry(int Failures, long DueAt);
}
