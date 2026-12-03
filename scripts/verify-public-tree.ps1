# verify-public-tree.ps1
# ---------------------------------------------------------------------------
# FAILS-WHEN-VIOLATED gates over a curated public-publish tree (2026-06-12,
# publish-hardening session). Invoked by publish-public.ps1 before any push and
# by scripts/selftest-gating.ps1 (negative tests). Runnable by hand:
#   powershell -File scripts\verify-public-tree.ps1 -TreePath <curated-tree> -CorpusSqlJson Config\sql-checks-final.json -CorpusChecksDir <corpus checks folder>
#
# Eight gates (1, 2, 2b, 3, 4, 5, 6, 7; any violation => exit 1):
#   1. ALLOW-LIST: every file in the tree must match a glob in
#      .handoff/.publicallow. The .publicignore deny-list runs first (in
#      publish-public.ps1) as defense in depth, but THIS is the gate - new
#      files do not ship until someone consciously allows them.
#   2. SECRET/CANARY GREP: known secret patterns + the two leak canaries
#      (gated-page token, corpus DNA token). Tokens are assembled from parts
#      so this script (which itself ships in the public repo) never contains
#      the contiguous literals.
#   3. COMMERCIAL-LANGUAGE: premium/license/Stripe/unlock/upsell/activation/
#      BIP39/pricing etc. must not appear except where
#      .handoff/.publiclang-allow explicitly allows the (pattern, path) pair
#      with a reason. Keeps engagement/upsell language out of the public repo.
#   4. CLIENT-NAME GREP: real/former client org names, domains, and hostnames
#      must never appear. The deny patterns live in .handoff/.publicclient-deny
#      (never shipped, read from the DEV repo like the allow files) so this
#      script - which itself ships - never contains the literals it polices.
#      One allow: the "CycloneDX" SBOM tool name is stripped from a line
#      before matching, so a line naming both the tool and a client still
#      fails. No path-based allow-list - a real client name has no legitimate
#      reason to be in the public tree.
#   5. PRIVATE-REF GREP: pointers into the private strategy repo - its name,
#      its decision log, its handoff, buildcheck and lock folders - must never
#      appear. Deny patterns live in .handoff/.publicprivateref-deny (never
#      shipped, read from the DEV repo) for the same reason as gate 4: holding
#      the terms outside this script is what keeps the script, which ships,
#      from flagging itself. No path allow-list and no self-exemption - a
#      private-repo pointer has no legitimate reason to be in the public tree,
#      and an allow-list nobody can explain is the failure mode this gate set
#      exists to avoid. Added 2026-09-05: a tree curated from dev main carried
#      nine such pointers in eight files, and not one of the four earlier gates
#      looks for them.
#   2b. STORAGE CREDENTIALS: storage SAS signatures (sig=) and storage account
#      keys (AccountKey=). Every match fails, except ONE pinned known exposure:
#      same canonical hash, same file, on or before its expiry date (UTC). A pin
#      that is expired, malformed, one-of-two, or matches nothing also fails.
#      Pins live in .handoff/.publicsecret-pins (never shipped); an ABSENT pin
#      file means zero exemptions, the strict case. This is a CHARACTER scan, so
#      it is a TRIPWIRE, not the guarantee: a signature split across a string
#      concatenation passes it. The guarantee for compiled app code is the
#      structural census CompiledCredentialLiteralCensusTests.
#   6. CORPUS-SQL CENSUS: no file shares a 120-character normalised window with a
#      corpus check query, except a (file, check) pair listed with a reason in
#      .handoff/.publiccorpussql-baseline. Missing corpus input FAILS; it never skips.
#      Also a character scan: a tripwire over text, not a proof of absence.
#   7. DIRECT-DOWNLOAD: no GitHub release-asset download link and no installer
#      file name (invariant I1: the Community build comes only through the
#      sqldba.org form; lane bundle-community-public-download A6). A character
#      scan: a tripwire over text, not a proof of absence.
#
# The rule files all live in .handoff/ (never shipped) and are read from the
# DEV repo, not from the tree under test.
# ---------------------------------------------------------------------------
param(
    [Parameter(Mandatory = $true)][string]$TreePath,
    [string]$AllowFile,
    [string]$LangAllowFile,
    [string]$ClientDenyFile,
    [string]$PrivateRefDenyFile,
    [string]$SecretPinFile,
    [string]$CorpusSqlJson,
    [string]$CorpusChecksDir,
    [string]$CorpusSqlBaselineFile,
    # Test seam: the selftest passes a date to prove expiry without waiting for it.
    [datetime]$NowUtc = [datetime]::UtcNow
)

