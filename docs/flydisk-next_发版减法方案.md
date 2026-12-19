# flydisk-next 发版减法方案（功能盘点 + 砍功能清单）

> 用途：**代理的工作草稿本**，不是给用户看的正式文档。正式问题清单见
> [`next分支讨论二.md`](next分支讨论二.md)（§五，73 条 S/M/L）与
> [`flydisk-next分支审查_问题清单.md`](flydisk-next分支审查_问题清单.md)（§1–§4，A/B/C）。
>
> 基线：
> - **减法对象** = `feature/dual-mode` @ `607ccb1`（本地分支 `xuanjade-next`）；
> - **对照基线** = `ff9c57f`（用户自己的 0.1.8-beta，也是两条分支的 merge-base）；
> - **旧界面参考点** = `b660dbb`（`2d66250 界面重构` 的父提交，2026-12-09，**无 AntdUI**，含 `ModeManage`）。

## 0. 要解决的问题

不是「bug 太多」，是**没有冻结线**：只有一条 `feature/dual-mode`，开发者每轮收到反馈就一边修一边加新功能，
修复和新 bug 混在同一批提交里 → 永远修不完、永远发不出。

流程解：`xuanjade-next` 继续当实验田；从 `607ccb1` 拉 **`release/0.9`**，只接受**减法 + bug 修复**；发版物只从它出。

**已明确的取舍口径（2026-12-19 用户拍板）**：
- **写回不对外发布**：三档模式删入口 + `DiskModes` 一律强制安全；写回代码原样保留，不删。
- **旧界面对外**：回退新界面（参考 `b660dbb` 略作适配）；温度 / 卡片 / 小知识 / 启动动画等**花边全不要**。
- **现阶段只做主体功能**，花边等正式版再说。
- **没有老用户**：该版本未公开发布，用户自己清 `config.json`，不需要迁移/兼容逻辑。
- **L1 恢复默认开启**（`EnableMemoryCache` 默认 `true`，迁移代码里那句置 `false` 要去掉）。
- **砍法原则**：优先「删入口、不动代码」；但**体量大的**（整套新 UI）要**删彻底**（降体积），
  以及**不删彻底会残留 bug 的**也彻底删。逐项实施时自行判断。

## 1. 这个 fork 到底加了什么（相对 `ff9c57f`）

`ff9c57f`（0.1.8-beta）：写**透传**（注释明写"不做 WriteBack"）、L2 账本 **v4**、**远程形态还在**、顶部 `menuStrip1`、
无模式选择、无并行 target、无启动预热、无 SMART 查看器、无 `FlyDisk.ISCSI` 项目。

相对它的净增（**已扣除本轮砍单**）：

### 1.1 引擎 / 数据路径（真正的主体增量）

| # | 增量 | 主要文件 |
| --- | --- | --- |
| E1 | iSCSI 协议层项目化 + 性能（发送攒批、接收无锁入队、FUA / SynchronizeCache16） | `FlyDisk.ISCSI/` |
| E2 | 读并行外壳（**默认关**） | `Engine/ScsiParallelTarget.cs` |
| E3 | L1 无锁快路 + 按区间判定写代次回填 | `Engine/CacheService.cs`、`CachedPhysicalDisk.cs` |
| E4 | 双写守卫（0.1.8 没有） | `CachedPhysicalDisk.cs` |
| E5 | 启动预热 S2 | `TargetService` / `SsdCacheService` |
| E6 | 部分写合并（W7，写穿模式） | `CachedPhysicalDisk.cs` |
| E7 | L2 账本 v5（检查点 + 增量日志） | `L2LedgerLog.cs`、`L2LedgerFormat.cs`、`SsdCacheService.cs` |
| E8 | L2 可信判据 fail-closed | `L2TrustPolicy.cs`、`SmartCounters.cs` |
| E9 | 停止安全门 K（锁卷 → 克隆盘临时脱机 → 锁保持中登出） | `CloneVolumeFlush.cs`、`TargetService.cs` |
| E10 | 关机 15 s 预算 + 停止进度 / 跳过本轮 | `TargetService.cs` |
| E11 | worker 异常隔离 + 强杀残留清理 | `ScsiParallelTarget.cs`、`IscsiInitiator.cs` |
| E12 | 写回全链路（代码保留、**强制安全 ⇒ 不运行**） | `WriteBackBuffer/WriteBackJournal/JournalLocator/JournalUi` 等 |
| E13 | L2 校验容忍容器截断 | `L2Verify.cs` |

