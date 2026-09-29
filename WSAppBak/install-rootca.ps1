# 以管理员身份运行，将 WSAppBak 根证书安装到 LocalMachine\Root
# APPX 部署需要此信任级别
#
# 密码必须为空：CertificateService 以 X509ContentType.Pfx + "" 导出根证书 PFX，
# 传入其它密码会抛「指定的网络密码不正确」。
$ErrorActionPreference = 'Stop'

$certPath = "$env:LOCALAPPDATA\WSAppBak\WSAppBak_RootCA.pfx"

if (-not (Test-Path $certPath)) {
    Write-Host "Certificate not found at $certPath. Run WSAppBak once first to generate it."
    exit 1
}

$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($certPath, "")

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
