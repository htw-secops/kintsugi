using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class FalconRepairRouteConfiguration : IEntityTypeConfiguration<FalconRepairRoute>
{
    public void Configure(EntityTypeBuilder<FalconRepairRoute> builder)
    {
        builder.ToTable("falcon_repair_routes");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.State).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(r => r.FailedFrom).HasConversion<string>().HasMaxLength(16);
        builder.Property(r => r.GroupId).HasMaxLength(128);
        builder.Property(r => r.PolicyId).HasMaxLength(128);
        builder.Property(r => r.FalconDeviceIdBefore).HasMaxLength(128);
        builder.Property(r => r.SensorVersionBefore).HasMaxLength(64);
        builder.Property(r => r.RequestedBy).HasMaxLength(FalconRepairRoute.MaxRequestedByLength).IsRequired();
        // Postgres' own row version (the system column xmin) as the concurrency token: a pass can never overwrite an administrator's cancel or close that
        // was saved after the pass read the route, whatever the lock did. The save then fails and the pass reloads and decides again (IP-1342 third review).
        builder.Property<uint>("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
        builder.Property(r => r.ClosedBy).HasMaxLength(FalconRepairRoute.MaxRequestedByLength);
        builder.Property(r => r.LastError).HasMaxLength(FalconRepairRoute.MaxErrorLength);
        builder.HasIndex(r => new { r.HostId, r.RequestedAtUtc });
        // One open route per host, enforced by the database (IP-1342 review): two clicks at once, or a second server replica, cannot make
        // two. Open is FalconRepairRoute.OpenExpression, written out for Postgres.
        builder.HasIndex(r => r.HostId).IsUnique().HasDatabaseName("ux_falcon_repair_routes_one_open_per_host")
            .HasFilter("\"State\" <> 'CleanedUp' AND NOT (\"State\" = 'Failed' AND \"CleanupDone\" AND \"ReinstallDone\")");
        // The route is the only record of the Falcon objects it made and of a PC it took CrowdStrike off, so a host delete must not take it
        // with it: Restrict. ConfirmHostRemoval, the hostname merge and RequestHostRemoval refuse while a route is open.
        builder.HasOne<Host>().WithMany().HasForeignKey(r => r.HostId).OnDelete(DeleteBehavior.Restrict);
    }
}