**E12 必须留一个尾巴**：`TargetService.cs:461` 的 `JournalStartup.Prepare` **不看模式**，只要盘上有残留
`wb.journal` 就 fail-closed。所以 `JournalUi.cs` 的分支框必须留着（否则有残留日志的盘启动直接卡住）。

### 1.2 界面（回退后）

回退到 `b660dbb` 的菜单式界面后，**几乎无净增**；只保留：
- 启动 DPI 取桌面窗口 DPI（`6a53849`）
- 异常兜底先于 UI 初始化（`cf67dc0`）
- 少量文案 / 路径修正（`f9ce319`）
- L2 管理的易用性改进（`639ca9a`，`b660dbb` 已含）
- 模式管理（`ModeManage.cs`）**存在但入口删除**，与三档模式同口径

删掉：AntdUI、左导航、卡片主页、温度 / SMART 卡片、小知识、启动遮罩、关于页、重联页、快捷工具页、
`SmartInfoForm`、`MessageForm`、动画时钟、无边框窗。

### 1.3 反而**变少**的

- **远程加速整体删除**（`RemotePeer` / `RemoteProtocol` / `RemoteForm` / 菜单 / 设置 / 帮助）。
- ~~**L1 默认关闭**~~ → 已拍板**恢复默认开启**（`DiskConfig.EnableMemoryCache = true`，
  `ConfigService` 迁移里那句 `config.EnableMemoryCache = false` 去掉）。
- `docs/iSCSI意外断联_分析报告.md` 删除；版本号 0.1.8-beta → 0.9.0-beta。

## 2. 砍单（按代码核对修正后）

### 2.1 直接删

| 砍什么 | 删哪些 | 消失 |
| --- | --- | --- |
| `FlyDisk.Rescue` 整个项目 | **硬删**：目录（6 文件）+ `FlyDisk.slnx:5`；**`volume_lock_probe.py` 不删**（A-3 门禁脚本） | S-09、S-10、M-29、L-19、L-20、L-21、L-23 |
| 开机自启 | `AutostartService.cs` + Settings 勾选 + 语言键 + 帮助文档 554 行 | L-15 |
| 测速 + 报告 | `Tools/BenchForm.cs`、`Tools/ReportForm.cs` + Tools 页按钮 + `OpenBench/OpenReport/GetSnapshotList` | M-31、L-22 |
| 启动遮罩 | `SplashForm.cs` + `Program.cs:248-283` | M-33 |
| 小知识 | `TriviaRotation.cs` + Form1 相关字段/方法 + Designer 三控件 + `ShowTrivia` | 无（纯减代码） |

### 2.2 三档模式：删入口 + 强制安全

入口三处：左导航「模式选择」、设置页「模式管理」按钮（`Settings.cs:442`）、主页卡片「模式」行（随界面回退消失）。
代码（`DiskModeConfig` / `CachePolicy.For` / 写回全套）**原样保留**。

强制安全的两条路：解析时忽略 `DiskModes`（一行改动）或 `Form1.BuildSessionConfig` 不再查条目。
**取前者**，条目文件内容不动，避免误删用户手写配置。

### 2.3 原草案里**不能执行**的三项（已更正）

1. **写回默认改安全 = 空操作**：默认本来就是安全，fork 没改过。
2. **「重新联机」不能回退到菜单**：新 UI 没有菜单栏。但界面回退后旧菜单回来，这条自动解决。
3. **装饰部分收益被高估**：只有 M-33 随遮罩消失；L-24 / L-25 / L-28 与遮罩无关（且随界面回退一并消失）。

