using Microsoft.EntityFrameworkCore;
using Pothole.Api.Data;
using Pothole.Api.Domain;

namespace Pothole.Api.Services;

/// <summary>Persistence operations needed by the ingest pipeline. Abstracted so the merge logic is unit-testable.</summary>
public interface IPotholeRepository
{
    Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct);
    Task AcquireAreaLockAsync(double latitude, double longitude, double radiusMeters, CancellationToken ct);
    Task<PotholeRecord?> FindMergeCandidateAsync(double latitude, double longitude, double radiusMeters, CancellationToken ct);
    Task<Detection?> FindDetectionAsync(Guid deviceId, Guid clientDetectionId, CancellationToken ct);
    Task MarkDeviceSeenAsync(Guid deviceId, DateTimeOffset when, CancellationToken ct);
    void AddPothole(PotholeRecord pothole);
    void AddDetection(Detection detection);
    Task SaveChangesAsync(CancellationToken ct);
}

public sealed class EfPotholeRepository(PotholeDbContext db) : IPotholeRepository
{
    public async Task<T> ExecuteInTransactionAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        // Retrying execution strategy requires the whole transaction to be replayable.
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var result = await operation(token);
            await tx.CommitAsync(token);
            return result;
        }, ct);
    }

    public async Task AcquireAreaLockAsync(double latitude, double longitude, double radiusMeters, CancellationToken ct)
    {
        // Transaction-scoped advisory locks serialize ingest per area, so two vehicles reporting
        // the same pothole at the same instant cannot both create a new record.
        foreach (var key in GeoMath.LockKeysFor(latitude, longitude, radiusMeters))
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }

    public Task<PotholeRecord?> FindMergeCandidateAsync(double latitude, double longitude, double radiusMeters, CancellationToken ct)
    {
        var point = GeoMath.ToPoint(latitude, longitude);
        // geography column => ST_DWithin / ST_Distance are in metres and use the GiST index.
        // Repaired potholes are excluded so a re-appearing pothole opens a new record;
        // merged records are tombstones pointing at their survivor.
        return db.Potholes
            .Where(p => p.Status != PotholeStatus.Repaired && p.Status != PotholeStatus.Merged && p.Location.IsWithinDistance(point, radiusMeters))
            .OrderBy(p => p.Location.Distance(point))
            .FirstOrDefaultAsync(ct);
    }

    public Task<Detection?> FindDetectionAsync(Guid deviceId, Guid clientDetectionId, CancellationToken ct) =>
        db.Detections.AsNoTracking()
            .FirstOrDefaultAsync(d => d.DeviceId == deviceId && d.ClientDetectionId == clientDetectionId, ct);

    public Task MarkDeviceSeenAsync(Guid deviceId, DateTimeOffset when, CancellationToken ct) =>
        db.Devices.Where(d => d.Id == deviceId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, when), ct);

    public void AddPothole(PotholeRecord pothole) => db.Potholes.Add(pothole);
    public void AddDetection(Detection detection) => db.Detections.Add(detection);
    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
