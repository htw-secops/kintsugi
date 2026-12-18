using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class KevBacklogSnapshotConfiguration : IEntityTypeConfiguration<KevBacklogSnapshot>
{
    public void Configure(EntityTypeBuilder<KevBacklogSnapshot> builder)
    {
        // A rolled-back API reads kev_backlog_snapshots without filtering the policy.
        builder.ToTable("native_kev_backlog_snapshots");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Basis).IsRequired().HasMaxLength(48);
        builder.Property(s => s.SnapshotDateUtc).IsRequired();
        builder.HasIndex(s => new { s.Basis, s.SnapshotDateUtc }).IsUnique();
        builder.Property(s => s.TopCveId).HasMaxLength(KevBacklogSnapshot.MaxCveIdLength);
    }
}