$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent
if (-not $AllowFile)     { $AllowFile     = Join-Path $repo ".handoff\.publicallow" }
if (-not $LangAllowFile) { $LangAllowFile = Join-Path $repo ".handoff\.publiclang-allow" }
if (-not $ClientDenyFile) { $ClientDenyFile = Join-Path $repo ".handoff\.publicclient-deny" }
if (-not $PrivateRefDenyFile) { $PrivateRefDenyFile = Join-Path $repo ".handoff\.publicprivateref-deny" }
# Unlike gates 4-5, an ABSENT pin file is not a failure: it means zero exemptions (the strict case).
if (-not $SecretPinFile)         { $SecretPinFile         = Join-Path $repo ".handoff\.publicsecret-pins" }
if (-not $CorpusSqlBaselineFile) { $CorpusSqlBaselineFile = Join-Path $repo ".handoff\.publiccorpussql-baseline" }

if (-not (Test-Path $TreePath))  { Write-Host "VERIFY-TREE FAIL: tree not found: $TreePath" -ForegroundColor Red; exit 1 }
if (-not (Test-Path $AllowFile)) { Write-Host "VERIFY-TREE FAIL: allow-list not found: $AllowFile - refusing to publish without it." -ForegroundColor Red; exit 1 }
if (-not (Test-Path $LangAllowFile)) { Write-Host "VERIFY-TREE FAIL: language allow-list not found: $LangAllowFile" -ForegroundColor Red; exit 1 }
if (-not (Test-Path $ClientDenyFile)) { Write-Host "VERIFY-TREE FAIL: client-name deny-list not found: $ClientDenyFile - refusing to publish without it." -ForegroundColor Red; exit 1 }
if (-not (Test-Path $PrivateRefDenyFile)) { Write-Host "VERIFY-TREE FAIL: private-ref deny-list not found: $PrivateRefDenyFile - refusing to publish without it." -ForegroundColor Red; exit 1 }
if (-not $CorpusSqlJson -or -not (Test-Path $CorpusSqlJson)) { Write-Host "VERIFY-TREE FAIL: -CorpusSqlJson missing or not found - gate 6 refuses to skip." -ForegroundColor Red; exit 1 }
if (-not $CorpusChecksDir -or -not (Test-Path $CorpusChecksDir)) { Write-Host "VERIFY-TREE FAIL: -CorpusChecksDir missing or not found - gate 6 refuses to skip." -ForegroundColor Red; exit 1 }

