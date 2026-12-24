using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence;

public class ApplicationDbContext : DbContext, IUnitOfWork
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options)
    {
    }

    public DbSet<Host> Hosts => Set<Host>();
    public DbSet<Patch> Patches => Set<Patch>();
    public DbSet<PatchDeployment> PatchDeployments => Set<PatchDeployment>();
    public DbSet<PatchFailure> PatchFailures => Set<PatchFailure>();
    public DbSet<ForcedPatchRun> ForcedPatchRuns => Set<ForcedPatchRun>();
    public DbSet<Baseline> Baselines => Set<Baseline>();
    public DbSet<BaselineVersion> BaselineVersions => Set<BaselineVersion>();
    public DbSet<HostBaselineItemState> HostBaselineItemStates => Set<HostBaselineItemState>();
    public DbSet<HostUpdateDownload> HostUpdateDownloads => Set<HostUpdateDownload>();
    public DbSet<HostUpdateHistoryEntry> HostUpdateHistory => Set<HostUpdateHistoryEntry>();
    public DbSet<BitLockerRecoveryKey> BitLockerRecoveryKeys => Set<BitLockerRecoveryKey>();
    public DbSet<BitLockerKeyReveal> BitLockerKeyReveals => Set<BitLockerKeyReveal>();
    public DbSet<HostSecurityAgent> HostSecurityAgents => Set<HostSecurityAgent>();
    public DbSet<HostSecurityAgentDeviceId> HostSecurityAgentDeviceIds => Set<HostSecurityAgentDeviceId>();
    public DbSet<SoftwareInventoryReceipt> SoftwareInventoryReceipts => Set<SoftwareInventoryReceipt>();
    public DbSet<KevExposureRefresh> KevExposureRefreshes => Set<KevExposureRefresh>();
    public DbSet<KevCoverageReview> KevCoverageReviews => Set<KevCoverageReview>();
    public DbSet<KevDeviceClock> KevDeviceClocks => Set<KevDeviceClock>();
    public DbSet<HostKevExposure> HostKevExposures => Set<HostKevExposure>();
    public DbSet<FalconSettings> FalconSettings => Set<FalconSettings>();
    public DbSet<FalconDevice> FalconDevices => Set<FalconDevice>();
    public DbSet<SnipeItAssetSnapshot> SnipeItAssets => Set<SnipeItAssetSnapshot>();
    public DbSet<SecurityAgentInstallPolicy> SecurityAgentInstallPolicies => Set<SecurityAgentInstallPolicy>();
    public DbSet<SecurityAgentInstaller> SecurityAgentInstallers => Set<SecurityAgentInstaller>();
    public DbSet<SecurityAgentInstallJob> SecurityAgentInstallJobs => Set<SecurityAgentInstallJob>();
    public DbSet<FalconTagPolicy> FalconTagPolicies => Set<FalconTagPolicy>();
    public DbSet<HostFalconTag> HostFalconTags => Set<HostFalconTag>();
    public DbSet<FalconRepairRoute> FalconRepairRoutes => Set<FalconRepairRoute>();
    public DbSet<HostFact> HostFacts => Set<HostFact>();
    public DbSet<OutlookSignatureSourceSettings> OutlookSignatureSourceSettings => Set<OutlookSignatureSourceSettings>();
    public DbSet<PersonSignature> PersonSignatures => Set<PersonSignature>();
    public DbSet<AssetRegisterSettings> AssetRegisterSettings => Set<AssetRegisterSettings>();
    public DbSet<AssetRecord> AssetRecords => Set<AssetRecord>();
    public DbSet<HostPersonResolution> HostPersonResolutions => Set<HostPersonResolution>();
    public DbSet<HostEvent> HostEvents => Set<HostEvent>();
    public DbSet<LogCollection> LogCollections => Set<LogCollection>();
    public DbSet<DeviceInvestigation> DeviceInvestigations => Set<DeviceInvestigation>();
    public DbSet<DeviceInvestigationSettings> DeviceInvestigationSettings => Set<DeviceInvestigationSettings>();
    public DbSet<KpiSnapshot> KpiSnapshots => Set<KpiSnapshot>();
    public DbSet<HostActivitySettings> HostActivitySettings => Set<HostActivitySettings>();
    public DbSet<KevBacklogSnapshot> KevBacklogSnapshots => Set<KevBacklogSnapshot>();
    public DbSet<RemediationTaskState> RemediationTaskStates => Set<RemediationTaskState>();
    public DbSet<RemediationCheck> RemediationChecks => Set<RemediationCheck>();
    public DbSet<WindowsPatchBaseline> WindowsPatchBaselines => Set<WindowsPatchBaseline>();
    public DbSet<InstalledApplication> InstalledApplications => Set<InstalledApplication>();
    public DbSet<AiAgentSettings> AiAgentSettings => Set<AiAgentSettings>();
    public DbSet<AiBudgetSettings> AiBudgetSettings => Set<AiBudgetSettings>();
    public DbSet<AiUsageRecord> AiUsage => Set<AiUsageRecord>();
    public DbSet<AiConnection> AiConnections => Set<AiConnection>();
    public DbSet<AiFeatureRoute> AiFeatureRoutes => Set<AiFeatureRoute>();
    public DbSet<Kintsugi.Infrastructure.Ai.AiCatalogCacheEntry> AiCatalogCache => Set<Kintsugi.Infrastructure.Ai.AiCatalogCacheEntry>();
    public DbSet<UpgradePath> UpgradePaths => Set<UpgradePath>();
    public DbSet<PatchingPolicySettings> PatchingPolicySettings => Set<PatchingPolicySettings>();
    public DbSet<RestartPolicySettings> RestartPolicySettings => Set<RestartPolicySettings>();
    public DbSet<RestartDepartmentRule> RestartDepartmentRules => Set<RestartDepartmentRule>();
    public DbSet<RestartReport> RestartReports => Set<RestartReport>();
    public DbSet<LocationSettings> LocationSettings => Set<LocationSettings>();
    public DbSet<HostLocation> HostLocations => Set<HostLocation>();
    public DbSet<AgentPackage> AgentPackages => Set<AgentPackage>();
    public DbSet<AuthenticationSettings> AuthenticationSettings => Set<AuthenticationSettings>();
    public DbSet<AuditSettings> AuditSettings => Set<AuditSettings>();
    public DbSet<ApprovedScript> ApprovedScripts => Set<ApprovedScript>();
    public DbSet<ServerWrittenScript> ServerWrittenScripts => Set<ServerWrittenScript>();
    public DbSet<ManagedApplication> ManagedApplications => Set<ManagedApplication>();
    public DbSet<ManagedOwner> ManagedOwners => Set<ManagedOwner>();
    public DbSet<SoftwareTitle> SoftwareTitles => Set<SoftwareTitle>();
    public DbSet<ScriptSecret> ScriptSecrets => Set<ScriptSecret>();
    public DbSet<Printer> Printers => Set<Printer>();
    public DbSet<PrinterDriverPackage> PrinterDriverPackages => Set<PrinterDriverPackage>();
    public DbSet<HostPrinterState> HostPrinterStates => Set<HostPrinterState>();
    public DbSet<PrinterSettings> PrinterSettings => Set<PrinterSettings>();
    public DbSet<WifiNetwork> WifiNetworks => Set<WifiNetwork>();
    public DbSet<HostWifiState> HostWifiStates => Set<HostWifiState>();
    public DbSet<GitHubSettings> GitHubSettings => Set<GitHubSettings>();
    public DbSet<VantaSettings> VantaSettings => Set<VantaSettings>();
    public DbSet<WarrantySettings> WarrantySettings => Set<WarrantySettings>();
    public DbSet<SnipeItSettings> SnipeItSettings => Set<SnipeItSettings>();
    public DbSet<RemoteControlSession> RemoteControlSessions => Set<RemoteControlSession>();
    public DbSet<VulnerabilitySettings> VulnerabilitySettings => Set<VulnerabilitySettings>();

    public DbSet<AppearanceSettings> AppearanceSettings => Set<AppearanceSettings>();
    public DbSet<CpeMapping> CpeMappings => Set<CpeMapping>();
    public DbSet<Vulnerability> Vulnerabilities => Set<Vulnerability>();

    public DbSet<CveContainmentDraft> CveContainmentDrafts => Set<CveContainmentDraft>();
    public DbSet<CpeAssessment> CpeAssessments => Set<CpeAssessment>();
    public DbSet<VulnerabilityMatch> VulnerabilityMatches => Set<VulnerabilityMatch>();
    public DbSet<CveNotAffected> CveNotAffected => Set<CveNotAffected>();
    public DbSet<CveTreatment> CveTreatments => Set<CveTreatment>();
    // Linux operating-system packages, deliberately their own table rather than a flag on
    // InstalledApplications — see InstalledPackage on why that separation is the design.
    public DbSet<InstalledPackage> InstalledPackages => Set<InstalledPackage>();
    public DbSet<PackageAssessment> PackageAssessments => Set<PackageAssessment>();
    public DbSet<PackageVulnerabilityMatch> PackageVulnerabilityMatches => Set<PackageVulnerabilityMatch>();
    public DbSet<DistroCveStatus> DistroCveStatuses => Set<DistroCveStatus>();
    public DbSet<HostPackageDependants> HostPackageDependants => Set<HostPackageDependants>();
    public DbSet<OsvAdvisory> OsvAdvisories => Set<OsvAdvisory>();

    public void DiscardChanges() => ChangeTracker.Clear();

    public bool IsUniqueViolation(Exception exception) =>
        exception is DbUpdateException { InnerException: Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } };

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("patching");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }
}
