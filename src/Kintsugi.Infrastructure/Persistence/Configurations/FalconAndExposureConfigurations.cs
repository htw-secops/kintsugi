using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public sealed class KevDeviceClockConfiguration : IEntityTypeConfiguration<KevDeviceClock>
{
    public void Configure(EntityTypeBuilder<KevDeviceClock> builder)
    {
        builder.ToTable("kev_device_clocks");
        builder.HasKey(c => new { c.DeviceKey, c.Cve });
        builder.Property(c => c.DeviceKey).HasMaxLength(64);
        builder.Property(c => c.Cve).HasMaxLength(128);
    }
}

public class HostKevExposureConfiguration : IEntityTypeConfiguration<HostKevExposure>
{
    public void Configure(EntityTypeBuilder<HostKevExposure> builder)
    {
        builder.ToTable("host_kev_exposures");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Product).HasMaxLength(512);
        builder.Property(e => e.InstalledVersion).HasMaxLength(512);
        builder.Property(e => e.ProductsJson).HasColumnType("jsonb");
        builder.Property(e => e.Cve).HasMaxLength(128).IsRequired();
        builder.HasIndex(e => new { e.HostId, e.Cve }).IsUnique();
        builder.HasOne<Host>().WithMany().HasForeignKey(e => e.HostId).OnDelete(DeleteBehavior.Cascade);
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
        // LastSuccessUtc needs no mapping: a nullable timestamp by convention.
        builder.Property(s => s.LastError).HasMaxLength(FalconSettings.MaxErrorLength);
        builder.Ignore(s => s.IsConfigured);
    }
}

public class FalconDeviceConfiguration : IEntityTypeConfiguration<FalconDevice>
{
    public void Configure(EntityTypeBuilder<FalconDevice> builder)
    {
        builder.ToTable("falcon_devices");
        builder.HasKey(d => d.DeviceId);
        builder.Property(d => d.DeviceId).HasMaxLength(FalconDevice.MaxTextLength);
        builder.Property(d => d.Hostname).HasMaxLength(FalconDevice.MaxTextLength);
        builder.Property(d => d.Serial).HasMaxLength(FalconDevice.MaxTextLength);
        builder.Property(d => d.Platform).HasMaxLength(FalconDevice.MaxTextLength);
        builder.Property(d => d.ProductType).HasMaxLength(FalconDevice.MaxTextLength);
        builder.Property(d => d.Containment).HasMaxLength(FalconDevice.MaxTextLength).IsRequired();
        builder.Property(d => d.AgentVersion).HasMaxLength(FalconDevice.MaxTextLength);
        builder.HasIndex(d => d.Serial);
    }
}

public class SnipeItAssetSnapshotConfiguration : IEntityTypeConfiguration<SnipeItAssetSnapshot>
{
    public void Configure(EntityTypeBuilder<SnipeItAssetSnapshot> builder)
    {
        builder.ToTable("snipe_it_assets");
        builder.HasKey(a => a.AssetId);
        builder.Property(a => a.AssetId).ValueGeneratedNever();
        builder.Property(a => a.Serial).HasMaxLength(SnipeItAssetSnapshot.MaxTextLength);
        builder.Property(a => a.AssetTag).HasMaxLength(SnipeItAssetSnapshot.MaxTextLength);
        builder.Property(a => a.ModelName).HasMaxLength(SnipeItAssetSnapshot.MaxTextLength);
        builder.Property(a => a.StatusName).HasMaxLength(SnipeItAssetSnapshot.MaxTextLength);
        builder.Property(a => a.StatusType).HasMaxLength(SnipeItAssetSnapshot.MaxTextLength);
        builder.HasIndex(a => a.Serial);
    }
}

public class SecurityAgentInstallPolicyConfiguration : IEntityTypeConfiguration<SecurityAgentInstallPolicy>
{
    public void Configure(EntityTypeBuilder<SecurityAgentInstallPolicy> builder)
    {
        builder.ToTable("security_agent_install_policy");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Provider).HasMaxLength(HostSecurityAgent.MaxProviderLength).IsRequired();
        builder.Property(p => p.MaxInstallsPerHour).HasDefaultValue(SecurityAgentInstallPolicy.DefaultMaxInstallsPerHour);
        builder.Property(p => p.PinnedVersionWindows).HasMaxLength(SecurityAgentInstallPolicy.MaxVersionLength);
        builder.Property(p => p.PinnedVersionMacOs).HasMaxLength(SecurityAgentInstallPolicy.MaxVersionLength);
        builder.Property(p => p.PinnedVersionLinux).HasMaxLength(SecurityAgentInstallPolicy.MaxVersionLength);
        builder.Property(p => p.ProvisioningToken).HasMaxLength(256);
        builder.Property(p => p.ExcludeTerms).HasMaxLength(SecurityAgentInstallPolicy.MaxTermsLength).IsRequired();
    }
}

