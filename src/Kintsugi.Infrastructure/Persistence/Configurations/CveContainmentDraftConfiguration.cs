using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class CveContainmentDraftConfiguration : IEntityTypeConfiguration<CveContainmentDraft>
{
    public void Configure(EntityTypeBuilder<CveContainmentDraft> builder)
    {
        builder.ToTable("cve_containment_drafts");

        builder.HasKey(d => d.Id);

        builder.Property(d => d.CveId).IsRequired().HasMaxLength(32);
        builder.Property(d => d.Steps).HasJsonList();
        builder.Property(d => d.Sources).HasJsonList();
        builder.Property(d => d.Model).HasMaxLength(128);
        builder.Property(d => d.LastError).HasMaxLength(300);

        // One draft per CVE: a new draft replaces the old one.
        builder.HasIndex(d => d.CveId).IsUnique();
    }
}
