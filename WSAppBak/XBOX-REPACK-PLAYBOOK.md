# Xbox / 商店游戏重打包操作手册

> 面向后续复用：**拿到一个新的 Xbox 游戏，怎么判断能不能重打包、怎么一步步做成一个能启动的 appx。**
>
> 配套：原理与案例细节见 [WSAppBak-END-TO-END.md](WSAppBak-END-TO-END.md)；
> 单个案例的技术记录见 [STARDEW-PACKAGING-ANALYSIS.md](STARDEW-PACKAGING-ANALYSIS.md)。
> 本手册只写"该怎么做"和"哪里会炸"，推导过程不重复。

---

## 快速流程（TL;DR）

```
① 分类        这个包是普通 MSIX / 门控 MSIX / MSIXVC？          → §1
② 提取        需要的话把受保护的 exe 提成明文                    → §2
③ 体检        清单已知问题逐条过一遍                            → §3
④ 打包签名    MakeAppx + SignTool                               → §4
⑤ 安装        ★ 改 Identity Name，卸载旧包，确认 payload 换新   → §5
⑥ 入口        决定保留 GDK launcher 还是绕过                    → §6
⑦ 验证        跑一遍验证清单                                    → §7
```

**最容易踩的坑是第 ⑤ 步的改 Identity Name。** 漏了它，前面全部成功，
安装会报 `Status=Ok`、日志零错误、GUI 显示成功——但装的还是旧 payload，
启动报"不支持的 16 位应用程序"。详见 §5.3。

---

## 0. 前置条件

| 条件 | 为什么 | 怎么确认 |
|---|---|---|
| **对该标题有有效 Store 许可** | 门控 payload 的解密授权来自许可 | 见 §1 的分类表 |
| 开发者模式 | `Add-AppxPackage` / 开发模式注册 | 设置 → 系统 → 开发者选项 |
| 根 CA 在 `LocalMachine\Root` | APPX 部署层检查系统级信任，CurrentUser 不够 | `Get-ChildItem Cert:\LocalMachine\Root` |
| 目标卷空间 | 包通常几百 MB 到数 GB | `Get-AppxDefaultVolume` |
| （可选）Defender 排除项 | `WindowsApps` 大量小文件会被实时扫描，慢 10 倍 | `Add-MpPreference -ExclusionPath` |

许可这一条是**硬门槛**：没有它，第 2 节整节都做不了，且无法绕过（§1 的分支 C）。

---

## 1. 第一步：分类 —— 这个游戏能不能重打包

### 1.1 快速分类表

按顺序执行，命中即停：

| # | 检查 | 命令 / 做法 | 命中结论 |
|---|---|---|---|
| 1 | 包文件扩展名 | `Get-Item x.msixvc` | `.msixvc` / `.xvc` → **XVD 容器**，见 §1.3 |
| 2 | 找真正的游戏 exe | 见 §1.2 | 记下 `ExecutableList` 里的名字 |
| 3 | 试读那个 exe | `try { [IO.File]::OpenRead($p).Close(); 'OK' } catch { 'DENIED' }` | 读得到 → **分支 A**；读不到 → 第 4 步 |
| 4 | 看 ACL 是否给了读 | `(Get-Acl $p).Access` | 没给 `Read` → 权限问题，另查；**给了却仍读不到** → 门控 → **分支 B** |
| 5 | 过滤驱动 | `fltmc filters` | 出现 `gameflt` → **分支 D** |
| 6 | 读元数据 | `Get-Item $p` | 元数据能读、内容不能读 → 解密授权未下发 |

### 1.2 找真正的游戏 exe（别取错）

**清单里的 `Application/@Executable` 指向的是启动器，通常未加密。**
真正要处理的游戏本体在 `MicrosoftGame.Config` 的 `<ExecutableList>` 里：

```powershell
[xml]$gc = Get-Content "$inst\MicrosoftGame.Config"
$gc.Game.ExecutableList.Executable | Select-Object Name, Id, TargetDeviceFamily
```

