using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class ServerWrittenScriptConfiguration : IEntityTypeConfiguration<ServerWrittenScript>
{
    public void Configure(EntityTypeBuilder<ServerWrittenScript> builder)
    {
        builder.ToTable("server_written_scripts");

        builder.HasKey(s => s.Id);

        builder.Property(s => s.Sha256).HasMaxLength(64).IsRequired();
        // 32, matching upgrade_paths.Platform: the same PlatformBucket namespace.
        builder.Property(s => s.Platform).HasMaxLength(32).IsRequired();

        builder.HasIndex(s => s.Sha256).IsUnique();
    }
}
