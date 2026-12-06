namespace Pothole.Api;

public sealed class IngestOptions
{
    public const string Section = "Ingest";

    /// <summary>Detections within this distance of an existing pothole are merged into it.</summary>
    public double MergeRadiusMeters { get; set; } = 8;

    /// <summary>Number of detections after which a Reported pothole becomes Confirmed.</summary>
    public int ConfirmationThreshold { get; set; } = 3;

    /// <summary>Detections with worse GPS accuracy than this are rejected.</summary>
    public double MaxGpsAccuracyMeters { get; set; } = 25;

    public long MaxImageBytes { get; set; } = 5 * 1024 * 1024;
    public int MaxClockSkewMinutes { get; set; } = 10;
    public int MaxDetectionAgeDays { get; set; } = 30;
}

public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>Operator key for admin endpoints. Replace with Entra ID in production (see docs).</summary>
    public string? AdminApiKey { get; set; }

    /// <summary>When true, the dashboard and read endpoints do not require the admin key.</summary>
    public bool AllowAnonymousRead { get; set; }
}

public sealed class StorageOptions
{
    public const string Section = "Storage";

    /// <summary>"Local" or "AzureBlob".</summary>
    public string Provider { get; set; } = "Local";

    public string LocalPath { get; set; } = "data/images";

    /// <summary>e.g. https://myaccount.blob.core.windows.net — uses managed identity.</summary>
    public string? AzureServiceUri { get; set; }

    /// <summary>Alternative to AzureServiceUri for local dev (Azurite).</summary>
    public string? AzureConnectionString { get; set; }

    public string AzureContainer { get; set; } = "pothole-images";
}

public sealed class SeedOptions
{
    public const string Section = "Seed";

    /// <summary>Development only: creates a device with this key on startup.</summary>
    public string? DevDeviceKey { get; set; }
}

public sealed class ConsolidationOptions
{
    public const string Section = "Consolidation";

    public bool Enabled { get; set; } = true;

    /// <summary>How often the background job looks for duplicate pothole records.</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>
    /// Open potholes closer than this are treated as one physical pothole. Larger than
    /// Ingest:MergeRadiusMeters because it fixes records split by GPS noise at ingest time.
    /// </summary>
    public double RadiusMeters { get; set; } = 12;

    /// <summary>Upper bound on merges per run, to keep each run short.</summary>
    public int MaxMergesPerRun { get; set; } = 500;
}
