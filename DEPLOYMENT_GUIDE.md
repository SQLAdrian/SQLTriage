<!-- In the name of God, the Merciful, the Compassionate -->
<!-- Bismillah ar-Rahman ar-Raheem -->

# SQLTriage - Deployment Guide

## System Requirements

### Minimum Requirements
- **OS:** Windows 10 (1809+) or Windows Server 2019+
- **RAM:** 4 GB
- **Disk:** 500 MB free space
- **.NET:** .NET 10 (net10.0-windows), self-contained win-x64 — the runtime ships inside the installer
- **SQL Server:** SQL Server 2016+ (for monitoring)

### Recommended Requirements
- **OS:** Windows 11 or Windows Server 2022
- **RAM:** 8 GB
- **Disk:** 2 GB free space (for logs and cache)
- **SQL Server:** SQL Server 2019+

---

## Installation Methods

### Method 1: Standalone Executable (Recommended for Quick Start)

1. **Get** the free Community build from the form at https://www.sqldba.org/get-sqltriage/
2. **Extract** the ZIP file to a folder (e.g., `C:\Program Files\SQLTriage`)
3. **Run** `SQLTriage.exe`
4. **Configure** connection string on first launch

### Method 2: Inno Setup Installer (Enterprise Deployment)

1. **Use** the installer from your paid-edition SQLTriage kit, when the kit carries one. The free Community build has no installer: get it from the form at https://www.sqldba.org/get-sqltriage/ and use Method 1.
   (There is no `.msi`: the installer is built with Inno Setup, see `installer/SQLTriage.iss`.)
2. **Run** the installer with administrator privileges
3. **Follow** the installation wizard
4. **Configure** during installation or post-install

**Silent Install** (`<installer>.exe` is the installer file from your kit):
```cmd
<installer>.exe /VERYSILENT /NORESTART
```

**Silent Install with Custom Path:**
```cmd
<installer>.exe /VERYSILENT /NORESTART /DIR="C:\CustomPath"
```

---

## Configuration

### Connection String Configuration

**Location:** `appsettings.json`

```json
{
  "ConnectionStrings": {
    "SqlServer": "Server=YOUR_SERVER;Database=SQLWATCH;Integrated Security=true;"
  }
}
```

**For SQL Authentication:**
```json
{
  "ConnectionStrings": {
    "SqlServer": "Server=YOUR_SERVER;Database=SQLWATCH;User Id=sa;Password=YOUR_PASSWORD;"
  }
}
```

**Security Best Practice:** Use encrypted connection strings
```json
{
  "ConnectionStrings": {
    "SqlServer": "enc:BASE64_ENCRYPTED_STRING"
  }
}
```

### Performance Configuration

```json
{
  "QueryTimeoutSeconds": 60,
  "MaxQueryRows": 10000,
  "MaxCacheSizeMB": 500
}
```