实测对照：

```
Stardew  manifest -> 'GameLaunchHelper.exe'   ExecutableList -> 'Stardew Valley.exe'
UNDERTALE manifest -> 'GameLaunchHelper.exe'  ExecutableList -> 'UNDERTALE.exe'
```

同时记下 `Application/@Id`（`Game` / `App` 各包不同，**必须从清单读，不能硬编码**），
第 2 节的包身份调用要用。

### 1.3 三个分支

#### 分支 A：payload 全部可读 —— 最简单

普通 UWP `.appx` / `.msix`，或未被门控的内容。**直接跳到 §3 体检，然后打包。**

#### 分支 B：部分文件被门控，但有有效许可 —— 可行，走 §2

典型症状：同一个目录里 `gamelaunchhelper.exe` 可读、`游戏.exe` 读不到，
且 ACL 里明确给了 `BUILTIN\Users: ReadAndExecute`。

**⚠️ 哪些文件被加密不能靠清单推断。** 实测 Stardew 里
`createdump.exe` 根本不在 `ExecutableList` 里，但同样被加密。
**逐个文件试读**（工具的 `probe` 子命令干这个）。

#### 分支 C：部分文件被门控，且无有效许可 —— 不可行

包身份进程仍读不出内容时，先排除技术因素（见 §2.5 的排除表），
都排除了就是许可问题。**此时任何工具都解不开，不要继续投入。**

#### 分支 D：MSIXVC / gameflt —— 不可行

`.msixvc` 是 XVD 容器（`0x200` 处签名 `msft-xvd`），不是 ZIP，数据区全加密。
即使安装成功，`fltmc filters` 里的 `gameflt`（altitude 189850）会拦截内容读取，
**提权也无效**（拦截在文件系统之上，与 ACL 无关）。

判别：同目录小文件（manifest、图标）可读、游戏本体读不了 + `fltmc filters` 有 gameflt。

### 1.4 一条边界提醒

分支 B 的"有有效许可"和"有第一方包身份"不完全等价——
`Invoke-CommandInDesktopPackage` **只给身份、不做许可握手**。
第一方包（Minecraft `Microsoft.MinecraftUWP_8wekyb3d8bbwe`）密钥由 Store 预置，身份即足够；
第三方包必须用户真的有许可。同机实测：Stardew 158 KB 成功，Undertale 128 MB 被拒。

---

## 2. 第二步：把受保护的 exe 提成明文（仅分支 B）

### 2.1 原理（一句话）

**借系统的包身份来做解密，不要自己解密。** 用
`Invoke-CommandInDesktopPackage` 让一个 helper **在包沙箱内运行**，
在它眼里加密文件就是明文，一次 `CopyFileW` 拷出来即可。代码里没有解密算法。

完整推导见 [WSAppBak-END-TO-END.md](WSAppBak-END-TO-END.md) 第二节。

### 2.2 用现成工具（推荐）

`D:\wsapp\gamepoc\tools\pkg_exe_extractor.py`（Python 3，标准库 + ctypes，
是 mc-w10-version-launcher 方案的复刻）：

```powershell
$py = "C:\Users\MECHREVO\AppData\Local\Programs\Python\Python313\python.exe"
$t  = "D:\wsapp\gamepoc\tools\pkg_exe_extractor.py"

# 诊断：包身份、可读性、PE 头、熵。永远先跑这个。
& $py $t probe "<安装目录>\Content"

# 提取单个受保护 exe
& $py $t extract "<源 exe>" -o "<目标 .exe>"
#   --pfn / --appid    手动指定（probe 报错了才用）
#   --fallback-registered  源路径失败时改用系统已注册安装位置
#   --no-plain-fallback    包身份失败就直接报错（诊断时用，避免误以为成功）
#   --timeout 120          done 标记轮询上限，默认 120 秒

# 提取整个包目录（跳过 exe，单独补）
& $py $t tree "<包根目录>" -o "<目标目录>" --exe "游戏.exe"

# 完全不走包身份的普通拷贝（作对照用）
& $py $t copy "<源>" -o "<目标>"
```

