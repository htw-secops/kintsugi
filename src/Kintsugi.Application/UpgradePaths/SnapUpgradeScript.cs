namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Builds the fixed --appName/--appId/--update-version/--update/--install/--uninstall script for a snap. Shared between
/// the "Find Upgrade Paths" research flow
/// (<see cref="Commands.ResearchApplicationUpgradePath.ResearchApplicationUpgradePathCommandHandler"/>)
/// and registration-time seeding (<c>RegisterApplicationsCommandHandler</c>) so both only ever
/// produce this one script shape — never AI-generated, since snapd's upgrade mechanics are already
/// fully known and there's nothing to research.
/// </summary>
/// <remarks>
/// <para>
/// One script for snapd's own row and every snap it manages, with no branch between them: snapd
/// genuinely *is* a snap, published on the same store under the name "snapd" — which is the id the
/// Linux agent reports its own row with — so `snap refresh snapd` is the same operation as
/// `snap refresh firefox` with a different <c>--appId</c>. Every manager's script is one text now
/// (see <see cref="RecognizedPackageManager.BuildScript"/>); Homebrew, winget and Flatpak have to
/// branch at runtime to get there, Snap and Chocolatey simply do not need to. Sharing the text means
/// the rows share a signature and one human review covers all of them (see
/// <c>IUpgradePathRepository.FindExistingSignatureForScriptAsync</c>).
/// </para>
/// <para>
/// The snap is never baked into the returned text — <c>--appId</c> carries it at runtime — so
/// <see cref="Build"/> returns byte-identical content for every snap on every host.
/// </para>
/// <para>
/// Snap qualifies for the catalog because the Snap Store answers "what is the latest version of
/// this snap" over plain HTTP, which is what lets <c>--update-version</c> run on the API server
/// rather than the managed host. One caveat comes with that: the store publishes a version per
/// architecture, and this reads the first stable entry, so a mixed-architecture fleet can be told a
/// version that belongs to a different architecture than a given host's. The consequence is bounded
/// — <c>snap refresh</c> is idempotent and exits 0 when there is nothing to do — but it is the
/// reason a per-host package manager like apt could never be handled this way at all.
/// </para>
/// </remarks>
public static class SnapUpgradeScript
{
    public static string Build()
    {
        return """
            #!/bin/bash
            set -euo pipefail

            usage() {
              echo "Usage: $0 --appName <name> --appId <id> (--update-version|--update|--install|--uninstall)" >&2
              exit 1
            }

            APP_ID=""
            MODE=""
            while [ $# -gt 0 ]; do
              case "$1" in
                --appName) shift 2 ;;
                --appId) APP_ID="$2"; shift 2 ;;
                --update-version) [ -n "$MODE" ] && usage; MODE="update-version"; shift ;;
                --update) [ -n "$MODE" ] && usage; MODE="update"; shift ;;
                --install) [ -n "$MODE" ] && usage; MODE="install"; shift ;;
                --uninstall) [ -n "$MODE" ] && usage; MODE="uninstall"; shift ;;
                *) usage ;;
              esac
            done
            [ -n "$APP_ID" ] || usage
            [ -n "$MODE" ] || usage

            latest_version() {
              local response
              # The Snap-Device-Series header is required; the store rejects the request without it.
              response=$(curl -fsSL -H 'Snap-Device-Series: 16' \
                "https://api.snapcraft.io/v2/snaps/info/${APP_ID}?fields=version") || return 1

              # channel-map is ordered stable-first, so the first "version" is the current stable
              # release. Read with grep/sed rather than jq, which the API server is not guaranteed
              # to have.
              local version
              version=$(printf '%s' "$response" \
                | grep -o '"version"[[:space:]]*:[[:space:]]*"[^"]*"' \
                | head -1 \
                | sed -E 's/.*"([^"]*)"$/\1/')

              [ -n "$version" ] || return 1
              printf '%s' "$version"
            }

            if [ "$MODE" = "update-version" ]; then
              version=$(latest_version) || { echo "could not determine the latest version" >&2; exit 1; }
              printf '%s\n' "$version"
              exit 0
            fi

            # Every mode below runs on the managed host itself, as root from a systemd service, whose
            # PATH does not include /snap/bin on any distribution by default.
            export PATH="$PATH:/snap/bin"
            if ! command -v snap >/dev/null 2>&1; then
              echo "snapd is not installed" >&2
              exit 1
            fi

            # --install / --uninstall: software titles, as root, idempotent. Whether the snap is there is
            # asked first, so an install of something present or a removal of something absent changes
            # nothing. snapd is the one snap that cannot remove itself this way.
            if [ "$MODE" = "install" ] || [ "$MODE" = "uninstall" ]; then
              if [ "$APP_ID" = "snapd" ]; then
                echo "snapd cannot install or remove itself; use the distribution's own package manager" >&2
                exit 1
              fi
              if snap list "$APP_ID" >/dev/null 2>&1; then
                present=yes
              else
                present=no
              fi
              if { [ "$MODE" = "install" ] && [ "$present" = "yes" ]; } || { [ "$MODE" = "uninstall" ] && [ "$present" = "no" ]; }; then
                echo "$APP_ID is already in the wanted state; nothing to do"
                exit 0
              fi
              if [ "$MODE" = "install" ]; then
                # A classic-confinement snap (code, slack, ...) refuses to install without --classic,
                # and the store says which kind a snap is: `snap info` ends each channel line with
                # "classic" for one. Only then is the flag passed, since it is a wider grant.
                # Captured first and read from a here-string, not piped: under pipefail, grep -q
                # exiting on the first match can SIGPIPE `snap info` mid-write, fail the pipeline,
                # and send a classic snap down the plain branch, intermittently.
                snap_info=$(snap info "$APP_ID" 2>/dev/null || true)
                if grep -Eq '^[[:space:]]+[^[:space:]]+:[[:space:]].*[[:space:]]classic$' <<<"$snap_info"; then
                  snap install --classic "$APP_ID"
                else
                  snap install "$APP_ID"
                fi
              else
                snap remove "$APP_ID"
              fi
              exit 0
            fi

            # Idempotent: exits 0 with "has no updates available" when already current. A snap that is open
            # (opentofu, kubectl, VS Code) is refused with "has running apps"; it is then refreshed once more
            # with --ignore-running, which installs the new revision while the open app keeps running its old
            # one until it is closed. Any other failure is the failure, with snap's own words.
            if refresh_output=$(snap refresh "$APP_ID" 2>&1); then
              printf '%s\n' "$refresh_output"
              exit 0
            else
              refresh_status=$?
            fi
            printf '%s\n' "$refresh_output" >&2
            case "$refresh_output" in
              *"has running apps"*)
                echo "$APP_ID is open; refreshing it anyway (the open app keeps its old version until it is closed)" >&2
                exec snap refresh --ignore-running "$APP_ID"
                ;;
            esac
            exit "$refresh_status"
            """;
    }
}
