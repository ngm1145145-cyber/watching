<#
.SYNOPSIS
    生成 Watching 用的自签名「代码签名」证书（仅 Windows）。

.DESCRIPTION
    一张自签名证书同时当根证书和签名证书用：Windows 把它装进「受信任的根证书颁发机构」+
    「受信任的发布者」之后，用它签过名的 exe 在文件属性里会显示「已验证的发布者」，
    不再提示「未知发布者」。

    证书内容：
      * 主体名        CN=ngm1145145（-Subject 可改）
      * 基本约束      CA=false（末端实体证书，不能用来签别的证书）
      * 密钥用法      DigitalSignature
      * 增强密钥用法  代码签名 1.3.6.1.5.5.7.3.3（Authenticode 必需）
      * 密钥          RSA 2048 / SHA-256 签名（-KeyLength 可改）
      * 有效期        昨天 ~ 9999-01-01（-NotAfter 可改）

    产物（默认目录 %AppData%\Watching\certs）：
      * watching-codesign.pfx   带私钥，随机密码，密码写在 key.txt，两个文件 ACL 收紧到当前用户
      * watching-codesign.cer   只有公钥，用来分发给别的电脑 / 放进发布目录

    ⚠ 私钥只能留在本机。pfx 或 key.txt 泄露 = 别人可以用你的名字签程序；
      泄露处理：-Force 重新生成，然后在所有机器上 -Remove 再 -Install 新证书。

.PARAMETER Subject
    证书主体名，默认 CN=ngm1145145。

.PARAMETER OutDir
    证书文件放哪，默认 %AppData%\Watching\certs（和服务端程序找的位置一致）。

.PARAMETER NotAfter
    到期日，默认 9999-01-01。

.PARAMETER KeyLength
    RSA 位数，默认 2048。

.PARAMETER Force
    重新生成（覆盖现有 pfx/cer/key.txt）。
    和 -Remove 一起用：连磁盘上的证书文件一起删掉。

.PARAMETER Install
    装到本机「受信任的根证书颁发机构」+「受信任的发布者」（需要管理员，会明确报错而不是静默失败）。

.PARAMETER Remove
    从证书存储里卸载（本机 + 当前用户，共 4 个位置）。不是管理员时只清当前用户的那两个。

.PARAMETER Thumbprint
    -Remove 时，磁盘上找不到证书文件也能按指纹卸载。

.PARAMETER Password
    给 pfx 指定密码（不指定就随机生成，推荐不指定）。

.PARAMETER ExportCerTo
    顺便把 .cer 复制到这个目录（比如发布目录 dist\WatchingServer）。

.EXAMPLE
    # 生成 + 装到本机受信任（需要管理员）
    powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Install

.EXAMPLE
    # 重新生成（换了机器/私钥泄露/改主体名），然后装信任
    powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Force -Install

.EXAMPLE
    # 生成时顺便把公钥证书复制进发布目录，方便随程序分发
    powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -ExportCerTo dist\WatchingServer

.EXAMPLE
    # 干净卸载：先删存储里的，再删磁盘文件
    powershell -ExecutionPolicy Bypass -File tools\certs\make-codesign-cert.ps1 -Remove -Force
#>

[CmdletBinding()]
param(
    [string]$Subject = 'CN=ngm1145145',
    [string]$OutDir = (Join-Path $env:APPDATA 'Watching\certs'),
    [string]$NotAfter = '9999-01-01',
    [int]$KeyLength = 2048,
    [switch]$Force,
    [switch]$Install,
    [switch]$Remove,
    [string]$Thumbprint,
    [string]$Password,
    [string]$ExportCerTo
)

$ErrorActionPreference = 'Stop'

$CerName      = 'watching-codesign.cer'
$PfxName      = 'watching-codesign.pfx'
$KeyName      = 'key.txt'
$CodeSignEku  = '1.3.6.1.5.5.7.3.3'

$CerPath = Join-Path $OutDir $CerName
$PfxPath = Join-Path $OutDir $PfxName
$KeyPath = Join-Path $OutDir $KeyName

# ---------------- 小工具 ----------------

function Write-Ok([string]$text)    { Write-Host "  [OK]   $text" -ForegroundColor Green }
function Write-Info([string]$text)  { Write-Host "         $text" }
function Write-Warn2([string]$text) { Write-Host "  [注意] $text" -ForegroundColor Yellow }
function Write-Err2([string]$text)  { Write-Host "  [错误] $text" -ForegroundColor Red }

