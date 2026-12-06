using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Pothole.Api.Domain;

namespace Pothole.Api.Data;

public class PotholeDbContext(DbContextOptions<PotholeDbContext> options) : DbContext(options)
{
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<PotholeRecord> Potholes => Set<PotholeRecord>();
    public DbSet<Detection> Detections => Set<Detection>();
    public DbSet<StatusChange> StatusChanges => Set<StatusChange>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("postgis");

        b.Entity<Device>(e =>
        {
            e.ToTable("devices");
            e.HasIndex(d => d.ApiKeyPrefix).IsUnique();
        });

        b.Entity<PotholeRecord>(e =>
        {
            e.ToTable("potholes");
            e.Property(p => p.Location).HasColumnType("geography (point, 4326)");
            e.HasIndex(p => p.Location).HasMethod("gist");
            e.HasIndex(p => p.Status);
            e.HasIndex(p => p.LastDetectedAt);
            e.Property(p => p.Severity).HasConversion<string>().HasMaxLength(16);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(24);
            e.Ignore(p => p.Latitude);
            e.Ignore(p => p.Longitude);
            e.HasMany(p => p.Detections).WithOne(d => d.Pothole).HasForeignKey(d => d.PotholeId);
            e.HasMany(p => p.StatusHistory).WithOne().HasForeignKey(s => s.PotholeId);
        });

        b.Entity<Detection>(e =>
        {
            e.ToTable("detections");
            e.Property(d => d.Location).HasColumnType("geography (point, 4326)");
            e.Property(d => d.Severity).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(d => new { d.DeviceId, d.ClientDetectionId }).IsUnique();
            e.HasIndex(d => d.CapturedAt);
            e.HasOne(d => d.Device).WithMany().HasForeignKey(d => d.DeviceId);
        });

        b.Entity<StatusChange>(e =>
        {
            e.ToTable("status_changes");
            e.Property(s => s.FromStatus).HasConversion<string>().HasMaxLength(24);
            e.Property(s => s.ToStatus).HasConversion<string>().HasMaxLength(24);
            e.HasIndex(s => s.PotholeId);
        });
    }
}

/// <summary>Used only by `dotnet ef` to create migrations.</summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PotholeDbContext>
{
    public PotholeDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PotholeDbContext>()
            .UseNpgsql("Host=localhost;Database=potholes;Username=postgres;Password=postgres",
                o => o.UseNetTopologySuite())
            .Options;
        return new PotholeDbContext(options);
    }
}
