using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Application.Tests.Devices.ModelFindings;

public sealed class AutomaticResumeTests
{
    [Fact]
    public void An_untouched_automation_resumes_when_a_job_table_scan_clears_its_last_error()
    {
        AutomaticResume.ShouldResume(markerSet: true, ModelScanKind.JobTableRow, blockingErrorsBeforeScan: 1, blockingErrorsAfterScan: 0).Should().BeTrue();
    }

    [Fact]
    public void Without_the_marker_it_does_not_resume()
    {
        AutomaticResume.ShouldResume(markerSet: false, ModelScanKind.JobTableRow, 1, 0).Should().BeFalse();
    }

    [Fact]
    public void An_object_scan_never_resumes()
    {
        AutomaticResume.ShouldResume(markerSet: true, ModelScanKind.Other, 1, 0).Should().BeFalse();
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 3)]
    public void A_remaining_blocking_error_prevents_it(int before, int after)
    {
        AutomaticResume.ShouldResume(markerSet: true, ModelScanKind.JobTableRow, before, after).Should().BeFalse();
    }

    [Fact]
    public void A_scan_that_cleared_nothing_does_not_resume_an_automation_left_marked_by_a_lost_release()
    {
        AutomaticResume.ShouldResume(markerSet: true, ModelScanKind.JobTableRow, blockingErrorsBeforeScan: 0, blockingErrorsAfterScan: 0).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, ModelScanKind.Other, 2, 2)]
    [InlineData(false, ModelScanKind.JobTableRow, 2, 2)]
    [InlineData(true, ModelScanKind.Other, 2, 2)]
    [InlineData(false, ModelScanKind.Other, 1, 0)]
    public void Failing_several_conditions_never_resumes(bool markerSet, ModelScanKind kind, int before, int after)
    {
        AutomaticResume.ShouldResume(markerSet, kind, before, after).Should().BeFalse();
    }
}
