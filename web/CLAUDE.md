# The admin UI (`web/`)

Loaded when Claude reads files under `web/`. The root `CLAUDE.md` carries the rules that apply
before you get here — the `/api/admin/` prefix, `[RequireAdminSession]`, and the nginx location
precedence a new route depends on.

`web/` is a Flutter web application. `nginx/Dockerfile` compiles it and bakes the bundle into the
nginx image, which is why that image is built rather than pulled: `docker compose up -d --build`
has to stay the one documented way to run the system, and a bundle built on somebody's laptop and
mounted in would make that untrue on a clean checkout.

**Four layers, and the dependency arrow points inwards.** `domain/` holds entities, narrow
repository interfaces and use cases, and knows nothing about JSON or HTTP; `data/` implements those
interfaces and owns every mapping; `presentation/` holds the BLoCs and screens and depends on use
cases; `core/` holds the transport, theme, router and `core/di/injection.dart`, which is the only
file in the app that names a concrete implementation. The repository interfaces are deliberately one
screen's worth each rather than one per layer — a BLoC that reads hosts cannot see the route that
signs a script.

**Entities extend `Equatable` for a reason that is not tidiness.** The screens poll, so value
equality is what makes a poll that finds nothing new emit an identical state and rebuild nothing.

**`GET /api/session` is the bootstrap, and the only anonymous route added for the UI.** It reports
`authenticationSettingsSaved`, `authenticationEnabled` and `signedIn`, which is exactly the state
`Program.cs`'s middleware used to act on by redirecting. It cannot be gated: it is the route that
tells a caller whether to sign in, so gating it would leave a fresh deploy unable to reach the screen
that configures a provider. Everything else the UI calls carries `[RequireAdminSession]`.

**Sign-in stays server-side, and that is a decision rather than an omission.** The client's sign-in
button is a whole-page navigation to `GET /api/auth/challenge`; the provider comes back to
`/signin-oidc`, still handled by the OpenIdConnect handler, which sets the cookie
`[RequireAdminSession]` reads. A browser-side code flow would make this a public client, and
`AuthenticationSettings` requires a client secret precisely because it is a confidential one —
Google's web-application clients require it at the token endpoint regardless, so a browser exchange
would have broken a provider the settings screen offers.

**An expired cookie has to be handled centrally, and getting this wrong is a regression the
migration nearly shipped.** When the UI was Razor Pages, an expired session was answered by an
unconditional 302 that the operator could not miss. A client that only reads JSON gets a 401 — and
if each screen renders that as an error string, an expired session looks like "Not signed in."
printed above a stale table, with the sign-out button hidden because the session the client is
holding still says signed-in. So `ApiClient` raises `UnauthorizedNotifier` on any 401 and
`SessionBloc` re-reads `GET /api/session` when it does, which routes to the sign-in screen through
the same gate a page load would have used. `/api/session` itself is excluded from that
announcement, or a 401 there would loop; a 401 from it is handled where it lands instead, as a
session needing sign-in rather than as a broken server — `UnauthorizedApiException` is an
`ApiException`, so the general clause would otherwise pin the client to the "cannot reach Kintsugi"
screen whose only action re-reads that same route.

**Browser-driven routes live under `/api/admin/`, and the prefix is load-bearing.** `/api/applications`
and `/api/patching-policy` are *inside* nginx's exact-match agent regex, so a browser-driven route on
either path demands a fleet client certificate the browser has not got — and the failure is a 403
with nothing in the C# to explain it. The prefix cannot collide with that regex however it grows.

**nginx's location precedence is the one thing in `default.conf` not to get creative with.** nginx
remembers the longest matching *prefix* and then evaluates regex locations — unless that prefix
carries `^~`, which tells it to stop. So `^~ /api` would become the longest match for `/api/host`,
the agent block's regex would never be consulted, and every agent-only route would be served with no
client certificate at all. The block is a plain `location /api` for that reason. The SPA fallback
(`try_files $uri $uri/ /index.html`) is the last location in the file, so a new server-side route
means adding a location above it or the client answers it with `index.html` — a 200 containing
markup, much harder to diagnose than a 404.

**The UI polls; it does not push.** The three background coordinators already expose their progress
as `*-status` routes designed to be polled, so there is no push channel to consume and adding one
would be new protocol for a UI that only reads. `core/bloc/polling.dart` is the shared mixin. What
changed relative to the pages this replaced is what happens with the answer: a poll emits a state
and the affected widgets rebuild, rather than calling `window.location.reload()`.

**Every list is one `KintsugiTable`, and its header row is where the layout goes wrong.** Three
things there are load-bearing and each of them shipped broken. A header label is routinely wider
than the column beneath it — "Hosts Installed On" sits over a count badge, "Actions" over one icon
— and a `Row` that cannot fit its child does not shrink it, it paints it over the next column, so
the label is `Flexible` and wraps to a second line. `Table` centres a cell vertically by default,
and only some header cells carry a filter control, so the labels of the ones that do not floated to
the middle of the height those set; the header cells are `TableCell(verticalAlignment: top)`
individually, **not** the table's `defaultVerticalAlignment`, because the body rows and the
expanded instructions panel do want the middle default. And a `Text` cannot make a word narrower,
so `_labelFloor` sizes every column to at least the longest *word* in its label — applied in the
widget rather than left as a minimum each screen remembers per column, which is exactly the
coupling nothing would have enforced.

**`_labelFloor` only covers the header, and the same break happens under it.** Nothing measures a
*cell*, and a `StatusChip` is as unbreakable as a header word — one uppercase token that a `Text`
cannot narrow. The CVE Reporting table's Exploited column was hand-set to 120px, which is 1.7px
less than "EXPLOITED" needed in the chip's face at the time, and it rendered "EXPLOITE" above "D". So size
such a column by measurement rather than by eye: `TableColumnSpec.forContent(StatusChip.widthFor(
context, label))` adds the cell gutters to what the chip actually lays out at. Pinned in
`test/presentation/status_chip_width_test.dart`, whose assertions are font-independent — the
runner resolves no web font, so what they check is that `widthFor` agrees with what the chip
draws and that the agreement is tight rather than lucky slack.

Two consequences worth holding onto. `minWidth` is a floor, not a width: the table takes the
panel's full width when there is more of it, which means that width has to be measured **outside**
the horizontal `SingleChildScrollView` — one gives its child an unbounded width by definition, so
a `LayoutBuilder` inside reads `maxWidth` as infinity every time and the table lays out at exactly
`minWidth` on every display. And set `minWidth` from what the *cells* need, because the panel's
horizontal scrollbar is the only thing between a reader and the last column, and on web that
scrollbar is not drawn until something scrolls. `test/presentation/table_header_layout_test.dart`
pins all of it at a width narrow enough to force every case; none of them throws in a release
build, and none is visible in a table whose labels happen to be short.

**Enums cross the wire as names or as ordinals depending on the type, and that must not be
"fixed".** `UpgradePathStatus`, `UpgradeMethod`, `ScriptApprovalPublishOutcome`,
`RemoteControlConsent`, `RemoteControlSessionKind`, `SoftwareMode` and `SoftwareScriptState` carry converters and write their names; `HostStatus`, `AiProvider`, `AuthProvider`, `AuditProvider`,
`PatchingTimeUnit` and `AgentPackageImportOutcome` have none, so System.Text.Json writes their
ordinals. Turning on a global string-enum converter would break the fleet: all three agents read
some of these as ordinals — `clients/*/src/policy.rs` parses `interval_unit` as a `u8`.
`web/lib/core/network/json_reader.dart` reads whichever form arrives; declaration order in
`web/lib/domain/entities/enums.dart` is therefore load-bearing. `UpgradeMethod` is written back as
a *name*, because `LenientEnumConverter` reads nothing else.

**Two things about the image build that each cost a build to learn.** The Flutter stage is pinned to
`linux/amd64` because Flutter publishes no arm64 Linux SDK, so on Apple Silicon it runs under
emulation and takes minutes. And `.dockerignore` excludes `web/.dart_tool`: its
`package_config.json` records *absolute* paths to the SDK and pub cache of whichever machine ran
`flutter pub get`, so copying it in overwrites the container's own and `dart2js` fails reading
`/Users/<someone>/.pub-cache/...`.

**Styles come from HTW-Infra/htw-style (vendored, never edit). No local style guide. App-only
styles use the HTW tokens.** This UI looks like every other HTW app, and the one difference is
mechanical: Flutter paints to a canvas and cannot load CSS. So htw-style's `htw.css` is vendored
into `web/htw/htw.css` by htw-style's own `scripts/sync-to-app.sh --plain <kintsugi>/web .
<version>` (which also writes `web/.htw-style-version`) — never served, never edited — and
`core/theme/kintsugi_palette.dart` mirrors its tokens, each field commented with the token it is.
`test/core/htw_style_test.dart` holds both ends: it is htw-style's vendored-file check ported to
Dart (an edited copy, or a version that disagrees with `.htw-style-version`, fails), and it compares
every palette field with the token it names, the dark palette with the `--htw-dark-*` tokens
htw-style added for this app in 2.2.0. So a restyle is: change htw-style, release it, re-sync, and
let that test say which fields to follow. A colour, radius or shadow chosen in this repo is the
thing to avoid; a new widget reads `context.palette`, the radii are htw-style's scale (4, 6, 8, 10,
12, 999), and buttons are `PrimaryButton` and `SecondaryButton`, the guide's pills.

Three consequences of the canvas worth knowing:

- **The face is Liberation Sans, and that is Arial.** htw-style's stack is `Arial, …, "Liberation
  Sans", sans-serif`, a system font, but the canvas cannot see system fonts, so "Arial" would land
  in Flutter's fallback. Liberation Sans is Arial-metric (same advance widths) and in that stack;
  it and Liberation Mono are bundled under `assets/fonts/` (SIL OFL, licence beside them). Nothing
  is fetched from a font CDN, which `google_fonts` used to do on every load.
- **Capitals are for labels, never buttons or headings.** Table headers, badges, form labels and the
  `<h3>` eyebrow are uppercased by the widget (Flutter has no `text-transform`); `PrimaryButton`,
  `SecondaryButton`, the sidebar and the page and section headings draw their text as written. A
  test that finds a button by its label uses the label as the source spells it.
- **The sidebar is navy in both themes**, the UI guide's sidebar, with the reverse HTW logo — the
  official HTW logo SVGs rasterised to `assets/img/` rather than an SVG package for two images. The Kintsugi artwork stays as the favicon and app icons.

**Company branding sits on top of the HTW style and changes as little of it as it can.** Settings >
Appearance lets a company set an accent colour, a picture behind the app and its own logo, stored
company-wide (`GET`/`PUT /api/admin/settings/appearance`; the name and logo stay on the patching policy).
Three rules keep it inside the style:

