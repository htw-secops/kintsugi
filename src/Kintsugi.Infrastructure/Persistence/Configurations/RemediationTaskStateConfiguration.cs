using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class RemediationTaskStateConfiguration : IEntityTypeConfiguration<RemediationTaskState>
{
    public void Configure(EntityTypeBuilder<RemediationTaskState> builder)
    {
        builder.ToTable("remediation_task_states");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Key).IsRequired().HasMaxLength(RemediationTaskState.MaxKeyLength);
        builder.HasIndex(s => s.Key).IsUnique();
        builder.Property(s => s.Title).IsRequired().HasMaxLength(RemediationTaskState.MaxTitleLength);
        builder.Property(s => s.Kind).IsRequired().HasMaxLength(RemediationTaskState.MaxKindLength);
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(s => s.Owner).HasMaxLength(RemediationTaskState.MaxOwnerLength);
    }
}