### 2.3 手工实现（要理解原理或改造成自己工具时）

```powershell
# 1) PFN 必须问系统，不能从 manifest Publisher 推算
#    实测：CN=A5790400-8451-4654-824A-5096FC7E7F09
#          → 推算 8-4Ltd.Undertale-Windows10_A579040084514654824A5096FC7E7F09  ✗
#          → 实际 8-4Ltd.Undertale-Windows10_c74r4999cqbdr                     ✓
$pkg = Get-AppxPackage -Name '*<游戏关键字>*'
$pkg.PackageFamilyName, $pkg.InstallLocation

# 2) Application/@Id 从清单读
([xml](Get-Content "$($pkg.InstallLocation)\AppxManifest.xml")).Package.Applications.Application.Id

# 3) 调包身份。-Args 里的路径直接用双引号包裹即可，
#    Appx cmdlet 会原样拼成 CreateProcess 命令行交给 CRT 的 argv 解析器。
$cmd = @"
Invoke-CommandInDesktopPackage -PackageFamilyName "$($pkg.PackageFamilyName)" -App <AppId> `
  -Command "<helper.exe>" -Args '"<源 exe>" "<目标 exe>" "<log>" "<done>"'
"@
Start-Process powershell.exe -ArgumentList $cmd -NoNewWindow -Wait

# 4) 不能靠退出码判成败——包内进程与外层 PowerShell 不同步。轮询 done，120 秒上限。
while (-not (Test-Path $done) -and $sw.Elapsed.TotalSeconds -lt 120) { Start-Sleep -Milliseconds 100 }
```

helper 只需要做一件事：

```cpp
if (CopyFileW(__wargv[1], __wargv[2], 0) == 0) { /* 写 log */ }
/* 成功也要写 done 文件；失败分支也写，用来区分"完成但没产出" */
```

**失败分支也创建 done 文件**是个好技巧：C# 侧就能靠"done 存在但目标文件不存在"
立刻判定失败，而不用白等满超时。

### 2.4 提取后必须校验

别看到文件出现就以为成功——**密文拷出来大小也是对的**。

| 指标 | 期望值 |
|---|---|
| 大小 | 与源一致 |
| 架构 | PE 头 `Machine` = `0x8664`（x64）/ `0x014C`（x86） |
| 节表 | 7 个左右标准节，`.pdata` / `.reloc` 存在（64 位重定位完整） |
| **头部熵** | **明文 PE ≈ 6.2；密文 > 7.9** ← 最有效的单一判据 |
| SHA-256 | 记录下来，后续验证安装结果要用 |

熵的算法：对文件前 4–8 KB 算 Shannon entropy。`pkg_exe_extractor.py probe` 会直接给。

### 2.5 提取失败时的排除表

`extract` 报失败时按序排除，**全部排除后就是许可问题，放弃**：

| 假设 | 怎么验 |
|---|---|
| 包未注册 | `Get-AppxPackage` 查得到且 `Status: Ok` |
| `AppId` 不对 | 从清单读，别硬编码 |
| `-Args` 引号错 | 同一套引号能正常写普通文件 → 排除 |
| 目标目录不可写 | 写 `.exe` / `.bin` / 无扩展名小文件，全部试 |
| 目标路径含空格 | 换 `%TEMP%` 根、`Documents`、包私有目录 |
| 源路径是 reparse point | 见 §8.3 |
| 换源路径 | 已注册位置与给定路径可能是同一文件（§8.3） |
| 过滤驱动拦截 | `fltmc filters` |
| **许可无效** | 以上都排除 → 就是它 |

**关键判别特征**：失败点始终是**读源**失败，而 `Get-Item`（只读元数据）成功。
读内容被拒、读元数据放行 = 解密授权没下发，不是权限位问题。

---

## 3. 第三步：清单体检

MakeAppx 会在**枚举完所有文件之后**才校验清单，所以清单有问题时你会先等很久才看到报错。
先手工过一遍能省时间。

### 3.1 已知会炸的清单问题

| # | 问题 | 症状 | 修法 |
|---|---|---|---|
| 1 | **GDK-only 属性混进 appx 清单** | `0x80080204` | 删掉。权威依据是 `UapManifestSchema.xsd`，不是猜 |
| 2 | **`Identity Name` 与已装包相同** | 安装报成功但 payload 不换 → 启动 216 | **必须改**，见 §5.3 |
| 3 | `MicrosoftGame.Config` 的 Identity 没同步 | GDK launcher 身份不一致 | 和清单一起改 |
| 4 | VCLibs `MinVersion` 高于系统实际 | 部署日志"版本过低"（**信息级，通常不致命**） | 对比 `Get-AppxPackage Microsoft.VCLibs.140.00.UWPDesktop` |
| 5 | 证书 subject ≠ manifest `Publisher` | `SignerSign` 失败 / `0x8007000B` | 对齐 subject，**别改 Publisher** |

### 3.2 GDK 属性的识别方法

发行方工具会把 GDK `MicrosoftGame.Config` 里的 `<ShellVisuals>` 属性**同时**写进 appx 清单。
GDK 侧合法，appx 的 `uap` schema 不认。

**做法**：拿 `MicrosoftGame.Config` 的 `<ShellVisuals>` 逐个属性，
到 `UapManifestSchema.xsd` 里查 `uap:CT_VisualElements` 有没有声明。
没有的就是要去掉的。

```
schema 位置：C:\Program Files (x86)\Windows Kits\10\Include\<ver>\winrt\UapManifestSchema.xsd
uap:CT_VisualElements 合法属性（截至 10.0.26100）：
  DisplayName / Description / BackgroundColor /
  Square150x150Logo / Square44x44Logo / AppListEntry
