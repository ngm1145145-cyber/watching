<#
.SYNOPSIS
    用 Watching 的自签名证书给 exe 做 Authenticode 代码签名（仅 Windows）。

.DESCRIPTION
    签名后，装了信任的机器上文件属性 →「数字签名」会显示「已验证的发布者」；
    没装信任的机器显示「未知发布者」，但程序照常运行。

    默认签名对象：<仓库>\dist 下的 Watching*.exe（递归）。
    刻意不碰 dist 里的第三方 exe（ffmpeg.exe、.NET 运行时自带的 createdump.exe 等）——
    给它们重签会把厂商原来的签名覆盖掉。确实要签全部时显式加 -All。

    签名不需要管理员权限；给正在运行的 exe 签名会失败（文件被占用），脚本会跳过并最后汇总。

.PARAMETER Path
    要签的文件/目录/通配符。不传就签 dist 下的 Watching*.exe。
    显式给了 -Path 时，那个目录里的 .exe 全部处理（这是你自己点的名）。

.PARAMETER All
    默认只签 Watching*.exe；加 -All 连 dist 里的第三方 exe 一起签（会覆盖厂商签名，慎用）。

.PARAMETER PfxPath
    带私钥的 pfx 路径，默认按顺序找：
      %AppData%\Watching\certs\watching-codesign.pfx
      <仓库>\certs\watching-codesign.pfx
      <仓库>\dist\watching-codesign.pfx

.PARAMETER KeyFile
    存 pfx 密码的文件，默认 pfx 同目录的 key.txt。

.PARAMETER Password
    直接给 pfx 密码（不给就读 key.txt）。

.PARAMETER Verify
    只检查签名状态，不签名。任何文件不是 Valid 就返回 1。

.PARAMETER SkipSigned
    已经有 Authenticode 签名的文件跳过（重复执行时有用）。

.PARAMETER TimestampServer
    时间戳服务器（可选，默认不打时间戳）。
    自签名证书有效期到 9999-01-01，本地用不需要时间戳；要发到公网才建议加
    -TimestampServer http://timestamp.digicert.com

.PARAMETER HashAlgorithm
    摘要算法，默认 SHA256（别用 SHA1）。

.EXAMPLE
    # 签 dist 下的 Watching*.exe
    powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1

.EXAMPLE
    # 连 dist 里的第三方 exe 一起签（会覆盖 ffmpeg/微软的原有签名，慎用）
    powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -All

.EXAMPLE
    # 只签编译输出目录
    powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -Path src\Watching.Server\bin\Release

.EXAMPLE
    # 只检查（不签）
    powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1 -Verify
#>

[CmdletBinding()]
param(
    [string[]]$Path,
    [string]$PfxPath,
    [string]$KeyFile,
    [string]$Password,
    [switch]$Verify,
    [switch]$SkipSigned,
    [switch]$All,
    [string]$TimestampServer,
    [ValidateSet('SHA256', 'SHA384', 'SHA512')]
    [string]$HashAlgorithm = 'SHA256'
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $repoRoot) { $repoRoot = (Get-Location).Path }

function Write-Ok([string]$t)   { Write-Host "  [OK]   $t" -ForegroundColor Green }
function Write-Info([string]$t) { Write-Host "         $t" }
function Write-Warn2([string]$t){ Write-Host "  [注意] $t" -ForegroundColor Yellow }
function Write-Err2([string]$t) { Write-Host "  [错误] $t" -ForegroundColor Red }

# ---------------- 找 pfx / 密码 ----------------

function Resolve-PfxPath {
    if ($PfxPath) {
        if (-not (Test-Path -LiteralPath $PfxPath)) { throw "找不到 pfx：$PfxPath" }
        return (Resolve-Path -LiteralPath $PfxPath).Path
    }
    $candidates = @(
        (Join-Path $env:APPDATA 'Watching\certs\watching-codesign.pfx'),
        (Join-Path $repoRoot 'certs\watching-codesign.pfx'),
        (Join-Path $repoRoot 'dist\watching-codesign.pfx')
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) { return (Resolve-Path -LiteralPath $c).Path }
    }
    throw ("找不到 pfx。先用 tools\certs\make-codesign-cert.ps1 生成，或用 -PfxPath 指定。`n已找过：`n  " + ($candidates -join "`n  "))
}

