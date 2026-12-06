using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pothole.Api.Contracts;
using Pothole.Api.Domain;
using Pothole.Api.Services;

namespace Pothole.Api.Tests;

/// <summary>In-memory repository that mimics the PostGIS radius query with haversine distance.</summary>
internal sealed class FakeRepository : IPotholeRepository
{
    public List<PotholeRecord> Potholes { get; } = [];
    public List<Detection> Detections { get; } = [];
    public List<long> LockedKeys { get; } = [];

    public Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct) => op(ct);

    public Task AcquireAreaLockAsync(double lat, double lon, double r, CancellationToken ct)
    {
        LockedKeys.AddRange(GeoMath.LockKeysFor(lat, lon, r));
        return Task.CompletedTask;
    }

    public Task<PotholeRecord?> FindMergeCandidateAsync(double lat, double lon, double r, CancellationToken ct) =>
        Task.FromResult(Potholes
            .Where(p => p.Status != PotholeStatus.Repaired)
            .Select(p => (p, d: GeoMath.HaversineMeters(lat, lon, p.Latitude, p.Longitude)))
            .Where(x => x.d <= r)
            .OrderBy(x => x.d)
            .Select(x => x.p)
            .FirstOrDefault());

    public Task<Detection?> FindDetectionAsync(Guid deviceId, Guid clientId, CancellationToken ct) =>
        Task.FromResult(Detections.FirstOrDefault(d => d.DeviceId == deviceId && d.ClientDetectionId == clientId));

    public Task MarkDeviceSeenAsync(Guid deviceId, DateTimeOffset when, CancellationToken ct) => Task.CompletedTask;
    public void AddPothole(PotholeRecord p) => Potholes.Add(p);
    public void AddDetection(Detection d) => Detections.Add(d);
    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

public class IngestServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid DeviceA = Guid.NewGuid();
    private static readonly Guid DeviceB = Guid.NewGuid();

    // Portage & Main, Winnipeg
    private const double Lat = 49.8954;
    private const double Lon = -97.1385;

    private readonly FakeRepository _repo = new();
    private readonly IngestService _sut;

    public IngestServiceTests()
    {
        _sut = new IngestService(_repo, Options.Create(new IngestOptions()), new FixedClock(Now),
            NullLogger<IngestService>.Instance);
    }

    private static DetectionMetadata Meta(double lat = Lat, double lon = Lon, double conf = 0.8,
        Severity sev = Severity.Medium, Guid? id = null) => new()
    {
        ClientDetectionId = id ?? Guid.NewGuid(),
        CapturedAt = Now.AddSeconds(-5),
        Latitude = lat,
        Longitude = lon,
        GpsAccuracyMeters = 3,
        Confidence = conf,
        Severity = sev,
    };

    // ~1 m of latitude
    private const double OneMeterLat = 1 / 111_320.0;

    [Fact]
    public async Task First_detection_creates_pothole()
    {
        var r = await _sut.IngestAsync(DeviceA, Meta(), "img1", default);

        Assert.True(r.PotholeCreated);
        Assert.False(r.Duplicate);
        var p = Assert.Single(_repo.Potholes);
        Assert.Equal(PotholeStatus.Reported, p.Status);
        Assert.Equal(1, p.DetectionCount);
        Assert.Equal("img1", p.BestImageKey);
    }

    [Fact]
    public async Task Nearby_detection_from_another_vehicle_merges()
    {
        await _sut.IngestAsync(DeviceA, Meta(), null, default);
        var r = await _sut.IngestAsync(DeviceB, Meta(lat: Lat + 5 * OneMeterLat, sev: Severity.High), null, default);

        Assert.False(r.PotholeCreated);
        var p = Assert.Single(_repo.Potholes);
        Assert.Equal(2, p.DetectionCount);
        Assert.Equal(Severity.High, p.Severity);
        // Position moves to the mean of both readings.
        Assert.InRange(GeoMath.HaversineMeters(p.Latitude, p.Longitude, Lat + 2.5 * OneMeterLat, Lon), 0, 0.1);
    }

    [Fact]
    public async Task Distant_detection_creates_separate_pothole()
    {
        await _sut.IngestAsync(DeviceA, Meta(), null, default);
        var r = await _sut.IngestAsync(DeviceA, Meta(lat: Lat + 20 * OneMeterLat), null, default);

        Assert.True(r.PotholeCreated);
        Assert.Equal(2, _repo.Potholes.Count);
    }

    [Fact]
    public async Task Retried_upload_is_idempotent()
    {
        var id = Guid.NewGuid();
        var first = await _sut.IngestAsync(DeviceA, Meta(id: id), null, default);
        var second = await _sut.IngestAsync(DeviceA, Meta(id: id), null, default);

        Assert.True(second.Duplicate);
        Assert.Equal(first.DetectionId, second.DetectionId);
        Assert.Single(_repo.Detections);
        Assert.Equal(1, _repo.Potholes[0].DetectionCount);
    }

    [Fact]
    public async Task Auto_confirms_after_threshold()
    {
        for (var i = 0; i < 3; i++)
            await _sut.IngestAsync(DeviceA, Meta(lat: Lat + i * OneMeterLat), null, default);

        var p = Assert.Single(_repo.Potholes);
        Assert.Equal(PotholeStatus.Confirmed, p.Status);
        var change = Assert.Single(p.StatusHistory);
        Assert.Equal("system", change.ChangedBy);
    }

    [Fact]
    public async Task Repaired_pothole_is_not_reused()
    {
        await _sut.IngestAsync(DeviceA, Meta(), null, default);
        _repo.Potholes[0].Status = PotholeStatus.Repaired;

        var r = await _sut.IngestAsync(DeviceA, Meta(), null, default);

        Assert.True(r.PotholeCreated);
        Assert.Equal(2, _repo.Potholes.Count);
    }

    [Fact]
    public async Task Best_image_follows_highest_confidence()
    {
        await _sut.IngestAsync(DeviceA, Meta(conf: 0.6), "low", default);
        await _sut.IngestAsync(DeviceA, Meta(conf: 0.9), "high", default);
        await _sut.IngestAsync(DeviceA, Meta(conf: 0.7), "mid", default);

        Assert.Equal("high", _repo.Potholes[0].BestImageKey);
        Assert.Equal(0.9, _repo.Potholes[0].MaxConfidence);
    }

    [Theory]
    [InlineData(0, 0)]       // null island = no GPS fix
    [InlineData(91, 0)]
    [InlineData(0, 181)]
    public void Rejects_invalid_coordinates(double lat, double lon)
    {
        var e = Assert.Throws<DetectionValidationException>(() => _sut.Validate(Meta(lat: lat, lon: lon)));
        Assert.Contains("Latitude", e.Errors.Keys);
    }

    [Fact]
    public void Rejects_poor_gps_accuracy_and_future_timestamps()
    {
        var m = Meta() with { GpsAccuracyMeters = 80, CapturedAt = Now.AddHours(1) };
        var e = Assert.Throws<DetectionValidationException>(() => _sut.Validate(m));
        Assert.Contains("GpsAccuracyMeters", e.Errors.Keys);
        Assert.Contains("CapturedAt", e.Errors.Keys);
    }
}
