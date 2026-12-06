using System.ComponentModel.DataAnnotations;
using NetTopologySuite.Geometries;

namespace Pothole.Api.Domain;

public enum Severity
{
    Low = 1,
    Medium = 2,
    High = 3,
}

public enum PotholeStatus
{
    Reported = 0,
    Confirmed = 1,
    RepairScheduled = 2,
    Repaired = 3,
    Dismissed = 4,

    /// <summary>Duplicate record absorbed into another pothole by the consolidation job.</summary>
    Merged = 5,
}

/// <summary>An in-vehicle edge unit (Jetson / Raspberry Pi) allowed to submit detections.</summary>
public class Device
{
    public Guid Id { get; set; }

    [MaxLength(120)]
    public required string Name { get; set; }

    [MaxLength(60)]
    public string? VehicleId { get; set; }

    /// <summary>Public, non-secret part of the API key, used for lookup.</summary>
    [MaxLength(16)]
    public required string ApiKeyPrefix { get; set; }

    /// <summary>SHA-256 hash of the full API key. The plaintext key is never stored.</summary>
    [MaxLength(64)]
    public required string ApiKeyHash { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
}

/// <summary>A unique physical pothole, aggregated from one or more detections.</summary>
public class PotholeRecord
{
    public Guid Id { get; set; }

    /// <summary>WGS84 point stored as PostGIS geography (X = longitude, Y = latitude).</summary>
    public required Point Location { get; set; }

    public Severity Severity { get; set; }
    public PotholeStatus Status { get; set; } = PotholeStatus.Reported;
    public int DetectionCount { get; set; }
    public double MaxConfidence { get; set; }
    public DateTimeOffset FirstDetectedAt { get; set; }
    public DateTimeOffset LastDetectedAt { get; set; }

    [MaxLength(300)]
    public string? BestImageKey { get; set; }

    public DateTimeOffset? StatusChangedAt { get; set; }

    [MaxLength(1000)]
    public string? StatusNote { get; set; }

    /// <summary>Set when this record was a duplicate and was merged into another pothole.</summary>
    public Guid? MergedIntoId { get; set; }

    /// <summary>Optimistic concurrency token (maps to PostgreSQL xmin).</summary>
    [Timestamp]
    public uint Version { get; set; }

    public List<Detection> Detections { get; set; } = [];
    public List<StatusChange> StatusHistory { get; set; } = [];

    public double Latitude => Location.Y;
    public double Longitude => Location.X;
}

/// <summary>A single raw observation from one device at one moment.</summary>
public class Detection
{
    public Guid Id { get; set; }
    public Guid PotholeId { get; set; }
    public PotholeRecord? Pothole { get; set; }
    public Guid DeviceId { get; set; }
    public Device? Device { get; set; }

    /// <summary>Idempotency key generated on the edge device; unique per device.</summary>
    public Guid ClientDetectionId { get; set; }

    public required Point Location { get; set; }
    public double? GpsAccuracyMeters { get; set; }
    public double? HeadingDegrees { get; set; }
    public double? SpeedKmh { get; set; }
    public double Confidence { get; set; }
    public Severity Severity { get; set; }
    public double? BboxAreaRatio { get; set; }

    [MaxLength(60)]
    public string? ModelVersion { get; set; }

    [MaxLength(300)]
    public string? ImageKey { get; set; }

    public DateTimeOffset CapturedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>Audit trail of status changes made by operators.</summary>
public class StatusChange
{
    public Guid Id { get; set; }
    public Guid PotholeId { get; set; }
    public PotholeStatus FromStatus { get; set; }
    public PotholeStatus ToStatus { get; set; }

    [MaxLength(1000)]
    public string? Note { get; set; }

    [MaxLength(200)]
    public required string ChangedBy { get; set; }

    public DateTimeOffset ChangedAt { get; set; }
}
