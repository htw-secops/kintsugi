using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class CveTreatmentConfiguration : IEntityTypeConfiguration<CveTreatment>
{
    public void Configure(EntityTypeBuilder<CveTreatment> builder)
    {
        builder.ToTable("cve_treatments");

        builder.HasKey(t => t.Id);

        builder.Property(t => t.CveId).IsRequired().HasMaxLength(32);
        builder.Property(t => t.Owner).IsRequired().HasMaxLength(CveTreatment.MaxOwnerLength);
        builder.Property(t => t.InterimControl).HasMaxLength(CveTreatment.MaxInterimControlLength);
        builder.Property(t => t.UpdatedBy).IsRequired().HasMaxLength(CveTreatment.MaxUpdatedByLength);

        // One per CVE. A second would only disagree with the first about who answers for it.
        builder.HasIndex(t => t.CveId).IsUnique();
    }
}
