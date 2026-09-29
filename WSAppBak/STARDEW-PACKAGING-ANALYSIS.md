# Stardew Valley (ConcernedApe.StardewValleyPC) 打包分析记录

> 日期：2026-09-27 ~ 09-29（两轮）
> 输入：`D:\extracted`（Stardew Valley 1.6.60015.0 x64，GDK/PC-Gaming 商店包，3829 个文件，约 695 MB）
> 工具：`WSTools\MakeAppx.exe` (10.0.19041.685) / `WSTools\SignTool.exe`
> 方式：CLI 模式（`--cli --folder`）复现，事件日志 + 二进制校验定位
> 配套文章：[WSAppBak-END-TO-END.md](WSAppBak-END-TO-END.md)（从头到尾的完整复盘）

---

## 0. 结论速览

**最终状态：已解决，重打包版本可正常从开始菜单启动并游玩。**

| # | 现象 | 真实原因 | 处理 | 状态 |
|---|------|----------|------|------|
| 1 | MakeAppx 打包失败 `0x80080204` | 清单里的 `uap:VisualElements/@ForegroundText` **不是合法的 uap 属性**，它属于 GDK 的 `<ShellVisuals>` | 删除该属性 | ✅ 已解决 |
| 2 | 担心 appx 不可解析 | **担心不成立**，产物字节级完整、签名有效、可正常 unpack | — | ✅ 已排除 |
| 3 | 安装后启动报"不支持的 16 位应用程序" | 错误码 `216 ERROR_EXE_MACHINE_TYPE_MISMATCH`。**根因是 `Identity Name` 未改 → `PackageFullName` 撞车 → 部署对账复用旧 payload，我们的明文从未落盘** | 改 `Identity Name` | ✅ 已解决 |
| 4 | 包激活后秒退 | 入口 `gamelaunchhelper.exe` 退出码 `0x87E50039`（Gaming Services 错误段），自签上下文无 Store 授权 | `Executable` 改指游戏本体 + 去掉 `rescap:appLicensing` | ✅ 已解决 |
| 5 | GUI "一直在加载" | **不是** `x:Bind` 死绑定（A/B 已证伪）；是 2.5 分钟打包期间完全没有进度反馈 | 未实施（见待办） | ⚠️ 已定位 |
| 6 | `.msixvc` 重新安装失败 | `MsixvcStagingSession::StagePackage` → `0x87E00010`，与 WSAppBak 无关 | 换 Xbox app 正常安装 | ✅ 已绕过 |

**贯穿全程的一个关键认知**：商店包的游戏本体在磁盘上是**许可门控形态**，而 `D:\extracted` 那份是明文。
详见 §5（已用正版安装对照验证，不再是推测）。

---

## 1. 打包失败：`ForegroundText` 不是合法的 uap 属性

### 错误原文

```
MakeAppx : error: Error info: /*[local-name()="Package" ...]/*[local-name()="Applications" ...]
           /*[local-name()="Application" ...]/*[local-name()="VisualElements" ...][1]/@ForegroundText
  ?? DTD/??????? '{http://schemas.microsoft.com/appx/manifest/uap/windows10}VisualElements' ??? 'ForegroundText'?
MakeAppx : error: Package creation failed.
MakeAppx : error: 0x80080204 - The specified package format is not valid: The package manifest is not valid.
```

（`??` 是控制台代码页导致的中文丢失，原文是"架构 DTD/Schema 中未声明属性"。）

### 关键：不是工具版本问题

同一份清单用两个版本的 MakeAppx 打包，报**完全相同**的错误：

```
内置 WSTools\MakeAppx.exe  10.0.19041.685  ->  exit 1，同一 DTD 错误
SDK makeappx.exe           10.0.26100.0    ->  exit 1，同一 DTD 错误
```

### 权威依据：官方 schema 里没有这个属性

`Windows Kits\10\Include\10.0.26100.0\winrt\UapManifestSchema.xsd` 中 `uap:CT_VisualElements`
（第 60 行起）只有这些属性：

