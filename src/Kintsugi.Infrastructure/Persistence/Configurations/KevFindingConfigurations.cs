using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostKevFindingConfiguration : IEntityTypeConfiguration<HostKevFinding>
{
    public void Configure(EntityTypeBuilder<HostKevFinding> builder)
    {
        builder.ToTable("host_kev_findings");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Source).HasMaxLength(HostKevFinding.MaxFieldLength).IsRequired();
        builder.Property(f => f.FindingId).HasMaxLength(HostKevFinding.MaxFieldLength).IsRequired();
        builder.Property(f => f.Cve).HasMaxLength(HostKevFinding.MaxFieldLength).IsRequired();
        builder.Property(f => f.Kb).HasMaxLength(16);
        builder.Property(f => f.Remediation).HasMaxLength(HostKevFinding.MaxTextLength);
        builder.Property(f => f.DeviceId).HasMaxLength(HostKevFinding.MaxFieldLength);
        builder.Property(f => f.SourceHostname).HasMaxLength(HostKevFinding.MaxFieldLength);
        builder.Property(f => f.Product).HasMaxLength(HostKevFinding.MaxFieldLength);
        builder.Property(f => f.InstalledVersion).HasMaxLength(64);
        builder.Property(f => f.FixedVersion).HasMaxLength(64);
        builder.Property(f => f.AppKey).HasMaxLength(16);
        builder.Property(f => f.State).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.HasIndex(f => new { f.Source, f.FindingId }).IsUnique();
        builder.HasIndex(f => f.HostId);
        builder.HasOne<Host>().WithMany().HasForeignKey(f => f.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class FalconSettingsConfiguration : IEntityTypeConfiguration<FalconSettings>
{
    public void Configure(EntityTypeBuilder<FalconSettings> builder)
    {
        builder.ToTable("falcon_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.ClientId).HasMaxLength(128);
        builder.Property(s => s.ClientSecret).HasMaxLength(256);
        builder.Property(s => s.ApiBaseUrl).HasMaxLength(256);
        builder.Property(s => s.GraceHours).HasDefaultValue(FalconSettings.DefaultGraceHours);
        builder.Property(s => s.BrowserUpdateAppKeys).HasMaxLength(64).HasDefaultValue("");
        builder.Ignore(s => s.BrowserUpdateApps);
        builder.Property(s => s.LastSyncStatus).HasMaxLength(16);
        builder.Property(s => s.LastError).HasMaxLength(FalconSettings.MaxErrorLength);
        builder.Ignore(s => s.IsConfigured);
    }
}
