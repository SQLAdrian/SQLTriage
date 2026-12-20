<!-- In the name of God, the Merciful, the Compassionate -->
<!-- Bismillah ar-Rahman ar-Raheem -->

# Security Policy

## Supported Versions

| Version | Supported          |
| ------- | ------------------ |
| 1.x     | :white_check_mark: |

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues.**

Instead, please report them via:

1. **GitHub Security Advisories** (preferred): Use the "Security" tab in the repository
2. **Email**: [adrian@sqldba.org](mailto:adrian@sqldba.org) (private security contact)

### What to Include

- Type of vulnerability
- Full paths of source file(s) related to the vulnerability
- Location of the affected source code (tag/branch/commit or direct URL)
- Step-by-step instructions to reproduce the issue
- Proof-of-concept or exploit code (if possible)
- Impact of the issue

### Response Timeline

- **Initial Response**: Within 48 hours
- **Status Update**: Within 7 days
- **Fix Timeline**: Depends on severity (Critical: 7 days, High: 14 days, Medium: 30 days)

## Security Best Practices

When using SQLTriage:

- **Credentials**: Use Windows Authentication when possible
- **Least Privilege**: Grant only the permissions listed in [docs/min-privilege-sql-login.md](docs/min-privilege-sql-login.md)
- **Network**: Use encrypted connections (TrustServerCertificate only in trusted environments)
- **Updates**: Keep the application and .NET runtime up to date
- **Logs**: Review audit logs regularly (logs/app-*.log)
- **Access**: Restrict application access to authorized DBAs only

## Known Security Features

- DPAPI credential encryption (Windows Data Protection API)
- Parameterized queries (SQL injection prevention)
- Comprehensive audit logging
- Rate limiting for query execution
- No plain-text password storage
- **Signed software updates** (see below)

## Software Update Integrity

The in-app updater downloads a release ZIP and applies it over the install. To prevent a
compromised update channel (release, DNS, CDN, or a hostile proxy) from delivering malicious
code, updates are cryptographically verified:

- **Update signatures.** The app accepts an update only with a detached `<zip>.sig` it can verify
  against its embedded public key (`Resources/update-signing-public.pem`). A pem with no key that
  imports refuses every update. No release tool writes that file today, so in-app updates are off in
  shipped kits (`Updates:Enabled` false), Community included. Every kit also carries
  `Update-SQLTriage.ps1`. It runs only when you start it, and it downloads only when you pass `-Tag`;
  otherwise it installs a zip you name.
- **Hard fail, no override.** A missing, malformed, or invalid signature aborts the update and
  deletes the download. There is no user bypass — this applies to both the automatic and the
  manual (air-gap) update paths. The signature is re-verified at apply time to close any
  swap-on-disk window.
- **Endpoint pinning.** The update endpoint is pinned to a compile-time host; a tampered
  `version.json` cannot repoint the updater elsewhere.
- **Kill-switch, off as shipped.** `Updates:Enabled` in `config/appsettings.json` turns the whole
  update subsystem off. The code default is `true`; every shipped kit sets it `false`.
- **Authenticode.** Release executables are Authenticode-signed with the same certificate.

### Script updates (private builds only)

The "script update" feature pulls `*.sql` files from the GitHub `scripts/` folder. Since U8 C13
(2026-10) it exists **only in private builds**: community and full builds contain no script-update
code or UI at all. In a private build a downloaded script is written only when its SHA-256 is listed
in a `scripts-manifest.json` whose detached signature verifies under the embedded update key; a
missing, unsigned, unreadable or older manifest refuses every file and writes nothing. When the
embedded pem holds no key that imports, every script update is refused. The feature is also gated by
`Updates:Enabled`.

## Outbound Network Calls (Egress Inventory)

**Rule (build 5783 and later): SQLTriage makes no call off the box without the user's yes.**
Every row below is either off as shipped or runs only after the user sets it up or says yes. The
free download from sqldba.org (5744) predates that: its WebView2 runtime can contact Microsoft 365 on
its own when Windows is signed in to Microsoft 365 (see the WebView2 rows). The list is
code-derived, checked by a 60-minute capture on build 5783.

Production SQL Servers this app connects to typically have **no egress** (see
`DEPLOYMENT_GUIDE.md`) - this inventory is about calls the *app itself* makes, from the machine
it runs on, not calls it asks a monitored SQL Server to make. Every entry below was found by
grepping `HttpClient`/`GetStringAsync`/`GetAsync`/`PostAsync` usage in non-test source; if a call
site is added, add a row here.

