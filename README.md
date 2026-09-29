# WSAppBak — Windows Store App Backup & Patch Tool

WSAppBak 是 WinUI 3 桌面程序，用于提取已安装的 Windows App (MSIX/APPX) 包、处理包文件，并产出重新签名的输出包。

## 改进（相较于原版）

### 1. 证书复用架构（根CA + 叶证书）
原版每次备份调用 `MakeCert.exe` 生成新证书，用户需反复安装 `.cer` 文件。改进：

- **根证书（CA）**：首次运行自动创建，带代码签名 EKU（`1.3.6.1.5.5.7.3.3`）。自动安装到 `CurrentUser\Root`。
- **叶证书**：由根CA签发，主题自动设为 manifest 的 Publisher（与 APPX 签名验证一致）。每次签名自动创建/复用。
- **PFX 无密码**（与原版 `MakeCert.exe` + `Pvk2Pfx.exe` 行为一致）。
- 存储在 `%LOCALAPPDATA%\WSAppBak\`，无需用户手动管理。

### 2. 统一包处理链路
原版仅支持**已安装应用**。改进后支持多种输入走同一处理管道：

| 输入 | 方式 |
|------|------|
| 已安装应用 | 从 `PackageManager` + `Package.Id` 读取元数据，MakeAppx 直接打包原始目录 |
| `.appx/.msix` 文件 | ZipFile 解压到工作目录 → 打包 |
| `.appxbundle/.msixbundle` | 解包 → 按 `RuntimeInformation.ProcessArchitecture` 匹配架构 → 提取内层 msix → 打包 |
| 文件夹（含 AppxManifest.xml） | 直接引用 → 打包 |

> **`.msixvc` / `.xvc` 不受支持**：这是微软商店游戏交付用的 XVD 容器（头部 0x200 处有 `msft-xvd` 签名），
> 非 ZIP 结构，数据区由商店许可体系加密，无法离线解包。工具会给出明确诊断而非崩溃；
> 请通过商店/Xbox app 安装后用「已安装应用」模式备份。

### 3. WinUI 解包运行
原版需打包为 MSIX 才能运行（依赖 Visual Studio 的 `DesktopBridge` targets）。改进后：

- `Bootstrap.Initialize(0x10008)` + `ComWrappersSupport.InitializeComWrappers()` 初始化 Windows App Runtime
- 通过 `dotnet build /p:Platform=x64 /p:RuntimeIdentifier=win10-x64` 直接编译运行
- 无需 Visual Studio，无 MSIX 打包约束

### 4. CLI 调试模式
添加 `--cli` 命令行模式，可脱离 GUI 运行完整处理管道：

```powershell
WSAppBak.exe --cli --installed "AppName" --output "C:\out"
WSAppBak.exe --cli --file "C:\path\package.msix" --output "C:\out"
WSAppBak.exe --cli --file "C:\path\bundle.msixbundle" --output "C:\out"
WSAppBak.exe --cli --folder "C:\path\manifest-folder" --output "C:\out"
```

### 5. 签名证书自动匹配
签名证书的主题（Subject）必须与 APPX manifest 的 `<Identity Publisher="...">` 一致。代码自动从 manifest 读取 Publisher 并设为叶证书主题，签名一次通过。

根CA也带代码签名 EKU，否则信任链断开导致安装失败（`0x800B010A`）。

### 6. 根CA部署
根CA自动尝试安装到 `LocalMachine\Root`。若用户非管理员则静默跳过，可用提供的 [`WSAppBak/install-rootca.ps1`](WSAppBak/install-rootca.ps1)（以管理员身份运行）手动安装。

### 7. Bundle 架构感知
对 `.msixbundle`/`.appxbundle`，自动检测本机 CPU 架构（`RuntimeInformation.ProcessArchitecture` → x64/arm64/x86）并提取匹配的内层 msix。

## 📖 文档

| 文档 | 用途 |
|---|---|
| [`WSAppBak/XBOX-REPACK-PLAYBOOK.md`](WSAppBak/XBOX-REPACK-PLAYBOOK.md) | **重打包 Xbox / 商店游戏的操作手册**：分类判断能不能做、清单体检、明文提取、安装验证、错误码速查、不可行边界 |
| [`WSAppBak/WSAppBak-END-TO-END.md`](WSAppBak/WSAppBak-END-TO-END.md) | 完整复盘：GDK/MSIXVC 提取原理（`Invoke-CommandInDesktopPackage`）+ Stardew 重打包的 8 个坑 |
| [`WSAppBak/STARDEW-PACKAGING-ANALYSIS.md`](WSAppBak/STARDEW-PACKAGING-ANALYSIS.md) | 单案例技术记录：错误码原文、schema 依据、时间戳证据 |
| [`WSAppBak/KNOWHOW.md`](WSAppBak/KNOWHOW.md) | 方法论沉淀与踩坑记录 |

> ⚠️ **重打包商店游戏时最容易踩的坑**：清单里的 `Identity Name` 不改，
> `PackageFullName` 就和已装包撞车，部署会复用旧的（可能是许可门控的）payload，
> **安装报成功、日志零错误，但启动报"不支持的 16 位应用程序"**。
> 详见手册 §5.3。

## 构建

```powershell
dotnet build WSAppBak\WSAppBak.csproj /p:Platform=x64 /p:RuntimeIdentifier=win10-x64
```

输出：`bin\x64\Debug\net6.0-windows10.0.19041.0\win10-x64\WSAppBak.exe`

## 部署已签名包

```powershell
# 首次：以管理员身份将根CA安装到系统信任存储
PowerShell -File WSAppBak\install-rootca.ps1

# 安装 APPX
Add-AppxPackage path\to\output.appx
```

## 技术栈

- WinUI 3 (Windows App SDK 1.8)
- .NET 6.0
- WSTools: MakeAppx.exe / SignTool.exe / MakeCert.exe / Pvk2Pfx.exe
- 证书：`System.Security.Cryptography.X509Certificates`