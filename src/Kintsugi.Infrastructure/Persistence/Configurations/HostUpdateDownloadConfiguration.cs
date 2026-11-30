using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostUpdateDownloadConfiguration : IEntityTypeConfiguration<HostUpdateDownload>
{
    public void Configure(EntityTypeBuilder<HostUpdateDownload> builder)
    {
        builder.ToTable("host_update_downloads");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.UpdateId).HasMaxLength(HostUpdateDownload.UpdateIdLength).IsRequired();
        builder.Property(d => d.Title).HasMaxLength(HostUpdateDownload.MaxTitleLength).IsRequired();
        builder.Property(d => d.State).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(d => d.Detail).HasMaxLength(HostUpdateDownload.MaxDetailLength);
        // One row per (host, update): what the report upserts.
        builder.HasIndex(d => new { d.HostId, d.UpdateId }).IsUnique();
        // A removed host's rows go with it, like its events and baseline states.
        builder.HasOne<Host>().WithMany().HasForeignKey(d => d.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
