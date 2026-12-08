# WSAppBak — Windows Store App Backup & Patch Tool

English: [README.md](README.md)

WSAppBak 是 WinUI 3 桌面程序，用于提取已安装的 Windows App (MSIX/APPX) 包、处理包文件，并产出重新签名的输出包。

## 改进

### 1. 证书复用
原版每次备份调用 `MakeCert.exe` 生成新证书，用户需反复安装 `.cer` 文件。改进：

- **根证书（CA）**：首次运行自动创建，带代码签名 EKU（`1.3.6.1.5.5.7.3.3`）。安装到 安装到 `LocalMachine\Root`。
- **叶证书**：由根CA签发，主题自动设为 manifest 的 Publisher（与 APPX 签名验证一致）。每次签名自动创建/复用。
- **PFX 无密码**。
- 存储在 `%LOCALAPPDATA%\WSAppBak\`，无需手动管理。

### 2. 统一包处理链路
原版仅支持**已安装应用**。改进后支持多种输入走同一处理管道：

| 输入 | 方式 |
|------|------|
| 已安装应用 | 从 `PackageManager` + `Package.Id` 读取元数据，MakeAppx 直接打包原始目录 |
| `.appx/.msix` 文件 | ZipFile 解压到工作目录 → 打包 |
| `.appxbundle/.msixbundle` | 解包 → 按 `RuntimeInformation.ProcessArchitecture` 匹配架构 → 提取内层 msix → 打包 |
| 文件夹（含 AppxManifest.xml） | 直接引用 → 打包 |

> **`.msixvc` / `.xvc` 暂时不受支持**

### 3. WinUI 解包运行
原版需打包为 MSIX 才能运行（依赖 Visual Studio 的 `DesktopBridge` targets）。改进后：

- `Bootstrap.Initialize(0x10008)` + `ComWrappersSupport.InitializeComWrappers()` 初始化 Windows App Runtime
- 通过 `dotnet build /p:Platform=x64 /p:RuntimeIdentifier=win10-x64` 直接编译运行
- 无需 Visual Studio，无 MSIX 打包约束

### 4. CLI 调试模式
添加 `--cli` 命令行模式，可脱离 GUI 运行完整处理管道，也便于 Agent 调用：

```powershell
WSAppBak.exe --cli --installed "AppName" --output "C:\out"
WSAppBak.exe --cli --file "C:\path\package.msix" --output "C:\out"
WSAppBak.exe --cli --file "C:\path\bundle.msixbundle" --output "C:\out"
WSAppBak.exe --cli --folder "C:\path\manifest-folder" --output "C:\out"
```

### 5. 签名证书自动匹配
签名证书的主题（Subject）必须与 APPX manifest 的 `<Identity Publisher="...">` 一致。代码自动从 manifest 读取 Publisher 并设为叶证书主题，签名一次通过。

根CA也带代码签名 EKU，否则信任链断开导致安装失败（`0x800B010A`）。



### 6. Bundle 架构感知
对 `.msixbundle`/`.appxbundle`，自动检测本机 CPU 架构（`RuntimeInformation.ProcessArchitecture` → x64/arm64/x86）并提取匹配的内层 msix。



## 构建

```powershell
dotnet restore WSAppBak\WSAppBak\WSAppBak.csproj
dotnet build WSAppBak\WSAppBak\WSAppBak.csproj /p:Platform=x64 /p:RuntimeIdentifier=win10-x64
```

输出：`bin\x64\Debug\net6.0-windows10.0.19041.0\win10-x64\WSAppBak.exe`

## 部署已签名包

```powershell
# 首次：以管理员身份将根CA安装到系统信任存储
PowerShell -File WSAppBak\install-rootca.ps1

# 安装 APPX
Add-AppxPackage path\to\output.appx

#或者直接使用 GUI
```

## 致谢

本项目修改自 [MadCkull/WSAppBak: A WinUi based tool to crack Windows Applications](https://github.com/MadCkull/WSAppBak)

## 技术栈

- WinUI 3 (Windows App SDK 1.8)
- .NET 6.0
- WSTools: MakeAppx.exe / SignTool.exe / MakeCert.exe / Pvk2Pfx.exe
- 证书：`System.Security.Cryptography.X509Certificates`

## Todo

- 增加自定义输出位置支持
- 更新依赖，从基于已停止支持的 .NET 6.0 开发的原项目迁移到 .NET 11
- 增加多语言支持
- 增加`.msixvc` / `.xvc` 格式的自动解密后重打包支持（需微软账户有对应游戏）