function Test-Elevated {
    try {
        $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $pr = New-Object System.Security.Principal.WindowsPrincipal($id)
        return $pr.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function Open-CertStore([string]$name, [string]$location) {
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($name, $location)
    $store.Open('ReadWrite')
    return $store
}

function Test-CertInStore([string]$name, [string]$location, [string]$thumb) {
    try {
        $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($name, $location)
        $store.Open('ReadOnly')
        try {
            $found = @($store.Certificates | Where-Object { $_.Thumbprint -eq $thumb })
            return $found.Count -gt 0
        } finally { $store.Close() }
    } catch {
        return $false
    }
}

function Get-CertFromFile([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    return New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($path)
}

function Get-CertText($cert) {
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

    return [pscustomobject]@{
        Subject    = $cert.Subject
        Issuer     = $cert.Issuer
        Thumbprint = $cert.Thumbprint
        NotBefore  = $cert.NotBefore
        NotAfter   = $cert.NotAfter
        KeySize    = $keySize
        Eku        = $eku
        Basic      = $bc
        KeyUsage   = $ku
        SelfSigned = ($cert.Subject -eq $cert.Issuer)
    }
}

function Show-CertText($info, [string]$title) {
    Write-Host ""
    Write-Host "  $title" -ForegroundColor Cyan
    Write-Info ("主体      : " + $info.Subject)
    Write-Info ("颁发者    : " + $info.Issuer + $(if ($info.SelfSigned) { "（自签名）" } else { "" }))
    Write-Info ("指纹 SHA1 : " + $info.Thumbprint)
    Write-Info ("有效期    : " + $info.NotBefore.ToString('yyyy-MM-dd HH:mm') + "  ~  " + $info.NotAfter.ToString('yyyy-MM-dd HH:mm'))
    Write-Info ("密钥      : RSA " + $info.KeySize + " bit")
    Write-Info ("增强密钥用法: " + $info.Eku)
    Write-Info ("基本约束  : " + $info.Basic + "    密钥用法: " + $info.KeyUsage)
}

# 把目录/文件的 ACL 收紧到「当前用户 + SYSTEM」，去掉继承来的 Everyone/Users 权限。
# 用 icacls 而不是 Set-Acl：Set-Acl 在「已经收紧过」的文件上第二次执行会报
# SeSecurityPrivilege（不能重复执行），icacls 是幂等的，重跑脚本不会刷一堆警告。
function Protect-Private([string[]]$paths) {
    $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $meSid = ([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
    $systemSid = 'S-1-5-18'

    foreach ($p in $paths) {
        if (-not (Test-Path -LiteralPath $p)) { continue }
        try {
            $isDir = (Get-Item -LiteralPath $p).PSIsContainer
            if ($isDir) { $grant = "$($me):(OI)(CI)(F)" } else { $grant = "$($me):(F)" }

            & icacls "$p" /inheritance:r /grant:r "$grant" 'SYSTEM:(F)' 2>$null | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "icacls 返回错误码 $LASTEXITCODE" }

            # 老文件上可能还留着 Everyone / Users 之类的显式规则，按 SID 认人后逐个摘掉
            $others = @()
            foreach ($rule in @((Get-Acl -LiteralPath $p).Access)) {
                $sid = ''
                try { $sid = $rule.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value } catch { }
                if ($sid -eq $meSid -or $sid -eq $systemSid) { continue }
                $others += $rule.IdentityReference.Value
            }
            foreach ($o in ($others | Select-Object -Unique)) {
                & icacls "$p" /remove:g "$o" 2>$null | Out-Null
            }
        } catch {
            Write-Warn2 ("收紧 ACL 失败（不影响使用）：" + $p + " :: " + $_.Exception.Message)
        }
    }
}

function New-RandomPassword([int]$length = 32) {
    # 去掉容易看错的 0/O/1/l/I，纯字母数字，避免命令行/复制粘贴出岔子
    $charset = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $buf = New-Object byte[] $length
        $rng.GetBytes($buf)
        $sb = New-Object System.Text.StringBuilder
        foreach ($b in $buf) { [void]$sb.Append($charset[$b % $charset.Length]) }
        return $sb.ToString()
    } finally { $rng.Dispose() }
}

# ---------------- 生成证书 ----------------

function New-CertWithCertificateRequest([string]$subjectName, [int]$bits, [datetime]$notAfterLocal) {
    # .NET Framework 4.7.2+ / .NET Core 都有的 API；RSACryptoServiceProvider 走 CAPI，
    # 保证后面 Set-AuthenticodeSignature 能拿它签名（CNG 密钥在老大难场景下会报「不支持的私钥」）。
    $rsa = New-Object System.Security.Cryptography.RSACryptoServiceProvider($bits)

    $dn = New-Object System.Security.Cryptography.X509Certificates.X500DistinguishedName($subjectName)
    $req = New-Object System.Security.Cryptography.X509Certificates.CertificateRequest(
        $dn, $rsa,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)

    # 基本约束：不是 CA，不能拿去签别的证书
    $req.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension($false, $false, 0, $false)))

    # 密钥用法：数字签名
    $req.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            [System.Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature, $false)))

    # 增强密钥用法：代码签名（Authenticode 认的就是这个 OID）
    $oids = New-Object System.Security.Cryptography.OidCollection
    [void]$oids.Add((New-Object System.Security.Cryptography.Oid($CodeSignEku)))
    $req.CertificateExtensions.Add(
        (New-Object System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension($oids, $false)))

    $notBefore = [System.DateTimeOffset]::new((Get-Date).AddDays(-1))
    $notAfter = [System.DateTimeOffset]::new($notAfterLocal)

    return $req.CreateSelfSigned($notBefore, $notAfter)
}