```xml
<xs:attribute name="DisplayName"       type="t:ST_DisplayName"  use="required"/>
<xs:attribute name="Description"       type="t:ST_Description"  use="required"/>
<xs:attribute name="BackgroundColor"   type="t:ST_Color"        use="required"/>
<xs:attribute name="Square150x150Logo" type="t:ST_ImageFile"    use="required"/>
<xs:attribute name="Square44x44Logo"   type="t:ST_ImageFile"    use="required"/>
<xs:attribute name="AppListEntry"      type="t:ST_AppListEntry" use="optional"/>
```

**没有 `ForegroundText`。**

全盘扫描 `Windows Kits\10` 下所有 `*.xsd`，`ForegroundText` 只出现在 3 处，且**都属于 Windows 8 遗留的 `m:` 命名空间**，不是 `uap:`：

- `AppxManifestSchema.xsd:283` — `m:CT_VisualElements`（Win8 清单）
- `AppxManifestSchema2010_v2.xsd:287` — 同上
- `AppxManifestTypes.xsd:1194` — `ST_ForegroundText` 类型定义

### 这个属性是哪来的

清单里这一行：

```xml
<uap:VisualElements DisplayName="Stardew Valley" Square150x150Logo="..." Square44x44Logo="..."
                    Description="Stardew Valley" ForegroundText="light" BackgroundColor="#46BBF4">
```

对照 `D:\extracted\MicrosoftGame.Config`：

```xml
<ShellVisuals DefaultDisplayName="Stardew Valley" ... ForegroundText="light" BackgroundColor="#46BBF4" ... />
```

**`ForegroundText` 是 GDK `MicrosoftGame.Config` 的 `<ShellVisuals>` 属性，GDK 侧是合法的。**
发行方的工具把它同时写进了 appx 清单，但 appx 的 `uap` schema 不认 —— 商店管线放行，MakeAppx 复核时拒绝。

> 结论：这是"商店/GDK 清单带 MakeAppx 不接受的构造"这一类问题的典型样本。**重打包前必须清洗清单。**

### 验证

只删掉 ` ForegroundText="light"`（保留 `BackgroundColor`），MakeAppx 立刻 `exit 0`：

```
Packing 6 file(s) ... -> "Package creation succeeded."
```

随后完整管道跑通：

```
[CLI] 'extracted_test.appx' Created.
[CLI] Package signed successfully.
[CLI] SUCCESS: ...\extracted_test.appx      （492,247,474 字节，耗时 2m27s）
```

### 顺带排除的伪线索

| 怀疑 | 实测结论 |
|------|----------|
| `appxmanifest.xml` 小写导致 MakeAppx 找不到清单 | **无关**。MakeAppx 大小写不敏感，实测 `Using "...\appxmanifest.xml" as the manifest` 正常识别 |
| `-l` 开关（使用 AppxLayout.xml）导致问题 | **无关**。目录里只有 `layout_<guid>.xml` 而没有 `AppxLayout.xml`，`-l` 静默退化为全量枚举；3829 个文件全部正常入包 |
| `CreateAppxPackageAsync` 的成功判定 `"succeeded"` 写错了 | **无关**。MakeAppx 成功时确实输出 `Package creation succeeded.`，判定有效 |
| 大文件 `Content\XACT\Wave Bank.xwb`（460 MB）超限 | **无关**，未触发 Zip64，未报错 |

---

## 2. 产物"无法被解析"的担心：不成立

对打出来的 492 MB appx 做了完整校验：

| 检查 | 结果 |
|------|------|
| `makeappx unpack`（校验 ZIP 结构 + AppxBlockMap + 清单） | `exit 0`，解出 3832 个文件 |
| 3829 个 payload 逐个 SHA-256 对比源目录 | **全部一致**（唯一差异是 §1 里我主动改的 `AppxManifest.xml`） |
| `signtool verify /pa` | `Successfully verified`，exit 0，证书链 `WSAppBak Root CA` → 叶证书 |
| OPC 部件 | `AppxManifest.xml` / `AppxBlockMap.xml`（3829 条）/ `[Content_Types].xml` / `AppxSignature.p7x` / `AppxMetadata\CodeIntegrity.cat` 全部存在 |
| unpack 出来的 `Stardew Valley.exe` 直接运行 | **正常运行**，SDL 窗口 "Stardew Valley" 出现，25 秒后进程仍存活 |

