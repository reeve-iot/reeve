namespace Reeve.Application.Devices.ModelFindings;

public enum ModelScanKind { JobTableRow, Other }

public static class AutomaticResume
{
    public static bool ShouldResume(bool markerSet, ModelScanKind scan, int blockingErrorsBeforeScan, int blockingErrorsAfterScan) =>
        markerSet && scan == ModelScanKind.JobTableRow && blockingErrorsBeforeScan > 0 && blockingErrorsAfterScan == 0;
}