- **The accent is htw-style's own escape hatch, and nothing wider.** `htw.css` says every action is one
  colour, `--htw-action`, and that an app "may set the `--htw-action-*` tokens, and nothing else".
  `KintsugiPalette.withAccent` therefore changes only that family (the action, its hover, the text on
  it, its tint and the tint's text, and the nav pill) and moves the shade until it reads: 4.6:1 on both
  the page and the card, 6:1 for the tint's text. A pale yellow is darkened on the light theme, a navy
  lightened on the dark one. `test/core/theme_accent_test.dart` checks every preset and the extremes
  (white, black, pale yellow, navy, grey) and that no other colour moved. `htw_style_test.dart`
  compares the constant palettes, which a runtime accent does not touch. No accent set means HTW
  blue exactly as htw-style has it, never a re-derived copy.
- **A picture stays visible, and what sits on it is glass.** Under the picture a 30% cover; panels, the
  page header, alert banners and the navy sidebar turn to frosted glass (`core/widgets/frosted.dart`:
  60% page colour, 14px blur; the sidebar's own navy at 78%). `Frosted` is an inherited widget in
  `core/`, set by `AppShell`, so a panel works without any cubit above it and `core/` does not
  depend on `presentation/`. Text never sits straight on the picture: that is what the frosted
  header is for.
- **A company logo replaces the HTW one and does not move.** The logo spot
  (`presentation/shell/logo_spot.dart`) shows the HTW logo, or a company's own on a light plate (an
  uploaded PNG is as likely to be dark lettering as light, and the sidebar is navy). There is no
  rotation and no setting for one. The company logo is the patching policy's, so setting it here also
  puts it on every agent's patch pop-up, and the screen says so.

**The theme key is coupled to `web/web/index.html` by hand.** `ThemeCubit` stores the choice through
`shared_preferences`, which namespaces its keys under `flutter.`, so the inline script that paints
the background before Flutter boots looks for `flutter.kintsugi-theme`. Renaming it in one place
needs renaming in the other; nothing checks that they agree.

**Text is selectable app-wide, and the line that does it needs an Overlay it has to bring itself.**
Flutter web paints its text into a canvas, so there is no DOM for the browser's own selection to act
on and *nothing* is selectable unless a `SelectionArea` says so. `main.dart` puts one in
`MaterialApp.builder`, which is inside the `Theme` and `Localizations` the selection toolbar needs
and above the Navigator — so it covers the routes `AppShell` does not (sign-in, the
cannot-reach-Kintsugi screen) and both dialogs, which are routes pushed on that same Navigator. It
is wrapped in `Overlay.wrap` because `SelectableRegion` asserts an `Overlay` ancestor (it floats its
toolbar and magnifier in one) and `builder` runs above the Navigator that would otherwise supply
one; without it the first frame throws "No Overlay widget found" — **in debug only, since it is an
assert**, so a clean `flutter build web --release` says nothing about it and only running the app
does. `test/presentation/text_selection_test.dart` pumps that same arrangement for exactly that
reason.

Its focus node is supplied rather than defaulted, for `skipTraversal`, and that argument is not
tidiness either: on web — and *only* on web — `SelectableRegion` wraps its child in a `Stack`
holding an `HtmlElementView` for the browser's own right-click menu, the browser reports a
view-focus change before that Stack's first layout, and the traversal sort reads every node's
`rect`, which asserts `hasSize` on a render object that has none. Skipping traversal keeps the node
out of the sort. **No test in `web/test/` can catch that one**: `kIsWeb` is false under `flutter
test`, so the VM never builds that `Stack`. `cd web && flutter run -d chrome` and reading the
console is the only detector, which makes it worth doing after any change to this wiring.

Two things follow. **Do not use `SelectableText` in `lib/`**: inside a `SelectionArea` it is a
selection *island* that a drag starting outside it stops at, so the two that predated this made
their own text the part a drag across the screen excluded — including the script dialog's script,
which is the one thing anyone opens that dialog to copy. And both themes state
`textSelectionTheme.selectionColor`, because Flutter's fallback is a flat 50% grey which on the dark
palette's near-black background is a smear rather than a highlight — a selection that copies
correctly and looks broken.

**Three independent background coordinators** — upgrade-path scan, per-application refresh, and
update-check — each registered twice in `Program.cs`: the concrete type for the hosted service
(which needs writer-side methods) and a narrow interface for Application handlers. Follow that
shape when adding another. Update-check re-runs each resolved script's own `--update-version` mode
and makes no AI call.

**Every upgrade script is one of two languages, decided by its platform bucket.** `ScriptLanguages.For`
maps a bucket to bash (macOS, Linux, Homebrew, App Store, Flatpak, Snap) or PowerShell (Windows,
winget, Chocolatey), and that one function governs three things that must never
disagree: which prompt `BuildScriptGenerationPrompt` writes, which validator checks the result
(`shellcheck` vs `Invoke-ScriptAnalyzer`), and which interpreter `CheckScriptVersionAsync` runs it
under (`bash` vs `pwsh`). That's why the runtime image installs all four; removing any of them
silently degrades generation to fail-open, or leaves `LatestVersion` null — and a null
`LatestVersion` means `updateAvailable` is false, which means the agent's `is_patchable` returns
false, which means **nothing on that platform ever patches**.

**Two AI providers reach Claude, and the difference is which meter they spend.** `Anthropic` calls
`api.anthropic.com` with an API key and bills metered credits. `ClaudeAgentSdk` runs the `claude`
binary the runtime image installs (Anthropic's apt repository, `stable` channel — package-manager
installs never auto-update themselves, so the version answering research runs changes only when the
image is rebuilt) as a `-p --output-format json` subprocess, authenticating with the one-year OAuth
token `claude setup-token` prints, which bills that subscription's included usage instead. Model
output is indistinguishable between the two; only the bill differs, which is why
`ClaudeAgentSdkClient` **removes** `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_PROFILE`
and the three `CLAUDE_CODE_USE_*` variables from the child's environment rather than merely setting
the token: Claude Code's credential precedence ranks every one of them *above*
`CLAUDE_CODE_OAUTH_TOKEN`, so a `.env` that also carries an API key for the `Anthropic` provider —
an entirely ordinary thing for it to carry — would silently move the whole fleet's research back
onto the API. For the same reason `--bare` must never be added to that command line however
attractive its faster startup looks: bare mode does not read `CLAUDE_CODE_OAUTH_TOKEN` at all and
requires an API key. The empty working directory the client runs in exists because `--bare` is
unavailable — without it the CLI reads `.claude/`, `.mcp.json` and `CLAUDE.md` from wherever it
starts. It runs `--permission-mode dontAsk --allowedTools WebSearch,WebFetch` because `-p` starts in
Manual mode on every plan, which would deny the research tools and answer from memory with nothing
to say it had; and deliberately **not** `--dangerously-skip-permissions`, because this container
holds the fleet CA and the signing key.

**`--update-version` always runs on the Linux API server; `--update` always runs on the managed
host.** This split is the whole reason a durable script is generated at all — checking for a new
release costs a subprocess, not an AI call. So `--update-version` may only make HTTP calls (no
`defaults`/`hdiutil` on macOS, no registry/WMI/COM/winget on Windows), while `--update` is free to
use whatever the platform provides. All three prompts say so explicitly; keep them saying it.

Linux is the dangerous one here, and its prompt says so at length. On the other two platforms a
host-local version check simply *fails* on the API server — `defaults` and the registry aren't there.
On Linux the API server is the same kind of machine as the managed host, so `apt-cache policy`,
`rpm -q`, `snap info` and friends all run happily and return the *server's* answer about a
completely different machine. That answer is then stored as `LatestVersion` for every host sharing
the row. Nothing errors.

**Client builds come off GitHub, and the server configures them on the way in.** CI cannot publish
to a Kintsugi server — it has no route to one, and a server's address is deployment detail that
must never be committed — so the released archives carry the `kintsugi.example.com` placeholder and
the direction is reversed. The Clients screen checks the repository's releases on every load and
"Refresh clients" downloads what's newer, rewrites `api_base_url` to this server's own address, and
republishes it locally (`ImportAgentPackagesFromSourceCommandHandler`). That address comes from
`AGENT_API_BASE_URL`, falling back to the address the request arrived on when it is unset.

**The fallback is a guess, and the admin UI's address is frequently the wrong answer.** nginx is
what verifies the agent's client certificate, so anything terminating TLS in front of it — a
gateway, a load balancer, a CDN — ends the mutual-TLS handshake at itself and cannot pass the
certificate on. `AGENT_API_BASE_URL` must name **nginx's own address and `WEB_TLS_PORT`**. Getting
it wrong fails in the quietest way the system has: `/api/host/enroll` is deliberately outside
nginx's client-certificate regex, so the agent enrolls, looks installed, and then 403s on every
authenticated route forever. That is not hypothetical — it shipped, from an earlier version that
derived the address unconditionally and argued it was safe because the plain-HTTP listener only
301s to the TLS one. That argument covers the scheme and the port and misses the front door. The
resolution now happens server-side in `AdminClientsController.ResolveAgentApiBaseUrl` — never from
a value the client supplies, which would be a client-supplied instruction about what to bake into
signed packages — and the screen says out loud when it is falling back.

**A CrowdStrike-managed Windows estate installs from a rendered script instead, and the pinned
checksum is the whole security design.** An estate that pushes software through CrowdStrike does not
have someone downloading a tarball from the Clients screen on each host, so the Windows row's
Download cell carries a second button, "Deploy Script" — a silent PowerShell installer
(`WindowsBootstrapScript`, `GET /api/admin/clients/windows/bootstrap-script`) that downloads the
release archive **from GitHub** and refuses to install it unless its SHA-256 matches a literal
written into the script. Nothing here terminates that GitHub connection, so TLS alone vouches for
nothing — and the realistic threat in an estate running CrowdStrike at all is its own
TLS-inspecting proxy, which holds a certificate the host's trust store accepts. What makes the pin
worth something is that the script arrives through CrowdStrike, a separately authenticated channel,
so the literal is independent of the connection it is checking.

Three consequences follow, and each is a way to break this without noticing.

- **The pin must never be something an administrator types.** A hand-transcribed hash fails closed
  on a wrong paste, and the obvious fix for that failure — re-deriving it from whatever downloaded
  — is not a control at all. So the script is rendered by the server with the hash, `api_base_url`
  and the current enrollment token already in it. That is also why the route is on
  `AdminClientsController` and inherits its `[RequireAdminSession]`: the rendered script carries a
  live credential.
- **`AgentPackage.UpstreamSha256` is not `AgentPackage.Sha256`, and using the latter would fail
  every install.** `Sha256` is over the archive stored here, *after* `api_base_url` was rewritten
  into it; the script downloads the pristine bytes GitHub serves. The import records the upstream
  hash and the URL it came from before the rewriter touches the stream, and
  `RecordUpstreamProvenance` backfills a Windows row that predates the column on the next "Refresh
  clients" — Windows only, since spending a download per platform on a pin nothing else reads would
  be waste on a button people press often. A row that carries no pin renders a reason, never a
  script with an empty one.
- **The button belongs on the row, not in the section header.** It went in beside "Refresh
  clients" first and was missed outright — a reader looking for something to do with the Windows
  build looks at the Windows build's row, and a page-level action bar is where global actions live.
  Both buttons in that cell stay labelled rather than collapsing to an icon, since being found is
  the whole problem the placement fixes.
- **The script installs; it does not upgrade, and it does not reimplement `install.ps1`.** It
  verifies, extracts into a directory stripped to SYSTEM and Administrators (SYSTEM's `$env:TEMP` is
  `C:\Windows\Temp`, which any user may write to — verifying and then extracting somewhere writable
  leaves a window in which the checked bytes and the executed ones are different files), points the
  packaged `config.toml` at this server, and hands off to the archive's own `install.ps1`. A second
  copy of that installer would drift on three things that each fail quietly: `obj= LocalSystem`, the
  queue ACL granted by SID rather than by the localized name "Users", and the BOM-less
  `config.toml` write. A re-run against an installed host exits 0 — the agent self-updates from this
  server, so reinstalling an older pinned build over a newer running one is a step backwards.

Authenticode is the answer this replaces and is unavailable: nothing signs the Windows binary today.
The verification is written so a signature check can be added beside the hash rather than instead of
it. And be precise about what the pin proves — it is only as good as this server's own fetch from
GitHub at import time, which went over ordinary TLS. That is one fetch at a controlled point rather
than one per endpoint behind whatever proxy each site runs; it is not an attestation.

A deployment where something else already owns 443 therefore needs agents routed to nginx *without*
that hop terminating them, which is what `nginx/edge-sni-router.conf.example` documents: an
`ssl_preread` stream server that reads the SNI hostname off the ClientHello and hands the agent
hostname's bytes through untouched. It is the only shape that works, because a mutual-TLS handshake
can only be verified by whatever terminates it. Note the CDN case specifically — a proxying CDN's
own mTLS feature validates against *its* CA and forwards the verdict in a header, which is not what
`$ssl_client_verify` reads, so the agent hostname has to bypass the CDN's proxy entirely.

That rewrite happens at **import**, not download, and the two rewrites `IAgentPackageArchiveRewriter`
performs are deliberately split that way: `api_base_url` is baked into the stored bytes so the
checksum signed over them already describes this server and an enrolled agent's byte-identical
self-update download still verifies, while `enrollment_token` is substituted per download because it
rotates far more often than a build does. Refresh used to be a **Razor Page handler rather than an
API route**, deliberately: `location ^~ /api/agent-packages` is a prefix match with no client
certificate required and `Program.cs` exempts all of `/api` from the sign-in gate, so an API route
would be triggerable by anyone who could reach the server. With the UI a client rather than a
server-rendered page there is no page handler to use, so it is now
`POST /api/admin/clients/refresh` and what carries that reasoning is `[RequireAdminSession]` on
`AdminClientsController` — nothing else does.

**GitHub configuration is database-backed, and nothing may capture it.** The four values that used
to be environment variables (`GITHUB_API_TOKEN`, `AGENT_PACKAGE_GITHUB_REPO`,
`SCRIPT_APPROVAL_GITHUB_REPO`, `SCRIPT_APPROVAL_GITHUB_TOKEN`) now live in `github_settings` and are
edited at Settings > GitHub. The environment is read **exactly once**, by
`SeedGitHubSettingsFromEnvironmentAsync` at startup, and only on a server with no row yet — that
carries an existing deployment across without re-entering anything, and the `.env` entries can then
be deleted. A row existing, even one saved with everything blank, means the environment is never
consulted again; it is a seed, not a fallback, so clearing a value on the page can never be quietly
undone by a stale variable.

The consequence is the part worth remembering: **a value can now change while the process is
running.** Every GitHub client used to read `IConfiguration` in its constructor and pin the token
onto `HttpClient.DefaultRequestHeaders` there, which would ignore every later edit until a restart.
They all read `IGitHubSettingsProvider` per call instead, and attach the token to the individual
request — a typed `HttpClient` instance outlives one call, so a header pinned to it carries whichever
token was current the first time. For the same reason the client interfaces no longer expose
`SourceDescription` / `RepositoryDescription` / `IsEnabled`: those were synchronous properties over
configuration, which is precisely what cannot be captured. Callers that need to display them read the
provider, which is also where the `hobleyd/kintsugi` default is resolved — at read time, so the
default lives in one place rather than being written into every row.

**The settings subnav is alphabetical by label.** AI Agent, Asset Register, Auditing, Authentication, CrowdStrike, Device Investigation,
GitHub, Outlook Signatures, Patching Policy, Restart Policy, Snipe-IT, Vanta, Vulnerabilities, Warranty. It is a lookup rather than a workflow, so there is no other order a reader
could predict; keep it that way when adding one.

**Fresh deploys lock everything to the Authentication screen, and nothing redirects any more.**
With no `AuthenticationSettings` row saved, the client pins itself to `/settings/authentication`.
That used to be a 302 from `Program.cs`; the UI is static files in nginx now, so its page load never
reaches this application to be redirected. `GET /api/session` reports the state and the client's
router gates on it — see "The admin UI" above and the long comment in `Program.cs` where the
middleware used to be. The OIDC provider is still configured at runtime from the database
(`DynamicOpenIdConnectOptionsConfigurator`), not at startup.


**Settings > Snipe-IT (`snipe_it_screen.dart`, `/api/admin/snipe-it-settings`, IP-1136) is Vanta's shape with a report
under it.** The server's half is "Snipe-IT: the asset sync" in `src/CLAUDE.md`; the shapes are in `snipe_it_mapper.dart`,
pinned by `test/data/snipe_it_mapper_test.dart`. The token is write-only, as on Vanta, and blank keeps it, unless the address now names another server: then the server drops it and the hint beside the box says so. Its pickers (the
categories and fieldset for a new PC model, the monitor status, and each fact's custom field) are filled by "Load from Snipe-IT", which spends the token through the server,
so it is pressed, never run on load; before that each picker offers only the stored id, so saving without loading loses nothing.
The fact list is the server's (`facts` on the DTO), not a copy here. The field map stores Snipe's `db_column_name`. Sync Now polls
every 5 seconds (a run is paced to about 85 Snipe requests a minute, so it takes minutes) and re-reads the settings when the run
ends, because the report lives there. The form hydrates on the first read and after a save only, so Refresh Status and a finished
run keep an edit in progress. Settings > Warranty no longer edits a Snipe-IT address or token: it says whether the one connection
is set and links here. The monitor half (IP-1137) adds the monitor pickers, the tag prefix, the user field and the office
networks table; a bulk paste is sent to the server to be read (`…/office-networks/parse`), and what it took is added to the
table, which is saved with the rest. Nothing is saved by a paste, and every refused line is listed with its reason. The
table's location is a dropdown once "Load from Snipe-IT" has read `/locations`, and shows the stored label or id before.
**There is no "Snipe-IT numbers new asset tags itself" box and no "Status for new assets" picker any more (IP-1138)**: the
sync never creates a PC, so the report's "Not in Snipe-IT" table (`notInSnipeHosts`, with `notInSnipe` as the count, which can
exceed the 500 listed) names each PC for a technician to record with its sticker tag. It is shown after every run, with a count
of 0 too, so an empty list reads as "all matched" rather than as missing. The PC section's heading says "New PC models": those
pickers serve only a matched PC whose model changed.
The host page's Hardware panel shows `HostDto.office` (`HostOffice`), the placement the server made, read by
`hostHardwareFromJson`.

**Settings > CrowdStrike (`falcon_screen.dart`, `/api/admin/falcon-settings`) is Vanta's shape without the sync.** The server syncs on its own
timer and has no Sync now route, so the screen shows the last sync's result and nothing starts one. The secret is write-only, as on Vanta. The
API address box shows the effective address, and an untouched default is sent as empty so it stays "the default" rather than becoming a stored
copy. A changed address makes the server drop the stored secret (it was given for the old address), and the hint says so. A grace period that is
not a number is refused in the form, because null means "keep the stored value" and would otherwise read as a save. What the sync found is on
Vulnerabilities > CrowdStrike.

## The CrowdStrike repair route on the device page (IP-1342)

`falcon_repair_route_panel.dart` in `presentation/autonomy/`, shown by `device_report_screen.dart` for a Windows PC only. It reads
its own status (`GET /api/admin/hosts/{id}/falcon-repair-route`) and **shows nothing at all for a PC that is not blocked and has no
route**, so every other device page is as it was. When the server says a Windows failure names a CrowdStrike driver with 0xC1900101 it
shows "Repair blocked by CrowdStrike" and the one button, "Remove CrowdStrike for the repair". **Only that button, and only through its confirm
dialog's "Remove CrowdStrike", starts a route** (the dialog's words are `falconRepairConfirmText`, pinned by a test); nothing on the page starts one
by itself, and the server refuses it for a PC the trigger does not match. While a route is open the panel reads it again every 30 seconds and
shows its step (`FalconRepairRouteState.label`) and `lastError`, in the server's words. A refusal (a route already open, three
open fleet-wide, Falcon not set up) is shown as the server wrote it.

