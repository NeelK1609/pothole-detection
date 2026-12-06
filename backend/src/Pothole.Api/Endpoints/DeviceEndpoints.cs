using Microsoft.EntityFrameworkCore;
using Pothole.Api.Auth;
using Pothole.Api.Contracts;
using Pothole.Api.Data;
using Pothole.Api.Domain;

namespace Pothole.Api.Endpoints;

public static class DeviceEndpoints
{
    public static void MapDeviceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/devices").RequireAuthorization(AuthConstants.AdminPolicy).WithTags("Devices");

        g.MapGet("/", async (PotholeDbContext db, CancellationToken ct) =>
            (await db.Devices.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct)).Select(ToDto));

        g.MapPost("/", async (CreateDeviceRequest body, PotholeDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Length > 120)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Required, max 120 characters."] });

            var (key, prefix, hash) = ApiKeys.Generate();
            var device = new Device
            {
                Id = Guid.NewGuid(),
                Name = body.Name.Trim(),
                VehicleId = body.VehicleId?.Trim(),
                ApiKeyPrefix = prefix,
                ApiKeyHash = hash,
                CreatedAt = clock.GetUtcNow(),
            };
            db.Devices.Add(device);
            await db.SaveChangesAsync(ct);
            // The plaintext key is returned exactly once.
            return Results.Created($"/api/v1/devices/{device.Id}", new DeviceCreated(ToDto(device), key));
        }).WithSummary("Register a vehicle unit. The API key in the response is shown only once.");

        g.MapPost("/{id:guid}/rotate-key", async (Guid id, PotholeDbContext db, CancellationToken ct) =>
        {
            var device = await db.Devices.FindAsync([id], ct);
            if (device is null) return Results.NotFound();
            var (key, prefix, hash) = ApiKeys.Generate();
            device.ApiKeyPrefix = prefix;
            device.ApiKeyHash = hash;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new DeviceCreated(ToDto(device), key));
        });

        g.MapDelete("/{id:guid}", async (Guid id, PotholeDbContext db, CancellationToken ct) =>
        {
            // Soft-delete: detections keep referencing the device for audit purposes.
            var rows = await db.Devices.Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsActive, false), ct);
            return rows == 0 ? Results.NotFound() : Results.NoContent();
        }).WithSummary("Deactivate a device; its key stops working immediately.");
    }

    private static DeviceDto ToDto(Device d) =>
        new(d.Id, d.Name, d.VehicleId, d.ApiKeyPrefix, d.IsActive, d.CreatedAt, d.LastSeenAt);
}
