using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Tests.Application.UpgradePaths;

/// <summary>
/// Covers the server-written upgrade scripts and the language mapping that decides which
/// interpreter validates and runs them. The scripts themselves aren't executed here — that would
/// need a live network and a real winget/choco — so what's asserted is the contract every consumer
/// depends on: the CLI shape, the absence of any baked-in package name (which is what lets one
/// human signature cover every application), and that a bash script never reaches a Windows bucket.
/// </summary>
public class UpgradeScriptTests
{
    /// <summary>One text per manager — the manager's own row included — so one entry each.</summary>
    public static TheoryData<string> AllScripts() => new()
    {
        HomebrewUpgradeScript.Build(),
        AppStoreUpgradeScript.Build(),
        WingetUpgradeScript.Build(),
        ChocolateyUpgradeScript.Build(),
        FlatpakUpgradeScript.Build(),
        SnapUpgradeScript.Build(),
    };

    [Theory]
    [MemberData(nameof(AllScripts))]
    public void EveryServerWrittenScript_ImplementsTheFullCliContract(string script)
    {
        // The same four tokens AiUpgradePathResearchClient.ValidateScriptAsync requires of an
        // AI-authored script — the agent and the server-side version check invoke both kinds
        // identically, so a server-written one has no licence to differ.
        Assert.Contains("--appName", script);
        Assert.Contains("--appId", script);
        Assert.Contains("--update-version", script);
        Assert.Contains("--update", script);
    }

    [Theory]
    [MemberData(nameof(AllScripts))]
    public void EveryServerWrittenScript_IsIdenticalAcrossApplications(string script)
    {
        // No application name or id is ever baked in — each is read from --appName/--appId at
        // runtime. That's what makes every row of a manager byte-identical, its own row included,
        // so one "Sign Script" review covers them all
        // (see IUpgradePathRepository.FindExistingSignatureForScriptAsync).
        Assert.DoesNotContain("Firefox", script);
        Assert.DoesNotContain("Mozilla", script);
    }

    [Fact]
    public void HomebrewScript_IsBash()
    {
        Assert.StartsWith("#!/bin/bash", HomebrewUpgradeScript.Build());
    }

    [Fact]
    public void HomebrewScript_LooksTheNameUpInLowercaseToo_BecauseTheBrewApiIsCaseSensitive()
    {
        // formulae.brew.sh/api/{formula,cask}/<token>.json is case-sensitive and every brew token is
        // lowercase, but a row's name doesn't have to be: PrepareUpgradePathScanQueryHandler groups
        // an application's variants case-insensitively, so one can settle on the display-cased
        // /Applications bundle name ("Nextcloud") instead of `brew list`'s token ("nextcloud"). Both
        // URLs then 404, LatestVersion stays null, updateAvailable is false and is_patchable is
        // false — the application silently never patches. Asserted here because the failure is
        // invisible: a null LatestVersion is indistinguishable from "no update available".
        var script = HomebrewUpgradeScript.Build();

        Assert.Contains("tr '[:upper:]' '[:lower:]'", script);
        // The name as given is still tried first, so a row already named by its own token is never
        // transformed on the way to a lookup that already worked.
        Assert.Contains("for candidate in \"$APP_NAME\"", script);
    }

    /// <summary>
    /// Homebrew is not a formula, so its own row used to get a second script. It no longer does: the
    /// Applications screen shows the manager's script once, on the "Homebrew" row, on behalf of every
    /// formula and cask nested under it, and that is only honest if the manager's bytes are its
    /// children's bytes. So one script serves every row and tells Homebrew's own apart at runtime by
    /// <c>--appName</c>, which is also what lets one signature cover Homebrew and everything it
    /// manages. See the remarks on <see cref="HomebrewUpgradeScript"/>.
    /// </summary>
    [Fact]
    public void HomebrewScript_TellsItsOwnRowApartAtRuntime_ByTheNameTheAgentReports()
    {
        var script = HomebrewUpgradeScript.Build();

        Assert.Equal(HomebrewUpgradeScript.Build(), script);

        // The branch is on the name the macOS agent reports Homebrew itself under
        // (system_info::HOMEBREW_NAME), compared case-insensitively because rows are matched that
        // way throughout (see UpgradePathRepository.GetAsync).
        Assert.Contains("is_homebrew_itself()", script);
        Assert.Contains("= \"homebrew\"", script);
        // Its version comes from GitHub's releases redirect — the formula API does not know it —
        // and, as CLAUDE.md records, with -fsS rather than -fsSL or the redirect is followed and the
        // variable reporting it is empty.
        Assert.Contains("https://github.com/Homebrew/brew/releases/latest", script);
        Assert.Contains("curl -fsS -o /dev/null -w '%{redirect_url}'", script);
        Assert.DoesNotContain("curl -fsSL -o /dev/null", script);
    }

    [Fact]
    public void HomebrewScript_UpgradesHomebrewItselfOnEveryUpdate_AndOnlyThatOnItsOwnRow()
    {
        var script = HomebrewUpgradeScript.Build();

        // `brew update` is Homebrew's own self-update as well as the index refresh, and it runs
        // unconditionally before the per-application upgrade — so every application upgrade brings
        // Homebrew along, and Homebrew's row needs nothing more.
        var update = script.IndexOf("\nbrew_update\n", StringComparison.Ordinal);
        var upgrade = script.IndexOf("brew upgrade \"$APP_NAME\"", StringComparison.Ordinal);
        Assert.True(update >= 0, "brew update must run on its own line");
        Assert.True(upgrade > update, "brew update must precede the per-application upgrade");

        // Never a blanket `brew upgrade`: that would patch every formula on the host from the
        // manager's row, approved or not. Each application has a row of its own for that.
        Assert.DoesNotContain("brew upgrade\n", script);
        Assert.DoesNotContain("brew update && brew upgrade\n", script);
    }

    [Fact]
    public void HomebrewScript_WaitsOutAnotherBrewUpdate_ButFailsOnAnythingElse()
    {
        var script = HomebrewUpgradeScript.Build();

        // A concurrent `brew update` (the user's own, a `brew autoupdate` job) holds Homebrew's lockf
        // and makes ours fail at once; that is retried, bounded. Any other failure is not.
        Assert.Contains("if output=$(brew update 2>&1); then", script);
        Assert.Contains("*\"process is already running\"*) ;;", script);
        Assert.Contains("*) return 1 ;;", script);
        Assert.Contains("sleep 30", script);
    }

    [Fact]
    public void AppStoreScript_IsBash()
    {
        Assert.StartsWith("#!/bin/bash", AppStoreUpgradeScript.Build());
    }

    /// <summary>
    /// The catalog's entry requirement, asserted at the source: --update-version runs on the API
    /// server, so it may only reach the network — never `mas`, which would need the store session of
    /// a Mac that is not this server. And it has to ask for the right platform: for an app sold as one
    /// purchase on iOS and macOS, <c>entity=macSoftware</c> answers with the iOS record (Pages 15.3
    /// when the Mac build was 15.3.1), so every such row would compare against another platform's
    /// release. <c>desktopSoftware</c> is what the App Store's own tooling asks for.
    /// </summary>
    [Fact]
    public void AppStoreScript_ChecksTheiTunesSearchApiOverHttp_ForTheMacRecordSpecifically()
    {
        var script = AppStoreUpgradeScript.Build();
        var code = CodeLines(script);

        Assert.Contains("https://itunes.apple.com/lookup?bundleId=${APP_ID}&entity=desktopSoftware", code);
        Assert.DoesNotContain("entity=macSoftware", code);
        Assert.DoesNotContain("\nmas ", code);
        // A miss is a 200 with an empty results array, so the count has to be checked or a stray
        // "version" elsewhere in the body would be read as the answer.
        Assert.Contains("\"resultCount\"", code);
    }

    /// <summary>
    /// The script's non-comment lines joined back together. The comments beside these calls exist
    /// precisely to name the flag or entity that must not appear, so an assertion over the whole
    /// text would trip on its own warning label.
    /// </summary>
    private static string CodeLines(string script) =>
        string.Join('\n', script.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    /// <summary>
    /// The App Store ships with macOS and is updated by <c>softwareupdate</c>, so its own row has no
    /// answerable version question. One script serves it and every application it manages (see
    /// <see cref="RecognizedPackageManager.BuildScript"/>) and tells the store's row apart at runtime
    /// by <c>--appName</c>, the name the macOS agent reports it under
    /// (<c>system_info::APP_STORE_NAME</c>).
    /// </summary>
    [Fact]
    public void AppStoreScript_TellsItsOwnRowApartAtRuntime_ByTheNameTheAgentReports()
    {
        var script = AppStoreUpgradeScript.Build();

        Assert.Contains("is_app_store_itself()", script);
        Assert.Contains("= \"app store\"", script);
    }

    /// <summary>
    /// --update runs as root from the daemon and reaches the console user's store session through
    /// <c>launchctl asuser</c> — the arrangement the spike proved from a real LaunchDaemon. Every
    /// piece here is load-bearing: <c>SUDO_UID</c> is what makes <c>mas</c> drop to the user for
    /// CommerceKit (bare root is refused outright), <c>--bundle</c> says --appId is a bundle identifier,
    /// and the binary is the agent's own root-owned copy, never Homebrew's.
    /// </summary>
    [Fact]
    public void AppStoreScript_UpdatesAsRoot_InsideTheConsoleUsersSession_WithTheAgentsOwnMas()
    {
        var code = CodeLines(AppStoreUpgradeScript.Build());

        Assert.Contains("launchctl asuser \"$console_uid\"", code);
        Assert.Contains("SUDO_UID=\"$console_uid\"", code);
        Assert.Contains("\"$MAS\" update --verbose --bundle \"$APP_ID\"", code);
        Assert.Contains("MAS=/usr/local/bin/kintsugi-mas", code);
        // A root daemon running a user-writable binary is root for that user, so ownership and mode
        // are checked, not just presence.
        Assert.Contains("stat -f '%u' \"$MAS\"", code);
        Assert.Contains("8#022", code);
        Assert.DoesNotContain("/opt/homebrew/bin/mas", code);
        Assert.DoesNotContain("sudo ", code);
    }

    /// <summary>
    /// A <c>mas update</c> that finds nothing to do exits 0 having printed nothing, and exit 0 is
    /// what makes the agent report the server's latest version as installed
    /// (<c>patch_cycle::run_patches</c>). So an empty result has to be a failure, or the next
    /// inventory contradicts a patch result the agent just sent.
    /// </summary>
    [Fact]
    public void AppStoreScript_TreatsASilentNoOpUpdateAsFailure()
    {
        var script = AppStoreUpgradeScript.Build();
        var updateMode = script.IndexOf("# --update mode", StringComparison.Ordinal);
        Assert.True(updateMode >= 0);
        var tail = CodeLines(script[updateMode..]);

        Assert.Contains("output=$(launchctl asuser", tail);
        Assert.Contains("if [ -z \"$output\" ]; then", tail);
        Assert.DoesNotContain("exit 0", tail);
    }

    [Theory]
    [MemberData(nameof(LinuxScripts))]
    public void LinuxScripts_AreBash(string script)
    {
        Assert.StartsWith("#!/bin/bash", script);
        Assert.DoesNotContain("Invoke-RestMethod", script);
    }

    public static TheoryData<string> LinuxScripts() => new()
    {
        FlatpakUpgradeScript.Build(),
        SnapUpgradeScript.Build(),
    };

    [Fact]
    public void FlatpakScript_ChecksFlathubOverHttp_SoTheVersionCheckCanRunOnTheApiServer()
    {
        var script = FlatpakUpgradeScript.Build();

        // The catalog's entry requirement, asserted at the source: --update-version runs on the API
        // server, so it may only reach the network. A `flatpak remote-info` here would answer about
        // the server rather than the managed host.
        Assert.Contains("flathub.org/api/v2/appstream/", script);
        Assert.DoesNotContain("remote-info", script);
    }

    [Fact]
    public void FlatpakScript_UpdatesTheSystemInstallation_NonInteractively()
    {
        var script = FlatpakUpgradeScript.Build();

        // --user installations belong to one person's home directory and this runs as root; the
        // agent never reports one (see system_info::scan_flatpak), so this must never try.
        Assert.Contains("flatpak update --system", script);
        Assert.Contains("--noninteractive", script);
        Assert.DoesNotContain("flatpak update --user", script);
    }

    /// <summary>
    /// Flatpak is not a Flatpak — it ships as a distribution package — so its own row needs different
    /// handling from every application it manages. One script serves both (see
    /// <see cref="RecognizedPackageManager.BuildScript"/>) and tells Flatpak's row apart at runtime by
    /// <c>--appName</c>, the name the Linux agent reports it under (<c>system_info::FLATPAK_NAME</c>).
    /// </summary>
    [Fact]
    public void FlatpakScript_TellsItsOwnRowApartAtRuntime_ByTheNameTheAgentReports()
    {
        var script = FlatpakUpgradeScript.Build();

        Assert.Contains("is_flatpak_itself()", script);
        Assert.Contains("= \"flatpak\"", script);
        // --appName has to be read for that, where it used to be discarded.
        Assert.Contains("--appName) APP_NAME=\"$2\"", script);
    }

    [Fact]
    public void FlatpakScript_UpgradesFlatpakItselfThroughTheDistributionsPackageManager_AndDoesNotAssumeApt()
    {
        var script = FlatpakUpgradeScript.Build();

        // Flatpak's own row has to work on whichever distribution the host runs.
        foreach (var manager in new[] { "apt-get", "dnf", "zypper", "pacman", "apk" })
        {
            Assert.Contains(manager, script);
        }
        Assert.Contains("DEBIAN_FRONTEND=noninteractive", script);
    }

    /// <summary>
    /// Flatpak's own row must not compare an upstream release against a distribution package.
    /// github.com/flatpak/flatpak publishes 1.18.x while Debian 12 ships 1.14.x, so a row sourcing
    /// its version upstream would read "update available" permanently, and its --update would exit 0
    /// every cycle having changed nothing — a patch that always succeeds and never does anything,
    /// which nothing downstream can tell apart from one that works. Declining to report a version
    /// leaves LatestVersion null, which makes updateAvailable false, which makes the agent skip it;
    /// flatpak is then patched by the OS-update path like any other distribution package.
    /// </summary>
    [Fact]
    public void FlatpakScript_DoesNotClaimAnUpstreamVersionForFlatpakItself_ItCannotActuallyInstall()
    {
        var script = FlatpakUpgradeScript.Build();

        Assert.DoesNotContain("github.com/flatpak/flatpak/releases", script);
        Assert.DoesNotContain("%{redirect_url}", script);
    }

    [Fact]
    public void SnapScript_ChecksTheSnapStoreOverHttp_WithTheHeaderItRequires()
    {
        var script = SnapUpgradeScript.Build();

        Assert.Contains("api.snapcraft.io/v2/snaps/info/", script);
        // The store rejects the request outright without this header, which would make every snap's
        // version check fail and leave LatestVersion null — and a null LatestVersion means nothing
        // on that platform ever patches.
        Assert.Contains("Snap-Device-Series: 16", script);
    }

    [Fact]
    public void SnapScript_PutsSnapBinOnThePath_BecauseASystemdServiceDoesNotHaveIt()
    {
        var script = SnapUpgradeScript.Build();

        Assert.Contains("/snap/bin", script);
        Assert.Contains("snap refresh", script);
    }

    /// <summary>
    /// IP-1339: a snap that is open fails `snap refresh` with "has running apps" (opentofu, kubectl and VS Code did).
    /// The script then refreshes once more with --ignore-running and exits with that command's code; every other
    /// failure keeps its own exit code, and a plain refresh is still tried first.
    /// </summary>
    [Fact]
    public void SnapScript_RefreshesAnOpenSnapOnceMoreWithIgnoreRunning()
    {
        var script = SnapUpgradeScript.Build();

        var plain = script.IndexOf("snap refresh \"$APP_ID\" 2>&1", StringComparison.Ordinal);
        var retry = script.IndexOf("exec snap refresh --ignore-running \"$APP_ID\"", StringComparison.Ordinal);
        Assert.True(plain > 0, "the plain refresh comes first");
        Assert.True(retry > plain, "--ignore-running is the retry, never the first try");
        Assert.Contains("*\"has running apps\"*)", script);
        Assert.Contains("exit \"$refresh_status\"", script);
    }

    /// <summary>
    /// snapd genuinely is a snap, published under the name "snapd" — the id the Linux agent reports
    /// its own row with — so its refresh is `snap refresh` with a different --appId and nothing more.
    /// Where Homebrew, winget and Flatpak branch at runtime to serve their own row from one text, Snap
    /// and Chocolatey have nothing to branch on.
    /// </summary>
    [Fact]
    public void SnapScript_NeedsNoBranchForSnapdsOwnRow_BecauseSnapdIsItselfASnap()
    {
        var script = SnapUpgradeScript.Build();

        Assert.DoesNotContain("snap refresh snapd", script);
        Assert.DoesNotContain("_itself", script);
    }

    [Theory]
    [InlineData(PackageManagerCatalog.Homebrew, "Homebrew", "firefox")]
    [InlineData(PackageManagerCatalog.AppStore, "App Store", "com.wireguard.macos")]
    [InlineData(PackageManagerCatalog.Winget, "winget", "Mozilla.Firefox")]
    [InlineData(PackageManagerCatalog.Chocolatey, "Chocolatey", "firefox")]
    [InlineData(PackageManagerCatalog.Flatpak, "Flatpak", "org.mozilla.firefox")]
    [InlineData(PackageManagerCatalog.Snap, "Snap", "firefox")]
    public void CurrentScriptFor_TheManagersOwnRow_IsTheSameTextAsAManagedRows(string managerName, string ownRow, string managedRow)
    {
        // How the Upgrade Scripts page notices that a signed row holds a script this build no longer
        // writes — and why a manager's own row and its applications collapse into one entry there.
        // The two share a bucket (a manager is its own manager) and used to be told apart by name;
        // now the *script* does that at runtime and the server writes one text for both, whatever the
        // casing of the row's name.
        Assert.True(PackageManagerCatalog.TryGet(managerName, out var manager));
        var bucket = PlatformBucket.ForPackageManager(managerName);

        Assert.Equal(manager.BuildScript(), PackageManagerCatalog.CurrentScriptFor(managedRow, bucket));
        Assert.Equal(manager.BuildScript(), PackageManagerCatalog.CurrentScriptFor(ownRow, bucket));
        Assert.Equal(manager.BuildScript(), PackageManagerCatalog.CurrentScriptFor(ownRow.ToUpperInvariant(), bucket));
    }

    [Theory]
    [InlineData(PlatformBucket.MacOs)]
    [InlineData(PlatformBucket.Windows)]
    [InlineData(PlatformBucket.Linux)]
    [InlineData(PlatformBucket.Generic)]
    [InlineData("pm:APT")]
    public void CurrentScriptFor_ARowThisServerWritesNoScriptFor_IsNull(string platform)
    {
        // An AI-researched script has no canonical current version to differ from, and neither does
        // an unrecognized manager's row — apt and friends are deliberately absent from the catalog.
        Assert.Null(PackageManagerCatalog.CurrentScriptFor("Firefox", platform));
    }

    [Theory]
    [MemberData(nameof(WindowsScripts))]
    public void WindowsScripts_AreNeverBash(string script)
    {
        // A bash script reaching a Windows host is precisely the failure the per-manager platform
        // bucket exists to prevent; asserting it at the source too means a copy-paste from the
        // Homebrew builder can't reintroduce it silently.
        Assert.DoesNotContain("#!/bin/bash", script);
        Assert.Contains("Set-StrictMode", script);
    }

    public static TheoryData<string> WindowsScripts() => new()
    {
        WingetUpgradeScript.Build(),
        ChocolateyUpgradeScript.Build(),
    };

    [Fact]
    public void WingetScript_UpgradesByExactId_SoAPartialMatchCannotUpgradeADifferentPackage()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("@('upgrade', '--exact', '--id', $AppId, '--source', $source", script);
        Assert.Contains("& $winget @arguments", script);
        // Every flag winget needs to run unattended — without them it blocks on a prompt no one
        // will ever see, and the patch cycle just hangs.
        Assert.Contains("--silent", script);
        Assert.Contains("--accept-package-agreements", script);
        Assert.Contains("--accept-source-agreements", script);
        Assert.Contains("--disable-interactivity", script);
    }