- **Mirrored by hand** (`.claude/rules/hand-mirrored-dtos.md`'s rule): `FalconRepairRouteDto`, `FalconRepairRouteStatusDto` and `FalconRepairScopesDto` in
  `falcon_repair_route_mapper.dart`. The state crosses as a **name**; an unknown one reads as `requested`. The host-event kind is
  `FalconRepairRoute` (`host_activity_mapper.dart`, appended to `_kindNames`).
- **The Falcon settings screen** shows `FalconRepairScopeNote`: the two scopes the API client needs for a route (**Host groups: Write** and **Sensor update
  policies: Write**), and, in red, the last time Falcon answered 403 to a route and which scope it named. It is an extra: a failed read leaves it out.
- **Cancel route** (`CancelFalconRepairRoute`, `POST .../falcon-repair-route/cancel`) is offered for any open route that has not already stopped, through its own confirm dialog
  (`falconRepairCancelText`). The server cleans up and puts CrowdStrike back if it had been removed.
- **Close route** (`CloseFalconRepairRoute`, `POST .../falcon-repair-route/close`) is offered only when the server says `canClose`: a failed route whose clean-up is done and whose CrowdStrike never came
  back. Its confirm dialog (`falconRepairCloseText`) says CrowdStrike may still be missing from that PC, and the panel keeps saying who closed it.
- **Autonomy** lists a PC with an open route under the cause `falcon-repair` (server side: `AutonomyCauseAnalyzer.FalconRepair`). Patch now cannot reach it.
- A test that pumps `DeviceReportScreen` or `FalconSettingsScreen` registers `GetFalconRepairStatus` / `GetFalconRepairScopes`, or the panel's
  `locator` lookup throws.

## What's new

**One JSON file per pull request in `assets/whats_new/`, read from the bundle, not the API.** Named
`YYYY-MM-DD-<slug>.json` (the date it was written; lower case, digits and dashes), holding
`{"changes": [{"kind": "new" | "improved" | "fixed", "text": "..."}]}`. The `pubspec.yaml` entry is
the directory, and `WhatsNewRepositoryImpl` finds files through the asset manifest, so adding one
edits nothing shared. There is no version in it: the server's is stamped at build time (root
`CLAUDE.md`, Conventions), so an entry cannot know the number it ships under. The page groups by date.

**Write what an administrator will notice, in the screens' own words**, one or two sentences per
change, never which file changed: `new` for a page, a field or a button, `improved` for something that
works or reads better, `fixed` for a bug. An agent change needs no entry (its notes are on the Clients
screen), but one an administrator sees on a server screen can have one. It says "the next Windows
agent", never a number: CI picks an agent's version only after the merge (root `CLAUDE.md`, Commands).

**Seen is per browser, by entry id, not by date.** `WhatsNewCubit` keeps the ids under
`flutter.kintsugi-whats-new-seen`. A PR written on Monday can merge after one written on Tuesday that a
browser has already been shown, and a date cut-off would hide it. A browser with nothing stored is
shown the latest day only, as the ATS shows a newcomer the current release. The popup is
`WhatsNewPopup`, under the cubit `AppShell` provides; closing it however it closes, or opening the
page, stores every id. The shell gets `GetWhatsNew` from the router, like `diagnostics`, so a test that
pumps the shell alone gets no popup; one that pumps the real router registers a fake
(`diagnostics_link_test.dart`). `test/data/whats_new_entries_test.dart` fails a misnamed or malformed
file, which the app would otherwise skip or show as an empty page.

## The diagnostics panel: error and log output outlives the screen that produced it

**A run's output is recorded into `core/diagnostics/diagnostics_log.dart` and drawn by the shell,
not by the screen.** "Check for Updates" answers with counts plus a line per row it skipped or
could not check — and the next thing anybody does with that list is open Upgrade Scripts, or
Failed Updates, or one host under Hosts, every one of which used to destroy it. An alert above a
table cannot survive a navigation, and this output is read *while* navigating. So `DiagnosticsLog`
is a singleton registered in `injection.dart`, handed to `AppShell` from the router, and the panel
is a child of the `ShellRoute`: navigating rebuilds the page beside it and nothing else. Nothing
closes it but the person who opened it.

**It docks to the window's right edge — the last child of the shell's `Row` — and takes width from
the page rather than covering it.** Right rather than left puts it at the opposite end from the
navigation it has to leave usable, which matters because the panel's whole point is being read
while moving between the screens its output names. Beside rather than over, because a strip that
permanently hid part of the page it is read alongside would be worse than the alerts it replaces.
The cost is real and worth knowing before you widen it: the Applications table floors at
`minWidth: 1100`, the sidebar takes 240 and the panel 320, so on a 1512-point display that table
scrolls horizontally inside its own panel while the diagnostics panel is open — `KintsugiTable`'s
`Scrollbar` is what makes that discoverable, and on web a scrollbar is not drawn until something
scrolls. That is the same arithmetic the table's own `minWidth` comment describes; 320 rather than
a roomier 380 is the whole of the mitigation.

**The slide is an `Align` with a growing `widthFactor` over a child pinned to its *left* edge**, so
the body starts at the window's right edge and travels left into view. Pin it `centerRight` instead
and the body holds still while a gap widens over it, which reads as a shutter rather than a drawer
— the two are one word apart in the source and nothing but looking at it will tell you which you
have.

**A `ChangeNotifier` in `core/`, not a bloc**, for the same reason `UnauthorizedNotifier` and
`FullScreenController` are plain classes there: this is not one screen's state machine, it is a
cross-cutting thing many screens write to and one widget draws. Writers reach it through
`DiagnosticsLogScope.maybeOf(context)`, which **returns null rather than throwing** — a widget test
pumps one screen with no shell around it, which is how nearly every test in `test/presentation` is
written, and a screen that demanded this would make every one of them register something first.
Null means "nobody is collecting", and `RunProgressView` answers it by listing the notes inline the
way it always did, so no test loses its subject and no output is ever dropped.

**Record from a listener, never from a builder.** `record` calls `notifyListeners`, and a notifier
fired during a build is an assertion in debug and a rebuild loop without one. `RunProgressView`
widens its `listenWhen` to cover both transitions that produce output — a run that finished and a
run that could not be started — and does all of its recording there.

**Auto-open has exactly one exception, and it is the whole policy**: a plain success with nothing
listed does not open the panel. It is still recorded, and the sidebar's Diagnostics button — which
appears once anything has been recorded — brings it back. A run that worked and had nothing to say
has already said so above the table, and sliding a panel over that table to repeat it would make
the feature something to be endured.

**A note's line links to the row it names, and the link is parsed out of a string the server
built.** A run reports "Slack (macOS): the script did not report a version", and the work that note
creates is finding Slack among everything the fleet has installed. So `noteLine` in
`run_progress_mappers.dart` pulls the application name back out and hands the panel a
`DiagnosticsLine` targeting `Routes.applicationsNamed`. Three things hold it together:

- **The format is `$"{ApplicationName} ({Platform}): {Note}"`**, written on one line in each of
  `UpdateCheckCoordinator.cs` and `UpgradePathScanCoordinator.cs`, and nothing enforces that from
  Dart. The name is matched **greedily** so "Microsoft Visual C++ 2015-2022 Redistributable (x64)
  (Windows): …" keeps its own brackets; a platform bucket never contains one, which is what makes
  the last bracketed group the right one to drop. **Anything that does not match falls back to
  plain text** — the overflow line the server appends names no row, and a format that drifts should
  produce no link rather than a link somewhere wrong.
- **Name only, not name and platform.** `KintsugiDropdown` falls back to `null` when its value is
  not among its items, and the platform options are read off the response — so a bucket that is no
  longer there would select nothing behind a blank control. Imprecise beats empty.
- **`app_router.dart` keys the Applications screen on `state.uri.query`, and that is load-bearing.**
  This navigation is `/applications` → `/applications?search=Slack`: the *same* `GoRoute`, so
  without a changing key go_router reuses the element, `BlocProvider.create` never runs again, and
  the link changes the address and nothing else. The cost is that such a navigation rebuilds the
  screen and re-reads the table. `test/presentation/diagnostics_link_test.dart` pumps the real
  `createRouter` for exactly this reason — a test that navigated from Hosts instead would pass with
  the key deleted.

**Record on a transition, never on a state, and this is the trap in wiring a new producer.** Every
one of these screens polls. A listener gated on `lastRunSucceeded == false` fires once per poll for
as long as that stays the last outcome, *and* fires on mount for a run that failed hours before the
screen was opened — an entry timestamped now for something that did not just happen. Gate on the
edge instead: `previous.run.running && !current.run.running`, which is the same shape
`BackgroundRunBloc.finished` already has. A failure that is a *state* still belongs in the screen's
own `AlertBox`, which is why `_RunPanel` keeps saying "The last assessment did not complete."
whether or not anything was recorded.

**What is wired, and what is not.** Two producers record: `RunProgressView`, which covers both
Applications runs — "Find Upgrade Paths" and "Check for Updates" — and the Vulnerabilities
assessment run in `vulnerabilities_screen.dart`'s `_RunPanel`. Every other screen still shows its
own `AlertBox` and nothing else; the remaining candidates are the Applications per-row check
notice and the Clients refresh, and the facility is one `record` call away for either. Three limits
to state rather than discover:

- **It shows entries, not a live tail.** The server exposes counts and a bounded note list over
  `GET`-polled status, not a line-by-line log, so the panel gains an entry when a run *finishes*.
  A running job's progress is still the bar on the screen that started it.
- **A run abandoned mid-flight records nothing.** `BackgroundRunBloc` belongs to the
  `/applications` route, so navigating away stops its polling; if the run finishes while you are
  elsewhere, no entry appears. Coming back re-adopts a run still in progress —
  `RunStatusRequested(adopt: true)` — and that one does record. The Vulnerabilities run has the
  same shape for the same reason. Closing the gap properly means hoisting those blocs above the
  `ShellRoute`, which changes who owns them.
- **"Everywhere" excludes the remote-control viewer.** Its routes sit outside the `ShellRoute` and
  open in a popup window of their own, so there is no sidebar and no panel there at all.

## "Patch now": the Applications screen's emergency action

**The only control on that screen that reaches out and changes managed machines**, and the only one
whose target set is decided by filters set somewhere else on the page. The server's half is in
`src/CLAUDE.md` and the agents' in `clients/CLAUDE.md`; four things belong here.

