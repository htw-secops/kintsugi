using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class AssetRegisterSettingsConfiguration : IEntityTypeConfiguration<AssetRegisterSettings>
{
    public void Configure(EntityTypeBuilder<AssetRegisterSettings> builder)
    {
        builder.ToTable("asset_register_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.EndpointUrl).HasMaxLength(AssetRegisterSettings.MaxUrlLength);
        builder.Property(s => s.HealthAudience).HasMaxLength(AssetRegisterSettings.MaxUrlLength);
        builder.Property(s => s.HealthCallers)
            .HasMaxLength(AssetRegisterSettings.MaxHealthCallers * (AssetRegisterSettings.MaxEmailLength + 1))
            .IsRequired()
            .HasDefaultValue(string.Empty);
        builder.Property(s => s.HorizonCallers)
            .HasMaxLength(AssetRegisterSettings.MaxHorizonCallers * (AssetRegisterSettings.MaxEmailLength + 1))
            .IsRequired()
            .HasDefaultValue(string.Empty);
        builder.Property(s => s.KevCallers)
            .HasMaxLength(AssetRegisterSettings.MaxKevCallers * (AssetRegisterSettings.MaxEmailLength + 1))
            .IsRequired()
            .HasDefaultValue(string.Empty);
        builder.Property(s => s.RemovalCallers)
            .HasMaxLength(AssetRegisterSettings.MaxRemovalCallers * (AssetRegisterSettings.MaxEmailLength + 1))
            .IsRequired()
            .HasDefaultValue(string.Empty);
        builder.Property(s => s.LastPullStatus).HasMaxLength(20);
        builder.Property(s => s.LastError).HasMaxLength(AssetRegisterSettings.MaxErrorLength);
        builder.Ignore(s => s.IsConfigured);
        builder.Ignore(s => s.TokenAudience);
        builder.Ignore(s => s.HealthCallerList);
        builder.Ignore(s => s.HorizonCallerList);
        builder.Ignore(s => s.KevCallerList);
        builder.Ignore(s => s.RemovalCallerList);
    }
}

public class AssetRecordConfiguration : IEntityTypeConfiguration<AssetRecord>
{
    public void Configure(EntityTypeBuilder<AssetRecord> builder)
    {
        builder.ToTable("asset_records");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.SerialNumber).HasMaxLength(AssetRecord.MaxSerialLength).IsRequired();
        builder.HasIndex(r => r.SerialNumber).IsUnique();
        foreach (var text in new[]
                 {
                     nameof(AssetRecord.AssetTag), nameof(AssetRecord.Status), nameof(AssetRecord.Site), nameof(AssetRecord.Office),
                     nameof(AssetRecord.OfficeLeaderShortName), nameof(AssetRecord.DeviceType),
                 })
        {
            builder.Property(text).HasMaxLength(AssetRecord.MaxTextLength);
        }

        builder.Property(r => r.AssetUrl).HasMaxLength(AssetRecord.MaxUrlLength);
        builder.Property(r => r.RegisterUrl).HasMaxLength(AssetRecord.MaxUrlLength);
        builder.Property(r => r.ChecksJson).IsRequired();
        builder.Property(r => r.WorkflowsJson).IsRequired();
        builder.Ignore(r => r.Checks);
        builder.Ignore(r => r.Workflows);
    }
}
