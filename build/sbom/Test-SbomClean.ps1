# THE ONE SBOM CHECKER (lane sbom-in-release-kit, 2026-10-19).
#
# INVARIANT I2: the SBOM a client kit ships names no build-box path and no user or machine name.
# INVARIANT I1 (its share): the file is CycloneDX 1.6 JSON of the shipped build, or the publish fails.
#
# Called by the GenerateReleaseSbom target in SQLTriage.csproj on every Release publish, and exercised by
# SQLTriage.Tests.SbomCleanCheckerTests (planted leak -> exit 1, clean file -> exit 0). There is no second
# copy of these rules anywhere: change them here and the test sees the change.
#
# Rules, applied to every DECODED string value (and key) in the JSON (so a JSON-escaped "C:\\x" is seen as C:\x)
# and again after percent-decoding ([System.Uri]::UnescapeDataString, so "C%3A%5Cx" is also seen as C:\x):
#   drive    a drive-letter absolute path: C:\ after any character, or C:/ not preceded by a letter or digit
#            (the forward-slash form after a letter stays exempt so the "s:/" inside "https://" and "pkg:" never match)
#   unc      a UNC path in any spelling: \\host\share, \\host, //host/share (not after : or /), or \\?\UNC\host\share
#   unixhome /Users/, /home/ or /tmp/ outside an http(s) URL token
#   user     the current Windows user name, as a whole word, case-insensitive
#   machine  the current machine name, as a whole word, case-insensitive
#   fileuri  a file: URI (fileuri is checked last, so a file: URI that also holds a drive, UNC or home path keeps that failure kind)
# Cold-gate rulings (lane sbom-checker-remaining-cold-gate-shapes, 2026-10-21):
#   09-user-glued-inside: ruled out; the user and machine names are refused as whole words; glued inside a longer word the value is not a path, and refusing substrings would refuse ordinary words that contain a short name. Every PATH shape that carries the name is caught by the path rules.
#   10-drive-after-letter: refused as [drive] when a drive letter and colon are followed by a backslash after any character (PathC:\build\...); the forward-slash form after a letter stays exempt (that is how https:/ and pkg: read).
#   11-tmp-unix: refused as [unixhome] by widening the Unix path check to /Users/, /home/ or /tmp/.
#   12-https-exempt-home: narrowed the http(s) URL exemption from the whole value to each URL token (ending at whitespace or ( ) < > , ;) so /Users/, /home/ or /tmp/ inside a URL token stays exempt while one after the token is refused as [unixhome].
#   file://host/share (antigravity/lanes/sbom-checker-misses-three-path-shapes/EVALUATION.md:22): refused as [fileuri]. fileuri is checked last, so a file: URI that also holds a drive, UNC or home path keeps that failure kind.
# Structure: bomFormat = CycloneDX, specVersion = 1.6, at least one component, metadata.component.name =
# SQLTriage, metadata.component.version = -ExpectVersion when given (never the tool default 0.0.0), no component
# named in $forbiddenComponents (build-only or other-platform packages that do not ship on win-x64), and every -RequireComponent present.
#
# Run with -File, never -EncodedCommand (Bitdefender blocks encoded commands on the build box).
param(
    [Parameter(Mandatory = $true)][string]$Path,
    [string]$ExpectVersion = '',
    [string]$RequireComponent = ''
)

$ErrorActionPreference = 'Stop'

# Microsoft.AspNetCore.App.Internal.Assets is a build-time copy source (SQLTriage.csproj, PrivateAssets=all
# ExcludeAssets=all). It does not ship, so an SBOM that lists it is not the SBOM of the shipped build:
# that means the generator stopped honouring -ef (the explicit exclude in GenerateReleaseSbom).
# DartSassBuilder (pulled in by Radzen.Blazor) is build-only (build/ and tool/ folders, no lib/) and does not ship.
# SkiaSharp.NativeAssets.macOS (pulled in by SkiaSharp) holds macOS native assets that do not ship on win-x64.
$forbiddenComponents = @('Microsoft.AspNetCore.App.Internal.Assets', 'DartSassBuilder', 'SkiaSharp.NativeAssets.macOS')

$failures = New-Object System.Collections.Generic.List[string]
function Add-Failure([string]$rule, [string]$where, [string]$detail) {
    $script:failures.Add("[$rule] at $where : $detail")
}

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    Write-Output "SBOM CHECK FAILED: file not found: $Path"
    exit 1
}

try {
    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    $bom = ConvertFrom-Json -InputObject $raw
} catch {
    Write-Output "SBOM CHECK FAILED: [json] the file does not parse as JSON: $($_.Exception.Message)"
    exit 1
}
if ($null -eq $bom -or $bom -isnot [System.Management.Automation.PSCustomObject]) {
    Write-Output 'SBOM CHECK FAILED: [json] the top level is not a JSON object'
    exit 1
}

