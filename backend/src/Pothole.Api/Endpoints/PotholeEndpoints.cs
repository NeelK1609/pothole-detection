using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using Pothole.Api.Auth;
using Pothole.Api.Contracts;
using Pothole.Api.Data;
using Pothole.Api.Domain;
using Pothole.Api.Services;

namespace Pothole.Api.Endpoints;

public static class PotholeEndpoints
{
    private const int MaxPageSize = 1000;

    public static void MapPotholeEndpoints(this IEndpointRouteBuilder app)
    {
        var read = app.MapGroup("/api/v1").RequireAuthorization(AuthConstants.ReaderPolicy).WithTags("Potholes");

        read.MapGet("/potholes", List)
            .WithSummary("List potholes. bbox=minLon,minLat,maxLon,maxLat; status=Reported,Confirmed; minSeverity=Medium");
        read.MapGet("/potholes.geojson", GeoJson)
            .WithSummary("Same filters as /potholes, as a GeoJSON FeatureCollection for GIS tools (ArcGIS, QGIS).");
        read.MapGet("/potholes/{id:guid}", Get);
        read.MapGet("/stats", Stats);
        read.MapGet("/images/{*key}", Image).WithTags("Images");

        app.MapPatch("/api/v1/potholes/{id:guid}/status", UpdateStatus)
            .RequireAuthorization(AuthConstants.AdminPolicy)
            .WithTags("Potholes")
            .WithSummary("Change a pothole's workflow status (e.g. RepairScheduled, Repaired, Dismissed).");
    }

    public sealed record Filter(string? Bbox, string? Status, Severity? MinSeverity, DateTimeOffset? Since);