    /// <summary>
    /// The agent runs --update as SYSTEM, which has no <c>winget</c> on PATH (that one is a per-user
    /// App Execution Alias), so the script has to find the packaged binary the way the Windows
    /// agent's <c>system_info::find_packaged_winget</c> does — and must never fall back to the
    /// bare name first, or every winget row fails once the agent can see winget.
    /// </summary>
    [Fact]
    public void WingetScript_RunsThePackagedWinget_BecauseSystemHasNoWingetOnPath()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("function Resolve-Winget", script);
        Assert.Contains("Join-Path $env:ProgramFiles 'WindowsApps'", script);
        Assert.Contains(@"'^Microsoft\.DesktopAppInstaller_(\d+(?:\.\d+)*)_(x64|arm64)__8wekyb3d8bbwe$'", script);
        // A folder only counts when winget.exe is really in it, so a half-removed newest package
        // falls back to the next one rather than to PATH.
        Assert.Contains("Test-Path -LiteralPath $exe -PathType Leaf", script);
        Assert.Contains("$winget = Resolve-Winget", script);
        Assert.Contains("$lines = @(& $winget @arguments)", script);
        // The old PATH-only guard, which is what failed under SYSTEM.
        Assert.DoesNotContain("if (-not (Get-Command winget -ErrorAction SilentlyContinue))", script);
        // The packaged lookup comes before the PATH fallback.
        Assert.True(script.IndexOf("'WindowsApps'", StringComparison.Ordinal) < script.IndexOf("Get-Command winget", StringComparison.Ordinal));
    }

    /// <summary>
    /// winget is not a winget package under its own name — it ships inside App Installer — so its
    /// own row needs a different version source and a different id to upgrade. One script serves it
    /// and every package it manages (see <see cref="RecognizedPackageManager.BuildScript"/>), told
    /// apart at runtime by <c>--appName</c>, the name the Windows agent reports winget's row under
    /// (<c>system_info::WINGET_NAME</c>).
    /// </summary>
    [Fact]
    public void WingetScript_TellsItsOwnRowApartAtRuntime_ByTheNameTheAgentReports()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("function Test-IsWingetItself", script);
        Assert.Contains("$AppName -ieq 'winget'", script);
        Assert.Contains("https://github.com/microsoft/winget-cli/releases/latest", script);
        // winget's own row is repaired, never upgraded with winget (see the self-heal tests below),
        // and that happens before winget is looked for at all.
        Assert.Contains("$repair = @(Invoke-WingetSelfHeal)", script);
        Assert.DoesNotContain("$upgradeId", script);
        Assert.True(
            script.IndexOf("$repair = @(Invoke-WingetSelfHeal)", StringComparison.Ordinal)
                < script.IndexOf("$winget = Resolve-Winget", StringComparison.Ordinal),
            "the repair of winget's own row must not depend on finding a working winget");
        // Still one lookup path for every managed package: the manifest tree of winget-pkgs.
        Assert.Contains("repos/microsoft/winget-pkgs/contents", script);
    }

    /// <summary>
    /// Without <c>--source</c> winget also queries msstore, and an msstore failure then breaks
    /// upgrades that have nothing to do with the Store: on a host whose winget is too old to validate
    /// the current Store certificate, LibreOffice failed with 0x8A15005E.
    /// </summary>
    [Fact]
    public void WingetScript_UpgradesFromTheSourceThatOwnsTheId_AndOnlyAStoreIdGoesToMsstore()
    {
        var script = WingetUpgradeScript.Build();

        // The command takes its source from the id; msstore is never named in an upgrade line itself.
        var upgrades = script.Split('\n').Where(l => l.Contains("'upgrade', '--exact'", StringComparison.Ordinal)).ToList();
        Assert.Single(upgrades);
        Assert.All(upgrades, l => Assert.Contains("'--source', $source", l));
        Assert.All(upgrades, l => Assert.DoesNotContain("msstore", l));
        Assert.Contains("$source = Get-PackageSource -Id $AppId", script);
        Assert.Contains("return 'winget'", script);
    }

    /// <summary>
    /// An old winget cannot upgrade itself, and production hosts do not pull binaries from GitHub: App Installer
    /// comes only from the copy the host's own Kintsugi server serves, every file hash-checked and every package
    /// signature-checked before anything is installed, with the Microsoft Store as the fallback.
    /// </summary>
    [Fact]
    public void WingetScript_InstallsAppInstallerOnlyFromKintsugi_NeverFromGitHub()
    {
        var script = WingetUpgradeScript.Build();

        // The version that is really installed, and a minimum that is easy to find and edit.
        Assert.Contains("$MinimumAppInstallerVersion = [version] '1.27.0'", script);
        Assert.Contains("Get-AppxPackage -AllUsers -Name Microsoft.DesktopAppInstaller", script);

        // Only the release tag is read from GitHub, from the releases/latest redirect; no file is fetched from there.
        Assert.Contains("https://github.com/microsoft/winget-cli/releases/latest", script);
        Assert.DoesNotContain("browser_download_url", script);
        Assert.DoesNotContain("releases/download", script);
        Assert.DoesNotContain("expanded_assets", script);
        Assert.DoesNotContain("api.github.com/repos/microsoft/winget-cli", script);
        Assert.DoesNotContain("Add-AppxPackage ", script);

        // App Installer's files come from the agent's own server, and each file is hash-checked. The only other
        // download is a retired MSI from its vendor's address (Save-RetiredMsiFromKintsugi), which refuses GitHub.
        // A third reads winget-pkgs' folder page for its version names when the API is rate limited: text, saved nowhere.
        Assert.Equal(3, script.Split("Invoke-WebRequest", StringSplitOptions.None).Length - 1);
        Assert.Contains("https://github.com/microsoft/winget-pkgs/tree/master/$path", script);
        Assert.Contains("Invoke-WebRequest -UseBasicParsing -ErrorAction Stop -Uri $fields.url -OutFile $target", script);
        Assert.Contains("which this host never downloads from", script);
        Assert.Contains("Invoke-WebRequest -UseBasicParsing -ErrorAction Stop -Uri \"$server/api/agent-packages/app-installer/files/", script);
        Assert.Contains("-Uri \"$server/api/agent-packages/app-installer\"", script);
        Assert.Contains("(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ine [string] $file.sha256", script);

        // Nothing is provisioned before every package has been checked: the signature checks come first.
        var signed = script.IndexOf("foreach ($dependency in $dependencies) { Assert-MicrosoftSigned", StringComparison.Ordinal);
        var provisioned = script.IndexOf("Add-AppxProvisionedPackage", StringComparison.Ordinal);
        Assert.True(signed > 0 && provisioned > signed, "every package must be signature-checked before anything is provisioned");
        Assert.Contains("'(^|, )O=Microsoft Corporation(,|$)'", script);

        // Kintsugi's copy is tried before the Store, and the Store is still the fallback.
        Assert.True(
            script.IndexOf("if (Install-AppInstallerFromKintsugi -CliVersion $cli)", StringComparison.Ordinal)
            < script.IndexOf("$scan = Invoke-StoreUpdateScan", StringComparison.Ordinal));
    }

    /// <summary>
    /// SYSTEM on the affected hosts has no PowerShell Gallery registered, so a fix that needs
    /// <c>Install-Module</c> or the gallery-hosted repair cmdlet fails exactly where it is needed.
    /// </summary>
    [Fact]
    public void WingetScript_NeedsNoPowerShellGallery()
    {
        var script = WingetUpgradeScript.Build();

        Assert.DoesNotContain("Install-Module", script);
        Assert.DoesNotContain("Find-Module", script);
        Assert.DoesNotContain("Repair-WinGetPackageManager", script);
        Assert.DoesNotContain("Install-PackageProvider", script);
    }

    [Fact]
    public void WingetScript_ReportsABlockedNetworkAsItsOwnStatus_NotAsABrokenScript()
    {
        var script = WingetUpgradeScript.Build();

        // The prefix is the contract: it is what the server and a person can search for.
        Assert.Contains("Blocked: network / SSL inspection", script);
        Assert.Contains("function Test-NetworkOrTlsError", script);
        // Used for the one thing the script still reaches out for: the latest release tag.
        Assert.Contains("Write-Blocked 'reading the latest winget release'", script);
    }

    /// <summary>
    /// A host whose App Installer is behind asks the Store to deliver it and says what may be stopping
    /// the Store, but still fails: the scan only starts the work, so it is not a patched machine yet.
    /// </summary>
    [Fact]
    public void WingetScript_AsksTheStoreForAppInstaller_ButStaysFailedUntilCurrent()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("-MethodName UpdateScanMethod", script);
        Assert.Contains("$scan = Invoke-StoreUpdateScan", script);
        Assert.Contains("$blockers = @(Get-StoreUpdateBlockers)", script);
        Assert.Contains("this host stays failed until it is on the latest version.\")\n    return 1", script);
        Assert.DoesNotContain("Add-AppxPackage ", script);
    }

    /// <summary>
    /// The hint a person reads in the script's own error and the one the server shows beside a
    /// stored failure come from <see cref="ExitCodeHints.Known"/>, so they cannot differ.
    /// </summary>
    [Fact]
    public void WingetScript_ExplainsExitCodesInHex_FromTheSameTableTheServerUses()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("'0x8A15005E' = 'msstore certificate pinning failed: outdated winget or SSL inspection'", script);
        Assert.Contains("'0x80070057' = 'Invalid parameter: often an MSIX framework package or an app already current'", script);
        foreach (var known in ExitCodeHints.Known)
        {
            Assert.Contains($"'{ExitCodeHints.ToHex(known.Code)}' = '{known.Hint}'", script);
        }

        Assert.Contains("'0x{0:X8}' -f $Code", script);
        Assert.Contains("winget upgrade exited with $(Get-ExitCodeText $code)", script);
        // The bare decimal is gone from the message.
        Assert.DoesNotContain("winget upgrade exited with $code\"", script);
    }

    [Fact]
    public void HomebrewScript_ReportsTheResultOfTheLastAttempt_AndTrustsTheVersionOnDisk()
    {
        var script = HomebrewUpgradeScript.Build();

        // A bounded retry whose status is the last attempt's, not the first one's.
        Assert.Contains("upgrade_with_retries", script);
        Assert.Contains("HOMEBREW_CURL_RETRIES=3", script);
        Assert.Contains("local attempt=1 max=3", script);
        Assert.Contains("sleep $((attempt * 30))", script);

        // After a failure the installed version decides, compared as numbers.
        Assert.Contains("version_at_least \"$installed\" \"$TARGET\"", script);
        Assert.Contains("reporting success", script);
        Assert.Contains("brew list \"$kind\" --versions", script);
        Assert.Contains("CFBundleShortVersionString", script);
        Assert.Contains("/usr/libexec/PlistBuddy", script);
        // A brew success is never second-guessed: only a failure can be turned into a success.
        // IP-1212 adds only a report before that exit (report_stale_install), never a different status.
        Assert.Contains("report_stale_install || true\n  fi\n  exit 0\nfi", script);
    }

    [Fact]
    public void HomebrewScript_LeavesAnAppThatUpdatesItselfAloneWhenItIsAlreadyCurrent()
    {
        var script = HomebrewUpgradeScript.Build();

        Assert.Contains("cask_auto_updates", script);
        Assert.Contains("auto_updates", script);
        var check = script.IndexOf("is already current: the installed app is", StringComparison.Ordinal);
        var update = script.IndexOf("\nbrew_update\n", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < update, "the real version is compared before any brew command that could fail or fight the app's own updater");
    }

    [Fact]
    public void HomebrewScript_NeverWaitsForAPerson_AndClassifiesTheKnownFailures()
    {
        var script = HomebrewUpgradeScript.Build();

        // No prompt can be answered: stdin is closed and sudo's askpass fails at once.
        Assert.Contains("brew upgrade \"$APP_NAME\" </dev/null", script);
        Assert.Contains("NONINTERACTIVE=1", script);
        Assert.Contains("SUDO_ASKPASS", script);
        Assert.Contains("trap 'rm -f \"$ASKPASS\"' EXIT", script);

        Assert.Contains("Stale Caskroom artifact (check App Management permission)", script);
        Assert.Contains("Requires admin privileges", script);
        Assert.Contains("Wrong execution context", script);
        Assert.Contains("*\"already an App at\"*", script);
        Assert.Contains("*\"Running Homebrew as root\"*", script);
    }

    [Fact]
    public void HomebrewScript_IsValidBash()
    {
        var result = Bash(["-n", "/dev/stdin"], HomebrewUpgradeScript.Build());
        if (result is null)
        {
            return; // no bash on this machine: the other tests still pin the text
        }

        Assert.True(result.Value.ExitCode == 0, "bash -n: " + result.Value.Output);
    }

    [Theory]
    [InlineData("157.0.8103.79", "156.0.8078.80", true)] // the self-updated Chrome against Homebrew's stale record
    [InlineData("156.0.8078.80", "157.0.8103.79", false)]
    [InlineData("1.10.0", "1.9.0", true)] // numeric, not text, comparison
    [InlineData("1.9.0", "1.10.0", false)]
    [InlineData("3.50.0", "3.50.0", true)]
    [InlineData("3.50", "3.50.0", true)] // a missing part is zero
    [InlineData("3.50.0", "3.50.1", false)]
    [InlineData("1.2.3_1", "1.2.3", true)] // a formula revision suffix is not a component
    [InlineData("2026.1.3,1234", "2026.1.3", true)] // nor is a cask's ",<revision>"
    [InlineData("009.1", "9.1", true)] // leading zeros are not octal
    [InlineData("unknown", "1.0", false)] // an unreadable version proves nothing
    [InlineData("1.0", "", false)]
    public void HomebrewScript_ComparesVersionsAsNumbers(string installed, string target, bool expected)
    {
        var functions = Between(HomebrewUpgradeScript.Build(), "version_core() {", "# What brew knows about this name as a cask");
        var result = Bash(["-c", $"set -euo pipefail\n{functions}\nif version_at_least \"$1\" \"$2\"; then echo yes; else echo no; fi", "bash", installed, target], null);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(expected ? "yes" : "no", result.Value.Output.Trim());
    }

    [Theory]
    [InlineData("It seems there is already an App at '/opt/homebrew/Caskroom/google-chrome/156.0.8078.80/Google Chrome.app'.", "Stale Caskroom artifact (check App Management permission)")]
    [InlineData("Error: Running Homebrew as root is extremely dangerous and no longer supported.", "Wrong execution context: Homebrew will not run as root")]
    [InlineData("sudo: a password is required", "Requires admin privileges")]
    [InlineData("sudo: no tty present and no askpass program specified", "Requires admin privileges")]
    [InlineData("curl: (56) Recv failure: Operation timed out", "")] // transient: retried, not classified
    public void HomebrewScript_ClassifiesKnownFailures_AndLeavesTheRestToBeRetried(string output, string expected)
    {
        var functions = Between(HomebrewUpgradeScript.Build(), "classify_failure() {", "UPGRADE_REASON=\"\"");
        var result = Bash(["-c", $"set -euo pipefail\n{functions}\nclassify_failure \"$1\"", "bash", output], null);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(expected, result.Value.Output.Trim());
    }

    // brew pretty-prints `info --json=v2` over a hundred lines, with "app": [ on one line and the bundle name on the
    // next. The script collapses the newlines before it reads any of it; this is the shape it has to cope with.
    private const string PrettyCaskJson = """
        {
          "casks": [
            {
              "token": "google-chrome",
              "name": ["Google Chrome"],
              "auto_updates": true,
              "artifacts": [
                {
                  "app": [
                    "Google Chrome.app"
                  ]
                },
                {
                  "zap": [
                    {
                      "trash": ["~/Library/Caches/Google/Chrome"]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    [Fact]
    public void HomebrewScript_CollapsesTheJsonBrewPrintsOverManyLines_BeforeReadingIt()
    {
        var script = HomebrewUpgradeScript.Build();
        Assert.Contains("| tr -d '\\n\\r'", script);

        var functions = Between(script, "cask_auto_updates() {", "# CFBundleShortVersionString from the app's Info.plist");
        var result = Bash(["-c",
            "set -euo pipefail\nCASK_JSON=$(printf '%s' \"$1\" | tr -d '\\n\\r')\n" + functions + "\nif cask_auto_updates; then echo \"auto:$(cask_app_name)\"; else echo \"noauto:$(cask_app_name)\"; fi",
            "bash", PrettyCaskJson], null);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal("auto:Google Chrome.app", result.Value.Output.Trim());
    }

    [Fact]
    public void HomebrewScript_WithoutCollapsingTheNewlines_WouldNotFindTheBundle()
    {
        // The failure the review found, kept as a test of the test: with the JSON as brew prints it, the one-line
        // match finds nothing, which is exactly why the collapse has to stay.
        var functions = Between(HomebrewUpgradeScript.Build(), "cask_auto_updates() {", "# CFBundleShortVersionString from the app's Info.plist");
        var result = Bash(["-c", "set -euo pipefail\nCASK_JSON=\"$1\"\n" + functions + "\necho \"app:$(cask_app_name)\"", "bash", PrettyCaskJson], null);
        if (result is null)
        {
            return;
        }

        Assert.Equal("app:", result.Value.Output.Trim());
    }

    [Theory]
    // bundle version, bundle build, cask target, current?
    [InlineData("4.37.1", "170000", "4.37.1,178610", false)] // an older build of the same version is not current
    [InlineData("4.37.1", "178610", "4.37.1,178610", true)]
    [InlineData("4.37.1", "190000", "4.37.1,178610", true)]
    [InlineData("4.38.0", "100", "4.37.1,178610", true)] // a newer version needs no build comparison
    [InlineData("4.36.9", "999999", "4.37.1,178610", false)]
    [InlineData("4.37.1", "", "4.37.1,178610", true)] // no comparable build on the bundle: the version decides
    [InlineData("4.37.1", "170000", "4.37.1", true)] // the target carries no build
    [InlineData("4.37.1", "170000", "157.0.8103.79,abc", false)] // a revision suffix is not a build
    [InlineData("16.92", "", "16.92.24120731", false)] // a short bundle version is behind the cask's long one
    public void HomebrewScript_ComparesTheBuildToo_WhenTheCaskVersionCarriesOne(string bundleVersion, string bundleBuild, string target, bool expected)
    {
        var script = HomebrewUpgradeScript.Build();
        var functions = Between(script, "version_core() {", "# What brew knows about this name as a cask")
            + Between(script, "target_build() {", "# The version on this Mac");
        var result = Bash(["-c",
            "set -euo pipefail\nBV=\"$1\"; BB=\"$2\"\n" + functions
            + "\napp_bundle_version() { printf '%s' \"$BV\"; }\napp_bundle_build() { [ -n \"$BB\" ] && printf '%s' \"$BB\"; }\n"
            + "if bundle_is_current App.app \"$3\"; then echo yes; else echo no; fi",
            "bash", bundleVersion, bundleBuild, target], null);

        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(expected ? "yes" : "no", result.Value.Output.Trim());
    }

    // ---- the winget script's functions, run by a real PowerShell (skipped where there is no pwsh) ----

    private const string WingetHarnessPrelude = """
        Set-StrictMode -Version Latest
        $tokens = $null; $errs = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile('__SCRIPT__', [ref]$tokens, [ref]$errs)
        foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) { . ([scriptblock]::Create($f.Extent.Text)) }
        """;

    /// <summary>Loads every function of the generated winget script into a real pwsh and runs <paramref name="body"/>.
    /// Null when there is no pwsh on this machine.</summary>
    private static (int ExitCode, string Output)? WingetFunctions(string body)
    {
        var dir = Directory.CreateTempSubdirectory("kintsugi-winget-test-");
        try
        {
            var scriptPath = Path.Combine(dir.FullName, "winget.ps1");
            File.WriteAllText(scriptPath, WingetUpgradeScript.Build());
            var harnessPath = Path.Combine(dir.FullName, "harness.ps1");
            File.WriteAllText(harnessPath, WingetHarnessPrelude.Replace("__SCRIPT__", scriptPath, StringComparison.Ordinal) + "\n" + body);

            var info = new System.Diagnostics.ProcessStartInfo("pwsh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", harnessPath })
            {
                info.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(info)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            dir.Delete(true);
        }
    }

    /// <summary>
    /// PdfCraft 0.19.0's MSI defaults to a per-user install and refuses to upgrade the copy installed for
    /// every user (0x8A150049). The script retries with ALLUSERS=1 only on that code, and only for a
    /// product Windows Installer holds per-machine, so a working upgrade and an EXE installer are untouched.
    /// </summary>
    [Fact]
    public void WingetScript_RetriesAnMsiThatRefusedWithAllUsers_OnlyForAPerMachineInstall()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Equal(-1978335159, unchecked((int)0x8A150049));
        const string retryGate = "if ($code -eq -1978335159 -and (Test-PerMachineMsi -Name $AppName)) {";
        Assert.Contains(retryGate, script);
        var gate = script.IndexOf(retryGate, StringComparison.Ordinal);
        var retry = script.IndexOf("-Extra @('--custom', 'ALLUSERS=1')", StringComparison.Ordinal);
        Assert.True(gate >= 0 && retry > gate, "the ALLUSERS=1 retry must sit inside the 0x8A150049 gate");
        Assert.Equal(1, script.Split("--custom", StringSplitOptions.None).Length - 1);
        Assert.Contains(@"Installer\UserData\S-1-5-18\Products", script);
    }

    /// <summary>
    /// The script is signed once and run on every Windows host, so a syntax error fails every winget package at
    /// once; and Windows PowerShell 5.1 reads a script in the ANSI code page, so it must stay ASCII.
    /// </summary>
    [Fact]
    public void WingetScript_ParsesAndIsAscii()
    {
        Assert.All(WingetUpgradeScript.Build(), c => Assert.True(c < 128, $"non-ASCII character U+{(int)c:X4} in the winget script"));

        // The harness prelude has already parsed the script into $errs.
        var result = WingetFunctions("\"errors=$(@($errs).Count) $(@($errs) -join '; ')\"");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains("errors=0", result.Value.Output);
    }

    [Theory]
    // config.toml's api_base_url, the agent's environment override, expected server ("" = none)
    [InlineData("https://kintsugi.example.com:8443/", "", "https://kintsugi.example.com:8443")]
    [InlineData("https://kintsugi.example.com:8443", "https://override.example.com", "https://override.example.com")]
    [InlineData("http://kintsugi.example.com:8443", "", "")] // never over plain text
    [InlineData("", "", "")] // no config at all
    public void WingetScript_FindsTheServerTheWayTheAgentDoes(string configured, string environment, string expected)
    {
        var config = configured.Length == 0 ? "" : $"Set-Content -LiteralPath (Join-Path $dir 'config.toml') -Value @('# kintsugi-agent configuration', 'api_base_url = \"{configured}\"', 'enrollment_token = \"\"')";
        var result = WingetFunctions($$"""
            $env:ProgramData = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
            $dir = Join-Path $env:ProgramData 'Kintsugi/kintsugi-agent'
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
            {{config}}
            $env:PATCHING_AGENT_API_BASE_URL = '{{environment}}'
            "server=$(Get-KintsugiServer)"
            Remove-Item -LiteralPath $env:ProgramData -Recurse -Force
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal($"server={expected}", result.Value.Output.Trim());
    }

    /// <summary>
    /// LibreOffice reached Failed Updates as "winget upgrade exited with 0x8A150049" and nothing more. What the
    /// installer itself said, from winget's output and the installer log, now comes first, the last attempt's
    /// exit code wins, and progress noise and a successful engine run are left out.
    /// </summary>
    [Fact]
    public void WingetScript_PutsTheInstallersOwnErrorInTheFailure()
    {
        var result = WingetFunctions("""
            $installerLog = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N') + '.log')
            Set-Content -LiteralPath $installerLog -Encoding Unicode -Value @(
                '=== Logging started: 25/11/2026  08:37:51 ===',
                'Action start 8:37:59: InstallFiles.',
                'Error 1925. You do not have sufficient privileges to complete this installation for all users of the machine.',
                'Action ended 8:38:01: InstallFinalize. Return value 3.',
                'MainEngineThread is returning 0',
                'MainEngineThread is returning 1603')
            $script:WingetOutput = @(
                'Found LibreOffice [TheDocumentFoundation.LibreOffice] Version 26.8.3.1',
                '  ██████████████████████████████   352 MB /  352 MB',
                'Installer failed with exit code: 1618',
                'Starting package install...',
                'Installer failed with exit code: 1603')
            (Get-InstallerEvidence) -join "`n"
            "code=$(Get-InstallerExitCode)"
            Remove-Item -LiteralPath $installerLog -Force
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        Assert.Contains("Installer failed with exit code: 1603", output);
        Assert.Contains("Error 1925. You do not have sufficient privileges", output);
        Assert.Contains("InstallFinalize. Return value 3.", output);
        Assert.Contains("MainEngineThread is returning 1603", output);
        Assert.DoesNotContain("returning 0", output);
        Assert.DoesNotContain("352 MB", output);
        Assert.EndsWith("code=1603", output.Trim());
    }

    // Stand-ins for everything Repair-MissingMsiCache touches on a real host: winget (upgrade and download), the
    // uninstall-key read, the signature, the MSI's ProductCode and msiexec. Each test then changes one thing.
    private const string MissingMsiCacheHarness = """
        $AppName = 'LibreOffice 7.6.7.2'
        $AppId = 'TheDocumentFoundation.LibreOffice'
        $source = 'winget'
        $installerLog = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N') + '.log')
        Set-Content -LiteralPath $installerLog -Encoding Unicode -Value @(
            'MSI (s) (A4:2C) [08:38:00:120]: Product: LibreOffice 26.8.3.1 -- Error 1714. The older version of LibreOffice 26.8.3.1 cannot be removed. Contact your technical support group.  System Error 1612.',
            'MainEngineThread is returning 1603')
        $script:WingetOutput = @('Installer failed with exit code: 1603')
        $script:WingetLastExtra = @()
        $script:installed = @([pscustomobject]@{ ProductCode = '{39F7F98F-3A8C-43B4-B6C3-778FB442B040}'; DisplayVersion = '7.6.7.2' })
        function Get-InstalledMsiEntry { param([string] $Name) $script:installed }
        $script:downloadedName = 'LibreOffice_7.6.7.2_Win_x86-64.msi'
        $script:downloads = @()
        $script:downloadDir = $null
        function FakeWinget {
            if ($args[0] -eq 'download') {
                $script:downloads += ($args -join ' ')
                $script:downloadDir = $args[[array]::IndexOf($args, '--download-directory') + 1]
                Set-Content -LiteralPath (Join-Path $script:downloadDir $script:downloadedName) -Value 'msi'
                $global:LASTEXITCODE = 0
                'Installer downloaded'
            }
        }
        $winget = 'FakeWinget'
        $script:upgrades = 0
        function Invoke-WingetUpgrade { param([string[]] $Extra) $script:upgrades++; 0 }
        $script:signatureStatus = 'Valid'
        function Get-AuthenticodeSignature { [CmdletBinding()] param([string] $FilePath) [pscustomobject]@{ Status = $script:signatureStatus } }
        $script:msiProductCode = '{39f7f98f-3a8c-43b4-b6c3-778fb442b040}'
        function Get-MsiProductCode { param([string] $Path) $script:msiProductCode }
        $script:msiexec = @()
        function Invoke-Msiexec { param([string[]] $Arguments) $script:msiexec += ($Arguments -join ' '); 0 }
        $script:registeredName = $script:downloadedName
        function Get-RegisteredMsiPackageName { param([string] $ProductCode) $script:registeredName }
        # The installer source list (Add-MsiSource) is answered 5, access denied, unless a test says otherwise, so the
        # tests of the msiexec /fv route below it run that route as they always did.
        $script:MsiSourceProduct = $null; $script:MsiSourceFolder = $null; $script:MsiSourceWork = $null
        $script:sourceResult = 5
        $script:sourceAdds = @()
        function Add-MsiSource { param([string] $ProductCode, [string] $Folder) $script:sourceAdds += "$ProductCode in a folder holding $((Test-Path -LiteralPath (Join-Path $Folder $script:registeredName)))"; $script:sourceResult }
        """;

    /// <summary>
    /// LibreOffice 7.6.7.2 could not be upgraded because Windows Installer's cached copy of its MSI was gone (Error
    /// 1714, System Error 1612), so the major upgrade could never remove it. The script downloads that same version
    /// with winget, re-caches it with msiexec /fv only when its signature is valid and its ProductCode is the
    /// installed one, and then retries the upgrade once. Anything short of that re-caches nothing and retries nothing.
    /// </summary>
    [Theory]
    // what goes wrong, expected in the output
    [InlineData("", "code=0 upgrades=1 downloads=1 msiexec=/fv")]
    // Java 8 Update 491: winget's own uninstall of the previous version met the missing copy (0x8A150030).
    [InlineData("Set-Content -LiteralPath $installerLog -Value 'MainEngineThread is returning 1603'; $script:WingetOutput = @('Uninstall failed with exit code: 1612')", "code=0 upgrades=1 downloads=1 msiexec=/fv")]
    [InlineData("Set-Content -LiteralPath $installerLog -Value 'MainEngineThread is returning 1603'; $script:WingetOutput = @('Uninstall failed with exit code: 16120')", "code=1603 upgrades=0 downloads=0 msiexec= ")]
    [InlineData("$script:msiProductCode = '{00000000-0000-0000-0000-000000000000}'", "is product '{00000000-0000-0000-0000-000000000000}', not the installed")]
    [InlineData("$script:signatureStatus = 'HashMismatch'", "has no valid signature (status HashMismatch)")]
    [InlineData("$script:downloadedName = 'LibreOffice_7.6.7.2_Win_x86-64.exe'", "holds no .msi")]
    [InlineData("$script:downloadedName = 'LibreOffice_7.6.7.2.msix'", "holds no .msi")]
    [InlineData("$script:installed = @()", "0 Windows Installer products are installed under the name")]
    [InlineData("$source = 'msstore'", "is not a winget-source package")]
    [InlineData("Set-Content -LiteralPath $installerLog -Value 'Error 1714. The older version cannot be removed.'", "code=1603 upgrades=0 downloads=0 msiexec= ")]
    [InlineData("Remove-Item -LiteralPath $installerLog", "code=1603 upgrades=0 downloads=0 msiexec= ")]
    public void WingetScript_RecachesAMissingOldMsiOnlyWhenItChecksOut_ThenRetriesOnce(string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            {{mischief}}
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            "code=$code upgrades=$($script:upgrades) downloads=$($script:downloads.Count) msiexec=$($script:msiexec -join '|') "
            "leftover=$(if ($script:downloadDir) { Test-Path -LiteralPath $script:downloadDir } else { 'none' })"
            "download=$($script:downloads -join '|')"
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        Assert.Contains(expected, output);
        Assert.DoesNotContain("leftover=True", output);
        if (expected.StartsWith("code=0", StringComparison.Ordinal))
        {
            Assert.Contains(@"msiexec=/fv """, output);
            Assert.Contains(@"LibreOffice_7.6.7.2_Win_x86-64.msi"" /qn /norestart ", output);
            Assert.Contains("download=download --exact --id TheDocumentFoundation.LibreOffice --version 7.6.7.2 --source winget --download-directory ", output);
            Assert.Contains("leftover=False", output);
        }
        else
        {
            Assert.Contains("upgrades=0", output);
            Assert.Contains("msiexec= ", output);
        }
    }

    /// <summary>
    /// IP-1191: msiexec /fv re-runs the old product's install sequence, which failed LibreOffice 7.6.7.2 with 1603 (Error
    /// 1907, could not register a font). So the verified MSI's folder is first registered as an install source and the
    /// upgrade run again with no repair; /fv is only the fallback, when the upgrade still ends in 1612/1714 or the source
    /// cannot be registered. The download folder the source points at is always deleted, and the source cleared.
    /// </summary>
    [Theory]
    // The source is enough: one upgrade, no msiexec, nothing downloaded twice.
    [InlineData("$script:sourceResult = 0", "code=0 upgrades=1 downloads=1 msiexec= sources=1")]
    [InlineData("$script:sourceResult = 0", "route: installer source list")]
    [InlineData("$script:sourceResult = 0", "no msiexec /fv repair was needed")]
    // The upgrade still cannot remove the old version: the cache is repaired as before, then the upgrade is run again.
    [InlineData("$script:sourceResult = 0; function Invoke-WingetUpgrade { param([string[]] $Extra) $script:upgrades++; if ($script:upgrades -eq 1) { $script:WingetOutput = @('Installer failed with exit code: 1603', 'Error 1714. The older version cannot be removed.  System Error 1612.'); 1603 } else { 0 } }", "code=0 upgrades=2 downloads=2 msiexec=/fv")]
    [InlineData("$script:sourceResult = 0; function Invoke-WingetUpgrade { param([string[]] $Extra) $script:upgrades++; if ($script:upgrades -eq 1) { $script:WingetOutput = @('Installer failed with exit code: 1603', 'Error 1714. The older version cannot be removed.  System Error 1612.'); 1603 } else { 0 } }", "still cannot remove the old version after the source was added")]
    // Some other failure after the source: it is reported as it is, with no repair.
    [InlineData("$script:sourceResult = 0; function Invoke-WingetUpgrade { param([string[]] $Extra) $script:upgrades++; $script:WingetOutput = @('Installer failed with exit code: 1618'); 1618 }", "code=1618 upgrades=1 downloads=1 msiexec= sources=1")]
    // The source cannot be registered: the same verified MSI is repaired with /fv, with no second download.
    [InlineData("$script:sourceResult = 1316", "code=0 upgrades=1 downloads=1 msiexec=/fv")]
    [InlineData("$script:sourceResult = 1316", "could not be registered as an install source (Windows Installer answered 1316)")]
    public void WingetScript_RegistersTheOldMsiAsASourceBeforeRepairingItsCache(string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            {{mischief}}
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            "code=$code upgrades=$($script:upgrades) downloads=$($script:downloads.Count) msiexec=$($script:msiexec -join '|') sources=$($script:sourceAdds.Count)"
            "source=$($script:sourceAdds -join '|')"
            "leftover=$(if ($script:downloadDir) { Test-Path -LiteralPath $script:downloadDir } else { 'none' })"
            "cleared=$(if ($script:MsiSourceProduct) { 'no' } else { 'yes' })"
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        Assert.Contains(expected, output);
        Assert.DoesNotContain("leftover=True", output);
        Assert.Contains("cleared=yes", output);
        if (output.Contains("sources=1", StringComparison.Ordinal))
        {
            // Registered under the product's code, from a folder holding the MSI by the name Windows Installer registered.
            Assert.Contains("source={39F7F98F-3A8C-43B4-B6C3-778FB442B040} in a folder holding True", output);
        }
    }

    /// <summary>
    /// The MSI is re-cached under the file name Windows Installer registered for the product, or /fv fails with 1603.
    /// Three PCs' LibreOffice 7.6.7.2 came from a provisioning package as LibreOffice_7.6.7_Win_x86-64.msi, while the
    /// archive's copy is LibreOffice_7.6.7.2_Win_x86-64.msi; on a test PC the first failed exactly so and the renamed
    /// copy re-cached. The upgrade is then retried, and the download folder is still deleted.
    /// </summary>
    [Fact]
    public void WingetScript_ReCachesUnderTheRegisteredPackageName()
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            $script:registeredName = 'LibreOffice_7.6.7_Win_x86-64.msi'
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            "code=$code upgrades=$($script:upgrades) msiexec=$($script:msiexec -join '|')"
            "leftover=$(Test-Path -LiteralPath $script:downloadDir)"
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        var output = result.Value.Output;
        Assert.Contains("code=0 upgrades=1 msiexec=/fv ", output);
        Assert.Contains("renamed LibreOffice_7.6.7.2_Win_x86-64.msi to LibreOffice_7.6.7_Win_x86-64.msi", output);
        Assert.Contains(@"registered-name", output);
        Assert.Contains(@"LibreOffice_7.6.7_Win_x86-64.msi"" /qn /norestart ", output);
        Assert.Contains("leftover=False", output);
    }

    /// <summary>
    /// An MSI that the manifest ships inside a zip is unpacked and re-cached. DisplayLink Graphics 11.3.5139.0's winget
    /// installer is Synaptics' -MSI.zip holding "PublicSoftware - Displaylink\DisplayLink_Win10RS.msi", and winget's
    /// download leaves the zip as it is, so the re-cache reported "holds no .msi" on every cycle.
    /// </summary>
    [Fact]
    public void WingetScript_ReCachesAnMsiShippedInsideAZip()
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            $AppName = 'DisplayLink Graphics'
            $AppId = 'DisplayLink.GraphicsDriver'
            $script:installed = @([pscustomobject]@{ ProductCode = '{B066E7ED-6FC5-443E-A3B1-CE8696428E38}'; DisplayVersion = '11.3.5139.0' })
            $script:msiProductCode = '{B066E7ED-6FC5-443E-A3B1-CE8696428E38}'
            $script:registeredName = 'DisplayLink_Win10RS.msi'
            function FakeWinget {
                if ($args[0] -eq 'download') {
                    $script:downloads += ($args -join ' ')
                    $script:downloadDir = $args[[array]::IndexOf($args, '--download-directory') + 1]
                    $stage = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
                    New-Item -ItemType Directory -Path (Join-Path $stage 'PublicSoftware - Displaylink') -Force | Out-Null
                    Set-Content -LiteralPath (Join-Path $stage 'PublicSoftware - Displaylink/DisplayLink_Win10RS.msi') -Value 'msi'
                    Set-Content -LiteralPath (Join-Path $stage 'readme.txt') -Value 'text'
                    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath (Join-Path $script:downloadDir 'DisplayLink USB Graphics Software for Windows11.3 M0-MSI.zip')
                    Remove-Item -LiteralPath $stage -Recurse -Force
                    $global:LASTEXITCODE = 0
                    'Installer downloaded'
                }
            }
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            "code=$code upgrades=$($script:upgrades) msiexec=$($script:msiexec -join '|')"
            "leftover=$(Test-Path -LiteralPath $script:downloadDir)"
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        var output = result.Value.Output;
        Assert.Contains("code=0 upgrades=1 msiexec=/fv ", output);
        Assert.Contains(@"DisplayLink_Win10RS.msi"" /qn /norestart ", output);
        Assert.DoesNotContain("renamed", output);
        Assert.DoesNotContain("holds no .msi", output);
        Assert.Contains("leftover=False", output);
    }

    /// <summary>
    /// A re-cache that msiexec refuses says why: msiexec writes a verbose log, and its errors go to stderr ahead of the
    /// summary. Three PCs' LibreOffice 7.6.7.2 reported a bare "msiexec /fv exited with 1603" on every cycle, which
    /// nobody could act on. The upgrade is not retried, and the download folder (the log with it) is still deleted.
    /// </summary>
    [Fact]
    public void WingetScript_ARecacheMsiexecRefuses_ReportsWindowsInstallersOwnReason()
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            function Invoke-Msiexec {
                param([string[]] $Arguments)
                $script:msiexec += ($Arguments -join ' ')
                $log = $Arguments[[array]::IndexOf($Arguments, '/l*v') + 1].Trim('"')
                Set-Content -LiteralPath $log -Encoding Unicode -Value @(
                    'Action start 10:00:00: InstallFinalize.',
                    'MSI (s) (10:20) [10:00:01:000]: Product: LibreOffice 7.6.7.2 -- Error 1316. The specified account already exists.',
                    'Action ended 10:00:01: InstallFinalize. Return value 3.',
                    'MainEngineThread is returning 1603')
                1603
            }
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            "code=$code upgrades=$($script:upgrades) msiexec=$($script:msiexec -join '|')"
            "leftover=$(Test-Path -LiteralPath $script:downloadDir)"
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        var output = result.Value.Output;
        Assert.Contains("code=1603 upgrades=0 msiexec=/fv ", output);
        Assert.Contains(@" /qn /norestart /l*v """, output);
        Assert.Contains("leftover=False", output);
        Assert.Contains("InstallFinalize. Return value 3.", output);
        var reason = output.IndexOf("-- Error 1316. The specified account already exists.", StringComparison.Ordinal);
        var summary = output.IndexOf("the old MSI was not re-cached: msiexec /fv exited with 1603", StringComparison.Ordinal);
        Assert.True(reason >= 0 && summary > reason, output);
    }

    // winget no longer lists the installed version, so its download fails with 0x8A150017 (what HTWHPBCD5120MTY's
    // LibreOffice 7.6.7.2 met), and Kintsugi's answer for it stands in: the address and SHA-256 of the manifest
    // winget-pkgs held before removing the version. Loaded after MissingMsiCacheHarness, so the rest is as there.
    private const string RetiredMsiHarness = """
        function FakeWinget {
            if ($args[0] -eq 'download') {
                $script:downloads += ($args -join ' ')
                $script:downloadDir = $args[[array]::IndexOf($args, '--download-directory') + 1]
                $global:LASTEXITCODE = -1978335209
                'No version found matching: 7.6.7.2'
            }
        }
        $script:server = 'https://kintsugi.example.com:8443'
        function Get-KintsugiServer { $script:server }
        $script:bytes = 'the LibreOffice 7.6.7.2 msi'
        $probe = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
        Set-Content -LiteralPath $probe -Value $script:bytes -NoNewline
        $script:offer = [pscustomobject]@{
            packageIdentifier = 'TheDocumentFoundation.LibreOffice.LTS'; version = '7.6.7.2'; productCode = '{39F7F98F-3A8C-43B4-B6C3-778FB442B040}'
            url = 'https://downloadarchive.documentfoundation.org/libreoffice/old/7.6.7.2/win/x86_64/LibreOffice_7.6.7.2_Win_x86-64.msi'
            sha256 = (Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash.ToLowerInvariant(); manifestCommit = '7e41d92d6142' }
        Remove-Item -LiteralPath $probe -Force
        $script:asked = @()
        function Invoke-RestMethod {
            [CmdletBinding()] param([switch] $UseBasicParsing, [string] $Uri)
            $script:asked += $Uri
            if ($null -eq $script:offer) { throw 'Response status code does not indicate success: 404 (Not Found).' }
            $script:offer
        }
        $script:fetched = @()
        function Invoke-WebRequest {
            [CmdletBinding()] param([switch] $UseBasicParsing, [string] $Uri, [string] $OutFile)
            $script:fetched += $Uri
            Set-Content -LiteralPath $OutFile -Value $script:bytes -NoNewline
        }
        """;

    /// <summary>
    /// When winget no longer lists the installed version, the old MSI comes from the address Kintsugi read out of the
    /// manifest winget-pkgs removed, and only when the download has that manifest's SHA-256, a valid signature and the
    /// installed ProductCode. Then the upgrade is retried once, as after winget's own download. Each refusal says what
    /// winget said first, so the failure reads on its own.
    /// </summary>
    [Theory]
    // what goes wrong, expected in the output
    [InlineData("", "code=0 upgrades=1 msiexec=/fv")]
    [InlineData("$script:offer = $null", "exited with 0x8A150017, and Kintsugi knows no other source for it (Response status code does not indicate success: 404")]
    [InlineData("$script:bytes = 'something else entirely'", "not the ")]
    [InlineData("$script:offer.url = 'http://downloadarchive.documentfoundation.org/LibreOffice_7.6.7.2_Win_x86-64.msi'", "is not an https .msi address with a SHA-256")]
    [InlineData("$script:offer.sha256 = ''", "is not an https .msi address with a SHA-256")]
    [InlineData("$script:offer.url = 'https://github.com/vendor/app/releases/download/7.6.7.2/LibreOffice_7.6.7.2_Win_x86-64.msi'", "the only other source is on GitHub, which this host never downloads from")]
    [InlineData("$script:offer.url = 'https://objects.githubusercontent.com/x/LibreOffice_7.6.7.2_Win_x86-64.msi'", "the only other source is on GitHub, which this host never downloads from")]
    [InlineData("$script:server = $null", "exited with 0x8A150017, and this host's Kintsugi server address could not be read")]
    [InlineData("$script:msiProductCode = '{00000000-0000-0000-0000-000000000000}'", "is product '{00000000-0000-0000-0000-000000000000}', not the installed")]
    [InlineData("$script:signatureStatus = 'NotSigned'", "has no valid signature (status NotSigned)")]
    public void WingetScript_RecachesAnMsiWingetNoLongerLists_FromKintsugisAnswer_OnlyWhenItChecksOut(string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            {{RetiredMsiHarness}}
            {{mischief}}
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            "code=$code upgrades=$($script:upgrades) msiexec=$($script:msiexec -join '|') "
            "asked=$($script:asked -join '|')"
            "fetched=$($script:fetched -join '|')"
            "leftover=$(if ($script:downloadDir) { Test-Path -LiteralPath $script:downloadDir } else { 'none' })"
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        Assert.Contains(expected, output);
        Assert.Contains("leftover=False", output);
        if (expected.StartsWith("code=0", StringComparison.Ordinal))
        {
            Assert.Contains("asked=https://kintsugi.example.com:8443/api/agent-packages/retired-winget-installer?id=TheDocumentFoundation.LibreOffice&version=7.6.7.2&productCode=%7B39F7F98F-3A8C-43B4-B6C3-778FB442B040%7D", output);
            Assert.Contains("fetched=https://downloadarchive.documentfoundation.org/libreoffice/old/7.6.7.2/win/x86_64/LibreOffice_7.6.7.2_Win_x86-64.msi", output);
            Assert.Contains(@"LibreOffice_7.6.7.2_Win_x86-64.msi"" /qn /norestart ", output);
        }
        else
        {
            Assert.Contains("upgrades=0", output);
            Assert.Contains("msiexec= ", output);
        }
    }

    /// <summary>
    /// The per-machine retry (ALLUSERS=1) met another installation. The run after the wait must carry ALLUSERS=1 too,
    /// or a dual-scope MSI refuses it again with 0x8A150049.
    /// </summary>
    [Fact]
    public void WingetScript_RetryAfterABusyInstaller_KeepsTheAllUsersArgumentOfTheFailedAttempt()
    {
        var script = WingetUpgradeScript.Build();
        var busy = script.IndexOf("another installation was running; the upgrade is run once more", StringComparison.Ordinal);
        Assert.True(busy >= 0, "the busy-installer retry is missing");
        var retry = script.IndexOf("$code = Invoke-WingetUpgrade", busy, StringComparison.Ordinal);
        Assert.StartsWith("$code = Invoke-WingetUpgrade -Extra $script:WingetLastExtra", script[retry..]);
    }

    /// <summary>
    /// A dual-scope MSI refused the plain upgrade, the per-machine retry ran with ALLUSERS=1 and then hit Error 1714 /
    /// System Error 1612. The retry after the re-cache must carry ALLUSERS=1 again, or it is refused like the first one.
    /// The real Invoke-WingetUpgrade runs here, against a stand-in winget.
    /// </summary>
    [Fact]
    public void WingetScript_RetryAfterRecache_KeepsTheAllUsersArgumentOfTheFailedAttempt()
    {
        var result = WingetFunctions("""
            {{MissingMsiCacheHarness}}
            foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-WingetUpgrade' }, $true)) { . ([scriptblock]::Create($f.Extent.Text)) }
            $script:WingetOutput = @()
            $script:upgradeCalls = @()
            function FakeWinget {
                if ($args[0] -eq 'download') {
                    $script:downloads += ($args -join ' ')
                    $script:downloadDir = $args[[array]::IndexOf($args, '--download-directory') + 1]
                    Set-Content -LiteralPath (Join-Path $script:downloadDir $script:downloadedName) -Value 'msi'
                    $global:LASTEXITCODE = 0
                    'Installer downloaded'
                    return
                }
                $script:upgradeCalls += ($args -join ' ')
                switch ($script:upgradeCalls.Count) {
                    1 { $global:LASTEXITCODE = -1978335159; 'Installer failed with exit code: 1603' }
                    2 { $global:LASTEXITCODE = -1978335159; 'Installer failed with exit code: 1603' }
                    default { $global:LASTEXITCODE = 0; 'Successfully installed' }
                }
            }
            $code = Invoke-WingetUpgrade
            $code = Invoke-WingetUpgrade -Extra @('--custom', 'ALLUSERS=1')
            $code = Invoke-UpgradeAfterMsiRecache -Code $code
            "code=$code calls=$($script:upgradeCalls.Count) msiexec=$($script:msiexec.Count)"
            for ($i = 0; $i -lt $script:upgradeCalls.Count; $i++) { "call$($i + 1)=$($script:upgradeCalls[$i])" }
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """.Replace("{{MissingMsiCacheHarness}}", MissingMsiCacheHarness, StringComparison.Ordinal));
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        Assert.Contains("code=0 calls=3 msiexec=1", output);
        Assert.DoesNotContain("--custom", Between(output, "call1=", "\n"));
        Assert.Contains("--custom ALLUSERS=1", Between(output, "call2=", "\n"));
        Assert.Contains("--custom ALLUSERS=1", Between(output, "call3=", "\n"));
    }

    /// <summary>
    /// The script removes an installed application in exactly two places: a Prohibited software title's --uninstall,
    /// and the reinstall for the two codes that can never upgrade in place, where the uninstall sits behind the code
    /// gate, winget's download of the new version and its signature check. The re-cache still removes nothing:
    /// msiexec is run in exactly one place, with /fv, and no Installer or Uninstall key is edited.
    /// </summary>
    [Fact]
    public void WingetScript_UninstallsOnlyToReinstall_AfterTheNewVersionChecksOut()
    {
        var script = WingetUpgradeScript.Build();
        var msiexecCalls = script.Split("Invoke-Msiexec -Arguments", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, msiexecCalls);
        Assert.Contains("Invoke-Msiexec -Arguments @('/fv', ", script);
        Assert.DoesNotContain("'/x'", script);
        Assert.DoesNotContain("Remove-ItemProperty", script);

        Assert.Equal(1, script.Split("& $winget uninstall", StringSplitOptions.None).Length - 1);
        Assert.Contains("if ($Mode -eq 'install') {", script[..script.IndexOf("& $winget uninstall", StringComparison.Ordinal)]);
        Assert.Equal(1, script.Split("@('uninstall', ", StringSplitOptions.None).Length - 1);

        Assert.Equal(-1978334956, unchecked((int)0x8A150114));
        Assert.Equal(-1978335090, unchecked((int)0x8A15008E));
        var function = script.IndexOf("function Invoke-ReinstallForUpgrade", StringComparison.Ordinal);
        var foreign = script.IndexOf("$foreign = Get-ForeignArchitectureBlock -Code $Code", function, StringComparison.Ordinal);
        var gate = script.IndexOf("if ($Code -ne -1978334956 -and $Code -ne -1978335090 -and -not $foreign -and -not $acrobatPatch) { return $Code }", function, StringComparison.Ordinal);
        Assert.True(foreign > function && gate > foreign, "the third trigger is decided before the gate, inside the reinstall");
        var download = script.IndexOf("& $winget download --exact --id $AppId --source winget", function, StringComparison.Ordinal);
        var signature = script.IndexOf("Get-AuthenticodeSignature -FilePath $file.FullName", function, StringComparison.Ordinal);
        var uninstall = script.IndexOf("@('uninstall', ", function, StringComparison.Ordinal);
        Assert.True(function >= 0 && gate > function && download > gate && signature > download && uninstall > signature,
            "the reinstall must check the code, then download, then check signatures, and only then uninstall");

        var recache = script.IndexOf("$code = Invoke-UpgradeAfterMsiRecache -Code $code", StringComparison.Ordinal);
        var reinstall = script.IndexOf("$code = Invoke-ReinstallForUpgrade -Code $code", StringComparison.Ordinal);
        Assert.True(recache >= 0 && reinstall > recache, "the reinstall runs last, after every repair that keeps the installed version");
    }

    /// <summary>
    /// 0x80072EFF, 0x80072F19 and 0x80072F78 each stopped one LibreOffice upgrade in Nov 2026 and nothing retried them on an
    /// unattended host. A network failure is run once more after a minute, with the failed attempt's own arguments, and
    /// before the re-cache so that sees the final code.
    /// </summary>
    [Fact]
    public void WingetScript_RetriesANetworkFailureOnce_BeforeTheRecache()
    {
        var script = WingetUpgradeScript.Build();
        var codes = new uint[] { 0x80072EFF, 0x80072F19, 0x80072F78, 0x80072EE7, 0x80072EFD, 0x80072EE2 };
        var gateText = "if (@(" + string.Join(", ", codes.Select(c => unchecked((int)c))) + ") -contains $code) {";
        var gate = script.IndexOf(gateText, StringComparison.Ordinal);
        Assert.True(gate >= 0, $"the network retry gate is missing: {gateText}");
        var retry = script.IndexOf("$code = Invoke-WingetUpgrade", gate, StringComparison.Ordinal);
        Assert.StartsWith("$code = Invoke-WingetUpgrade -Extra $script:WingetLastExtra", script[retry..]);
        Assert.True(script.IndexOf("Start-Sleep -Seconds 60", gate, StringComparison.Ordinal) < retry);
        Assert.True(retry < script.IndexOf("$code = Invoke-UpgradeAfterMsiRecache -Code $code", StringComparison.Ordinal));
    }

    // Stand-ins for everything Invoke-ReinstallForUpgrade touches on a real host: winget download, the signature, winget
    // uninstall and install (through Invoke-WingetWithin, each answering from its own queue) and the minute's wait.
    private const string ReinstallHarness = """
        $AppName = 'PDF Architect 9'
        $AppId = 'pdfforge.PDFArchitect'
        $source = 'winget'
        $KnownExitCodes = @{}
        $installerLog = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N') + '.log')
        $script:WingetOutput = @()
        $script:FailureSummary = $null
        $script:downloadCode = 0
        $script:downloadedName = 'PDFArchitect9_Setup.exe'
        $script:downloads = @()
        $script:downloadDir = $null
        # Whether winget lists the application: true before the uninstall, false once one removes it (one that
        # succeeds, or one stopped after doing its work, unless $script:lingers), true once an install exits 0.
        $script:present = $true
        $script:lingers = $false
        $script:lists = 0
        function FakeWinget {
            if ($args[0] -eq 'download') {
                $script:downloads += ($args -join ' ')
                $script:downloadDir = $args[[array]::IndexOf($args, '--download-directory') + 1]
                if ($script:downloadedName) { Set-Content -LiteralPath (Join-Path $script:downloadDir $script:downloadedName) -Value 'exe' }
                Set-Content -LiteralPath (Join-Path $script:downloadDir 'pdfforge.PDFArchitect_9.1.102.23129.yaml') -Value 'manifest'
                # A dependency, delivered as winget delivers one: a .zip holding the package, under Dependencies.
                if ($script:dependencyInside) {
                    $staging = Join-Path $script:downloadDir 'staging'
                    New-Item -ItemType Directory -Path $staging -Force | Out-Null
                    Set-Content -LiteralPath (Join-Path $staging $script:dependencyInside) -Value 'dependency'
                    $dependencies = New-Item -ItemType Directory -Path (Join-Path $script:downloadDir 'Dependencies') -Force
                    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath (Join-Path $dependencies 'VC UWP Runtime_X64_msix_en-US.zip')
                    Remove-Item -LiteralPath $staging -Recurse -Force
                }
                $global:LASTEXITCODE = $script:downloadCode
                'Installer downloaded'
            }
            if ($args[0] -eq 'list') {
                $script:lists++
                $global:LASTEXITCODE = if ($script:present) { 0 } else { -1978335212 }
            }
            # winget show --versions: a header, then the versions newest first.
            if ($args[0] -eq 'show') {
                $global:LASTEXITCODE = $script:showCode
                @('Found PowerShell [Microsoft.PowerShell]', 'Version', '-------') + $script:versions
            }
            # winget upgrade --version: answered per version, 0x8A15002B (nothing newer) for one not set.
            if ($args[0] -eq 'upgrade') {
                $version = $args[[array]::IndexOf($args, '--version') + 1]
                $script:upgrades += $version
                $global:LASTEXITCODE = if ($script:upgradeAnswers.ContainsKey($version)) { $script:upgradeAnswers[$version] } else { -1978335189 }
            }
        }
        $winget = 'FakeWinget'
        $script:showCode = 0
        $script:versions = @('9.2.0.0', '9.1.0.0')
        $script:upgradeAnswers = @{}
        $script:upgrades = @()
        $script:signatureStatus = 'Valid'
        $script:dependencyInside = $null
        $script:insideStatus = 'Valid'
        # A .zip answers as Windows answers for one: it carries no signature.
        function Get-AuthenticodeSignature { [CmdletBinding()] param([string] $FilePath)
            $status = if ($FilePath -like '*.zip') { 'UnknownError' } elseif ($FilePath -like '*.contents*') { $script:insideStatus } else { $script:signatureStatus }
            [pscustomobject]@{ Status = $status }
        }
        $script:answers = @{ uninstall = @(0); install = @(0) }
        $script:calls = @()
        function Invoke-WingetWithin {
            param([string[]] $Arguments, [int] $Minutes, [string] $Folder)
            $verb = $Arguments[0]
            $script:calls += "$verb/$Minutes"
            $queue = @($script:answers[$verb])
            if ($queue.Count -gt 1) { $script:answers[$verb] = @($queue[1..($queue.Count - 1)]) }
            $answer = $queue[0]
            if ($verb -eq 'uninstall' -and ($null -eq $answer -or @(0, -1978335212, -1978334967) -contains $answer) -and -not $script:lingers) { $script:present = $false }
            if ($verb -eq 'install' -and $answer -eq 0) { $script:present = $true }
            $answer
        }
        $script:slept = 0
        function Start-Sleep { param([int] $Seconds) $script:slept += $Seconds }
        $script:needsAClick = $false
        function Test-UninstallNeedsAClick { param([string] $Name) $script:needsAClick }
        """;

    /// <summary>
    /// PDF Architect 9 (0x8A150114) and PDFCreator 5 to 6 (0x8A15008E) could never be upgraded in place. The script
    /// removes the installed version and installs the new one, and only after winget has downloaded the new version
    /// and every downloaded file has a valid signature. An install that fails is tried once more after a minute; one
    /// that still fails says, last, that the host no longer has the application. Any other code is left alone.
    /// </summary>
    [Theory]
    // the code winget upgrade ended with, what goes wrong, expected in the output
    [InlineData(-1978334956, "", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData(-1978335090, "", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData(-1978335090, "", "the new PDF Architect 9 uses a different install technology than the installed one (0x8A15008E)")]
    [InlineData(-1978335159, "", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData(1603, "", "code=1603 calls= slept=0 downloads=0")]
    [InlineData(-1978334956, "$source = 'msstore'", "is not a winget-source package")]
    [InlineData(-1978334956, "$script:downloadCode = -1978335209", "could not download the new version (0x8A150017), so the installed one was kept")]
    [InlineData(-1978334956, "$script:signatureStatus = 'NotSigned'", "has no valid signature (status NotSigned), so the installed one was kept")]
    [InlineData(-1978334956, "$script:downloadedName = $null", "holds no installer, so the installed one was kept")]
    // Never removed, whatever the code: Edge and the Google Credential Provider both reached the uninstall in Dec 2026.
    [InlineData(-1978335090, "$AppId = 'Microsoft.Edge'", "code=-1978335090 calls= slept=0 downloads=0")]
    [InlineData(-1978335090, "$AppId = 'Microsoft.Edge.Beta'", "code=-1978335090 calls= slept=0 downloads=0")]
    [InlineData(-1978335090, "$AppId = 'Google.CredentialProviderForWindows'", "no newer version of PDF Architect 9 comes in the installed one's technology, and Kintsugi never uninstalls PDF Architect 9")]
    [InlineData(-1978334956, "$AppId = 'Google.CredentialProviderForWindows'", "code=-1978334956 calls= slept=0 downloads=0")]
    [InlineData(-1978334956, "$AppId = 'Google.CredentialProviderForWindows'", "(0x8A150114), and Kintsugi never uninstalls PDF Architect 9")]
    // A dependency .zip has no signature of its own: the installer inside it is what is checked (HP Support Assistant 9).
    [InlineData(-1978335090, "$script:dependencyInside = 'Runtime.msix'", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData(-1978335090, "$script:dependencyInside = 'Runtime.msix'; $script:insideStatus = 'NotSigned'", "the downloaded Runtime.msix has no valid signature (status NotSigned), so the installed one was kept")]
    [InlineData(-1978335090, "$script:dependencyInside = 'readme.txt'; $script:downloadedName = $null", "holds no installer, so the installed one was kept")]
    // An uninstaller that can only wait for a click is never started, and nothing is downloaded for it (PDF Architect 9).
    [InlineData(-1978334956, "$script:needsAClick = $true", "code=-1978334956 calls= slept=0 downloads=0")]
    [InlineData(-1978334956, "$script:needsAClick = $true", "summary=not reinstalled: the installer cannot upgrade the installed PDF Architect 9 in place (0x8A150114), and PDF Architect 9's uninstaller has no silent mode (its uninstall entry has no QuietUninstallString), so it would wait for a click nobody can give; nothing was removed")]
    [InlineData(-1978334956, "$script:answers.uninstall = @(1603)", "code=1603 calls=uninstall/20 slept=0")]
    [InlineData(-1978334956, "$script:answers.uninstall = @(1603)", "summary=not reinstalled: the installer cannot upgrade the installed PDF Architect 9 in place (0x8A150114), and winget uninstall exited with 0x00000643")]
    [InlineData(-1978334956, "$script:answers.uninstall = @(-1978335212)", "code=0 calls=uninstall/20|install/25 slept=0")]
    [InlineData(-1978334956, "$script:answers.uninstall = @($null)", "code=0 calls=uninstall/20|install/25 slept=0")]
    [InlineData(-1978334956, "$script:answers.uninstall = @($null)", "was still running after 20 minutes and was stopped")]
    // An uninstall that leaves the application listed: nothing is installed over it.
    [InlineData(-1978334956, "$script:lingers = $true", "code=-1978334956 calls=uninstall/20 slept=180")]
    [InlineData(-1978334956, "$script:lingers = $true", "summary=not reinstalled: the installer cannot upgrade the installed PDF Architect 9 in place (0x8A150114), and winget still lists PDF Architect 9 three minutes after its uninstall exited with 0x00000000")]
    [InlineData(-1978334956, "$script:lingers = $true; $script:answers.uninstall = @($null)", "code=1 calls=uninstall/20 slept=180")]
    // What a test host did: the install found the old version still listed, took itself for an upgrade, found none
    // (0x8A15002B) and installed nothing. Only winget listing the application again counts as installed.
    [InlineData(-1978334956, "$script:answers.install = @(-1978335189, -1978335189)", "summary=PDF Architect 9 was uninstalled so that the new version could be installed, and the install failed twice (last: winget install exited with 0x8A15002B): this host no longer has PDF Architect 9")]
    [InlineData(-1978334956, "$script:answers.install = @(1603, 0)", "code=0 calls=uninstall/20|install/25|install/25 slept=60")]
    [InlineData(-1978334956, "$script:answers.install = @(1603, 1603)", "code=1603 calls=uninstall/20|install/25|install/25 slept=60")]
    [InlineData(-1978334956, "$script:answers.install = @(1603, 1603)", "summary=PDF Architect 9 was uninstalled so that the new version could be installed, and the install failed twice (last: winget install exited with 0x00000643): this host no longer has PDF Architect 9")]
    [InlineData(-1978334956, "$script:answers.install = @($null, $null)", "(last: did not finish in 25 minutes): this host no longer has PDF Architect 9")]
    public void WingetScript_ReinstallsWhatCanNeverUpgradeInPlace_OnlyOnceTheNewVersionChecksOut(int code, string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{ReinstallHarness}}
            {{mischief}}
            $code = Invoke-ReinstallForUpgrade -Code {{code}}
            "code=$code calls=$($script:calls -join '|') slept=$($script:slept) downloads=$($script:downloads.Count)"
            "summary=$($script:FailureSummary)"
            "leftover=$(if ($script:downloadDir) { Test-Path -LiteralPath $script:downloadDir } else { 'none' })"
            "download=$($script:downloads -join '|')"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        Assert.Contains(expected, output);
        Assert.DoesNotContain("leftover=True", output);
        if (output.Contains("downloads=1", StringComparison.Ordinal))
        {
            Assert.Contains("download=download --exact --id pdfforge.PDFArchitect --source winget --download-directory ", output);
        }
    }

    /// <summary>
    /// winget's silent uninstall runs an EXE entry's QuietUninstallString, and the plain UninstallString when it has none,
    /// which as SYSTEM waits for a click until it is killed (PDF Architect 9, reproduced on a test PC). Only every entry of
    /// the application's exact name being such an entry holds the uninstall back; an MSI, a quiet string or no entry at
    /// all leaves it to winget.
    /// </summary>
    [Theory]
    // the uninstall entries under that name (subkey|QuietUninstallString|WindowsInstaller, ';' between them), expected
    [InlineData("PDF Architect 9||", "click=True")]
    [InlineData("PDF Architect 9||;{1257F3FE-07EB-4784-8CAF-63D0A973E145}||", "click=False")]
    [InlineData("PDF Architect 9|uninstall.exe /S|", "click=False")]
    [InlineData("SomeApp||1", "click=False")]
    [InlineData("", "click=False")]
    public void WingetScript_HoldsBackOnlyAnUninstallThatCanOnlyWaitForAClick(string entries, string expected)
    {
        var result = WingetFunctions($$"""
            $script:entries = @(foreach ($e in @('{{entries}}' -split ';' | Where-Object { $_ })) {
                $f = $e -split '\|', 3
                $values = [ordered]@{ DisplayName = 'PDF Architect 9'; UninstallString = 'C:\ProgramData\PDF Architect 9\Installation\PDF_Architect_9_Installer.exe /uninstall' }
                if ($f[1]) { $values.QuietUninstallString = $f[1] }
                if ($f[2]) { $values.WindowsInstaller = [int] $f[2] }
                [pscustomobject]@{ PSChildName = $f[0]; PSPath = "fake:$($f[0])"; Values = [pscustomobject] $values }
            })
            # Only the 64-bit view holds them, as on the test PC.
            function Get-ChildItem { param([string] $LiteralPath, $ErrorAction) if ($LiteralPath -notmatch 'WOW6432Node') { $script:entries } }
            function Get-ItemProperty { param([string] $LiteralPath, $ErrorAction) ($script:entries | Where-Object { $_.PSPath -eq $LiteralPath }).Values }
            "click=$(Test-UninstallNeedsAClick -Name 'PDF Architect 9')"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Contains(expected, result.Value.Output);
    }

    /// <summary>
    /// One PC failed three upgrades in a run with "winget.exe is not a valid application for this OS platform" and a stack
    /// trace. A winget.exe that will not start is passed over for the next candidate, and when none starts, the failure
    /// says so in a line of its own.
    /// </summary>
    [Theory]
    // which candidates start (newest first), expected
    [InlineData("1.30.320.0=no;1.29.30.0=yes", "picked=1.29.30.0 failure=")]
    [InlineData("1.30.320.0=yes;1.29.30.0=yes", "picked=1.30.320.0 failure=")]
    [InlineData("1.30.320.0=no", "picked= failure=")]
    public void WingetScript_UsesOnlyAWingetThatStarts(string candidates, string expected)
    {
        var result = WingetFunctions($$"""
            $env:ProgramFiles = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
            $env:PROCESSOR_ARCHITECTURE = 'AMD64'
            $script:starts = @{}
            foreach ($c in '{{candidates}}' -split ';') {
                $version, $answer = $c -split '='
                $dir = New-Item -ItemType Directory -Force -Path (Join-Path $env:ProgramFiles "WindowsApps/Microsoft.DesktopAppInstaller_$($version)_x64__8wekyb3d8bbwe")
                $exe = Join-Path $dir.FullName 'winget.exe'
                Set-Content -LiteralPath $exe -Value 'x'
                $script:starts[$exe] = ($answer -eq 'yes')
            }
            function Test-WingetStarts { param([string] $Path)
                if ($script:starts[$Path]) { return $true }
                if (-not $script:WingetStartFailure) { $script:WingetStartFailure = "$Path could not be started (not a valid application for this OS platform)" }
                return $false
            }
            function Get-Command { }
            $picked = Resolve-Winget
            $version = if ($picked) { [regex]::Match($picked, 'DesktopAppInstaller_([\d.]+)_').Groups[1].Value } else { '' }
            "picked=$version failure=$(if ($script:WingetStartFailure -and -not $picked) { 'set' })"
            Remove-Item -LiteralPath $env:ProgramFiles -Recurse -Force
            """);
        if (result is null)
        {
            return;
        }

        Assert.Contains(expected.Replace("picked= failure=", "picked= failure=set", StringComparison.Ordinal), result.Value.Output);
    }

    [Fact]
    public void WingetScript_SaysWhenNoWingetStarts_InsteadOfAStackTrace()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("winget cannot be started on this PC: $stillFailing", script);
        Assert.True(
            script.IndexOf("winget cannot be started on this PC: $stillFailing", StringComparison.Ordinal)
                < script.IndexOf("winget is not installed (it ships with App Installer", StringComparison.Ordinal));
    }
    /// <summary>
    /// IP-1191: a winget that will not start (or is missing) is repaired once from Kintsugi's verified App Installer, then
    /// looked for again; the run carries on if it starts, and otherwise ends in today's line plus the repair's reason.
    /// </summary>
    [Fact]
    public void WingetScript_RepairsAWingetThatWillNotStart_OnceBeforeGivingUp()
    {
        var script = WingetUpgradeScript.Build();
        var start = script.IndexOf("$winget = Resolve-Winget", StringComparison.Ordinal);
        var body = script[start..script.IndexOf("# --install / --uninstall: idempotent", start, StringComparison.Ordinal)];

        Assert.Equal(1, CountOf(body, "= Install-AppInstallerFromKintsugi"));
        Assert.Equal(2, CountOf(body, "Resolve-Winget"));
        Assert.Contains("Install-AppInstallerFromKintsugi -CliVersion $null", body);
        Assert.Contains("$repairNote", body);
        Assert.Contains("$script:AppInstallerNote", body);
        // Every way Kintsugi's copy can fail to install is kept as the reason, and the checks on that copy are untouched.
        var install = script[script.IndexOf("function Install-AppInstallerFromKintsugi", StringComparison.Ordinal)..script.IndexOf("function Invoke-WingetSelfHeal", StringComparison.Ordinal)];
        Assert.Equal(0, CountOf(install, "[Console]::Error.WriteLine("));
        Assert.Contains("Assert-MicrosoftSigned $paths['bundle']", install);
        Assert.Contains("does not match the SHA-256 Kintsugi lists for it", install);
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;

    /// <summary>
    /// IP-1191: DisplayLink Graphics' reinstall on an ARM64 PC asks winget for the ARM64 build by name (its manifest lists
    /// an x64 and an arm64 installer that are one zip holding both MSIs), and a download without one says what it held.
    /// </summary>
    [Fact]
    public void WingetScript_ReinstallsTheArm64BuildByName_AndSaysWhatTheDownloadHeld()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("$architectureArguments = @(if ($foreign) { '--architecture'; 'arm64' })", script);
        Assert.Contains("--source winget @architectureArguments --download-directory $work", script);
        Assert.Contains("holds no ARM64 MSI (it holds: $held)", script);
    }

    /// <summary>
    /// IP-1211: DisplayLink ships its ARM64 drivers in an Intel-templated MSI named DisplayLink_arm64.msi, so an ARM64 PC
    /// accepts an Intel MSI whose name says arm64, as well as one whose Template says Arm64.
    /// </summary>
    [Fact]
    public void WingetScript_AnArm64PcAcceptsAnIntelMsiNamedForArm64()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("$platform -match '(?i)^arm64$' -or ($platform -match '(?i)^intel$' -and $File.Name -match '(?i)arm64')", script);
        Assert.Contains("Where-Object { Test-Arm64Msi -File $_ }", script);
        Assert.Contains("holds no ARM64 MSI (it holds: $held)", script);
    }

    /// <summary>
    /// IP-1211: --uninstall runs a maker's silent uninstaller from a table before winget uninstall, waits at most 20
    /// minutes, and only reads HKLM; an entry Windows Installer has forgotten is exported, then deleted, in uninstall mode.
    /// </summary>
    [Fact]
    public void WingetScript_UninstallModeRunsTheMakersSilentUninstallerAndClearsLeftoverEntries()
    {
        var script = WingetUpgradeScript.Build();

        var table = script.IndexOf("$SilentUninstallers = @{", StringComparison.Ordinal);
        var lookup = script.IndexOf("$SilentUninstallers.ContainsKey(", StringComparison.Ordinal);
        var wingetUninstall = script.IndexOf("& $winget uninstall --exact --id $AppId --silent", StringComparison.Ordinal);
        Assert.True(table >= 0 && table < lookup && lookup < wingetUninstall);
        Assert.Contains("$silent.WaitForExit(20 * 60 * 1000)", script);
        Assert.DoesNotContain("HKEY_USERS", script);
        Assert.DoesNotContain("HKU:", script);

        var productState = script.IndexOf("'ProductState', 'GetProperty'", StringComparison.Ordinal);
        var export = script.IndexOf("reg.exe') export $entry.Key $backup /y", StringComparison.Ordinal);
        var delete = script.IndexOf("Remove-Item -LiteralPath \"Registry::$($entry.Key)\"", StringComparison.Ordinal);
        Assert.True(productState >= 0 && productState < export && export < delete);
        Assert.Contains("ReleaseComObject($installer)", script);
        Assert.Contains("removed a leftover uninstall entry for $($entry.KeyName): Windows Installer does not know the product", script);
        // Only in the uninstall branch of the action modes: the delete sits between that branch's winget call and its end.
        Assert.True(delete > wingetUninstall && delete < script.IndexOf("winget $Mode exited with", StringComparison.Ordinal));
        Assert.Equal(1, CountOf(script, "Remove-Item -LiteralPath \"Registry::"));
    }

    /// <summary>
    /// IP-1223: the action modes keep winget's output and its log, and a failure says why. A Prohibited PC Health Check
    /// failed hourly with only "winget uninstall exited with 0x8A150030", the installer's own exit code lost.
    /// </summary>
    [Fact]
    public void WingetScript_ActionModesCarryTheInstallerLogAndPutEvidenceBeforeTheFinalLine()
    {
        var script = WingetUpgradeScript.Build();
        var modes = ActionModesText(script);

        Assert.Contains("$lines = @(& $winget install --exact --id $AppId --source (Get-PackageSource -Id $AppId) --silent --accept-package-agreements --accept-source-agreements --disable-interactivity --log $installerLog)", modes);
        Assert.Contains("$lines = @(& $winget uninstall --exact --id $AppId --silent --accept-source-agreements --disable-interactivity --log $installerLog)", modes);
        var evidence = modes.IndexOf("foreach ($line in @(Get-InstallerEvidence)) { [Console]::Error.WriteLine($line) }", StringComparison.Ordinal);
        var final = modes.IndexOf("[Console]::Error.WriteLine(\"winget $Mode exited with", StringComparison.Ordinal);
        Assert.True(evidence >= 0 && evidence < final, "the evidence lines come before the final error line");

        // One definition of each helper, composed before the action modes.
        Assert.Equal(1, CountOf(script, "function Get-InstallerEvidence {"));
        Assert.Equal(1, CountOf(script, "function Get-InstallerExitCode {"));
        var modesStart = script.IndexOf("# --install / --uninstall: idempotent", StringComparison.Ordinal);
        Assert.True(script.IndexOf("function Get-InstallerEvidence {", StringComparison.Ordinal) < modesStart);
        Assert.True(script.IndexOf("function Get-InstallerExitCode {", StringComparison.Ordinal) < modesStart);
    }

    private static string ActionModesText(string script)
    {
        var start = script.IndexOf("# --install / --uninstall: idempotent", StringComparison.Ordinal);
        var end = script.IndexOf("# Runs winget, echoes what it printed", start, StringComparison.Ordinal);
        return script[start..end];
    }

    /// <summary>Runs the action-mode block of the generated script in a real pwsh against a fake winget that prints
    /// <paramref name="printed"/> and exits with <paramref name="exitCode"/>. Null when there is no pwsh.</summary>
    private static (int ExitCode, string Stdout, string Stderr, string[] LeftoverLogs)? RunActionMode(string mode, string printed, int exitCode)
    {
        var dir = Directory.CreateTempSubdirectory("kintsugi-action-test-");
        try
        {
            var scriptPath = Path.Combine(dir.FullName, "winget.ps1");
            File.WriteAllText(scriptPath, WingetUpgradeScript.Build());
            var fakePath = Path.Combine(dir.FullName, "fake-winget.ps1");
            // Like winget, it writes the log it was asked for with --log.
            File.WriteAllText(fakePath, $"'{printed}'\n$i = [array]::IndexOf($args, '--log'); if ($i -ge 0) {{ Set-Content -LiteralPath $args[$i + 1] -Value 'log' }}\nexit {exitCode}\n");
            var tempDir = Directory.CreateDirectory(Path.Combine(dir.FullName, "temp")).FullName;
            var harnessPath = Path.Combine(dir.FullName, "harness.ps1");
            File.WriteAllText(
                harnessPath,
                WingetHarnessPrelude.Replace("__SCRIPT__", scriptPath, StringComparison.Ordinal)
                + $$"""

                $Mode = '{{mode}}'
                $AppId = 'Test.App'
                $AppName = 'Kintsugi Test App Nobody Installed'
                $winget = '{{fakePath}}'
                function Test-WingetListed { return $true }
                {{ActionModesText(WingetUpgradeScript.Build())}}
                'fell through'
                """);

            var info = new System.Diagnostics.ProcessStartInfo("pwsh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.Environment["TMPDIR"] = tempDir;
            info.Environment["TMP"] = tempDir;
            info.Environment["TEMP"] = tempDir;
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", harnessPath })
            {
                info.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(info)!;
            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout, stderrTask.Result, Directory.GetFiles(tempDir, "kintsugi-winget-*.log"));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData("uninstall", "Uninstall failed with exit code: 1603", "winget uninstall exited with 0x8A150030")]
    [InlineData("install", "Installer failed with exit code: 1603", "winget install exited with 0x8A150030")]
    public void WingetScript_ActionModeFailure_SaysWhyAndKeepsTheFinalLineLast(string mode, string printed, string finalLine)
    {
        var result = RunActionMode(mode, printed, unchecked((int)0x8A150030));
        if (result is null)
        {
            return;
        }

        Assert.Equal(1, result.Value.ExitCode);
        Assert.Contains(printed, result.Value.Stdout);
        var stderr = result.Value.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains(printed, stderr);
        Assert.StartsWith(finalLine, stderr[^1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("uninstall")]
    [InlineData("install")]
    public void WingetScript_ActionModeSuccess_PrintsNoEvidenceAndExitsZero(string mode)
    {
        var result = RunActionMode(mode, "Successfully done", 0);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(string.Empty, result.Value.Stderr.Trim());
        Assert.Empty(result.Value.LeftoverLogs);
    }

    /// <summary>IP-1223 review: no exit of the action modes leaves kintsugi-winget-*.log in SYSTEM's temp folder (a title
    /// whose detection misses re-runs hourly). The failure exit is covered too.</summary>
    [Theory]
    [InlineData("uninstall", 1)]
    [InlineData("install", 1)]
    public void WingetScript_ActionModeFailure_LeavesNoLogBehind(string mode, int expectedExit)
    {
        var result = RunActionMode(mode, "Installer failed with exit code: 1603", unchecked((int)0x8A150030));
        if (result is null)
        {
            return;
        }

        Assert.Equal(expectedExit, result.Value.ExitCode);
        Assert.Empty(result.Value.LeftoverLogs);
    }

    [Fact]
    public void WingetScript_ActionModes_RemoveTheInstallerLogBeforeEveryExitAfterItIsSet()
    {
        var lines = ActionModesText(WingetUpgradeScript.Build()).Split('\n');
        var set = Array.FindIndex(lines, l => l.Contains("$installerLog = Join-Path", StringComparison.Ordinal));
        Assert.True(set >= 0);
        var exits = 0;
        for (var i = set + 1; i < lines.Length; i++)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(lines[i], @"\bexit [01]\b") || lines[i].TrimStart().StartsWith('#'))
            {
                continue;
            }

            exits++;
            const string removal = "Remove-Item -LiteralPath $installerLog -Force";
            Assert.True(lines[(i - 2)..(i + 1)].Any(l => l.Contains(removal, StringComparison.Ordinal)), $"no log removal before: {lines[i].Trim()}");
        }

        // the silent uninstaller, the leftover entry, the per-user removal (IP-1264), success, and the failure exit
        Assert.Equal(5, exits);
    }

    /// <summary>
    /// IP-1212, deliverable D (Shane's "Yes, reinstall", 15 Dec 2026): Adobe Acrobat's update failed 0x8A150006 with the
    /// installer's own exit 1646 (ERROR_PATCH_REMOVAL_UNSUPPORTED) on every cycle. That, for an Adobe.Acrobat* id only,
    /// takes the same download-check-uninstall-install path as 0x8A150114 and 0x8A15008E.
    /// </summary>
    [Theory]
    // winget's code, the id, what winget printed of the installer's exit, expected in the output
    [InlineData(-1978335226, "Adobe.Acrobat.Pro", "Installer failed with exit code: 1646", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData(-1978335226, "Adobe.Acrobat.Reader.64-bit", "Installer failed with exit code: 1646", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData(-1978335226, "Adobe.Acrobat.Pro", "Installer failed with exit code: 1646", "Acrobat's update cannot remove an earlier Acrobat patch (installer exit 1646)")]
    // another id with 1646 is a question for the owner, not a reinstall
    [InlineData(-1978335226, "Some.OtherApp", "Installer failed with exit code: 1646", "code=-1978335226 calls= slept=0 downloads=0")]
    // Acrobat with any other installer exit, or none, is not this case
    [InlineData(-1978335226, "Adobe.Acrobat.Pro", "Installer failed with exit code: 1603", "code=-1978335226 calls= slept=0 downloads=0")]
    [InlineData(-1978335226, "Adobe.Acrobat.Pro", "", "code=-1978335226 calls= slept=0 downloads=0")]
    // 1646 under a different winget code is not it either
    [InlineData(1603, "Adobe.Acrobat.Pro", "Installer failed with exit code: 1646", "code=1603 calls= slept=0 downloads=0")]
    // the checks before the uninstall are unchanged
    [InlineData(-1978335226, "Adobe.Acrobat.Pro", "Installer failed with exit code: 1646", "has no valid signature (status NotSigned), so the installed one was kept")]
    public void WingetScript_ReinstallsAcrobatOnly_WhenItsUpdateCannotRemoveAnEarlierPatch(int code, string id, string printed, string expected)
    {
        var mischief = expected.Contains("NotSigned", StringComparison.Ordinal) ? "$script:signatureStatus = 'NotSigned'" : "";
        var result = WingetFunctions($$"""
            {{ReinstallHarness}}
            function Get-InstallerExitCode {
                $found = $null
                foreach ($line in @($script:WingetOutput)) { if ("$line" -match '(?i)installer failed with exit code:?\s*(-?\d+)') { $found = [int64] $Matches[1] } }
                return $found
            }
            $AppId = '{{id}}'
            $AppName = 'Adobe Acrobat (64-bit)'
            $script:WingetOutput = @('{{printed}}')
            {{mischief}}
            $code = Invoke-ReinstallForUpgrade -Code {{code}}
            "code=$code calls=$($script:calls -join '|') slept=$($script:slept) downloads=$($script:downloads.Count)"
            "summary=$($script:FailureSummary)"
            "leftover=$(if ($script:downloadDir) { Test-Path -LiteralPath $script:downloadDir } else { 'none' })"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(expected, result.Value.Output);
        Assert.DoesNotContain("leftover=True", result.Value.Output);
    }

    /// <summary>The third and fourth triggers sit in one gate: the Acrobat case is decided before it, inside the reinstall.</summary>
    [Fact]
    public void WingetScript_TheAcrobatTrigger_IsDecidedBeforeTheGate_AndNeverBypassesTheNeverUninstalledList()
    {
        var script = WingetUpgradeScript.Build();
        Assert.Equal(-1978335226, unchecked((int)0x8A150006));
        var function = script.IndexOf("function Invoke-ReinstallForUpgrade", StringComparison.Ordinal);
        var trigger = script.IndexOf("$acrobatPatch = ($Code -eq -1978335226 -and $AppId -like 'Adobe.Acrobat*' -and (Get-InstallerExitCode) -eq 1646)", function, StringComparison.Ordinal);
        var gate = script.IndexOf("-not $foreign -and -not $acrobatPatch) { return $Code }", function, StringComparison.Ordinal);
        var never = script.IndexOf("if (Test-NeverUninstalled) {", function, StringComparison.Ordinal);
        Assert.True(function >= 0 && trigger > function && gate > trigger && never > gate);
        Assert.DoesNotContain("'Adobe.Acrobat", script[script.IndexOf("function Test-NeverUninstalled", StringComparison.Ordinal)..][..600]);
    }

    /// <summary>
    /// IP-1212, deliverable A: LibreOffice 7.6.7.2's `msiexec /fv` re-cache failed with Error 1907 (RegisterFonts). The
    /// verified MSI is copied to the exact LocalPackage file instead, SHA-256 compared; anything short of that is the
    /// old /fv path.
    /// </summary>
    [Theory]
    // what goes wrong, expected in the output
    [InlineData("", "code=0 upgrades=1 msiexec= copy=same")]
    [InlineData("$script:localPackage = $null", "msiexec=/fv")]
    [InlineData("Set-Content -LiteralPath $script:localPackage -Value 'already here'", "msiexec=/fv")]
    [InlineData("function Copy-MsiToLocalPackage { param([string] $From, [string] $To) $false }", "msiexec=/fv")]
    public void WingetScript_CopiesTheVerifiedMsiToItsLocalPackage_BeforeFallingBackToFv(string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{MissingMsiCacheHarness}}
            $script:localPackage = Join-Path ([IO.Path]::GetTempPath()) ('kintsugi-localpackage-' + [guid]::NewGuid().ToString('N') + '.msi')
            function Get-MsiLocalPackagePath { param([string] $ProductCode) $script:localPackage }
            {{mischief}}
            $code = Invoke-UpgradeAfterMsiRecache -Code 1603
            $copy = if ($script:localPackage -and (Test-Path -LiteralPath $script:localPackage) -and ((Get-Content -LiteralPath $script:localPackage -Raw).Trim() -eq 'msi')) { 'same' } else { 'none' }
            "code=$code upgrades=$($script:upgrades) msiexec=$($script:msiexec -join '|') copy=$copy"
            if ($script:localPackage) { Remove-Item -LiteralPath $script:localPackage -Force -ErrorAction SilentlyContinue }
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(expected, result.Value.Output);
    }

    /// <summary>The LocalPackage read: only a .msi directly under Windows\Installer of a per-machine product counts.</summary>
    [Theory]
    [InlineData("Installer/abc.msi", true)]
    [InlineData("Other/abc.msi", false)]
    [InlineData("Installer/abc.exe", false)]
    [InlineData("Installer/sub/abc.msi", false)]
    [InlineData("Installer/../Other/abc.msi", false)]
    public void WingetScript_ReadsOnlyAMsiDirectlyUnderWindowsInstaller(string relative, bool accepted)
    {
        var result = WingetFunctions($$"""
            $env:WINDIR = Join-Path ([IO.Path]::GetTempPath()) 'kintsugi-windir'
            $AppName = 'LibreOffice 7.6.7.2'
            function Test-PerMachineMsi { param([string] $Name) $true }
            function Get-ItemProperty { [CmdletBinding()] param([string] $LiteralPath) [pscustomobject]@{ LocalPackage = (Join-Path $env:WINDIR '{{relative}}') } }
            $path = Get-MsiLocalPackagePath -ProductCode '{39F7F98F-3A8C-43B4-B6C3-778FB442B040}'
            "accepted=$([bool] $path)"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains($"accepted={accepted}", result.Value.Output);
    }

    /// <summary>
    /// IP-1212, deliverable C: evidence only. 1603 adds the newest dd_vcredist_/dd_wcf_ log's errors from the last two
    /// hours; 1646 adds the installer log's patch and removal lines. No exit code changes.
    /// </summary>
    [Fact]
    public void WingetScript_AddsTheBundleLogOn1603_AndThePatchLinesOn1646()
    {
        var result = WingetFunctions("""
            $windir = Join-Path ([IO.Path]::GetTempPath()) ('kintsugi-windir-' + [guid]::NewGuid().ToString('N'))
            $env:WINDIR = $windir
            New-Item -ItemType Directory -Path (Join-Path $windir 'Temp') -Force | Out-Null
            $fresh = Join-Path $windir 'Temp\dd_vcredist_amd64_20261215.log'
            $stale = Join-Path $windir 'Temp\dd_wcf_old.log'
            Set-Content -LiteralPath $fresh -Value @('MSI (s) (A4:2C): Product: Microsoft Visual C++ v14 -- Error 1714. The older version cannot be removed.')
            Set-Content -LiteralPath $stale -Value @('Error 9999. an old run')
            (Get-Item -LiteralPath $stale).LastWriteTime = (Get-Date).AddHours(-5)
            $installerLog = Join-Path $windir 'none.log'
            $script:WingetOutput = @('Installer failed with exit code: 1603')
            "A=" + ((Get-InstallerEvidence) -join ' | ')
            $installerLog = Join-Path $windir 'upgrade.log'
            Set-Content -LiteralPath $installerLog -Value @('Applying patch {11111111-2222-3333-4444-555555555555} to the product', 'noise line', 'Removal of the patch is not supported')
            $script:WingetOutput = @('Installer failed with exit code: 1646')
            "B=" + ((Get-InstallerEvidence) -join ' | ')
            $installerLog = Join-Path $windir 'upgrade.log'
            $script:WingetOutput = @('Installer failed with exit code: 1618')
            "C=" + ((Get-InstallerEvidence) -join ' | ')
            Remove-Item -LiteralPath $windir -Recurse -Force
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output;
        var a = output.Split('\n').First(l => l.StartsWith("A=", StringComparison.Ordinal));
        var b = output.Split('\n').First(l => l.StartsWith("B=", StringComparison.Ordinal));
        var c = output.Split('\n').First(l => l.StartsWith("C=", StringComparison.Ordinal));
        Assert.Contains("Error 1714. The older version cannot be removed.", a);
        Assert.DoesNotContain("Error 9999", a);
        Assert.Contains("Applying patch {11111111-2222-3333-4444-555555555555}", b);
        Assert.Contains("Removal of the patch is not supported", b);
        Assert.DoesNotContain("noise line", b);
        Assert.DoesNotContain("noise line", c);
        Assert.DoesNotContain("Error 1714", c);
    }

    /// <summary>IP-1212, deliverable C for Homebrew: a stale bundle after a clean brew exit is described, never failed or fixed.</summary>
    [Fact]
    public void HomebrewScript_SaysWhereTheStaleBundleIs_WhenBrewExitedCleanlyButTheAppIsBehind()
    {
        var script = HomebrewUpgradeScript.Build();
        var call = script.IndexOf("if [ -n \"$TARGET\" ] && ! installed_is_current; then", StringComparison.Ordinal);
        var exit = script.IndexOf("exit 0", call, StringComparison.Ordinal);
        var report = script.IndexOf("report_stale_install || true", call, StringComparison.Ordinal);
        Assert.True(call >= 0 && report > call && report < exit, "the report runs before the success exit and cannot fail it");
        Assert.Contains("brew list --cask --versions \"$APP_NAME\"", script);
        Assert.Contains("Caskroom versions:", script);
        Assert.Contains("bundle: $found", script);
    }

    /// <summary>IP-1212: HP Support Assistant's own silent uninstall form is in the table, with its two sources.</summary>
    [Fact]
    public void WingetScript_HasHpSupportAssistantsSilentUninstallRow()
    {
        var script = WingetUpgradeScript.Build();
        Assert.Contains("'UninstallHPSA.exe' = '/s /v/qn UninstallKeepPreferences=FALSE'", script);
        Assert.Contains("https://h30434.www3.hp.com/t5/Desktop-Software-and-How-To-Questions/HP-Support-Assistant-Silent-Uninstall/m-p/7832091", script);
        Assert.Contains("https://silentinstallhq.com/hp-support-assistant-silent-uninstall-powershell/", script);
        Assert.Contains("suppresses the \"save personal settings\" prompt", script);
        Assert.True(script.IndexOf("'UninstallHPSA.exe' = ", StringComparison.Ordinal) > script.IndexOf("$SilentUninstallers = @{", StringComparison.Ordinal));
    }

    /// <summary>
    /// IP-1211: an unquoted UninstallString is read up to its .exe, not up to the first space, so an unquoted path under
    /// Program Files (x86) still yields its file name for the silent-uninstaller table.
    /// </summary>
    [Theory]
    [InlineData("C:\\Program Files (x86)\\HP\\HP Support Framework\\UninstallHPSA.exe /x", "UninstallHPSA.exe")]
    [InlineData("C:\\Program Files (x86)\\HP\\HP Support Framework\\UNINSTALLHPSA.EXE", "UNINSTALLHPSA.EXE")]
    [InlineData("\"C:\\Program Files\\HP\\UninstallHPSA.exe\" /x", "UninstallHPSA.exe")]
    public void WingetScript_ReadsAnUnquotedUninstallStringUpToItsExe(string uninstallString, string expectedFile)
    {
        var script = WingetUpgradeScript.Build();
        Assert.Contains("elseif ($entry.UninstallString -match '(?i)^(.+?\\.exe)(?=\\s|$)') { $Matches[1] }", script);

        var result = WingetFunctions($$"""
            $u = '{{uninstallString.Replace("'", "''")}}'
            $exe = if ($u -match '^"([^"]+)"') { $Matches[1] } elseif ($u -match '(?i)^(.+?\.exe)(?=\s|$)') { $Matches[1] } else { '' }
            Split-Path -Leaf $exe
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(expectedFile, result.Value.Output.Trim());
    }

    /// <summary>IP-1191: an error nothing catches ends the run with a line of its own on stderr, never exit 1 and no cause.</summary>
    [Fact]
    public void WingetScript_AnUnexpectedErrorEndsWithALineOnStderr()
    {
        var script = WingetUpgradeScript.Build();

        Assert.Contains("trap {", script);
        Assert.Contains("[Console]::Error.WriteLine(\"the winget script stopped on an unexpected error: $($_.Exception.Message)\")", script);
    }


    /// <summary>
    /// Claude and the new Teams are MSIX packages, kept per user, and winget as SYSTEM fails them 0x80070057 every run.
    /// The failure says why; any other app with that code, or an MSIX failing some other way, keeps its own failure.
    /// </summary>
    [Theory]
    // code, the AppX package for that name present, winget show's installer type, expected summary
    [InlineData(-2147024809, true, "exe", "summary=not upgraded: MSTeams is installed as an MSIX package")]
    [InlineData(-2147024809, false, "msix", "summary=not upgraded: MSTeams is installed as an MSIX package")]
    [InlineData(-2147024809, false, "exe", "summary= ")]
    [InlineData(-1978335159, true, "msix", "summary= ")]
    public void WingetScript_SaysAnMsixAppCannotBeUpgradedAsSystem(int code, bool appx, string type, string expected)
    {
        var result = WingetFunctions($$"""
            $AppName = 'MSTeams'; $AppId = 'Microsoft.Teams'; $source = 'winget'
            function Get-AppxPackage { param([switch] $AllUsers, [string] $Name, $ErrorAction) if (${{(appx ? "true" : "false")}}) { [pscustomobject]@{ Name = $Name } } }
            function FakeWinget { 'Found Microsoft Teams [Microsoft.Teams]'; 'Installer:'; '  Installer Type: {{type}}' }
            $winget = 'FakeWinget'
            $code = {{code}}
            $script:FailureSummary = $null
            if ($code -eq -2147024809 -and (Test-InstalledAsMsix)) { $script:FailureSummary = 'not upgraded: ' + $AppName + ' is installed as an MSIX package' }
            "summary=$($script:FailureSummary) "
            """);
        if (result is null)
        {
            return;
        }

        Assert.Contains(expected, result.Value.Output);
        Assert.Contains("if ($code -eq -2147024809 -and (Test-InstalledAsMsix)) {", WingetUpgradeScript.Build());
    }

    /// <summary>
    /// Under the script's 'Stop', Windows PowerShell 5.1 turns a native command's stderr line into a terminating error even
    /// when it is redirected, so winget writing a warning would end the run in a stack trace (review of IP-1170). Pwsh 7 no
    /// longer does that for a native command, so the stand-in writes its stderr line with Write-Error, which 'Stop' turns
    /// into a terminating error in both.
    /// </summary>
    [Fact]
    public void WingetScript_AStderrLineFromWinget_EndsNothingInTheMsixOrStartChecks()
    {
        var result = WingetFunctions("""
            $ErrorActionPreference = 'Stop'
            $AppName = 'MSTeams'; $AppId = 'Microsoft.Teams'; $source = 'winget'
            function Get-AppxPackage { param([switch] $AllUsers, [string] $Name, $ErrorAction) }
            function NoisyWinget { Write-Error 'a warning on stderr'; '  Installer Type: msix' }
            $winget = 'NoisyWinget'
            "msix=$(Test-InstalledAsMsix)"
            "starts=$(Test-WingetStarts -Path 'NoisyWinget')"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains("msix=True", result.Value.Output);
        Assert.Contains("starts=True", result.Value.Output);
    }

    /// <summary>
    /// PowerShell 7.7 ships only as an MSIX, so a server's PowerShell 7.4.7 MSI failed 0x8A15008E on every run (Dec 2026),
    /// and Kintsugi never swaps PowerShell's MSI out (scheduled tasks run pwsh.exe by its path). A package it will not swap
    /// gets the newest version its installed technology can take instead: 7.6.9, the long-term release, still has an MSI.
    /// Versions are tried newest first, six at most, and only for 0x8A15008E.
    /// </summary>
    [Theory]
    // what goes wrong, expected in the output
    [InlineData("", "code=0 calls= slept=0 downloads=0 upgrades=7.7.1.0|7.7.0.0|7.6.9.0 end")]
    [InlineData("", "upgraded PowerShell 7.4.7.0-x64 to 7.6.9.0, the newest version its installed technology can take")]
    // Already on 7.6.9: nothing newer suits the MSI, and the failure says so.
    [InlineData("$script:upgradeAnswers.Remove('7.6.9.0')", "code=-1978335090 calls= slept=0 downloads=0 upgrades=7.7.1.0|7.7.0.0|7.6.9.0 end")]
    [InlineData("$script:upgradeAnswers.Remove('7.6.9.0')", "no newer version of PowerShell 7.4.7.0-x64 comes in the installed one's technology, and Kintsugi never uninstalls PowerShell 7.4.7.0-x64")]
    // The version that suits ran and failed: that failure is the one reported.
    [InlineData("$script:upgradeAnswers['7.6.9.0'] = 1603", "code=1603 calls= slept=0 downloads=0 upgrades=7.7.1.0|7.7.0.0|7.6.9.0 end")]
    // No installer for this host is the next one down too.
    [InlineData("$script:upgradeAnswers['7.7.0.0'] = -1978335216", "code=0 calls= slept=0 downloads=0 upgrades=7.7.1.0|7.7.0.0|7.6.9.0 end")]
    [InlineData("$script:showCode = -1978335212", "code=-1978335090 calls= slept=0 downloads=0 upgrades= end")]
    [InlineData("$script:versions = @('7.9.0.0', '7.8.2.0', '7.8.1.0', '7.8.0.0') + $script:versions; foreach ($v in @('7.9.0.0', '7.8.2.0', '7.8.1.0', '7.8.0.0')) { $script:upgradeAnswers[$v] = -1978335090 }", "code=-1978335090 calls= slept=0 downloads=0 upgrades=7.9.0.0|7.8.2.0|7.8.1.0|7.8.0.0|7.7.1.0|7.7.0.0 end")]
    // Only for 0x8A15008E: the other code is left as it was.
    [InlineData("$reinstallCode = -1978334956", "code=-1978334956 calls= slept=0 downloads=0 upgrades= end")]
    // A package Kintsugi does reinstall goes on to the reinstall, as before.
    [InlineData("$AppId = 'pdfforge.PDFArchitect'", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1 upgrades= end")]
    public void WingetScript_UpgradesWithinTheInstalledTechnology_WhatItWillNotSwap(string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{ReinstallHarness}}
            $AppName = 'PowerShell 7.4.7.0-x64'
            $AppId = 'Microsoft.PowerShell'
            $script:versions = @('7.7.1.0', '7.7.0.0', '7.6.9.0', '7.6.8.0', '7.4.7.0')
            $script:upgradeAnswers = @{ '7.7.1.0' = -1978335090; '7.7.0.0' = -1978335090; '7.6.9.0' = 0 }
            $reinstallCode = -1978335090
            {{mischief}}
            $code = Invoke-ReinstallForUpgrade -Code $reinstallCode
            "code=$code calls=$($script:calls -join '|') slept=$($script:slept) downloads=$($script:downloads.Count) upgrades=$($script:upgrades -join '|') end"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(expected, result.Value.Output);
    }

    // What a Surface Pro 9 showed on 9 Dec 2026, on top of ReinstallHarness: DisplayLink 10.1's x64 package installed, the
    // ARM64 12.3 package's upgrade stopping in RemoveExistingProducts with Error 1723, and winget's download of 12.3
    // holding the ARM64 MSI. WMI and Windows Installer's COM object are Windows-only, so they answer from variables.
    private const string ForeignArchitectureHarness = """
        $AppName = 'DisplayLink Graphics'
        $AppId = 'DisplayLink.GraphicsDriver'
        $script:downloadedName = 'DisplayLink_arm64.msi'
        $script:logLines = @(
            'MSI (s) (68:88) [09:42:35:568]: Product: DisplayLink Graphics -- Error 1723. There is a problem with this Windows Installer package. A DLL required for this install to complete could not be run.',
            'Action ended 9:42:35: InstallExecute. Return value 3.',
            'Action ended 9:42:35: RemoveExistingProducts. Return value 3.')
        $script:arm64 = $true
        $script:installedPlatform = 'x64'
        $script:installedEntries = @([pscustomobject]@{ ProductCode = '{4268BABA-3245-4D33-A663-BED34A61BCAD}'; DisplayVersion = '10.1.2762.0' })
        function Test-Arm64Windows { $script:arm64 }
        function Get-InstalledMsiEntry { param([string] $Name) $script:installedEntries }
        function Get-InstalledMsiPlatform { param([string] $ProductCode) $script:installedPlatform }
        function Get-MsiPlatform { param([string] $Path) if ($Path -like '*arm64*') { 'Arm64' } else { 'x64' } }
        """;

    /// <summary>
    /// An ARM64 PC holding the x64 build of DisplayLink 10.1 failed its upgrade to the ARM64 12.3 build on every cycle:
    /// the ARM64 package's RemoveExistingProducts could not run the old package's x64 custom action (Error 1723,
    /// 0x8A150049). The owner decided on 9 Dec 2026 that this is reinstalled like 0x8A150114 and 0x8A15008E, and only
    /// when every part of it holds: the log's 1723 and RemoveExistingProducts, ARM64 Windows, one installed product built
    /// for another platform, and an ARM64 MSI in winget's download. Anything short of that keeps the installed version.
    /// </summary>
    [Theory]
    // what differs from the Surface Pro 9, expected in the output
    [InlineData("", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData("", "the installed DisplayLink Graphics is its x64 build, which the upgrade to this ARM64 PC's own build cannot remove (Error 1723)")]
    [InlineData("$script:installedPlatform = 'Intel'", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData("function Get-MsiPlatform { param([string] $Path) if ($Path -like '*arm64*') { 'Intel' } else { 'x64' } }", "code=0 calls=uninstall/20|install/25 slept=0 downloads=1")]
    [InlineData("$script:downloadedName = 'DisplayLink_Win10RS.msi'; function Get-MsiPlatform { param([string] $Path) 'Intel' }", "holds no ARM64 MSI (it holds: DisplayLink_Win10RS.msi (Intel))")]
    [InlineData("$script:arm64 = $false", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:installedPlatform = 'Arm64'", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:installedPlatform = $null", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:installedEntries = @()", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:installedEntries = @($script:installedEntries[0], $script:installedEntries[0])", "code=-1978335159 calls= slept=0 downloads=0")]
    // 1723 somewhere else, or RemoveExistingProducts failing for another reason, is not this.
    [InlineData("$script:logLines = @($script:logLines[0], 'Action ended 9:42:35: InstallFinalize. Return value 3.')", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:logLines = @($script:logLines[1], $script:logLines[2])", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:logLines = @()", "code=-1978335159 calls= slept=0 downloads=0")]
    // Only on 0x8A150049, the code an MSI's own failure reaches winget as.
    [InlineData("$code = 1603", "code=1603 calls= slept=0 downloads=0")]
    // Nothing is removed unless what replaces it is the ARM64 build, and the usual checks still apply.
    [InlineData("$script:downloadedName = 'DisplayLink_Win10RS.msi'", "holds no ARM64 MSI (it holds: DisplayLink_Win10RS.msi (x64)), so the installed one was kept")]
    [InlineData("$script:downloadedName = 'DisplayLink_Win10RS.msi'", "code=-1978335159 calls= slept=0 downloads=1")]
    [InlineData("$script:signatureStatus = 'NotSigned'", "has no valid signature (status NotSigned), so the installed one was kept")]
    [InlineData("$AppId = 'Microsoft.Edge'", "code=-1978335159 calls= slept=0 downloads=0")]
    [InlineData("$script:answers.uninstall = @(1603)", "summary=not reinstalled: the installed DisplayLink Graphics is its x64 build, which the upgrade to this ARM64 PC's own build cannot remove (Error 1723), and winget uninstall exited with 0x00000643")]
    public void WingetScript_ReinstallsAnX64BuildAnArm64UpgradeCannotRemove_OnlyWhenEveryPartHolds(string mischief, string expected)
    {
        var result = WingetFunctions($$"""
            {{ReinstallHarness}}
            {{ForeignArchitectureHarness}}
            $code = -1978335159
            {{mischief}}
            Set-Content -LiteralPath $installerLog -Value $script:logLines
            $code = Invoke-ReinstallForUpgrade -Code $code
            Remove-Item -LiteralPath $installerLog -Force -ErrorAction SilentlyContinue
            "code=$code calls=$($script:calls -join '|') slept=$($script:slept) downloads=$($script:downloads.Count)"
            "summary=$($script:FailureSummary)"
            "leftover=$(if ($script:downloadDir) { Test-Path -LiteralPath $script:downloadDir } else { 'none' })"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(expected, result.Value.Output);
        Assert.DoesNotContain("leftover=True", result.Value.Output);
    }

    private const string AppInstallerOfferHarness = """
        $src = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path (Join-Path $src 'x64') -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $src 'x64/Microsoft.VCLibs.140.00.UWPDesktop_x64.appx') -Value 'dependency'
        Compress-Archive -Path (Join-Path $src 'x64') -DestinationPath (Join-Path $src 'DesktopAppInstaller_Dependencies.zip')
        Set-Content -LiteralPath (Join-Path $src 'Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle') -Value 'bundle'
        Set-Content -LiteralPath (Join-Path $src 'e53e159d_License1.xml') -Value '<License />'
        function Hash($name) { (Get-FileHash -LiteralPath (Join-Path $src $name) -Algorithm SHA256).Hash.ToLowerInvariant() }
        $offer = [pscustomobject]@{ version = 'v1.29.380'; files = @(
            [pscustomobject]@{ role = 'bundle'; name = 'Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle'; sha256 = (Hash 'Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle') },
            [pscustomobject]@{ role = 'dependencies'; name = 'DesktopAppInstaller_Dependencies.zip'; sha256 = (Hash 'DesktopAppInstaller_Dependencies.zip') },
            [pscustomobject]@{ role = 'license'; name = 'e53e159d_License1.xml'; sha256 = (Hash 'e53e159d_License1.xml') }) }
        function Get-KintsugiServer { 'https://kintsugi.example.com:8443' }
        function Invoke-RestMethod { [CmdletBinding()] param([switch] $UseBasicParsing, [string] $Uri) $offer }
        function Invoke-WebRequest { [CmdletBinding()] param([switch] $UseBasicParsing, [string] $Uri, [string] $OutFile)
            Copy-Item -LiteralPath (Join-Path $src ([uri]::UnescapeDataString(($Uri -split '/')[-1]))) -Destination $OutFile }
        $script:signedBy = 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
        function Get-AuthenticodeSignature { [CmdletBinding()] param([string] $FilePath)
            [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = $script:signedBy } } }
        $script:provisioned = @()
        function Add-AppxProvisionedPackage { [CmdletBinding()] param([switch] $Online, [string] $PackagePath, [string] $LicensePath, [switch] $SkipLicense)
            $script:provisioned += [IO.Path]::GetFileName($PackagePath) }
        """;

    [Theory]
    // what goes wrong, host's winget version, expected in the output
    [InlineData("", "1.10.390", "result=1.29.380 provisioned=Microsoft.VCLibs.140.00.UWPDesktop_x64.appx,Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle")]
    [InlineData("$offer.files[0].sha256 = '00'", "1.10.390", "does not match the SHA-256 Kintsugi lists for it")]
    [InlineData("$script:signedBy = 'CN=Someone Else, O=Someone Else'", "1.10.390", "is signed, but not by Microsoft Corporation")]
    [InlineData("$offer.files[1].name = '../escape.zip'", "1.10.390", "names an unexpected file")]
    // A zip the server lists the right hash for, with an entry that would unpack outside its folder.
    [InlineData("Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [IO.Compression.ZipFile]::Open((Join-Path $src 'DesktopAppInstaller_Dependencies.zip'), 'Update'); [void] $z.CreateEntry('../escape.appx'); $z.Dispose(); $offer.files[1].sha256 = (Hash 'DesktopAppInstaller_Dependencies.zip')", "1.10.390", "has an entry outside its folder: ../escape.appx")]
    [InlineData("", "1.29.380", "no newer than this host's 1.29.380")]
    public void WingetScript_InstallsKintsugisAppInstallerOnlyWhenEveryFileChecksOut(string mischief, string hostWinget, string expected)
    {
        var result = WingetFunctions($$"""
            {{AppInstallerOfferHarness}}
            {{mischief}}
            $result = Install-AppInstallerFromKintsugi -CliVersion ([version]'{{hostWinget}}')
            "result=$result provisioned=$($script:provisioned -join ',')"
            Remove-Item -LiteralPath $src -Recurse -Force
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(expected, result.Value.Output);
        if (!expected.StartsWith("result=1.29.380", StringComparison.Ordinal))
        {
            Assert.Contains("result= provisioned=", result.Value.Output);
        }
    }

    [Theory]
    // Product codes and their packed form as they were read off a real host's registry.
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}", "F89F7F93C8A34B346B3C77F84B240B04")]
    [InlineData("{6A470C74-8F7F-44AA-B3D6-F0781D4C8351}", "47C074A6F7F8AA443B6D0F87D1C43815")]
    [InlineData("{a054eca7-c4c2-405b-8cb3-253e5a4c5609}", "7ACE450A2C4CB504C83B52E3A5C46590")]
    [InlineData("Mozilla Firefox 154.0 (x64 en-US)", "")]
    [InlineData("39F7F98F-3A8C-43B4-B6C3-778FB442B040", "")] // no braces: not an MSI product key
    public void WingetScript_PacksAProductCodeTheWayWindowsInstallerStoresIt(string productCode, string expected)
    {
        var result = WingetFunctions($"ConvertTo-PackedProductCode '{productCode}'");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(expected, result.Value.Output.Trim());
    }

    [Theory]
    [InlineData("9NKSQGP7F2NH", "msstore")] // a Microsoft Store product id
    [InlineData("XP8BT8DW290MPQ", "msstore")] // the 14-character form
    [InlineData("9WZDNCRFJ3PS", "msstore")]
    [InlineData("Mozilla.Firefox", "winget")]
    [InlineData("7zip.7zip", "winget")] // starts with a digit, but has the dot every winget-pkgs id has
    [InlineData("Microsoft.VCLibs.140.00", "winget")]
    [InlineData("Google.Chrome", "winget")]
    [InlineData("abcdefghij12", "winget")] // not upper case
    [InlineData("ABCDEFGHIJKL", "winget")] // no digit
    [InlineData("9NKSQGP7", "winget")] // too short
    public void WingetScript_SendsAStoreIdToMsstoreAndEveryOtherIdToWinget(string id, string expected)
    {
        var result = WingetFunctions($"Get-PackageSource -Id '{id}'");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(expected, result.Value.Output.Trim());
    }

    /// <summary>
    /// What the blocker list names on a whole fleet that carries RemoveWindowsStore=1: a host whose Store app was removed
    /// is told so, and the policy is named only where Windows honours it. On Pro it was the red herring every stuck host
    /// reported while about eighty others with the same value updated normally.
    /// </summary>
    [Theory]
    // edition, Store app installed, expected in the list ("" = no blockers), must not appear
    [InlineData("Professional", false, "the Microsoft Store app is not installed for any user", "RemoveWindowsStore")]
    [InlineData("Professional", true, "", "RemoveWindowsStore")]
    [InlineData("Enterprise", true, "RemoveWindowsStore=1, honoured on this Enterprise edition", "not installed")]
    [InlineData("Education", false, "the Microsoft Store app is not installed for any user", "could not be read")]
    public void WingetScript_NamesAMissingStoreApp_AndThePolicyOnlyWhereWindowsHonoursIt(string edition, bool storeInstalled, string expected, string absent)
    {
        var store = storeInstalled ? "[pscustomobject]@{ Version = '22510.1401.12.0' }" : "@()";
        var result = WingetFunctions($$"""
            function Get-AppxPackage { [CmdletBinding()] param([switch] $AllUsers, [string] $Name)
                if ($Name -eq 'Microsoft.WindowsStore') { return {{store}} }
                [pscustomobject]@{ Version = '1.29.280.0'; Status = 'Ok'; PackageUserInformation = @([pscustomobject]@{ InstallState = 'Installed' }) }
            }
            function Get-Service { [CmdletBinding()] param([string] $Name) [pscustomobject]@{ StartType = 'Manual' } }
            function Get-PolicyValue { param([string] $Path, [string] $Name)
                switch ($Name) { 'RemoveWindowsStore' { 1 } 'EditionID' { '{{edition}}' } default { $null } }
            }
            (@(Get-StoreUpdateBlockers) -join ' | ')
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        var output = result.Value.Output.Trim();
        if (expected.Length == 0)
        {
            Assert.Equal("", output);
        }
        else
        {
            Assert.Contains(expected, output);
        }

        Assert.DoesNotContain(absent, output);
    }

    [Theory]
    // package version, winget version, latest release, expected reason ("" = nothing to repair)
    [InlineData("", "", "", "App Installer is not installed")]
    [InlineData("1.26.5.0", "1.10.390", "1.12.390", "App Installer 1.26.5.0 is below the minimum 1.27.0")]
    [InlineData("1.27.2.0", "1.10.390", "1.12.390", "winget 1.10.390 is behind the latest release 1.12.390")] // the numbering mix-up: package >= minimum, winget behind
    [InlineData("1.27.2.0", "1.10.390", "v1.12.390", "winget 1.10.390 is behind the latest release 1.12.390")] // a tag with its v
    [InlineData("1.27.2.0", "1.12.390", "1.12.390", "")]
    [InlineData("1.27.2.0", "1.13.0", "v1.12.390", "")]
    [InlineData("1.27.2.0", "1.10.390", "", "")] // the latest release could not be read: no proof, no repair (and Invoke-WingetSelfHeal then fails, below)
    [InlineData("1.27.2.0", "", "1.12.390", "")] // winget's version could not be read
    public void WingetScript_RepairsOnlyWhenEitherNumberingProvesItIsBehind(string package, string cli, string latest, string expected)
    {
        static string V(string value) => value.Length == 0 ? "$null" : $"([version]'{value}')";
        var latestArgument = latest.Length == 0 ? "$null" : $"'{latest}'";
        var result = WingetFunctions(
            $"$reason = Get-RepairReason -PackageVersion {V(package)} -CliVersion {V(cli)} -LatestVersion {latestArgument} -Minimum ([version]'1.27.0')\nif ($reason) {{ $reason }} else {{ '' }}");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(expected, result.Value.Output.Trim());
    }

    [Theory]
    [InlineData("The operation has timed out.", "could not read the latest winget release")]
    [InlineData("The request was aborted: Could not create SSL/TLS secure channel.", "Blocked: network / SSL inspection while reading the latest winget release")]
    public void WingetScript_SelfHeal_FailsWhenItCannotReadTheLatestRelease_InsteadOfReportingNothingToRepair(string message, string expected)
    {
        // The package is at or above the minimum, so only the latest release could say winget is behind. Exiting 0
        // without it left the row Update Available, re-running every cycle.
        var result = WingetFunctions(
            "$MinimumAppInstallerVersion = [version]'1.27.0'\n"
            + "function Get-AppInstallerVersion { [version]'1.27.2.0' }\n"
            + "function Get-WingetCliVersion { [version]'1.10.390' }\n"
            + $"function Get-LatestVersion {{ param($AppId) throw [System.Net.WebException]::new('{message.Replace("'", "''", StringComparison.Ordinal)}') }}\n"
            + "$code = @(Invoke-WingetSelfHeal)\n\"code=$($code[-1])\"");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(expected, result.Value.Output);
        Assert.Contains("code=1", result.Value.Output);
        Assert.DoesNotContain("nothing to repair", result.Value.Output);
    }

    [Theory]
    [InlineData("The operation has timed out.", false)] // a slow GitHub is not SSL inspection
    [InlineData("The request was aborted: Could not create SSL/TLS secure channel.", true)]
    [InlineData("The remote certificate is invalid according to the validation procedure.", true)]
    [InlineData("Proxy authentication required", true)]
    [InlineData("The remote name could not be resolved: 'github.com'", true)]
    public void WingetScript_CallsOnlyRealInspectionBlocked_NotAPlainTimeout(string message, bool blocked)
    {
        var result = WingetFunctions(
            "function Make-Err($m) { try { throw [System.Net.WebException]::new($m) } catch { $_ } }\n"
            + $"Test-NetworkOrTlsError (Make-Err '{message.Replace("'", "''", StringComparison.Ordinal)}')");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Equal(blocked ? "True" : "False", result.Value.Output.Trim());
    }

    [Fact]
    public void WingetScript_LatestVersion_SkipsAPreRelease_ButKeepsOneWhenItIsAllThereIs()
    {
        var result = WingetFunctions(
            "function Invoke-RestMethod { [CmdletBinding()] param($Method, $Headers, $Uri) @([pscustomobject]@{ type = 'dir'; name = '2.0.0-rc1' }, [pscustomobject]@{ type = 'dir'; name = '2.0.0' }, [pscustomobject]@{ type = 'dir'; name = '1.9.0' }) }\n"
            + "$AppName = 'Some App'\n\"stable=$(Get-LatestVersion -AppId 'Some.App')\"\n"
            + "function Invoke-RestMethod { [CmdletBinding()] param($Method, $Headers, $Uri) @([pscustomobject]@{ type = 'dir'; name = '3.0.0-beta' }) }\n\"only=$(Get-LatestVersion -AppId 'Some.App')\"");
        if (result is null)
        {
            return;
        }

        Assert.Contains("stable=2.0.0", result.Value.Output);
        Assert.Contains("only=3.0.0-beta", result.Value.Output);
    }

    [Fact]
    public void WingetScript_LatestVersion_WhenTheGitHubApiIsRateLimited_ReadsTheRepositoryPage()
    {
        var result = WingetFunctions(
            "function Invoke-RestMethod { throw 'Response status code does not indicate success: 403 (rate limit exceeded).' }\n"
            + "function Invoke-WebRequest { [CmdletBinding()] param([switch] $UseBasicParsing, $Headers, $Uri) [pscustomobject]@{ Content = '<a href=\"/microsoft/winget-pkgs/tree/master/manifests/s/Some/App/9.0\">9.0</a><a href=\"/microsoft/winget-pkgs/tree/master/manifests/s/Some/App/10.1\">10.1</a><a href=\"/microsoft/winget-pkgs/tree/master/manifests/s/Some/App/10.1/Some.App.yaml\">y</a>' } }\n"
            + "$AppName = 'Some App'\n\"latest=$(Get-LatestVersion -AppId 'Some.App')\"\n"
            + "function Invoke-WebRequest { throw 'page down' }\n"
            + "try { Get-LatestVersion -AppId 'Some.App' } catch { \"error=$($_.Exception.Message)\" }");
        if (result is null)
        {
            return;
        }

        Assert.Contains("latest=10.1", result.Value.Output);
        // Both sources failing reports the API's error, the first one, not the page's.
        Assert.Contains("error=Response status code does not indicate success: 403", result.Value.Output);
    }

    [Theory]
    // package version, winget version, expected text in the failure
    [InlineData("", "1.10.390", "App Installer is not installed")]
    [InlineData("1.26.5.0", "1.10.390", "App Installer 1.26.5.0 is below the minimum 1.27.0")]
    [InlineData("1.27.2.0", "1.10.390", "winget 1.10.390 is behind the latest release 1.12.390")]
    public void WingetScript_SelfHeal_WithNoKintsugiCopy_FallsBackToTheStore_AndStaysFailed(string package, string cli, string expected)
    {
        static string V(string value) => value.Length == 0 ? "$null" : $"([version]'{value}')";
        var result = WingetFunctions(
            "$MinimumAppInstallerVersion = [version]'1.27.0'\n"
            + $"function Get-AppInstallerVersion {{ {V(package)} }}\n"
            + $"function Get-WingetCliVersion {{ {V(cli)} }}\n"
            + "function Get-LatestVersion { param($AppId) '1.12.390' }\n"
            // An older server, or one whose copy is not filled yet: nothing may then be downloaded or installed.
            + "function Get-KintsugiServer { 'https://kintsugi.example.com:8443' }\n"
            + "function Invoke-RestMethod { throw 'Response status code does not indicate success: 404 (Not Found).' }\n"
            + "function Invoke-WebRequest { throw 'nothing may be downloaded' }\n"
            + "function Add-AppxProvisionedPackage { throw 'nothing may be installed' }\n"
            + "$code = @(Invoke-WingetSelfHeal)\n\"code=$($code[-1])\"");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains("code=1", result.Value.Output);
        Assert.Contains(expected, result.Value.Output);
        Assert.Contains("Kintsugi has no copy of App Installer to offer yet: Response status code does not indicate success: 404", result.Value.Output);
        Assert.Contains("Kintsugi's copy of App Installer was not installed (see above), so the Microsoft Store has to deliver the update", result.Value.Output);
        Assert.DoesNotContain("nothing may be downloaded", result.Value.Output);
        Assert.DoesNotContain("nothing may be installed", result.Value.Output);
    }

    [Theory]
    // winget after installing Kintsugi's copy, expected exit code, expected text
    [InlineData("1.12.390", "code=0", "winget is now 1.12.390")]
    [InlineData("1.11.0", "code=1", "winget 1.11.0 is behind the latest release 1.12.390 after installing Kintsugi's copy")]
    public void WingetScript_SelfHeal_InstallsKintsugisCopy_AndSucceedsOnlyWhenWingetIsThenCurrent(string after, string code, string expected)
    {
        var result = WingetFunctions($$"""
            $MinimumAppInstallerVersion = [version]'1.27.0'
            function Get-AppInstallerVersion { [version]'1.27.2.0' }
            $script:cliReads = 0
            function Get-WingetCliVersion { $script:cliReads++; if ($script:cliReads -eq 1) { [version]'1.10.390' } else { [version]'{{after}}' } }
            function Get-LatestVersion { param($AppId) '1.12.390' }
            function Install-AppInstallerFromKintsugi { param($CliVersion) [version]'{{after}}' }
            function Invoke-StoreUpdateScan { throw 'the Store is only the fallback' }
            $code = @(Invoke-WingetSelfHeal)
            "code=$($code[-1])"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains(code, result.Value.Output);
        Assert.Contains(expected, result.Value.Output);
        Assert.DoesNotContain("the Store is only the fallback", result.Value.Output);
    }

    [Fact]
    public void WingetScript_SelfHeal_SucceedsWhenAppInstallerAndWingetAreCurrent()
    {
        var result = WingetFunctions(
            "$MinimumAppInstallerVersion = [version]'1.27.0'\n"
            + "function Get-AppInstallerVersion { [version]'1.27.2.0' }\n"
            + "function Get-WingetCliVersion { [version]'1.12.390' }\n"
            + "function Get-LatestVersion { param($AppId) '1.12.390' }\n"
            + "$code = @(Invoke-WingetSelfHeal)\n\"code=$($code[-1])\"");
        if (result is null)
        {
            return;
        }

        Assert.Equal(0, result.Value.ExitCode);
        Assert.Contains("code=0", result.Value.Output);
        Assert.Contains("nothing to repair", result.Value.Output);
    }

    private static string Between(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        var end = text.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"could not find '{from}' .. '{to}' in the script");
        return text[start..end];
    }

    /// <summary>Runs bash with the given arguments and, optionally, text on stdin. Null when there is no bash.</summary>
    private static (int ExitCode, string Output)? Bash(string[] arguments, string? stdin)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo("bash")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(info)!;
            if (stdin is not null)
            {
                process.StandardInput.Write(stdin);
            }

            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [Fact]
    public void ChocolateyScript_UpgradesUnattended_AndAddressesChocolateyItselfByTheSameId()
    {
        var script = ChocolateyUpgradeScript.Build();

        Assert.Contains("choco upgrade $AppId", script);
        Assert.Contains("-y", script);
        // `chocolatey` is an ordinary package on the same feed and the Windows agent reports the
        // manager's own row with that id (system_info::scan_chocolatey), so nothing is hard-coded
        // for it any more — the same script with a different --appId is the whole self-update.
        Assert.DoesNotContain("'chocolatey'", script);
        Assert.DoesNotContain("_itself", script);
    }

    [Fact]
    public void ChocolateyScript_AfterAnExitZeroUpgrade_ChecksTheInstalledVersionAgainstTheFeed()
    {
        var script = ChocolateyUpgradeScript.Build();

        // An exit 0 that left the package behind (pinned, or an installer that did nothing) must be a failure
        // with the reason, not a silent success; and what choco printed must reach stderr when it fails.
        Assert.Contains("$installedVersion -lt $latestVersion", script);
        Assert.Contains(".nuspec", script);
        Assert.Contains("Select-Object -Last 8", script);
    }

    /// <summary>
    /// A regression guard for a bug that shipped and stayed invisible: `%{redirect_url}` reports the
    /// redirect curl did <em>not</em> follow, so combining it with `-L` makes curl follow the
    /// redirect and report an empty string. Every script using the pair returned no version at all,
    /// which meant a null <c>LatestVersion</c>, which meant <c>updateAvailable</c> false, which meant
    /// the agent's <c>is_patchable</c> said no — the row simply never patched, and nothing anywhere
    /// reported an error. Nothing about that failure is visible without running the script.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllScripts))]
    public void NoScript_CombinesTheRedirectUrlTrickWithFollowRedirects(string script)
    {
        // Vacuous for the two PowerShell scripts by design — they express the same trick as
        // `Invoke-WebRequest -MaximumRedirection 0` plus the Location header, which cannot follow
        // the redirect and so cannot have this bug. The theory covers every script anyway so a new
        // bash one is caught the moment it is added to AllScripts.
        var invocations = script
            .Split('\n')
            // Comments are skipped, not because they don't matter but because the ones next to
            // these calls exist precisely to name the flag that must not appear.
            .Where(line => !line.TrimStart().StartsWith('#'))
            .Where(line => line.Contains("%{redirect_url}"));

        foreach (var line in invocations)
        {
            Assert.DoesNotContain("-fsSL", line);
            Assert.DoesNotContain("--location", line);
        }
    }

    [Theory]
    [InlineData(PlatformBucket.MacOs, ScriptLanguage.Bash)]
    [InlineData(PlatformBucket.Linux, ScriptLanguage.Bash)]
    [InlineData(PlatformBucket.Generic, ScriptLanguage.Bash)]
    [InlineData(PlatformBucket.Windows, ScriptLanguage.PowerShell)]
    public void ScriptLanguages_For_MapsAnOsBucketToItsInterpreter(string platform, ScriptLanguage expected)
    {
        Assert.Equal(expected, ScriptLanguages.For(platform));
    }

    [Theory]
    [InlineData(PackageManagerCatalog.Homebrew, ScriptLanguage.Bash)]
    [InlineData(PackageManagerCatalog.AppStore, ScriptLanguage.Bash)]
    [InlineData(PackageManagerCatalog.Winget, ScriptLanguage.PowerShell)]
    [InlineData(PackageManagerCatalog.Chocolatey, ScriptLanguage.PowerShell)]
    [InlineData(PackageManagerCatalog.Flatpak, ScriptLanguage.Bash)]
    [InlineData(PackageManagerCatalog.Snap, ScriptLanguage.Bash)]
    public void ScriptLanguages_For_MapsAPackageManagerBucketToItsInterpreter(string manager, ScriptLanguage expected)
    {
        Assert.Equal(expected, ScriptLanguages.For(PlatformBucket.ForPackageManager(manager)));
    }

    [Fact]
    public void ScriptLanguages_MatchTheCatalogsOwnDeclaredLanguage()
    {
        // The catalog decides which builder writes a manager's script; ScriptLanguages decides which
        // interpreter validates and runs it. These agreeing is not optional — a mismatch means every
        // version check for that manager fails, LatestVersion stays null, and nothing ever patches.
        foreach (var name in new[]
                 {
                     PackageManagerCatalog.Homebrew, PackageManagerCatalog.AppStore, PackageManagerCatalog.Winget,
                     PackageManagerCatalog.Chocolatey, PackageManagerCatalog.Flatpak, PackageManagerCatalog.Snap
                 })
        {
            Assert.True(PackageManagerCatalog.TryGet(name, out var manager));
            Assert.Equal(manager.Language, ScriptLanguages.For(PlatformBucket.ForPackageManager(name)));
        }
    }

    [Fact]
    public void ScriptLanguages_Interpreter_AndExtension_Pair()
    {
        // pwsh -File refuses a file that isn't .ps1, so these two must move together.
        Assert.Equal("pwsh", ScriptLanguage.PowerShell.Interpreter());
        Assert.Equal(".ps1", ScriptLanguage.PowerShell.FileExtension());
        Assert.Equal("bash", ScriptLanguage.Bash.Interpreter());
        Assert.Equal(".sh", ScriptLanguage.Bash.FileExtension());
    }

    [Fact]
    public void PackageManagerCatalog_DoesNotRecognizeAnUnknownManager()
    {
        Assert.False(PackageManagerCatalog.TryGet("SomeNewManager", out _));
        Assert.False(PackageManagerCatalog.TryGet(null, out _));
    }

    // ---- Software titles: --install / --uninstall (IP-880) ----

    /// <summary>The five managers a software title can name, each with its install and remove commands.</summary>
    public static TheoryData<string, string, string, string> ActionManagers() => new()
    {
        { PackageManagerCatalog.Winget, WingetUpgradeScript.Build(), "& $winget install --exact --id $AppId --source (Get-PackageSource -Id $AppId) --silent", "& $winget uninstall --exact --id $AppId --silent" },
        { PackageManagerCatalog.Chocolatey, ChocolateyUpgradeScript.Build(), "choco install $AppId -y --no-progress --limit-output", "choco uninstall $AppId -y --no-progress --limit-output" },
        { PackageManagerCatalog.Homebrew, HomebrewUpgradeScript.Build(), "as_brew_owner \"$MODE\" \"$APP_ID\"", "as_brew_owner \"$MODE\" \"$APP_ID\"" },
        { PackageManagerCatalog.Flatpak, FlatpakUpgradeScript.Build(), "flatpak install --system --noninteractive --assumeyes flathub \"$APP_ID\"", "flatpak uninstall --system --noninteractive --assumeyes \"$APP_ID\"" },
        { PackageManagerCatalog.Snap, SnapUpgradeScript.Build(), "snap install \"$APP_ID\"", "snap remove \"$APP_ID\"" },
    };

    [Theory]
    [MemberData(nameof(ActionManagers))]
    public void ActionManagers_ScriptsImplementInstallAndUninstall_AsWholeTokens(string manager, string script, string install, string uninstall)
    {
        Assert.True(PackageManagerCatalog.TryGet(manager, out var entry));
        Assert.True(entry.SupportsActions);
        Assert.Equal(script, entry.BuildScript());

        Assert.True(ScriptContract.Supports(script, ScriptContract.Install));
        Assert.True(ScriptContract.Supports(script, ScriptContract.Uninstall));
        Assert.Contains(install, script);
        Assert.Contains(uninstall, script);
    }

    [Theory]
    [MemberData(nameof(ActionManagers))]
    public void ActionManagers_ScriptsAreIdempotent_TheyCheckBeforeActing(string manager, string script, string install, string uninstall)
    {
        _ = manager;
        _ = install;
        _ = uninstall;
        // Every script either asks whether the package is there first or treats the manager's own
        // "already installed" / "not installed" result as success; both print or exit 0 without acting.
        Assert.True(
            script.Contains("already in the wanted state", StringComparison.Ordinal) || script.Contains("-1978335135", StringComparison.Ordinal),
            "an action mode must exit 0 when the host is already in the wanted state");
    }

    [Fact]
    public void SnapScript_PassesClassic_OnlyForAClassicConfinementSnap()
    {
        var script = SnapUpgradeScript.Build();

        // The store reports the confinement on each channel line of `snap info`; only a classic snap
        // gets the wider grant, and a strict one is installed as before.
        Assert.Contains("snap_info=$(snap info \"$APP_ID\" 2>/dev/null || true)", script);
        Assert.Contains("grep -Eq '^[[:space:]]+[^[:space:]]+:[[:space:]].*[[:space:]]classic$' <<<\"$snap_info\"", script);
        // Never piped into grep -q: under pipefail an early exit SIGPIPEs the writer and fails the test.
        Assert.DoesNotContain("snap info \"$APP_ID\" 2>/dev/null | grep", script);
        Assert.Contains("snap install --classic \"$APP_ID\"", script);
        Assert.Contains("else\n      snap install \"$APP_ID\"\n", script);
        Assert.True(
            script.IndexOf("snap info \"$APP_ID\"", StringComparison.Ordinal) < script.IndexOf("snap install --classic", StringComparison.Ordinal),
            "the confinement must be read before installing");
    }

    [Fact]
    public void WingetScript_RepairsItsOwnRowOnUpdateOnly_AndInstallsFromTheIdsSource()
    {
        var script = WingetUpgradeScript.Build();

        // The App Installer check is winget's own --update. Without the mode guard it would also answer
        // --install/--uninstall for winget's own row, exiting 0 or 1 on the wrong question.
        Assert.Contains("if ($Mode -eq 'update' -and (Test-IsWingetItself)) {", script);
        // Get-PackageSource is defined once, before both commands that use it.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(script, "function Get-PackageSource"));
        Assert.True(script.IndexOf("function Get-PackageSource", StringComparison.Ordinal)
            < script.IndexOf("& $winget install", StringComparison.Ordinal));
        // An uninstall names no source: a filter would turn "installed outside winget" into
        // "not installed", which counts as success, and the app would never be removed.
        Assert.Contains("& $winget uninstall --exact --id $AppId --silent", script);
        Assert.Contains("winget $Mode exited with $(Get-ExitCodeText $code)", script);
    }

    [Fact]
    public void AppStore_DoesNotSupportActions_BecauseMasInstallNeedsTheTrackId()
    {
        Assert.True(PackageManagerCatalog.TryGet(PackageManagerCatalog.AppStore, out var appStore));
        Assert.False(appStore.SupportsActions);
        Assert.False(ScriptContract.Supports(AppStoreUpgradeScript.Build(), ScriptContract.Install));
    }

    [Theory]
    [InlineData("Homebrew", "macOS")]
    [InlineData("App Store", "macOS")]
    [InlineData("winget", "Windows")]
    [InlineData("Chocolatey", "Windows")]
    [InlineData("Flatpak", "Linux")]
    [InlineData("Snap", "Linux")]
    public void Catalog_KnowsEachManagersOperatingSystem(string manager, string os)
    {
        Assert.True(PackageManagerCatalog.TryGet(manager, out var entry));
        Assert.Equal(os, entry.OperatingSystem);
    }

    [Fact]
    public void PowerShellArgumentParsing_AcceptsBothActionModes_AsWholeArguments()
    {
        var parsing = PowerShellUpgradeScript.ArgumentParsing;

        Assert.Contains("'--install' { if ($Mode) { Show-Usage }; $Mode = 'install' }", parsing);
        Assert.Contains("'--uninstall' { if ($Mode) { Show-Usage }; $Mode = 'uninstall' }", parsing);
    }

    [Fact]
    public void HomebrewScript_RunsActionsAsThePrefixOwner_NeverAsRoot()
    {
        var script = HomebrewUpgradeScript.Build();

        // The daemon runs every action row as root, and Homebrew refuses root.
        Assert.Contains("brew_owner=$(stat -f %Su \"$brew_home\")", script);
        Assert.Contains("sudo -u \"$brew_owner\" -H", script);
        Assert.Contains("[ \"$brew_owner\" = \"root\" ]", script);
        // The --update path is unchanged: it still upgrades by name, as the logged-in user.
        Assert.Contains("brew upgrade \"$APP_NAME\"", script);
    }

    [Theory]
    [InlineData("--install", true)]
    [InlineData("x --install y", true)]
    [InlineData("'--install'", true)]
    [InlineData("--install)", true)]
    [InlineData("--installed", false)]
    [InlineData("--install-dir", false)]
    [InlineData("--install_x", false)]
    [InlineData("--uninstall", false)]
    [InlineData("", false)]
    public void ScriptContract_Supports_MatchesTheModeAsAWholeToken(string script, bool expected)
    {
        Assert.Equal(expected, ScriptContract.Supports(script, ScriptContract.Install));
    }

    [Fact]
    public void ScriptContract_Supports_DoesNotFindInstallInsideUninstall()
    {
        Assert.False(ScriptContract.Supports("--uninstall", ScriptContract.Install));
        Assert.True(ScriptContract.Supports("--uninstall", ScriptContract.Uninstall));
        Assert.False(ScriptContract.Supports(null, ScriptContract.Uninstall));
    }

    [Fact]
    public void ScriptContract_ModeFor_MapsEachAction()
    {
        Assert.Equal("--install", ScriptContract.ModeFor("Install"));
        Assert.Equal("--uninstall", ScriptContract.ModeFor("Uninstall"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScriptContract.ModeFor("Upgrade"));
    }

    private static string UninstallBlock(string script)
    {
        var start = script.IndexOf("function Get-PerUserMsiProducts {", StringComparison.Ordinal);
        var end = script.IndexOf("$ranSilent = $false", start, StringComparison.Ordinal);
        return script[start..end];
    }

    /// <summary>IP-1264, 1: a per-user MSI is found through Windows Installer's own API and removed as its owner through a
    /// one-shot Interactive task (S4U was refused on the HP), never from a user-hive value and never as SYSTEM.</summary>
    [Fact]
    public void WingetScript_UninstallRemovesAPerUserMsiAsItsOwner_FoundThroughWindowsInstaller()
    {
        var script = WingetUpgradeScript.Build();
        var block = UninstallBlock(script);

        Assert.Contains("'ProductsEx', 'GetProperty', $null, $installer, @('', 's-1-1-0', 2)", block);
        Assert.Contains("'InstallProperty', 'GetProperty'", block);
        Assert.Contains("'InstalledProductName'", block);
        Assert.Contains(@"'^S-1-(5-21|12-1)(-\d+)+$'", block);
        Assert.Contains("ConvertTo-PackedProductCode $product.ProductCode", block);
        Assert.Contains("-LogonType Interactive -RunLevel Limited", block);
        Assert.Contains("who is not signed in; it is removed the next time they are", block);
        Assert.Contains("(Join-Path $env:SystemRoot 'System32\\msiexec.exe')", block);
        Assert.Contains("-Argument \"/x $ProductCode /qn /norestart\"", block);
        Assert.Contains("$taskPath = '\\Kintsugi\\'", block);
        Assert.Contains("Remove $(ConvertTo-PackedProductCode $ProductCode) for $Sid", block);
        Assert.Contains("-ExecutionTimeLimit (New-TimeSpan -Minutes 20) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries", block);
        Assert.Contains("ReleaseComObject", block);
        // the unregister is in a finally, after the try that registers and runs the task
        var register = block.IndexOf("Register-ScheduledTask", StringComparison.Ordinal);
        var finallyAt = block.IndexOf("} finally {", register, StringComparison.Ordinal);
        Assert.True(register >= 0 && finallyAt > register && block.IndexOf("Unregister-ScheduledTask", finallyAt, StringComparison.Ordinal) > finallyAt);
        // never a user hive, never SYSTEM, and only in the uninstall branch, after winget's own uninstall
        Assert.DoesNotContain("HKEY_USERS", block);
        Assert.DoesNotContain("HKU:", block);
        Assert.DoesNotContain("ServiceAccount", block);
        Assert.Equal(1, CountOf(script, "Register-ScheduledTask"));
        var call = System.Text.RegularExpressions.Regex.Matches(script, @"^\s*Remove-PerUserMsiProducts\s*$", System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.Single(call);
        Assert.True(call[0].Index > script.IndexOf("$wingetExit = Invoke-WingetUninstall", StringComparison.Ordinal));
        Assert.True(call[0].Index < script.IndexOf("winget $Mode exited with", StringComparison.Ordinal));
    }

    // A stub Get-PerUserMsiProducts answers with one product; a stub Invoke-MsiexecAsOwner records who it was asked to run
    // msiexec for and answers with the given code.
    [Theory]
    // 1605 (already gone for that person) and 3010 are successes
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}", "S-1-5-21-1-2-3-1001", 1605, "RUN {39F7F98F-3A8C-43B4-B6C3-778FB442B040} S-1-5-21-1-2-3-1001", "Windows Installer did not find Kintsugi Test App for that person (S-1-5-21-1-2-3-1001) (msiexec exited 1605)")]
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}", "S-1-12-1-1-2-3-4", 3010, "RUN {39F7F98F-3A8C-43B4-B6C3-778FB442B040} S-1-12-1-1-2-3-4", "msiexec exited 3010")]
    // any other code is an error line
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}", "S-1-5-21-1-2-3-1001", 1603, "RUN {39F7F98F-3A8C-43B4-B6C3-778FB442B040} S-1-5-21-1-2-3-1001", "could not remove Kintsugi Test App, installed for one person (S-1-5-21-1-2-3-1001): msiexec exit 1603")]
    // a bad SID (SYSTEM, a trailing command) and a bad code are refused with the reason, and nothing is run
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}", "S-1-5-18", 0, "NOTHING", "which is not a user account SID, so it was skipped")]
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040}", "S-1-5-21-1-2-3-1001; calc", 0, "NOTHING", "which is not a user account SID, so it was skipped")]
    [InlineData("not-a-code", "S-1-5-21-1-2-3-1001", 0, "NOTHING", "is not a product code, so it was skipped")]
    [InlineData("{39F7F98F-3A8C-43B4-B6C3-778FB442B040} /x", "S-1-5-21-1-2-3-1001", 0, "NOTHING", "is not a product code, so it was skipped")]
    public void WingetScript_PerUserRemoval_ValidatesTheCodeAndTheSidBeforeRunningAnything(string code, string sid, int msiexecExit, string ran, string said)
    {
        var result = WingetFunctions($$"""
            $AppName = 'Kintsugi Test App'
            $script:ran = @()
            function Get-PerUserMsiProducts { return , @([pscustomobject]@{ ProductCode = '{{code}}'; UserSid = '{{sid}}' }) }
            function Test-UserSignedIn { param([string] $Sid) return $true }
            function Invoke-MsiexecAsOwner { param([string] $ProductCode, [string] $Sid) $script:ran += "RUN $ProductCode $Sid"; return [int64] {{msiexecExit}} }
            Remove-PerUserMsiProducts *>&1 | ForEach-Object { "$_" }
            "ran=$(if ($script:ran.Count -eq 0) { 'NOTHING' } else { $script:ran -join ',' })"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Contains($"ran={ran}", result.Value.Output);
        Assert.Contains(said, result.Value.Output);
    }

    // The uninstall branch run for real in pwsh against a fake winget that answers from a queue of "printed text|exit code",
    // Windows Installer busy for busyPolls polls, and no real sleeping (the clock moves instead). The output carries one
    // "[winget call]" per winget call and one "[slept]" per wait.
    private static (int ExitCode, string Output)? RunUninstallWithQueue(string[] answers, int busyPolls, string afterDefinitions = "function Get-PerUserMsiProducts { return , @() }", string beforeBlock = "function Test-WingetListed { return $true }")
    {
        var dir = Directory.CreateTempSubdirectory("kintsugi-uninstall-queue-");
        try
        {
            var queue = Path.Combine(dir.FullName, "answers.txt");
            var counter = Path.Combine(dir.FullName, "counter.txt");
            var fake = Path.Combine(dir.FullName, "fake-winget.ps1");
            File.WriteAllLines(queue, answers);
            File.WriteAllText(counter, "0");
            File.WriteAllText(
                fake,
                $$"""
                $q = @(Get-Content -LiteralPath '{{queue}}')
                $n = [int] (Get-Content -LiteralPath '{{counter}}')
                Set-Content -LiteralPath '{{counter}}' -Value ($n + 1)
                '[winget call]'
                $row = $q[[Math]::Min($n, $q.Count - 1)] -split '\|'
                if ($row[0]) { $row[0] }
                $i = [array]::IndexOf($args, '--log'); if ($i -ge 0) { Set-Content -LiteralPath $args[$i + 1] -Value 'log' }
                exit ([int] $row[1])
                """);
            return WingetFunctions($$"""
                $Mode = 'uninstall'
                $AppId = 'Test.App'
                $AppName = 'Kintsugi Test App Nobody Installed'
                $winget = '{{fake}}'
                $script:busy = {{busyPolls}}
                $script:clock = [datetime] '2026-12-18 10:00:00'
                function Test-InstallerBusy { return ($script:busy -gt 0) }
                function Start-Sleep { param([int] $Seconds) $script:busy--; $script:clock = $script:clock.AddSeconds($Seconds); [Console]::Out.WriteLine('[slept]') }
                function Get-Date { param([string] $Format) return $script:clock }
                {{beforeBlock}}
                {{ActionModesText(WingetUpgradeScript.Build()).Replace("$ranSilent = $false", afterDefinitions + "\n$ranSilent = $false", StringComparison.Ordinal)}}
                """);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    // IP-1264, 2: 1618 from the installer, or 0x8A150102 from winget, is waited out and the same uninstall run once more; no
    // other code is. Not busy: no wait at all. Busy for 3 polls: three 15 s sleeps.
    [Theory]
    [InlineData("Uninstall failed with exit code: 1618|-1978335184,done|0", 0, 0, 2, true)]
    [InlineData("Installer failed with exit code: 1618|-1978335184,done|0", 0, 0, 2, true)]
    [InlineData("|-1978334974,done|0", 0, 0, 2, true)]
    [InlineData("|-1978334974,done|0", 3, 3, 2, true)]
    // the rerun that fails too is not run a third time
    [InlineData("Uninstall failed with exit code: 1618|-1978335184,Uninstall failed with exit code: 1618|-1978335184", 0, 0, 2, false)]
    // any other code runs once
    [InlineData("Uninstall failed with exit code: 1603|-1978335184,done|0", 0, 0, 1, false)]
    [InlineData("|1603,done|0", 0, 0, 1, false)]
    public void WingetScript_UninstallWaitsOutAnInstallerThatIsBusy_AndRunsOnceMore(string queue, int busyPolls, int sleeps, int wingetCalls, bool succeeds)
    {
        var result = RunUninstallWithQueue(queue.Split(','), busyPolls);
        if (result is null)
        {
            return;
        }

        Assert.Equal(wingetCalls, CountOf(result.Value.Output, "[winget call]"));
        Assert.Equal(sleeps, CountOf(result.Value.Output, "[slept]"));
        Assert.Equal(succeeds ? 0 : 1, result.Value.ExitCode);
        Assert.Equal(wingetCalls == 2, result.Value.Output.Contains("another installation was running; the uninstall is run once more now that Windows Installer is free", StringComparison.Ordinal));
    }

    /// <summary>IP-1264 review, finding 4: the per-user removal's finish path. winget answers 1605; the stubbed Windows
    /// Installer lists one per-user product, which the stubbed owner-run removes; with nothing left the run exits 0. The stubs are
    /// put after the block's own function definitions, so they win over the real ones.</summary>
    [Theory]
    [InlineData(0, 0, true)]
    // the product is still registered afterwards: the run fails
    [InlineData(0, 1, false)]
    // the removal failed: it fails
    [InlineData(1603, 0, false)]
    public void WingetScript_PerUserRemovalThatLeavesNothing_ExitsZero_OtherwiseTheFailureStands(int msiexecExit, int leftBehind, bool succeeds)
    {
        var result = RunUninstallWithQueue(
            ["Uninstall failed with exit code: 1605|-1978335184"],
            0,
            $$"""
            $script:present = $true
            $script:registered = 1
            function Test-UserSignedIn { param([string] $Sid) return $true }
            function Get-PerUserMsiProducts { if ($script:registered -gt 0) { return , @([pscustomobject]@{ ProductCode = '{39F7F98F-3A8C-43B4-B6C3-778FB442B040}'; UserSid = 'S-1-5-21-1-2-3-1001' }) } return , @() }
            function Invoke-MsiexecAsOwner { param([string] $ProductCode, [string] $Sid) if ({{msiexecExit}} -eq 0) { $script:present = $false; $script:registered = {{leftBehind}} } return [int64] {{msiexecExit}} }
            """,
            "function Test-WingetListed { return $script:present }");
        if (result is null)
        {
            return;
        }

        Assert.Equal(succeeds ? 0 : 1, result.Value.ExitCode);
        Assert.Equal(msiexecExit == 0, result.Value.Output.Contains("removed Kintsugi Test App Nobody Installed, installed for one person (S-1-5-21-1-2-3-1001)", StringComparison.Ordinal));
    }

    /// <summary>The person who owns a per-user product is not signed in: nothing is run, the reason is said, and the run fails.</summary>
    [Fact]
    public void WingetScript_PerUserRemoval_LeavesAProductWhoseOwnerIsNotSignedIn()
    {
        var result = WingetFunctions("""
            $AppName = 'Kintsugi Test App'
            $script:ran = @()
            function Get-PerUserMsiProducts { return , @([pscustomobject]@{ ProductCode = '{39F7F98F-3A8C-43B4-B6C3-778FB442B040}'; UserSid = 'S-1-5-21-1-2-3-1001' }) }
            function Test-UserSignedIn { param([string] $Sid) return $false }
            function Invoke-MsiexecAsOwner { param([string] $ProductCode, [string] $Sid) $script:ran += 'RUN'; return [int64] 0 }
            Remove-PerUserMsiProducts *>&1 | ForEach-Object { "$_" }
            "ran=$($script:ran.Count)"
            """);
        if (result is null)
        {
            return;
        }

        Assert.Contains("Kintsugi Test App is installed for one person (S-1-5-21-1-2-3-1001), who is not signed in; it is removed the next time they are", result.Value.Output);
        Assert.Contains("ran=0", result.Value.Output);
    }

    /// <summary>A Windows Installer that is still busy at the ten-minute deadline is waited for 40 times and left alone: the
    /// running msiexec.exe processes are named (PID, minutes, command line cut to 200 characters) and nothing is stopped.</summary>
    [Fact]
    public void WingetScript_UninstallStillBusyAtTheDeadline_NamesTheRunningMsiexecAndKillsNothing()
    {
        var script = WingetUpgradeScript.Build();
        var wait = script[script.IndexOf("function Wait-InstallerFree {", StringComparison.Ordinal)..];
        wait = wait[..wait.IndexOf("return $false\n}", StringComparison.Ordinal)];
        Assert.DoesNotContain("Stop-Process", wait);
        Assert.DoesNotContain("taskkill", wait);

        var result = WingetFunctions($$"""
            $script:busy = 1000
            $script:clock = [datetime] '2026-12-18 10:00:00'
            function Test-InstallerBusy { return $true }
            function Start-Sleep { param([int] $Seconds) $script:clock = $script:clock.AddSeconds($Seconds); [Console]::Out.WriteLine('[slept]') }
            function Get-Date { param([string] $Format) return $script:clock }
            function Get-CimInstance { param($ClassName, $Filter, $ErrorAction) return @([pscustomobject]@{ ProcessId = 4242; CreationDate = [datetime] '2026-12-18 09:55:00'; CommandLine = ('x' * 500) }) }
            $free = Wait-InstallerFree *>&1 | ForEach-Object { "$_" }
            $free
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(40, CountOf(result.Value.Output, "[slept]"));
        Assert.Contains("msiexec.exe PID 4242, running 15 minutes: " + new string('x', 200) + "\n", result.Value.Output.Replace("\r", string.Empty));
        Assert.DoesNotContain(new string('x', 201), result.Value.Output);
    }

    [Fact]
    public void WingetScript_UninstallWaitsForWindowsInstallerAfterASilentUninstallerAndBeforeTheListCheck()
    {
        var modes = ActionModesText(WingetUpgradeScript.Build());
        var loop = modes.IndexOf("$ranSilent = $true", StringComparison.Ordinal);
        var wait = modes.IndexOf("[void] (Wait-InstallerFree)", loop, StringComparison.Ordinal);
        var list = modes.IndexOf("if (-not (Test-WingetListed))", wait, StringComparison.Ordinal);
        Assert.True(loop >= 0 && wait > loop && list > wait);
        // one definition of the mutex test, composed before the action modes and shared with the upgrade path
        Assert.Equal(1, CountOf(WingetUpgradeScript.Build(), "function Test-InstallerBusy {"));
        Assert.True(WingetUpgradeScript.Build().IndexOf("function Test-InstallerBusy {", StringComparison.Ordinal) < WingetUpgradeScript.Build().IndexOf("# --install / --uninstall: idempotent", StringComparison.Ordinal));
    }

    /// <summary>IP-1264, 3: a Visual C++ bundle's dd_ log is read from SystemTemp as well as Temp (Windows 11 24H2 and later).</summary>
    [Theory]
    [InlineData("SystemTemp", true)]
    [InlineData("Temp", true)]
    [InlineData("Elsewhere", false)]
    public void WingetScript_VcRedistEvidence_ReadsTheBundleLogFromTempAndSystemTemp(string folder, bool found)
    {
        var result = WingetFunctions($$"""
            $root = Join-Path ([IO.Path]::GetTempPath()) ('windir-' + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path (Join-Path $root '{{folder}}') -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $root '{{folder}}\dd_vcredist_amd64_20261218.log') -Value 'MSI (s) Error 1603: the bundle failed here'
            $env:WINDIR = $root
            $installerLog = Join-Path $root 'none.log'
            $script:WingetOutput = @('Installer failed with exit code: 1603')
            @(Get-InstallerEvidence) -join '|'
            Remove-Item -LiteralPath $root -Recurse -Force
            """);
        if (result is null)
        {
            return;
        }

        Assert.Equal(found, result.Value.Output.Contains("the bundle failed here", StringComparison.Ordinal));
    }
}