The dashboard refresh is not set here. It is the user setting **Auto-Refresh Interval** (Settings, or the
dashboard toolbar's Refresh dropdown), default 5 minutes. Live Sessions keeps its own interval, default
5 seconds. An appsettings `RefreshIntervalSeconds` key is only a startup fallback until the first dashboard
opens and applies the saved setting.

### Logging Configuration

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "SQLTriage": "Debug"
    }
  }
}
```

### Update Subsystem Configuration

The in-app auto-updater (and the script-update feature) is controlled by a single flag:

```json
{
  "Updates": {
    "Enabled": true
  }
}
```

- **`true` (default):** the app checks for, downloads, verifies, and applies signed updates.
- **`false`:** the entire update subsystem is inert — no network checks, no downloads, no apply.
  **Client and test builds should ship `false`** unless a signed release channel is in place.

Updates are only ever applied if their signature verifies against the embedded public key
(see *Software Update Integrity* in [SECURITY.md](SECURITY.md)). An unsigned or tampered update
is rejected with no override.

---

## Enabling Signed Updates (Code-Signing Certificate Drop-In)

Until a code-signing certificate is installed, the build ships a **placeholder** public key and
all update verification fails closed (so updates must stay disabled via `Updates:Enabled=false`).
The production certificate is a Certum **"Open Source Code Signing in the Cloud"** cert. Its
private key is HSM-resident and **cannot be exported — there is no `.pfx`**, and CI can never
sign. The certificate is identified by its **SHA-1 thumbprint** in `Cert:\CurrentUser\My`, and
signing requires **SimplySign Desktop running and logged in**. Full runbook:
`.handoff/CODESIGN_LAUNCH_CHECKLIST.md`.

To enable signed updates:

1. **Embed the public key** (one-time, and again only if the cert changes). Reads only the
   public half, so no SimplySign session is needed:
   ```powershell
   .\tools\extract-update-pubkey.ps1 -Thumbprint <sha1-thumbprint>
   ```
   This writes the real public key to `Resources\update-signing-public.pem`. The verifier
   auto-detects RSA or ECDSA, so any standard code-signing certificate works.

2. **Rebuild** so the key is embedded into the assembly (it is embedded at *compile* time —
   skipping this ships the old/placeholder key and every client rejects the update):
   ```powershell
   dotnet build SQLTriage.csproj -c Release
   ```

3. **Cut the release kit** (an operator step).
   The Community build is cut by meta `tools/release/New-ReleaseKit.ps1 -Flavour community`,
   run by the operator, and reaches users only through the form at https://www.sqldba.org/get-sqltriage/.
   A paid-profile kit is cut by meta `tools/release/New-ReleaseKit.ps1`
   and sent by meta `tools/release/Publish-ReleaseKit.ps1` or `tools/portal/Publish-PortalKit.ps1`.
   `publish-release.ps1` is retired for every profile (paid 2026-11-13, community 2026-12-02).
   **Gap: signed updates have no producer today.** The app accepts an update only with its detached `<zip>.sig`.
   No live tool writes that file since 2026-12-02: `publish-release.ps1` wrote it and is retired,
   and the kit route signs with Authenticode only. Until a producer exists, steps 1 to 4 do not give a working signed update.

4. **Enable updates** by shipping `config/appsettings.json` with `"Updates": { "Enabled": true }`.

The private key never leaves the signing machine; only the public key is embedded in the app.

---

## First-Time Setup

### 1. SQLWATCH (Optional)

SQLWATCH is optional. SQLTriage reads a SQLWATCH database if one is installed on the target SQL Server. SQLTriage does not install, deploy, or upgrade SQLWATCH or Darling PerformanceMonitor. To install SQLWATCH, use SQLWATCH's own installer from [sqlwatch.io](https://sqlwatch.io).

### 2. Configure Server Connections

> Before adding connections: create a least-privilege monitoring account on each SQL Server.
> See [Minimum-Privilege SQL Login](docs/min-privilege-sql-login.md) for the T-SQL setup script and permissions table.

1. Navigate to **Servers** page
2. Click **+ Add Connection**
3. Enter connection details:
   - **Name:** Display name
   - **Server Names:** Comma-separated list
   - **Authentication:** Windows or SQL
4. Click **Test Connection**
5. Click **Save**

### 3. Verify Installation

1. Navigate to **Instance Overview**
2. Select a server from dropdown
3. Verify dashboards load data
4. Check **Health** page for any issues

---

## Enterprise Deployment

### Group Policy Deployment

> **Note (2026-09-22):** the shipped installer is an Inno Setup executable, not an MSI. Native GPO
> Software Installation only assigns or publishes `.msi` packages, so the steps below do not work as
> written for an EXE installer. A GPO startup-script wrapper around the silent EXE install is possible
> but is a packaging decision nobody has made — treat this subsection as unverified until it has.

1. **Create** a GPO for software installation
2. **Add** the installer package (blocked as written — see the note above)
3. **Configure** installation options
4. **Link** GPO to target OUs
5. **Force** update: `gpupdate /force`

### SCCM/Intune Deployment

**SCCM:**
1. Import the installer from your paid-edition SQLTriage kit into SCCM
2. Create application deployment with the silent install command line (`/VERYSILENT /NORESTART`)
3. Configure detection method
4. Deploy to device collections

**Intune:**
1. Upload the installer from your paid-edition SQLTriage kit to Intune
2. Create Win32 app, with `/VERYSILENT /NORESTART` as the install command
3. Configure requirements and detection
4. Assign to groups

### Centralized Configuration

**Option 1: Shared Configuration File**
```cmd
mklink "C:\Program Files\SQLTriage\appsettings.json" "\\server\share\config\appsettings.json"
```

**Option 2: Environment Variables**
```cmd
setx SQLHEALTH_CONNECTIONSTRING "Server=PROD;Database=SQLWATCH;Integrated Security=true;"
```

---

## Security Hardening

### 1. Encrypt Connection Strings

There is no operator-invoked encryption command. Connection strings and other credentials are
encrypted automatically by `Data/CredentialProtector.cs` — there is nothing to run here.

### 2. File System Permissions

Restrict access to application folder:
```cmd
icacls "C:\Program Files\SQLTriage" /grant "Domain Users:(RX)" /T
icacls "C:\Program Files\SQLTriage\appsettings.json" /grant "Administrators:(F)"
```

### 3. Audit Logging

Enable comprehensive audit logging:
```json
{
  "AuditLogRetention": {
    "Enabled": true,
    "RetentionDays": 90
  }
}
```

### 4. Network Security

- Use encrypted connections: `Encrypt=true` in connection string
- Validate SSL certificates: `TrustServerCertificate=false`
- Use Windows Authentication when possible

---

## Troubleshooting

### Application Won't Start

**Check:**
1. .NET 8.0 Runtime installed
2. Windows Event Log for errors
3. `logs\app-*.log` for details

**Solution:**
```cmd
# Repair .NET installation
dotnet-runtime-8.0.24-win-x64.exe /repair
```

### Connection Failures

**Check:**
1. SQL Server accessible from client
2. Firewall allows port 1433
3. SQL Server Browser running (for named instances)
4. Connection string syntax

**Test Connection:**
```cmd
sqlcmd -S SERVER_NAME -E -Q "SELECT @@VERSION"
```

### Performance Issues

**Check:**
1. Query timeout settings
2. Network latency to SQL Server
3. SQLite cache size
4. Memory usage

**Optimize:**
```json
{
  "QueryTimeoutSeconds": 120,
  "MaxCacheSizeMB": 1024,
  "MaxQueryRows": 5000
}
```

### High Memory Usage

**Check:**
1. Cache size configuration
2. Number of concurrent queries
3. Result set sizes

**Solution:**
```json
{
  "MaxCacheSizeMB": 256,
  "CacheEvictionHours": 12,
  "MaxQueryRows": 5000
}
```

---

## Maintenance

### Log Rotation

Logs automatically rotate daily. Retention:
- **Application Logs:** 30 days (configurable)
- **Audit Logs:** 90 days (configurable)

**Manual Cleanup:**
```cmd
forfiles /p "C:\Program Files\SQLTriage\logs" /s /m *.log /d -30 /c "cmd /c del @path"
```

### Database Maintenance

**SQLite Cache:**
- Automatic VACUUM every 4 hours
- Integrity check every 6 runs
- Manual: Navigate to **Settings** → **Maintenance**

**SQLWATCH Database:**
- Built-in retention policies
- Default: 30 days for metrics
- Configure in SQLWATCH settings

### Updates

**Check for Updates:**
1. Navigate to **About** page
2. Click **Check for Updates**
3. Download and install if available

**Manual Update:**
1. Backup `appsettings.json` and `dashboard-config.json`
2. Stop application
3. Extract new version over existing
4. Restore configuration files
5. Start application

---

## Backup and Recovery

### Backup

**Configuration:**
```cmd
xcopy "C:\Program Files\SQLTriage\*.json" "\\backup\sqlhealth\config\" /Y
```

**Audit Logs:**
```cmd
xcopy "C:\Program Files\SQLTriage\audit-logs\*" "\\backup\sqlhealth\audit\" /S /Y
```

### Recovery

**Restore Configuration:**
```cmd
xcopy "\\backup\sqlhealth\config\*.json" "C:\Program Files\SQLTriage\" /Y
```

**Restore Audit Logs:**
```cmd
xcopy "\\backup\sqlhealth\audit\*" "C:\Program Files\SQLTriage\audit-logs\" /S /Y
```

---

## Uninstallation

### MSI Installer

**GUI:**
1. Control Panel → Programs and Features
2. Select "SQLTriage"
3. Click Uninstall

**Silent:**
```cmd
"%LOCALAPPDATA%\Programs\SQLTriage\unins000.exe" /VERYSILENT /NORESTART
REM The installer is per-user by default; a machine-wide install puts unins000.exe under %ProgramFiles%\SQLTriage instead.
```

### Standalone

1. Stop application
2. Delete installation folder
3. Remove shortcuts (if any)
4. Clean registry (optional)

**Clean Uninstall:**
```cmd
rd /s /q "C:\Program Files\SQLTriage"
rd /s /q "%APPDATA%\SQLTriage"
```

---

## Support

### Documentation
- [README](README.md) — project overview and quick start
- [Changelog](CHANGELOG.md) — version history
- [Contributing](CONTRIBUTING.md) — how to contribute

### Logs Location
- **Application:** `logs\app-YYYY-MM-DD.log`
- **Audit:** `audit-logs\audit-YYYY-MM-DD.jsonl`

### Getting Help
- GitHub Issues: https://github.com/SQLAdrian/SQLTriage/issues

---

## Appendix

### Firewall Rules

**Inbound (if hosting web interface):**
```cmd
netsh advfirewall firewall add rule name="SQLTriage" dir=in action=allow protocol=TCP localport=5150
```

**Outbound (SQL Server):**
```cmd
netsh advfirewall firewall add rule name="SQL Server" dir=out action=allow protocol=TCP remoteport=1433
```

### Registry Keys

**Installation Path:**
```
HKEY_LOCAL_MACHINE\SOFTWARE\SQLTriage
```

**User Settings:**
```
HKEY_CURRENT_USER\SOFTWARE\SQLTriage
```

### File Locations

| Item | Location |
|------|----------|
| Executable | `C:\Program Files\SQLTriage\SQLTriage.exe` |
| Configuration | `C:\Program Files\SQLTriage\appsettings.json` |
| Dashboard Config | `C:\Program Files\SQLTriage\dashboard-config.json` |
| Logs | `C:\Program Files\SQLTriage\logs\` |
| Audit Logs | `C:\Program Files\SQLTriage\audit-logs\` |
| User Settings | `C:\Program Files\SQLTriage\user-settings.json` |

---

**Document Version:** 1.0
**Last Updated:** 2026-09-22
**Applies To:** SQLTriage v0.99.1+

