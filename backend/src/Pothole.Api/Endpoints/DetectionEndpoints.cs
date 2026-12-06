using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Pothole.Api.Auth;
using Pothole.Api.Contracts;
using Pothole.Api.Services;

namespace Pothole.Api.Endpoints;

public static class DetectionEndpoints
{
    public static void MapDetectionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/detections", Ingest)
            .RequireAuthorization(AuthConstants.DevicePolicy)
            .RequireRateLimiting("ingest")
            .DisableAntiforgery()
            .WithTags("Detections")
            .WithSummary("Submit a pothole detection from an edge device (multipart: metadata JSON + optional image).")
            .Produces<DetectionAccepted>(StatusCodes.Status201Created)
            .Produces<DetectionAccepted>(StatusCodes.Status200OK)
            .ProducesValidationProblem();
    }

    private static async Task<IResult> Ingest(
        HttpRequest request,
        IngestService ingest,
        IImageStorage storage,
        IOptions<IngestOptions> ingestOptions,
        IOptions<JsonOptions> jsonOptions,
        CancellationToken ct)
    {
        var deviceId = Guid.Parse(request.HttpContext.User.FindFirst(AuthConstants.DeviceIdClaim)!.Value);

        if (!request.HasFormContentType)
            return Problem("Expected multipart/form-data with a 'metadata' field.");

        var form = await request.ReadFormAsync(ct);
        DetectionMetadata? metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<DetectionMetadata>(
                form["metadata"].ToString(), jsonOptions.Value.SerializerOptions);
        }
        catch (JsonException e)
        {
            return Problem($"metadata is not valid JSON: {e.Message}");
        }
        if (metadata is null) return Problem("metadata is required.");

        try
        {
            ingest.Validate(metadata); // validate before storing the image
        }
        catch (DetectionValidationException e)
        {
            return Results.ValidationProblem(e.Errors);
        }

        string? imageKey = null;
        var image = form.Files.GetFile("image");
        if (image is not null)
        {
            if (image.Length > ingestOptions.Value.MaxImageBytes)
                return Problem($"image exceeds {ingestOptions.Value.MaxImageBytes} bytes.");
            await using var stream = image.OpenReadStream();
            var contentType = await SniffContentTypeAsync(stream, ct);
            if (contentType is null) return Problem("image must be JPEG or PNG.");
            imageKey = await storage.SaveAsync(stream, contentType, ct);
        }

        IngestResult result;
        try
        {
            result = await ingest.IngestAsync(deviceId, metadata, imageKey, ct);
        }
        catch (DetectionValidationException e)
        {
            return Results.ValidationProblem(e.Errors);
        }
        catch (Exception e) when (IsUniqueViolation(e))
        {
            // Two retries of the same detection raced; the other one won. Treat as duplicate.
            result = await ingest.IngestAsync(deviceId, metadata, imageKey, ct);
        }

        var body = new DetectionAccepted(result.PotholeId, result.DetectionId, result.PotholeCreated, result.Duplicate);
        return result.Duplicate
            ? Results.Ok(body)
            : Results.Created($"/api/v1/potholes/{result.PotholeId}", body);
    }

    private static async Task<string?> SniffContentTypeAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[8];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        stream.Position = 0;
        if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return "image/jpeg";
        if (read >= 8 && header.AsSpan().SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "image/png";
        return null;
    }

    private static bool IsUniqueViolation(Exception e) =>
        e is Microsoft.EntityFrameworkCore.DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };

    private static IResult Problem(string detail) =>
        Results.Problem(detail, statusCode: StatusCodes.Status400BadRequest, title: "Bad request");
}