```

**已知踩过的**：`ForegroundText`——它只属于 Windows 8 遗留的 `m:` 命名空间
（`AppxManifestSchema.xsd`），GDK 的 `<ShellVisuals>` 里有，appx 清单里没有。

### 3.3 体检脚本

```powershell
$x = [xml](Get-Content "$work\AppxManifest.xml" -Raw)

# 1) 有没有 GDK-only 属性（对照 MicrosoftGame.Config 的 ShellVisuals）
$gcShell = ([xml](Get-Content "$work\MicrosoftGame.Config" -Raw)).Game.ShellVisuals.Attributes.Name
$uapVE   = $x.Package.Applications.Application.VisualElements.Attributes |
           Where-Object { $_.NamespaceURI -match '/uap/windows10$' }
"uap:VisualElements 上的属性: $($uapVE.Name -join ', ')"
"GDK ShellVisuals 上的属性 : $($gcShell -join ', ')"

# 2) 入口点
$x.Package.Applications.Application | Select-Object Id, Executable, EntryPoint

# 3) 许可相关能力
$x.Package.Capabilities.Capability | Where-Object { $_.Name -match 'appLicensing|runFullTrust|unvirtualized' }

# 4) 依赖
$x.Package.Dependencies.PackageDependency | Select-Object Name, MinVersion

# 5) 身份（决定会不会撞车）
$x.Package.Identity | Select-Object Name, Publisher, Version, ProcessorArchitecture
```

---

## 4. 第四步：打包与签名

### 4.1 用 WSAppBak CLI

```powershell
$exe = "WSAppBak\bin\x64\Debug\net6.0-windows10.0.19041.0\win10-x64\WSAppBak.exe"