public class SecurityAgentInstallerConfiguration : IEntityTypeConfiguration<SecurityAgentInstaller>
{
    public void Configure(EntityTypeBuilder<SecurityAgentInstaller> builder)
    {
        builder.ToTable("security_agent_installers");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Provider).HasMaxLength(HostSecurityAgent.MaxProviderLength).IsRequired();
        builder.Property(i => i.Platform).HasMaxLength(16).IsRequired();
        builder.Property(i => i.Version).HasMaxLength(SecurityAgentInstallPolicy.MaxVersionLength).IsRequired();
        builder.Property(i => i.Kind).HasMaxLength(8).IsRequired();
        builder.Property(i => i.FileName).HasMaxLength(SecurityAgentInstaller.MaxFieldLength).IsRequired();
        builder.Property(i => i.Sha256).HasMaxLength(64).IsRequired();
        builder.Property(i => i.RejectedReason).HasMaxLength(500);
        builder.HasIndex(i => new { i.Provider, i.Sha256 }).IsUnique();
    }
}

public class SecurityAgentInstallJobConfiguration : IEntityTypeConfiguration<SecurityAgentInstallJob>
{
    public void Configure(EntityTypeBuilder<SecurityAgentInstallJob> builder)
    {
        builder.ToTable("security_agent_install_jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Provider).HasMaxLength(HostSecurityAgent.MaxProviderLength).IsRequired();
        builder.Property(j => j.Platform).HasMaxLength(16).IsRequired();
        builder.Property(j => j.Version).HasMaxLength(SecurityAgentInstallPolicy.MaxVersionLength).IsRequired();
        builder.Property(j => j.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(j => j.Reason).HasMaxLength(SecurityAgentInstallJob.MaxReasonLength);
        builder.Property(j => j.Error).HasMaxLength(SecurityAgentInstallJob.MaxErrorLength);
        builder.Property(j => j.BypassReason).HasMaxLength(300);
        builder.HasIndex(j => new { j.HostId, j.CreatedAtUtc });
        builder.HasIndex(j => j.Status);
        // The job is the audit record, so it outlives nothing it should not: it goes with its host and with nothing else.
        builder.HasOne<Host>().WithMany().HasForeignKey(j => j.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class FalconTagPolicyConfiguration : IEntityTypeConfiguration<FalconTagPolicy>
{
    public void Configure(EntityTypeBuilder<FalconTagPolicy> builder)
    {
        builder.ToTable("falcon_tag_policy");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.ThresholdDays).HasDefaultValue(FalconTagPolicy.DefaultThresholdDays);
        builder.Property(p => p.MaxPercent).HasDefaultValue(FalconTagPolicy.DefaultMaxPercent);
        builder.Property(p => p.ConfirmCompliantHours).HasDefaultValue(FalconTagPolicy.DefaultConfirmCompliantHours);
        builder.Property(p => p.LastProblem).HasMaxLength(FalconTagPolicy.MaxMessageLength);
    }
}

public class HostFalconTagConfiguration : IEntityTypeConfiguration<HostFalconTag>
{
    public void Configure(EntityTypeBuilder<HostFalconTag> builder)
    {
        builder.ToTable("host_falcon_tags");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.TaggedDeviceId).HasMaxLength(HostFalconTag.MaxDeviceIdLength);
        builder.HasIndex(r => r.HostId).IsUnique();
    }
}

public sealed class KevExposureRefreshConfiguration : IEntityTypeConfiguration<KevExposureRefresh>
{
    public void Configure(EntityTypeBuilder<KevExposureRefresh> builder)
    {
        // Older writers leave this nullable marker untouched. Reject their whole
        // refresh transaction if it would move past a signed-copy generation.
        builder.ToTable("kev_exposure_refresh", table => table.HasCheckConstraint(
            "CK_kev_refresh_signed_user_copies",
            "\"SignedUserCopiesUtc\" IS NULL OR \"SignedUserCopiesUtc\" = \"SyncedAtUtc\""));
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(x => x.Coverage).HasConversion(
            c => System.Text.Json.JsonSerializer.Serialize(c, (System.Text.Json.JsonSerializerOptions?)null),
            json => System.Text.Json.JsonSerializer.Deserialize<KevCoverage>(json, (System.Text.Json.JsonSerializerOptions?)null))
            .HasColumnType("jsonb");
        builder.Property(r => r.SyncedAtUtc).IsConcurrencyToken();
    }
}
