# Publish the current build to Gitee (release + attachments) and try GitCode (GitLab-style uploads).
# ASCII-only on purpose (Windows PowerShell 5.1 mis-parses UTF-8 without BOM).
# Tokens are read from the user's secrets file at run time; they are never printed in full.
param(
    [string]$Secrets = 'H:\Users\Administrator\Documents\12121212121 (2).txt',
    [string]$Tag     = 'v1.0.12',
    [string]$GiteeRepo   = 'ngm1145145-cyber/watching',
    [string]$GitcodeRepo = 'ngm1145145/watching'
)

$ErrorActionPreference = 'Stop'
$root = 'H:\ds-harness\watching'
Add-Type -AssemblyName System.Net.Http

$all = Get-Content -LiteralPath $Secrets -Raw -Encoding UTF8

function Get-Token([string]$label, [string]$pattern) {
    $m = [regex]::Match($all, $label + '[^\r\n]*?' + $pattern)
    if ($m.Success) { return [regex]::Match($m.Value, $pattern).Value }
    $m2 = [regex]::Match($all, $pattern)
    if ($m2.Success) { return $m2.Value }
    return $null
}

$giteeTok   = Get-Token 'gitee'   '[0-9a-f]{32}'
$gitcodeTok = Get-Token 'gitcode' '[A-Za-z0-9]{16,}'
if ($giteeTok)   { Write-Host ('gitee token: '   + $giteeTok.Substring(0,4)   + '...') }
if ($gitcodeTok) { Write-Host ('gitcode token: ' + $gitcodeTok.Substring(0,4) + '...') }

$title = (Get-Content -LiteralPath (Join-Path $root '.release-title.txt') -Raw -Encoding UTF8).Trim()
$notes = (Get-Content -LiteralPath (Join-Path $root '.release-notes.md') -Raw -Encoding UTF8)
$ver   = $Tag -replace '^v', ''
$assets = @(
    (Join-Path $root 'dist\Watching-win-x64-selfcontained.zip'),
    (Join-Path $root 'dist\Watching-win-x64-framework.zip'),
    (Join-Path $root ('dist\apk\WatchingMobile-' + $ver + '.apk'))
)

function Upload-Multipart([string]$url, [string]$path, [string]$fieldName) {
    $name = [IO.Path]::GetFileName($path)
    $client = New-Object System.Net.Http.HttpClient
    $client.Timeout = [TimeSpan]::FromMinutes(90)
    $content = New-Object System.Net.Http.MultipartFormDataContent
    $fs = [IO.File]::OpenRead($path)
    $sc = New-Object System.Net.Http.StreamContent($fs)
    $sc.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse('application/octet-stream')
    $content.Add($sc, $fieldName, $name)
    try {
        $resp = $client.PostAsync($url, $content).Result
        $body = $resp.Content.ReadAsStringAsync().Result
        return @{ ok = $resp.IsSuccessStatusCode; code = [int]$resp.StatusCode; body = $body }
    } finally {
        try { $fs.Dispose() } catch { }
        try { $client.Dispose() } catch { }
    }
}