$treeFull = (Resolve-Path $TreePath).Path.TrimEnd('\')
$failures = @()

# Binary/asset extensions skipped by the grep gates (gate 1 covers ALL files).
$binaryExt = @('.png','.jpg','.jpeg','.gif','.ico','.bmp','.svg','.dll','.exe','.pdb',
               '.db','.dat','.zip','.7z','.tar','.gz','.br','.woff','.woff2','.ttf',
               '.eot','.otf','.pfx','.snk','.wasm','.mp4','.aesgcm')

function Get-RelPath([string]$Full) {
    return $Full.Substring($treeFull.Length).TrimStart('\','/') -replace '\\', '/'
}

function ConvertTo-GlobRegex([string]$Glob) {
    # Forward-slash globs; ** = any depth, * = within a segment, ? = one char.
    $escaped = [regex]::Escape($Glob)
    # '**/' matches ZERO or more directories (gitignore semantics), so
    # 'Data/**/*.cs' covers both Data/X.cs and Data/Sub/X.cs.
    $escaped = $escaped -replace '\\\*\\\*/', '<<ANYDIR>>'
    $escaped = $escaped -replace '\\\*\\\*', '<<ANY>>'
    $escaped = $escaped -replace '\\\*', '[^/]*'
    $escaped = $escaped -replace '\\\?', '[^/]'
    $escaped = $escaped -replace '<<ANYDIR>>', '(?:.*/)?'
    $escaped = $escaped -replace '<<ANY>>', '.*'
    return "^(?i)$escaped$"
}

function Read-RuleLines([string]$Path) {
    return Get-Content $Path | Where-Object { $_ -and ($_ -notmatch '^\s*#') -and ($_ -match '\S') } | ForEach-Object { $_.Trim() }
}

$allFiles = Get-ChildItem -Path $treeFull -Recurse -File -Force
$textFiles = $allFiles | Where-Object { $_.Length -lt 10MB -and $binaryExt -notcontains $_.Extension.ToLowerInvariant() }

# -- 1. ALLOW-LIST gate --------------------------------------------------------
$allowRegexes = @(Read-RuleLines $AllowFile | ForEach-Object { ConvertTo-GlobRegex $_ })
if ($allowRegexes.Count -eq 0) { Write-Host "VERIFY-TREE FAIL: allow-list is empty - nothing may publish." -ForegroundColor Red; exit 1 }

$strays = @()
foreach ($f in $allFiles) {
    $rel = Get-RelPath $f.FullName
    $ok = $false
    foreach ($rx in $allowRegexes) { if ($rel -match $rx) { $ok = $true; break } }
    if (-not $ok) { $strays += $rel }
}
if ($strays.Count -gt 0) {
    $failures += "ALLOW-LIST: $($strays.Count) file(s) not covered by .publicallow (add a conscious entry there, or exclude via .publicignore):"
    $strays | Sort-Object | ForEach-Object { $failures += "  stray: $_" }
}

# -- 2. SECRET / CANARY grep ----------------------------------------------------
# Canary tokens assembled from parts: this script ships in the public tree and
# must never trip the gate on itself. Contiguous literals live only in gated
# sources (page canary) and the private corpus repo (.PRIVATE-CANARY).
$gatedCanary  = "SQLT-GATED-DNA-" + "NEVERSHIP"
$corpusCanary = "SQLT-CORPUS" + "-DNA-"
$secretPatterns = @(
    'AKIA[0-9A-Z]{16}'                                   # AWS access key
    'ghp_[A-Za-z0-9]{30,}'                               # GitHub PAT
    'github_pat_[A-Za-z0-9_]{20,}'                       # GitHub fine-grained PAT
    '-----BEGIN (RSA|OPENSSH|EC|DSA|PGP) PRIVATE KEY-----'
    'xoxb-[A-Za-z0-9-]{20,}'                             # Slack bot
    ('DefaultEndpointsProtocol=https;' + 'AccountKey=')  # Azure storage (split: this file ships)
    'SharedAccessKey=[A-Za-z0-9+/=]{20,}'                # Azure SAS
    # The G5 audit's known personal-identifier leak moved to .handoff/.publicclient-deny on
    # 2026-09-20 (gate 4). This script SHIPS, so holding that literal here published the very
    # address it polices - the same reason gates 4 and 5 keep their terms outside this file.
    [regex]::Escape($gatedCanary)                        # gated-source canary
    [regex]::Escape($corpusCanary)                       # corpus-repo leak canary
)
foreach ($pat in $secretPatterns) {
    $found = $textFiles | Select-String -Pattern $pat -List -ErrorAction SilentlyContinue
    foreach ($m in $found) {
        $failures += "SECRET/CANARY: pattern '$pat' in $(Get-RelPath $m.Path):$($m.LineNumber)"
    }
}

# -- 2b. STORAGE CREDENTIALS (a character scan: a TRIPWIRE, not the guarantee) ------
# Gate 2 above keeps its -List loop. This gate is separate on purpose: -List reports
# only the first match per file, so a pinned signature would hide a second one.
# Canonical hash: SHA-256 over the UTF-8 bytes of the percent-DECODED sig value, lowercase hex.
# A copy exists in scripts/selftest-gating.ps1; selftest control (g1) goes red if it drifts from this one.
# The committed pin file's hash is not checked by the selftest: if it drifts, this gate fails on the real
# tree (a STALE pin plus a SECRET/SAS line for the literal it no longer exempts).
# SHA256.Create() rather than SHA256.HashData: this script also runs under
# Windows PowerShell 5.1 (.NET Framework), which has no HashData.
function Get-SigHash([string]$Raw) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes([System.Uri]::UnescapeDataString($Raw))
    $alg = [System.Security.Cryptography.SHA256]::Create()
    try { return (($alg.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join '') }
    finally { $alg.Dispose() }
}
# A date passed as text arrives with Kind=Local; judge expiry on the UTC calendar day.
$NowUtc = $NowUtc.ToUniversalTime()
$pins = @()
if (Test-Path $SecretPinFile) {
    foreach ($line in (Read-RuleLines $SecretPinFile)) {
        if ($line -notmatch '^sas-sig-sha256\s+(?<h>[0-9a-f]{64})\s+path=(?<p>\S+)\s+expires=(?<e>\d{4}-\d{2}-\d{2})\s+reason=(?<r>\S.*)$') {
            $failures += "SECRET-PIN: malformed pin line (fail closed): $($line.Substring(0, [Math]::Min(30, $line.Length)))..."
            continue
        }
        $exp = [datetime]::ParseExact($Matches['e'], 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
        $pins += [pscustomobject]@{ Hash = $Matches['h']; Path = $Matches['p']; Expires = $exp; Used = 0 }
    }
    if ($pins.Count -gt 1) { $failures += "SECRET-PIN: $($pins.Count) pins - at most ONE known exposure may be pinned" }
    foreach ($p in $pins) {
        if ($NowUtc.Date -gt $p.Expires) { $failures += "SECRET-PIN: pin for $($p.Path) EXPIRED $($p.Expires.ToString('yyyy-MM-dd')) - land the token move or re-pin in a dev commit" }
    }
}
# The pattern text is not itself SAS-shaped (a character class follows 'sig='), so this
# script, which ships, never matches its own gate.
# BEGIN SECRET PATTERNS
$sasPattern     = '(?i)(?<![A-Za-z0-9_])sig=(?<v>[A-Za-z0-9%+/=]{40,})'
$acctKeyPattern = 'AccountKey=(?<v>[A-Za-z0-9+/=]{40,})'
# END SECRET PATTERNS
foreach ($m in ($textFiles | Select-String -Pattern $sasPattern -AllMatches -ErrorAction SilentlyContinue)) {
    $rel = Get-RelPath $m.Path
    foreach ($mm in $m.Matches) {
        $v = $mm.Groups['v'].Value
        $h = Get-SigHash $v
        $pin = $pins | Where-Object { $_.Hash -eq $h -and $_.Path -eq $rel } | Select-Object -First 1
        if ($pin) { $pin.Used++ }
        else { $failures += "SECRET/SAS: storage SAS signature in ${rel}:$($m.LineNumber) (sig=$($v.Substring(0,4))****, sha256 $($h.Substring(0,12))...)" }
    }
}
foreach ($m in ($textFiles | Select-String -Pattern $acctKeyPattern -AllMatches -ErrorAction SilentlyContinue)) {
    $failures += "SECRET/KEY: storage account key in $(Get-RelPath $m.Path):$($m.LineNumber) (AccountKey=$($m.Matches[0].Groups['v'].Value.Substring(0,4))****)"
}
foreach ($p in $pins) {
    if ($p.Used -eq 0) { $failures += "SECRET-PIN: STALE pin for $($p.Path) matched nothing - the literal is gone: delete the pin" }
}
$pinNotes = @($pins | Where-Object { $_.Used -gt 0 } | ForEach-Object { "NOTE: 1 pinned known exposure ($($_.Path), expires $($_.Expires.ToString('yyyy-MM-dd')))" })

# -- 3. COMMERCIAL-LANGUAGE gate -------------------------------------------------
# Locked term set (Adrian 2026-06-12, option C) plus the extras from the
# clean-repo checklist held in the private strategy repo. Neither that repo nor
# its files are named here - gate 5 polices those names, this script ships, and
# a checker that trips itself is no checker. Allow entries in .publiclang-allow:
# "<pattern-name> :: <glob> :: <reason>".
$langPatterns = @(
    @{ Name = 'premium';    Regex = 'premium';                        CaseSensitive = $false }
    @{ Name = 'license';    Regex = 'licen[cs]'  + 'e';               CaseSensitive = $false }
    @{ Name = 'stripe';     Regex = '\bStripe\b|sk_live_|pk_live_';   CaseSensitive = $true }
    @{ Name = 'unlock';     Regex = 'unlock';                         CaseSensitive = $false }
    @{ Name = 'upsell';     Regex = 'upsell';                         CaseSensitive = $false }
    @{ Name = 'activation'; Regex = 'activation';                     CaseSensitive = $false }
    @{ Name = 'bip39';      Regex = 'bip39|\bwordlist\b';             CaseSensitive = $false }
    @{ Name = 'issuer';     Regex = 'license-issuer|licence-issuer';  CaseSensitive = $false }
    @{ Name = 'currency';   Regex = 'NZ\$';                           CaseSensitive = $true }
    @{ Name = 'pricing';    Regex = 'pricing';                        CaseSensitive = $false }
    @{ Name = 'consmodel';  Regex = 'consolidation[ -]model';         CaseSensitive = $false }
)

$langAllow = @()
foreach ($line in (Read-RuleLines $LangAllowFile)) {
    $parts = $line -split '\s*::\s*'
    if ($parts.Count -lt 3) {
        $failures += "LANGUAGE: malformed .publiclang-allow line (need 'pattern :: glob :: reason'): $line"
        continue
    }
    $langAllow += @{ Name = $parts[0]; Regex = ConvertTo-GlobRegex $parts[1] }
}

foreach ($p in $langPatterns) {
    $hits = if ($p.CaseSensitive) {
        $textFiles | Select-String -Pattern $p.Regex -CaseSensitive -ErrorAction SilentlyContinue
    } else {
        $textFiles | Select-String -Pattern $p.Regex -ErrorAction SilentlyContinue
    }
    foreach ($m in $hits) {
        $rel = Get-RelPath $m.Path
        $allowed = $false
        foreach ($a in $langAllow) {
            if ($a.Name -eq $p.Name -and $rel -match $a.Regex) { $allowed = $true; break }
        }
        if (-not $allowed) {
            $snippet = $m.Line.Trim()
            if ($snippet.Length -gt 100) { $snippet = $snippet.Substring(0, 100) + "..." }
            $failures += "LANGUAGE [$($p.Name)]: ${rel}:$($m.LineNumber) - $snippet"
        }
    }
}

# -- 4. CLIENT-NAME gate ----------------------------------------------------------
# Deny patterns come from .handoff/.publicclient-deny (never shipped) so this
# script - which ships - never contains a client literal. The "CycloneDX" SBOM
# tool name is stripped BEFORE matching (match-level, not line-level), so a line
# naming both the tool and a real client still fails on the client name.
# Each rule is wrapped in its own non-capturing group before the join, and read
# through Read-RuleLines so trailing whitespace and blank lines cannot change a
# pattern's meaning. Without both, one malformed line silently rewrites the whole
# gate: a trailing space narrows the term, and a leading inline option such as
# (?-i) leaks into every alternative after it and turns the gate green.
$clientNamePattern = (Read-RuleLines $ClientDenyFile | ForEach-Object { '(?:' + $_ + ')' }) -join '|'
if (-not $clientNamePattern) { Write-Host "VERIFY-TREE FAIL: client-name deny-list is empty: $ClientDenyFile" -ForegroundColor Red; exit 1 }
$clientNameHits = $textFiles | Select-String -Pattern $clientNamePattern -ErrorAction SilentlyContinue
foreach ($m in $clientNameHits) {
    $stripped = $m.Line -replace '(?i)cyclonedx', ''
    if ($stripped -notmatch $clientNamePattern) { continue }   # only the SBOM tool name matched
    $rel = Get-RelPath $m.Path
    $snippet = $m.Line.Trim()
    if ($snippet.Length -gt 100) { $snippet = $snippet.Substring(0, 100) + "..." }
    $failures += "CLIENT-NAME: ${rel}:$($m.LineNumber) - $snippet"
}

# -- 5. PRIVATE-REF gate ----------------------------------------------------------
# Deny patterns come from .handoff/.publicprivateref-deny (never shipped) so this
# script - which ships - never contains a pointer to the private strategy repo and
# so never flags itself. No allow-list and no self-exemption: nothing in the public
# tree has a legitimate reason to name the private repo, its decision log, or its
# handoff, buildcheck and lock folders. Every pattern in the deny file carries its
# own reason, including why the lock-folder one needs a letter boundary - name that
# folder here and the checker flags itself, which is the point of gate 4's design
# and the reason this one copies it.
$privateRefPattern = (Read-RuleLines $PrivateRefDenyFile | ForEach-Object { '(?:' + $_ + ')' }) -join '|'
if (-not $privateRefPattern) { Write-Host "VERIFY-TREE FAIL: private-ref deny-list is empty: $PrivateRefDenyFile" -ForegroundColor Red; exit 1 }
$privateRefHits = $textFiles | Select-String -Pattern $privateRefPattern -ErrorAction SilentlyContinue
foreach ($m in $privateRefHits) {
    $rel = Get-RelPath $m.Path
    $snippet = $m.Line.Trim()
    if ($snippet.Length -gt 100) { $snippet = $snippet.Substring(0, 100) + "..." }
    $failures += "PRIVATE-REF: ${rel}:$($m.LineNumber) - $snippet"
}

# -- 7. DIRECT-DOWNLOAD gate (a character scan: a TRIPWIRE, not a proof of absence) --------
# INVARIANT I1 (lane bundle-community-public-download A6, twin 3, 2026-12-02): the only way to the
# Community build is the sqldba.org form, so nothing in the public tree links a GitHub release
# asset download (a releases-slash-download or releases-slash-latest-slash-download URL) or names
# the installer file (Setup, dot, exe). The patterns are assembled from parts, so this script,
# which ships, never matches itself. A link built at run time or split across lines is not seen.
$directDownloadPattern = '(?i)releases/(?:latest/)?' + 'download/|\bsetup' + '\.exe\b'
$directDownloadHits = $textFiles | Select-String -Pattern $directDownloadPattern -ErrorAction SilentlyContinue
foreach ($m in $directDownloadHits) {
    $rel = Get-RelPath $m.Path
    $snippet = $m.Line.Trim()
    if ($snippet.Length -gt 100) { $snippet = $snippet.Substring(0, 100) + "..." }
    $failures += "DIRECT-DOWNLOAD: ${rel}:$($m.LineNumber) - $snippet"
}

# -- 6. CORPUS-SQL CENSUS (a character scan: a TRIPWIRE, not a proof of absence) -----------
# Windows of $WindowLen chars over whitespace-normalised text, BOTH sides anchored at a word
# start (position 0 or just after a space). A shared run of at least $WindowLen + one word is
# therefore always found; shorter runs are out of scope by design. Boilerplate shared by 5+
# checks and vendored third-party SQL (scripts/sp_*.sql, Deploy/**) are excluded.
# NOTE the variable names: PowerShell names are case-INSENSITIVE, so no local may be called
# $windowlen, $w or $W here (a $w beside [int]$W reassigned the int in the prototype).
$WindowLen = 120
function ConvertTo-NormSql([string]$s) { ($s -replace '\\r|\\n|\\t', ' ' -replace '\\"', '"' -replace '\s+', ' ').Trim() }
function Get-Anchors([string]$t) { $i = 0; while ($i -ge 0 -and $i -le $t.Length - $WindowLen) { $i; $n = $t.IndexOf(' ', $i); if ($n -lt 0) { break }; $i = $n + 1 } }
$sqlSrc = @{}
function Add-SqlSrc([string]$id, [string]$sql) { $k = $id; $n = 2; while ($sqlSrc.ContainsKey($k)) { $k = "$id~$n"; $n++ }; $sqlSrc[$k] = $sql }   # duplicate Ids carry different SQL (8 of 11 at ab5db15a): keep every body
foreach ($c in (Get-Content $CorpusSqlJson -Raw | ConvertFrom-Json)) { if ($c.SqlQuery) { Add-SqlSrc "$($c.Id)" (ConvertTo-NormSql $c.SqlQuery) } }
foreach ($f in Get-ChildItem $CorpusChecksDir -Filter *.md) {
    $mq = [regex]::Match([IO.File]::ReadAllText($f.FullName), '(?ms)^## Query\s*\n(.*?)(?=^## |\z)')
    if ($mq.Success) { Add-SqlSrc $f.BaseName (ConvertTo-NormSql ($mq.Groups[1].Value -replace '```(sql)?', '')) }
}
# Print the corpus revision beside the verdict, so a stale corpus checkout is visible in every run.
# Under 5.1 with $ErrorActionPreference = 'Stop', git's stderr becomes a terminating NativeCommandError
# despite 2>$null, so gate 6 would crash outside a git work tree. Lower the preference for this one call.
$eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'; $corpusHead = & git -C $CorpusChecksDir rev-parse --short HEAD 2>$null; $ErrorActionPreference = $eap; if (-not $corpusHead) { $corpusHead = '(not a git checkout)' }; Write-Host "gate 6: corpus $CorpusChecksDir at $corpusHead ($($sqlSrc.Count) queries)"
$owners = New-Object 'System.Collections.Generic.Dictionary[string,System.Collections.Generic.HashSet[string]]'
foreach ($k in $sqlSrc.Keys) {
    $q = $sqlSrc[$k]
    foreach ($i in (Get-Anchors $q)) {
        $win = $q.Substring($i, $WindowLen); $set = $null
        if (-not $owners.TryGetValue($win, [ref]$set)) { $set = New-Object 'System.Collections.Generic.HashSet[string]'; $owners[$win] = $set }
        [void]$set.Add($k)
    }
}
$baseline = @{}
if (Test-Path $CorpusSqlBaselineFile) {
    foreach ($line in (Read-RuleLines $CorpusSqlBaselineFile)) {
        $parts = $line -split '\s*::\s*'
        if ($parts.Count -lt 3) { $failures += "CORPUS-SQL: malformed baseline line (need 'path :: check-id :: reason'): $line"; continue }
        $baseline["$($parts[0])|$($parts[1])"] = 0
    }
}
foreach ($f in $textFiles) {
    $rel = Get-RelPath $f.FullName
    if ($rel -match '^(scripts/sp_[^/]*\.sql|Deploy/)') { continue }
    $t = ConvertTo-NormSql ([IO.File]::ReadAllText($f.FullName))
    if ($t.Length -lt $WindowLen) { continue }
    $seen = @{}
    foreach ($i in (Get-Anchors $t)) {
        $set = $null
        if ($owners.TryGetValue($t.Substring($i, $WindowLen), [ref]$set) -and $set.Count -lt 5) {
            foreach ($id in $set) {
                $key = "$rel|$id"
                if ($seen.ContainsKey($key)) { continue }; $seen[$key] = $true
                if ($baseline.ContainsKey($key)) { $baseline[$key]++ } else { $failures += "CORPUS-SQL: $rel shares a $WindowLen-char window with check $id" }
            }
        }
    }
}
foreach ($k in $baseline.Keys) { if ($baseline[$k] -eq 0) { $failures += "CORPUS-SQL: STALE baseline row $($k -replace '\|', ' :: ') matched nothing - delete it" } }

# -- verdict ---------------------------------------------------------------------
if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "=== PUBLIC-TREE VERIFICATION FAILED ($($failures.Count) line(s)) ===" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}
$pinNotes | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
Write-Host "verify-public-tree: OK - $($allFiles.Count) files allow-listed; no secrets/canaries; no commercial language; no client names; no private-repo pointers; no storage credentials (pins used: $(@($pins | Where-Object Used).Count)); no corpus-SQL windows outside the baseline; no direct-download links" -ForegroundColor Green
exit 0