**The browser decides which hosts, and it reads the *row's* host list.** `ApplicationsState.
forcedRunHostNamesFor` takes `UpgradePathSummary.hostNamesNeedingUpdate`, narrowed to
`filters.hostName` when the table is filtered to one host — the same distinction
`ApplicationFilters.matches` makes and for the same reason: `ApplicationRow.hostNames` is keyed on
the application's name alone, so an application installed from Homebrew on a Mac and from winget on
a PC is two rows sharing one list, and reading that would have the Homebrew row instruct the Windows
hosts. It takes the hosts *behind* rather than every host with the application installed, because an
agent only patches a row its work list reports an update available for (`is_patchable` in all
three) — instructing a host already current writes a row in the database that can never do anything.
The fallback to the row's full list covers a server older than the field.

**The button is disabled when there is nothing to force, and the tooltip says which reason.** An
unsigned script is one no agent will run, and a row every matching host is current on has nothing to
do; an enabled button that quietly instructed hosts to do nothing would be worse than one that says
why it cannot.

**The notice promises an instruction, not an outcome.** Nothing on the table moves when a run is
forced — no column changes, and the hosts do not act for up to a minute (up to an hour on a Linux
server with nobody on it) and then wait five more. So `ForcedPatchRunNotice` says when each kind of
host will act and that the warning cannot be delayed, and it names any host the server could not
find rather than reporting a bare count: a filter resolved in the browser can name a machine the
server has since removed, and that is precisely the machine an operator was looking at.

**The Upgrade column now holds three icons, and that moved the table's floor.** `minWidth` went from
1100 to 1180 because a 34px icon in a `FlexColumnWidth(1.2)` of 5.7 costs about 160px of table, and
at 1100 the three overflowed their cell by 16px. What catches that is
`test/presentation/diagnostics_panel_test.dart`, which lays this table out beside the 320px
diagnostics panel — the narrowest this table is ever asked to be. A fourth icon here means doing
that arithmetic again.


## Applications is a menu, and Failed Updates is the second screen under it

`/applications` is still the installed-applications view and **must stay there**: the Hosts screen's
"N app updates" badge and every Vanta record's `externalUrl` deep-link into it with `?status=&host=`
(see `VantaResourceBuilder`, and `.claude/rules/hand-mirrored-dtos.md`, which names that coupling).
So the menu's parent points at it, the way Sync's parent points at Clients, and the sibling is
`/applications/failed`. The parent highlights on `startsWith`, like Hosts.

**The Failed Updates screen is a table plus the *existing* `InstructionsPanel`, and that reuse is the
design.** Repairing a broken script is the same act as researching one — edit the instructions, send
to the AI, review, save, sign — so it is the same widget, with its existing rule that a freshly
generated or hand-edited script is unsigned until a human signs it. The only difference is one
argument: `patchFailureId` reaches `GET /api/upgrade-paths/prompt`, and the *server* appends the
failure's output and the current script to the ordinary research prompt. Composing that text in Dart
instead would put a second author of an AI prompt in the client, free to drift from
`AiUpgradePathResearchClient` — and it is the prompt that carries the `--update-version` / `--update`
CLI contract every agent invokes a script by.

The script sent is whatever the row holds **now**, not a snapshot taken when the failure was
recorded: that is the one an agent would run on its next cycle, so it is the one worth fixing.

**AI repair is offered only for AI-researched rows, and the screen says so rather than letting a
missing button be noticed.** `GetUpgradePathPromptQueryHandler` answers `available: false` for a
package-manager row — it always has, since that script is written by the server with no AI involved
— so the panel shows the reason where "Send to AI" would be, and the script editor, Save and Sign
work exactly as on Currently Installed. That is the right restriction rather than an omission: a
manager's script is **one fixed text shared by every row of its bucket**, so rewriting it on the
back of one host's failure would change what the whole fleet runs. Know the blast radius, though —
the Linux agent inventories Flatpak and Snap only, so *every* Linux row is package-manager-managed,
and so is most of macOS (Homebrew) and Windows (winget/Chocolatey). `PatchFailure.isPackageManagerManaged`
reads it off the bucket's own `pm:` prefix so the screen can explain which of the two a row is.

**It does not poll.** Nothing here runs in the background on the server — a failure arrives when some
agent's next patch cycle reports one, hours away. The one thing that does change while the screen is
open is an AI repair, and the fix panel polls that itself and then asks the table to reload.

**Signing takes the row off the queue; saving does not.** The panel's `onScriptSigned` fires only
after a successful signature, separately from `onServerStateChanged`, which fires for a save too —
because an unsigned script is one no agent will run, so a fix saved and not signed leaves the failure
live and the row should keep saying so. The clearing itself happens server-side in the same save as
the signature (see `src/CLAUDE.md`), and it is scoped to the (application, platform) *path*, so it
clears every host failing on that script and not only the row that was open. The screen names the
count for exactly that reason: it is a wider action than the operator asked for by name, and it
should be visible rather than silent. Nothing here claims the fix worked — the row comes back, with
its original count and first-failed date, if the next patch cycle still fails.

**A repair drafted in the background shows as "Repair drafted", and Sign is the person's.** The server
drafts repairs for AI-written scripts that keep failing (see `src/CLAUDE.md`) and keeps each one beside
the signed script rather than over it. `PatchFailure.repairDraftedUtc` puts the chip on the collapsed
row (`review-sign`, the amber of "Review and sign"); opening it puts `RepairDraftPanel` above the
instructions panel, which reads the draft once from `GET /api/admin/patch-failures/{id}/repair-draft`
rather than every row carrying two scripts. The panel is the existing `ScriptDiffView` (running script
against draft) with the same rule as the instructions panel: when the running script is signed, every
change is marked read before Sign is offered, and a draft holding hidden characters asks the same
question (`confirmSigningHiddenCharacters`, shared with the instructions panel). Sign sends the SHA-256
of the draft as loaded with `signCandidate`, through `PatchFailureRepository.signRepairDraft`, so a
draft the server replaced in the meantime is a 409 rather than a signature over text nobody here read.
`hasRepairDraft` is false on a package manager's row whatever the server says, since those scripts are
never drafted. The draft's DTO is hand-mirrored in `patch_failure_mapper.dart`.

**The default view is outstanding only.** Settled rows (patched since, or dismissed) are kept and
reachable through the status filter rather than deleted, because "this used to fail and then patched"
is the question somebody asks next. A row clears itself when the host reports that application
patched successfully; "Dismiss" is for the ones that cannot recur — and it is inside the expanded
row, under the output and right-aligned, rather than in the Actions cell. Dismissing is
irreversible from the default view, and a tick beside the expand chevron was one mis-aimed click
from burying a live failure nobody had read; reaching it now means having opened the row.
`test/presentation/failed_updates_dismiss_test.dart` pins both halves — the panel has it and the
collapsed row does not.

**Repair Drafts (`/applications/repair-drafts`) is the same drafts, one per script.** Failed Updates
has a row per host, so on 2 Dec 2026 one Acrobat draft covering 281 machines read as 281 things to
approve when it was one signature of six. `repairDraftsByPath` keeps one outstanding failure per
(application, platform) with a draft, most hosts first, and each gets that host's output and the same
`RepairDraftPanel`, under Failed Updates' own `FailedUpdatesBloc` for the reload and the notice after
a signature. There is deliberately no "sign all": each Sign is its own reviewed press, because
signing is the only gate between AI-written text and every agent running it as root.


## Software: the fifth screen under Applications

`/applications/software`, last in the subnav because the subnav is alphabetical. It is the admin
half of software titles; the server's half (why action rows ride the work list, why the package id
and secret values are signed, why App Store is excluded) is "Software titles" in `src/CLAUDE.md`,
and the agents' half is in `clients/CLAUDE.md`. Four things belong here.

**Every call answers with the whole screen, `{titles, secrets}`, and the screen adopts it.** So the
BLoC never works out what a save did to the counts; it replaces its `SoftwareOverview` with the
answer. `SoftwareRepositoryImpl` still falls back to a `GET` when an answer is not that shape (a
`204` from a delete, or Run now's `{requested, notRequested}` without the screen beside it), because
a screen left showing the state from before its own change is worse than one more round trip. There
is no polling: titles change only as the fleet checks in, hourly, so there is a Reload button. One
write at a time (`SoftwareState.busy` is screen-wide) for the same reason: two writes in flight
would race to overwrite each other's answer.

**A secret value is write-only, and three places hold that line.** It exists in a `TextField` (obscured)
and in the one `SoftwareSecretSet` event that carries it to the use case, nowhere else. The
event leaves the value out of `props` and `toString`, so a `BlocObserver` or a test failure message
cannot print it. `SoftwareState` holds only `savedSecretName`, which is how the row's field knows to
clear itself once the server has accepted the value, and *not* when Set is pressed, so a refused value
stays there to correct. `ScriptSecretSummary` has no value field and its mapper reads none even if
one were sent. `software_screen_test.dart` pins all three, including that no emitted state's text
contains the value. Blank means "keep the one already set", as on the settings screens.

**A package-manager title has no script of its own, so its row says whose it uses.** It acts through
its manager's one shared script (`pm:winget` and the rest), which is signed once on Upgrade Scripts
and never from here. The expanded row names that script, and for `NoActionMode` (signed before
`--install`/`--uninstall` existed), `Unsigned` or `Missing` it says to Take + Sign it there. A custom
title gets the existing `InstructionsPanel(applicationName, platform)` instead, the same reuse Failed
Updates makes. That is how a pasted NinjaOne script becomes a signed one: paste it into the
instructions, Send to AI, review, save, sign. Run now forces a run on the hosts still pending *and* those that
failed, so a title every host failed on can be retried here. It is disabled, with the reason
written beside it as well as in its tooltip, in the two cases the server refuses (Self-service, and
a script that is not Ready) and when it would instruct nobody (unassigned, nothing pending or
failed), as "Patch now" is. A refusal from stale state is shown as "Run now was refused for …".
"Add a secret" refuses a name already in the table and points at that row's Replace, because the
same PUT would otherwise replace the value with nobody having said so. A title's `platform` is
always its OS (`Windows`, `macOS` or `Linux`); `packageManager` is what says which kind it is.

**"Except these hosts" appears only while "Every … host" is ticked** (IP-1179), and it is the form's last box, so showing or
hiding it never moves the boxes above (an element that moves loses what was typed into it). Unticking sends no exemptions.
`SoftwareTitle.excludedHostNames` reads absent as none, the row then says "All hosts except N", and
`SoftwareRepositoryImpl.assign` always sends `excludedHostNames`, because the server reads a missing list as "none" and
would clear them.

**The assignment form is the Software screen's own, not Baselines'.** `_AssignmentForm` in
`baseline_screen.dart` is private, and IP-875 was changing it while this was built. When a shared
assignment widget exists, replace both with it. A mode the client does not recognise maps to
`null` rather than a guess, and Save stays disabled until one is chosen: guessing "Required" and then
saving would make the guess true.

**The Applications row's Prohibit button (IP-1265).** `showProhibitDialog` loads `GetProhibitPreview`, shows what the
server worked out per OS, and confirms with `ProhibitApplication(name, os)`; it sends nothing else, so no package id comes
from the browser. The icon is on every row but a package manager's own (children included); the server is the guard
for the names the client cannot tell apart. A `scriptState` the client does not know reads as not ready.
A custom option with no script says "Kintsugi drafts a removal script now" (IP-1296: the server starts the research, see
"Prohibit also drafts the removal script" in `src/CLAUDE.md`); a package manager's `Missing` keeps "run Find Upgrade
Paths first", since no research starts for it. The POST's answer carries `SoftwareOverview.researchNote` when research did not
start, shown as a snackbar once the dialog has closed.

## Printers: a top-level screen (IP-1089)

`/printers`, in the sidebar after Baselines: like a baseline, it is something Kintsugi puts on a device.
The server's half (who a printer is served to, the signed text, the import's rules) is "Printers" in
`src/CLAUDE.md`; the Windows agent's is `clients/windows-agent/src/printers.rs`. The shapes are mirrored in
`data/models/printer_mapper.dart`, pinned by `test/data/printer_mapper_test.dart`. Seven things belong here.

**Every write answers with the whole screen, `{printers, driverPackages, officePublicAddresses}`, as on Software.** The bloc adopts
it, `PrinterRepositoryImpl` falls back to a `GET` when an answer is not that shape, and one `busy` flag covers
the screen. No polling: counts move only as PCs check in, hourly, so there is a Reload button. The import is
the exception: it answers with its own rows, so the dialog tells the screen to reload once it has imported.

**The add and edit dialog stays open until the server accepts.** It sends `PrinterSaved` to the screen's
bloc and closes when `PrintersState.savedCount` moves, so a refusal leaves every field as typed.
`printerFieldOf` maps the server's error keys (FluentValidation's `DriverName`, model binding's `$.duplex`,
`HostNames[0]`) to their boxes; anything else, and the 409 and 404 messages, show above the fields. The
entity's own rules (an address that is not one, a PC that is not a Windows PC) are a 400 with no field, so
they land there too. `PrinterEditorOpened` clears the last refusal, so a dialog never opens showing errors
from one that was cancelled. A duplex or secure-print name this client does not know reads as null, and
Save stays disabled until one is chosen: both are in the signed text, so a guess would be signed into
every PC's queue.

**Print defaults are a paste box, and its hint is the capture command.** The dialog's "Print defaults" box sends
`printDefaults`, trimmed, or null when blank, which clears it. Its hint names the queue as typed in the Name box, so the
command can be copied as it stands. A ticket replaces duplex, paper and colour on PCs that have the driver, but those
boxes are still required: they are what a PC on the ARM64 fallback driver gets, and they are in the signed text. The
server checks the ticket (`printdefaults` is its field key), so the client does not.

**The office addresses dialog closes on Save, unlike the printer dialog.** A refusal (one line that is not an
address or network) is a 400 with no field, shown on the page as any write's error, and nothing is saved. It is a
short list, so it was not worth the printer dialog's stay-open machinery.

**A driver package is uploaded under its own file name, and that name is load-bearing.** The import matches
NinjaOne's `driver_package` against the library by file name, so the screen asks for the zip itself
(`FilePicker.pickNamed`, which keeps the name) rather than `pick`, and sends it as multipart field `file`
(`ApiClient.postFile`; `file` is the controller action's `IFormFile` parameter, which model binding reads
by name). The whole zip is read into the browser, up to the server's 200 MB, and checked against that
before it is read.

**The import is dry run first, and Import is enabled only for exactly what the dry run was for.**
`PrinterImportCubit` keeps the input its last answer was for (`PrinterImportInput`: the trimmed text and the
test PCs), and editing either after the dry run disables Import until the dry run is run again, so Import
never brings in something the administrator did not see. A refusal (not JSON, an unknown test PC) clears
the dry run as well.

**Networks start switched off, and the screen says so wherever printers are added**
(`printerNetworksOffNote`: the section, the dialog and the import). A printer with its networks off reaches
only the PCs on its list, which is the rollout control: try it on one PC before the office gets it. The host
page's panel (`HostPrintersPanel`, on the Overview of a Windows host only) loads itself and shows only
when `GetHostPrinters` is registered, so a test that pumps the host page alone gets no panel rather than a
locator error.

## The remote-control viewer

The rest of remote control — consent, the relay, and the three agents' capture and input — is in
`clients/CLAUDE.md` and the server's `src/CLAUDE.md`. What follows is the viewer's own half. The
media protocol itself is a hand-mirrored contract with the agents and no server-side check; see
`.claude/rules/remote-protocol-mirror.md`, which loads when you open the mapper.

- **The viewer keys the change on `activeDisplayId`, for a narrower reason than it first looks.**
  Every size in a `DisplayInfo` is unchanged across a switch between identical monitors, so that
  field is the only one that moves — and `RemoteControlState` is `Equatable` so a poll finding
  nothing new rebuilds nothing, which means an equal state is never emitted. The *tiles* are safe
  without it, because the bloc clears them on every geometry message and so emits a differing state
  whenever there was a picture. What it protects is the **picker**: an announcement arriving with no
  picture on screen — two in a row, which the Linux backend produces by announcing whenever the
  geometry differs from what it last sent — would be dropped, leaving the dropdown naming the
  display the session had just left and the entry for the one it is on inert when clicked.

**The window frame gives the session a bounded height, and the picture has to be told to fit it.**
`RenderFlex` hands a `Column`'s *non-flexible* children an unbounded main axis, so
`RemoteScreenView`'s `AspectRatio` derives its height from the width alone — and a host screen a
different shape from the window ends up taller than the window, with the bottom of somebody's desktop
reachable only by scrolling. So `_WindowFrame` uses a plain `Expanded` with **no scroll view** and
passes `fillsViewport`, which wraps the picture in `Flexible`. Both halves are needed and neither
works alone: `Flexible` inside a `Column` of unbounded height throws, and a scroll view would put the
height back to unbounded. A 4:3 host in a wide window is the case that fails — 689 pixels of overflow
— and `test/presentation/remote_control_display_test.dart` pins it, along with the terminal, which
has no intrinsic height at all and so needs the bounded box rather than merely tolerating it.


**A session opens in a popup window of its own, and nothing takes full screen unasked.** Connect
and Terminal call `PageNavigator.openAppRouteInWindow`, a `window.open` with `popup` features, so the
administrator gets an ordinary window to drag to any size — and because `_WindowFrame` always gives
the body a bounded height with `fillsViewport`, the picture follows. The routes sit **outside the
`ShellRoute`**: a sidebar would spend the window's width on navigation nobody uses from there. It
replaced asking for `requestFullscreen` as a screen session opened — which had to ride the Connect
click's transient user activation and so lived in `initState` — because taking the screen unasked
would undo the size the administrator just chose. The toggle is still offered on both kinds.
Three details hold it together. The window is **named per host and kind** (`kintsugi-remote-<id>`,
`kintsugi-shell-<id>`), so a second Connect reuses that window rather than stacking a second
session beside it, and it is opened without `noopener` because it is this app on this origin. The
address carries an `opened` stamp that the route keys the screen on: reusing the window at the same
address would be a hash change to where it already is, which reloads nothing and leaves an ended
session on screen.
**`window=1` in the address is what offers "Close Window"**: only a window a script opened can be
closed by one, so a bookmarked address in an ordinary tab gets "Back to Hosts" instead
(`_closeWindowFor` in the router). And closing the window needs no handler: the relay ends a
session when either socket closes (`RemoteControlSessionBroker`). `FullScreenController` stays an
interface in `core/platform/` for the reason `PageNavigator` is — `package:web` is unavailable under
`flutter test`, where `kIsWeb` is false.


**Chat, "Paste as Keystrokes" and Ctrl+Alt+Del are offered only where the agent announced them.**
`DisplayInfo` carries `platform` and `features` (`SUPPORTED_FEATURES` in each agent's
`remote_protocol.rs`); an agent older than those fields, or the Linux one, which has no chat window
to draw yet, simply gets no button that would send into silence. The same `platform` decides the
key-combination bar: ⌘ shortcuts only on a Mac or an agent too old to say, since on Windows ⌘
arrives as the Windows key and "Close Window ⌘W" would open Widgets. Three things to know:

- **Chat is not recorded anywhere, by decision.** It travels over the media relay, which the server
  forwards without reading, so it lives in `RemoteControlState.chat` for the session's life and no
  longer. A reply from the host opens the panel by itself — a reply nobody sees is worse.
- **A paste is typed as characters, not keys** — the opposite of `RemoteKeyInput`, and rightly: a
  password should arrive exactly as written whatever the host's layout. It is read off the clipboard
  on the press (the browser may ask once) and cut to `maxTypedChars` **by rune**, because a cut
  through a surrogate pair puts a lone surrogate in the JSON, `serde_json` refuses the message, and
  the whole paste is dropped.
- **Ctrl+Alt+Del is its own message, `secure-attention`**, never a chord: Windows ignores an
  injected one by design, so the Windows service calls `SendSAS`. See `clients/windows-agent/CLAUDE.md`.


**`ui.Image` and `CGEventSource` both need releasing by hand.** The viewer keeps decoded tiles as
live `ui.Image`s keyed by position rather than compositing to an offscreen surface, so a repaint is a
few `drawImageRect` calls — but each holds a native texture the garbage collector does not account
for, so every replaced or discarded tile is disposed explicitly. On the agent side
`InputInjector::release_all` runs on **every** path out of a session including a dropped socket: a
session that ends while the remote user happens to be holding Command otherwise leaves the Mac's own
owner with Command stuck down, and nothing on screen explaining it.


**A browser cannot forward every keystroke, and that is permanent.** ⌘W, ⌘Q, ⌘T and ⌘Tab are claimed
by the browser and the OS before any page handler runs, so `RemoteKeyCombinations` offers them as
buttons that send an explicit down/up sequence — Force Quit (⌘⌥⎋) most usefully. Keys are sent as
USB HID usages (`PhysicalKeyboardKey.usbHidUsage`) rather than characters, because a virtual keycode
names a *position* and the host applies its own layout: send the character and an administrator on a
US keyboard controlling a French host types the wrong letters.


## Couplings nothing enforces

- `xterm` is a **runtime dependency of the admin UI**, not a dev tool: it is the VT emulator the
  remote terminal is drawn with, and it is pure Dart precisely so it works on web. Dropping it does
  not degrade the terminal, it removes it — what arrives from the agent is escape sequences, and a
  text widget renders them rather than obeying them.
- **The remote terminal takes the keyboard from a `Listener`, in a microtask, and both halves of
  that are load-bearing.** xterm focuses from `onTapDown`, so it needs the press to be recognised as
  a *tap* — and on web a mouse has one logical pixel of slop, so an ordinary click that drifts two
  is a drag, focuses nothing, and leaves a selection behind that the *next* tap is spent clearing.
  That is what made clicking back into a terminal take a random number of attempts. A `Listener`
  does not compete in the gesture arena, so it sees every press however the press is later
  interpreted. The microtask is the other half: a focused text field anywhere on the page unfocuses
  on any pointer down outside itself (`TapRegion`), and that runs *after* an inline handler, so
  focus lands on the route's modal scope and the keyboard goes nowhere. Deferring puts the request
  last, which is the only position that survives.
  `test/presentation/remote_shell_focus_test.dart` pins both, and its gesture must stay
  `PointerDeviceKind.mouse`: a touch pointer tolerates eighteen pixels before a press stops being a
  tap, and the whole bug lives inside that difference — the test sails through against the broken
  code otherwise.
- **"Allow copy" copies a selection on pointer release, and it has to run after the keyboard is handed
  back.** Copy in the remote terminal is Cmd-C on a Mac but Ctrl-Shift-C on Windows and Linux, because
  Ctrl-C is the interrupt there, so nobody found it. `RemoteShellView.allowCopy` (a
  `TerminalCopySetting`, **off by default** (it is the OS clipboard: history and sync would receive anything highlighted in a root shell), kept in `SharedPreferences` under `kintsugi-terminal-allow-copy`)
  makes letting go of the mouse over a selection write it to the clipboard and show "Copied (N lines)"
  for about two seconds. It runs from the same `onPointerUp` microtask as `_takeKeyboard`, which is why
  a double-click selection (made on pointer *down*) is already final; xterm 4.0.0 has no triple-click.
  It is read at every release, so the switch affects the next selection made, not one already open. It copies only for a
  primary-button press that made or changed the selection, spans more than one cell, and either moved the
  pointer past 18px (`kTouchSlop`) or under 2px (a double-click): xterm turns a click that drifts 2px into a
  drag that selects one to three cells, so a click-to-focus must not copy, and a
  right or middle click leaves an old selection standing and must not re-copy it. The price is that a
  short deliberate drag copies nothing: two or three letters, or a straight drag down to the next row
  (about 15.6px at 13px text and xterm's 1.2 line height), which highlights a whole line yet leaves the
  clipboard as it was. A double-clicked one-character word (`#`, `1`, `-`) is one cell and is never
  copied either: the view counts no clicks, so it cannot tell one from a drifting click-to-focus.
  The write is awaited and the note says "Copy failed" if the browser refuses. Ctrl-C is untouched. The switch (`_AllowCopySwitch`) is on shell sessions only.
  `test/presentation/remote_shell_allow_copy_test.dart` pins it, with the same `SelectionArea` wrapper
  and mouse pointer as the copy and focus tests.
