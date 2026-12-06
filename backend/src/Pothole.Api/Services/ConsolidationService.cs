using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pothole.Api.Data;
using Pothole.Api.Domain;

namespace Pothole.Api.Services;

public sealed record ConsolidationResult(bool Skipped, int CandidatePairs, int Merged, TimeSpan Duration);

/// <summary>
/// Finds open potholes that are within <see cref="ConsolidationOptions.RadiusMeters"/> of each
/// other (records split by GPS noise at ingest time) and merges each pair into one record.
/// Safe to run on several API replicas at once: a session advisory lock lets only one replica
/// run, and each merge takes the same area locks as ingest and re-checks its inputs.
/// </summary>
public sealed class ConsolidationService(
    PotholeDbContext db,
    IOptions<ConsolidationOptions> consolidationOptions,
    IOptions<IngestOptions> ingestOptions,
    TimeProvider clock,
    ILogger<ConsolidationService> logger)
{
    // Arbitrary constant, outside the range used by area lock keys (lat cell * 1e6 + lon cell).
    private const long JobLockKey = 7_400_000_000_001;

    private readonly ConsolidationOptions _opt = consolidationOptions.Value;

    private sealed record CandidatePair(Guid A, Guid B, double Distance);

    public async Task<ConsolidationResult> RunOnceAsync(CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var acquired = await db.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_lock({JobLockKey}) AS \"Value\"")
                .SingleAsync(ct);
            if (!acquired)
            {
                logger.LogInformation("Consolidation already running on another instance; skipping");
                return new ConsolidationResult(true, 0, 0, clock.GetElapsedTime(started));
            }

            try
            {
                var (pairs, merged) = await MergeAllAsync(ct);
                var result = new ConsolidationResult(false, pairs, merged, clock.GetElapsedTime(started));
                if (merged > 0 || pairs > 0)
                    logger.LogInformation("Consolidation merged {Merged} duplicate potholes ({Pairs} candidate pairs) in {Ms} ms",
                        merged, pairs, (int)result.Duration.TotalMilliseconds);
                return result;
            }
            finally
            {
                await db.Database.SqlQuery<bool>($"SELECT pg_advisory_unlock({JobLockKey}) AS \"Value\"")
                    .SingleAsync(CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<(int Pairs, int Merged)> MergeAllAsync(CancellationToken ct)
    {
        int totalPairs = 0, totalMerged = 0;

        // Repeat until stable: merging A+B can bring the survivor within range of C.
        while (totalMerged < _opt.MaxMergesPerRun)
        {
            var pairs = await FindPairsAsync(ct);
            if (totalPairs == 0) totalPairs = pairs.Count;
            if (pairs.Count == 0) break;

            var touched = new HashSet<Guid>();
            var mergedThisPass = 0;
            foreach (var pair in pairs) // closest pairs first
            {
                if (totalMerged >= _opt.MaxMergesPerRun) break;
                if (!touched.Add(pair.A) | !touched.Add(pair.B)) continue; // record changed this pass
                if (await TryMergeAsync(pair.A, pair.B, ct))
                {
                    mergedThisPass++;
                    totalMerged++;
                }
            }
            if (mergedThisPass == 0) break;
        }
        return (totalPairs, totalMerged);
    }

    private Task<List<CandidatePair>> FindPairsAsync(CancellationToken ct)
    {
        var open = PotholeMerger.OpenStatuses.Select(s => s.ToString()).ToArray();
        var radius = _opt.RadiusMeters;
        var limit = _opt.MaxMergesPerRun * 4;
        // Self-join on ST_DWithin uses the GiST index on the geography column.
        return db.Database.SqlQuery<CandidatePair>($"""
            SELECT a."Id" AS "A", b."Id" AS "B", ST_Distance(a."Location", b."Location") AS "Distance"
            FROM potholes a
            JOIN potholes b ON a."Id" < b."Id" AND ST_DWithin(a."Location", b."Location", {radius})
            WHERE a."Status" = ANY({open}) AND b."Status" = ANY({open})
            ORDER BY 3
            LIMIT {limit}
            """).ToListAsync(ct);
    }

    private async Task<bool> TryMergeAsync(Guid idA, Guid idB, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);

            // Lock the areas around both records (sorted, same scheme as ingest => no deadlocks),
            // so no detection can be merged into either record while we combine them.
            var snapshot = await db.Potholes.AsNoTracking().Where(p => p.Id == idA || p.Id == idB).ToListAsync(token);
            if (snapshot.Count != 2) return false;
            var keys = snapshot
                .SelectMany(p => GeoMath.LockKeysFor(p.Latitude, p.Longitude, _opt.RadiusMeters))
                .Distinct().Order();
            foreach (var key in keys)
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", token);

            // Re-read under the lock: an ingest or an operator may have changed them since the scan.
            var both = await db.Potholes.Where(p => p.Id == idA || p.Id == idB).ToListAsync(token);
            if (both.Count != 2 || !both.All(p => PotholeMerger.IsOpen(p.Status))) return false;
            var distance = GeoMath.HaversineMeters(both[0].Latitude, both[0].Longitude, both[1].Latitude, both[1].Longitude);
            if (distance > _opt.RadiusMeters) return false;

            var (survivor, loser) = PotholeMerger.ChooseSurvivor(both[0], both[1]);
            var changes = PotholeMerger.Absorb(survivor, loser, ingestOptions.Value.ConfirmationThreshold, clock.GetUtcNow());
            db.StatusChanges.AddRange(changes);

            await db.Detections.Where(d => d.PotholeId == loser.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.PotholeId, survivor.Id), token);
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);

            logger.LogInformation("Merged pothole {Loser} into {Survivor} ({Distance:F1} m apart)", loser.Id, survivor.Id, distance);
            return true;
        }, ct);
    }
}

/// <summary>Runs consolidation on a fixed interval.</summary>
public sealed class ConsolidationWorker(
    IServiceScopeFactory scopes,
    IOptions<ConsolidationOptions> options,
    ILogger<ConsolidationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Pothole consolidation job is disabled");
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.IntervalMinutes));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ConsolidationService>().RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // Never crash the API because of the background job; try again next interval.
                logger.LogError(e, "Pothole consolidation run failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