function New-CertWithSelfSignedCmdlet([string]$subjectName, [int]$bits, [datetime]$notAfterLocal) {
    # 兜底路径：老系统上 CertificateRequest 不可用（或者被 FIPS 策略挡住）时走这里。
    $temp = New-SelfSignedCertificate `
        -Type Custom `
        -Subject $subjectName `
        -KeyUsage DigitalSignature `
        -KeyAlgorithm RSA `
        -KeyLength $bits `
        -HashAlgorithm SHA256 `
        -TextExtension @("2.5.29.37={text}$CodeSignEku") `
        -NotAfter $notAfterLocal `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -KeyExportPolicy Exportable `
        -FriendlyName 'Watching Code Signing'

    try {
        return $temp
    } finally {
        # 从「个人」存储里摘掉：我们只用它导出 pfx，不在用户存储里留一份
        try {
            $store = Open-CertStore 'My' 'CurrentUser'
            try { $store.Remove($temp) } finally { $store.Close() }
        } catch { }
    }
}

# ---------------- 安装 / 卸载信任 ----------------

function Install-Trust($cert) {
    if (-not (Test-Elevated)) {
        Write-Err2 '安装到「受信任的根证书颁发机构」需要管理员权限。'
        Write-Info '请用「右键 → 以管理员身份运行」install-cert.bat，或者在管理员 PowerShell 里重跑本脚本。'
        return $false
    }

    $ok = $true
    $targets = @(
        @{ Label = '受信任的根证书颁发机构'; Name = 'Root';             Location = 'LocalMachine' },
        @{ Label = '受信任的发布者';         Name = 'TrustedPublisher'; Location = 'LocalMachine' }
    )

    foreach ($t in $targets) {
        try {
            if (Test-CertInStore $t.Name $t.Location $cert.Thumbprint) {
                Write-Ok ("「" + $t.Label + "」里已有这张证书：" + $cert.Thumbprint)
                continue
            }
            $store = Open-CertStore $t.Name $t.Location
            try { $store.Add($cert) } finally { $store.Close() }
            Write-Ok ("已安装到「" + $t.Label + "」：" + $cert.Thumbprint)
        } catch {
            $ok = $false
            Write-Err2 ("装到「" + $t.Label + "」失败：" + $_.Exception.Message)
        }
    }
    return $ok
}

function Remove-Trust([string[]]$thumbs) {
    $elevated = Test-Elevated
    $locations = @(
        @{ Name = 'Root';             Label = '受信任的根证书颁发机构'; Location = 'LocalMachine' },
        @{ Name = 'TrustedPublisher'; Label = '受信任的发布者';         Location = 'LocalMachine' },
        @{ Name = 'Root';             Label = '受信任的根证书颁发机构（当前用户）'; Location = 'CurrentUser' },
        @{ Name = 'TrustedPublisher'; Label = '受信任的发布者（当前用户）';       Location = 'CurrentUser' },
        @{ Name = 'My';               Label = '个人存储（当前用户）';   Location = 'CurrentUser' }
    )

    foreach ($loc in $locations) {
        if ($loc.Location -eq 'LocalMachine' -and -not $elevated) {
            Write-Warn2 ("跳过「" + $loc.Label + "」：需要管理员权限（右键以管理员身份运行再试）")
            continue
        }
        try {
            $store = Open-CertStore $loc.Name $loc.Location
            try {
                foreach ($thumb in $thumbs) {
                    $hits = @($store.Certificates | Where-Object { $_.Thumbprint -eq $thumb })
                    foreach ($hit in $hits) {
                        $store.Remove($hit)
                        Write-Ok ("已从「" + $loc.Label + "」卸载：" + $thumb)
                    }
                }
            } finally { $store.Close() }
        } catch {
            Write-Warn2 ("处理「" + $loc.Label + "」出错：" + $_.Exception.Message)
        }
    }
}