& $exe --cli --folder "<明文目录>" --output "<输出目录>"   # 从目录打包
& $exe --cli --file   "<包文件>"   --output "<输出目录>"   # 从 apx/msix 解包重打
& $exe --cli --installed "<应用名>" --output "<输出目录>"   # 从已安装应用取元数据后打包
```

打包 700 MB / 3800+ 文件约 **2 分半钟**。**GUI 期间零进度反馈**（已知问题，
`RunProcessAsync` 全量缓冲 stdout），调试时优先用 CLI。

### 4.2 签名的硬约束

| 约束 | 违反后果 |
|---|---|
| 叶证书 **Subject = manifest `Publisher`** | SignTool 拒绝 / `0x8007000B` |
| 根 CA **带代码签名 EKU** `1.3.6.1.5.5.7.3.3` | 信任链断，`0x800B010A` |
| 根 CA 在 **`LocalMachine\Root`** | 部署层检查系统级信任，CurrentUser 不够 |

WSAppBak 会自动用 manifest 的 `Publisher` 作为叶证书 subject。
**这也是不能改 `Publisher` 的原因**——改了要对齐证书。

手动装根 CA（需管理员）：

```powershell
PowerShell -File WSAppBak\install-rootca.ps1
```

### 4.3 打包后立即验证（别跳过）

```powershell
$appx = "<输出>\<name>.appx"

# 结构完整性 + block map
& WSTools\MakeAppx.exe unpack /p $appx /d "$env:TEMP\unpack" /nv
if ($LASTEXITCODE -ne 0) { "unpack 失败" }

# 签名
& WSTools\SignTool.exe verify /pa $appx
if ($LASTEXITCODE -ne 0) { "签名验证失败" }

