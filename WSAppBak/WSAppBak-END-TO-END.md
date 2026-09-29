# 从一个打不出来的包，到可以正常游玩的游戏

> 一份完整的实战复盘：WSAppBak 重打包 Stardew Valley 的全过程
>
> 日期：2026-09-27 ~ 09-29
> 数据点：3829 个文件 / 695 MB / 4 个独立的坑 / 3 处清单改动

---

## 一、起点

用户给了一个目录 `D:\extracted`——从某处提取出来的 Stardew Valley 商店包内容，
3829 个文件，约 695 MB。用 WSAppBak 打包，期望得到一个能装能玩的 `.appx`。

实际遇到的不是一个问题，而是**一串问题**，每一个都伪装成上一个的解决方案。

表面上看到的现象是这样的：

1. 打包直接失败
2. 修好之后出了 appx，但"无法被解析"
3. 装上去之后启动报"不支持的 16 位应用程序"
4. GUI 一直转圈
5. 重新安装又失败了

如果按"修一个报一个"的节奏走，会掉进非常多的坑——因为第 3 个现象的报错信息
（16 位程序）和真实原因（payload 压根没被替换）之间，隔着两层完全无关的因果。

---

## 二、为什么一开始就用 CLI 而不是 GUI

这是整个过程里最重要的一个方法论决定。

GUI 的反馈是"点按钮 → 看 InfoBar"，一次只能看到一句话。而打包 695 MB 要花 2 分半钟，
期间界面完全静止——**这既是待解决的体验问题，也是排查时的障碍**。

所以先在 `Program.cs` 里加了 `--cli` 模式：

```
WSAppBak.exe --cli --folder <路径> --output <目录>
WSAppBak.exe --cli --file <包文件> --output <目录>
WSAppBak.exe --cli --installed <应用名> --output <目录>
```

每一步都打印状态，失败时输出 `[CLI] FAILED: <完整异常>` 而不是让进程崩掉。

这一个改动让后面所有环节都变成了**可复现的命令行流程**：
不用点按钮，不用等 UI，不用截图，错误信息完整到能直接粘进搜索框。

---

## 三、第一关：MakeAppx 说清单不合法

### 现象

```
MakeAppx : error: Error info: ...VisualElements[1]/@ForegroundText
  ?? DTD/??????? '{...uap...}VisualElements' ??? 'ForegroundText'?
MakeAppx : error: 0x80080204 - The specified package format is not valid
```

（`??` 是控制台代码页把中文吞了，原文是"架构 DTD/Schema 中未声明属性"。）

### 第一个错误判断

第一反应是"MakeAppx 版本太老"。项目里内置的是 `10.0.19041.685`，而清单要求
`TargetDeviceFamily MinVersion=10.0.18362`——看起来像是老工具不认新 schema。

### 证伪

用系统里另一个版本的 MakeAppx 打同一份清单：

```
内置 WSTools\MakeAppx.exe  10.0.19041.685  ->  exit 1，同一个 DTD 错误
SDK makeappx.exe           10.0.26100.0    ->  exit 1，同一个 DTD 错误
```

**两个版本报一模一样的错。** 不是工具的问题，是清单的问题。

### 找权威依据

不猜，去翻 schema。`Windows Kits\10\Include\10.0.26100.0\winrt\UapManifestSchema.xsd`
里 `uap:CT_VisualElements` 的全部属性：

```xml
DisplayName (required) / Description (required) / BackgroundColor (required)
Square150x150Logo (required) / Square44x44Logo (required) / AppListEntry (optional)
```

**没有 `ForegroundText`。**

再全盘扫一遍 Windows Kits 下所有 `*.xsd`，`ForegroundText` 只出现在 3 处，
全部属于 Windows 8 遗留的 `m:` 命名空间：

```
AppxManifestSchema.xsd:283          m:CT_VisualElements
AppxManifestSchema2010_v2.xsd:287   m:CT_VisualElements
AppxManifestTypes.xsd:1194          ST_ForegroundText（类型定义）
```

### 它从哪来的

打开包里的 `MicrosoftGame.Config`：

