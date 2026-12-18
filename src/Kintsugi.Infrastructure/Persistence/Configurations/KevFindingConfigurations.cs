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
        builder.Property(f => f.FoundUtc);
        builder.Property(f => f.Product).HasMaxLength(HostKevFinding.MaxFieldLength);
        builder.Property(f => f.InstalledVersion).HasMaxLength(64);
        builder.Property(f => f.FixedVersion).HasMaxLength(64);
        builder.Property(f => f.AppKey).HasMaxLength(16);
        builder.Property(f => f.ExprtRating).HasMaxLength(16);
        builder.Property(f => f.State).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.HasIndex(f => new { f.Source, f.FindingId }).IsUnique();
        builder.HasIndex(f => f.HostId);
        builder.HasOne<Host>().WithMany().HasForeignKey(f => f.HostId).OnDelete(DeleteBehavior.Cascade);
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
        builder.Property(e => e.Cve).HasMaxLength(HostKevFinding.MaxFieldLength).IsRequired();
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
        builder.ToTable("kev_exposure_refresh");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.SyncedAtUtc).IsConcurrencyToken();
    }
}
