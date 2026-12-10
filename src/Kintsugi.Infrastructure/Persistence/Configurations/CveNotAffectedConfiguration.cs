using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class CveNotAffectedConfiguration : IEntityTypeConfiguration<CveNotAffected>
{
    public void Configure(EntityTypeBuilder<CveNotAffected> builder)
    {
        builder.ToTable("cve_not_affected");

        builder.HasKey(n => n.Id);

        builder.Property(n => n.CveId).IsRequired().HasMaxLength(32);
        builder.Property(n => n.Reason).IsRequired().HasMaxLength(CveNotAffected.MaxReasonLength);
        builder.Property(n => n.DecidedBy).IsRequired().HasMaxLength(CveNotAffected.MaxDecidedByLength);

        builder.HasOne<CpeMapping>()
            .WithMany()
            .HasForeignKey(n => n.CpeMappingId)
            // The decision is about that product; with the mapping gone there is nothing for it to correct.
            .OnDelete(DeleteBehavior.Cascade);

        // One decision per (product, CVE): a second would only disagree with the first about the reason.
        builder.HasIndex(n => new { n.CpeMappingId, n.CveId }).IsUnique();
    }
}