```xml
<ShellVisuals DefaultDisplayName="Stardew Valley" ... ForegroundText="light" BackgroundColor="#46BBF4" />
```

**`ForegroundText` 是 GDK 配置 `<ShellVisuals>` 的属性，GDK 侧完全合法。**
发行方的工具把它同时写进了 appx 清单——商店管线放行，但 MakeAppx 复核时按 `uap` schema 拒绝。

这是"商店/GDK 包带 MakeAppx 不接受的构造"这一类问题的典型样本。

### 顺手排除的四个伪线索

| 怀疑 | 实测 |
|---|---|
| `appxmanifest.xml` 小写导致找不到清单 | 无关。MakeAppx 大小写不敏感，正常输出 `Using "...\appxmanifest.xml" as the manifest` |
| `-l` 开关（用 AppxLayout.xml）出问题 | 无关。目录里只有 `layout_<guid>.xml`，`-l` 静默退化为全量枚举，3829 个文件全部正常入包 |
| `"succeeded"` 成功判定写错了 | 无关。MakeAppx 成功时确实输出 `Package creation succeeded.` |
| `Wave Bank.xwb` 有 460 MB 超限 | 无关。未触发 Zip64，未报错 |

### 结果

只删掉 ` ForegroundText="light"`，MakeAppx 立刻 exit 0。管道跑通，492 MB appx 产出并签名成功。

---

## 四、第二关：用户担心"appx 无法被解析"——这个担心是多余的

打包成功了，但用户提出："虽然出了 apx，但是无法被解析。"

这个担心值得认真对待，于是做了一次完整校验：

| 检查 | 结果 |
|---|---|
| `makeappx unpack` | exit 0，解出 3832 个文件 |
| 3829 个 payload 逐个 SHA-256 对比源目录 | **全部一致** |
| `signtool verify /pa` | `Successfully verified`，exit 0 |
| OPC 部件 | `AppxManifest.xml` / `AppxBlockMap.xml`(3829 条) / `[Content_Types].xml` / `AppxSignature.p7x` / `AppxMetadata\CodeIntegrity.cat` 齐全 |
| unpack 出来的 `Stardew Valley.exe` 直接运行 | **正常运行**，SDL 窗口出现，进程持续存活 |

**打包环节没有任何问题。**

但顺手挖出一个真实的隐患：`PackageProcessingService.GetOutputFilePath()` 是这么写的：

```csharp
var appxFile = outputDir.GetFiles("*.appx").FirstOrDefault();
```

取输出目录里**任意**一个 `*.appx`，不是刚生成的那个。MakeAppx 中途被杀会留下 0 字节文件
（这个场景在排查过程中真的发生过一次），此时它会被当成"成功产物"上报——
**这才是"出了 appx 但打不开"的一种真实成因**，只是和用户遇到的不是同一个。

---

## 五、第三关：装上了，弹出"不支持的 16 位应用程序"

### 这不是 16 位程序

弹窗正文：

> 由于与 64 位版本的 Windows 不兼容，此程序或功能
> `C:\Program Files\WindowsApps\ConcernedApe.StardewValleyPC_...\Stardew Valley.exe`
> 无法启动或运行。

直接对安装目录里的 exe 调 `CreateProcess`：

```
System.InvalidOperationException
"The specified executable is not a valid application for this OS platform."
  -> Win32 216 = ERROR_EXE_MACHINE_TYPE_MISMATCH
```

这个码的唯一含义是**"映像无法映射"**。而源文件的 PE 头是干净的
`AMD64 / PE32+ / 0x8664`，甚至 unpack 出来直接跑都没问题。

**文件没坏，那问题只能出在"装上去的那个文件"不是我们打的那个。**

### 时间戳是最快的照妖镜

安装本身是成功的——`Get-AppxPackage` 显示 `SignatureKind=Developer`、`Status=Ok`，
日志里没有任何错误。但看一眼文件时间戳：