- **The terminal's font family is `AppTheme.monoFamily`, the bundled Liberation Mono.** On web there
  is nothing to fall back to, because Flutter's canvas renderer cannot see Menlo, Consolas or any
  other system face: a family that is not registered silently lands in the proportional default,
  which for a terminal breaks every aligned column, box drawing and progress bar. It shipped that way
  once, when the face came from `google_fonts` under a family name of its own making and the terminal
  asked for the human one. Nothing in `flutter analyze` or a release build says a word about it;
  `test/presentation/remote_shell_font_test.dart` is the only check.
- **Sign Script sends the SHA-256 of `state.editorText`, and the server compares it with
  `ScriptContentHash.Of` over the stored script** — lowercase hex over UTF-8, on both sides. It is the
  text the box shows, deliberately not `state.result`, so any way the box and the server can come
  apart (another administrator's save, an AI run, a state bug like the old "Undo clear" restoring a
  stale in-sync flag) is a 409 and not a signature over a script nobody read. Change the encoding or
  normalise the text on either side and every sign fails; `InstructionsPanelBloc.scriptSha256`'s
  known-vector test is the check. The Changes tab's diff compares every byte — `\r` included — and
  draws invisible and text-direction characters as escapes (`core/text/invisible_characters.dart`),
  because "No changes" over a change the reviewer cannot see is the diff vouching for it.
- **Baselines' Sign sends the SHA-256 of the `document` string this client received**, and the
  server compares it with `ScriptContentHash.Of` over the stored document — the same rule as Sign
  Script above. The dialog shows that document re-indented for reading, but the hash is over the
  exact string, never the server's own `documentSha256` echoed back (which would prove nothing about
  what was reviewed). `SignBaselineVersion.documentSha256`'s known-vector test is the check.
- **A function passed through `.toJS` must return `void`, and only `flutter build web` can tell you.** An `async`
  closure returns `Future<Null>`, which dart2js rejects ("Function converted via 'toJS' contains invalid types").
  `flutter analyze` and every widget test pass regardless, because tests run on the Dart VM and never compile for the
  browser. `BrowserFilePicker`'s `change` handler only completes a `Completer` for this reason, and the file is read after it, in the method body. Run a real
  `flutter build web --release` (or the dev stack rebuild) before pushing anything that touches `core/platform/browser_*`.
- `web/pubspec.yaml`'s `environment: sdk:` constraint and `FLUTTER_VERSION` in `nginx/Dockerfile`
  have to stay compatible. Bumping one without the other fails at image build time rather than at
  merge, which is the good failure but only if somebody builds the image.


## The Vulnerabilities screens

**Three screens under one menu: CVE Reporting, CVE Mapping and Exposed Applications.** The CrowdStrike page that used to be a fourth is gone: Kintsugi no longer reads CrowdStrike's findings. A device's own known-exploited CVEs are on its page (`HostExploited`, mirrored in `host_exploited_mapper.dart`).

