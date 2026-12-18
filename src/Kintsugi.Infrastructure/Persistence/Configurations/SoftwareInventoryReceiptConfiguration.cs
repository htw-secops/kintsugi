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
        builder.Property(r => r.AdditionalVersionsJson).HasColumnType("jsonb");
        builder.Property(r => r.RecentProfilesJson).HasColumnType("jsonb");
        builder.HasOne<Host>().WithOne().HasForeignKey<SoftwareInventoryReceipt>(r => r.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
