using Pothole.Api.Domain;

namespace Pothole.Api.Services;

/// <summary>
/// Pure merge rules for combining two records of the same physical pothole. Kept free of
/// database code so the rules are unit-tested directly.
/// </summary>
public static class PotholeMerger
{
    /// <summary>Statuses eligible for consolidation. Repaired/Dismissed/Merged records are never touched.</summary>
    public static readonly PotholeStatus[] OpenStatuses =
        [PotholeStatus.Reported, PotholeStatus.Confirmed, PotholeStatus.RepairScheduled];

    public static bool IsOpen(PotholeStatus s) => Array.IndexOf(OpenStatuses, s) >= 0;

    /// <summary>How far along the repair workflow a status is; the merged record keeps the furthest.</summary>
    private static int WorkflowRank(PotholeStatus s) => s switch
    {
        PotholeStatus.Reported => 0,
        PotholeStatus.Confirmed => 1,
        PotholeStatus.RepairScheduled => 2,
        _ => -1,
    };

    /// <summary>
    /// The survivor is the better-established record: most detections, then furthest along the
    /// workflow (so a scheduled work order keeps its pothole id), then the oldest.
    /// </summary>
    public static (PotholeRecord Survivor, PotholeRecord Loser) ChooseSurvivor(PotholeRecord a, PotholeRecord b)
    {
        var cmp = a.DetectionCount.CompareTo(b.DetectionCount);
        if (cmp == 0) cmp = WorkflowRank(a.Status).CompareTo(WorkflowRank(b.Status));
        if (cmp == 0) cmp = b.FirstDetectedAt.CompareTo(a.FirstDetectedAt);
        if (cmp == 0) cmp = b.Id.CompareTo(a.Id);
        return cmp >= 0 ? (a, b) : (b, a);
    }

    /// <summary>
    /// Folds <paramref name="loser"/> into <paramref name="survivor"/> and turns the loser into a
    /// tombstone. Returns the audit entries to persist. Does not move detections; the caller
    /// re-points them in the database.
    /// </summary>
    public static IReadOnlyList<StatusChange> Absorb(
        PotholeRecord survivor, PotholeRecord loser, int confirmationThreshold, DateTimeOffset now)
    {
        if (!IsOpen(survivor.Status) || !IsOpen(loser.Status))
            throw new InvalidOperationException("Only open potholes can be merged.");

        var changes = new List<StatusChange>();
        var total = survivor.DetectionCount + loser.DetectionCount;

        // Detection-weighted centroid: the record seen more often has the better position estimate.
        var lat = (survivor.Latitude * survivor.DetectionCount + loser.Latitude * loser.DetectionCount) / total;
        var lon = (survivor.Longitude * survivor.DetectionCount + loser.Longitude * loser.DetectionCount) / total;
        survivor.Location = GeoMath.ToPoint(lat, lon);

        survivor.DetectionCount = total;
        if (loser.Severity > survivor.Severity) survivor.Severity = loser.Severity;
        if (loser.FirstDetectedAt < survivor.FirstDetectedAt) survivor.FirstDetectedAt = loser.FirstDetectedAt;
        if (loser.LastDetectedAt > survivor.LastDetectedAt) survivor.LastDetectedAt = loser.LastDetectedAt;
        if (loser.BestImageKey is not null &&
            (loser.MaxConfidence > survivor.MaxConfidence || survivor.BestImageKey is null))
            survivor.BestImageKey = loser.BestImageKey;
        survivor.MaxConfidence = Math.Max(survivor.MaxConfidence, loser.MaxConfidence);

        var before = survivor.Status;
        if (WorkflowRank(loser.Status) > WorkflowRank(survivor.Status))
        {
            survivor.Status = loser.Status;
            survivor.StatusNote = loser.StatusNote;
        }
        if (survivor.Status == PotholeStatus.Reported && survivor.DetectionCount >= confirmationThreshold)
            survivor.Status = PotholeStatus.Confirmed;

        if (survivor.Status != before)
        {
            survivor.StatusChangedAt = now;
            changes.Add(Change(survivor.Id, before, survivor.Status, $"Status taken over in merge with {loser.Id}.", now));
        }
        else
        {
            changes.Add(Change(survivor.Id, before, before, $"Absorbed duplicate record {loser.Id}.", now));
        }

        changes.Add(Change(loser.Id, loser.Status, PotholeStatus.Merged, $"Duplicate of {survivor.Id}.", now));
        loser.Status = PotholeStatus.Merged;
        loser.MergedIntoId = survivor.Id;
        loser.StatusChangedAt = now;
        loser.StatusNote = $"Merged into {survivor.Id}";
        return changes;
    }

    private static StatusChange Change(Guid id, PotholeStatus from, PotholeStatus to, string note, DateTimeOffset now) => new()
    {
        PotholeId = id,
        FromStatus = from,
        ToStatus = to,
        Note = note,
        ChangedBy = "system:consolidation",
        ChangedAt = now,
    };
}