# 逐文件比对（最强）
$diff = 0
Get-ChildItem "$env:TEMP\unpack" -Recurse -File | ForEach-Object {
  $rel = $_.FullName.Substring("$env:TEMP\unpack".Length + 1)
  $src = Join-Path $work $rel
  if (-not (Test-Path -LiteralPath $src)) { $diff++; return }
  if ((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash -ne
      (Get-FileHash -LiteralPath $src -Algorithm SHA256).Hash) { "DIFF: $rel"; $diff++ }
}
"不一致文件数: $diff"
```

**注意**：清单本身会和你改过的不一致（这是预期的），其它文件应该全部一致。

---

## 5. 第五步：安装（最容易静默失败的一步）

### 5.1 目标卷

```powershell
Get-AppxDefaultVolume   # 装到哪
Get-AppxVolume          # 有哪些卷可用
```

`Add-AppxPackage` 会装到默认卷。要装到别的卷，先 `Add-AppxVolume`，
再把它设为默认。MSIXVC 游戏经常被 Store 设在数据盘。

> **注意**：`Get-AppxPackage` 返回的 `InstallLocation` 有时显示 C:，
> 而实际包目录在 D:（Store 把安装盘改了）。以 `Get-AppxVolume` + 实际目录为准。

### 5.2 卸载顺序

```powershell
# 先看有没有同名包
Get-AppxPackage | Where-Object { $_.Name -like '<游戏>*' } |
  Select-Object PackageFullName, SignatureKind, Status, InstallLocation

# 卸干净（同名 Identity 时必须先卸，否则装不上去）
Remove-AppxPackage -Package (Get-AppxPackage -Name '<游戏>').PackageFullName
```

### 5.3 ★ 必须改 `Identity Name`

**这是本手册最重要的一条。**

```diff
- <Identity Name="ConcernedApe.StardewValleyPC" Publisher="CN=D966EC41-..." .../>
+ <Identity Name="ConcernedApe.StardewValleyPC.Backup" Publisher="CN=D966EC41-..." .../>
```

**为什么**：`PackageFullName = <Name>_<Version>_<Arch>__<PublisherHash>`。
Name 不变 → `PackageFullName` 不变 → 部署认为这是对现有包的**更新/对账**，
直接复用已存在的 payload，**你打的明文永远不会落盘**。

而复用的那份可能是**许可门控形态**（自签上下文读不到），
于是启动时 `CreateProcess` 返回 `216 ERROR_EXE_MACHINE_TYPE_MISMATCH`，
Windows 弹"不支持的 16 位应用程序"。

**为什么它特别阴险**：安装报 `Status=Ok`、日志零错误、GUI 显示成功。
唯一线索是**文件时间戳**。

**注意**：`PublisherHash` 段由 `Publisher` 派生，改 `Publisher` 会连带改变它——
但 `Publisher` 不能改（证书依赖）。只改 `Name`。

### 5.4 安装后立刻验证 payload 真的换了

**这一步不要跳过。** 唯一可靠的检查是时间戳对比：

```powershell
$inst = (Get-AppxPackage -Name '<新名字>').InstallLocation
# 若 InstallLocation 显示的盘不对，用 Get-AppxVolume 里的实际目录

Get-ChildItem $inst -File |
  Where-Object { $_.Name -match 'Appx|manifest|<游戏>.exe' } |
  Select-Object Name, Length, LastWriteTime
```

期望：`AppxManifest.xml` / `AppxBlockMap.xml` / `CodeIntegrity.cat` 和游戏 exe
**时间戳都是新的**。如果游戏 exe 停留在旧日期 → §5.3 没做对。

再逐个确认关键文件可读：

```powershell
foreach ($f in @('<游戏>.exe','gamelaunchhelper.exe')) {
  try { [IO.File]::OpenRead("$inst\$f").Close(); "$f  READABLE" }
  catch { "$f  *** DENIED ***" }
}
```

**如果游戏 exe 仍 DENIED，但 gamelaunchhelper 可读** → payload 没换（§5.3），
不是加密问题。

---

## 6. 第六步：入口点选择

GDK 游戏的清单入口默认是 `GameLaunchHelper.exe`。**在自签包里它一定会失败。**

### 6.1 两条路

| | 保留 launcher | 绕过 launcher |
|---|---|---|
| 清单 | `Executable="GameLaunchHelper.exe"` | `Executable="<游戏>.exe"` |
| 能力 | 保留 `rescap:appLicensing` | 去掉 `rescap:appLicensing` |
| 自签包表现 | `0x87E50039` 秒退，**Application 日志无崩溃记录**（主动拒绝） | 正常启动 |
| 联机 / 成就 / Galaxy SDK | 依赖 launcher 初始化 | **失效** |
| 单机游玩 | 手动跑 exe 可玩 | 可玩 |

**推荐：先保留 launcher 装一版**——因为 payload 落盘后手动跑 exe 就能玩，
可以先验证核心链路。**确认能玩之后再决定要不要绕过**（第二版包要同名卸载重装）。

### 6.2 绕过时的清单改动

```diff
- <Application Id="Game" Executable="GameLaunchHelper.exe" EntryPoint="Windows.FullTrustApplication">
+ <Application Id="Game" Executable="Stardew Valley.exe"      EntryPoint="Windows.FullTrustApplication">

- <rescap:Capability Name="appLicensing" />
```

`EntryPoint="Windows.FullTrustApplication"` 保持不变（仍是 full-trust 桌面应用）。
`Publisher` 保持不变。

### 6.3 两种启动方式的验证

```powershell
# A) 包身份激活（= 开始菜单图标）
$pkg = Get-AppxPackage -Name '<新名字>'
Start-Process explorer.exe -ArgumentList "shell:AppsFolder\$($pkg.PackageFamilyName)!<AppId>"

# 看进程是否活下来 + 有没有窗口
Start-Sleep -Seconds 20
Get-Process | Where-Object { $_.ProcessName -match '<游戏>|gamelaunch' }

# 事件日志：210/201/211 = 正常；出现 217「销毁容器」= 进程秒退
Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-AppModel-Runtime/Admin'; StartTime=$start} |
  Select-Object -First 5 TimeCreated, Id, Message

# B) 直接跑 exe（验证 payload 本身）
Start-Process "$inst\<游戏>.exe" -WorkingDirectory $inst -PassThru
```

**秒退的判别**：`217 销毁容器` 紧跟 `201 创建进程` = 入口进程自己退了。
再单独跑入口 exe 拿退出码，转成十六进制看是否落在 `0x87Exxxx`。

```powershell
$gl = Start-Process "$inst\gamelaunchhelper.exe" -WorkingDirectory $inst -PassThru
$gl.WaitForExit(20000)
'{0:X8}' -f ([uint64]4294967296 + $gl.ExitCode)     # 0x87E50039 = 自签无授权
```

---

## 7. 验证清单

装完之后逐条打勾：

- [ ] `Get-AppxPackage` → `Status = Ok`，`SignatureKind` 符合预期（`Developer`）
- [ ] 包目录在**目标卷**上
- [ ] 游戏 exe 的 `LastWriteTime` 是新的（§5.4）
- [ ] 游戏 exe **可读**且 SHA-256 与打包源一致
- [ ] `gamelaunchhelper.exe` 可读（对照项）
- [ ] 开始菜单激活后进程存活 > 20 秒
- [ ] 事件日志有 `210/201/211`，**没有 `217`**
- [ ] 出现 SDL / 应用窗口
- [ ] `signtool verify /pa` 通过
- [ ] 原有正版包**未被改动**（`Get-AppxPackage` 里还在，`SignatureKind=Store`）

---

## 8. 诊断速查

### 8.1 错误码表

| 码 | 含义 | 本项目遇到的典型原因 | 处置 |
|---|---|---|---|
| `0x80080204` | 包清单无效 | `uap:VisualElements` 带了 GDK-only 属性（如 `ForegroundText`） | 对照 `UapManifestSchema.xsd` 删属性（§3.2） |
| `216` `ERROR_EXE_MACHINE_TYPE_MISMATCH` | 映像无法映射 | 门控 payload 被复用 / 读不到内容 | **改 `Identity Name`**（§5.3） |
| `0x87E50039` | GDK launcher 拒绝 | 自签包拿不到 Store 授权 | 绕过 launcher（§6.2） |
| `0x87E00010` | MSIXVC staging 失败 | **未确定**（曾怀疑许可/容器） | 换 Xbox app 正常安装 |
| `0x80073CF9` | 包无法暂存 | 包装 `0x87E00010` | 同上 |
| `0x80070005` | ACCESS_DENIED | `gameflt` 拦截 XVC 内容 | **不可行**（§1.3 分支 D） |
| `0x800B010A` | 根证书不受信任 | 根 CA 缺代码签名 EKU / 不在 `LocalMachine\Root` | 跑 `install-rootca.ps1` |
| `0x8007000B` | 签名失败 | manifest `Publisher` 与证书 Subject 不一致 | 对齐 subject |

> `0x87Exxxx` 整段是 **Gaming Services** 错误空间。
> 落盘失败（`0x87E00010`）和启动器拒绝（`0x87E50039`）同段 →
> 同一套许可体系在不同环节拦人。

### 8.2 关键事件日志

| 日志 | 看什么 |
|---|---|
| `Microsoft-Windows-AppXDeploymentServer/Operational` | 安装/暂存全过程。`401/404/495` 是错误；`613` 性能摘要；`472/498` 回滚 |
| `Microsoft-Windows-AppModel-Runtime/Admin` | `210` 建容器 → `201` 建进程 → `211` 入容器 → `217` **销毁容器（秒退特征）** |
| `Microsoft-Windows-TWinUI/Operational` | 应用激活是否成功 |
| `Microsoft-Windows-Store/Operational` | 许可管理（**噪音多**，需按时间窗比对才有意义） |
| `Application` | 崩溃/WER。**入口"主动拒绝"时这里一片干净**——这是关键判别信号 |
| `Microsoft-Windows-CodeIntegrity/Operational` | 驱动加载被拦 |

`KNOWHOW.md` §1 的教训：**事件日志是第一现场，不要猜。**

### 8.3 常用诊断命令

```powershell
# 包身份与状态
Get-AppxPackage | Where-Object { $_.Name -like '<关键字>*' } |
  Select-Object Name, PackageFullName, PackageFamilyName, SignatureKind, Status, InstallLocation

# 卷
Get-AppxDefaultVolume; Get-AppxVolume

# 过滤驱动（判断 gameflt）
fltmc filters

# 逐文件可读性
foreach ($f in @('a.exe','b.exe','c.dll')) {
  try { [IO.File]::OpenRead("$inst\$f").Close(); "$f READABLE" } catch { "$f DENIED" }
}

# 时间戳对比（查 payload 有没有被换）
Get-ChildItem $inst -File | Select-Object Name, Length, LastWriteTime

# ACL（区分权限位 vs 加密层）
(Get-Acl "$inst\<游戏>.exe").Access | Select IdentityReference, FileSystemRights, AccessControlType, IsInherited

# PE 头（判断架构）
$fs=[IO.File]::OpenRead($p); $br=New-Object IO.BinaryReader($fs)
$fs.Position=0x3C; $lf=$br.ReadInt32(); $fs.Position=$lf
$null=$br.ReadUInt32(); '{0:X4}' -f $br.ReadUInt16()    # 8664=x64  14C=x86
$fs.Dispose()

# reparse point 解析（LinkResolver 的两步）
$h=[IO.NativeMethods]::CreateFile(...)  # 或直接用 pkg_exe_extractor.py probe
```

### 8.4 归档来源

- `D:\wsapp\gamepoc\docs\gdk-exe-extraction-analysis.md`（**仓库外**）—
  MCLauncher / MSIXVC 提取原理完整分析
- `D:\wsapp\gamepoc\tools\pkg_exe_extractor.py` — 提取/诊断工具
- `D:\wsapp\gamepoc\mc-w10-version-launcher\` — 上游项目副本
  （`GDKDecryptHelper` / `GDKLaunchShim` / `MCLauncher`）

---

## 9. 已知不可行的情况

明确边界，避免重复投入：

| 情况 | 为什么不行 |
|---|---|
| `.msixvc` / `.xvc` 离线解包 | XVD 容器，数据区被商店许可体系加密，文件内不含可用密钥 |
| `.msixvc` 安装后读取游戏本体 | `gameflt` 过滤驱动拦截，**提权也无效** |
| 门控 payload + 无有效许可 | 包身份只给身份不做许可握手，读内容被拒读元数据放行 |
| 自签包 + GDK launcher | `0x87E50039` 主动拒绝，Application 日志无崩溃记录 |
| 自签包 + Store 功能 | Galaxy SDK 拿不到 `MicrosoftGame.Config` 初始化；成就/联机不可用 |

**但**："不可行"指的是**文件级复制**不可行。
如果目的是**能玩**，用正版 + 手动启动 launcher 是可行的；
本手册的目标（明文 + 自签 appx）只在"用户对该标题有有效许可"时成立。

---

## 10. 一页纸流程

```
【分类】扩展名 → ExecutableList 找真 exe → 试读
        全可读=A(直接打包)  部分 DENIED+DACL 给了读=B(走§2)  gameflt=D(放弃)

【提取】probe → extract → 校验 熵<7.5 / PE 头 / SHA256

【体检】对照 MicrosoftGame.Config 的 ShellVisuals 与 UapManifestSchema.xsd
        删 GDK-only 属性        → 防 0x80080204
        改 Identity Name        → ★防 payload 不替换
        同步改 MicrosoftGame.Config 的 Identity
        核对 VCLibs MinVersion（信息级，通常不致命）

【打包】--cli --folder → 2.5 分钟 → unpack + signtool verify + 逐文件 hash

【安装】卸载同名旧包 → Add-AppxPackage → ★查时间戳和可读性

【入口】先用 launcher 版（手动跑 exe 验证）→ 需要再换绕过版

【验证】跑 §7 的勾选清单
```