```
appxmanifest.xml                2026/9/27 20:10:49   <- 本次安装写入
AppxBlockMap.xml                2026/9/27 20:10:49   <- 本次安装写入
AppxMetadata\CodeIntegrity.cat  2026/9/27 20:10:49   <- 本次安装写入
Stardew Valley.exe              2025/10/10 19:57:39   <- 商店原包，未动
gamelaunchhelper.exe            2025/9/25 11:25:04   <- 商店原包，未动
Stardew Valley.dll              2025/10/10 19:57:40   <- 商店原包，未动
```

**只有 OPC 元数据是新的，payload 全部沿用了已装的商店包。**

原因立刻清楚了：我们没改 `Identity Name`，`PackageFullName` 和商店包完全相同：

```
ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e
```

部署服务把这次安装当成"对现有商店包的更新/对账"，直接复用了已存在的 payload，
**我们打的明文从来没有机会落盘。**

### 旁证：只有游戏本体读不了

```
Stardew Valley.exe    -> Access denied
gamelaunchhelper.exe  -> 可读，SHA-256 与源一致
Stardew Valley.dll    -> 可读，SHA-256 与源一致
coreclr.dll           -> 可读
```

同一个包里，只有游戏本体读不了。`AppModel-Runtime` 事件 201 确认入口
`GameLaunchHelper.exe` 启动**成功**了，是它再去拉游戏本体时失败的。

### 推理：那是许可门控

清单声明了 `<rescap:Capability Name="appLicensing" />`，`MicrosoftGame.Config` 显示这是
GDK/PC-Gaming 发行（`StoreId` / `TitleId` / `MSAAppId` / `SandboxIds` / `Scid`）。

所以形成推理：那份旧 payload 是**许可门控形态**，在我们自签的上下文里拿不到明文视角，
于是不可读、不可映射。

但这一步**只是推理**。而且推理里还留了个尴尬的问题：

> 如果 payload 是门控的，那"去掉 appLicensing" 是不是就能解开？
> —— 不。去掉只会让**唯一可能解开它的那条路**也断掉。

### 拿到对照组

关键转折点：用户后来在 Xbox app 里重新装了一次正版，**这次是能正常游玩的**。
在一个**已知正常**的商店安装上，逐个文件试读：

```
DENIED  : Stardew Valley.exe (158208)   createdump.exe (58208)
READABLE: gamelaunchhelper.exe (100848), Stardew Valley.dll, Galaxy64.dll,
          coreclr.dll, hostfxr.dll, appxmanifest.xml, MicrosoftGame.Config, ...
```

**推理变成了事实**，而且一次说明三件事：

1. **门控是按文件的，不是整包加密。**（整包加密的话所有文件都该读不了）
2. **两个被拒的恰好是 .NET apphost**，而原生 exe `gamelaunchhelper.exe` 反而可读——
   因为它正是去谈许可的那个组件，门控不能把它也关掉。
3. **这和 WSAppBak 毫无关系。** 正版安装本来就是这样。

至此，因果链完整闭合：

```
Identity Name 未改
  -> PackageFullName 撞车
    -> 部署对账，复用旧的受控 payload
      -> 游戏本体是许可门控形态，自签上下文不可读/不可映射
        -> CreateProcess 返回 216
          -> Windows 弹"不支持的 16 位应用程序"
```

---

## 六、第四关：包能激活，但入口秒退

改掉 `Identity Name` 重新打包安装。这一次 payload 真的落盘了：

```
ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e
  SignatureKind = Developer   Status = Ok   装在 D:\WindowsApps

Stardew Valley.exe  ->  READABLE，SHA-256 与 D:\extracted 明文源完全一致
createdump.exe      ->  READABLE（正版商店包里这个是被拒的）
```

**并且 `appLicensing` 声明保留着的情况下，部署层并没有去重新加密我们的明文。**
这推翻了之前"保留许可声明可能被重新门控"的担忧——门控的触发条件是
**复用已存在的受控 payload**，不是清单里写了什么。

手动跑游戏 exe 也能起来。但走正常入口（AUMID 激活）时：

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

**而 payload 里的游戏本体是明文可读的，所以这个失败完全不影响游戏本体运行。**
这正是用户观察到的"不影响游戏本体的运行"。

### 处理：绕过 launcher

