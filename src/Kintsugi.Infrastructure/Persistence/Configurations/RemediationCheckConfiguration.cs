using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class RemediationCheckConfiguration : IEntityTypeConfiguration<RemediationCheck>
{
    public void Configure(EntityTypeBuilder<RemediationCheck> builder)
    {
        builder.ToTable("remediation_checks");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.OpenTasksJson).IsRequired();
    }
}
