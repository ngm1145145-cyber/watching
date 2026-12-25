<#
.SYNOPSIS
    检查 Watching 自签名代码签名证书的状态（只读，不改任何东西）。

.DESCRIPTION
    排查「为什么 exe 还是显示未知发布者」时先跑这个：
      1. 证书文件在不在、内容对不对（主体 / 指纹 / 有效期 / 密钥 / 代码签名 EKU）
      2. 本机四个证书存储位置的信任状态（本机 + 当前用户 × 受信任根证书 + 受信任的发布者）
      3. exe 的签名状态和签名者指纹，以及和证书文件是否对得上

    这个脚本和服务端启动时的检测逻辑一致（%AppData%\Watching\certs 优先，其次 exe 同目录）。

.PARAMETER CerPath
    指定 .cer 路径，默认按顺序找 %AppData%\Watching\certs 和 <仓库>\dist。

.PARAMETER Exe
    只检查这些 exe（文件或目录）。不传就检查 <仓库>\dist 下前 20 个 exe。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\certs\check-cert.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\certs\check-cert.ps1 -Exe dist\WatchingServer\WatchingServer.exe
#>

[CmdletBinding()]
param(
    [string]$CerPath,
    [string[]]$Exe
)

$ErrorActionPreference = 'Continue'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $repoRoot) { $repoRoot = (Get-Location).Path }

function Write-Ok([string]$t)   { Write-Host "  [OK]   $t" -ForegroundColor Green }
function Write-Info([string]$t) { Write-Host "         $t" }
function Write-Warn2([string]$t){ Write-Host "  [注意] $t" -ForegroundColor Yellow }
function Write-Err2([string]$t) { Write-Host "  [错误] $t" -ForegroundColor Red }
function Write-Head([string]$t) { Write-Host ""; Write-Host "  $t" -ForegroundColor Cyan }

function Find-CerFile {
    if ($CerPath) {
        if (Test-Path -LiteralPath $CerPath) { return (Resolve-Path -LiteralPath $CerPath).Path }
        return $null
    }
    $candidates = @(
        (Join-Path $env:APPDATA 'Watching\certs\watching-codesign.cer'),
        (Join-Path $repoRoot 'certs\watching-codesign.cer'),
        (Join-Path $repoRoot 'dist\watching-codesign.cer'),
        (Join-Path $repoRoot 'dist\WatchingServer\watching-codesign.cer'),
        (Join-Path $repoRoot 'dist\WatchingClient\watching-codesign.cer')
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c) { return (Resolve-Path -LiteralPath $c).Path }
    }
    return $null
}

function Test-CertInStore([string]$name, [string]$location, [string]$thumb) {
    try {
        $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($name, $location)
        $store.Open('ReadOnly')
        try {
            return (@($store.Certificates | Where-Object { $_.Thumbprint -eq $thumb }).Count -gt 0)
        } finally { $store.Close() }
    } catch {
        return $false
    }
}

Write-Host ""
Write-Host "Watching 代码签名证书 · 自检" -ForegroundColor Cyan

# ---------------- 1. 证书文件 ----------------

Write-Head '证书文件'
$cer = Find-CerFile
if (-not $cer) {
    Write-Err2 '没找到 watching-codesign.cer。'
    Write-Info '已找过：%AppData%\Watching\certs、<仓库>\certs、<仓库>\dist'
    Write-Info '生成证书：powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1'
    Write-Info '（服务端找不到证书文件时只是跳过信任检测，程序照常运行）'
    exit 0
}

$cert = $null
try {
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($cer)
    Write-Ok ("找到：" + $cer)
} catch {
    Write-Err2 ('证书文件读不出来（可能损坏）：' + $_.Exception.Message)
    exit 0
}

$eku = ''
$bc = ''
$ku = ''
foreach ($ext in $cert.Extensions) {
    if ($ext -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]) {
        $eku = (@($ext.EnhancedKeyUsages) | ForEach-Object { $_.Value }) -join ', '
    } elseif ($ext -is [System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]) {
        $bc = "CA=$($ext.CertificateAuthority)"
    } elseif ($ext -is [System.Security.Cryptography.X509Certificates.X509KeyUsageExtension]) {
        $ku = $ext.KeyUsages.ToString()
    }
}
$keySize = 0
try {
    $rsa = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($cert)
    if ($rsa) { $keySize = $rsa.KeySize }
} catch { }

Write-Info ("主体      : " + $cert.Subject)
Write-Info ("颁发者    : " + $cert.Issuer + $(if ($cert.Subject -eq $cert.Issuer) { '（自签名）' } else { '（不是自签名！）' }))
Write-Info ("指纹 SHA1 : " + $cert.Thumbprint)
Write-Info ("有效期    : " + $cert.NotBefore.ToString('yyyy-MM-dd HH:mm') + "  ~  " + $cert.NotAfter.ToString('yyyy-MM-dd HH:mm'))
Write-Info ("密钥      : RSA " + $keySize + " bit")
Write-Info ("增强密钥用法: " + $eku)
Write-Info ("基本约束  : " + $bc + "    密钥用法: " + $ku)

