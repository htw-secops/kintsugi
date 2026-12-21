using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class OsvAdvisoryConfiguration : IEntityTypeConfiguration<OsvAdvisory>
{
    public void Configure(EntityTypeBuilder<OsvAdvisory> builder)
    {
        builder.ToTable("osv_advisories");

        builder.HasKey(a => a.Id);

        builder.Property(a => a.OsvId).IsRequired().HasMaxLength(128);
        // A distribution advisory can cover hundreds of CVEs. Store the complete list so a
        // large advisory cannot roll back the rest of its package batch or lose later KEVs.
        builder.Property(a => a.CveIds).IsRequired().HasColumnType("text");

        // A v3.1 base vector is 44 characters; temporal and environmental metrics can follow it.
        builder.Property(a => a.CvssVector).HasMaxLength(255);

        builder.Ignore(a => a.Cves);

        builder.HasIndex(a => a.OsvId).IsUnique();
    }
}