三个 exe 的 PE 头（源目录）：

```
createdump.exe        AMD64  PE32+  0x8664
gamelaunchhelper.exe  AMD64  PE32+  0x8664
Stardew Valley.exe    AMD64  PE32+  0x8664
```

**打包环节没有问题。**

### 附：一个真实的"0 字节 appx"陷阱

`PackageProcessingService.GetOutputFilePath()` 用的是：

```csharp
var appxFile = outputDir.GetFiles("*.appx").FirstOrDefault();
```

取输出目录里**任意**一个 `*.appx`，而不是刚生成的那个。MakeAppx 中途被终止（Ctrl-C / 进程被杀）会留下 0 字节或半截文件，此时它会被当成"成功产物"返回给上层 —— 这才是"出了 appx 但打不开"的一种真实成因。

**建议**：改成校验本次运行的目标路径 + 检查文件大小 > 0，并在 MakeAppx 失败时删除半成品。

---

## 3. 安装后启动报"不支持的 16 位应用程序"

### 这不是 16 位程序

弹窗正文：

> 由于与 64 位版本的 Windows 不兼容，此程序或功能
> `C:\Program Files\WindowsApps\ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e\Stardew Valley.exe`
> 无法启动或运行。

直接对安装目录里的 exe 调 `CreateProcess`，拿到确切错误码：

```
System.InvalidOperationException
"The specified executable is not a valid application for this OS platform."
  -> Win32 216 = ERROR_EXE_MACHINE_TYPE_MISMATCH
```

这个码的**唯一含义是"映像无法映射"**，不是"文件真是 16 位"。文件本身是合法 AMD64/PE32+（见 §2）。

### 真正的证据：payload 压根没被替换

安装成功与否：`Get-AppxPackage` → `SignatureKind = Developer`、`Status = Ok`，部署层接受了我们自签的包。
但文件时间戳暴露了问题：

```
appxmanifest.xml                  installed=2026/9/27 20:10:49   ← 本次安装写入
AppxBlockMap.xml                  installed=2026/9/27 20:10:49   ← 本次安装写入
AppxMetadata\CodeIntegrity.cat    installed=2026/9/27 20:10:49   ← 本次安装写入
Stardew Valley.exe                installed=2025/10/10 19:57:39   ← 商店原包，未动
gamelaunchhelper.exe              installed=2025/9/25 11:25:04   ← 商店原包，未动
Stardew Valley.dll                installed=2025/10/10 19:57:40   ← 商店原包，未动
```

**只有 OPC 元数据是新的，payload 全部沿用了已装的商店包。**

原因：我们没改 `Identity Name`，`PackageFullName` 与商店包完全相同：

```
ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e
```

部署服务因此把这次安装当作"对现有商店包的更新/对账"处理，复用了已存在的 payload，而不是全新落盘。

### 旁证：只有游戏本体读不了

```
Stardew Valley.exe    -> Access denied（读不了）
gamelaunchhelper.exe  -> 可读，SHA-256 与源一致
Stardew Valley.dll    -> 可读，SHA-256 与源一致
coreclr.dll           -> 可读
```

`AppModel-Runtime/Admin` 事件 201 确认入口点 `GameLaunchHelper.exe`（清单 `Executable`）**启动成功**，
是它再去拉游戏本体时失败的 —— 与弹窗指向 `Stardew Valley.exe` 而非 launch helper 吻合。

同时已排除：Defender 无拦截记录、Code Integrity 无阻断、系统无 `gameflt` 过滤驱动。

### 那份 payload 为什么不可用

清单声明了 `<rescap:Capability Name="appLicensing" />`，`MicrosoftGame.Config` 显示这是 GDK/PC-Gaming 发行：

