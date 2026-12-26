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

# SHA256 pinned to the official GitHub release assets (from the Releases API "digest" field).
# If upstream rebuilds the same tag, update these values after verifying the new asset.
$storeKeysSha256 = 'b4406c3b779ca29d46087b0ac150366511e94ff0916f9683c72e3c51d53ce353'
$xvdToolZipSha256 = 'ed6dd3a14fb635c99dfefaf74b063b74261ca8b428a7a5bfed16daeae6839aed'

$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Dest)
$storeKeysPath = Join-Path $dest 'StoreKeys.Cli.exe'
$xvdToolExe    = Join-Path $dest 'XvdTool.Streaming.exe'

function Test-Sha256([string]$path, [string]$expected) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    return $actual -eq $expected
}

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
if (-not $Force -and (Test-Sha256 $storeKeysPath $storeKeysSha256)) {
    Write-Host "StoreKeys.Cli.exe already present and verified, skipping."
} else {
    Write-Host "Downloading StoreKeys.Cli.exe ..."
    Get-RemoteFile $storeKeysUrl $storeKeysPath
    if (-not (Test-Sha256 $storeKeysPath $storeKeysSha256)) {
        try { Remove-Item -LiteralPath $storeKeysPath -Force -ErrorAction SilentlyContinue } catch { }
        throw "StoreKeys.Cli.exe SHA256 mismatch (expected $storeKeysSha256). Download may be corrupted or the upstream release changed."
    }
    Write-Host "StoreKeys.Cli.exe SHA256 verified."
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
        if (-not (Test-Sha256 $tmpZip $xvdToolZipSha256)) {
            throw "XvdTool.Streaming win-x64.zip SHA256 mismatch (expected $xvdToolZipSha256). Download may be corrupted or the upstream release changed."
        }
        Write-Host "XvdTool.Streaming zip SHA256 verified."
        Expand-Archive -LiteralPath $tmpZip -DestinationPath $tmpDir -Force
        $inner = Join-Path $tmpDir 'win-x64'
        if (-not (Test-Path $inner)) { $inner = $tmpDir }
        # Only root-level files; language satellite subdirectories would trigger PRI warnings.
        Get-ChildItem -LiteralPath $inner -File | Copy-Item -Destination $dest -Force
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