(The rest of this section was written for three screens.) `/vulnerabilities` is CVE
Reporting and `/vulnerabilities/mapping` is the queue, the same shape `/applications` and
`/applications/failed` already had — the unsuffixed path stays the reporting view so anything
already pointing at it lands where it did, and the sidebar's parent entry goes there too rather
than to the first item under it, because what an administrator opens this menu for is what is
being exploited right now.

**Exposed Applications (`/vulnerabilities/exposed`) lists every application with an open CVE and says who fixes it, and managing an application never removes
it from there.** The route is Managed Elsewhere (another tool owns it), No update path (nobody does), Kintsugi patches it (research found a path) or Not researched yet; the last two sort after the first two at the same urgency, so what needs a person stays on top. "Managed" is a label about who patches,
not a verdict on risk, so the CVEs stay visible and the row says whom to ask. The order and the urgency are the server's
(`GetExposedApplicationsQueryHandler`, `ExposureRules`): exploited first, then CVSS (9+ Critical, 7+ High, 4+ Medium, and an
unscored CVE ranks above Medium because a missing score is not a low one), and an application with no owner before one with an
owner. A Managed Elsewhere row carries a `source`: `Auto` rows are Kintsugi's own label, shown "(auto)" with a Confirm button,
and marking the name again (or changing its owner) makes it an administrator's. Both kinds skip research alike.
`ExposedApplicationDto` and `ManagedApplicationDto.Source` are hand-mirrored in `exposed_application_mapper.dart` and
`managed_application_mapper.dart`; an unknown route or criticality from a newer server reads as the louder value.

**It leads with what is being exploited, and that is the whole editorial decision.** One
out-of-date Firefox and one macOS 14.5, assessed against the live NVD API, produced 2183 CVE
matches of which exactly 10 were in CISA's exploited catalogue — among them CVE-2024-9680 and
CVE-2025-43300, both real in-the-wild zero-days. A list of 2183 reads as noise and gets ignored,
so the exploited set is the default view and a list, everything else is a number beside it, and
`GetVulnerabilityOverviewQuery.KnownExploitedOnly` applies that filter *server-side* — the two are
different questions of the database, not a client-side hide.

**Coverage travels with the readings.** CVE Reporting, the backlog, most exposed devices
and the exposure report show current detections separately from held findings. Missing or
malformed coverage is unknown. A gap cannot present a green zero. Device reasons can overlap.
Only complete readings with the same method support a trend or forecast. The device detail
panel shows the CISA detection time separately from the listing date and VulnCheck-only matches.

**Reviewed exceptions have version scope.** The Not Affected action requires a reason and
binds the decision to matched installed versions of the reviewed product. The list shows
those versions, marks old unbound decisions for review and offers Undo. A package has no CPE
mapping to override. The remediation panel explains the per-device 48-hour clock and marks a
confirmed finding for review if the proposed update cannot be verified.

**CVE Reporting opens with "Are we impacted?" (`cve_impact_card.dart`).** One CVE id in, a yes or no out, from
`GET /api/admin/vulnerabilities/impact/{id}`; the rule is in `src/CLAUDE.md`. The card draws what the server sent: it never works a
verdict out itself, and `cveImpactFromJson` believes a no only with basis `checked`. The verdict is a toggle; the explanation
(why, evidence per source, what to fix, the facts) opens under it. The card's text box is the first `TextField` on the screen,
so a test that wants the table's search boxes starts at index 1.
The third tab, **Recently listed** (`recent_cves_panel.dart`, `GET /api/admin/vulnerabilities/impact`), lists CISA's last 14 days with the same verdict per row, worst first. It is local state in the view, not the bloc's query, and a click on a row calls `CveImpactCardState.openFor` so the card above shows the full explanation.

**An expanded CVE names the hosts behind each "Fixing it" count (IP-1287).** `RemediationCountDto.Hosts` rides the existing
remediation read, so the list costs nothing until a row opens; `_HostList` in `cve_remediation_panel.dart` lists every
host on a status line, with no cap and no "Show all" (Shane's call: he wants the whole list, even for an Acrobat-sized CVE
of ~280 hosts). The column is "Asset status", never the register's product name (this repository is public and the register is
the deployment's choice). The assigned person is the short name only: the full name stays on the recorded Reveal path.
A distribution-package count has no host rows (it is counted by package triple), so it shows only its sentence.

**A Linux finding says why it is still open (IP-1341).** The server sends Ubuntu's own status for a package finding as `vendorStatuses`
on a CVE Reporting finding (`VendorStatus`, one line per LTS release and source package, shown under "Affected") and as
`vendorVerdict` on a device's known-exploited row (`HostExploited`, `host_exploited_mapper.dart`), with its own wording in `line`:
the client never works a verdict out. `noVendorFix` (deferred or ignored only) adds "no fix available from the vendor"; `notAffected` instead says "Ubuntu says this release is not affected, so there is nothing to patch" (`vendorHint` words both, for the device page and CVE Reporting), so a deferred or ignored CVE is not read
as a failed patch run. A device's package finding also reads "Needed by: gnome-shell, gjs (+12)" from `neededBy` (`HostExploitedItem.neededByLine`: the first three names and a count; no answer and an empty one say nothing, because neither shows that nothing needs it). A device's `releaseUpgrade` ("Release upgrade needed") shows at the top of its known-exploited section, and a
`notAffected` row stays listed but is not counted in the CISA KEV badge. The Autonomy page's `ReleaseUpgrade` cause is report only:
`patchNowConnected`/`patchNowOffline` are 0, so it has no Patch now.

**The second half of the screen is what it cannot see.** `unmappedSubjectCount` and
`unassessableHostCount` are headline numbers, `_CoverageNotice` spells them out in words, and an
empty findings table says which of the *three* empties it is — "nothing installed here is in
CISA's catalogue", "nothing has been assessed yet", or "no CVE matches these filters", which is
the only one with a way out and so the only one that names one. A vulnerability screen that lists
only what it managed to match reads as a clean bill of health, which is the same failure the
Vanta screen refuses by naming the eleven resource types it does not sync.