# ---------------- 主流程 ----------------

Write-Host ""
Write-Host "Watching 自签名代码签名证书" -ForegroundColor Cyan
Write-Host ("  证书目录：" + $OutDir)
Write-Host ""

# --- 卸载路径 ---
if ($Remove) {
    $thumbs = @()
    if ($Thumbprint) {
        $thumbs += ($Thumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
    }
    # 只用 .cer 取指纹：pfx 有随机密码，卸载场景不该逼用户先找密码
    try {
        $c = Get-CertFromFile $CerPath
        if ($c -and $thumbs -notcontains $c.Thumbprint) { $thumbs += $c.Thumbprint }
    } catch {
        Write-Warn2 ('读 .cer 失败：' + $_.Exception.Message)
    }
    if ($thumbs.Count -eq 0) {
        Write-Warn2 '磁盘上没找到证书文件，也没有给 -Thumbprint，不知道该卸载哪一张。'
        Write-Info '可以用 -Remove -Thumbprint <指纹> 指定。'
        exit 2
    }

    Write-Host "  要卸载的指纹：" -NoNewline; Write-Host ($thumbs -join ', ') -ForegroundColor Yellow
    Remove-Trust $thumbs

    if ($Force) {
        foreach ($p in @($PfxPath, $CerPath, $KeyPath)) {
            if (Test-Path -LiteralPath $p) {
                Remove-Item -LiteralPath $p -Force
                Write-Ok ("已删除文件：" + $p)
            }
        }
        $marker = Join-Path $OutDir 'install-skipped.txt'
        if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker -Force }
    } else {
        Write-Info '证书文件还在（要先删再加 -Force）：'
        Write-Info ('  ' + $PfxPath)
        Write-Info ('  ' + $CerPath)
        Write-Info ('  ' + $KeyPath)
    }

    Write-Host ""
    if (Test-Elevated) {
        Write-Host "卸载完成。已经签过名的 exe 会退回「未知发布者」状态。" -ForegroundColor Green
    } else {
        Write-Host "当前用户存储已清理完；「受信任的根证书颁发机构 / 受信任的发布者」需要管理员才能删，" -ForegroundColor Yellow
        Write-Host "请右键以管理员身份运行 uninstall-cert.bat 再执行一次。" -ForegroundColor Yellow
    }
    exit 0
}

# --- 生成 / 复用 ---
$notAfterDate = [datetime]::Parse($NotAfter, [System.Globalization.CultureInfo]::InvariantCulture)

$reuse = (-not $Force) -and (Test-Path -LiteralPath $PfxPath) -and (Test-Path -LiteralPath $CerPath)

if ($reuse) {
    Write-Host "  已存在证书，复用（要重新生成加 -Force）：" -ForegroundColor Yellow
} else {
    if (-not (Test-Path -LiteralPath $OutDir)) {
        New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    }

    if ($Force) {
        foreach ($p in @($PfxPath, $CerPath, $KeyPath)) {
            if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }
        }
        Write-Host "  已按 -Force 清掉旧证书文件" -ForegroundColor Yellow
    }

    if (-not $Password) { $Password = New-RandomPassword 32 }

    Write-Host "  正在生成证书（RSA $KeyLength / SHA-256 / 有效期至 $($notAfterDate.ToString('yyyy-MM-dd'))）..." -ForegroundColor Gray

    $cert = $null
    $why = ''
    try {
        # .NET Framework 上 CertificateRequest 在 System.Security 里，需要显式装载
        if ($PSVersionTable.PSEdition -ne 'Core') {
            Add-Type -AssemblyName System.Security -ErrorAction SilentlyContinue
        }
        $cert = New-CertWithCertificateRequest $Subject $KeyLength $notAfterDate
    } catch {
        $why = $_.Exception.Message
        Write-Warn2 ("CertificateRequest 生成失败（" + $why + "），改用 New-SelfSignedCertificate 兜底")
        $cert = New-CertWithSelfSignedCmdlet $Subject $KeyLength $notAfterDate
    }

    if (-not $cert) { Write-Err2 '生成证书失败。'; exit 1 }

    # 导出 pfx（带私钥）+ cer（只有公钥）
    $pfxBytes = $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $Password)
    $cerBytes = $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert)
    [System.IO.File]::WriteAllBytes($PfxPath, $pfxBytes)
    [System.IO.File]::WriteAllBytes($CerPath, $cerBytes)

    # 密码单独存文件，不进日志、不进控制台历史
    [System.IO.File]::WriteAllText($KeyPath, $Password, (New-Object System.Text.UTF8Encoding($false)))

    Write-Ok ('私钥已导出：' + $PfxPath)
    Write-Ok ('公钥已导出：' + $CerPath)
    Write-Ok ('随机密码已写入：' + $KeyPath + '（不在屏幕上显示）')
}

