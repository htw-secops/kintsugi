using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class LocationSettingsConfiguration : IEntityTypeConfiguration<LocationSettings>
{
    public void Configure(EntityTypeBuilder<LocationSettings> builder)
    {
        builder.ToTable("location_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Enabled).IsRequired();
        builder.Property(s => s.IntervalMinutes).IsRequired();
        builder.Property(s => s.RetentionDays).IsRequired();
    }
}