$now = Get-Date
if ($cert.NotAfter -lt $now) { Write-Err2 '证书已经过期了。' }
if ($eku -notlike '*1.3.6.1.5.5.7.3.3*') { Write-Err2 '缺少代码签名 EKU（1.3.6.1.5.5.7.3.3），Windows 不认这张证书签的 exe。' }
if ($keySize -lt 2048) { Write-Warn2 "密钥只有 $keySize 位，建议 2048 以上。" }

# ---------------- 2. 信任状态 ----------------

Write-Head '本机信任状态'
$inRootMachine = Test-CertInStore 'Root' 'LocalMachine' $cert.Thumbprint
$inPubMachine  = Test-CertInStore 'TrustedPublisher' 'LocalMachine' $cert.Thumbprint
$inRootUser    = Test-CertInStore 'Root' 'CurrentUser' $cert.Thumbprint
$inPubUser     = Test-CertInStore 'TrustedPublisher' 'CurrentUser' $cert.Thumbprint

$rows = @(
    [pscustomobject]@{ 位置 = '受信任的根证书颁发机构（本机）'; 已安装 = $(if ($inRootMachine) { '是' } else { '否' }) },
    [pscustomobject]@{ 位置 = '受信任的发布者（本机）';         已安装 = $(if ($inPubMachine) { '是' } else { '否' }) },
    [pscustomobject]@{ 位置 = '受信任的根证书颁发机构（当前用户）'; 已安装 = $(if ($inRootUser) { '是' } else { '否' }) },
    [pscustomobject]@{ 位置 = '受信任的发布者（当前用户）';     已安装 = $(if ($inPubUser) { '是' } else { '否' }) }
)
$rows | Format-Table -AutoSize | Out-String -Width 120 | Write-Host

if ($inRootMachine -and $inPubMachine) {
    Write-Ok '本机已信任这张证书（exe 若已签名，属性里会显示已验证的发布者）。'
} else {
    Write-Warn2 '本机还没信任这张证书：exe 会显示「未知发布者」（但程序照常运行）。'
    Write-Info '装信任（管理员）：右键 install-cert.bat →「以管理员身份运行」'
    Write-Info '或者：make-codesign-cert.ps1 -Install（在管理员 PowerShell 里）'
}

# ---------------- 3. exe 签名 ----------------

Write-Head 'exe 签名状态'

$files = @()
if ($Exe -and $Exe.Count -gt 0) {
    foreach ($p in $Exe) {
        if (Test-Path -LiteralPath $p -PathType Container) {
            $files += @(Get-ChildItem -LiteralPath $p -Recurse -File -Filter *.exe -ErrorAction SilentlyContinue | Select-Object -First 20 | ForEach-Object { $_.FullName })
        } elseif (Test-Path -LiteralPath $p -PathType Leaf) {
            $files += (Resolve-Path -LiteralPath $p).Path
        }
    }
} else {
    $dist = Join-Path $repoRoot 'dist'
    if (Test-Path -LiteralPath $dist) {
        $files = @(Get-ChildItem -LiteralPath $dist -Recurse -File -Filter *.exe -ErrorAction SilentlyContinue |
                   Select-Object -First 20 | ForEach-Object { $_.FullName })
    }
}

if ($files.Count -eq 0) {
    Write-Info '没有可检查的 exe（用 -Exe 指定，或者先发布到 dist）。'
} else {
    $sigRows = @()
    $sameCert = 0
    foreach ($f in $files) {
        $sig = Get-AuthenticodeSignature -FilePath $f
        $subject = ''
        $thumb = ''
        if ($sig.SignerCertificate) {
            $subject = $sig.SignerCertificate.Subject
            $thumb = $sig.SignerCertificate.Thumbprint
            if ($thumb -eq $cert.Thumbprint) { $sameCert++ }
        }
        $sigRows += [pscustomobject]@{
            文件   = (Split-Path -Leaf $f)
            状态   = [string]$sig.Status
            签名者 = $subject
            指纹   = $thumb
        }
    }
    $sigRows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

    $valid = @($sigRows | Where-Object { $_.状态 -eq 'Valid' }).Count
    $signed = @($sigRows | Where-Object { $_.指纹 -ne '' }).Count
    Write-Info ("共 " + $files.Count + " 个 exe：已签名 $signed 个，其中状态 Valid $valid 个，签名者与证书文件一致 $sameCert 个")
    if ($signed -lt $files.Count) {
        Write-Warn2 (([string]($files.Count - $signed)) + ' 个 exe 还没签名。签名：powershell -ExecutionPolicy Bypass -File tools\certs\sign-exe.ps1')
    }
    if ($sameCert -gt 0 -and $sameCert -lt $signed) {
        Write-Warn2 '有 exe 是用别的证书签的（指纹对不上），那些文件装上信任也不会显示这个发布者。'
    }
}

Write-Host ""
Write-Host "自检结束。证书只用于标识发布者，不加密任何网络传输。" -ForegroundColor Green
Write-Host ""
exit 0