### 2.4 L2 v5 退回 v4 = 大手术（暂缓）

涉及 `L2LedgerLog.cs`（519）、`L2LedgerFormat.cs`（299）、`SsdCacheService.cs`（2880）、`L2Verify.cs`。
倾向**保留 v5**，只修 S-07 / M-20 / L-07 / L-10 / L-11 / L-12。

### 2.5 FLUSH 通道（跳过）

默认 `ParallelTarget=false` 时这条路径不跑。**只把默认值由 `true` 改回 `false`**。

### 2.6 不砍，列必修

并行读本体（S-03、M-05、M-08）；L2 fail-closed 口径（M-21）；克隆盘安全门（S-04、S-05、S-06）；
停止 / 关机（S-08、M-12、M-13、M-14、M-17、M-23）；写回潜伏项（S-01、S-02，默认安全也建议修）。

## 3. 减法后的账

- 73 条 → **约 61 条**（实际消失 11–12 条）。
- 严重 10 → **必修 6**（S-02、S-03、S-04、S-05、S-06、S-08）；保留 L2 v5 则 +S-07 = 7。
- 写回默认安全 ⇒ S-01 / M-01~M-03 变**潜伏**，但 S-02（drain 放弃时连日志一起截断）仍建议修。

## 4. 已拍板（2026-12-19）

| 项 | 结论 |
| --- | --- |
| L1 默认值 | **恢复默认开启** |
| 写回 / 三档模式 | 删入口 + 强制安全；代码保留 |
| 旧界面 | 回退（参考 `b660dbb`），花边全删 |
| `SmartInfoForm` / SMART 查看器 | **删**（`AntdUI.Window`，只从 Tools 页进；留就得重写） |
| Rescue | **硬删**（git 可回退） |
| L2 账本 v5 | **保留**（只是读缓存索引，坏了的后果是缓存变冷；退回 v4 是大手术，风险更高）→ S-07 变必修 |
| 启动预热 S2 | 保留（`EnablePreheat` 默认 false，属主体功能） |
| 帮助文档 / AGENTS.md | **本轮同步** |
| `DiskAccessLibrary` gitlink | 实施批次 0：`git rm --cached` + `.gitignore` |

## 5. 施工进度

**批次 0 ✅**：`git rm --cached DiskAccessLibrary` + 目录已删（2026-12-19，用户执行）。

**批次 1 ✅**（可编译检查点，待用户编译验证）：
- Rescue 目录 + `FlyDisk.slnx` 引用删除；`volume_lock_probe.py` 保留。
- `AutostartService.cs` + Settings 勾选 + 语言键 + 帮助文档（中英各一句）删除。
- `Tools/`（BenchForm / ReportForm / SmartInfoForm）+ Tools 页三个按钮 + `OpenBench/OpenReport/OpenSmartInfo/GetSnapshotList` 删除，目录已空并移除。
- `SplashForm.cs` + `Program.cs` 遮罩/淡入段删除，恢复 `Application.Run(new Form1())`。
- `TriviaRotation.cs` + Form1 字段/节拍/`ApplyTriviaState`/`TickTrivia`/`LayoutNavBottom` + Designer 的 `navBottom`/`triviaHost`/`panelTrivia`/两个标签 + `DiskConfig.ShowTrivia` + Settings 勾选 + 语言键删除。
- 三档模式：左导航项、`MainPage.Mode`、`OpenModePage`、设置页「模式管理」、启动前「极速无保护」红字确认、Settings 的 `chkPreheat`（极速专属死开关）全部删除；
  `BuildSessionConfig` 改为 `CachePolicy.For(null, config)`（**强制安全**），`GhostFractionFor` 恒用安全值。
- L1：`DiskConfig.EnableMemoryCache` 默认 `true`，`ConfigService.TryMigrate` 不再把它置 `false`。
- 语言包删 17 个键 ×2 份，JSON 已验证可解析。

