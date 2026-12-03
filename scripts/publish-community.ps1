# publish-community.ps1
# ---------------------------------------------------------------------------
# The ONE community ship command (lane bundle-community-public-download, 2026-12-02).
# The meta kit route (tools/workflows/release-run.sh, flavour community) calls this and nothing else to
# build a Community kit's payload. publish-public.ps1 step 4b keeps its own Debug publish: that step proves
# the PUBLIC source builds, this one makes what ships.
#
# INVARIANT: every community-profile restore is LOCKED against the committed packages.community.lock.json.
# The lock is made by SQLTriage.csproj itself (NuGetLockFilePath and RestoreLockedMode under
# SQLTriageProfile=community, guarded by CommunityLockFileCensusTests), so a caller cannot forget it. This
# script also passes both switches explicitly (a global property beats an environment variable of the same
# name, so a stray SQLTriageRegenerateLock=true in the environment cannot float it), and refuses when the
# publish rewrote either community lock file.
#
# The community verify gate (scripts/verify-community-build.ps1) runs inside the publish
# (buildprofile.targets, after Publish); a red gate fails the publish and this script.
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-community.ps1 -OutDir <dir>
# Exit 0 = published; any other exit = nothing usable was produced.
# ---------------------------------------------------------------------------
param(
    [Parameter(Mandatory = $true)][string]$OutDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'SQLTriage.csproj'
$locks = @(
    (Join-Path $root 'packages.community.lock.json'),
    (Join-Path $root 'Tests\SQLTriage.Tests\packages.community.lock.json')
)

function Get-LockHashes {
    $h = @{}
    foreach ($l in $locks) {
        if (-not (Test-Path -LiteralPath $l)) { throw "publish-community: the community lock $l is ABSENT. A community restore cannot be locked without it; refusing to publish." }
        $h[$l] = (Get-FileHash -LiteralPath $l -Algorithm SHA256).Hash
    }
    return $h
}

$before = Get-LockHashes
Write-Host "=== publish-community (Release, win-x64, self-contained, single-file, locked) -> $OutDir ===" -ForegroundColor Green

# EAP Continue around the native call: build targets write to stderr by design, and under EAP=Stop a
# redirected host turns the first stderr line into a terminating error (see publish-full-private.ps1).
$eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
try {
    & dotnet publish $proj `
        -c Release -r win-x64 --self-contained true `
        -p:SQLTriageProfile=community `
        -p:RestoreLockedMode=true `
        -p:SQLTriageRegenerateLock=false `
        -o $OutDir --nologo
    $rc = $LASTEXITCODE
} finally { $ErrorActionPreference = $eap }
if ($rc -ne 0) { throw "publish-community: dotnet publish failed (exit $rc). A NU1004 here means the csproj graph no longer matches packages.community.lock.json." }

$after = Get-LockHashes
foreach ($l in $locks) {
    if ($before[$l] -ne $after[$l]) { throw "publish-community: the publish REWROTE $l. The shipped graph is not the committed one; refusing." }
}
if (-not (Test-Path -LiteralPath (Join-Path $OutDir 'SQLTriage.exe'))) {
    throw "publish-community: the publish produced no SQLTriage.exe under $OutDir."
}
Write-Host "publish-community: OK - $OutDir (community locks unchanged)" -ForegroundColor Green
exit 0
