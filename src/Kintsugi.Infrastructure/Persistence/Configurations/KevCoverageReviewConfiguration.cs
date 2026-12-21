using Kintsugi.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public sealed class KevCoverageReviewConfiguration : IEntityTypeConfiguration<KevCoverageReview>
{
    public void Configure(EntityTypeBuilder<KevCoverageReview> builder)
    {
        builder.ToTable("kev_coverage_review");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.SyncedAtUtc).IsConcurrencyToken();
        builder.Property(r => r.GapsJson).HasColumnType("jsonb");
    }
}