# 文件权限收紧：私钥和密码文件只留给当前用户 + SYSTEM（复用路径也收紧一遍，老文件可能是宽权限）
Protect-Private @($OutDir)
Protect-Private @($PfxPath, $KeyPath)

# 读回来展示（也顺带验证文件没坏）
$cerCert = Get-CertFromFile $CerPath
if (-not $cerCert) { Write-Err2 ('读不出证书文件：' + $CerPath); exit 1 }
$info = Get-CertText $cerCert
Show-CertText $info '证书信息'

# 复用路径下检查一下 pfx 和 cer 是不是一对
if ($reuse) {
    try {
        $pfxPwd = $null
        if ($Password) { $pfxPwd = $Password }
        elseif (Test-Path -LiteralPath $KeyPath) { $pfxPwd = (Get-Content -LiteralPath $KeyPath -Raw).Trim() }
        if ($pfxPwd) {
            $pfxCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($PfxPath, $pfxPwd)
            if ($pfxCert.Thumbprint -ne $cerCert.Thumbprint) {
                Write-Warn2 'pfx 和 cer 不是同一张证书！建议 -Force 重新生成。'
            }
        }
    } catch {
        Write-Warn2 ('检查 pfx 失败（可能是 key.txt 里的密码不对）：' + $_.Exception.Message)
    }
}

# --- 安装信任 ---
if ($Install) {
    if ($info.Eku -notlike ('*' + $CodeSignEku + '*')) {
        Write-Warn2 '这张证书没有「代码签名」增强密钥用法，装进受信任根证书也不会让 exe 显示已验证的发布者。'
    }
    Write-Host ""
    Write-Host "  安装到受信任根证书 + 受信任的发布者" -ForegroundColor Cyan
    if (-not (Install-Trust $cerCert)) { exit 1 }
}

# --- 顺便分发 .cer ---
if ($ExportCerTo) {
    try {
        if (-not (Test-Path -LiteralPath $ExportCerTo)) {
            New-Item -ItemType Directory -Path $ExportCerTo -Force | Out-Null
        }
        $dest = Join-Path $ExportCerTo $CerName
        Copy-Item -LiteralPath $CerPath -Destination $dest -Force
        Write-Ok ('已把公钥证书复制到：' + $dest)
        Write-Info '把这个文件放在 exe 同目录，别人首次启动程序时就能自动装信任。'
    } catch {
        Write-Err2 ('复制 .cer 失败：' + $_.Exception.Message)
    }
}

# --- 最终状态 ---
Write-Host ""
Write-Host "  本机信任状态" -ForegroundColor Cyan
$inRoot = Test-CertInStore 'Root' 'LocalMachine' $cerCert.Thumbprint
$inPub  = Test-CertInStore 'TrustedPublisher' 'LocalMachine' $cerCert.Thumbprint
Write-Info ('受信任的根证书颁发机构：' + $(if ($inRoot) { '已安装' } else { '未安装' }))
Write-Info ('受信任的发布者        ：' + $(if ($inPub) { '已安装' } else { '未安装' }))

Write-Host ""
if ($inRoot -and $inPub) {
    Write-Host "  完成。接下来用 tools\certs\sign-exe.ps1 给 exe 签名。" -ForegroundColor Green
} else {
    Write-Host "  证书已生成但还没装信任。用 -Install（管理员）安装。" -ForegroundColor Yellow
}
Write-Host ""
exit 0