```xml
<StoreId>9MWR1NC6VQ6L</StoreId>
<TitleId>7bfd81c5</TitleId>
<MSAAppId>000000004C7A3E7D</MSAAppId>
<ExtendedAttribute Name="SandboxIds" Value="DNNMJM.0" />
<ExtendedAttribute Name="Scid" Value="00000000-0000-0000-0000-00007bfd81c5" />
```

payload 受 **Store app-licensing 门控**。在我们自签（`SignatureKind=Developer`）的上下文里许可校验不成立，
所以该文件对进程既不可读也不可映射。

> 这与 `KNOWHOW.md` §12 记录的 `.msixvc`/gameflt 属于同一类问题：**受许可保护的内容不存在合法的文件级复制/运行路径。**

### 解决方案（已实施并验证）

**改 `Identity Name`** → `PackageFullName` 必然不同 → 部署无从对账 → 我们的明文 payload 真正落盘。

```diff
- <Identity Name="ConcernedApe.StardewValleyPC" Publisher="CN=D966EC41-..." Version="1.6.60015.0" .../>
+ <Identity Name="ConcernedApe.StardewValleyPC.Backup" Publisher="CN=D966EC41-..." Version="1.6.60015.0" .../>
```

> 注意：改 `Identity Name` 后 `PackageFullName` 里的 publisher 哈希段**不变**（`__0c8vynj4cqe4e`），
> 因为它由 `Publisher` DN 派生。真正区分两个包的是 `Name` 段。

`MicrosoftGame.Config` 里的 `<Identity Name>` 同步修改，避免 GDK launcher 身份不一致。

**改完后的实测结果：**

```
ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e
  SignatureKind = Developer
  Status        = Ok
  安装位置       = D:\WindowsApps\ConcernedApe.StardewValleyPC.Backup_...

Stardew Valley.exe  ->  READABLE，SHA-256 与 D:\extracted 明文源完全一致
createdump.exe      ->  READABLE（正版商店包里这个是被拒的）
```

**并且 `rescap:appLicensing` 保留着的情况下，部署层并没有去重新加密我们的明文。**
这推翻了先前"保留许可声明可能导致 payload 被重新门控"的担忧 —— 门控的触发条件是
**复用已存在的受控 payload**，而不是清单里写了什么。

> 工具缺口：`ProcessingOptions` 只有 `CustomPublisher` / `CustomVersion`，**没有自定义包名的入口**。
> 本次是手工改清单绕过的。这个坑值得做成开关。

---

## 4. GUI "一直在加载"：原假设被证伪

### 曾经的假设（错的）

`MainWindow.xaml.cs` 里 `InitializeComponent()` 在 `new MainViewModel()` 之前，
而 `MainWindow.xaml` 全部用 `x:Bind`，且 `ViewModel` 是普通自动属性。
查生成的 `MainWindow.g.cs` 确实看到：

```csharp
private bool TryGet_ViewModel_IsSplashVisible(out bool val) {
    if (TryGet_ViewModel(out var obj) && obj != null) { val = obj.IsSplashVisible; return true; }
    ... return false;                      // VM 为 null 时返回 false
}
private void Invoke_M_BoolToVis_2104150268(int phase) {
    if (!TryGet_ViewModel_IsSplashVisible(out var p0)) { return; }   // 直接 return，Visibility 永不赋值
}
```

据此推断"绑定全死、splash 永不消失"。

### A/B 实测推翻

用 UIAutomation 枚举窗口元素，两种构造顺序各跑一次：

| 构造顺序 | 可见文本 |
|---|---|
| `InitializeComponent()` 先（原版） | `WinStore App Backup` / `Select App:` / `Certificate:` / **`Root CA: Valid until 2046-09-27`** / `Regenerate` / `Start` … **无 "Loading Apps..."** |
| `ViewModel = new MainViewModel()` 先 | 同上，**无 "Loading Apps..."** |

启动时间线（逐 200ms 轮询 UIA）：

```
t=0.52s  splash=True  certBound=False  elems=6
t=1.85s  splash=False certBound=True   elems=25     <- 加载完成
```

两种顺序**都能正常加载**，`CertificateStatus` 也正确绑定上了。
说明 `x:Bind` 在 VM 赋值后确实完成了重新求值并建立了 `INotifyPropertyChanged` 订阅。