# ---------------- Gitee ----------------
if ($giteeTok) {
    Write-Host ''
    Write-Host '=== Gitee ==='
    $api = 'https://gitee.com/api/v5'
    try {
        $me = Invoke-RestMethod -Uri "$api/user?access_token=$giteeTok" -TimeoutSec 60
        Write-Host ('user: ' + $me.login)
    } catch {
        Write-Host ('gitee auth failed: ' + $_.Exception.Message)
    }

    # 用「列出所有发行版再按 tag 找」而不是 /releases/tags/{tag}：
    # 后者在 Gitee 上不存在时会返回一个没有 id 的对象，导致后面拼出
    # /releases//attach_files → HTTP 405。这里只认真正带 id 的那条。
    $rel = $null
    try {
        $list = @(Invoke-RestMethod -Uri "$api/repos/$GiteeRepo/releases?access_token=$giteeTok&page=1&per_page=50" -TimeoutSec 60)
        Write-Host ('existing releases: ' + $list.Count)
        foreach ($r in $list) { if ($r.id -and $r.tag_name -eq $Tag) { $rel = $r; break } }
    } catch {
        Write-Host ('list releases failed: ' + $_.Exception.Message)
    }

    if ($rel) {
        Write-Host ('release exists: id=' + $rel.id + ' tag=' + $rel.tag_name)
    } else {
        $form = @{
            access_token = $giteeTok
            tag_name     = $Tag
            name         = $title
            body         = $notes
            target_commitish = 'main'
        }
        try {
            $rel = Invoke-RestMethod -Method Post -Uri "$api/repos/$GiteeRepo/releases" -Body $form -TimeoutSec 120
            Write-Host ('release created: id=' + $rel.id)
        } catch {
            Write-Host ('create release failed: ' + $_.Exception.Message)
        }
    }

    if ($rel) {
        foreach ($a in $assets) {
            if (-not (Test-Path -LiteralPath $a)) { Write-Host ('skip (missing): ' + $a); continue }
            $mb = [math]::Round((Get-Item -LiteralPath $a).Length / 1MB, 2)
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $r = Upload-Multipart ("$api/repos/$GiteeRepo/releases/$($rel.id)/attach_files?access_token=$giteeTok") $a 'file'
            if ($r.ok) {
                Write-Host ('uploaded: ' + [IO.Path]::GetFileName($a) + '  ' + $mb + ' MB in ' + [math]::Round($sw.Elapsed.TotalSeconds) + 's')
            } elseif ($r.code -eq 400 -and $r.body -match 'already|exists|已存在') {
                Write-Host ('already uploaded, skip: ' + [IO.Path]::GetFileName($a))
            } else {
                Write-Host ('UPLOAD FAILED: ' + [IO.Path]::GetFileName($a) + '  HTTP ' + $r.code + '  ' + $r.body.Substring(0, [Math]::Min(300, $r.body.Length)))
            }
        }
        try {
            $final = $null
            $list2 = @(Invoke-RestMethod -Uri "$api/repos/$GiteeRepo/releases?access_token=$giteeTok&page=1&per_page=50" -TimeoutSec 60)
            foreach ($r in $list2) { if ($r.id -and $r.tag_name -eq $Tag) { $final = $r; break } }
            if ($final) {
                Write-Host '--- gitee assets ---'
                foreach ($x in $final.assets) { Write-Host ('  ' + $x.name + '  ' + [math]::Round($x.size / 1MB, 2) + ' MB') }
                Write-Host ('release page: https://gitee.com/' + $GiteeRepo + '/releases/tag/' + $Tag)
            }
        } catch { }
    }
}

# ---------------- GitCode (GitLab-style API, best effort) ----------------
if ($gitcodeTok) {
    Write-Host ''
    Write-Host '=== GitCode (best effort) ==='
    $vcApi = 'https://api.gitcode.com/api/v5'
    $ok = $false
    try {
        $me = Invoke-RestMethod -Uri "$vcApi/user?access_token=$gitcodeTok" -TimeoutSec 60
        Write-Host ('user: ' + $me.login)
        $ok = $true
    } catch {
        Write-Host ('v5 user failed: ' + $_.Exception.Message)
    }

    if ($ok) {
        $rel = $null
        try { $rel = Invoke-RestMethod -Uri "$vcApi/repos/$GitcodeRepo/releases/tags/$Tag`?access_token=$gitcodeTok" -TimeoutSec 60 } catch { }
        if ($rel) {
            Write-Host ('release exists: id=' + $rel.id)
        } else {
            $form = @{ access_token = $gitcodeTok; tag_name = $Tag; name = $title; body = $notes; target_commitish = 'main' }
            try {
                $rel = Invoke-RestMethod -Method Post -Uri "$vcApi/repos/$GitcodeRepo/releases" -Body $form -TimeoutSec 120
                Write-Host ('release created: id=' + $rel.id)
            } catch {
                Write-Host ('create failed: ' + $_.Exception.Message)
            }
        }
        if ($rel) {
            foreach ($a in $assets) {
                if (-not (Test-Path -LiteralPath $a)) { continue }
                $mb = [math]::Round((Get-Item -LiteralPath $a).Length / 1MB, 2)
                $r = Upload-Multipart ("$vcApi/repos/$GitcodeRepo/releases/$($rel.id)/attach_files?access_token=$gitcodeTok") $a 'file'
                if ($r.ok) { Write-Host ('uploaded: ' + [IO.Path]::GetFileName($a) + '  ' + $mb + ' MB') }
                else { Write-Host ('UPLOAD FAILED: ' + [IO.Path]::GetFileName($a) + '  HTTP ' + $r.code + '  ' + $r.body.Substring(0, [Math]::Min(300, $r.body.Length))) }
            }
            Write-Host ('release page: https://gitcode.com/' + $GitcodeRepo + '/releases/' + $Tag)
        }
    }
}

Write-Host ''
Write-Host 'done'
