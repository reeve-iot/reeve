using System.Diagnostics.CodeAnalysis;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class BackgroundLocationReporter : ILocationReportStatus
{
    private const int MaxPendingReports = 100;

    private const int MaxSendAttempts = 5;

    public static readonly TimeSpan RefusalHoldOff = TimeSpan.FromMinutes(15);

    private readonly IReeveApiClient apiClient;
    private readonly ISessionManager sessionManager;
    private readonly IInstallationIdProvider installationIdProvider;
    private readonly IDeviceNameProvider deviceNameProvider;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim syncLock = new(1, 1);
    private readonly object queueGate = new();
    private readonly List<PendingReport> pendingReports = [];
    private long queueGeneration;
    private string? queuedForBaseUrl;
    private string? refusal;
    private DateTimeOffset refusedAtUtc;
    private bool refusalChangeUnannounced;

    public BackgroundLocationReporter(
        IReeveApiClient apiClient,
        ISessionManager sessionManager,
        IInstallationIdProvider installationIdProvider,
        IDeviceNameProvider deviceNameProvider,
        TimeProvider? timeProvider = null)
    {
        this.apiClient = apiClient;
        this.sessionManager = sessionManager;
        this.installationIdProvider = installationIdProvider;
        this.deviceNameProvider = deviceNameProvider;
        time = timeProvider ?? TimeProvider.System;
    }

    public int PendingReportCount
    {
        get
        {
            lock (queueGate)
            {
                return pendingReports.Count;
            }
        }
    }

    public event Action? RefusalChanged;

    public string? Refusal
    {
        get
        {
            lock (queueGate)
            {
                return refusal;
            }
        }
    }

    public void ClearPending()
    {
        lock (queueGate)
        {
            ClearPendingLocked();
        }

        AnnounceRefusalChange();
    }

    public async Task ReportAsync(LocationInfo location, int sessionEpoch, CancellationToken cancellationToken = default)
    {
        var installationId = await installationIdProvider.GetAsync(cancellationToken);

        var request = new UpdateUserLocationRequest(
            location.Latitude,
            location.Longitude,
            location.Altitude,
            location.Accuracy,
            location.Speed,
            location.Heading,
            time.GetUtcNow(),
            DeviceKind.Phone,
            installationId,
            DeviceNameFallback.Apply(deviceNameProvider.DeviceName));

        await syncLock.WaitAsync(cancellationToken);
        try
        {
            Enqueue(new PendingReport(request, sessionEpoch));
            await FlushPendingInternalAsync(cancellationToken);
        }
        finally
        {
            syncLock.Release();
            AnnounceRefusalChange();
        }
    }

    public async Task FlushPendingAsync(CancellationToken cancellationToken = default)
    {
        await syncLock.WaitAsync(cancellationToken);
        try
        {
            await FlushPendingInternalAsync(cancellationToken);
        }
        finally
        {
            syncLock.Release();
            AnnounceRefusalChange();
        }
    }

    private void Enqueue(PendingReport report)
    {
        lock (queueGate)
        {
            DropIfServerChangedLocked();
            if (report.SessionEpoch != sessionManager.SessionEpoch)
            {
                return;
            }

            if (refusal is not null && time.GetUtcNow() < refusedAtUtc + RefusalHoldOff)
            {
                return;
            }

            pendingReports.Add(report);
            if (pendingReports.Count > MaxPendingReports)
            {
                pendingReports.RemoveRange(0, pendingReports.Count - MaxPendingReports);
            }
        }
    }

    private async Task FlushPendingInternalAsync(CancellationToken cancellationToken)
    {
        if (!sessionManager.IsAuthenticated)
        {
            return;
        }

        while (true)
        {
            if (!TryTakeNewest(out var newest, out var generation))
            {
                return;
            }

            try
            {
                await apiClient.UpdateMyLocationAsync(newest.Request with { SentAtUtc = time.GetUtcNow() }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ApiException ex) when (ex.StatusCode == 409 && ex.ErrorCode == LocationErrorCodes.ReporterLimitReached)
            {
                RecordRefusal(ex.Message, generation);
                return;
            }
            catch
            {
                if (!RecordFailure(newest, generation))
                {
                    throw;
                }

                continue;
            }

            CompleteReport(newest, generation);
        }
    }

    private bool TryTakeNewest([NotNullWhen(true)] out PendingReport? newest, out long generation)
    {
        lock (queueGate)
        {
            DropIfServerChangedLocked();
            DropOtherSessionReportsLocked();
            if (pendingReports.Count == 0)
            {
                newest = null;
                generation = 0;
                return false;
            }

            newest = pendingReports[^1];
            generation = queueGeneration;
            return true;
        }
    }

    private void CompleteReport(PendingReport newest, long generation)
    {
        lock (queueGate)
        {
            if (generation == queueGeneration)
            {
                pendingReports.Remove(newest);
                SetRefusalLocked(null);
            }
        }
    }

    private void RecordRefusal(string reason, long generation)
    {
        lock (queueGate)
        {
            if (generation != queueGeneration)
            {
                return;
            }

            pendingReports.Clear();
            SetRefusalLocked($"Your server refused this phone's location: {reason}");
            refusedAtUtc = time.GetUtcNow();
        }
    }

    private bool RecordFailure(PendingReport report, long generation)
    {
        lock (queueGate)
        {
            if (generation != queueGeneration)
            {
                return true;
            }

            report.FailedSends++;
            if (report.FailedSends < MaxSendAttempts)
            {
                return false;
            }

            pendingReports.Remove(report);
            return true;
        }
    }

    private void DropIfServerChangedLocked()
    {
        var baseUrl = sessionManager.BaseUrl;
        if (string.Equals(queuedForBaseUrl, baseUrl, StringComparison.Ordinal))
        {
            return;
        }

        ClearPendingLocked();
        queuedForBaseUrl = baseUrl;
    }

    private void DropOtherSessionReportsLocked()
    {
        var sessionEpoch = sessionManager.SessionEpoch;
        pendingReports.RemoveAll(report => report.SessionEpoch != sessionEpoch);
    }

    private void ClearPendingLocked()
    {
        pendingReports.Clear();
        SetRefusalLocked(null);
        queueGeneration++;
    }

    private void SetRefusalLocked(string? value)
    {
        if (string.Equals(refusal, value, StringComparison.Ordinal))
        {
            return;
        }

        refusal = value;
        refusalChangeUnannounced = true;
    }

    private void AnnounceRefusalChange()
    {
        lock (queueGate)
        {
            if (!refusalChangeUnannounced)
            {
                return;
            }

            refusalChangeUnannounced = false;
        }

        RefusalChanged?.Invoke();
    }

    private sealed class PendingReport(UpdateUserLocationRequest request, int sessionEpoch)
    {
        public UpdateUserLocationRequest Request { get; } = request;

        public int SessionEpoch { get; } = sessionEpoch;

        public int FailedSends { get; set; }
    }
}