**代码已还原为原顺序，未保留任何"修复"。**

### 真正的原因：打包期间零进度反馈

- 枚举已安装应用实测仅 **1.48 秒**（20+ 个应用），不是瓶颈。
- 真正慢的是 MakeAppx 打包 695 MB / 3829 个文件，**耗时 2m27s**。
- `AppPackageService.RunProcessAsync` 用 `ReadToEndAsync()` **全量缓冲** stdout，
  3829 行 `Processing "..."` 全部攒到最后一次性返回，中途不回调任何进度。
- `CreateAppxPackageAsync` 只在开始和结束各报一次 `statusCallback`。
- GUI 侧 `InfoText` 是单行文本 + `ProgressBar IsIndeterminate="True"`，无百分比。

于是打包那 2 分半钟界面**完全静止**，唯一的动态元素是启动时的 `ProgressRing`。
用户看到的"一直在加载"就是这个。

**未实施**（用户本次选择先记录不改）：把 `RunProcessAsync` 改为逐行读取并回调进度，
配合 `InfoText` 显示 `已打包 1200/3829`，或加 `ProgressBar` 百分比。

---

## 5. 决定性验证：商店包的游戏本体确实是许可门控的

> ⚠️ **本节的发现并非首次。** 2026-09-27 已经在
> `D:\wsapp\gamepoc\docs\gdk-exe-extraction-analysis.md`（**在本仓库之外**，
> 是 MCLauncher / MSIXVC 提取原理分析的产物，见
> [WSAppBak-END-TO-END.md](WSAppBak-END-TO-END.md) 第二节）里记录过。
> 当时在 `D:\game\Stardew Valley\Content` 上测得：
>
> | 文件 | 大小 | 可读 |
> |---|---|---|
> | `Stardew Valley.exe` | 158,208 | ✗ |
> | `createdump.exe` | 58,208 | ✗ |
> | `Stardew Valley.dll` | 6,614,528 | ✓ |
> | `gamelaunchhelper.exe` | 100,728 | ✓ |
>
> **和本节下面第二次测出的结果完全一致。** 也就是说第一轮"per-file 门控"这个推理，
> 当时已经有实测支撑了；本轮在**新装的正版包**上复测，只是把它从"针对某个目录"提升为
> "该游戏的通用行为"。

§3 里"payload 受 Store app-licensing 门控"这个判断，第一轮只能靠推理。第二轮拿到了一次
**全新、正版、能正常游玩的商店安装**，可以做对照实验，结论于是从推测变成了事实。

在那个**正常运行**的 Store 包里逐个文件试读：

```
DENIED  : Stardew Valley.exe (158208)   createdump.exe (58208)
READABLE: gamelaunchhelper.exe (100848), Stardew Valley.dll, Galaxy64.dll,
          coreclr.dll, hostfxr.dll, appxmanifest.xml, MicrosoftGame.Config,
          Square150x150Logo.png, StoreLogo.png, ...（其余全部可读）
```

两个被拒的恰好是 **.NET apphost**；原生 exe `gamelaunchhelper.exe` 反而可读。

### 这一组对照说明了三件事

1. **门控是按文件的，不是整包加密。** 如果是整包 XVD/MSIXVC 加密，所有文件都该读不了。
2. **`gamelaunchhelper.exe` 必须保持明文可执行** —— 它正是去谈许可的那个组件，门控不能把它也关掉。
   这解释了为什么 `.msixvc` 走 XVD 路径时是"整包读不了"，而这里是"只有游戏本体读不了"。
3. **这与 WSAppBak 重打包毫无关系。** 正版安装本来就是这样。我们打的明文从未落盘（§3），
   所以之前那个 `216` 的完整因果链是：

   ```
   Identity Name 未改
     -> PackageFullName 撞车
       -> 部署对账，复用旧的受控 payload（时间戳全是 2025 为证）
         -> 游戏本体是许可门控形态，对自签上下文不可读/不可映射
           -> CreateProcess 返回 216
             -> Windows 弹"不支持的 16 位应用程序"
   ```

