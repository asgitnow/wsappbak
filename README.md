# WSAppBak — Windows Store App Backup & Patch Tool

WSAppBak is a WinUI 3 desktop application for extracting installed Windows App (MSIX/APPX) packages, processing package files, and producing re-signed output packages.

中文文档: [README.zh-CN.md](README.zh-CN.md)

## Improvements

### 1. Certificate reuse

The original tool generated a new certificate with `MakeCert.exe` on every backup, so users had to install a new `.cer` file each time. This version:

- **Root CA**: created on first run with the code-signing EKU (`1.3.6.1.5.5.7.3.3`). Installed into `LocalMachine\Root`.
- **Leaf certificate**: issued by the root CA, with its subject automatically set to the manifest Publisher so APPX signature validation succeeds. Created/reused on each signing operation.
- **Passwordless PFX**, matching the original `MakeCert.exe` + `Pvk2Pfx.exe` behavior.
- Everything is stored under `%LOCALAPPDATA%\WSAppBak\` — no manual certificate management.

### 2. Unified package pipeline

The original tool supported installed applications only. All of the following inputs now go through the same processing pipeline:

| Input | Handling |
|-------|----------|
| Installed app | Metadata read from `PackageManager` + `Package.Id`; the original directory is packed with MakeAppx |
| `.appx` / `.msix` file | Extracted with `ZipFile`, then repacked |
| `.appxbundle` / `.msixbundle` | Unpacked → architecture matched via `RuntimeInformation.ProcessArchitecture` → inner MSIX extracted → repacked |
| Folder containing `AppxManifest.xml` | Used directly → repacked |

> **`.msixvc` / `.xvc` are not supported yet.**

### 3. Unpackaged WinUI execution

The original required MSIX packaging to run (Visual Studio `DesktopBridge` targets). This version:

- Initializes the Windows App Runtime with `Bootstrap.Initialize(0x10008)` + `ComWrappersSupport.InitializeComWrappers()`
- Builds and runs directly with `dotnet build /p:Platform=x64 /p:RuntimeIdentifier=win10-x64`
- No Visual Studio and no MSIX packaging constraint

### 4. CLI debug mode

`--cli` runs the full pipeline without the GUI (also convenient for agents):

```powershell
WSAppBak.exe --cli --installed "AppName" --output "C:\out"
WSAppBak.exe --cli --file "C:\path\package.msix" --output "C:\out"
WSAppBak.exe --cli --file "C:\path\bundle.msixbundle" --output "C:\out"
WSAppBak.exe --cli --folder "C:\path\manifest-folder" --output "C:\out"
```

### 5. Signing certificate auto-match

The signing certificate subject must match `<Identity Publisher="...">` in the APPX manifest. The publisher is read from the manifest and used as the leaf certificate subject, so signing succeeds in one pass.

The root CA also carries the code-signing EKU; otherwise the trust chain breaks and installation fails with `0x800B010A`.

### 6. Bundle architecture awareness

For `.msixbundle` / `.appxbundle`, the tool detects the local CPU architecture (`RuntimeInformation.ProcessArchitecture` → x64/arm64/x86) and extracts the matching inner MSIX.

## Build

```powershell
dotnet restore WSAppBak\WSAppBak\WSAppBak.csproj
dotnet build WSAppBak\WSAppBak\WSAppBak.csproj /p:Platform=x64 /p:RuntimeIdentifier=win10-x64
```

Output: `bin\x64\Debug\net6.0-windows10.0.19041.0\win10-x64\WSAppBak.exe`

## Deploy the signed package

```powershell
# First time: install the root CA into the machine trust store (elevated)
PowerShell -File WSAppBak\install-rootca.ps1

# Install the APPX
Add-AppxPackage path\to\output.appx

# Or just use the GUI
```

## Credits

This project is a modified version of [MadCkull/WSAppBak: A WinUi based tool to crack Windows Applications](https://github.com/MadCkull/WSAppBak).

## Tech stack

- WinUI 3 (Windows App SDK 1.8)
- .NET 6.0
- WSTools: MakeAppx.exe / SignTool.exe / MakeCert.exe / Pvk2Pfx.exe
- Certificates: `System.Security.Cryptography.X509Certificates`

## Todo

- Add custom output location support
- Update dependencies: migrate from the discontinued .NET 6.0 base to .NET 11
- Add multilingual support
- Add automatic decryption and repackaging support for `.msixvc` / `.xvc` (requires a Microsoft account that owns the game)
