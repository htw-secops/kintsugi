using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostLocationConfiguration : IEntityTypeConfiguration<HostLocation>
{
    public void Configure(EntityTypeBuilder<HostLocation> builder)
    {
        builder.ToTable("host_locations");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Source).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(l => l.Trigger).HasConversion<string>().HasMaxLength(16).IsRequired();

        // One reading per host and moment: a batch re-sent after a timeout is the same readings. Also the index the
        // "latest per host" and the one-day history queries read, so there is no "last location" column on Host.
        builder.HasIndex(l => new { l.HostId, l.CapturedUtc }).IsUnique();
        // The pruner deletes by capture time alone.
        builder.HasIndex(l => l.CapturedUtc);

        builder.HasOne<Host>()
            .WithMany()
            .HasForeignKey(l => l.HostId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
