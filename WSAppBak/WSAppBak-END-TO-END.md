# 从一个加密的游戏目录，到可以正常游玩的重打包

> 一份完整的实战复盘：GDK/MSIXVC 内容的提取原理 + WSAppBak 重打包 Stardew Valley 的 8 个坑
>
> 日期：2026-09-27 ~ 09-29
> 规模：3829 个文件 / 695 MB / 两台工具链（MCLauncher 原理 + WSAppBak）
> 配套技术文档：[STARDEW-PACKAGING-ANALYSIS.md](STARDEW-PACKAGING-ANALYSIS.md)

---

## 〇、先看完整链路

这张图是全文的骨架，后面每一节都在展开其中一段：

```
  D:\game\Stardew Valley\Content          Store 门控的暂存目录
  （Stardew Valley.exe / createdump.exe 读不了）
        │
        │  ① 原理：Invoke-CommandInDesktopPackage
        │     以包身份 + 有效许可启动进程，OS 透明解密
        ▼
  pkgcopy_<guid>.exe                      明文，SHA256 2b8bc39e…bd7f1
        │
        ▼
  D:\extracted\                           本次打包的输入（3829 文件 / 695 MB）
        │
        │  ② MakeAppx pack  →  ③ SignTool sign
        │     坑 5.4 清清单   │     坑 5.6 前必须改 Identity
        ▼
  extracted_test.appx                     492 MB，Developer 签名
        │
        │  ④ Add-AppxPackage（装到 D:）
        ▼
  D:\WindowsApps\ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e
        │
        │  坑 5.7 入口原本是 GDK 许可启动器，自签下 0x87E50039
        ▼
  开始菜单可启动，可游玩
```

**一句话概括原理（第二节展开）：借用操作系统的包身份来做"解密"，而不是自己解密。**
你不需要 MSIXVC 的密钥，只需要一个被系统认可的、能以该包身份运行的进程。

---

## 一、起点：所谓"游戏文件夹权限问题"

最初的困惑来自一个看起来自相矛盾的现象：

```
UNDERTALE\Content\UNDERTALE.exe      128,065,024 字节   读不了（ERROR_ACCESS_DENIED）
UNDERTALE\Content\gamelaunchhelper.exe   100,848 字节   可读
UNDERTALE\Content\appxmanifest.xml        2,176 字节   可读
```

而且 ACL 看起来完全正常——DACL 里明确给了：

```
BUILTIN\Users                              ReadAndExecute
APPLICATION PACKAGE AUTHORITY\ALL APPLICATION PACKAGES   ReadAndExecute
NT AUTHORITY\SYSTEM                        FullControl
```

**权限位给了读，拒绝却依然发生 → 拒绝发生在 DACL 之上。**

这排除了"权限不够"这个解释，指向一个更靠下的层：**加密**。
普通进程的 `File.Copy` / `CopyFileW` 拷出来仍然是密文，运行时会报：

```
Invalid 16-bit application
或 SmartScreen: this app can't run on your PC
```

`8-4Ltd.Undertale-Windows10_1.1.0.0_x86__c74r4999cqbdr` 的清单里写着：

```xml
<rescap:Capability Name="appLicensing" />
```

这就是 **MSIXVC / GDK 应用的 app-licensing 门控**：Store 部署时为该用户安装解密密钥，
而解密能力**只对拥有该包身份（package identity）的进程透明生效**。

**结论：不存在合法的文件级复制路径。** 只能让一个在包沙箱内部运行的进程去读它。

顺带记录两个后面会反复用到的坑：

**坑 A：PFN 不能用 manifest 推算。**

```
manifest Publisher = CN=A5790400-8451-4654-824A-5096FC7E7F09
  → 推算出  8-4Ltd.Undertale-Windows10_A579040084514654824A5096FC7E7F09   ✗
Get-AppxPackage 实际
  → 8-4Ltd.Undertale-Windows10_c74r4999cqbdr                             ✓
```

经 Partner Center 发布的 Store 包，系统会分配自己的 publisher id，
跟清单里的 `CN=<guid>` 毫无关系。**唯一可靠来源是问系统。**

**坑 B：安装位置可能是 reparse point。**

```
C:\Program Files\WindowsApps\8-4Ltd.Undertale-Windows10_1.1.0.0_x86__c74r4999cqbdr
        ↓ GetFinalPathNameByHandle
D:\game\UNDERTALE\Content          ← 同一个目录（Store 安装盘设成了 D:）
```

所以用户给你的路径往往**就是**已注册安装位置的真身，只有一份拷贝。
这也正是 MCLauncher 要跑 `LinkResolver.Resolve()` 的原因。

---

## 二、原理：MCLauncher 怎么把加密的 GDK 内容取出来

