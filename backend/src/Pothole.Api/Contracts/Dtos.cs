using Pothole.Api.Domain;

namespace Pothole.Api.Contracts;

/// <summary>JSON sent by edge devices in the "metadata" field of the multipart upload.</summary>
public sealed record DetectionMetadata
{
    public Guid ClientDetectionId { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double? GpsAccuracyMeters { get; init; }
    public double? HeadingDegrees { get; init; }
    public double? SpeedKmh { get; init; }
    public double Confidence { get; init; }
    public Severity Severity { get; init; }
    public double? BboxAreaRatio { get; init; }
    public string? ModelVersion { get; init; }
}

public sealed record DetectionAccepted(Guid PotholeId, Guid DetectionId, bool PotholeCreated, bool Duplicate);

public sealed record PotholeDto(
    Guid Id,
    double Latitude,
    double Longitude,
    Severity Severity,
    PotholeStatus Status,
    int DetectionCount,
    double MaxConfidence,
    DateTimeOffset FirstDetectedAt,
    DateTimeOffset LastDetectedAt,
    string? ImageUrl,
    string? StatusNote,
    Guid? MergedIntoId = null)
{
    public static PotholeDto From(PotholeRecord p) => new(
        p.Id, p.Latitude, p.Longitude, p.Severity, p.Status, p.DetectionCount,
        Math.Round(p.MaxConfidence, 3), p.FirstDetectedAt, p.LastDetectedAt,
        UrlFor(p.BestImageKey), p.StatusNote, p.MergedIntoId);

    public static string? UrlFor(string? key) => key is null ? null : $"/api/v1/images/{key}";
}

public sealed record DetectionDto(
    Guid Id, Guid DeviceId, double Latitude, double Longitude, double Confidence, Severity Severity,
    double? SpeedKmh, double? HeadingDegrees, string? ModelVersion, string? ImageUrl, DateTimeOffset CapturedAt);

public sealed record StatusChangeDto(PotholeStatus FromStatus, PotholeStatus ToStatus, string? Note, string ChangedBy, DateTimeOffset ChangedAt);

public sealed record PotholeDetailDto(PotholeDto Pothole, IReadOnlyList<DetectionDto> RecentDetections, IReadOnlyList<StatusChangeDto> History);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

public sealed record UpdateStatusRequest(PotholeStatus Status, string? Note);

public sealed record CreateDeviceRequest(string Name, string? VehicleId);

public sealed record DeviceDto(Guid Id, string Name, string? VehicleId, string ApiKeyPrefix, bool IsActive, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt);

public sealed record DeviceCreated(DeviceDto Device, string ApiKey);

public sealed record StatsDto(
    int TotalPotholes,
    IReadOnlyDictionary<string, int> ByStatus,
    IReadOnlyDictionary<string, int> BySeverity,
    int DetectionsLast24h,
    int ActiveDevicesLast24h);
