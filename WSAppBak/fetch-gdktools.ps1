# Fetch GDK / MSIXVC helper tools into WSAppBak\WSAppBak\GDKTools
#   - StoreKeys.Cli.exe   (rtm516/StoreKeys, release 7)      - fetches the content key (CIK) online
#   - XvdTool.Streaming   (LukeFZ/XvdTool.Streaming, v2.0.1) - decrypts/extracts XVD/MSIXVC containers
#
# Usage:
#   PowerShell -File WSAppBak\fetch-gdktools.ps1
#   PowerShell -File WSAppBak\fetch-gdktools.ps1 -Force
#   PowerShell -File WSAppBak\fetch-gdktools.ps1 -Proxy http://127.0.0.1:8080

param(
    [string]$Dest = (Join-Path $PSScriptRoot 'WSAppBak\GDKTools'),
    [string]$Proxy = '',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch { }

$storeKeysUrl = 'https://github.com/rtm516/StoreKeys/releases/download/7/StoreKeys.Cli.exe'
$xvdToolUrl   = 'https://github.com/LukeFZ/XvdTool.Streaming/releases/download/v2.0.1/win-x64.zip'

$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Dest)
$storeKeysPath = Join-Path $dest 'StoreKeys.Cli.exe'
$xvdToolExe    = Join-Path $dest 'XvdTool.Streaming.exe'

function Get-RemoteFile([string]$url, [string]$out) {
    # Prefer the bundled curl.exe (Windows 10 1809+): reliable through proxies and TLS.
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (Test-Path $curl) {
        $curlArgs = @('-L', '-sS', '--retry', '3', '--retry-delay', '2', '--retry-all-errors', '--max-time', '300', '-o', $out)
        if ($Proxy) { $curlArgs = @('-x', $Proxy) + $curlArgs }
        $curlArgs += $url
        & $curl @curlArgs
        if ($LASTEXITCODE -ne 0) { throw "Download failed (curl exit $LASTEXITCODE): $url" }
        return
    }
    if ($Proxy) {
        Invoke-WebRequest -Uri $url -OutFile $out -UseBasicParsing -Proxy $Proxy
    } else {
        Invoke-WebRequest -Uri $url -OutFile $out -UseBasicParsing
    }
}

New-Item -ItemType Directory -Path $dest -Force | Out-Null

# 1) StoreKeys.Cli.exe
if (-not $Force -and (Test-Path $storeKeysPath) -and ((Get-Item $storeKeysPath).Length -gt 30MB)) {
    Write-Host "StoreKeys.Cli.exe already present, skipping."
} else {
    Write-Host "Downloading StoreKeys.Cli.exe ..."
    Get-RemoteFile $storeKeysUrl $storeKeysPath
    if (-not (Test-Path $storeKeysPath) -or (Get-Item $storeKeysPath).Length -lt 30MB) {
        throw "StoreKeys.Cli.exe download failed or file too small."
    }
}

# 2) XvdTool.Streaming (win-x64 release zip -> GDKTools)
if (-not $Force -and (Test-Path $xvdToolExe) -and (Test-Path (Join-Path $dest 'XvdTool.Streaming.dll'))) {
    Write-Host "XvdTool.Streaming already present, skipping."
} else {
    Write-Host "Downloading XvdTool.Streaming v2.0.1 (win-x64) ..."
    $tmpZip = Join-Path ([IO.Path]::GetTempPath()) ("xvdtool_" + [Guid]::NewGuid().ToString('N') + ".zip")
    $tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("xvdtool_" + [Guid]::NewGuid().ToString('N'))
    try {
        Get-RemoteFile $xvdToolUrl $tmpZip
        Expand-Archive -LiteralPath $tmpZip -DestinationPath $tmpDir -Force
        $inner = Join-Path $tmpDir 'win-x64'
        if (-not (Test-Path $inner)) { $inner = $tmpDir }
        Copy-Item -Path (Join-Path $inner '*') -Destination $dest -Recurse -Force
        if (-not (Test-Path $xvdToolExe)) { throw "XvdTool.Streaming.exe was not extracted." }
    }
    finally {
        try { Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue } catch { }
        try { Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    }
}

# Keep the runtime CIK directory present (may be empty).
New-Item -ItemType Directory -Path (Join-Path $dest 'Cik') -Force | Out-Null

Write-Host "GDKTools ready: $dest"
Get-ChildItem $dest | Select-Object Name, Length | Format-Table -AutoSize | Out-String | Write-Host
