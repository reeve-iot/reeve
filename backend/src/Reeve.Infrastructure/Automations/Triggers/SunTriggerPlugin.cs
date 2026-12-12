using System.Globalization;
using Reeve.PluginAbstractions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Household.Reconciling;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class SunTriggerPlugin(
    IReadOnlyDictionary<string, string> config,
    HomeConfigProvider homeConfig,
    ILogger<SunTriggerPlugin> logger) : ITriggerPlugin
{
    private const string SunriseEvent = "Sunrise";

    private TriggerContext? _context;
    private SkipReason? _skipped;
    private CancellationTokenSource? _cts;
    private Task? _timerTask;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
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

    private async Task RunTimerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await homeConfig.Installed.WaitAsync(cancellationToken);
            var homeChanged = homeConfig.Changed;
            var coordinates = ResolveActiveCoordinates();
            if (coordinates is null)
            {
                await homeChanged.WaitAsync(cancellationToken);
                continue;
            }

            var (latitude, longitude) = coordinates.Value;

            var eventType = ResolveEventType();
            var offsetMinutes = OffsetMinutesOf(config);

            var now = DateTimeOffset.UtcNow;
            var nextFiring = CalculateNextFiring(now, latitude, longitude, eventType, offsetMinutes);

            if (nextFiring == DateTimeOffset.MaxValue || nextFiring == DateTimeOffset.MinValue)
            {
                logger.LogWarning("Sun event {EventType} does not occur within the next two days at this location. Retrying in 12 hours.", eventType);
                await WaitUnlessHomeChangesAsync(TimeSpan.FromHours(12), homeChanged, cancellationToken);
                continue;
            }

            var delay = nextFiring - now;
            if (delay > TimeSpan.Zero)
            {
                LogNextSunTriggerScheduled(logger, eventType, nextFiring);
                if (await WaitUnlessHomeChangesAsync(delay, homeChanged, cancellationToken))
                {
                    continue;
                }
            }

            if (!cancellationToken.IsCancellationRequested && _context != null)
            {
                await _context.FireAsync(null, null, cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
            }
        }
    }

    private string ResolveEventType()
    {
        var eventType = config.GetValueOrDefault("event") ?? SunriseEvent;
        if (!eventType.Equals(SunriseEvent, StringComparison.OrdinalIgnoreCase) &&
            !eventType.Equals("Sunset", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Invalid sun event type '{EventType}'. Expected 'Sunrise' or 'Sunset'. Falling back to 'Sunrise'.", eventType);
            eventType = SunriseEvent;
        }

        return eventType;
    }

    private static async Task<bool> WaitUnlessHomeChangesAsync(TimeSpan delay, Task homeChanged, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var elapsed = Task.Delay(delay, wait.Token);
        var first = await Task.WhenAny(elapsed, homeChanged).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return first == homeChanged;
    }

    internal static int OffsetMinutesOf(IReadOnlyDictionary<string, string> config) =>
        int.TryParse(config.GetValueOrDefault("offsetMinutes"), NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite
            | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var offset) ? offset : 0;

    internal (double Latitude, double Longitude)? ResolveActiveCoordinates()
    {
        if (homeConfig.Current is not { } home)
        {
            NoteSkipped(SkipReason.NoHome);
            return null;
        }

        if (home.Latitude is not { } latitude || home.Longitude is not { } longitude)
        {
            NoteSkipped(SkipReason.NoLocation);
            return null;
        }

        if (_skipped is not null)
        {
            logger.LogInformation("Sun trigger resumed: the home has a location.");
            _skipped = null;
        }

        return (latitude, longitude);
    }

    private void NoteSkipped(SkipReason reason)
    {
        if (_skipped == reason)
        {
            return;
        }

        _skipped = reason;
        if (reason == SkipReason.NoHome)
        {
            logger.LogWarning("Sun trigger skipped: no home settings are installed yet, so sun times cannot be computed. It waits for them.");
        }
        else
        {
            logger.LogWarning(
                "Sun trigger skipped: the home has no location. Set it in the home settings, or in the deployment when the home is managed; the trigger waits for it.");
        }
    }

    private enum SkipReason
    {
        NoHome,
        NoLocation,
    }

    internal static DateTimeOffset CalculateNextFiring(DateTimeOffset now, double latitude, double longitude, string eventType, int offsetMinutes)
    {
        bool isSunrise = eventType.Equals(SunriseEvent, StringComparison.OrdinalIgnoreCase);
        bool isSunset = eventType.Equals("Sunset", StringComparison.OrdinalIgnoreCase);

        if (!isSunrise && !isSunset)
        {
            return DateTimeOffset.MaxValue;
        }

        var earliest = now.AddSeconds(1);
        var eventsAround = new DateTimeOffset(now.AddMinutes(-offsetMinutes).UtcDateTime.Date, TimeSpan.Zero);
        var next = DateTimeOffset.MaxValue;
        for (var day = -1; day <= 2; day++)
        {
            var noonOfDate = eventsAround.AddDays(day).AddHours(12);
            var (sunrise, sunset) = SunCalculator.Calculate(noonOfDate, latitude, longitude);
            var sunEvent = isSunrise ? sunrise : sunset;
            if (sunEvent == DateTimeOffset.MaxValue || sunEvent == DateTimeOffset.MinValue)
            {
                continue;
            }

            var firing = sunEvent.AddMinutes(offsetMinutes);
            if (firing > earliest && firing < next)
            {
                next = firing;
            }
        }

        return next;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts != null)
        {
            await _cts.CancelAsync();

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

            _cts.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Next sun trigger ({EventType}) scheduled for {NextFiring}.")]
    private static partial void LogNextSunTriggerScheduled(ILogger logger, string eventType, DateTimeOffset nextFiring);
}

public sealed class SunTriggerPluginFactory(
    HomeConfigProvider homeConfig,
    ILogger<SunTriggerPlugin> logger) : ITriggerPluginFactory
{
    public const string TypeId = "Sun";

    public string TriggerTypeId => TypeId;
    public string DisplayName => "Sun Trigger";
    public string Description => "Triggers on sunrise or sunset.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("event", "Event", PluginConfigFieldType.Text, true, false, "Sunrise", "Whether to trigger on sunrise or sunset (Sunrise/Sunset)."),
        new PluginConfigField("offsetMinutes", "Offset (minutes)", PluginConfigFieldType.Integer, false, false, "0", "Positive or negative offset in minutes.")
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new SunTriggerPlugin(config, homeConfig, logger);
}
