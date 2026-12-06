using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pothole.Api;
using Pothole.Api.Auth;
using Pothole.Api.Data;
using Pothole.Api.Domain;
using Pothole.Api.Endpoints;
using Pothole.Api.Services;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- Options -------------------------------------------------------------
builder.Services.Configure<IngestOptions>(config.GetSection(IngestOptions.Section));
builder.Services.Configure<AuthOptions>(config.GetSection(AuthOptions.Section));
builder.Services.Configure<StorageOptions>(config.GetSection(StorageOptions.Section));
builder.Services.Configure<SeedOptions>(config.GetSection(SeedOptions.Section));
builder.Services.Configure<ConsolidationOptions>(config.GetSection(ConsolidationOptions.Section));
builder.Services.AddSingleton(TimeProvider.System);

// ---- Data ----------------------------------------------------------------
var connectionString = config.GetConnectionString("Potholes")
    ?? throw new InvalidOperationException("ConnectionStrings:Potholes is not configured.");
builder.Services.AddDbContext<PotholeDbContext>(o => o.UseNpgsql(connectionString, npgsql =>
{
    npgsql.UseNetTopologySuite();
    npgsql.EnableRetryOnFailure(maxRetryCount: 5);
}));
builder.Services.AddScoped<IPotholeRepository, EfPotholeRepository>();
builder.Services.AddScoped<IngestService>();
builder.Services.AddScoped<ConsolidationService>();
builder.Services.AddHostedService<ConsolidationWorker>();

var storageProvider = config.GetValue<string>($"{StorageOptions.Section}:Provider") ?? "Local";
if (storageProvider.Equals("AzureBlob", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddSingleton<IImageStorage, AzureBlobImageStorage>();
else
    builder.Services.AddSingleton<IImageStorage, LocalImageStorage>();

// ---- Security ------------------------------------------------------------
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, DeviceKeyAuthHandler>(AuthConstants.DeviceScheme, null)
    .AddScheme<AuthenticationSchemeOptions, AdminKeyAuthHandler>(AuthConstants.AdminScheme, null);

var allowAnonymousRead = config.GetValue<bool>($"{AuthOptions.Section}:AllowAnonymousRead");
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthConstants.DevicePolicy, p => p
        .AddAuthenticationSchemes(AuthConstants.DeviceScheme).RequireRole("device"))
    .AddPolicy(AuthConstants.AdminPolicy, p => p
        .AddAuthenticationSchemes(AuthConstants.AdminScheme).RequireRole("admin"))
    .AddPolicy(AuthConstants.ReaderPolicy, p =>
    {
        p.AddAuthenticationSchemes(AuthConstants.AdminScheme);
        if (allowAnonymousRead) p.RequireAssertion(_ => true);
        else p.RequireRole("admin");
    });

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("ingest", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst(AuthConstants.DeviceIdClaim)?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Azure Container Apps terminates TLS at its ingress.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});

// ---- HTTP ----------------------------------------------------------------
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new() { Title = "Pothole Detection API", Version = "v1" });
});
// Traces, metrics and logs to Application Insights when running in Azure.
if (!string.IsNullOrWhiteSpace(config["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    Azure.Monitor.OpenTelemetry.AspNetCore.OpenTelemetryBuilderExtensions.UseAzureMonitor(
        builder.Services.AddOpenTelemetry());

builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString, name: "postgres", tags: ["ready"]);

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment()) app.UseHsts();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseSwagger();
app.UseSwaggerUI();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

app.MapDetectionEndpoints();
app.MapPotholeEndpoints();
app.MapDeviceEndpoints();
app.MapMaintenanceEndpoints();

await InitializeDatabaseAsync(app);
app.Run();

static async Task InitializeDatabaseAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<PotholeDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
    {
        logger.LogInformation("Applying database migrations");
        await db.Database.MigrateAsync();
    }

    var devKey = scope.ServiceProvider.GetRequiredService<IOptions<SeedOptions>>().Value.DevDeviceKey;
    if (!string.IsNullOrWhiteSpace(devKey))
    {
        if (!app.Environment.IsDevelopment())
            throw new InvalidOperationException("Seed:DevDeviceKey must not be set outside Development.");
        if (!ApiKeys.TryGetPrefix(devKey, out var prefix))
            throw new InvalidOperationException("Seed:DevDeviceKey is malformed (expected pk_XXXXXXXX.secret).");
        if (!await db.Devices.AnyAsync(d => d.ApiKeyPrefix == prefix))
        {
            db.Devices.Add(new Device
            {
                Id = Guid.NewGuid(),
                Name = "dev-simulator",
                VehicleId = "SIM-001",
                ApiKeyPrefix = prefix,
                ApiKeyHash = ApiKeys.Hash(devKey),
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            logger.LogWarning("Seeded development device with prefix {Prefix}", prefix);
        }
    }
}

public partial class Program;
