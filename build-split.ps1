# Build the two separate Windows programs and zip each on its own.
#   dist\WatchingServer-win-x64.zip   (server only: tray + capture + streaming)
#   dist\WatchingClient-win-x64.zip   (client only: connect window)
# ASCII-only on purpose (Windows PowerShell 5.1 mis-parses UTF-8 without BOM).
param(
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$root = 'H:\ds-harness\watching'
$dist = Join-Path $root 'dist'
$flavor = if ($FrameworkDependent) { 'framework' } else { 'selfcontained' }
# NOTE: do not name this $args - that is a PowerShell automatic variable and the splat silently
# becomes the script's own argument list (which made the self-contained publish come out tiny).
$publishArgs = if ($FrameworkDependent) { @('-c', 'Release', '--nologo', '-v', 'q') } else { @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--nologo', '-v', 'q') }

# ---------------- #34/#36 code signing -------------------------------------
# Build-time is the ONLY signing step: the exe is signed right here, and the
# public half of the certificate (.cer) is embedded into the exe as a resource
# so a fresh machine does not need a loose .cer file next to the program.
# There is no runtime self-signing and no elevation-restart any more.
$certsDir   = Join-Path $env:APPDATA 'Watching\certs'
$pfxPath    = Join-Path $certsDir 'watching-codesign.pfx'
$cerPath    = Join-Path $certsDir 'watching-codesign.cer'
$makeCert   = Join-Path $root 'tools\certs\make-codesign-cert.ps1'
$signExe    = Join-Path $root 'tools\certs\sign-exe.ps1'
# The .cer is copied into the source tree BEFORE publishing: the exe projects
# embed Assets\certs\*.cer, so a missing file would produce an exe without the
# embedded certificate (build still succeeds - csproj uses a glob + Exists guard).
$cerEmbedDirs = @(
    (Join-Path $root 'src\Watching\Server\Assets\certs'),
    (Join-Path $root 'src\Watching\Desktop\Assets\certs')
)

function Ensure-CodeSignCert {
    # Reuse the certificate that is already there. Never -Force when a pfx+cer
    # pair exists: a new certificate would have to be trusted again on every
    # machine that already installed the old one.
    if ((Test-Path -LiteralPath $pfxPath) -and (Test-Path -LiteralPath $cerPath)) {
        Write-Host 'codesign: reusing the existing certificate'
        return $true
    }

    if (-not (Test-Path -LiteralPath $makeCert)) {
        Write-Warning ('codesign: ' + $makeCert + ' not found -> exe will NOT be signed')
        return $false
    }

    Write-Host 'codesign: no certificate yet, generating one (first build on this machine only)'
    & powershell -NoProfile -ExecutionPolicy Bypass -File $makeCert -Force | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Warning ('codesign: generating the certificate failed (exit ' + $LASTEXITCODE + ') -> exe will NOT be signed')
        return $false
    }

    if (-not ((Test-Path -LiteralPath $pfxPath) -and (Test-Path -LiteralPath $cerPath))) {
        Write-Warning 'codesign: certificate files are still missing after generation -> exe will NOT be signed'
        return $false
    }

    return $true
}

function Publish-CerAsset {
    if (-not (Test-Path -LiteralPath $cerPath)) { return }
    foreach ($dir in $cerEmbedDirs) {
        try {
            if (-not (Test-Path -LiteralPath $dir)) {
                New-Item -ItemType Directory -Path $dir -Force | Out-Null
            }
            Copy-Item -LiteralPath $cerPath -Destination (Join-Path $dir 'watching-codesign.cer') -Force
        } catch {
            Write-Warning ('codesign: cannot copy the .cer into ' + $dir + ': ' + $_.Exception.Message)
        }
    }
    Write-Host 'codesign: public certificate copied into the source tree (embedded by csproj)'
}

function Sign-Output([string]$out) {
    if (-not (Test-Path -LiteralPath $cerPath)) {
        Write-Warning ('codesign: no certificate -> ' + (Split-Path -Leaf $out) + ' stays unsigned')
        return
    }

    # Ship the public certificate next to the exe too (handy for manual install / old packages).
    try {
        Copy-Item -LiteralPath $cerPath -Destination (Join-Path $out 'watching-codesign.cer') -Force
    } catch {
        Write-Warning ('codesign: cannot copy the .cer into ' + $out + ': ' + $_.Exception.Message)
    }

    $exes = @(Get-ChildItem -LiteralPath $out -File -Filter 'Watching*.exe' -ErrorAction SilentlyContinue)
    if ($exes.Count -eq 0) {
        Write-Warning ('codesign: no Watching*.exe in ' + $out)
        return
    }

    if (-not (Test-Path -LiteralPath $signExe)) {
        Write-Warning ('codesign: ' + $signExe + ' not found -> exe stays unsigned')
        return
    }

    foreach ($exe in $exes) {
        # Sign file by file on purpose: passing the directory would also re-sign
        # ffmpeg.exe / createdump.exe and overwrite their vendor signatures.
        & powershell -NoProfile -ExecutionPolicy Bypass -File $signExe -Path $exe.FullName | Out-Host
        if ($LASTEXITCODE -ne 0) {
            Write-Warning ('codesign: signing ' + $exe.Name + ' failed (exit ' + $LASTEXITCODE + ') -> package continues unsigned')
        } else {
            Write-Host ('  signed ' + $exe.Name)
        }
    }
}

function Publish-One([string]$proj, [string]$outName, [string]$zipName) {
    $out = Join-Path $dist $outName
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
    Write-Host ("publishing " + $proj + " -> " + $out)
    Push-Location $root
    try {
        & dotnet publish $proj @publishArgs -o $out | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ("publish failed: " + $proj) }
    } finally {
        Pop-Location
    }
    # Sign right after publish, before ffmpeg is copied in: the signing step must
    # never touch third-party exe files.
    Sign-Output $out
    # ffmpeg for MP4/MKV: bundle dist\runtime\ffmpeg\x64|x86\ffmpeg.exe when present
    foreach ($arch in @('x64', 'x86')) {
        $ffExe = Join-Path $dist ('runtime\ffmpeg\' + $arch + '\ffmpeg.exe')
        if (Test-Path -LiteralPath $ffExe) {
            $ffDir = Join-Path $out ('ffmpeg\' + $arch)
            New-Item -ItemType Directory -Force $ffDir | Out-Null
            Copy-Item -LiteralPath $ffExe (Join-Path $ffDir 'ffmpeg.exe') -Force
            Write-Host ('  + ffmpeg ' + $arch)
        }
    }
    $zip = Join-Path $dist $zipName
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -Force
    $mb = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 2)
    Write-Host ("packed " + $zipName + "  " + $mb + " MB")

    # 7z for the self-contained flavor: gitee rejects single files over 100MB and the
    # self-contained zip is ~110MB, so also emit a 7z at maximum compression.
    # -mx=9 (ultra) + LZMA2 256MB dictionary + solid + multithread = smallest output.
    if (-not $FrameworkDependent) {
        $sevenZip = $null
        foreach ($cand in @("$env:ProgramFiles\7-Zip\7z.exe", "${env:ProgramFiles(x86)}\7-Zip\7z.exe", 'C:\Program Files\7-Zip\7z.exe')) {
            if (Test-Path -LiteralPath $cand) { $sevenZip = $cand; break }
        }
        if (-not $sevenZip) {
            $found = Get-Command 7z.exe -ErrorAction SilentlyContinue
            if ($found) { $sevenZip = $found.Source }
        }

        if ($sevenZip) {
            $sevenZipOut = [IO.Path]::ChangeExtension($zip, '.7z')
            if (Test-Path -LiteralPath $sevenZipOut) { Remove-Item -LiteralPath $sevenZipOut -Force }
            & $sevenZip a -t7z -mx=9 -m0=lzma2:d64m:fb=64 -ms=on -mmt=on $sevenZipOut (Join-Path $out '*') | Out-Null
            if (Test-Path -LiteralPath $sevenZipOut) {
                $mb7 = [math]::Round((Get-Item -LiteralPath $sevenZipOut).Length / 1MB, 2)
                Write-Host ("packed " + [IO.Path]::GetFileName($sevenZipOut) + "  " + $mb7 + " MB  (7z max compression)")
            }
        } else {
            Write-Warning '7-Zip not found; 7z package skipped (zip still produced)'
        }
    }
}

# Certificate first (generate on a clean machine), then the .cer lands in the
# source tree so the publish below embeds it. Signing failures never stop the build.
if (Ensure-CodeSignCert) { Publish-CerAsset }

Publish-One 'src\Watching.Server\Watching.Server.csproj' "WatchingServer-win-x64-$flavor" "WatchingServer-win-x64-$flavor.zip"
Publish-One 'src\Watching.Client\Watching.Client.csproj' "WatchingClient-win-x64-$flavor" "WatchingClient-win-x64-$flavor.zip"

Write-Host '=== dist ==='
Get-ChildItem -LiteralPath $dist -Filter '*win-x64*.zip' |
    Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } } |
    Format-Table -AutoSize
