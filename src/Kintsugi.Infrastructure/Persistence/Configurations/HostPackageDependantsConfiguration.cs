using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostPackageDependantsConfiguration : IEntityTypeConfiguration<HostPackageDependants>
{
    public void Configure(EntityTypeBuilder<HostPackageDependants> builder)
    {
        builder.ToTable("host_package_dependants");
        builder.HasKey(d => d.Id);

        builder.Property(d => d.SourcePackage).IsRequired().HasMaxLength(255);
        builder.Property(d => d.Dependants).HasColumnType("text[]");

        builder.HasOne<Host>().WithMany().HasForeignKey(d => d.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(d => new { d.HostId, d.SourcePackage }).IsUnique();
    }
}
