using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class WarrantySettingsConfiguration : IEntityTypeConfiguration<WarrantySettings>
{
    public void Configure(EntityTypeBuilder<WarrantySettings> builder)
    {
        builder.ToTable("warranty_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.HpClientId).HasMaxLength(WarrantySettings.MaxIdLength);
        builder.Property(s => s.HpClientSecret).HasMaxLength(WarrantySettings.MaxSecretLength);
        builder.Property(s => s.SurfaceTenantId).HasMaxLength(WarrantySettings.MaxIdLength);
        builder.Property(s => s.SurfaceClientId).HasMaxLength(WarrantySettings.MaxIdLength);
        builder.Property(s => s.SurfaceClientSecret).HasMaxLength(WarrantySettings.MaxSecretLength);
        builder.Property(s => s.SurfaceSubscriptionKey).HasMaxLength(WarrantySettings.MaxSecretLength);
        builder.Property(s => s.LastRunSummary).HasMaxLength(WarrantySettings.MaxTextLength);
        builder.Property(s => s.LastError).HasMaxLength(WarrantySettings.MaxTextLength);
        builder.Ignore(s => s.IsHpConfigured);
        builder.Ignore(s => s.IsSurfaceConfigured);
        builder.Ignore(s => s.IsSnipeItConfigured);
        builder.Property(s => s.SnipeItUrl).HasMaxLength(WarrantySettings.MaxUrlLength);
        builder.Property(s => s.SnipeItToken).HasMaxLength(4000);
    }
}