    private static IQueryable<PotholeRecord> Apply(IQueryable<PotholeRecord> q, Filter f, out IResult? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(f.Bbox))
        {
            var parts = f.Bbox.Split(',');
            if (parts.Length != 4 ||
                !parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            {
                error = Results.ValidationProblem(new Dictionary<string, string[]> { ["bbox"] = ["Expected minLon,minLat,maxLon,maxLat."] });
                return q;
            }
            var v = parts.Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            var box = new GeometryFactory(new PrecisionModel(), GeoMath.Wgs84Srid)
                .ToGeometry(new Envelope(v[0], v[2], v[1], v[3]));
            q = q.Where(p => p.Location.Intersects(box));
        }
        if (!string.IsNullOrWhiteSpace(f.Status))
        {
            var statuses = new List<PotholeStatus>();
            foreach (var s in f.Status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<PotholeStatus>(s, true, out var parsed))
                {
                    error = Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = [$"Unknown status '{s}'."] });
                    return q;
                }
                statuses.Add(parsed);
            }
            q = q.Where(p => statuses.Contains(p.Status));
        }
        else
        {
            q = q.Where(p => p.Status != PotholeStatus.Merged);
        }
        if (f.MinSeverity is { } min)
        {
            var allowed = Enum.GetValues<Severity>().Where(s => s >= min).ToList();
            q = q.Where(p => allowed.Contains(p.Severity));
        }
        if (f.Since is { } since) q = q.Where(p => p.LastDetectedAt >= since);
        return q;
    }

    private static async Task<IResult> List(
        PotholeDbContext db, string? bbox, string? status, Severity? minSeverity, DateTimeOffset? since,
        int page = 1, int pageSize = 200, CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var q = Apply(db.Potholes.AsNoTracking(), new Filter(bbox, status, minSeverity, since), out var error);
        if (error is not null) return error;

        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(p => p.LastDetectedAt)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Results.Ok(new PagedResult<PotholeDto>(items.Select(PotholeDto.From).ToList(), page, pageSize, total));
    }

    private static async Task<IResult> GeoJson(
        PotholeDbContext db, string? bbox, string? status, Severity? minSeverity, DateTimeOffset? since,
        CancellationToken ct = default)
    {
        var q = Apply(db.Potholes.AsNoTracking(), new Filter(bbox, status, minSeverity, since), out var error);
        if (error is not null) return error;

        var items = await q.OrderByDescending(p => p.LastDetectedAt).Take(10_000).ToListAsync(ct);
        var features = items.Select(p => new
        {
            type = "Feature",
            id = p.Id,
            geometry = new { type = "Point", coordinates = new[] { p.Longitude, p.Latitude } },
            properties = PotholeDto.From(p),
        });
        return Results.Json(new { type = "FeatureCollection", features }, contentType: "application/geo+json");
    }

    private static async Task<IResult> Get(Guid id, PotholeDbContext db, CancellationToken ct)
    {
        var p = await db.Potholes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();

        var detections = await db.Detections.AsNoTracking()
            .Where(d => d.PotholeId == id).OrderByDescending(d => d.CapturedAt).Take(50).ToListAsync(ct);
        var history = await db.StatusChanges.AsNoTracking()
            .Where(s => s.PotholeId == id).OrderByDescending(s => s.ChangedAt).ToListAsync(ct);

        return Results.Ok(new PotholeDetailDto(
            PotholeDto.From(p),
            detections.Select(d => new DetectionDto(d.Id, d.DeviceId, d.Location.Y, d.Location.X, d.Confidence,
                d.Severity, d.SpeedKmh, d.HeadingDegrees, d.ModelVersion, PotholeDto.UrlFor(d.ImageKey), d.CapturedAt)).ToList(),
            history.Select(h => new StatusChangeDto(h.FromStatus, h.ToStatus, h.Note, h.ChangedBy, h.ChangedAt)).ToList()));
    }

    private static async Task<IResult> UpdateStatus(
        Guid id, UpdateStatusRequest body, PotholeDbContext db, ClaimsPrincipal user, TimeProvider clock, CancellationToken ct)
    {
        if (!Enum.IsDefined(body.Status))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Unknown status."] });
        if (body.Note is { Length: > 1000 })
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["note"] = ["Max 1000 characters."] });

        var p = await db.Potholes.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Status == body.Status) return Results.Ok(PotholeDto.From(p));

        var now = clock.GetUtcNow();
        db.StatusChanges.Add(new StatusChange
        {
            PotholeId = p.Id,
            FromStatus = p.Status,
            ToStatus = body.Status,
            Note = body.Note,
            ChangedBy = user.Identity?.Name ?? "unknown",
            ChangedAt = now,
        });
        p.Status = body.Status;
        p.StatusNote = body.Note;
        p.StatusChangedAt = now;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Problem("The pothole was modified concurrently. Reload and retry.", statusCode: StatusCodes.Status409Conflict);
        }
        return Results.Ok(PotholeDto.From(p));
    }

    private static async Task<IResult> Stats(PotholeDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var dayAgo = clock.GetUtcNow().AddDays(-1);
        var byStatus = await db.Potholes.GroupBy(p => p.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var bySeverity = await db.Potholes.Where(p => p.Status != PotholeStatus.Repaired && p.Status != PotholeStatus.Dismissed && p.Status != PotholeStatus.Merged)
            .GroupBy(p => p.Severity).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var detections = await db.Detections.CountAsync(d => d.ReceivedAt >= dayAgo, ct);
        var devices = await db.Devices.CountAsync(d => d.LastSeenAt >= dayAgo, ct);

        return Results.Ok(new StatsDto(
            byStatus.Where(x => x.Key != PotholeStatus.Merged).Sum(x => x.Count),
            byStatus.ToDictionary(x => x.Key.ToString(), x => x.Count),
            bySeverity.ToDictionary(x => x.Key.ToString(), x => x.Count),
            detections, devices));
    }

    private static async Task<IResult> Image(string key, IImageStorage storage, HttpContext http, CancellationToken ct)
    {
        var image = await storage.OpenAsync(key, ct);
        if (image is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, max-age=86400, immutable";
        return Results.Stream(image.Content, image.ContentType);
    }
}
