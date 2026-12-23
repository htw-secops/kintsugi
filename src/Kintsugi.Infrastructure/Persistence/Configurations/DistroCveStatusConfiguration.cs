using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class DistroCveStatusConfiguration : IEntityTypeConfiguration<DistroCveStatus>
{
    public void Configure(EntityTypeBuilder<DistroCveStatus> builder)
    {
        builder.ToTable("distro_cve_statuses");
        builder.HasKey(s => s.Id);

        builder.Property(s => s.CveId).IsRequired().HasMaxLength(32);
        builder.Property(s => s.Distro).IsRequired().HasMaxLength(32);
        builder.Property(s => s.Release).IsRequired().HasMaxLength(32);
        builder.Property(s => s.SourcePackage).IsRequired().HasMaxLength(255);
        builder.Property(s => s.Status).IsRequired().HasMaxLength(32);
        builder.Property(s => s.FixedVersion).HasMaxLength(128);
        builder.Property(s => s.Pocket).HasMaxLength(32);
        builder.Ignore(s => s.IsEsm);

        builder.HasIndex(s => new { s.CveId, s.Distro, s.Release, s.SourcePackage }).IsUnique();
    }
}