| Call | Where | Trigger | Off switch |
|---|---|---|---|
| GitHub release check (`api.github.com/repos/.../releases/latest`) | `Data/AutoUpdateService.cs` (`CheckForUpdatesAsync`) | Only when `Updates:Enabled=true`: once per app start, 15s after the shell loads (`MainLayout.OnInitializedAsync` → `StartBackgroundCheck`); also on demand from Settings → Updates → "Check for Updates" | Off as shipped: every kit ships `Updates:Enabled=false` |
| Update ZIP + `.sig` download (GitHub release asset URLs) | `Data/AutoUpdateService.cs` (`DownloadUpdateAsync`) | Operator clicks "Download & Apply on Exit" in Settings after a check finds a newer version - never automatic | Same `Updates:Enabled`; also gated on a signature being present at all |
| Script-update check (`api.github.com/repos/.../contents/scripts`, then `scripts-manifest.json` + `.sig`) + download | Private builds only: `Data/Services/Updates/ScriptUpdateService.cs` (`CheckForScriptUpdatesAsync`, `DownloadScriptUpdatesAsync`) | Operator-triggered only (script-update panel on Service Management) | Same `Updates:Enabled`; see "Script updates" above - absent from community and full builds |
| WebView2 Evergreen runtime installer (`go.microsoft.com/fwlink/...`) | `Data/WebView2Helper.cs` (`TryInstallWebView2Async`) | Desktop mode only, when the runtime is absent: the operator clicks "Install" and then says Yes to a consent dialog that names Microsoft's servers (`DownloadConsentText`; No is the default) | No call without that Yes. Once installed, the runtime updates itself from Microsoft as it does for every app that uses it |
| WebView2 runtime's own background traffic (Microsoft services, SmartScreen, account sign-in, DNS-over-HTTPS) | `DesktopWebViewNetwork.cs` (browser switches set before the desktop window starts) | Would start with the desktop window: an outbound capture of kit 5748 saw it within seconds | Builds before 5783 can contact Microsoft 365 (40.104.x.x:443) when Windows is signed in to Microsoft 365. From 5783 the Windows-account, single sign-on, Microsoft 365 and DNS-over-HTTPS features are switched off (`DesktopWebViewNetwork.DisabledFeatures`); a 60-minute capture saw no connection off the box from any process in the app's tree. Untested: DNS/UDP and other runtime versions |
| Azure Blob export to your own storage (Azure Storage SDK) | `Data/Services/AzureBlobExportService.cs` | Every edition. Only after the operator enters a connection string or SAS token in Settings → Integrations → Azure Blob Export, then exports or turns on auto-upload | Not configured as shipped |
| SQLDBA.ORG upload drop (Azure Storage, account `sqldbaorgstorage`) | `Data/Services/AzureBlobExportService.cs` (marker mode), `Data/Services/SqldbaDefaultUpload.cs` | Full and private builds, any licence tier: the operator chooses "Use SQLDBA.ORG Settings" and accepts the consent dialog, which names where uploads go and how long they are kept | Never in the Community build: its upload token reader answers nothing (`BundleAccessor.UploadConfig`). Paid builds: no upload without the recorded consent |
| SMTP via Microsoft Graph API (`login.microsoftonline.com` token, then `graph.microsoft.com/v1.0/.../sendMail`) | `Data/Services/NotificationChannelService.cs` | An alert fires and a Graph-mode SMTP channel is configured | Per-channel `Enabled` flag in `config/notification-channels.json` (Settings/Alerting Config UI); unconfigured channels never call out |
| Generic webhook POST (operator-supplied URL) | `Data/Services/NotificationChannelService.cs` | An alert fires and a webhook channel is configured | Per-channel `Enabled` flag, as above |
| PagerDuty Events API (`events.pagerduty.com/v2/enqueue`) | `Data/Services/NotificationChannelService.cs` | An alert fires and a PagerDuty channel is configured | Per-channel `Enabled` flag, as above |
| WhatsApp / Meta Graph API (`graph.facebook.com/.../messages`) | `Data/Services/NotificationChannelService.cs` | An alert fires and a WhatsApp channel is configured | Per-channel `Enabled` flag, as above |
| Portal daily-summary / export upload (Azure Blob Storage, SAS-scoped) | `Data/Services/Portal/*` (`OutboxUploader`, `SasIntakeBlobUploader`, `PortalPublishRunner`) | Licence-gated portal feature; compiled out of the community build. Uses the `Azure.Storage.Blobs` SDK, not `HttpClient` directly, so it is outside this grep's exact match but is a real egress path | No portal enrolment (no client id / intake SAS configured) - inert with nothing configured; feature is licence-bound (decisions 2026-08-05 §5) |
| Portal enrolment redemption (`IPortalEnrolmentClient.RedeemAsync`) | `Data/Services/Portal/IPortalEnrolmentClient.cs` | Would run once per install, only when a signed bundle carries an `enrolmentToken` and no credential is stored yet | **Not currently live** - no implementation is registered in DI (`PortalServiceRegistration.cs` resolves it via `GetService`, not `GetRequiredService`); the interface exists but ships with no transport behind it |
| SMTP (direct, non-Graph) | `Data/Services/NotificationChannelService.cs` (`MailKit.Net.Smtp`) | An alert fires and a direct-SMTP channel is configured | Per-channel `Enabled` flag, as above. Uses raw SMTP sockets, not `HttpClient` - listed here for completeness even though it falls outside the grep this table is built from |
| Loopback self-test (`http://localhost:{port}/_server/health`) | `Data/Services/ServerModeService.cs` | Once, right after Server mode starts Kestrel | Not egress - never leaves the machine; listed for completeness |

**What this inventory is not:** a runtime allow-list or a firewall rule. It is a read of the
source at the point this table was written; a code change that adds a new outbound call site
makes this table stale until it is updated.