# -- structure --
if ($bom.bomFormat -ne 'CycloneDX') { Add-Failure 'format' 'bomFormat' "expected CycloneDX, found '$($bom.bomFormat)'" }
if ($bom.specVersion -ne '1.6') { Add-Failure 'format' 'specVersion' "expected 1.6, found '$($bom.specVersion)'" }
$components = @($bom.components | Where-Object { $null -ne $_ })
if ($components.Count -lt 1) { Add-Failure 'format' 'components' 'no components listed' }
$meta = $bom.metadata
if ($null -eq $meta -or $null -eq $meta.component) {
    Add-Failure 'format' 'metadata.component' 'missing'
} else {
    if ($meta.component.name -ne 'SQLTriage') { Add-Failure 'format' 'metadata.component.name' "expected SQLTriage, found '$($meta.component.name)'" }
    $v = [string]$meta.component.version
    if ($v -eq '' -or $v -eq '0.0.0') { Add-Failure 'format' 'metadata.component.version' "no release version set ('$v')" }
    if ($ExpectVersion -ne '' -and $v -ne $ExpectVersion) { Add-Failure 'format' 'metadata.component.version' "expected '$ExpectVersion', found '$v'" }
}
$names = @($components | ForEach-Object { [string]$_.name })
foreach ($f in $forbiddenComponents) {
    if ($names -contains $f) { Add-Failure 'not-shipped' 'components' "lists $f, a build-time package that does not ship" }
}
foreach ($r in ($RequireComponent -split '[;,]' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })) {
    if (-not ($names -contains $r)) { Add-Failure 'missing' 'components' "does not list $r, which this profile ships" }
}

# -- leaks: walk every string value --
$rxDrive = [regex]'(?<![A-Za-z0-9])[A-Za-z]:[\\/]'
$rxDriveBackslash = [regex]'[A-Za-z]:\\'
$rxUnc = [regex]'(?i)(\\\\(\?\\UNC\\)?|(?<![:/])//)[A-Za-z0-9._$-]+'
$rxUnixHome = [regex]'(?i)/(Users|home|tmp)/'
$rxHttp = [regex]'(?i)https?://[^\s()<>,;]+'
$rxFileUri = [regex]'(?i)(?<![A-Za-z0-9])file:/'
$wordRules = @()
foreach ($pair in @(@('user', $env:USERNAME), @('machine', $env:COMPUTERNAME))) {
    $n = [string]$pair[1]
    if ($n.Length -ge 2) {
        $wordRules += , @($pair[0], [regex]('(?i)(?<![A-Za-z0-9])' + [regex]::Escape($n) + '(?![A-Za-z0-9])'))
    }
}

function Test-Value([string]$s, [string]$where) {
    $candidates = @($s, [System.Uri]::UnescapeDataString($s))
    foreach ($c in $candidates) {
        if ($rxDrive.IsMatch($c)) { Add-Failure 'drive' $where $s; return }
        if ($rxDriveBackslash.IsMatch($c)) { Add-Failure 'drive' $where $s; return }
        if ($rxUnc.IsMatch($c)) { Add-Failure 'unc' $where $s; return }
        if ($rxUnixHome.IsMatch($rxHttp.Replace($c, ''))) { Add-Failure 'unixhome' $where $s; return }
        foreach ($w in $wordRules) {
            if ($w[1].IsMatch($c)) { Add-Failure $w[0] $where '(value withheld: it names this box)'; return }
        }
    }
    foreach ($c in $candidates) { if ($rxFileUri.IsMatch($c)) { Add-Failure 'fileuri' $where $s; return } }
}

function Walk($node, [string]$where) {
    if ($null -eq $node) { return }
    if ($node -is [string]) { Test-Value $node $where; return }
    if ($node -is [System.Management.Automation.PSCustomObject]) {
        foreach ($p in $node.PSObject.Properties) {
            Test-Value $p.Name "$where.(key)"
            Walk $p.Value "$where.$($p.Name)"
        }
        return
    }
    if ($node -is [System.Collections.IEnumerable]) {
        $i = 0
        foreach ($item in $node) { Walk $item "$where[$i]"; $i++ }
    }
}
Walk $bom '$'

if ($failures.Count -gt 0) {
    Write-Output "SBOM CHECK FAILED: $($failures.Count) problem(s) in $Path"
    foreach ($f in ($failures | Select-Object -First 20)) { Write-Output "  $f" }
    exit 1
}
Write-Output "SBOM CHECK PASSED: $Path (CycloneDX $($bom.specVersion), $($components.Count) components, version $($meta.component.version))"
exit 0
