# Create/update the GitHub Release for the current version and upload the build artifacts.
# ASCII-only on purpose: Windows PowerShell 5.1 mis-parses UTF-8 without BOM (Chinese text in the
# script body broke the parser once already). Chinese release title/notes are read from separate
# UTF-8 files with -Encoding UTF8.
#
# The token is read from the user's secrets file at run time; it is never echoed and never written
# anywhere by this script.
param(
    [string]$Secrets = 'H:\Users\Administrator\Documents\12121212121 (2).txt',
    [string]$Repo    = 'ngm1145145-cyber/watching',
    [string]$Tag     = 'v1.0.11'
)

$ErrorActionPreference = 'Stop'
$root = 'H:\ds-harness\watching'

# Read as UTF-8 explicitly (PS 5.1 would otherwise mis-decode the Chinese labels and could clip
# the first character of the token) and match the token by its own prefix.
$all = Get-Content -LiteralPath $Secrets -Raw -Encoding UTF8
$tokens = @()
foreach ($pat in @('github_pat_[A-Za-z0-9_]{20,}', 'ghp_[A-Za-z0-9]{20,}', 'github_pat_[A-Za-z0-9_]+', 'ghp_[A-Za-z0-9]+')) {
    $m = [regex]::Match($all, $pat)
    if ($m.Success -and ($tokens -notcontains $m.Value)) { $tokens += $m.Value }
}
if ($tokens.Count -eq 0) { throw 'no github token found in secrets file' }
Write-Host ("found " + $tokens.Count + " github token(s) in the secrets file")

$h = @{
    Accept       = 'application/vnd.github+json'
    'User-Agent' = 'watching-release-uploader'
}

# Pick the first token that actually authenticates (fine-grained PATs often lack Contents:write,
# while a classic token with repo scope usually works).
$tok = $null
foreach ($t in $tokens) {
    $h.Authorization = "Bearer $t"
    try {
        $me = Invoke-RestMethod -Headers $h -Uri 'https://api.github.com/user' -TimeoutSec 60
        $tok = $t
        Write-Host ("signed in as: " + $me.login + "  (token " + $t.Substring(0, [Math]::Min(11, $t.Length)) + "...)")
        break
    } catch {
        Write-Host ("token " + $t.Substring(0, [Math]::Min(11, $t.Length)) + "... rejected: " + $_.Exception.Message)
    }
}
if (-not $tok) { throw 'no token could authenticate against the GitHub API' }
$h.Authorization = "Bearer $tok"

$rel = $null
try {
    $rel = Invoke-RestMethod -Headers $h -Uri "https://api.github.com/repos/$Repo/releases/tags/$Tag" -TimeoutSec 60
} catch { }

if ($rel) {
    Write-Host ("release exists: id=" + $rel.id + " name=" + $rel.name)
} else {
    # Force plain strings: Get-Content returns string objects that ConvertTo-Json can decorate
    # with PSPath/PSDrive note properties, which the GitHub API rejects.
    [string]$title = (Get-Content -LiteralPath (Join-Path $root '.release-title.txt') -Raw -Encoding UTF8).Trim()
    [string]$notes = (Get-Content -LiteralPath (Join-Path $root '.release-notes.md') -Raw -Encoding UTF8)

    $payload = @{
        tag_name   = [string]$Tag
        name       = $title
        body       = $notes
        draft      = $false
        prerelease = $false
    }
    $json = ConvertTo-Json -InputObject $payload -Depth 4
    $tmpJson = Join-Path $env:TEMP 'watching-release.json'
    [IO.File]::WriteAllText($tmpJson, $json, (New-Object Text.UTF8Encoding($false)))

    $rel = Invoke-RestMethod -Method Post -Headers $h `
        -ContentType 'application/json; charset=utf-8' `
        -Body ([IO.File]::ReadAllBytes($tmpJson)) `
        -Uri "https://api.github.com/repos/$Repo/releases" -TimeoutSec 180
    Write-Host ("release created: id=" + $rel.id)
}

$assets = @(
    @{ path = (Join-Path $root 'dist\Watching-win-x64-selfcontained.zip'); name = 'Watching-win-x64-selfcontained.zip' },
    @{ path = (Join-Path $root 'dist\Watching-win-x64-framework.zip');     name = 'Watching-win-x64-framework.zip' },
    @{ path = (Join-Path $root ('dist\apk\WatchingMobile-' + ($Tag -replace '^v', '') + '.apk')); name = ('WatchingMobile-' + ($Tag -replace '^v', '') + '.apk') }
)

foreach ($a in $assets) {
    if (-not (Test-Path -LiteralPath $a.path)) { Write-Host ("skip (missing): " + $a.name); continue }
    $mb = [math]::Round((Get-Item -LiteralPath $a.path).Length / 1MB, 2)

    $already = $false
    try {
        $cur = Invoke-RestMethod -Headers $h -Uri "https://api.github.com/repos/$Repo/releases/$($rel.id)/assets" -TimeoutSec 60
        if ($cur | Where-Object { $_.name -eq $a.name }) { $already = $true }
    } catch { }

    if ($already) { Write-Host ("already uploaded, skip: " + $a.name); continue }

    $url = "https://uploads.github.com/repos/$Repo/releases/$($rel.id)/assets?name=$($a.name)"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        $r = Invoke-RestMethod -Method Post -Headers $h -ContentType 'application/octet-stream' `
            -InFile $a.path -Uri $url -TimeoutSec 3600
        Write-Host ("uploaded: " + $a.name + "  " + $mb + " MB  in " + [math]::Round($sw.Elapsed.TotalSeconds) + "s  state=" + $r.state)
    } catch {
        Write-Host ("UPLOAD FAILED: " + $a.name + "  " + $mb + " MB  -> " + $_.Exception.Message)
    }
}

Write-Host '=== final assets ==='
$final = Invoke-RestMethod -Headers $h -Uri "https://api.github.com/repos/$Repo/releases/tags/$Tag" -TimeoutSec 60
$final.assets | ForEach-Object { Write-Host ("  " + $_.name + "  " + [math]::Round($_.size / 1MB, 2) + " MB  " + $_.state) }
Write-Host ("release page: " + $final.html_url)