分析对象是 [`MCMrARM/mc-w10-version-launcher`](https://github.com/MCMrARM/mc-w10-version-launcher)（MCLauncher），
本机副本在 `D:\wsapp\gamepoc\mc-w10-version-launcher`。
它要解决的问题是：让多个版本的 Minecraft: Bedrock **并存**，而不是装一个卸一个。

### 2.1 UWP 时代很简单

老版本的 Minecraft 用普通 UWP `.appx` 分发，解包就是一行：

```csharp
ZipFile.ExtractToDirectory(filePath, directory);
File.Delete(Path.Combine(directory, "AppxSignature.p7x"));
```

### 2.2 GDK 时代的两条障碍

1.16.210.05 之后改用 **MSIXVC**（加密 MSIX 容器），由系统 stage 到 `C:\XboxGames\<游戏名>`。
MCLauncher 的代码注释写得很直白：

```csharp
// XVC are encrypted containers, I don't currently know of any way to extract them to an arbitrary directory
// For now we just stage the package in XboxGames, and then move the files to the launcher data directory
```

于是有两条独立的障碍：

| # | 障碍 | 性质 |
|---|------|------|
| 1 | **MSIXVC 无法用任何解压 API 直接解到任意目录** | 格式层。必须走 `PackageManager.StagePackageAsync()`，让部署引擎解密并展开到它自己认定的位置。应用层拿不到"边解边写"的能力。 |
| 2 | **exe 本身在磁盘上是加密的** | 授权层。就算 stage 出来了，**非包身份**进程的 `File.Copy` / `CopyFileW` 拷出来仍是密文。代码里写着 `//Minecraft.Windows.exe can't be copied directly due to permissions`。 |

**注意这两条是不同层面的问题。** 第一条可以绕过（让系统解到它自己的位置，再搬），
第二条才是真正的墙。

### 2.3 核心：`Invoke-CommandInDesktopPackage`

整套方案的心脏是这个 API。它来自 Desktop Bridge
（`Microsoft.Windows.ApplicationModel.Desktop`，也就是 Debug Manager 的 CLI 形态），作用是：

> 让指定的 **exe 在指定包的身份/沙箱上下文内启动**，从而继承该包的身份、SACL 与加密能力。

关键点：**它只给"身份"，不做许可握手。** 这两者的区别是后面所有结论的根源。

MCLauncher 通过拼一条 PowerShell 命令来调用它：

```csharp
var command = $@"Invoke-CommandInDesktopPackage `
            -PackageFamilyName ""{versionEntry.GamePackageFamily}"" `
            -App Game `
            -Command \""{helperPath}\"" `
            -Args '\""{exeSrcPath}\"" \""{exeTmpPath}\"" \""{decryptHelperLogFile}\"" \""{donePath}\""'";
```

`-App Game` 指定清单里的应用条目（`Application/@Id`，逐包不同：Minecraft 是 `Game`、
UNDERTALE 是 `App`、Stardew 也是 `Game` —— **必须从清单读，不能硬编码**）。

于是**包外无法读取的加密 exe，在包内进程眼里就是明文**。

### 2.4 `GDKDecryptHelper`：一次 `CopyFileW`

助手本身朴素到有点可笑：

```cpp
wchar_t* exeSrcPath = __wargv[1];
wchar_t* exeDstPath = __wargv[2];
wchar_t* logFile    = __wargv[3];
wchar_t* doneFile   = __wargv[4];

if (CopyFileW(exeSrcPath, exeDstPath, 0) == 0) {
    return error(log, "Failed to copy exe to temporary file", doneFile);
}
log << "Successfully copied exe to specified destination path" << std::endl;
std::wofstream done(doneFile);  // 成功也写 done
```

**代码里没有任何解密算法。** 因为执行者已经在包内，权限和加密都由 OS 透明处理了。

这是整个方案最值得学的一点：**不要自己解密，去借系统的解密。**

### 2.5 完整流程

```
   .msixvc 文件
        │  ① PackageManager.StagePackageAsync()   ← 唯一能让系统解密展开的途径
        ▼
   C:\XboxGames\<Minecraft>            ← 目录明文，但 exe 是密文
        │  ② FindPackages → InstalledLocation
        │     LinkResolver.Resolve()   ← 解 junction / reparse point
        │  ③ Invoke-CommandInDesktopPackage（以包身份）
        │     GDKDecryptHelper.exe  CopyFileW(src → tmp)
        ▼
   %TEMP%\Minecraft.Windows_<guid>.exe   ← 已解密的明文 exe
        │  ④ Directory.Move（同卷）/ RecursiveCopyDirectory（跨卷，跳过 exe）
        ▼
   <launcher 目录>\  （普通文件已就位，exe 仍是密文占位）
        │  ⑤ File.Delete + File.Move(tmp → <launcher 目录>\Minecraft.Windows.exe)
        │  ⑥ RemovePackageAsync 清掉 XboxGames 暂存
        ▼
   （之后启动时再 RegisterPackageAsync 注册成开发模式应用）
```

**同卷 vs 跨卷**是唯一的分支，原因是 `Directory.Move` 在同一卷内只是改目录项（瞬时完成），
跨卷必须逐文件拷贝：

- **同卷**：`Directory.Move(installPath, directory)` 一把梭。副作用是 exe 也被带过去了，但那是**密文** —— 交给第 ⑤ 步处理。
- **跨卷**：`RecursiveCopyDirectory` 递归遍历，把 exe 放进 `skip` 集合：

```csharp
foreach (var source in Directory.EnumerateFiles(from)) {
    if (skip.Contains(source)) continue;
    File.Copy(source, destination);
}
```

跳过原因就是那句注释：文件虽然已在 `installPath` 目录里，但由**非包身份**进程去读它，
Windows 会拒绝。**exe 只能走第 ③ 步那条"包内读、写到包外"的路。**

第 ⑤ 步的 `File.Delete` 是必须的——同卷分支已经把一个同名密文 exe 带过来了。

### 2.6 几个实现细节（都是踩出来的）

**① `LinkResolver` 解 reparse point 的经典两步：**

```csharp
CreateFile(directory, 0, fileShareAll, IntPtr.Zero, openExisting,
           fileFlagBackupSemantics, IntPtr.Zero);
GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
return raw.StartsWith(@"\\?\") ? raw.Substring(4) : raw;
```

- `FILE_FLAG_BACKUP_SEMANTICS (0x02000000)` 是打开**目录**句柄的必要条件；
- `desiredAccess = 0` 表示只要路径信息、不要读权限，避免权限不足直接失败；
- 拿到的是 `\\?\C:\...` 长路径前缀，要剥掉才能给后续 Win32 调用用。

**② 每次用全新 GUID 作为临时文件名**，避免读到上一次失败安装残留的半截文件。
且临时文件**以 `.exe` 结尾**，让落点本身就是完整可执行文件形态。

**③ 失败判定靠轮询，不靠退出码：**

```csharp
//We can't block on the outcome of Invoke-CommandInDesktopPackage, so we have to poll for the file
for (int i = 0; i < 300 && !File.Exists(donePath); i++) {
    await Task.Delay(100);   // 30 秒上限
}
```

因为包内进程的完成与外层 PowerShell 进程的退出**不是同步的**。
配套技巧：`error()` 分支**也创建 done 文件**，这样能靠"done 存在但目标 exe 不存在"
区分成功与失败，而不用白等满 30 秒。

**④ `GetTempPathW` + `GetTempFileNameW` 实际上是死代码**——创建了一个从未使用的空临时文件，
真正的落点是 `CopyFileW` 的第二个参数。日志文案也因此有点误导。

**⑤ 引号语义**：Appx cmdlet 把 `Command + Args` 原样拼成 `CreateProcess` 的命令行，
交给 CRT 的 argv 解析器，所以 `-Args` 里**直接用双引号包裹即可**，
不必套 MCLauncher 那套 `\"`（那反而是歪打正着）。

**⑥ 暂存/卸载是全局系统状态操作**，`_hasGdkExtractTask` 抢占式拒绝并发安装。

### 2.7 后续：怎么让普通目录能被启动

导出只是第一步。要能双击/从启动器运行，还得重新注册成应用。
MCLauncher 的 `FixGDKManifest()` 改清单：

- 把 `Application/@Executable` 从 `GameLaunchHelper.exe` / `Minecraft.Windows.exe` 改成 `GDKLaunchShim.exe`；
- 删掉全部 `<Extensions>` 节点（旧的 install 从这里直接引用 exe，必须清掉）；
- 删掉 `restrictedcapabilities:customInstallActions` 能力；
- 以 **UTF-8 无 BOM + 缩进**回写。

然后以 `DeploymentOptions.DevelopmentMode` 注册。

而 `GDKLaunchShim` 自己重新实现了一套 `IGameProtocolProvider` /
`IGameProtocolActivationCallbacks` 激活流程——**因为官方 `GameLaunchHelper`
在 unpackaged / 开发模式安装下不工作**，必须手工走 COM 激活。

> 💡 这一点在第 5.7 节会再次出现：我们的 Stardew 也遇到了同源的启动问题，
> 但解法不同（直接绕过 launcher，而不是 shim 它）。

### 2.8 本机复刻与那个决定性的对照实验

按上述方法做了一份 Python 复刻：`D:\wsapp\gamepoc\tools\pkg_exe_extractor.py`
（只用标准库 + ctypes），四个子命令：

| 子命令 | 用途 |
|---|---|
| `probe` | 诊断：包身份、可读性、PE 头、熵 |
| `extract` | 提取单个受保护 exe（走包身份路径） |
| `tree` | 提取整个包目录（跳过 exe，单独补） |
| `copy` | 普通拷贝（完全不走包身份），作对照 |

**同一台机器、同一段代码、同一套包身份调用，跑两个标题：**

| 标题 | 大小 | 包内能否读出加密 payload |
|---|---|---|
| `ConcernedApe.StardewValleyPC` | 158 KB | ✅ **成功** |
| `8-4Ltd.Undertale-Windows10` | 128 MB | ❌ `ACCESS_DENIED` |

**唯一差别是用户对该标题是否有有效许可。** Stardew 一次跑通：

```
source: D:\game\Stardew Valley\Content\Stardew Valley.exe   (158,208 字节)
  PFN   : ConcernedApe.StardewValleyPC_0c8vynj4cqe4e        (Get-AppxPackage 查询系统)
  AppId : Game
  --- 包内进程日志 ---
  | identity=LAPTOP1\MECHREVO
  | source size=158208
  | OK: copied 158208 bytes to ...\pkgcopy_<guid>.exe
```

深度验证确认拿到的是完整有效的 .NET 6 apphost，不是密文也不是残缺镜像：

| 项 | 值 |
|---|---|
| 大小 | 158,208（与源一致） |
| 架构 | x64 / PE32+ / 7 节 |
| 入口 RVA | `0x14050` |
| **头部熵** | **6.262**（密文会 > 7.9） |
| SHA256 | `2b8bc39e9bf6a015a8dafa61789a6a99498b1e3090d1825b8f476b38825bd7f1` |
| 节表 | `.text` / `.rdata` / `.data` / `.pdata` / `_RDATA` / `.reloc` / `.rsrc` |
| 数据目录 | Import / Resource / Exception / BaseReloc / Debug / TLS / LoadConfig / IAT 齐全，**无 CLR 目录**（正确，apphost 是原生宿主桩，托管入口在 `Stardew Valley.dll`） |

**"头部熵"这个指标值得单独记一笔**：密文接近 8.0，明文 PE 在 6.x。
后来判断"这是不是密文"就靠它，比看 PE 头还直接。

UNDERTALE 那边则用对照实验逐项排除了各种假设（包未注册 / AppId 不对 / 引号错 /
目标目录不可写 / 目标路径含空格 / 源路径错误 / 目标扩展名受限），结论是：

> 失败点始终是读源失败；而 `Get-Item`（只读元数据）成功。
> **读内容被拒、读元数据放行——这是解密授权没下发的特征，不是权限位问题。**

最可能的解释：`UNDERTALE.exe` 带 `<rescap:Capability Name="appLicensing" />`，
MSIXVC payload 的解密授权只在**正规应用激活**（走 `GameLaunchHelper` 与许可服务握手）时才下发；
而 `Invoke-CommandInDesktopPackage` 属于 DebugManager 通道，**只赋予身份、不做许可握手**。

**MCLauncher 能成功是因为 Minecraft 是微软第一方包**（`Microsoft.MinecraftUWP_8wekyb3d8bbwe`），
密钥由 Store 预置，身份即足够。

### 2.9 一个附带发现：加密范围比 `ExecutableList` 更大

Stardew 的 `Content` 目录里 200+ 个文件，**主体是明文，但不止一个 exe 被加密**：

| 文件 | 大小 | 可读 |
|---|---|---|
| `Stardew Valley.exe`（`ExecutableList` 声明的入口） | 158,208 | ✗ |
| `createdump.exe`（.NET 运行时自带工具，**不在** `ExecutableList`） | 58,208 | ✗ |
| `Stardew Valley.dll`（真正的游戏代码） | 6,614,528 | ✓ |
| `MonoGame.Framework.dll` | 2,183,168 | ✓ |
| `StardewValley.GameData.dll` | 96,768 | ✓ |
| `gamelaunchhelper.exe` | 100,728 | ✓ |
| `coreclr.dll` | 5,125,400 | ✓ |
| `appxmanifest.xml` | 2,656 | ✓ |

`createdump.exe` 的 ACL 显式项与 `Stardew Valley.exe` 完全同构
（`BUILTIN\Users: ReadAndExecute` + `ALL APPLICATION PACKAGES: ReadAndExecute`），
说明它走的是同一套加密。所以**"哪些文件被加密"不能靠清单推断，只能逐个试**。

同时记下一个容易取错文件的陷阱：

```
D:\game\Stardew Valley\Content  manifest -> 'GameLaunchHelper.exe'   ExecutableList -> 'Stardew Valley.exe'
D:\game\UNDERTALE\Content       manifest -> 'GameLaunchHelper.exe'   ExecutableList -> 'UNDERTALE.exe'
```

**清单里 `Application/@Executable` 指向的是启动器（未加密），
真正要提取的 exe 只在 `MicrosoftGame.Config` 的 `<ExecutableList>` 里。**

### 2.10 原理总结

| 问题 | 答案 |
|---|---|
| 怎么把加密的 MSIXVC 解到普通目录？ | **不能**。必须由系统 stage 到它自己认定的位置之后再搬。 |
| 怎么把加密的 exe 拷出来？ | 以**包身份**运行进程，让 OS 透明解密。**代码里没有任何解密算法。** |
| 谁真正执行了拷贝？ | 一个几行的原生 helper，一次 `CopyFileW`。 |
| 怎么知道成功了？ | helper 写一个 `.done` 标记，外层轮询 30 秒（不能靠退出码）。 |
| 身份和许可哪个才是关键？ | **两者都要。** `Invoke-CommandInDesktopPackage` 只给身份；解密授权来自许可。第一方包身份即足够，第三方包必须有有效许可。 |

---

## 三、于是 `D:\extracted` 是怎么来的

把第二节和后面的 SHA-256 一对上，来源就唯一确定了：

```
D:\extracted\Stardew Valley.exe
  SHA256 = 2b8bc39e9bf6a015a8dafa61789a6a99498b1e3090d1825b8f476b38825bd7f1
                                          ↑ 与 §2.8 包身份进程提取的明文完全一致
```

**`D:\extracted` 是 `D:\game\Stardew Valley\Content` 的明文化产物**——
一份"本来不可读、借助包身份 + 有效许可才拷得出来"的目录。

这一点在第 5.6 节会变得至关重要：**我们打包的输入是明文，
而机器上原本装着的同名包是门控态。** 两者的区别就是整场排查的起点。

---

## 四、CLI 优先：先把问题变成可复现的

GUI 的反馈是"点按钮 → 看 InfoBar"，一次只能看到一句话。
而打包 695 MB 要花 2 分半钟，期间界面完全静止——**这既是待解决的体验问题，也是排查时的障碍。**

所以先在 `Program.cs` 里加了 `--cli` 模式：

```
WSAppBak.exe --cli --folder <路径> --output <目录>
WSAppBak.exe --cli --file <包文件> --output <目录>
WSAppBak.exe --cli --installed <应用名> --output <目录>
```

每一步都打印状态，失败时输出 `[CLI] FAILED: <完整异常>` 而不是让进程崩掉。

这一个改动让后面所有环节都变成了**可复现的命令行流程**：
不用点按钮，不用等 UI，不用截图，错误信息完整到能直接粘进搜索框。

（附带收获：`--cli` 里的 `BuildXvcDiagnostic()` 顺手解决了 §5.2 那个崩溃。）

---

## 五、打包遇到的每一个问题

一共八个，按时间顺序。前三个在打包之前，后五个在打包过程中。

### 5.1 GUI "一直在加载"（已证伪原假设 → 定位真因）

**曾经的假设（错的）**：`MainWindow.xaml.cs` 里 `InitializeComponent()` 在
`new MainViewModel()` 之前，而 `MainWindow.xaml` 全部用 `x:Bind`，`ViewModel` 是普通自动属性。
查生成的 `MainWindow.g.cs`：

```csharp
private bool TryGet_ViewModel_IsSplashVisible(out bool val) {
    if (TryGet_ViewModel(out var obj) && obj != null) { val = obj.IsSplashVisible; return true; }
    ... return false;                      // VM 为 null 时返回 false
}
private void Invoke_M_BoolToVis_2104150268(int phase) {
    if (!TryGet_ViewModel_IsSplashVisible(out var p0)) { return; }   // 直接 return，Visibility 永不赋值
}
```

推理链条完整：VM 为 null → `Visibility` 保持默认 `Visible` → `INotifyPropertyChanged`
订阅从未建立 → splash 永不消失。

**然后用 UIAutomation 做了 A/B：**

| 构造顺序 | 结果 |
|---|---|
| `InitializeComponent()` 先 | 无 "Loading Apps..."，`CertificateStatus` 正确显示 |
| `ViewModel = new MainViewModel()` 先 | 同上 |

```
t=0.52s  splash=True  certBound=False
t=1.85s  splash=False certBound=True     <- 加载完成
```

**两种顺序都正常。假设被推翻，代码已还原，没留下假修复。**

**真因是打包期间零进度反馈**：`RunProcessAsync` 用 `ReadToEndAsync()` 全量缓冲
MakeAppx 的 stdout，3829 行进度全部攒到最后一次性返回；`CreateAppxPackageAsync` 只在
开始和结束各报一次；GUI 侧是单行文本 + 无百分比的 `ProgressBar`。
于是那 2 分半钟界面完全静止，唯一的动态元素是启动时的 `ProgressRing`。

### 5.2 `.msixvc` 直接把 CLI 进程打崩

`--cli --file xxx.msixvc` → `ZipFile.OpenRead` 抛 `InvalidDataException`，未捕获，进程直接崩。

诊断后发现：**`.msixvc` 根本不是 ZIP**。头部 `0x200` 处有明文签名 `msft-xvd`，
其余内容全加密——全文件扫不到 `PK\x03\x04`，`MZ` 命中数恰好等于随机噪声期望
（字节数/65536），无可读字符串。数据密钥绑定商店许可体系，文件内不含可用密钥。

**修复**：`PackageSource.FromPackageFileAsync` 对 `.msixvc/.xvc` 检测 XVD 签名后给出明确错误；
CLI 各步骤包 `RunStepSafeAsync`，异常输出 `[CLI] FAILED:` 而非崩进程。

**教训：先查文件 magic，别把所有"包文件"都当 ZIP。**

### 5.3 Undertale：装上了也读不出来（gameflt 拦截）

MSIXVC 通过 `Add-AppxPackage`（需 GamingServices 运行）能正常安装
（实测 Undertale 1.1.0.0 x86，`SignatureKind=Store`，`Status=Ok`）。安装后目录里
有 appxmanifest.xml、图标、`gamelaunchhelper.exe` 和游戏本体（UNDERTALE.exe 128MB）。

但**游戏本体文件被 `gameflt` 过滤驱动拦截**（`fltmc filters` 可见，altitude 189850）：

- ACL 显示 `BUILTIN\Users:(R)` / `Administrators:(F)`，看似可读，实际任何进程 OpenRead 都 ACCESS DENIED；
- **提权后（IsAdmin=True）同样被拒**——拦截在文件系统之上，与 ACL 无关；
- 同目录的小文件（manifest、图标）可正常读，MakeAppx 能枚举全部文件但打包到读取游戏本体时报 `0x80070005`。

**结论：XVC 内容的解密视图只授予持许可的游戏进程（经 gamelaunchhelper 启动），
不存在合法的文件级复制路径。对这类应用的重打包无法完成，属设计使然而非工具缺陷。**

判别方法：`fltmc filters` 看 gameflt 是否附加 + 对照同目录可读/不可读文件的 ACL。

> 这条与 §2.8 的结论一致：**读内容被拒、读元数据放行，是解密授权没下发的特征。**

### 5.4 MakeAppx 说清单不合法（`0x80080204`）

```
MakeAppx : error: Error info: ...VisualElements[1]/@ForegroundText
  ?? DTD/??????? '{...uap...}VisualElements' ??? 'ForegroundText'?
MakeAppx : error: 0x80080204 - The specified package format is not valid
```

（`??` 是控制台代码页把中文吞了，原文是"架构 DTD/Schema 中未声明属性"。）

**第一个错误判断**：以为 MakeAppx 版本太老（内置 10.0.19041.685 vs 清单要求 18362）。

**证伪**：用 SDK 的 10.0.26100 版打同一份清单，**报一模一样的错**。不是工具的问题。

**找权威依据**：`UapManifestSchema.xsd` 里 `uap:CT_VisualElements` 的全部属性：

```xml
DisplayName / Description / BackgroundColor / Square150x150Logo
/ Square44x44Logo / AppListEntry      ← 没有 ForegroundText
```

全盘扫 `Windows Kits` 下所有 `*.xsd`，`ForegroundText` 只出现在 3 处，
**全部属于 Windows 8 遗留的 `m:` 命名空间**。

**它从哪来的**——打开 `MicrosoftGame.Config`：

```xml
<ShellVisuals ... ForegroundText="light" BackgroundColor="#46BBF4" />
```

**`ForegroundText` 是 GDK 配置 `<ShellVisuals>` 的属性，GDK 侧完全合法。**
发行方的工具把它同时写进了 appx 清单——商店管线放行，MakeAppx 复核时按 `uap` schema 拒绝。

**顺带排除的四个伪线索**：

| 怀疑 | 实测 |
|---|---|
| `appxmanifest.xml` 小写导致找不到清单 | 无关。MakeAppx 大小写不敏感 |
| `-l` 开关（用 AppxLayout.xml） | 无关。目录里只有 `layout_<guid>.xml`，`-l` 静默退化为全量枚举 |
| `"succeeded"` 成功判定写错 | 无关。MakeAppx 成功时确实输出 `Package creation succeeded.` |
| `Wave Bank.xwb` 460 MB 超限 | 无关。未触发 Zip64 |

### 5.5 担心 appx 无法被解析（多虑了）

| 检查 | 结果 |
|---|---|
| `makeappx unpack` | exit 0，3832 个文件 |
| 3829 个 payload 逐个 SHA-256 对比源目录 | **全部一致** |
| `signtool verify /pa` | `Successfully verified`，exit 0 |
| OPC 部件 | `AppxManifest.xml` / `AppxBlockMap.xml`(3829) / `[Content_Types].xml` / `AppxSignature.p7x` / `CodeIntegrity.cat` 齐全 |
| unpack 出来的 exe 直接跑 | **正常运行** |

**打包环节没有任何问题。**

但顺手挖出一个真实隐患：`GetOutputFilePath()` 是
`outputDir.GetFiles("*.appx").FirstOrDefault()`——取输出目录里**任意**一个 `*.appx`。
MakeAppx 中途被杀会留下 0 字节文件（排查时真的发生过一次），会被当成"成功产物"上报。

### 5.6 装上了弹"不支持的 16 位应用程序"（最隐蔽的一个）

**这不是 16 位程序。** 直接调 `CreateProcess`：

```
"The specified executable is not a valid application for this OS platform."
  -> Win32 216 = ERROR_EXE_MACHINE_TYPE_MISMATCH
```

这个码的唯一含义是**"映像无法映射"**。而我们的源文件 PE 头干净（`AMD64/PE32+/0x8664`），
unpack 出来直接跑也没问题。**文件没坏，那问题只能出在"装上去的那个"不是我们打的那个。**

**时间戳是最快的照妖镜：**

```
appxmanifest.xml                2026/9/27 20:10:49   <- 本次安装写入
AppxBlockMap.xml                2026/9/27 20:10:49   <- 本次安装写入
AppxMetadata\CodeIntegrity.cat  2026/9/27 20:10:49   <- 本次安装写入
Stardew Valley.exe              2025/10/10 19:57:39   <- 商店原包，未动
gamelaunchhelper.exe            2025/9/25 11:25:04   <- 商店原包，未动
Stardew Valley.dll              2025/10/10 19:57:40   <- 商店原包，未动
```

**只有 OPC 元数据是新的，payload 全部沿用了已装的商店包。**
而按 §3，我们打的输入是**明文**——明文从来没机会落盘。

原因：我们没改 `Identity Name`，`PackageFullName` 和商店包完全相同：

```
ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e
```

部署把这次安装当成"对现有商店包的更新/对账"，复用了已存在的 payload。

**旁证与 §2.9 完全一致**：只有游戏本体读不了，`gamelaunchhelper.exe` 和其余全部可读。

**推理**：那份旧 payload 是门控态（§1、§2），自签上下文里拿不到明文视角。

**决定性验证**：用户后来在 Xbox app 装了一份**能正常游玩**的正版包，在上面逐文件试读：

```
DENIED  : Stardew Valley.exe (158208)   createdump.exe (58208)
READABLE: gamelaunchhelper.exe (native), Stardew Valley.dll, Galaxy64.dll,
          coreclr.dll, hostfxr.dll, appxmanifest.xml, MicrosoftGame.Config, ...
```

**推理变成事实**，一次说明三件事：
门控是按文件的（不是整包加密）；两个被拒的都是 .NET apphost 而原生 launcher 可读
（因为它正是去谈许可的组件）；**这和 WSAppBak 毫无关系，正版安装本来就这样。**

因果链闭合：

```
Identity Name 未改
  -> PackageFullName 撞车
    -> 部署对账，复用旧的受控 payload
      -> 游戏本体是门控形态，自签上下文不可读/不可映射
        -> CreateProcess 返回 216
          -> Windows 弹"不支持的 16 位应用程序"
```

**修复**：改 `Identity Name` → `PackageFullName` 不同 → 部署无从对账 → 明文真正落盘：

```
Stardew Valley.exe  ->  READABLE，SHA-256 与 D:\extracted 明文源完全一致
createdump.exe      ->  READABLE（正版商店包里这个是被拒的）
```

**并且 `appLicensing` 声明保留着的情况下，部署层并没有去重新加密我们的明文。**
这推翻了先前"保留许可声明可能被重新门控"的担忧——门控的触发条件是
**复用已存在的受控 payload**，不是清单里写了什么。

### 5.7 包能激活，但入口秒退

```
13:21:39  210  创建桌面 AppX 容器
13:21:39  201  创建进程 17412
13:21:39  211  进程加入容器
13:21:39  217  销毁容器        <- 进程已经没了
```

直接跑入口程序拿退出码：

```
gamelaunchhelper.exe -> -2015035335 -> 0x87E50039
```

`0x87Exxxx` 是 Gaming Services 错误段。`Application` 日志里**没有任何崩溃记录**——
它不是崩了，是**主动拒绝**。原因清楚：`gamelaunchhelper` 是 GDK 的许可启动器，
自签上下文里拿不到 Store 授权。

**而 payload 里的游戏本体是明文可读的，所以这个失败完全不影响游戏本体运行**——
这正是用户观察到的"不影响游戏本体的运行"。

**修复**（回想 §2.7 的 shim 思路，这里选了更直接的路）：

```diff
- <Application Id="Game" Executable="GameLaunchHelper.exe" EntryPoint="Windows.FullTrustApplication">
+ <Application Id="Game" Executable="Stardew Valley.exe"      EntryPoint="Windows.FullTrustApplication">
- <rescap:Capability Name="appLicensing" />
```

`Publisher` 始终没动——叶证书 subject 依赖它，改了 SignTool 会拒绝。

**结果**：

```
13:27:24  210 创建容器 / 201 创建进程 / 211 加入容器
          （没有 217 销毁容器）
pid -> Stardew Valley.exe   窗口 'Stardew Valley'  class=SDL_app
```

**开始菜单可正常启动，可游玩。**

### 5.8 支线：`.msixvc` 重新安装失败 `0x87E00010`

```
Microsoft-Windows-AppXDeploymentServer/Operational
12:05:37 / 12:06:09 / 12:08:17   三次尝试，错误码完全相同
  MsixvcStagingSession::StagePackage 失败，出现错误 0x87E00010
  对外表现为 0x80073CF9
```

| 怀疑 | 结论 |
|---|---|
| 磁盘空间 | D: 剩 23 GB，包才 694 MB |
| D: 目标卷 | 排除。`D:\WindowsApps` 已成功暂存 5 个 MSIXVC 游戏 |
| 换到 `D:\gamenew` 有关 | 无关。包的目标是 `D:\WindowsApps`，两回事 |
| GamingServices 挂了 | 排除。服务全 Running，当天 11:12 INSIDE 刚装成功 |
| 日志里的 VCLibs 依赖告警 | **红鲱鱼**，见下 |
| 下载被截断 | 看起来完整（`msft-xvd` 在 0x200，大小 512 对齐） |

**VCLibs 告警为什么是红鲱鱼**：日志抱怨 `14.0.30704.0` 版本过低，
但实际注册的 x64 版本是 `14.0.33728.0`，**正好等于清单要求的 MinVersion**。
日志里那个 `14.0.30704.0` 是 `C:\Program Files\WindowsApps` 里一份 2025/6/16 的
陈旧残留、已不再注册。而 Hades II / Ball X Pit / BlazBlue 要求的是
**一模一样的 `>= 14.0.33728.0`**，都装成功了。该事件是"信息"级别，staging 又往下跑了 6 秒。

`0x87E00010` 的确切含义最终没能确定（不在任何可读日志里）。Store 日志里的
license manager 报错（`0x800703f0` / `0x80070490` / `0x803f800a`）是**背景噪音**——
全天反复出现，Xbox app 正常工作时有，失败时也有。

**绕过方式：改用 Xbox app 正常安装，一次成功。**

> 注意 `0x87E00010`（落盘）和 `0x87E50039`（启动器）**在同一个错误段**，
> 一眼就能看出是同一套许可体系在两个不同环节拦人。

---

## 六、成果

### 清单相对原始版本只改了三处

```diff
  <!-- 1) 去掉 GDK-only 属性，否则 MakeAppx 0x80080204 -->
- <uap:VisualElements ... ForegroundText="light" BackgroundColor="#46BBF4">
+ <uap:VisualElements ... BackgroundColor="#46BBF4">

  <!-- 2) 改身份，否则部署对账复用旧的受控 payload -->
- <Identity Name="ConcernedApe.StardewValleyPC" Publisher="CN=D966EC41-..." .../>
+ <Identity Name="ConcernedApe.StardewValleyPC.Backup" Publisher="CN=D966EC41-..." .../>

  <!-- 3) 绕过 GDK 许可启动器 -->
- <Application Id="Game" Executable="GameLaunchHelper.exe" EntryPoint="Windows.FullTrustApplication">
+ <Application Id="Game" Executable="Stardew Valley.exe" EntryPoint="Windows.FullTrustApplication">
- <rescap:Capability Name="appLicensing" />
```

`MicrosoftGame.Config` 里的 `<Identity Name>` 同步改了，避免 GDK launcher 身份不一致。

### 路径

| 用途 | 路径 |
|---|---|
| v1 appx（入口 = launcher，保留 appLicensing） | `D:\wsappbak_repack\extracted_test.appx`  492,247,509 B |
| v2 appx（入口 = 游戏本体）**← 最终采用** | `D:\wsappbak_repack2\extracted_test.appx`  492,247,490 B |
| 安装位置（D:） | `D:\WindowsApps\ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e` |
| AUMID | `ConcernedApe.StardewValleyPC.Backup_0c8vynj4cqe4e!Game` |
| Xbox 正版包（全程未改动） | `D:\WindowsApps\ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e` |
| 明文源目录 | `D:\extracted\` |
| 清单工作副本 | `D:\extracted_test\appxmanifest.xml` |
| MC 原理分析文档 | `D:\wsapp\gamepoc\docs\gdk-exe-extraction-analysis.md` |
| 提取工具（Python 复刻） | `D:\wsapp\gamepoc\tools\pkg_exe_extractor.py` |

### 代价

绕过 launcher 意味着 `galaxy64.dll`（Galaxy SDK）拿不到 `MicrosoftGame.Config` 的初始化，
`DesktopRegistration` 的 `ModFolder` 注册和 `KnownDependency VC14` 也不再走。
**单机游玩不受影响**（已实测），成就/联机等 Store 功能不会有。
需要联机时装回 v1 手动跑 exe 即可。

---

## 七、可以带走的经验

### 关于原理

1. **借系统的解密，别自己解密。** 你不需要 MSIXVC 的密钥，只需要一个被系统认可的、
   能以该包身份运行的进程。MCLauncher 的 `GDKDecryptHelper` 全部功能就是一次 `CopyFileW`。
2. **身份 ≠ 许可。** `Invoke-CommandInDesktopPackage` 只给包身份，不做许可握手。
   第一方包（Minecraft）身份即足够；第三方包必须用户有有效许可。
   同一台机器、同一段代码，Stardew 成功而 Undertale 失败，**唯一差别就是这个。**
3. **DACL 给了读不代表能读。** `BUILTIN\Users: ReadAndExecute` 明确给了、提权也无效、
   拒绝依然发生 → 拒绝在 DACL 之上。判别方法：对照同目录可读/不可读文件，
   `fltmc filters` 看 gameflt 是否附加。
4. **"哪些文件被加密"不能靠清单推断。** Stardew 的 `createdump.exe` 根本不在
   `ExecutableList` 里，但同样被加密。只能逐个试。
5. **别取错文件。** 清单 `Application/@Executable` 指向启动器（未加密），
   真正要处理的 exe 在 `MicrosoftGame.Config` 的 `<ExecutableList>` 里。
6. **熵是个便宜的判据。** 明文 PE 头部熵 ~6.2，密文 > 7.9。比翻 PE 头还直接。

### 关于排查

7. **先用 CLI 把问题变成可复现的。** GUI 的单行 InfoBar 在 2 分半钟的等待里毫无用处。
8. **时间戳是最快的照妖镜。** 安装报 `Status=Ok`、日志零错误，但 payload 时间戳比
   OPC 元数据旧了一年——一次 `Select Name, LastWriteTime` 就锁定"payload 没被替换"。
   **当一切看起来都正常时，去看没人看的那几个数字。**
9. **能拿到"已知正常的对照组"，价值超过任何推理。** 第一次只能推理"per-file 门控"，
   差点在"去掉 appLicensing 会不会更糟"上纠缠；正版安装上逐文件试读，5 行输出就定了性。
10. **区分"崩了"和"主动拒绝"。** `gamelaunchhelper` 退出时 `Application` 日志一片干净，
    这是决定性线索——方向应该是"它为什么拒绝"，而不是"它为什么崩"。
11. **错误码段能定位子系统。** `0x87Exxxx` 是 Gaming Services 段；`0x87E00010`（落盘）
    和 `0x87E50039`（启动器）同段，说明是同一套许可体系在两个环节拦人。
    VCLibs 那条日志错误看着很可疑，但同版本要求的其他 5 个游戏都装成功了——
    **对照一下就知道它不是原因。**
12. **A/B 实测推翻自己的假设。** `x:Bind` 死绑定的推理看着无懈可击，
    UIA 跑两种构造顺序一对比就推翻了。**代码已还原，没留下一个"看起来像修复"的假修复。**
13. **先查文件 magic。** 别把所有"包文件"都当 ZIP——`.msixvc` 是 XVD 容器，
    喂给 `ZipFile.OpenRead` 会直接抛异常。

---

## 附：一条还没做完的功课

`0x87E00010`（`.msixvc` 落盘失败）的确切含义至今没有确定。它不影响主线成果，
但要彻底搞清 MSIXVC 这条路，还需要管理员权限下 Xbox/Gaming Services 侧的诊断。

以及两个**应该做成工具功能**的缺口（详见
[STARDEW-PACKAGING-ANALYSIS.md](STARDEW-PACKAGING-ANALYSIS.md) §10）：

- `ProcessingOptions` 没有 `CustomPackageName`——身份撞车这个坑非常隐蔽
  （安装报成功、无任何错误），本次是手工改清单绕过的。
- 安装前没有"目标 `PackageFullName` 已存在且为 Store 签名"的预检，
  用户很容易重蹈覆辙。
