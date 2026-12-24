using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Horizon.Queries.GetHorizonFleet;
using Kintsugi.Application.Vulnerabilities.Queries.GetKevCoverageGaps;
using Kintsugi.Application.ScriptApproval;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Infrastructure.AgentPackages;
using Kintsugi.Infrastructure.ScriptApproval;
using Kintsugi.Infrastructure.Ai;
using Kintsugi.Infrastructure.CheckIn;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;
using Kintsugi.Infrastructure.Security;
using Kintsugi.Infrastructure.Storage;
using Kintsugi.Infrastructure.Ai.Engine;
using Kintsugi.Infrastructure.GitHubApp;
using Kintsugi.Infrastructure.AssetRegister;
using Kintsugi.Infrastructure.OutlookSignatures;
using Kintsugi.Infrastructure.Vanta;
using Kintsugi.Infrastructure.Vulnerabilities;
using Kintsugi.Infrastructure.FalconTagging;
using Kintsugi.Infrastructure.SecurityAgentInstall;
using Kintsugi.Application.SecurityAgentInstall;

namespace Kintsugi.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Database")
            ?? throw new InvalidOperationException("Connection string 'Database' was not found.");

        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history", "patching")));

        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<IHostRepository, HostRepository>();
        services.AddScoped<IHorizonFleetReader, HorizonFleetReader>();
        services.AddScoped<IPatchRepository, PatchRepository>();
        services.AddScoped<IPatchDeploymentRepository, PatchDeploymentRepository>();
        services.AddScoped<IPatchFailureRepository, PatchFailureRepository>();
        services.AddScoped<IForcedPatchRunRepository, ForcedPatchRunRepository>();
        services.AddScoped<ICveContainmentDraftRepository, CveContainmentDraftRepository>();
        services.AddScoped<IBaselineRepository, BaselineRepository>();
        services.AddScoped<IHostEventRepository, HostEventRepository>();
        services.AddScoped<IHostUpdateDownloadRepository, HostUpdateDownloadRepository>();
        services.AddScoped<IHostUpdateHistoryRepository, HostUpdateHistoryRepository>();
        services.AddScoped<Kintsugi.Application.UpdateHistory.UpdateHistoryFailureSync>();
        services.AddScoped<IBitLockerKeyRepository, BitLockerKeyRepository>();
        services.AddSingleton<IBitLockerKeyProtector, Kintsugi.Infrastructure.Security.DataProtectionBitLockerKeyProtector>();
        services.AddScoped<ISecurityAgentRepository, SecurityAgentRepository>();
        services.AddSingleton<ISecurityAgentExpectations, SecurityAgentExpectations>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IKevExposureRepository, KevExposureRepository>();
        services.AddScoped<ICveTreatmentRepository, CveTreatmentRepository>();
        services.AddScoped<IKevCoverageGapReader, KevCoverageGapReader>();
        services.AddSingleton<IKevRefreshPublisher, KevRefreshPublisher>();
        services.AddHttpClient(Kintsugi.Infrastructure.EndOfLife.EndOfLifeCatalog.ClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<IEndOfLifeCatalog, Kintsugi.Infrastructure.EndOfLife.EndOfLifeCatalog>();
        services.AddScoped<IFalconSettingsRepository, FalconSettingsRepository>();
        // Installing a missing security agent. Another tool is one more AddScoped<ISecurityAgentInstallProvider, ...> line.
        services.AddScoped<ISecurityAgentInstallRepository, SecurityAgentInstallRepository>();
        services.AddScoped<SecurityAgentInstallPlanner>();
        services.AddHttpClient<FalconSecurityAgentInstallProvider>(client => client.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        services.AddScoped<ISecurityAgentInstallProvider>(sp => sp.GetRequiredService<FalconSecurityAgentInstallProvider>());
        // Tagging a host in Falcon while it is behind on patches (off until an administrator turns it on).
        services.AddScoped<IFalconTagRepository, FalconTagRepository>();
        services.AddHttpClient<IFalconHostTagger, FalconHostTagger>(client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        // IP-1320: CrowdStrike's own device list (read-only) and the held snapshots of it and of Snipe-IT's assets.
        services.AddScoped<IFalconDeviceRepository, FalconDeviceRepository>();
        services.AddScoped<ISnipeItAssetSnapshotRepository, SnipeItAssetSnapshotRepository>();
        services.AddHttpClient<IFalconDeviceSource, Kintsugi.Infrastructure.FalconDevices.FalconDeviceSource>(client => client.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        // The CrowdStrike repair route (IP-1342): started only by an administrator's click, never against anything it did not make.
        services.AddScoped<IFalconRepairRouteRepository, FalconRepairRouteRepository>();
        services.AddHttpClient<IFalconRepairRouteClient, Kintsugi.Infrastructure.FalconRepair.FalconRepairRouteClient>(client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        services.AddScoped<ILogCollectionRepository, LogCollectionRepository>();
        services.AddScoped<IDeviceInvestigationRepository, DeviceInvestigationRepository>();
        services.AddScoped<IKpiSnapshotRepository, KpiSnapshotRepository>();
        services.AddScoped<IKevBacklogSnapshotRepository, KevBacklogSnapshotRepository>();
        services.AddScoped<IRemediationRepository, RemediationRepository>();
        services.AddScoped<IHostActivitySettingsRepository, HostActivitySettingsRepository>();
        services.AddScoped<IWindowsPatchBaselineRepository, WindowsPatchBaselineRepository>();
        services.AddScoped<IInstalledApplicationRepository, InstalledApplicationRepository>();
        services.AddScoped<IAiAgentSettingsRepository, AiAgentSettingsRepository>();
        services.AddScoped<IUpgradePathRepository, UpgradePathRepository>();
        services.AddScoped<IPatchingPolicySettingsRepository, PatchingPolicySettingsRepository>();
        services.AddScoped<IRestartPolicyRepository, RestartPolicyRepository>();
        services.AddScoped<IRestartReportRepository, RestartReportRepository>();
        services.AddScoped<ILocationSettingsRepository, LocationSettingsRepository>();
        services.AddScoped<IHostLocationRepository, HostLocationRepository>();
        services.AddScoped<IAgentPackageRepository, AgentPackageRepository>();
        services.AddScoped<IApprovedScriptRepository, ApprovedScriptRepository>();
        services.AddScoped<IServerWrittenScriptRepository, ServerWrittenScriptRepository>();
        services.AddScoped<IManagedApplicationRepository, ManagedApplicationRepository>();
        services.AddScoped<ISoftwareTitleRepository, SoftwareTitleRepository>();
        services.AddScoped<IScriptSecretRepository, ScriptSecretRepository>();
        services.AddScoped<IPrinterRepository, PrinterRepository>();
        services.AddScoped<IWifiNetworkRepository, WifiNetworkRepository>();
        services.AddScoped<IGitHubSettingsRepository, GitHubSettingsRepository>();
        // Scoped, and read per call by every GitHub client — see GitHubSettings for why none of them
        // may capture these values in a constructor any more.
        services.AddScoped<IGitHubSettingsProvider, GitHubSettingsProvider>();
        // The GitHub App that, once installed, replaces both stored tokens. The token cache is a
        // singleton beside a transient typed client for the reason VantaAccessTokenProvider is: every
        // consumer reads through the scoped provider above per call, and minting on each of those
        // would spend a GitHub round trip on every page load.
        services.AddHttpClient<IGitHubAppClient, GitHubAppClient>();
        services.AddSingleton<GitHubAppTokenProvider>();
        services.AddScoped<IAuthenticationSettingsRepository, AuthenticationSettingsRepository>();
        services.AddScoped<IAuditSettingsRepository, AuditSettingsRepository>();
        services.AddScoped<IAiUsageRepository, AiUsageRepository>();
        // A singleton because its callers are not request-scoped; it opens a scope per call.
        services.AddSingleton<IAiBudgetService, AiBudgetService>();
        services.AddScoped<IVantaSettingsRepository, VantaSettingsRepository>();
        services.AddScoped<IRemoteControlSessionRepository, RemoteControlSessionRepository>();
        // Scoped and read per call, for the same reason IGitHubSettingsProvider is: these values are
        // edited on a settings page while the process runs.
        services.AddScoped<IVantaSettingsProvider, VantaSettingsProvider>();
        services.AddScoped<IVulnerabilitySettingsRepository, VulnerabilitySettingsRepository>();
        services.AddScoped<IAppearanceSettingsRepository, AppearanceSettingsRepository>();
        // Managed Outlook signatures: the source settings, the copies, and the hourly pull's client. The
        // ID-token cache is a singleton for the reason GoogleCloudAccessTokenProvider is one. The client
        // never follows a redirect and its logging redacts header values, so the bearer token reaches the
        // configured https address and nothing else — see OutlookSignatureSourceClient.
        services.AddScoped<IOutlookSignatureSourceSettingsRepository, OutlookSignatureSourceSettingsRepository>();
        services.AddScoped<IPersonSignatureRepository, PersonSignatureRepository>();
        services.AddSingleton<IGoogleIdTokenProvider, GoogleIdTokenProvider>();
        services.AddHttpClient<IOutlookSignatureSourceClient, OutlookSignatureSourceClient>(client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        // The asset register (IP-1011): settings, the per-serial records, and the hourly pull's client, held to the
        // same rules as the signature source's (no redirects, redacted headers) — see IdTokenJsonFetch.
        services.AddScoped<IAssetRegisterSettingsRepository, AssetRegisterSettingsRepository>();
        services.AddScoped<IAssetRecordRepository, AssetRecordRepository>();
        services.AddHttpClient<IAssetRegisterClient, AssetRegisterClient>(client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        // Warranty lookups from the manufacturers (see WarrantySettings). Header values are redacted from the
        // client logs because the token requests carry the client secret.
        services.AddScoped<IWarrantySettingsRepository, WarrantySettingsRepository>();
        services.AddHttpClient<IHpWarrantyClient, Kintsugi.Infrastructure.Warranties.HpWarrantyClient>().RedactLoggedHeaders(_ => true);
        services.AddHttpClient<ISurfaceWarrantyClient, Kintsugi.Infrastructure.Warranties.SurfaceWarrantyClient>(
                client => client.Timeout = TimeSpan.FromMinutes(2))
            .RedactLoggedHeaders(_ => true);
        // Snipe-IT (IP-1136): one connection (SnipeItSettings) read by the asset sync and the warranty lookup, and one
        // pacer shared by both, as a singleton, because Snipe's rate limit counts this server's address, not a client.
        services.AddScoped<ISnipeItSettingsRepository, SnipeItSettingsRepository>();
        services.AddSingleton<Kintsugi.Infrastructure.SnipeIt.SnipeItPacer>();
        services.AddHttpClient<ISnipeItClient, Kintsugi.Infrastructure.SnipeIt.SnipeItClient>(client => client.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        services.AddHttpClient<ISnipeItWarrantyClient, Kintsugi.Infrastructure.Warranties.SnipeItWarrantyClient>(
                client => client.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        services.AddScoped<IVulnerabilitySettingsProvider, VulnerabilitySettingsProvider>();
        services.AddScoped<IVulnerabilityRepository, VulnerabilityRepository>();
        services.AddScoped<IDistroCveStatusRepository, DistroCveStatusRepository>();
        services.AddScoped<IHostPackageDependantsRepository, HostPackageDependantsRepository>();
        services.AddScoped<IInstalledPackageRepository, InstalledPackageRepository>();
        services.AddSingleton<IAgentPackageStorage, AgentPackageFileStorage>();
        services.AddSingleton<IAgentPackageArchiveRewriter, AgentPackageArchiveRewriter>();
        // The upstream client builds come from — see GitHubAgentPackageSourceClient and the
        // Clients page's "Refresh clients" button.
        services.AddHttpClient<IAgentPackageSourceClient, GitHubAgentPackageSourceClient>();
        // Kintsugi's copy of App Installer for hosts whose Store cannot update winget. The bundle is over 200 MB,
        // so the client's own timeout is sized for that download; the release lookup has its own 30 seconds.
        services.AddHttpClient<IAppInstallerMirror, Kintsugi.Infrastructure.AppInstaller.AppInstallerMirror>(
            client => client.Timeout = TimeSpan.FromMinutes(30));
        // Kintsugi's copies of the Windows 11 ISO for in-place repair installs. No timeout on the client (the mirror's
        // DownloadDeadline bounds a 7 GB download instead) and no automatic redirects: the mirror follows them itself,
        // only to Microsoft's ISO hosts (WindowsRepairMediaRules.AllowedHosts).
        services.AddHttpClient<IWindowsRepairMedia, Kintsugi.Infrastructure.WindowsRepairMedia.WindowsRepairMediaMirror>(
                client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        // Where the winget script can still fetch an MSI winget no longer lists (see RetiredWingetInstallerLookup).
        // Every call it makes has its own 30 seconds; this only bounds a lookup's worst case.
        services.AddHttpClient<IRetiredWingetInstallerLookup, Kintsugi.Infrastructure.AppInstaller.RetiredWingetInstallerLookup>(
            client => client.Timeout = TimeSpan.FromMinutes(2));
        // The two halves of the script-approval round trip. Separate HttpClients because only the
        // publisher is given the write token (see ScriptApprovalRepository.TokenConfigurationKey) —
        // the reader needs no credential at all for a public repository, and sharing one client
        // would hand it the write scope for nothing.
        services.AddHttpClient<IScriptApprovalSourceClient, GitHubScriptApprovalSourceClient>();
        services.AddHttpClient<IScriptApprovalPublisher, GitHubScriptApprovalPublisher>();
        services.AddHttpClient<IOllamaModelsClient, OllamaModelsClient>();
        // The AI engine: one adapter per wire protocol, Kintsugi's own web tools, and the loop that
        // drives them — what every provider but the two agents (Goose, the Claude Agent SDK) now
        // runs through. See AiEngine and the "AI providers" section of src/CLAUDE.md.
        services.AddScoped<IAiConnectionRepository, AiConnectionRepository>();
        services.AddScoped<IAiFeatureRouteRepository, AiFeatureRouteRepository>();
        services.AddScoped<IAiProviderSettingsResolver, AiProviderSettingsResolver>();
        // Singletons with caches of their own: an hourly Google Cloud token, and one hardened
        // HttpClient whose connect callback refuses non-public addresses (SafeWebFetcher).
        services.AddSingleton<GoogleCloudAccessTokenProvider>();
        services.AddSingleton<SafeWebFetcher>();
        services.AddHttpClient<AiHttp>();
        services.AddHttpClient<WebSearchClient>();
        services.AddTransient<IAiProtocolAdapter, OpenAiChatCompletionsAdapter>();
        services.AddTransient<IAiProtocolAdapter, OpenAiResponsesAdapter>();
        services.AddTransient<IAiProtocolAdapter, AnthropicAdapter>();
        services.AddTransient<IAiProtocolAdapter, GoogleAdapter>();
        services.AddTransient<IAiProtocolAdapter, OllamaAdapter>();
        services.AddTransient<AiEngine>();
        services.AddTransient<IAiConnectionProbe>(sp => sp.GetRequiredService<AiEngine>());
        services.AddHttpClient<IAiModelCatalog, ModelsDevCatalog>();
        services.AddHttpClient<IUpgradePathResearchClient, AiUpgradePathResearchClient>();
        // The same object under a second interface, not a second registration of the type: it is
        // where the per-provider dispatch lives, and a separate instance would mean a separate
        // HttpClient for one extra prompt. See ICpeSuggestionClient on why the concern is split
        // even though the implementation is shared.
        services.AddScoped<ICpeSuggestionClient>(sp => (AiUpgradePathResearchClient)sp.GetRequiredService<IUpgradePathResearchClient>());
        services.AddScoped<IFailureClassificationClient>(sp => (AiUpgradePathResearchClient)sp.GetRequiredService<IUpgradePathResearchClient>());
        services.AddScoped<IDeviceInvestigationClient>(sp => (AiUpgradePathResearchClient)sp.GetRequiredService<IUpgradePathResearchClient>());
        services.AddScoped<IContainmentAdviceClient>(sp => (AiUpgradePathResearchClient)sp.GetRequiredService<IUpgradePathResearchClient>());
        // No redirects: a webhook that redirects is not one, and following it would send the message somewhere else.
        services.AddHttpClient<IChatWebhookClient, Kintsugi.Infrastructure.Notifications.ChatWebhookClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            // The address is the credential, and the framework's request logging writes a request's path to the log.
            .RemoveAllLoggers();
        // The makers' BIOS catalogs, read by the device report. The cache is a singleton so a day's answers survive the
        // typed client, which is transient.
        services.AddSingleton<Kintsugi.Infrastructure.Firmware.FirmwareCatalogCache>();
        services.AddHttpClient<IFirmwareCatalog, Kintsugi.Infrastructure.Firmware.FirmwareCatalogClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Kintsugi");
        });
        // Kintsugi's copies of HP's BIOS packages for the repair ladder's maker BIOS step. No timeout on the client (the
        // mirror's DownloadDeadline bounds a download) and no automatic redirects: the mirror follows them itself, only to
        // HP's hosts (MakerBiosRules.AllowedHosts).
        services.AddHttpClient<IMakerBiosPackages, Kintsugi.Infrastructure.Firmware.MakerBiosMirror>(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Kintsugi");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        // The Vanta sync. Its access token is held by a *singleton* alongside the typed client
        // rather than inside it, because Vanta permits one active token per application and revokes
        // the previous one whenever a new one is issued — two components each holding their own
        // would spend a sync invalidating each other. See VantaAccessTokenProvider.
        services.AddHttpClient<IVantaSyncClient, VantaSyncClient>();
        services.AddSingleton<VantaAccessTokenProvider>();
        // CISA's KEV catalogue: one public JSON document, no key, no paging.
        services.AddHttpClient<IKevCatalogClient, KevCatalogClient>();
        // VulnCheck's KEV catalogue: optional, needs VULNCHECK_API_TOKEN, and never follows a redirect so the token cannot
        // be sent anywhere but the one fixed address.
        services.AddHttpClient<IVulnCheckKevClient, VulnCheckKevClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        // The NVD 2.0 API. Its rate limiter is a *singleton* beside the typed client, for the same
        // shape of reason VantaAccessTokenProvider is one: NVD counts requests per source address
        // over a rolling window, so the allowance belongs to the server rather than to a scope.
        // Two components each keeping their own tally would each stay under the limit and together
        // sail past it — and NVD answers that with 403s that read like an authentication failure.
        services.AddHttpClient<INvdClient, NvdClient>();
        services.AddHttpClient<INvdKevClient, NvdClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(_ => true);
        services.AddMemoryCache();
        services.AddSingleton<WindowsKevDocumentCache>();
        services.AddHttpClient<IWindowsKevClient, WindowsKevClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<OfficeKevClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<WingetCatalogueClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<KevEvidenceStore>();
        services.AddScoped<IAutomaticPatchGuard, AutomaticPatchGuard>();
        services.AddSingleton<NvdRateLimiter>();
        services.AddSingleton<NvdSupplementRotation>();
        // OSV, for Linux distribution packages. Deliberately not behind NvdRateLimiter: that
        // limiter exists for NVD's per-address window, and OSV publishes no key and no limit.
        services.AddHttpClient<IOsvClient, OsvClient>();
        // Ubuntu's own verdict on a CVE (IP-1341), because OSV only lists the fixes Ubuntu shipped.
        services.AddHttpClient<IUbuntuCveClient, UbuntuCveClient>();
        services.AddScoped<IGooseCliClient, GooseCliClient>();
        services.AddScoped<IClaudeAgentSdkClient, ClaudeAgentSdkClient>();
        services.AddSingleton<ICaService, CaService>();
        services.AddSingleton<IArtifactSigningService, ArtifactSigningService>();
        services.AddSingleton<IScriptSignatureVerifier, ScriptSignatureVerifier>();
        services.AddSingleton<IAgentEnrollmentOptions, AgentEnrollmentOptions>();
        services.AddSingleton<IAgentApiOptions, AgentApiOptions>();
        services.AddSingleton<ICheckInLoadBalancer, CheckInLoadBalancer>();

        return services;
    }
}
