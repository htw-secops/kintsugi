using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class RestartReportConfiguration : IEntityTypeConfiguration<RestartReport>
{
    public void Configure(EntityTypeBuilder<RestartReport> builder)
    {
        builder.ToTable("restart_reports");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Method).HasConversion<string>().HasMaxLength(16).IsRequired();

        // One report per cycle: a retried report is the same cycle.
        builder.HasIndex(r => new { r.HostId, r.RequiredAtUtc }).IsUnique();

        builder.HasOne<Host>()
            .WithMany()
            .HasForeignKey(r => r.HostId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
