using Pothole.Api.Auth;
using Pothole.Api.Services;

namespace Pothole.Api.Endpoints;

public static class MaintenanceEndpoints
{
    public static void MapMaintenanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/maintenance/consolidate",
                async (ConsolidationService service, CancellationToken ct) => Results.Ok(await service.RunOnceAsync(ct)))
            .RequireAuthorization(AuthConstants.AdminPolicy)
            .WithTags("Maintenance")
            .WithSummary("Merge duplicate pothole records now instead of waiting for the scheduled job.");
    }
}