### 顺带确认了输入来源

`D:\extracted\Stardew Valley.exe` 的 SHA-256 是：

```
2b8bc39e9bf6a015a8dafa61789a6a99498b1e3090d1825b8f476b38825bd7f1
```

与 `gdk-exe-extraction-analysis.md` §F 记录的、从包身份进程
（`Invoke-CommandInDesktopPackage` → `CopyFileW`）提取出来的明文**完全一致**。
头部熵 6.262（密文会 > 7.9）。

**所以 `D:\extracted` 是门控目录的明文化产物，而不是安装目录的直接拷贝。**
这一点是 §3 成立的前提：我们打的输入本来就是明文。

---

## 6. 第四个坑：包能激活但入口秒退

改完 `Identity Name` 后 payload 正常落盘、游戏本体直接跑也能起来，但走正常入口（AUMID 激活）时：

```
13:21:39  210  创建桌面 AppX 容器
13:21:39  201  创建进程 17412
13:21:39  211  进程加入容器
13:21:39  217  销毁容器        <- 进程已经没了
```

直接跑入口程序拿到退出码：

```
gamelaunchhelper.exe -> exit code -2015035335
                     -> 0x87E50039
```

`0x87E50039` 落在 **`0x87Exxxx` Gaming Services 错误段**，与 `.msixvc` 落盘失败时的 `0x87E00010`（§7）同段。
`Application` 日志里**没有任何崩溃记录** —— 它不是崩了，是主动放弃。

原因清楚：`gamelaunchhelper` 是 GDK 的许可启动器，自签上下文里拿不到 Store 授权。
**而 payload 里的游戏本体是明文可读的，所以这个失败完全不影响游戏本体运行**
—— 手动跑 exe 就能玩，这也解释了这个失败为什么可以绕过而不是必须修。

### 处理：绕过 launcher

```diff
- <Application Id="Game" Executable="GameLaunchHelper.exe" EntryPoint="Windows.FullTrustApplication">
+ <Application Id="Game" Executable="Stardew Valley.exe"      EntryPoint="Windows.FullTrustApplication">

- <rescap:Capability Name="appLicensing" />
```

去掉 `appLicensing` 是因为 launcher 已经不在了，这个能力没人用。`Publisher` 保持不变，
所以叶证书 subject 仍与清单一致（否则 SignTool 会拒）。

### 结果

```
ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e
  SignatureKind = Developer   Status = Ok   装在 D:\WindowsApps

AUMID 激活 -> 210 创建容器 / 201 创建进程 / 211 加入容器
            （没有 217 销毁容器）
pid -> Stardew Valley.exe   窗口 'Stardew Valley'  class=SDL_app
```

**开始菜单可正常启动，可游玩。**

### 代价（明确记录）

绕过 launcher 意味着 `galaxy64.dll`（Galaxy SDK）拿不到 `MicrosoftGame.Config` 的初始化，
`DesktopRegistration` 里的 `ModFolder` 注册和 `KnownDependency VC14` 也不再走。
**单机游玩不受影响**（已实测），成就/联机等 Store 功能不会有。
需要联机时装回 v1（`Executable` 指回 `GameLaunchHelper.exe`）手动跑 exe 即可。

---

## 7. 支线：`.msixvc` 重新安装失败 `0x87E00010`

与 WSAppBak 无关，是 `.msixvc` 落盘路径自己的问题。

```
Microsoft-Windows-AppXDeploymentServer/Operational
12:05:37 / 12:06:09 / 12:08:17   三次尝试，错误码完全相同
  MsixvcStagingSession::StagePackage 失败，出现错误 0x87E00010
  对外表现为 0x80073CF9（包无法暂存）
```

每次约 6 秒，建完目标目录后失败并回滚（事件 472/498 → 移入 `Deleted`），回滚干净、无残留。

### 逐条排除