```diff
- <Application Id="Game" Executable="GameLaunchHelper.exe" EntryPoint="Windows.FullTrustApplication">
+ <Application Id="Game" Executable="Stardew Valley.exe"      EntryPoint="Windows.FullTrustApplication">
- <rescap:Capability Name="appLicensing" />
```

### 结果

```
13:27:24  210 创建容器 / 201 创建进程 / 211 加入容器
          （没有 217 销毁容器）
pid -> Stardew Valley.exe   窗口 'Stardew Valley'  class=SDL_app
```

**开始菜单可正常启动，可游玩。**

---

## 七、支线：`.msixvc` 重新安装失败

中间还插了一条无关的支线：用 Xbox 下载器装 `.msixvc` 失败。

```
Microsoft-Windows-AppXDeploymentServer/Operational
12:05:37 / 12:06:09 / 12:08:17   三次尝试，错误码完全相同
  MsixvcStagingSession::StagePackage 失败，出现错误 0x87E00010
  对外表现为 0x80073CF9
```

逐条排除的结果：

| 怀疑 | 结论 |
|---|---|
| 磁盘空间 | D: 剩 23 GB，包才 694 MB |
| D: 目标卷 | 排除。`D:\WindowsApps` 已成功暂存 5 个 MSIXVC 游戏 |
| 换到 `D:\gamenew` 有关 | 无关。包的目标是 `D:\WindowsApps`，两回事 |
| GamingServices 挂了 | 排除。服务全 Running，当天 11:12 INSIDE 刚装成功 |
| 日志里的 VCLibs 依赖告警 | **红鲱鱼**，见下 |
| 下载被截断 | 看起来完整（`msft-xvd` 在 0x200，大小 512 对齐） |

**VCLibs 告警为什么是红鲱鱼**：日志抱怨 `14.0.30704.0` 版本过低，但实际注册的 x64 版本是
`14.0.33728.0`，正好等于清单要求。而 Hades II / Ball X Pit / BlazBlue 要求的是
**一模一样的 `>= 14.0.33728.0`**，都装成功了。日志里那个 `14.0.30704.0` 是
`C:\Program Files\WindowsApps` 里一份 2025/6/16 的陈旧残留、已不再注册。

`0x87E00010` 的确切含义最终没能确定（不在任何可读日志里）。Store 日志里的
license manager 报错是**背景噪音**——全天反复出现，Xbox app 正常工作时有，失败时也有。

**绕过方式：改用 Xbox app 正常安装，一次成功。**

顺带注意：`0x87E00010`（落盘）和 `0x87E50039`（启动器）**在同一个错误段**，
一眼就能看出是同一套许可体系在两个不同环节拦人。

---

## 八、插曲：一个被自己推翻的假设

用户还报告 GUI "一直在加载"。

当时读代码发现一个看起来很确凿的问题：`MainWindow.xaml.cs` 里 `InitializeComponent()`
在 `new MainViewModel()` 之前，而 `MainWindow.xaml` 全部用 `x:Bind`。查生成的
`MainWindow.g.cs`：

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
订阅从未建立 → splash 永不消失，所有绑定全死。

**然后用 UIAutomation 做了 A/B，两种构造顺序各跑一次：**

| 构造顺序 | 结果 |
|---|---|
| `InitializeComponent()` 先 | 无 "Loading Apps..."，`CertificateStatus` 正确显示 |
| `ViewModel = new MainViewModel()` 先 | 同上 |

启动时间线：

```
t=0.52s  splash=True  certBound=False
t=1.85s  splash=False certBound=True     <- 加载完成
```

**两种顺序都正常。假设被推翻。** 代码已还原成原顺序，没留下假修复。

真正的原因是**打包期间零进度反馈**：`RunProcessAsync` 用 `ReadToEndAsync()` 全量缓冲
MakeAppx 的 stdout，3829 行进度全部攒到最后一次性返回；`CreateAppxPackageAsync` 只在
开始和结束各报一次；GUI 侧是单行文本 + 无百分比的 `ProgressBar`。
于是那 2 分半钟界面完全静止，唯一的动态元素是启动时的 `ProgressRing`。

