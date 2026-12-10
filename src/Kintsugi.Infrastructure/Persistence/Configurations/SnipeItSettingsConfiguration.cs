using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class SnipeItSettingsConfiguration : IEntityTypeConfiguration<SnipeItSettings>
{
    public void Configure(EntityTypeBuilder<SnipeItSettings> builder)
    {
        builder.ToTable("snipe_it_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Url).HasMaxLength(SnipeItSettings.MaxUrlLength);
        builder.Property(s => s.Token).HasMaxLength(SnipeItSettings.MaxTokenLength);
        builder.Property(s => s.FieldMapJson).HasColumnType("text").IsRequired();
        builder.Property(s => s.TabletPatternsJson).HasColumnType("text").IsRequired();
        // The last run's report, plan included: bounded by SnipeItSync's caps, not by the column.
        builder.Property(s => s.LastRunJson).HasColumnType("text");
        builder.Property(s => s.MonitorTagPrefix).HasMaxLength(SnipeItSettings.MaxMonitorTagPrefixLength);
        builder.Property(s => s.MonitorUserColumn).HasMaxLength(SnipeItSettings.MaxColumnLength);
        builder.Property(s => s.OfficeNetworksJson).HasColumnType("text").IsRequired().HasDefaultValue("[]");
        builder.Ignore(s => s.IsConnected);
        builder.Ignore(s => s.OfficeNetworks);
        builder.Ignore(s => s.MonitorsConfigured);
        builder.Ignore(s => s.FieldMap);
        builder.Ignore(s => s.TabletPatterns);
    }
}
