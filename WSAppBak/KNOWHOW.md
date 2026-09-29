# WSAppBak 改进开发 Know-How

> **要重打包一个 Xbox / 商店游戏，从这里开始：**
> [XBOX-REPACK-PLAYBOOK.md](XBOX-REPACK-PLAYBOOK.md) —— 操作手册（分类判断、清单体检、
> 提取明文、安装验证、错误码速查表、不可行边界）。
>
> 原理与完整复盘见 [WSAppBak-END-TO-END.md](WSAppBak-END-TO-END.md)：
> GDK/MSIXVC 提取原理（`Invoke-CommandInDesktopPackage`）+ 8 个坑的完整经过。
>
> 单个案例的技术记录见 [STARDEW-PACKAGING-ANALYSIS.md](STARDEW-PACKAGING-ANALYSIS.md)。

## 有效方法论（经纠正）

### 1. 事件日志是第一现场
遇到 `SignerSign()` 报 `0x8007000B` 后，**不要猜**错误原因。先查事件查看器：

```
Microsoft-Windows-AppxPackaging/Operational → 事件 ID 150
```

日志直接给出精确失败原因："manifest 发布者名称必须与签名证书的使用者名称匹配"。比分析代码快 100 倍。

**教训：** 浪费了 3+ 小时猜证书格式问题，实际一条日志解决。

### 2. 对原版做 diff，不要重新发明
原版代码用 `MakeCert.exe -n "{Publisher}"` 创建证书。我们重构后发现签名失败时，**应当先对照原版的行为差异**，而不是从零猜方案。

原版 SignTool 调用：
```
signtool sign -fd SHA256 -a -f "{pfxPath}" "{appxPath}"
```
- 无 `-p` 密码（PFX 无密码）
- 带 `-a` 自动选证书

我们的调用一开始加 `-p` 和去掉 `-a` 导致无效差异。

### 3. 用 git worktree 做对照实验
`git worktree add --detach <path> <commit>` 可以在独立目录检出历史版本，**不影响当前工作区**。适合前后行为对比。

### 4. 事件日志搜索技巧
- `Get-WinEvent -ListLog "*Appx*"` 列出相关日志
- `Microsoft-Windows-AppxPackaging/Operational` 是 APPX 签名错误的第一来源
- 无 Application Error 事件不代表没有错误——APPX COM 组件的错误走独立通道
- 检查 `Microsoft-Windows-AppXDeployment/Operational` 可获安装部署错误

### 5. CLI 模式是核心调试工具
在 Program.cs 中加 `--cli` 模式，可以直接运行处理管道而不依赖 WinUI GUI。配置：
- `--file <path>` — 处理 `.appx/.msix` 文件（自动解压 `.msixbundle`/`.appxbundle`）
- `--installed <name>` — 处理已安装应用
- `--folder <path>` — 处理文件夹
- `--output <path>` — 输出目录

这让完整管道测试从"点 GUI → 看 InfoBar"变成命令行可复现的流程。

### 6. 不要绕开问题
签名失败时多个错误尝试（换 SignTool 版本、换证书格式、跳过签名）都走偏了。**正确做法：** 找到事件日志 → 读精确错误 → 修复。

### 7. APPX 签名证书的三个硬约束
APPX 签名对证书有严格验证，缺一不可：

| 约束 | 现象（事件日志） | 原因 |
|------|------------------|------|
| 证书主题 = manifest Publisher | 0x8007000B: "发布者名称必须与签名证书的使用者名称匹配" | 签名时验证主题与 manifest 的 `<Identity Publisher>` 一致性 |
| 根/叶证书必须有代码签名 EKU | 0x800B010A: "根证书不受信任" | 信任链要求所有证书的 EKU 包含 `1.3.6.1.5.5.7.3.3` |
| 根证书必须在 LocalMachine\Root | 安装时报 0x800B010A | APPX 部署层检查 LocalMachine 的受信任根，仅 CurrentUser 不够 |