**批次 2 ✅**（2026-12-19 完成，用户已编译通过）：界面回退到 `b660dbb` 的菜单式 UI（AntdUI、卡片主页、温度、关于页、重联页、动画全部下线）。
`FlyDisk/` 下 `AntdUI` 出现次数已为 0（含 csproj）。

实施结果与子计划的偏差（有意为之，理由记在下面「实际做法」）：

- 覆盖：`Form1` / `Form1.Designer` / `Form1.resx`、`Settings` / `Settings.Designer` / `Settings.resx`、
  `Inspector` / `Inspector.Designer` / `Inspector.resx`、`L2Manage`、`L2Verify`、`PickerForm`、`Occupancy`、
  `WarningForm`、`RiskBypassForm`、`Theming/` 6 个文件。
- 删除：`Pages/`、`NavItemsPanel`、`UiCard`、`UiAnimationClock`、`UIThemeHelper`、`MessageForm`、`PickerList`、
  `SimpleList`、`SplitterBar`、`RoundedCheckbox`、`ModeManage`、`Theming/{DpiScale, NavButton, NavRailPanel, WindowCorners}`。
- `Dialogs.cs` 重写为原生（**非**回退）：保留 T6 的 `ChooseDanger` / `ConfirmDanger`，危险按钮取 `ThemePalette.DangerText`。
- `Program.cs` 保留当前版：`ThemeManager.Initialize()` 取代 `UIThemeHelper`；连同 `DiskConfig.ThemeMode` 一起删（b660dbb 无此字段）。
- **`L2Verify.cs` 不是整份回退**：引擎部分保留现版本（v5 检查点 + 日志尾部重放 + `MarkLogCleanForV5` + 容器截断容忍 + 接受 v4 索引），
  只把 `L2VerifyForm` 换成 b660dbb 的原生窗体。整份回退会丢掉 v5 支持。
- **`L2Manage.TryClear` 用现版本**：只删容器 / 索引 / v5 日志（`L2LedgerFormat.LogFileName`、`LogTempFileName`），
  **绝不碰 `wb.journal`**（W8.2-1）。b660dbb 那版会连 `wb.journal` 一起删 = 丢掉「已向 Windows 回过成功」的写。
- 补回的引擎接线：`Start(target, allowOnlineLedger, ledgerTrustConfirmed)`、
  `RunL2Preflight` / `PrepareL2BeforeStart` 的 `out ledgerTrustConfirmed`、L2 可信判据换成 `L2TrustPolicy` + `L2CounterEvidence`、
  不可信提示走 `ChooseDanger` 并写 `state.json` 风险接受审计、`JournalUi.PrepareBeforeStart` + `JournalReplayException` 三选、
  `JournalLocator.PopulateRuntimeVolumes` 三处落盘点、`BuildSessionConfig` 强制安全 + `JournalDirective.None`。
- 设置页删掉「模式管理」按钮与 `chkPreheat`；主窗体删掉 `_modeMenuItem`。
- **有意不补**：`Stop` 的 drain 交互提示与「停止进度 / 跳过本轮」。强制安全（写透传）下 drain 永远没有脏块，是不可达路径，
  且用户明确不要进度 UI。

批次 2 原定子计划（留档）：

> 参考点口径（用户 2026-12-19 明确）：**以 `b660dbb` 为准**，不是 `ff9c57f` / `0292edb`，也不是 `2d66250`。
> `b660dbb` = 作者最后一次 UI 重构（`2d66250`）的父提交，2026-12-09 12:49。
> 我们自己的 `0292edb` 与 `ff9c57f` 窗口与它并不相同（作者在 ff9c57f 之后还改过布局 / DPI / 模式页接线）。

批次 2 子计划：

- **2a 主窗体 + 设置 + 主题**：`Form1.cs` / `Form1.Designer.cs` / `Settings.cs` / `Settings.Designer.cs` 回到 b660dbb 的
  「顶部 `menuStrip` + 三个 `GroupBox` + 状态栏 + 日志框 + 主按钮」形态；`Theming/` 回到非 AntdUI 版本。
  删除 `NavItemsPanel.cs`、`Pages/*`、`UiCard.cs`、`UiAnimationClock.cs`、`MessageForm.cs`、`UIThemeHelper.cs`。
