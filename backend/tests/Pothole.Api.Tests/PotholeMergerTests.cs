using Pothole.Api.Domain;
using Pothole.Api.Services;

namespace Pothole.Api.Tests;

public class PotholeMergerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);
    private const double OneMeterLat = 1 / 111_320.0;

    private static PotholeRecord P(int count, PotholeStatus status = PotholeStatus.Reported, double latOffsetM = 0,
        Severity sev = Severity.Low, double conf = 0.7, string? image = null, int firstSeenHour = 0) => new()
    {
        Id = Guid.NewGuid(),
        Location = GeoMath.ToPoint(49.9 + latOffsetM * OneMeterLat, -97.1),
        DetectionCount = count,
        Status = status,
        Severity = sev,
        MaxConfidence = conf,
        BestImageKey = image,
        FirstDetectedAt = T0.AddHours(firstSeenHour),
        LastDetectedAt = T0.AddHours(firstSeenHour + 1),
    };

    [Fact]
    public void Survivor_is_record_with_more_detections()
    {
        var a = P(1);
        var b = P(4);
        Assert.Same(b, PotholeMerger.ChooseSurvivor(a, b).Survivor);
        Assert.Same(b, PotholeMerger.ChooseSurvivor(b, a).Survivor);
    }

    [Fact]
    public void On_tie_record_with_work_order_survives()
    {
        var reported = P(2);
        var scheduled = P(2, PotholeStatus.RepairScheduled);
        Assert.Same(scheduled, PotholeMerger.ChooseSurvivor(reported, scheduled).Survivor);
    }

    [Fact]
    public void Absorb_combines_counts_position_severity_and_time_range()
    {
        var survivor = P(3, latOffsetM: 0, sev: Severity.Medium, firstSeenHour: 5);
        var loser = P(1, latOffsetM: 8, sev: Severity.High, firstSeenHour: 1);

        PotholeMerger.Absorb(survivor, loser, confirmationThreshold: 10, T0);

        Assert.Equal(4, survivor.DetectionCount);
        Assert.Equal(Severity.High, survivor.Severity);
        Assert.Equal(T0.AddHours(1), survivor.FirstDetectedAt);
        Assert.Equal(T0.AddHours(6), survivor.LastDetectedAt);
        // Weighted 3:1 toward the survivor -> 2 m from it.
        Assert.InRange(GeoMath.HaversineMeters(survivor.Latitude, survivor.Longitude, 49.9 + 2 * OneMeterLat, -97.1), 0, 0.05);
    }

    [Fact]
    public void Loser_becomes_tombstone_with_audit_trail()
    {
        var survivor = P(2);
        var loser = P(1);

        var changes = PotholeMerger.Absorb(survivor, loser, 10, T0);

        Assert.Equal(PotholeStatus.Merged, loser.Status);
        Assert.Equal(survivor.Id, loser.MergedIntoId);
        Assert.Contains(changes, c => c.PotholeId == loser.Id && c.ToStatus == PotholeStatus.Merged);
        Assert.Contains(changes, c => c.PotholeId == survivor.Id);
        Assert.All(changes, c => Assert.Equal("system:consolidation", c.ChangedBy));
    }

    [Fact]
    public void Survivor_takes_further_workflow_status_and_note()
    {
        var survivor = P(5, PotholeStatus.Confirmed);
        var loser = P(1, PotholeStatus.RepairScheduled);
        loser.StatusNote = "WO-778";

        PotholeMerger.Absorb(survivor, loser, 3, T0);

        Assert.Equal(PotholeStatus.RepairScheduled, survivor.Status);
        Assert.Equal("WO-778", survivor.StatusNote);
    }

    [Fact]
    public void Merge_reaching_threshold_auto_confirms()
    {
        var survivor = P(2);
        var loser = P(1);
        var changes = PotholeMerger.Absorb(survivor, loser, confirmationThreshold: 3, T0);

        Assert.Equal(PotholeStatus.Confirmed, survivor.Status);
        Assert.Contains(changes, c => c.PotholeId == survivor.Id && c.ToStatus == PotholeStatus.Confirmed);
    }

    [Fact]
    public void Best_image_comes_from_higher_confidence_record()
    {
        var survivor = P(3, conf: 0.6, image: "s.jpg");
        var loser = P(1, conf: 0.95, image: "l.jpg");
        PotholeMerger.Absorb(survivor, loser, 10, T0);
        Assert.Equal("l.jpg", survivor.BestImageKey);
        Assert.Equal(0.95, survivor.MaxConfidence);
    }

    [Theory]
    [InlineData(PotholeStatus.Repaired)]
    [InlineData(PotholeStatus.Dismissed)]
    [InlineData(PotholeStatus.Merged)]
    public void Closed_records_are_never_merged(PotholeStatus closed)
    {
        Assert.Throws<InvalidOperationException>(() => PotholeMerger.Absorb(P(2), P(1, closed), 3, T0));
        Assert.Throws<InvalidOperationException>(() => PotholeMerger.Absorb(P(2, closed), P(1), 3, T0));
    }
}