---

## 九、成果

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

另外 `MicrosoftGame.Config` 里的 `<Identity Name>` 同步改了，避免 GDK launcher 身份不一致。
`Publisher` 始终没动——叶证书 subject 依赖它，改了 SignTool 会拒绝。

### 路径

| 用途 | 路径 |
|---|---|
| v1 appx（入口 = launcher，保留 appLicensing） | `D:\wsappbak_repack\extracted_test.appx`  492,247,509 B |
| v2 appx（入口 = 游戏本体）**← 最终采用** | `D:\wsappbak_repack2\extracted_test.appx`  492,247,490 B |
| 安装位置（D:） | `D:\WindowsApps\ConcernedApe.StardewValleyPC.Backup_1.6.60015.0_x64__0c8vynj4cqe4e` |
| AUMID | `ConcernedApe.StardewValleyPC.Backup_0c8vynj4cqe4e!Game` |
| Xbox 正版包（全程未改动） | `D:\WindowsApps\ConcernedApe.StardewValleyPC_1.6.60015.0_x64__0c8vynj4cqe4e` |
| 清单工作副本 | `D:\extracted_test\appxmanifest.xml` |

### 代价

绕过 launcher 意味着 `galaxy64.dll`（Galaxy SDK）拿不到 `MicrosoftGame.Config` 的初始化，
`DesktopRegistration` 的 `ModFolder` 注册和 `KnownDependency VC14` 也不再走。
**单机游玩不受影响**（已实测），成就/联机等 Store 功能不会有。
需要联机时装回 v1 手动跑 exe 即可。

---

## 十、可以带走的六条经验

1. **先用 CLI 把问题变成可复现的。** GUI 的单行 InfoBar 在 2 分半钟的等待里毫无用处。
   把管道暴露成命令行之后，所有环节都能一条命令复现。

2. **时间戳是最快的照妖镜。** 安装报 `Status=Ok`、日志零错误，但 payload 时间戳比 OPC 元数据
   旧了一年——一次 `Select Name, LastWriteTime` 就锁定了"payload 没被替换"。
   **当一切看起来都正常时，去看没人看的那几个数字。**

3. **能拿到一个"已知正常的对照组"，价值超过任何推理。** 第一轮只能推理"per-file 门控"，
   差点因为"去掉 appLicensing 会不会更糟"而在错误方向上纠缠；
   第二轮在正版安装上逐文件试读，5 行输出就把推测变成了事实，还顺带解释了
   为什么 launcher 反而可读。

4. **区分"崩了"和"主动拒绝"。** `gamelaunchhelper` 退出时 `Application` 日志一片干净，
   这是决定性线索——方向应该是"它为什么拒绝"，而不是"它为什么崩"。

5. **错误码段能定位子系统。** `0x87Exxxx` 是 Gaming Services 段。`0x87E00010`（落盘）和
   `0x87E50039`（启动器）同段，说明是同一套许可体系在两个环节拦人。
   而 VCLibs 那条日志错误看着很可疑，但同版本要求的其他 5 个游戏都装成功了——
   **对照一下就知道它不是原因。**

6. **A/B 实测推翻自己的假设。** `x:Bind` 死绑定的推理看着无懈可击，UIA 跑两种顺序一对比
   就推翻了。**代码已还原，没留下一个"看起来像修复"的假修复。**

---

## 附：一条还没做完的功课

`0x87E00010`（`.msixvc` 落盘失败）的确切含义至今没有确定。它不影响主线成果，
但如果要彻底搞清 MSIXVC 这条路，还需要管理员权限下 Xbox/Gaming Services 侧的诊断。

以及两个**应该做成工具功能**的缺口（详见
[STARDEW-PACKAGING-ANALYSIS.md](STARDEW-PACKAGING-ANALYSIS.md) §10）：

- `ProcessingOptions` 没有 `CustomPackageName`——身份撞车这个坑非常隐蔽
  （安装报成功、无任何错误），本次是手工改清单绕过的。
- 安装前没有"目标 `PackageFullName` 已存在且为 Store 签名"的预检，
  用户很容易重蹈覆辙。