function Resolve-Password([string]$pfx) {
    if ($Password) { return $Password }
    $keyPath = $KeyFile
    if (-not $keyPath) { $keyPath = Join-Path (Split-Path -Parent $pfx) 'key.txt' }
    if (Test-Path -LiteralPath $keyPath) {
        $pwd = (Get-Content -LiteralPath $keyPath -Raw).Trim()
        if ($pwd) { return $pwd }
    }
    throw "没有 pfx 密码：把密码写进 $keyPath，或者用 -Password 指定。"
}

# ---------------- 收集目标文件 ----------------

function Get-TargetFiles {
    $list = New-Object System.Collections.ArrayList

    if (-not $Path -or $Path.Count -eq 0) {
        $dist = Join-Path $repoRoot 'dist'
        if (-not (Test-Path -LiteralPath $dist)) {
            Write-Warn2 "没有默认目录 $dist（可能还没发布）。用 -Path 指定文件。"
            return @()
        }

        # 默认只签自己的 exe：dist 里混着 ffmpeg.exe 和 .NET 运行时的 createdump.exe，
        # 给它们重签会把厂商原来的签名覆盖掉。
        $filter = 'Watching*.exe'
        if ($All) { $filter = '*.exe' }

        foreach ($f in @(Get-ChildItem -LiteralPath $dist -Recurse -File -Filter $filter -ErrorAction SilentlyContinue)) {
            [void]$list.Add($f.FullName)
        }

        $files = @($list)
        if ($files.Count -eq 0 -and -not $All) {
            Write-Warn2 "dist 里没有 Watching*.exe。要连第三方 exe 一起签加 -All（会覆盖厂商签名）。"
        }
        return $files
    }

    foreach ($p in $Path) {
        if (Test-Path -LiteralPath $p -PathType Container) {
            foreach ($f in @(Get-ChildItem -LiteralPath $p -Recurse -File -Filter *.exe -ErrorAction SilentlyContinue)) {
                [void]$list.Add($f.FullName)
            }
        } elseif (Test-Path -LiteralPath $p -PathType Leaf) {
            [void]$list.Add((Resolve-Path -LiteralPath $p).Path)
        } else {
            # 通配符
            foreach ($f in @(Get-ChildItem -Path $p -File -ErrorAction SilentlyContinue)) {
                [void]$list.Add($f.FullName)
            }
        }
    }
    return @($list | Select-Object -Unique)
}

