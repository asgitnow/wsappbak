# WSAppBak — Windows Store App Backup & Patch Tool

WSAppBak is a WinUI 3 desktop application for extracting installed Windows App (MSIX/APPX) packages, processing package files, and producing re-signed output packages.

中文文档: [README.zh-CN.md](README.zh-CN.md)

## Improvements

### 1. Certificate reuse

The original tool generated a new certificate with `MakeCert.exe` on every backup, so users had to install a new `.cer` file each time. This version:

- **Root CA**: created on first run with the code-signing EKU (`1.3.6.1.5.5.7.3.3`). Installed into `LocalMachine\Root`.
- **Leaf certificate**: issued by the root CA, with its subject automatically set to the manifest Publisher so APPX signature validation succeeds. Created/reused on each signing operation.
- **Passwordless PFX**.
- Everything is stored under `%LOCALAPPDATA%\WSAppBak\` — no manual certificate management.

### 2. Unified package pipeline

The original tool supported installed applications only. All of the following inputs now go through the same processing pipeline:

| Input | Handling |
|-------|----------|
| Installed app | Metadata read from `PackageManager` + `Package.Id`; the original directory is packed with MakeAppx |
| Installed GDK game (auto-detected) | Protected `.exe` files extracted via package identity, manifest sanitized, then repacked |
| `.appx` / `.msix` file | Extracted with `ZipFile`, then repacked |
| `.appxbundle` / `.msixbundle` | Unpacked → architecture matched via `RuntimeInformation.ProcessArchitecture` → inner MSIX extracted → repacked |
| Folder containing `AppxManifest.xml` | Used directly → repacked |
| `.msixvc` file (MSIXVC / MSIXVC2) | Container decrypted via online CIK fetch from your account + XvdTool, manifest sanitized, then repacked |

### 2.1 GDK / MSIXVC repack support

- **Installed GDK games** are auto-detected: all `*.exe` are extracted via package identity, other files are copied as-is, then repacked after manifest sanitization so the package runs offline.
- **Offline `.msixvc`** fetches the content key (CIK) online for the current account, cached permanently by key ID under `%LOCALAPPDATA%\WSAppBak\CikCache\Cik\`; a fresh device token is fetched per request. If the container is not the current Store version (no key issued / key ID mismatch), the app tells you to obtain the latest file.
- **MSIXVC2** shares the `.msixvc` extension but uses a ZIP container with `XboxPackage.cbor`. It is auto-detected and unpacked with `XvdTool.Streaming` v2.0.1 (`msixvc2 info` / `msixvc2 extract`), with the CIK fetched by `ContentId` and cached under `%LOCALAPPDATA%\WSAppBak\CikCache\Cik2\`.
- Manifest edits are minimal string-level replacements (namespace prefixes and comments preserved).
- Note: some games run normally after repacking, while titles coupled to Xbox services may still misbehave and need individual fixes. Packaging large games requires large disk space and memory.

### 3. Unpackaged WinUI execution

The original required MSIX packaging to run (Visual Studio `DesktopBridge` targets). This version:

- Initializes the Windows App Runtime with `Bootstrap.Initialize(0x20007)` + `ComWrappersSupport.InitializeComWrappers()`
- Builds and runs directly with `dotnet build /p:Platform=x64`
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
# First time: fetch the GDK/MSIXVC helper tools (StoreKeys.Cli + XvdTool.Streaming)
PowerShell -File WSAppBak\fetch-gdktools.ps1

dotnet restore WSAppBak\WSAppBak\WSAppBak.csproj
dotnet build WSAppBak\WSAppBak\WSAppBak.csproj /p:Platform=x64
```

Output: `bin\x64\Debug\net11.0-windows10.0.19041.0\WSAppBak.exe`

## Unit tests

```powershell
dotnet run --project tests\WSAppBak.Tests\WSAppBak.Tests.csproj
```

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

GDK / MSIXVC helper tools (downloaded by `WSAppBak\fetch-gdktools.ps1`, not committed):

- [rtm516/StoreKeys](https://github.com/rtm516/StoreKeys) — online content key (CIK) fetch from your Microsoft account (GPL-3.0)
- [LukeFZ/XvdTool.Streaming](https://github.com/LukeFZ/XvdTool.Streaming) — XVD / MSIXVC container decryption and extraction (based on [emoose/xvdtool](https://github.com/emoose/xvdtool))

## Tech stack

- WinUI 3 (Windows App SDK 2.7.2)
- .NET 11
- WSTools: MakeAppx.exe / SignTool.exe (from Windows SDK BuildTools 10.0.26100.9457)
- Certificates: `System.Security.Cryptography.X509Certificates`

## Todo

- Add multilingual support
- Add multiple output file format support