**A zero over a part-assessed fleet is not shown as good news.** The words and the colour use two different rules.
*Words:* whenever any application or operating system is unassessed (`VulnerabilitySummary.hasUnassessed`, `unmappedSubjectCount > 0`)
the empty exploited view says "none found among what has been assessed: only N of M", never "Nothing installed on this fleet is in
CISA's exploited catalogue". *Colour:* the Known exploited number is amber when fewer than half have a confirmed CPE
(`coverageIsLow`, a plain starting rule, not a measured one) **or** when CISA's catalogue has never loaded
(`kevCatalogueLoaded` is false); green only otherwise. A catalogue that never loaded also gets its own empty row ("CISA's catalogue
hasn't loaded yet, so nothing can be flagged as exploited"), because with nothing to flag against, an empty list is no answer. The
half rule counts distinct application and operating-system names and ignores `assessedPackageCount`, so a Linux fleet with 2,000
assessed packages can read "only 0 of 6", and a long tail of obscure applications keeps the number amber until somebody marks them
Not Applicable. Both are accepted. The stat's hint names the catalogue version and its refresh date in the viewer's local time (or says
it has not been loaded, which `_CoverageNotice` also says). Web only: every number was already in the summary.

**The table's headers filter and sort on the server, because the page is cut after them.** It
used to fetch a 200-row ceiling and say so in a hint. Sorting that in the browser would have
ordered the page rather than the set: re-sorting by Installs ascending shows the least-installed
*of the two hundred highest-scoring* while reading as the fleet's least-installed, and the hint
saying "showing the 200 highest-scoring" quietly stops being true the moment anybody re-sorts. So
`VulnerabilityQuery` — the exploited toggle, four filters, a sort key and a page — goes to the
server whole, and `GetVulnerabilityOverviewQueryHandler` filters and sorts the merged CPE and
package findings before taking 100 of them. Three consequences that are easy to get wrong:

- **Any change but the page resets it to zero.** The row that was on page seven of the old order
  is not on page seven of the new one. `VulnerabilityQuery.reset` is the only way to build one
  from another, precisely so that is not a thing a call site remembers.
- **The two totals on screen are different numbers and will disagree.** The segmented button
  shows `summary.totalCveCount`, every match in the fleet, which knows nothing about the header
  filters; the paginator shows `filteredCount`. With a Platform filter on, 847 above a page of
  31 is both correct and unreadable unless one of them is labelled, so the paginator says
  "matching" and the segment does not.
- **The search boxes debounce in the bloc, not in the widget, and one timer per field.** Each is
  a round trip, and the last answer back is not necessarily the last one sent —
  `VulnerabilitiesBloc` carries a generation counter for that, so a slow page-one response cannot
  overwrite a fast page-two one. One *shared* timer is the subtler bug: moving between the two
  boxes inside the debounce window cancels the first field's pending request, and the second
  field's event carries nothing for it, so text still visible in the first box is never applied.
- **An empty table keeps its table.** The filters and the Clear Filters button live in the
  toolbar, so replacing the table with a panel that says "clear them from the toolbar above"
  removes the only control that would — the empty message is a *row*, the way the mapping queue
  does it, and only a fleet with nothing assessed at all gets a bare `EmptyPanel`.
- **`SearchField` re-syncs its controller in `didUpdateWidget`.** It seeds the controller once,
  so without that, Clear Filters emptied the query and left the typed text in the box claiming a
  filter that was no longer applied. Guarded on the controller's own text as well as the old
  value, or a debounced round trip moves the cursor to the end mid-word.

**The detail panel is collapsed, behind an expander in a trailing Details column.** A hundred
rows each carrying a CISA advisory, a CVSS vector and a per-subject breakdown is not a page
anybody reads — the table is for finding the row, the panel is for the one row that turned out to
matter. One at a time, as the Applications table does it, and keyed by **CVE id** rather than by
position because this list re-sorts and re-pages under the reader: position three is a different
CVE after a sort. `_load` clears it with the request that replaces the rows, or the panel would
reappear the moment that CVE's row came back.

**Severity and Score are two columns because they are two orders.** The band is NVD's label and
the score is the number behind it, and across CVSS revisions a v2 HIGH and a v3 HIGH do not begin
at the same figure — so Severity sorts by `VulnerabilityFindingSort.BandRank` and Score sorts by
`CvssBaseScore`. A column that sorts by something other than what it displays is unreadable, which
is what a single column carrying both did. Their filters differ for the same reason: Severity
picks a band (plus `Unscored`), Score takes a *floor*, because "everything at 7 and above" is not
"the ones labelled HIGH". A row counts as unscored when **either** half is missing, and that
rule has five call sites that must not drift: `_isUnscored` in the screen, and `IsUnscored` in the
handler driving the Unscored filter, both sorts, the default order and the score floor. Keying any
of them on one half instead is a table contradicting itself, and it shipped that way for a commit:
a row reading "Unscored" sorted inside the HIGH block because the band sort asked only about the
band, and a row with a blank Score cell answered a "7 and above" filter because the floor asked
only about the number. An unscored row sinks to the bottom of every order in both directions: it
is an unknown, not a mild one, and floating it to the top of an ascending sort buries the
low-but-known rows somebody just asked to see.

**The Platform column is `PlatformBucket`'s OS buckets, not a second classifier.** "macOS" has to
mean the same thing here as in the Applications screen's Platform column, so the server buckets
through `PlatformBucket.From` and only renames the leftover: `generic` surfaces as `Unknown`,
which is a filterable value rather than a blank, because a host whose reported operating system
nothing recognises is exposed just the same. A CVE carries a *list* — an OpenSSL flaw is a
Homebrew install on the laptops and a distribution package on the servers, and a column showing
one of them sends somebody to patch half the estate. Package findings are Linux by construction,
since only the Linux agent reports packages at all.

**The Settings > Vulnerabilities run panel shows the stage, the subject and a bar — and one
button that is Cancel while a run is in flight.** What stood there was "an assessment is
running…", which on a run that takes an hour is indistinguishable from one that has hung; a moving
package name is the difference. `VulnerabilityRunStatus.fraction` is null for a stage the server
could not count, which is the `LinearProgressIndicator`'s indeterminate value — and it clamps,
because that widget asserts on anything outside 0..1 and a stage miscounting itself is cosmetic
rather than worth a red screen. The button is one control in two states rather than two controls,
since exactly one of them is ever a thing that can be done; it goes disabled and reads "Cancelling…"
once asked, because a second press is a 409 and "it is already stopping" is the honest answer. A
stopped run renders as `AlertBox.info`, never as an error: every stage of a run commits as it goes,
so a cancel kept real work — and `lastRunCancelled` has to be read *before* `lastRunSucceeded ==
null`, which is also what a server that has run nothing looks like.

**The CPE mapping queue is its own screen, and the two stay joined in words rather than in
layout.** It began as the second half of the reporting screen, on the reasoning that an empty
findings table is where somebody notices the queue needs draining — which holds for noticing and
not for doing: draining three hundred rows is a session of its own, and it was happening below a
findings table that does not change until the next assessment run, so every scroll, filter and
bookmark carried a page of CVEs irrelevant to the work. What replaces the adjacency is copy:
`_CoverageNotice` and the empty-findings panel both name CVE Mapping wherever they report a gap,
so the screen that admits it cannot see something says where that is fixed. Keep that — a coverage
gap reported with no next step is most of the way back to the clean-bill-of-health failure this
screen exists to refuse. `CpeMappingQueue` stays a widget rather than becoming the screen itself,
so `cpe_mapping_queue_test.dart` can pump it without a router; the screen is a `PageScaffold`
around it, and the prose about what a CPE is lives in that scaffold's subtitle, not twice.
It is its own BLoC (`CpeMappingsBloc`) beside `VulnerabilitiesBloc` — which is what made the split
cheap, and still matters: confirming a mapping reloads the queue and not the findings. Dictionary
results are held per mapping id, so opening a second row does not wipe what the first was showing,
and `busyId` is a single row's id so one confirm does not grey out every button on the page. The screen says why the search results are candidates rather than an
answer — "slack" ranks Slackware Linux first — because a reviewer who takes the top hit on trust
is the failure mode the whole review step exists to prevent.

**The queue is one row per subject, and the row is the decision.** Ten columns — a selection
checkbox, the application, its CPE, the vendor and product NVD matched, the confidence, the status,
the host and CVE counts, and three action icons — because a reviewer draining a three-hundred-row
backlog needs to compare rows, and this screen began as a stack of permanently-open panels where
six subjects filled a display. Everything only the row being worked on needs — the dictionary
search, the candidate list, the installed versions, the last error — opens under that row and
closes again, one at a time, the way the Applications screen's instructions panel behaves. Every
column carries a filter in its own header (`TableColumnSpec.filter`), and the header checkbox uses
`TableColumnSpec.headerContent`, which exists for exactly this. The Status filter lists its options
alphabetically **by the label a reader sees**, sorted at the widget (`_statusesByLabel`) and not by
reordering `CpeMappingStatus` — that enum is an ordinal on the wire, so moving a member there would
re-map every value on both sides.

**Rows are keyed by mapping id, and that is load-bearing.** `GetCpeMappingsQueryHandler` sorts
suggested rows first, so confirming one moves it down the table; without `KintsugiTableRow.key` the
open detail panel's `State` — three text editors — stays at the position instead of following the
row, and a reviewer sees another subject's half-typed vendor under the row that just moved.

**Select-all means "everything these filters leave", never everything in the queue**, and the bulk
actions act on `state.actionableIds`, which is the ticked *visible* rows. A header checkbox that
reached past a filter would confirm mappings nobody had read — which in this feature means
attributing another product's CVEs to yours. The bulk result is reported with every skipped subject
named: "12 of 40" and nothing else reads as a success, and the twenty-eight it passed over are
precisely the ones that still need somebody.

**Every bulk yes has a bulk no.** A group offers Confirm all and All N not applicable over the
same unconfirmed members, and the selection toolbar offers Not applicable
(`/mappings/not-applicable`), which also removes the findings of any confirmed row ticked.

**The row's tick and the panel's Confirm are different actions.** The tick accepts the pair the row
already carries, which the server confirms without asking NVD again — every stored suggestion was
checked against the dictionary before it was written. The panel's button confirms what has just
been typed, which is the path that re-checks. Bulk Confirm is the tick, forty times, for the same
reason: `/mappings/confirm` exists because forty per-row confirms would be forty NVD requests
against an allowance of five per thirty seconds.

**The Confidence column is computed, not stored and not asked of the model.** `CpeConfidence` on
the server scores the row from evidence anybody can re-derive — whether the reported name and the
CPE share a whole word, and whether a human has already decided. Whole words, not substrings: 
"slack" sits inside `slackware_linux` and "zoom" inside `zoomtext`, so a containment test would
present both of this screen's canonical wrong answers as near misses.

**A finding says which database answered it, and that is not decoration.** An application is
matched by version range against NVD; a Linux distribution package is matched against its own
distribution's advisories, which account for backported fixes. The two claims mean different
things, so `VulnerabilitySubjectKind.sourceLabel` states which one a reader is looking at, once
per kind on an expanded finding. That enum is deliberately separate from `CpeSubjectKind` —
a package has no CPE mapping at all — though their first two ordinals match on purpose and a
test pins that.

**A score marked "calculated" was computed here, not published by NVD.** OSV carries a CVSS
vector and no number, so a CVE found only through a Linux package is scored from its vector —
which is exact arithmetic, not an estimate. The marker is there because the *vector* may be the
distribution's analysis rather than NVD's, and the full vector is shown on the expanded row so
the number is checkable against its input. Do not drop the marker on the grounds that the score
is correct; it is, and that is not what the marker is about.

**`hasAnyCoverage` counts assessed packages as well as confirmed mappings.** A Linux-only fleet
is fully assessed with zero `CpeMapping`s confirmed, because a distribution's source-package name
needs no review; reading only `confirmedSubjectCount` would tell that fleet nothing had been
looked at.

**`PageNavigator.openInNewTab` exists for the links out to NVD.** `go` replaces the current page,
which would lose whatever the administrator was reading; the new method goes through the same
interface rather than reaching for `package:web`, because `BrowserPageNavigator` is deliberately
the only file in this app that imports it. `noopener,noreferrer` because this app is behind a
session cookie.

**The three new enums cross the wire as ordinals**, like `AuditProvider` and `AuthProvider` before
them, so `CpeSubjectKind`, `CpeMappingStatus` and `CpeSuggestionSource` in
`web/lib/domain/entities/enums.dart` mirror the C# declaration order and new members are appended,
never inserted. `test/data/vulnerability_mapper_test.dart` pins the ordinal *positions* rather than
just a round trip, because nothing in CI compares the two sides and a member inserted on either one
silently re-maps every value.

**The remediation panel** (IP-1263). The detail panel under `FindingInWords` shows `CveRemediationPanel`: "Fixing it"
(whether Kintsugi forces this CVE, a Patch now button with a confirm dialog naming the host count and the
five-minute warning, and per subject one line per status) and, only when `needsContainment`, "Containing it" (the
rule steps with their basis, NVD's https links, and the AI draft labelled as a draft with its sources, or a line
saying one is coming within the hour). `VulnerabilitiesBloc` loads it when a row expands
(`VulnerabilityRemediationRequested`), keyed by CVE id like the panel, and `_load` drops it with the expanded CVE.
`RemediationStatus` and `ContainmentBasis` go on the wire by name; an unknown status reads as `noFixYet` (the louder
one) and an unknown basis as `kintsugi`. Every status has one fixed phrase in a Dart switch (`statusWords`), so a new
status fails to compile instead of rendering blank. Server-derived and AI text is shown as plain `Text`, never
rendered as markdown or HTML, and a link is opened (`PageNavigator.openInNewTab`) only when it is https.

## The Hosts page, organised: tiles, bars, filters, sort, details

`presentation/hosts/`. The page is a summary (tiles), a "Where it fails" stacked bar per group, a filter bar with chips, and the table. The rules that are easy to break:

- **Sort is natural order, not alphabetical-by-default.** `ascending: true` means the column's natural order (names A-Z, counts highest first, health worst first, connected first). Descending reverses only the primary comparison; the tie-break is always hostname A-Z, then id, so the order never jumps between polls. The page opens on `hostDefaultSort` (connected first, then most recent check-in). A header's ▾ and its text both sort (Hostname, Serial, Model, Department, Location, Health, Updates, CVEs, Status, Last uptime); there are **no header filter menus**. Updates, Security agents, Connection and CVEs sit at the top of "+ Add filter" as **Quick filters**: a tick box per value that applies at once (no Apply), several ticks at once (`_quickFields` in `hosts_filter_bar.dart`). The other fields (department set, location set, and so on) are under "More filters" and keep the value list with Apply. The quick tick box is display only (`ExcludeFocus` and `IgnorePointer`): the row is the one control and the one Tab stop. All in `hosts_filters.dart`, tested in `hosts_filters_test.dart`.
- **Filters: OR inside a field, AND across fields.** Free-text search stays in the Hostname header and is separate from the chips.
- **A click on a bar segment applies two chips at once** (the group, and the health state) and scrolls the table into view with the title "HR · Pending". A second click on the same segment removes both. Clicking the group's *name* applies the group chip only. The bars are counted without the group's own filter, so a group keeps all its colours while one is chosen.
- **The label for "no value" is `Not set`, with no parentheses.** `hosts_screen_test` counts text matching `^\(.*\)$` to find the agent version, so a parenthesised label breaks it.
- **Model is blank until an import (or a future agent report) fills it.** A blank model is shown blank everywhere: the cell shows only the OS line, there is no dash or "Not set yet", it is not a group in the Model bars or a value in the Model filter, and the hover card and panel omit the row.
- **Names and emails are private.** The list carries only `assignedShortName`. The full name and email come from one `POST /api/hosts/{id}/assigned-person/reveal` (a POST because it writes a record, which a cross-site GET could forge), made only when the admin presses "Reveal name and email"; the server records it on the host's activity timeline. That timeline is pruned by retention and goes with the host, so the UI says "activity timeline", never "audit log". Never call it on open, on hover or to prefill anything. "Remove name and email" (confirmed first) deletes them through `PUT /api/hosts/profile` with `clearAssignedPerson: true`; the panel shows them gone at once, the list on its next poll.
- **The import reads the CSV in the browser** (`core/text/csv.dart`, `host_profile_import.dart`) and sends only the chosen columns, so an unchosen column never leaves the machine. The name and email boxes start unticked. With the name or email box ticked, an empty cell is sent as `""`, which clears the stored person (in Snipe-IT it means the device is checked out to nobody); an unticked column is not sent at all and keeps what is stored. A file with no serial column (a Snipe-IT Users export) is refused with a message saying to use the Assets export. Rows go in batches of `hostImportBatchSize` (10,000, the server's limit).
- **The Terminal tab on the host activity page is a panel with an "Open terminal" button, not an embedded terminal.** `RemoteControlBloc.close()` does not end the server session, only an explicit disconnect event does, so embedding would leave an orphaned root shell whenever the tab is left. The header Terminal and Connect buttons and the tab all go to the existing routes.
- **"End-user devices | Servers" is the first thing on the page, and everything else works within its side** (IP-1129). It opens on End-user devices; `?role=servers` opens Servers (`hostRoleFromQuery`, `Routes.hostsFor`). The side is `HostSummary.role`, which the host's own agent reports. Search, filters, sort, tiles, "Where it fails" and the agent banner all read `HostsState.sideHosts`, never `hosts`. A flip keeps the search and every filter the other side offers, and drops the rest (`HostFilters.forRole`) and the ticked hosts (`HostsRoleChanged`). The route keys the screen on its query **without `role`**, and the switch writes the address it had with only `role` changed (`Routes.hostsFor(role, keep: ...)`). A key that included `role`, or a switch that wrote a bare `/hosts?role=servers`, would rebuild the bloc and lose the search each time, including a `?search=<serial>` from the asset register. So `_HostsView.didUpdateWidget` follows a changed `role` itself, which is what Back between the sides needs. **The Servers view has no Select, Department or Location column** (320px less) and has an **OS update · uptime** column instead (`HostOsUpdate`, the details panel's widget: Update Available, Restart Needed, with IP-1131's `serverUptimeText` beneath it from `HostSummary.lastBootUtc`: "Up 3 days", or "Uptime unknown" before the agent reports a boot), and a **Mode** column (IP-1130: `ServerPatchModeCell`, the mode with Last patched and a waiting Do now beneath it, one column rather than two so the table stays under the End-user side's width), so its `minWidth` is 1,590. It has no "No department or location" tile, no department, location or organisation filter or grouping (`HostFilterField.appliesTo`, `HostGroupBy.appliesTo`), no import button, and no assigned person, department or location on the hover card. A server is nobody's desk. Don't fill the room with invented facts. Uptime is the agent's boot time (IP-1131), not "Last uptime", which is the last check-in; it sits under the OS update rather than in a column of its own, for Mode's reason: the table stays under the End-user side's width. A server's details panel has a **Patching** section (`ServerPatchingControls`): the mode picker, the window editor in Window mode, and **Do now** in Window and Manual mode, which asks first and is disabled while one waits or maintenance mode is on. The window is saved with the browser's IANA zone (`TimeZoneSource`, `Intl.DateTimeFormat().resolvedOptions().timeZone`; never `DateTime.timeZoneName`, an abbreviation). The server decides when the server patches, so nothing here judges the window. Its routes are `ServerPatchingRepository`'s, kept apart from `HostRepository` so the Hosts screen's test doubles need nothing new.
- **Software and Baselines have the same switch** (IP-1141): `HostRoleSwitch` (`presentation/hosts/host_role_switch.dart`), the one widget all three pages use, with the same keys and the same `?role=servers` (`hostRoleFromQuery`, `Routes.softwareFor`, `Routes.baselinesFor`). There it counts rules, not hosts. Each title and baseline carries `role` (by name, `hostRoleFromJson`; anything unknown is an end-user one), and the screen lists only the chosen side's; the server already counts only hosts of a rule's role, so nothing is filtered by host here. Add Software and Import Baseline send the side as `role` (a pasted baseline's own `role` is overridden: the switch is what the administrator was looking at). The Servers side opens empty with an empty state saying its rules act on servers only. Unlike `/hosts`, those two routes are **unkeyed**: there is no other query to key on, so go_router reuses the screen when only `role` changes, and `didUpdateWidget` follows it, keeping the loaded list. The switch flips the side in the screen's own state and then writes the address through `GoRouter.maybeOf`, so the screen tests can pump it without a router. Secrets on the Software screen are shared by both sides and sit above the switch.
- **Fleet figures count end-user devices only** (IP-1129). The server's `Hosts/FleetFigures` covers the Autonomy page, its daily KPI snapshots and the Horizon feed. In the browser, the Hosts tiles (by the switch) and Patch Health (`endUserDevices` in `patch_health_model.dart`) do the same. Vanta still gets every host, as `SERVER` or `WORKSTATION`.
- **The table has thirteen columns, sized to fit a 1,600px page with no sideways scroll** (the approved mockup's twelve, plus Snipe-IT beside CrowdStrike in IP-1320; CrowdStrike is the old Security agents column): Select, Hostname, Serial, Model (OS beneath), Department, Location, Health, CrowdStrike, Snipe-IT, Updates, CVEs, Status, Last uptime, Actions. **The header words set most of the width** (`_labelFloor`), not the minimums, so IP-1320 bought its room with `_tableGutter` (6 to 4) and by trimming minimums; the 1,600px test in `hosts_organized_test.dart` is what says when it is full again. Each flexible column is a `_ColumnWidth(min, flex)`: never below what its cell needs on one line, and sharing the rest. Hostname and Serial never wrap (ellipsis). **Do not add a column back without taking a width from another**: the minimums add up to about 1,470 and `minWidth` is 1,500. OS update, IP address, agent version and failed-patch count are not columns; they are rows of the details panel (`HostOsUpdate` is the old OS Update cell, moved to its own file), and the IP address is also on the hover card. CVEs is one column: the badge is the count *not confirmed fixed* (`unpatchedCveCount`, the one that alerts) and the count confirmed already up to date is in its tooltip and the panel.
- **BitLocker recovery keys** (IP-1158, `presentation/bitlocker/`). A Windows host's page has `HostBitLockerKeysPanel` (loads
  itself, shown only when `GetHostBitLockerKeys` is registered, like the Printers panel) with "Key not escrowed" from
  `HostActivity.recoveryKeyNotEscrowed`; the details panel shows the same chip from `HostSummary.recoveryKeyEscrow`, and the
  Hosts page's "Recovery key" filter lists Not escrowed, Escrowed and Not applicable. "Find a BitLocker key" sits beside
  Export data on the Hosts page because a removed host has no host page. **The password lives only in the reveal dialog**:
  `BitLockerRevealCubit` is created by the dialog and closed with it, and drops the password as it closes;
  `RevealedBitLockerKey.toString` is redacted (the app's `Equatable` states print their props). Reveal stays disabled until
  the reason has 5 characters, the server's floor, and a dialog reveals once.
- The activity timeline has two more event kinds, `HostProfileChanged` and `AssignedPersonRevealed`. New kinds are appended to the enum so the existing ordinals do not move.

## Restart Policy (Settings)

`presentation/settings/restart_policy_*`, reached from the Settings sub-menu. It edits the fleet-wide restart numbers and the per-department rules (`RestartDepartmentRule`): a department can be told the exact restart time in advance (**advance notice**), restarted by the standard policy, or left alone (**exempt**). The server resolves a host's policy from its department at check-in; the department never goes to the agent.

- **`RestartTreatment` goes on the wire by name** (`wireName`, `AdvanceNotice`), because the C# enum has `JsonStringEnumConverter`. Do not send ordinals. `restart_policy_mapper.dart` reads an unknown name as advance notice, the gentler treatment.
- **`RestartRollout` ("Switched on") goes on the wire by name too** (`Off`, `Prompts`, `Enforce`). The mapper reads a missing
  or unknown one as `off`, so saving from an older or confused client can only switch fewer PCs on, never more. It is the
  fleet's switch; a PC switched on by its own file stays on, which the page says.
- **`knownDepartments` is read-only.** It is the departments the hosts are filed under, so a rule is picked from a list and not typed; the mapper does not send it back. Matching on the server is exact, ignoring case and spaces.
- The form parses numbers leniently and lets the server validate, as the patching policy does: the limits live in one place.

## Locations (device location, IP-1218)

`presentation/locations/`, a top-level screen beside Hosts, plus `settings/location_*` (Settings > Location) and the Location
section of the host details panel (`hosts/host_location_section.dart`).

- **One pin per host, from `GET /api/admin/locations/latest`, refreshed every 60 s** by the `Polling` mixin. `LocationsBloc` reads
  the retention (`/settings/location`) once, only for the date picker's window. A pin older than 24 h is drawn grey; the label is
  the person, else the host name, and the server never sends the full name (`AssignedPerson.ShortName`).
- **The camera is fitted by `MapOptions.initialCameraFit` and the `FlutterMap`'s key**: a change of view (first answer, one host's
  day) is a new key and so a new fit, while a poll that changes neither keeps the person's pan and zoom. Do not "fix" it with a
  `MapController` call before the map is built.
- **OpenStreetMap's tile policy needs the visible "© OpenStreetMap contributors"** (`SimpleAttributionLayer`) and a real
  `userAgentPackageName`. There is no CSP anywhere (nginx sets none and `web/index.html` has no meta tag), so nothing needed
  allowing for `tile.openstreetmap.org`; if a CSP is ever added, the tile fetch needs `img-src https://tile.openstreetmap.org`.
  shortcut: the tiles come from tile.openstreetmap.org, which sees the administrator's IP and the area viewed, and OSM's tile policy
  is for light use, so self-host tiles if use grows.
- **`/locations?host=<id>` opens straight into that host's history for today**; the route is keyed on `host` for the reason `/hosts`
  is keyed on its query. History asks for the *local* calendar day as a UTC span (`LocationsBloc.dayRange`); the server refuses
  more than 31 days.
- **Every enum is a camelCase string on the wire** (`LocationStatus.wireName`; source and trigger are kept as the words, so a word a
  newer agent adds still displays). An unknown status reads as `error`.
- **A bloc handler must await before it reads `state`.** `state.copyWith(pins: await read())` evaluates `state` first and writes back
  a stale copy that undoes a history opened meanwhile; the tests pin it.

## The asset register on the Hosts page, and its settings

The server's half (the hourly pull, what a short pull keeps, the host-health route) is in `src/CLAUDE.md`. The shapes
are `HostDto.diskEncryption` and `HostDto.asset`, read by `hostFromJson` / `hostAssetFromJson` in `host_mapper.dart`
and pinned by `test/data/host_asset_mapper_test.dart`; every field may be absent, because an older server sends none.

- **The Asset section shows the register's answer and computes nothing.** `asset.checks` are drawn as sent, a chip of
  `tag` beside its `label`, never worked out here: comparing the holder with the last logged-in user in Dart would be
  a second author of a rule the register owns, free to disagree with it. `host_asset_panel_test.dart` pins a host whose
  holder and last user differ getting no badge when the register sent none. Workflows are status only, each a link.
- **The holder is the host's assigned person, not an asset field.** The server writes it into `AssignedName`/
  `AssignedEmail`, so the section shows `assignedShortName` (or the revealed name) and Reveal stays the one personal-data
  path, with its recorded reveal. Do not add a holder field to `HostAsset`.
- **Links are https only, on both ends.** The server drops anything else and `_https` in the mapper drops it again;
  they open through `PageNavigator.openInNewTab`. The record link reads `assetUrl` and is labelled "Asset record",
  never by product: the system behind the register is the deployment's choice.
- **Disk encryption** is a Device fact, hidden when null like the tray app. Off is red and Suspended amber.
- **Site, Device type and Asset status are ordinary "+ Add filter" fields** (`HostFilterField.isAsset`), offered only
  once some loaded host has an asset. Their values are what the loaded hosts carry, with no `Not set`: a host the
  register does not list matches only while the field is not filtering. `?site=`, `?deviceType=` and `?assetStatus=`
  set one value each, beside `?health=`. Tested in `hosts_asset_filters_test.dart`.
- **`/hosts?search=<serial>` (`Routes.hostsSearch`) is a contract with the register**, which links each device there.
  The search is trimmed and case-insensitive and already matches the serial. The route's `ValueKey(state.uri.query)` is
  load-bearing, as on `/applications`: without it `/hosts` → `/hosts?search=X` reuses the screen and filters nothing.
  `hosts_search_link_test.dart` pumps the real `createRouter` and fails with the key removed.
- **Settings > Asset Register** (`asset_register_screen.dart`, `/api/admin/asset-register`) is Outlook Signatures'
  shape, for its reason: the pull's token audience *is* the register URL, so there is no audience box for it, and the
  register must expect that exact string. The host-health audience is a separate box because it is what Kintsugi
  accepts, not what it mints. Allowed callers are one per line, and empty refuses everyone. "Pull now" pulls with the
  saved settings and then re-reads the status; a null answer means the pull is switched off here. Its errors are kept
  apart from the settings error so a failed pull does not read as a failed save.

## The Autonomy report's sections for a customer

The Report tab builds one `ReportDocument` that the preview draws and the PDF writes (`autonomy_report.dart`), so what is
checked on screen is what is downloaded. Three optional sections answer a customer's questionnaire: outstanding exploited
vulnerabilities, who answers for each CVE, and operating system support. They use the exposure and end-of-life reports
(`GetExposureReport`, `GetEndOfLifeReport`), read when the page opens and passed to `buildAutonomyReport`.

**Everything that names something starts off.** Each section is unticked, and inside it the detail (the CVE list, the owner
names with target dates and controls, the operating system list) is a second box, shown only while its section is ticked and
unticked at first. A detail box does nothing while its section is off. With the data unread, a ticked section says so rather
than showing zeros. Lists stop at `reportDetailLimit` (100); the CSV downloads in the two dialogs stay complete and are for
the administrator's own use. A new section that names people or devices follows the same rule.

**Audience, KEV backlog, most exposed and the policy text.** `ReportOptions.audience` is Internal or Customer. A customer copy
drops "Why patching is slow" and "How to be faster" and **never names a device**, whatever box is ticked: Most exposed shows
"Device A", "Device B", and the "Name the devices" box is not offered. The KEV section draws only `KevBacklog.trendPoints`, the
days assessed the same way, so a drop in coverage never draws as a drop in exposure; with partial coverage it leaves the chart
out and says why. The security policy section prints `policyItems`: question and answer pairs the Report tab prefills from
`defaultPolicyItems`, and the administrator edits, removes or adds to (the + button) for each customer before downloading.
They are held in the page, not saved. The report numbers the items with a question, bold, with the answer under
each, and leaves out an item with no question. **"+ Add topic" adds a heading with no answer**: a question after a topic is
numbered under it (1, 1.1, 1.2, then 2, 2.1), a question before any topic is 1, 2, 3. `policyNumbers` works the numbers out for
both the Report tab and the report, so what is typed and what is printed cannot disagree. `policyFirst` ("Place the questions: At the top / At the end") puts the section before the executive summary instead of after the rest, for a customer who wants the answers first; it moves nothing else. A question under a topic (5.1) and its answer are set in by `policyIndent` (`ReportText.indent`), so the topic stands out. The
defaults say only what Kintsugi does (the 48-hour clock, the NVD and KEV sources, owner, target date and interim control); the
policy itself is the administrator's, so do not add a claim about a certification or a process Kintsugi cannot show.

## CrowdStrike and Snipe-IT status, and the Coverage panel (IP-1320)

The server's half (what the snapshots are, the matching, the severity order of the word, why servers count in two of the numbers)
is "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in `src/CLAUDE.md`. The shapes are `HostDto.crowdStrike`,
`crowdStrikeReason` and `snipe` (read in `host_mapper.dart`, `hostSnipeFromJson`) and `CoverageDto` (`fleetCoverageFromJson` in
`autonomy_mapper.dart`), pinned by `test/data/coverage_mapper_test.dart`; an older server sends none of them and they read as null.

- **The Hosts page.** The **CrowdStrike** column (it was Security agents) draws the word as a `StatusChip` (`crowdStrikeLabel`,
  `crowdStrikeChipKey` in `hosts_format.dart`) with both views in the tooltip, plus the old "Device ID changed" note. A word this
  build does not know reads as Unknown, never OK. A host from a server older than IP-1320 has no word and shows the device view as
  it always did. The **Snipe-IT** column (`_SnipeCell`) shows the status label coloured by type (deployable green, pending amber,
  undeployable or archived red), Not in Snipe-IT red, Duplicate amber, a dash for a serial that cannot be matched, and nothing until
  the first Snipe-IT sync; a chip with a link opens the asset through `PageNavigator.openInNewTab`. Neither column sorts and there
  are no new filters. The existing Security agents filter keeps its name and the device view.
- **The Coverage panel** (`autonomy_coverage.dart`, shown by `AutonomyScreen` only when `GetFleetCoverage` is registered) loads
  itself in a request of its own after the page, so a slow Snipe-IT or CrowdStrike read never holds up the patching figures. Five
  tiles in `_Tiles`' style; a tile with no data shows "—" and its hint ("CrowdStrike device list not read yet: Settings >
  CrowdStrike", "Snipe-IT not read yet: Settings > Snipe-IT") and does not open. One list is open at a time, as under a cause. A
  Kintsugi host row links to `Routes.hostsSearch(serial)` and a Snipe row opens its link in a new tab. A failed read shows its message in
  the panel and leaves the rest of the page alone. Unlike the rest of the page it counts servers in the CrowdStrike numbers, and says so.
- **Settings > CrowdStrike** now says when the device list was last read and how many devices it held (`lastSyncDevices`).

## Fleet hygiene on the Hosts, Patch Health and Autonomy pages (IP-1343)

Server half: "Fleet hygiene" in `src/CLAUDE.md`. `HostDto.membership` (`inUse`, `stockReady`, `stockRetiring`, `unknown`; read in
`host_mapper.dart`, an older server's host is `inUse`) makes `HostSummary.isRetiringStock`. **IT stock waiting for a wipe or disposal is
listed but not counted:** the Hosts tiles (`HostsState.countIn`, `withoutPlace`) and Patch Health (`endUserDevices`, so the fleet size and
the rows) skip it; the Hosts table still shows it. The Autonomy page shows it once, as `StockRetiringRow` (`autonomy_stock.dart`), a
collapsed row under the causes, "In stock, waiting for wipe or disposal: N (not counted)", from `AutonomyDto.stockRetiring`. The
causes `unassigned-exposed` (category `Exposed`, always first in `_Causes`), `dead-agent` and `stock-ready` (category `Stock`) arrive as
ordinary causes. The Coverage panel has a **sixth tile**, "Online in CrowdStrike, silent in Kintsugi" (`onlineInCrowdStrikeSilentInKintsugi`,
needs the CrowdStrike view). Pinned by `coverage_mapper_test.dart`, `autonomy_coverage_test.dart`, `autonomy_stock_test.dart`,
`patch_health_test.dart` and `hosts_role_filters_test.dart`.

