using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostUpdateHistoryEntryConfiguration : IEntityTypeConfiguration<HostUpdateHistoryEntry>
{
    public void Configure(EntityTypeBuilder<HostUpdateHistoryEntry> builder)
    {
        builder.ToTable("host_update_history");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.UpdateId).HasMaxLength(HostUpdateHistoryEntry.UpdateIdLength);
        builder.Property(e => e.Title).HasMaxLength(HostUpdateHistoryEntry.MaxTitleLength).IsRequired();
        builder.Property(e => e.Operation).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(e => e.Result).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(e => e.ErrorCode).HasMaxLength(HostUpdateHistoryEntry.MaxErrorCodeLength);
        builder.Property(e => e.InstalledOnBuild).HasMaxLength(16);
        // The page reads one host, newest first.
        builder.HasIndex(e => new { e.HostId, e.OccurredUtc });
        builder.HasOne<Host>().WithMany().HasForeignKey(e => e.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