function Show-SignatureTable($rows) {
    $rows | Format-Table -AutoSize `
        @{ Label = '文件'; Expression = { Split-Path -Leaf $_.File } },
        @{ Label = '状态'; Expression = { $_.Status } },
        @{ Label = '签名者'; Expression = { $_.Signer } },
        @{ Label = '指纹'; Expression = { $_.Thumbprint } },
        @{ Label = '签名类型'; Expression = { $_.Type } } | Out-String -Width 200 | Write-Host
}

function Get-Rows([string[]]$files) {
    $rows = @()
    foreach ($f in $files) {
        $sig = Get-AuthenticodeSignature -FilePath $f
        $signer = ''
        $thumb = ''
        if ($sig.SignerCertificate) {
            $signer = $sig.SignerCertificate.Subject
            $thumb = $sig.SignerCertificate.Thumbprint
        }
        $rows += [pscustomobject]@{
            File       = $f
            Status     = [string]$sig.Status
            Signer     = $signer
            Thumbprint = $thumb
            Type       = [string]$sig.SignatureType
        }
    }
    return $rows
}

# ---------------- 主流程 ----------------

$files = Get-TargetFiles
if ($files.Count -eq 0) {
    Write-Warn2 '没有找到要处理的 exe。'
    exit 2
}

Write-Host ""
Write-Host "Watching 代码签名" -ForegroundColor Cyan
Write-Info ("目标文件：" + $files.Count + " 个")

if ($Verify) {
    Write-Host ""
    $rows = Get-Rows $files
    Show-SignatureTable $rows
    $bad = @($rows | Where-Object { $_.Status -ne 'Valid' })
    Write-Host ""
    if ($bad.Count -eq 0) {
        Write-Ok '全部签名有效（本机已信任这张证书）。'
        exit 0
    }
    Write-Warn2 ("$($bad.Count) 个文件不是 Valid。")
    Write-Info '常见原因：1) 还没签名 2) 本机没装信任（先跑 make-codesign-cert.ps1 -Install，管理员）'
    Write-Info '          3) 签名后文件被改过 4) 签名用的不是这台机器信任的那张证书'
    exit 1
}

try {
    $pfx = Resolve-PfxPath
    $pfxPwd = Resolve-Password $pfx

    Write-Info ("使用 pfx：" + $pfx)
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($pfx, $pfxPwd)

    if (-not $cert.HasPrivateKey) { throw 'pfx 里没有私钥，签不了名（是不是拿 .cer 当 pfx 用了？）' }

    $eku = ''
    foreach ($ext in $cert.Extensions) {
        if ($ext -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]) {
            $eku = (@($ext.EnhancedKeyUsages) | ForEach-Object { $_.Value }) -join ', '
        }
    }

    Write-Info ("证书主体：" + $cert.Subject)
    Write-Info ("指纹：" + $cert.Thumbprint)
    Write-Info ("有效期：" + $cert.NotBefore.ToString('yyyy-MM-dd') + " ~ " + $cert.NotAfter.ToString('yyyy-MM-dd'))
    Write-Info ("增强密钥用法：" + $eku)

    if ($eku -and ($eku -notlike '*1.3.6.1.5.5.7.3.3*')) {
        Write-Warn2 '这张证书没有「代码签名」用法，Windows 可能不认它的签名。'
    }
} catch {
    Write-Err2 $_.Exception.Message
    exit 1
}

$signed = 0
$skipped = 0
$failed = @()

Write-Host ""
foreach ($f in $files) {
    $name = Split-Path -Leaf $f
    try {
        if ($SkipSigned) {
            $before = Get-AuthenticodeSignature -FilePath $f
            if ($before.SignerCertificate) {
                $skipped++
                Write-Info ("跳过（已有签名）：" + $name)
                continue
            }
        }

        $splat = @{
            FilePath      = $f
            Certificate   = $cert
            HashAlgorithm = $HashAlgorithm
        }
        if ($TimestampServer) { $splat['TimestampServer'] = $TimestampServer }

        $sig = Set-AuthenticodeSignature @splat
        if ($sig.Status -eq 'Valid' -or $sig.Status -eq 'UnknownError') {
            # UnknownError = 签名成功但本机没装信任，属于正常（别的机器装了信任就 Valid）
            $signed++
            Write-Ok ("已签名：" + $name)
        } else {
            $failed += ("$name -> $($sig.Status)")
            Write-Err2 ("签名异常：" + $name + " -> " + $sig.Status + " " + $sig.StatusMessage)
        }
    } catch {
        $failed += ("$name -> " + $_.Exception.Message)
        Write-Err2 ("签名失败：" + $name + " :: " + $_.Exception.Message)
    }
}

Write-Host ""
Write-Host "  结果：签名 $signed 个，跳过 $skipped 个，失败 $($failed.Count) 个" -ForegroundColor Cyan
if ($failed.Count -gt 0) {
    foreach ($x in $failed) { Write-Info $x }
}

Write-Host ""
Write-Host "  签名后校验" -ForegroundColor Cyan
$rows = Get-Rows $files
Show-SignatureTable $rows

$notTrusted = @($rows | Where-Object { $_.Status -eq 'UnknownError' }).Count
if ($notTrusted -gt 0) {
    Write-Warn2 ("$notTrusted 个文件：签名在，但这台机器没信任这张证书（显示未知发布者）。")
    Write-Info '装信任：管理员运行 install-cert.bat，或 make-codesign-cert.ps1 -Install'
}

if ($failed.Count -gt 0) { exit 1 }
exit 0
