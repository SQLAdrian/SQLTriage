# curate-public-tree.ps1
# ---------------------------------------------------------------------------
# Builds the CURATED public tree of one git ref: the tracked files of -Ref (git archive), minus
# every .handoff/.publicignore path, with README.public.md and .gitignore.public swapped in, and
# the process-comment strip (tools/publish/Strip-ProcessComments.ps1) applied. It decides
# nothing: scripts/verify-public-tree.ps1 is the gate that judges the tree this writes.
#
# THE ONE CURATION (I5, lane bundle-community-public-download A5, 2026-12-02): publish-public.ps1
# (steps 3 and 3a, -Ref HEAD), scripts/selftest-gating.ps1 (step 6, -Ref HEAD) and the dev CI
# public-tree step (.github/workflows/build.yml, -Ref the pushed SHA) all call this script, so the
# tree CI judges is the tree a publish pushes. Moved here from publish-public.ps1 unchanged except
# for -Ref and the tar path below.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\curate-public-tree.ps1 -Ref <sha-or-ref> -OutDir <new folder> [-LogPath <file>]
# Exit 0 = tree written to -OutDir. Exit 1 = it could not be built (the reason is printed).
# Rule files (.publicignore, .publicprivateref-deny) and the strip script are read from THIS
# repo's working tree, as verify-public-tree.ps1 reads its rule files.
# ---------------------------------------------------------------------------
param(
    [Parameter(Mandatory = $true)][string]$Ref,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$LogPath,
    [string]$PublicIgnore = ".handoff/.publicignore"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
function Write-Ok($msg)    { Write-Host "    OK $msg" -ForegroundColor Green }
function Write-Warn2($msg) { Write-Host "    WARN $msg" -ForegroundColor Yellow }
function Fail($msg)        { Write-Host "    ERROR $msg" -ForegroundColor Red; exit 1 }

$publicIgnorePath = Join-Path $repoRoot $PublicIgnore
if (-not (Test-Path $publicIgnorePath)) { Fail ".publicignore not found at $PublicIgnore - refusing to curate without a filter." }
$stripScript = Join-Path $repoRoot "tools\publish\Strip-ProcessComments.ps1"
if (-not (Test-Path $stripScript)) { Fail "tools\publish\Strip-ProcessComments.ps1 missing - refusing to curate without it." }
if (Test-Path $OutDir) { Fail "-OutDir $OutDir already exists - pass a new folder (this script never deletes a folder it did not make)." }
$curatedTree = $OutDir
New-Item -ItemType Directory -Path $curatedTree -Force | Out-Null
$curatedTree = (Resolve-Path $curatedTree).Path
if (-not $LogPath) { $LogPath = Join-Path (Split-Path $curatedTree -Parent) "strip-removed.log" }

# Copy ONLY git-tracked files via `git archive` -- defends against gitignored
# scratch (logs, memory/, tools/, .vs/, *.wpftmp.csproj, pallet_photo_*.png
# etc.) that robocopy would otherwise grab. .publicignore then further trims.
# Note: PS pipe corrupts binary tar bytes -> write to disk then extract.
# The Windows tar (bsdtar) by full path: a GNU tar earlier on PATH (Git for Windows' usr\bin) reads
# "C:\..." as a remote host and fails "Cannot connect to C: resolve failed" (measured 2026-12-02).
Write-Host "    Exporting git-tracked tree of $Ref via git archive..."
$archivePath = Join-Path (Split-Path $curatedTree -Parent) ("tracked-" + [guid]::NewGuid().ToString('N').Substring(0, 8) + ".tar")
$tarExe = Join-Path $env:SystemRoot "System32\tar.exe"
if (-not (Test-Path $tarExe)) { $tarExe = "tar" }
& git -C $repoRoot archive --format=tar -o $archivePath $Ref
if ($LASTEXITCODE -ne 0) { Fail "git archive $Ref failed (exit $LASTEXITCODE)" }
& $tarExe -x -f $archivePath -C $curatedTree
if ($LASTEXITCODE -ne 0) { Fail "tar extract failed (exit $LASTEXITCODE)" }
Remove-Item $archivePath -Force
$exportedCount = (Get-ChildItem $curatedTree -Recurse -File -Force).Count
Write-Ok "Exported $exportedCount tracked files"

# Apply .publicignore - read it, strip comments/blank lines, delete each path
$patterns = Get-Content $publicIgnorePath | Where-Object {
    $_ -and ($_ -notmatch '^\s*#') -and ($_ -match '\S')
} | ForEach-Object { $_.Trim() }

$deletedCount = 0
$skippedCount = 0
foreach ($pat in $patterns) {
    # Handle glob vs literal
    $fullPath = Join-Path $curatedTree $pat
    if ($pat -match '\*') {
        # Glob pattern - use Get-ChildItem ($matches is a PS automatic var; use $globHits)
        $globHits = @(Get-ChildItem -Path $curatedTree -Filter ($pat -split '/' | Select-Object -Last 1) -Recurse -Force -ErrorAction SilentlyContinue |
                     Where-Object { (Resolve-Path $_.FullName).Path.Replace($curatedTree, '').TrimStart('\','/') -like ($pat -replace '/', '\') })
        foreach ($m in $globHits) {
            Remove-Item -Path $m.FullName -Recurse -Force -ErrorAction SilentlyContinue
            $deletedCount++
        }
    } else {
        # Literal path or dir
        if (Test-Path $fullPath) {
            Remove-Item -Path $fullPath -Recurse -Force -ErrorAction SilentlyContinue
            $deletedCount++
        } else {
            $skippedCount++
        }
    }
}
Write-Ok "Applied $($patterns.Count) patterns: $deletedCount removed, $skippedCount not present"

# Special handling: swap README.public.md -> README.md (per .publicignore line 90)
$publicReadme = Join-Path $curatedTree "README.public.md"
$mainReadme = Join-Path $curatedTree "README.md"
if (Test-Path $publicReadme) {
    if (Test-Path $mainReadme) {
        Remove-Item $mainReadme -Force
    }
    Move-Item $publicReadme $mainReadme -Force
    Write-Ok "Swapped README.public.md -> README.md"
} else {
    Write-Warn2 "README.public.md not found in curated tree (falling back to existing README.md)"
}

# Same swap for .gitignore: the dev ignore file documents internal machinery
# (issuer tooling, freemium-era paths); the public repo gets the clean variant.
$publicGitignore = Join-Path $curatedTree ".gitignore.public"
$mainGitignore = Join-Path $curatedTree ".gitignore"
if (Test-Path $publicGitignore) {
    if (Test-Path $mainGitignore) { Remove-Item $mainGitignore -Force }
    Move-Item $publicGitignore $mainGitignore -Force
    Write-Ok "Swapped .gitignore.public -> .gitignore"
} else {
    Write-Warn2 ".gitignore.public not found in curated tree (the DEV .gitignore would ship; the language gate will judge it)"
}

# -- 3a. Process-comment strip (a tripwire; gate 5 of verify-public-tree.ps1 is the guarantee) --
& $stripScript -TreePath $curatedTree -DenyFile (Join-Path $repoRoot ".handoff\.publicprivateref-deny") -LogPath $LogPath
Write-Ok "Process-comment strip done (log: $LogPath)"
Write-Ok "Curated tree of $Ref at $curatedTree"

# The counts publish-public.ps1's summary prints (the last object this script writes).
[pscustomobject]@{ Patterns = $patterns.Count; Deleted = $deletedCount; Skipped = $skippedCount; Exported = $exportedCount }
exit 0
