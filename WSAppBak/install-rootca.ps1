# 以管理员身份运行，将 WSAppBak 根证书安装到 LocalMachine\Root
# APPX 部署需要此信任级别（AppXSvc 以 LocalSystem 运行，只认机器信任存储）
#
# 根 CA PFX 由 DPAPI（CurrentUser）保护，无法直接用 X509Certificate2 读取。
# 请在原用户上下文中以管理员身份运行本脚本（DPAPI 解密依赖当前用户）。

$ErrorActionPreference = 'Stop'

$certPath = "$env:LOCALAPPDATA\WSAppBak\WSAppBak_RootCA.pfx"

if (-not (Test-Path $certPath)) {
    Write-Host "Certificate not found at $certPath. Run WSAppBak once first to generate it."
    exit 1
}

Add-Type -AssemblyName System.Security

$raw = [IO.File]::ReadAllBytes($certPath)
$entropy = [Text.Encoding]::UTF8.GetBytes('WSAppBak.RootCA.v1')

try {
    # DPAPI-protected PFX
    $pfx = [Security.Cryptography.ProtectedData]::Unprotect(
        $raw, $entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser)
}
catch {
    # Legacy plaintext PFX
    $pfx = $raw
}

$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$pfx)

$store = New-Object System.Security.Cryptography.X509Certificates.X509Store("Root", "LocalMachine")
$store.Open("ReadWrite")
try {
    $existing = $store.Certificates.Find(
        [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
        $cert.Thumbprint,
        $false)
    if ($existing.Count -gt 0) {
        Write-Host "Root CA already present in LocalMachine\Root. Thumbprint: $($cert.Thumbprint)"
    }
    else {
        $store.Add($cert)
        Write-Host "Root CA installed to LocalMachine\Root. Thumbprint: $($cert.Thumbprint)"
    }
}
finally {
    $store.Close()
}
