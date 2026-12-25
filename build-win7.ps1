# Build the Win7 (.NET Framework 4.8) server and client, each in its own zip.
#   dist\WatchingWin7-Server.zip   (net48: tray + capture + streaming)
#   dist\WatchingWin7-Client.zip   (net48: connect window + live view + recordings)
# Win7 only needs .NET Framework 4.8 installed; nothing else to ship.
# ASCII-only on purpose (Windows PowerShell 5.1 mis-parses UTF-8 without BOM).
param(
    [switch]$KeepOutput
)

$ErrorActionPreference = 'Stop'
$root = 'H:\ds-harness\watching'
$dist = Join-Path $root 'dist'

function Publish-Win7([string]$proj, [string]$outName, [string]$zipName) {
    $out = Join-Path $dist $outName
    if (-not $KeepOutput -and (Test-Path -LiteralPath $out)) {
        Remove-Item -LiteralPath $out -Recurse -Force
    }
    Write-Host ("publishing " + $proj)
    Push-Location $root
    try {
        & dotnet publish $proj -c Release --nologo -v q -o $out | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ("publish failed: " + $proj) }
    } finally {
        Pop-Location
    }

    $help = Join-Path $root 'docs\release-help'
    Copy-Item (Join-Path $help 'README-Win7-RUNTIME.txt') $out -Force
    Copy-Item (Join-Path $help 'check-dotnet.cmd') $out -Force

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
}

Publish-Win7 'src\Watching.Win7\Watching.Win7.Server\Watching.Win7.Server.csproj' 'WatchingWin7-Server' 'WatchingWin7-Server.zip'
Publish-Win7 'src\Watching.Win7\Watching.Win7.Client\Watching.Win7.Client.csproj' 'WatchingWin7-Client' 'WatchingWin7-Client.zip'

Write-Host '=== dist ==='
Get-ChildItem -LiteralPath $dist -Filter 'WatchingWin7-*.zip' |
    Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 2) } } |
    Format-Table -AutoSize
