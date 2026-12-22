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
        builder.Property(r => r.LastError).HasMaxLength(FalconRepairRoute.MaxErrorLength);
        builder.HasIndex(r => new { r.HostId, r.RequestedAtUtc });
        // The route is the record of what was done to a PC's Falcon, so it goes with its host and with nothing else.
        builder.HasOne<Host>().WithMany().HasForeignKey(r => r.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
