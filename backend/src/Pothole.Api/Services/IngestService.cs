using Microsoft.Extensions.Options;
using Pothole.Api.Contracts;
using Pothole.Api.Domain;

namespace Pothole.Api.Services;

public sealed record IngestResult(Guid PotholeId, Guid DetectionId, bool PotholeCreated, bool Duplicate, PotholeStatus Status);

public sealed class DetectionValidationException(IDictionary<string, string[]> errors) : Exception("Invalid detection.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

/// <summary>
/// Turns raw detections into unique potholes. Detections within <see cref="IngestOptions.MergeRadiusMeters"/>
/// of an existing (non-repaired) pothole are merged into it; otherwise a new pothole is created.
/// </summary>
public sealed class IngestService(
    IPotholeRepository repository,
    IOptions<IngestOptions> options,
    TimeProvider clock,
    ILogger<IngestService> logger)
{
    private readonly IngestOptions _opt = options.Value;

    public void Validate(DetectionMetadata m)
    {
        var errors = new Dictionary<string, string[]>();
        void Err(string field, string msg) => errors[field] = [msg];
        var now = clock.GetUtcNow();

        if (m.ClientDetectionId == Guid.Empty) Err(nameof(m.ClientDetectionId), "Required.");
        if (!GeoMath.IsValidCoordinate(m.Latitude, m.Longitude)) Err(nameof(m.Latitude), "Invalid or missing GPS coordinates.");
        if (m.Confidence is < 0 or > 1 || double.IsNaN(m.Confidence)) Err(nameof(m.Confidence), "Must be between 0 and 1.");
        if (!Enum.IsDefined(m.Severity)) Err(nameof(m.Severity), "Must be Low, Medium or High.");
        if (m.GpsAccuracyMeters is { } acc && (acc < 0 || acc > _opt.MaxGpsAccuracyMeters))
            Err(nameof(m.GpsAccuracyMeters), $"GPS accuracy must be at most {_opt.MaxGpsAccuracyMeters} m.");
        if (m.HeadingDegrees is < 0 or >= 360) Err(nameof(m.HeadingDegrees), "Must be in [0, 360).");
        if (m.SpeedKmh is < 0 or > 300) Err(nameof(m.SpeedKmh), "Must be in [0, 300].");
        if (m.BboxAreaRatio is < 0 or > 1) Err(nameof(m.BboxAreaRatio), "Must be between 0 and 1.");
        if (m.CapturedAt > now.AddMinutes(_opt.MaxClockSkewMinutes)) Err(nameof(m.CapturedAt), "Is in the future.");
        if (m.CapturedAt < now.AddDays(-_opt.MaxDetectionAgeDays)) Err(nameof(m.CapturedAt), "Is too old.");

        if (errors.Count > 0) throw new DetectionValidationException(errors);
    }

    public async Task<IngestResult> IngestAsync(Guid deviceId, DetectionMetadata m, string? imageKey, CancellationToken ct)
    {
        Validate(m);
        var now = clock.GetUtcNow();

        var result = await repository.ExecuteInTransactionAsync(async token =>
        {
            // Idempotency: edge devices retry uploads after network failures.
            var existing = await repository.FindDetectionAsync(deviceId, m.ClientDetectionId, token);
            if (existing is not null)
                return new IngestResult(existing.PotholeId, existing.Id, false, true, PotholeStatus.Reported);

            await repository.AcquireAreaLockAsync(m.Latitude, m.Longitude, _opt.MergeRadiusMeters, token);
            var pothole = await repository.FindMergeCandidateAsync(m.Latitude, m.Longitude, _opt.MergeRadiusMeters, token);

            var created = pothole is null;
            if (pothole is null)
            {
                pothole = new PotholeRecord
                {
                    Id = Guid.NewGuid(),
                    Location = GeoMath.ToPoint(m.Latitude, m.Longitude),
                    Severity = m.Severity,
                    Status = PotholeStatus.Reported,
                    DetectionCount = 1,
                    MaxConfidence = m.Confidence,
                    FirstDetectedAt = m.CapturedAt,
                    LastDetectedAt = m.CapturedAt,
                    BestImageKey = imageKey,
                };
                repository.AddPothole(pothole);
            }
            else
            {
                Merge(pothole, m, imageKey);
            }

            var detection = new Detection
            {
                Id = Guid.NewGuid(),
                PotholeId = pothole.Id,
                DeviceId = deviceId,
                ClientDetectionId = m.ClientDetectionId,
                Location = GeoMath.ToPoint(m.Latitude, m.Longitude),
                GpsAccuracyMeters = m.GpsAccuracyMeters,
                HeadingDegrees = m.HeadingDegrees,
                SpeedKmh = m.SpeedKmh,
                Confidence = m.Confidence,
                Severity = m.Severity,
                BboxAreaRatio = m.BboxAreaRatio,
                ModelVersion = m.ModelVersion,
                ImageKey = imageKey,
                CapturedAt = m.CapturedAt,
                ReceivedAt = now,
            };
            repository.AddDetection(detection);

            await repository.SaveChangesAsync(token);
            await repository.MarkDeviceSeenAsync(deviceId, now, token);
            return new IngestResult(pothole.Id, detection.Id, created, false, pothole.Status);
        }, ct);

        if (!result.Duplicate)
            logger.LogInformation(
                "Detection {DetectionId} from device {DeviceId} {Action} pothole {PotholeId} (status {Status})",
                result.DetectionId, deviceId, result.PotholeCreated ? "created" : "merged into",
                result.PotholeId, result.Status);

        return result;
    }

    internal void Merge(PotholeRecord pothole, DetectionMetadata m, string? imageKey)
    {
        // Refine the position with a running mean so GPS noise from many passes averages out.
        // Weight is capped so a long-lived pothole can still be corrected by new readings.
        var weight = Math.Min(pothole.DetectionCount, 20);
        var lat = (pothole.Latitude * weight + m.Latitude) / (weight + 1);
        var lon = (pothole.Longitude * weight + m.Longitude) / (weight + 1);
        pothole.Location = GeoMath.ToPoint(lat, lon);

        pothole.DetectionCount++;
        if (m.Severity > pothole.Severity) pothole.Severity = m.Severity;
        if (m.CapturedAt > pothole.LastDetectedAt) pothole.LastDetectedAt = m.CapturedAt;
        if (m.CapturedAt < pothole.FirstDetectedAt) pothole.FirstDetectedAt = m.CapturedAt;

        if (imageKey is not null && (m.Confidence >= pothole.MaxConfidence || pothole.BestImageKey is null))
            pothole.BestImageKey = imageKey;
        pothole.MaxConfidence = Math.Max(pothole.MaxConfidence, m.Confidence);

        if (pothole.Status == PotholeStatus.Reported && pothole.DetectionCount >= _opt.ConfirmationThreshold)
        {
            pothole.Status = PotholeStatus.Confirmed;
            pothole.StatusChangedAt = clock.GetUtcNow();
            // Id left empty on purpose: EF treats an entity found through a navigation with a
            // pre-set Guid key as existing (UPDATE) rather than new (INSERT).
            pothole.StatusHistory.Add(new StatusChange
            {
                PotholeId = pothole.Id,
                FromStatus = PotholeStatus.Reported,
                ToStatus = PotholeStatus.Confirmed,
                ChangedBy = "system",
                Note = $"Auto-confirmed after {pothole.DetectionCount} detections.",
                ChangedAt = clock.GetUtcNow(),
            });
        }
    }
}