| 怀疑 | 结论 |
|---|---|
| 磁盘空间 | D: 剩 23 GB，包才 694 MB |
| D: 目标卷有问题 | 排除。`D:\WindowsApps` 已成功暂存 5 个 MSIXVC 游戏（Hades II / BlazBlue / Ball X Pit / ProjectElvis / Patagonia） |
| 换到 `D:\gamenew` 有关 | 无关。包的目标是 `D:\WindowsApps`，与 `D:\gamenew` 是两回事；换目录之前 D: 就已正常暂存 |
| GamingServices 挂了 | 排除。服务全 Running，`Microsoft.GamingServices 38.117.18001.0` / `Microsoft.GamingApp 2609.1001.16.0` 均 `Status=Ok`；当天 11:12 INSIDE 刚装成功 |
| 日志里的 VCLibs 依赖告警 | **红鲱鱼**，见下 |
| 下载被截断 | 看起来完整（`msft-xvd` + 版本 0x41 在 0x200，大小正好 512 对齐 = 1421728×512）。无 XVD 解析器，只能说"看起来对" |

**VCLibs 告警为什么是红鲱鱼：**

```
包 Microsoft.VCLibs.140.00.UWPDesktop_14.0.30704.0_x64 不满足依赖项
原因：The package's version is lower than the required MinVersion.
```

但实际注册的 x64 版本是 **14.0.33728.0**，正好等于清单要求的 MinVersion。日志里那个 `14.0.30704.0`
是 `C:\Program Files\WindowsApps` 里一份 **2025/6/16 的陈旧残留、已不再注册**。
而且 Hades II / Ball X Pit / BlazBlue 要求的是**一模一样的 `>= 14.0.33728.0`**，都装成功了。
该事件是"信息"级别，staging 又往下跑了 6 秒。**不是原因。**

`0x87E00010` 的确切含义未能确定（未出现在任何可读日志中）。
Store 日志里的 license manager 报错（`0x800703f0` / `0x80070490` / `0x803f800a`）是**背景噪音** ——
全天反复出现，Xbox app 正常工作时也有。

**最终绕过方式：改用 Xbox app 正常安装，一次成功。**

---

## 8. 产物与路径清单

| 用途 | 路径 |
|---|---|
| v1 appx（入口 = `GameLaunchHelper.exe`，保留 `appLicensing`） | `D:\wsappbak_repack\extracted_test.appx`  492,247,509 B |
| v2 appx（入口 = 游戏本体，无 `appLicensing`）**← 最终采用** | `D:\wsappbak_repack2\extracted_test.appx`  492,247,490 B |
| 安装位置（D:） | `D:\WindowsApps\ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e` |
| AUMID | `ConcernedApe.StardewValleyPC.Backup_0c8vynj4cqe4e!Game` |
| Xbox 正版包（全程未改动） | `D:\WindowsApps\ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e` |
| 明文源目录 | `D:\extracted\` |
| 清单工作副本（三处改动都在这） | `D:\extracted_test\appxmanifest.xml` |
| GDK 配置（Identity 同步改） | `D:\extracted_test\MicrosoftGame.Config` |

**清单相对原始版本共三处改动：**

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

---

## 9. 复现命令

```powershell
# 1) CLI 复现打包失败
$exe = "...\WSAppBak\bin\x64\Debug\net6.0-windows10.0.19041.0\win10-x64\WSAppBak.exe"
& $exe --cli --folder D:\extracted --output C:\temp\out

# 2) 隔离 ForegroundText（最小复现）
makeappx.exe pack /d <含清单的目录> /p test.appx /l /o
# -> 删掉 uap:VisualElements 上的 ForegroundText 后 exit 0

# 3) 校验产物
makeappx.exe unpack /p out.appx /d unpacked /nv
signtool.exe verify /pa out.appx

# 4) 定位安装后启动失败的错误码
$p = "$inst\Stardew Valley.exe"
try { Start-Process $p -WorkingDirectory $inst -PassThru }
catch { $_.Exception.InnerException.NativeErrorCode }   # 216

# 5) 看 payload 有没有被替换
Get-ChildItem $inst -File | Select-Object Name, LastWriteTime