- **2b 其余窗体**：`Inspector.cs`、`PickerForm.cs`、`L2Manage.cs`、`L2Verify.cs`、`HelpDocument.cs`、`Dialogs.cs` 同步回退；
  移除 `AntdUI` NuGet 引用与 `FlyDisk.csproj` 中的相关项。
- **必须保留当前引擎接线**（b660dbb 的 UI 不认识，直接照抄会编译不过）：
  `Start(...)` 新签名、`Stop(...)` 的 drain 回调与 `DrainResult`、`JournalDirective` + `JournalUi` 的启动重放强警告、
  当前 `CacheStats` 字段、`DescribeAllL2Caches` / L2 校验调用、强制安全模式（模式入口已在批次 1 删除）。
- **一并下线**：主页温度卡片、SMART 采样定时器与 `RefreshSmartInfo`（引擎侧 SMART 读取保留，L2 判据仍要用）。
- **风险**：主窗体 3000+ 行、与当前版本 diff 近 3000 行，等于重写窗口层；中途会有较长一段不可编译的区间。

**批次 3（待做）**：`AGENTS.md` / 帮助文档 / `README.md` / `THIRD-PARTY-NOTICES.md`（去除 AntdUI 条目）全面同步；
必修项 S-02、S-03、S-04、S-05、S-06、S-07、S-08。

## 6. 批次 2 执行清单（2026-12-19 用户确认口径）

- 目标：**彻底移除 AntdUI 依赖**；其余**最小改动**。
- **不要**保留「停止进度 / 跳过本轮」（b660dbb 状态栏没有，直接不要）。
- **不分段**：2a + 2b 全做完再汇报，中间不交编译点。
- 参考点：`b660dbb`（不是 ff9c57f / 0292edb / 2d66250）。

### 6.1 用 b660dbb 版本覆盖（原生控件）

`Form1.cs`、`Form1.Designer.cs`、`Settings.cs`、`Settings.Designer.cs`、`Inspector.cs`、`Inspector.Designer.cs`、
`L2Manage.cs`、`L2Verify.cs`、`PickerForm.cs`、`Occupancy.cs`、`WarningForm.cs`、`RiskBypassForm.cs`、`Theming/`（整目录，先列 b660dbb 的文件清单再逐个覆盖）。

### 6.2 保留当前版本

- `JournalUi.cs`（无 AntdUI，写回日志重放强警告必须留）
- `Dialogs.cs`（当前版有 T6 深红强警告；只把 7 处 AntdUI 换成原生）
- `Program.cs`（保留当前，删掉 4 处 AntdUI 引用）
- `HelpDocument.cs`、`UpdateService.cs`、`DiskText.cs`、`JournalUi.cs`

### 6.3 删除

`Pages/AboutPage.cs`、`Pages/ReonlinePage.cs`、`NavItemsPanel.cs`、`UiCard.cs`、`UiAnimationClock.cs`、
`UIThemeHelper.cs`、`MessageForm.cs`、`PickerList.cs`、`SimpleList.cs`、`SplitterBar.cs`、`RoundedCheckbox.cs`、
`ModeManage.cs`（模式入口已删的死代码）。

### 6.4 替换后必须手工补回的引擎接线

`Start(...)` 新签名、`Stop(...)` 的 drain 回调与 `DrainResult`、`JournalDirective` + `JournalUi` 的启动前判定、
当前 `CacheStats` 字段、`DescribeAllL2Caches` / L2 管理表与校验器调用、
`BuildSessionConfig` 的**强制安全**（`CachePolicy.For(null, config)`）与 `GhostFractionFor`、L1 默认开启（Models 层，不受影响）。

### 6.5 验收

`grep AntdUI` 全仓库为 0（含 `FlyDisk.csproj` 的 `PackageReference` 与注释）；两套 `#region` 与括弧自洽；交用户编译。