### 8. `-a` 在多证书环境下的陷阱
`Signtool sign -a`（自动选最佳证书）在有根CA（也加了代码签名EKU）和叶证书同时存在时，**可能选中根CA**。结果签名验证链异常（根CA签根CA）。  
**修复：** 去掉 `-a`，直接用 `-f` 指定叶证书 PFX。

### 9. PFX 密码一致性
.NET 的 `X509Certificate2.Export(Pfx, password)` 与 `new X509Certificate2(path, password)` 的密码必须完全一致。若导出用 `""`（空），加载也应用 `""`。

### 10. StorageFolder 无法读取保护目录
`StorageFolder.GetFolderFromPathAsync("C:\\Program Files\\WindowsApps\\...")` 在解包应用下会挂起。该路径对解包应用不可访问。**已安装应用的元数据改从 `Package.Id` API 读取**，打包直接用原始路径传给 MakeAppx。

### 11. .msixvc 是 XVD 容器，不是 ZIP
`.msixvc`（微软商店/Game Pass 游戏交付包）头部 0x200 处有明文签名 `msft-xvd`，其余内容**全加密**：
全文件扫不到 `PK\x03\x04`，`MZ` 命中数恰好等于随机噪声期望（字节数/65536），无可读字符串。
数据密钥绑定商店许可体系，文件内不含可用密钥，**离线无法解包**。
诊断要点：先查文件 magic，别把所有"包文件"都当 ZIP 喂给 `ZipFile.OpenRead`。
`PackageSource.FromPackageFileAsync` 现在对 `.msixvc/.xvc` 检测 XVD 签名后给出明确错误；
CLI 各步骤经 `RunStepSafeAsync` 包装，异常输出 `[CLI] FAILED:` 而非进程崩溃。

### 12. XVC 游戏安装后也读不出来：gameflt 过滤驱动
MSIXVC 通过 `Add-AppxPackage`（需 GamingServices 运行）能正常安装（实测 Undertale 1.1.0.0 x86，
SignatureKind=Store，Status=Ok）。安装后 `InstallLocation`（WindowsApps 下）含 appxmanifest.xml、
图标、gamelaunchhelper.exe 和游戏本体（UNDERTALE.exe 128MB，GameMaker 单文件）。
但**游戏本体文件被 `gameflt` 过滤驱动（fltmc filters 可见，altitude 189850）拦截**：
- ACL 显示 `BUILTIN\Users:(R)` / `Administrators:(F)`，看似可读，实际任何进程 OpenRead 都 ACCESS DENIED；
- **提权后（IsAdmin=True）同样被拒**——拦截在文件系统之上，与 ACL 无关；
- 同目录的小文件（manifest、图标）可正常读，MakeAppx 能枚举全部文件但打包到读取游戏本体时报 0x80070005。
结论：XVC 内容的解密视图只授予持许可的游戏进程（经 gamelaunchhelper 启动），
不存在合法的文件级复制路径。WSAppBak 对这类应用的重打包无法完成，属设计使然而非工具缺陷。
判别方法：`fltmc filters` 看 gameflt 是否附加 + 对照同目录可读/不可读文件的 ACL。

## 本机环境要求
- Windows 10/11 需安装 Windows App Runtime 框架（解包模式需要）
- `dotnet build /p:Platform=x64 /p:RuntimeIdentifier=win10-x64`
- 需要 WSTools（MakeAppx.exe / SignTool.exe），已包含在项目中

## 关键技术决策
- 证书复用：根CA + 叶证书架构。根CA首次创建自动安装到 `CurrentUser\Root`（LocalMachine\Root 需 admin，提供 `install-rootca.ps1`）
- 统一包源：InstalledApp/File/Folder/Bundle 归一为 `PackageSource`
- 签名证书主题 = manifest Publisher，否则 Signtool 拒绝
- 包管理 API 代替文件 I/O：`Package.Id` 取元数据，避免访问受保护目录
- Bundle 架构感知：`RuntimeInformation.ProcessArchitecture` 匹配内层 msix