using Kintsugi.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public sealed class SoftwareInventoryReceiptConfiguration : IEntityTypeConfiguration<SoftwareInventoryReceipt>
{
    public void Configure(EntityTypeBuilder<SoftwareInventoryReceipt> builder)
    {
        builder.ToTable("software_inventory_receipts");
        builder.HasKey(r => r.HostId);
        // Reject overlapping check-ins rather than pairing a newer timestamp with
        // fields EF considered unchanged against a stale original receipt.
        builder.Property(r => r.OperatingSystemUtc).IsConcurrencyToken();
        builder.Property(r => r.ApplicationsUtc).IsConcurrencyToken();
        builder.Property(r => r.PackagesUtc).IsConcurrencyToken();
        builder.Property(r => r.PackagesComplete).IsConcurrencyToken();
        builder.Property(r => r.LegacyPackagesUtc).IsConcurrencyToken();
        builder.Property(r => r.RetainedPackagesUtc).IsConcurrencyToken();
        builder.Property(r => r.AdditionalVersionsJson).HasColumnType("jsonb");
        builder.Property(r => r.RecentProfilesJson).HasColumnType("jsonb");
        builder.Property(r => r.WindowsPackagesJson).HasColumnType("jsonb");
        builder.HasOne<Host>().WithOne().HasForeignKey<SoftwareInventoryReceipt>(r => r.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
