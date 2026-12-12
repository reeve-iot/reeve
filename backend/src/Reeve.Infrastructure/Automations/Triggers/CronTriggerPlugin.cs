using Cronos;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class CronTriggerPlugin(
    IReadOnlyDictionary<string, string> config,
    HomeConfigProvider homeConfig,
    ILogger<CronTriggerPlugin> logger,
    TimeProvider? timeProvider = null) : ITriggerPlugin
{
    internal static readonly TimeSpan MaxWaitSlice = TimeSpan.FromDays(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private TriggerContext? _context;
    private CronExpression? _expression;
    private CancellationTokenSource? _cts;
    private Task? _timerTask;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        var cron = config.GetValueOrDefault("cronExpression") ?? throw new ArgumentException("Cron expression is required.");
        _expression = CronExpression.Parse(cron);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _timerTask = RunTimerAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts != null)
        {
            await _cts.CancelAsync();
        }

        if (_timerTask != null)
        {
            try
            {
                await _timerTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    internal static DateTimeOffset? ComputeNextOccurrence(CronExpression expression, DateTimeOffset fromUtc, TimeZoneInfo zone)
    {
        var next = expression.GetNextOccurrence(fromUtc, zone, inclusive: false);
        return next?.ToUniversalTime();
    }

    private async Task RunTimerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await homeConfig.Installed.WaitAsync(cancellationToken);

            var timeZone = ResolveTimeZone();
            if (_expression is null) break;
            var next = ComputeNextOccurrence(_expression, _time.GetUtcNow(), timeZone);

            if (next == null) break;

            for (var delay = next.Value - _time.GetUtcNow(); delay > TimeSpan.Zero; delay = next.Value - _time.GetUtcNow())
            {
                await Task.Delay(delay < MaxWaitSlice ? delay : MaxWaitSlice, _time, cancellationToken);
            }

            if (!cancellationToken.IsCancellationRequested && _context != null)
            {
                await FireAndPauseAsync(_context, cancellationToken);
            }
        }
    }

    private async Task FireAndPauseAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        try
        {
            await context.FireAsync(null, null, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Cron trigger fire failed; the schedule carries on to its next occurrence.");
        }

        await Task.Delay(TimeSpan.FromSeconds(1.1), _time, cancellationToken);
    }

    internal TimeZoneInfo ResolveTimeZone()
    {
        var timeZoneId = homeConfig.Current?.TimeZoneId;

        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning(ex, "Cron trigger could not resolve time zone '{TimeZoneId}'; defaulting to UTC.", timeZoneId);
            return TimeZoneInfo.Utc;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts != null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }
    }
}

public sealed class CronTriggerPluginFactory(
    HomeConfigProvider homeConfig,
    ILogger<CronTriggerPlugin> logger) : ITriggerPluginFactory
{
    public string TriggerTypeId => "Cron";
    public string DisplayName => "Schedule Trigger";
    public string Description => "Triggers based on a cron schedule.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("cronExpression", "Cron Expression", PluginConfigFieldType.Text, true, false, null, "Standard cron expression (e.g. '0 12 * * *' for noon daily).")
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new CronTriggerPlugin(config, homeConfig, logger);
}