# 6) 证明门控是按文件的（逐个试读）
foreach ($f in 'Stardew Valley.exe','createdump.exe','gamelaunchhelper.exe','Stardew Valley.dll') {
  try { $s=[IO.File]::OpenRead("$inst\$f"); $s.Close(); "$f READABLE" }
  catch { "$f DENIED" }
}

# 7) 入口秒退的真实退出码
$gl = Start-Process "$inst\gamelaunchhelper.exe" -WorkingDirectory $inst -PassThru
$gl.WaitForExit(20000)
'{0:X8}' -f ([uint64]4294967296 + $gl.ExitCode)     # 0x87E50039
```

**三处清单改动的最小 diff**（相对 `D:\extracted\appxmanifest.xml`）见 §8。
**整个流程的完整复盘**见 [WSAppBak-END-TO-END.md](WSAppBak-END-TO-END.md)。

---

## 10. 待办

按优先级排列。前两条是这次实战暴露出来的**真实功能缺口**。

- [ ] **`ProcessingOptions` 增加 `CustomPackageName`** —— 最高优先级。本次手工改清单才绕过
      身份撞车（§3），而这个坑非常隐蔽：安装报 `Status=Ok`、无任何错误，只是 payload 没被替换，
      要靠时间戳对比才发现。工具应该提供开关。
- [ ] **安装前置检查**：若目标 `PackageFullName` 已存在且 `SignatureKind` 为 `Store`，
      提示"会复用现有受控 payload，建议先卸载或改包名"，避免用户重蹈覆辙（§3）。
- [ ] 打包前自动清洗清单中的 GDK-only 属性（`ForegroundText` 等），或加 `--sanitize-manifest` 开关（§1）。
- [ ] 入口点可配置：允许把 `Executable` 从 `GameLaunchHelper.exe` 改为游戏本体，
      以支持"绕过许可启动器"这类场景（§6）。
- [ ] `PackageProcessingService.GetOutputFilePath()` 改为按目标路径 + 大小校验，失败时清理半成品（§2）。
- [ ] `AppPackageService.RunProcessAsync` 改逐行读取，回调打包进度（§4）。
- [ ] GUI 日志：`%TEMP%\WSAppBak_Crash.log` 里有旧构建的 `REGDB_E_CLASSNOTREG` 记录，
      对应 WinUI bootstrap 失败的历史问题（消息串 `Fallback Crash Log` 在当前源码中已不存在），
      建议加日志轮转避免误读。
- [ ] `.msixvc` 落盘失败 `0x87E00010` 的确切含义仍未确定（§7），
      需要管理员权限的 Xbox/Gaming Services 侧诊断。

---

## 11. 方法论沉淀

这次排查里有几条可复用的经验：

1. **时间戳是最快的照妖镜。** 安装报 `Status=Ok`、日志无错误，但 payload 时间戳比 OPC 元数据旧一年 ——
   一次 `Get-ChildItem | Select Name, LastWriteTime` 就锁定了"payload 没被替换"。
2. **能拿到一个"正常工作的对照组"，价值超过任何推理。** 第一轮只能推理"per-file 门控"；
   第二轮在正版安装上逐文件试读，5 行输出就把推测变成了事实。
3. **区分"崩了"和"主动拒绝"。** `gamelaunchhelper` 退出时 `Application` 日志一片干净 ——
   这说明是 `0x87E50039` 主动退出，不是崩溃，方向应该是"为什么它拒绝"而不是"它为什么崩"。
4. **错误码段能定位子系统。** `0x87Exxxx` 是 Gaming Services 段。`0x87E00010`（落盘）和
   `0x87E50039`（启动器）同段，一眼就能看出是同一套许可体系在两个不同环节拦人。
5. **红鲱鱼要证伪而不是解释。** 日志里那条 VCLibs 依赖告警看着很可疑，但同版本要求的其他
   5 个游戏都装成功了 —— 对照一下就知道它不是原因。
6. **A/B 实测推翻自己的假设。** 第四节的 `x:Bind` 死绑定假设，代码分析看着无懈可击，
   UIAutomation 跑两种构造顺序一对比就推翻了。**代码已还原，没留下假修复。**
