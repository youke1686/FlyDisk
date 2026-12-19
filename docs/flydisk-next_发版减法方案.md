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

## 7. 对照 `next分支讨论二.md`（§五 73 条）的复查（2026-12-19）

**对象**：当前 HEAD `2c0d5ec`（「删减完成，待测试」，工作区干净）。
**方法**：纯静态阅读，逐条对照；不改代码。

**两个前提（先看这两条，否则状态会看错）**：

1. **引擎 / 协议层 / 脚本与审查基线逐字节相同**：`git diff --name-only 607ccb1..HEAD` 的 56 个文件里，
   `FlyDisk/Engine/**`、`FlyDisk.ISCSI/**`、`volume_lock_probe.py` 均**零改动**。
   所以所有引擎 / 协议层条目原样存在，原条目里的行号仍然有效；只有 UI 文件（Form1、Settings、Inspector、
   L2Manage、L2Verify、Program、Dialogs、PickerForm 等）被回退重写，行号要按下面给的新位置看。
2. **「强制安全」只改变了“写回链”是否可达，没有修代码**：`Form1.BuildSessionConfig` 现在恒用
   `CachePolicy.For(null, config)`（写透传、不开日志、不开写回），所以写回链相关条目**代码还在但跑不到**，
   本表标 `潜伏`（将来恢复极速档立刻生效）。
   **但读侧并行外壳仍在默认打开**：`DiskConfig.ParallelTarget` 仍是 `= true`
   （`FlyDisk/Models/DiskConfig.cs:207`；方案 §2.5 说“只把默认值由 true 改回 false”，这次删减**没有改**）。
   所以 `ScsiParallelTarget` 的条目（S-03、M-04、M-06、M-07、M-08、M-10、M-11、L-02）在默认配置下**都是活的**。

**统计（73 条全量，可达口径以 §8.7 为准）**：可触达 **42** / 不可触达（强制安全下跑不到或当前不触发，**视为不存在**）**8** /
非运行时脚本 **1** / 已消失 **22**。
§7.1–7.4 是「代码层面是否还在」的盘点（§7.2 的 5 条潜伏、§7.4 里的 L-05 / L-14 / M-10 / M-11 在可达口径下均不计）。
严重 10 条：可触达 S-03、S-04、S-05、S-06、S-07；降级 S-08；不可触达 S-01、S-02；已消失 S-09、S-10。

### 7.1 已消失（22 条，均因减法删掉对应 UI / 工具 / 项目）

| 编号 | 原问题 | 为什么消失 |
| --- | --- | --- |
| S-09 / S-10 | 救援工具会话守卫 fail-open / 联机不检查日志 | `FlyDisk.Rescue/` 目录已删 |
| M-14 | 「跳过本轮 / 强制停止」无法打断 `StopCore` | 界面「跳过本轮」按钮已随旧 UI 删除，`Form1` 不再调用 `RequestSkipStop` / `ResetSkipStop` |
| M-25 | `RefreshSmartInfo` `async void` 窗体销毁后重入 | 温度 / SMART 采样随旧 UI 删除（`Form1` 已无 `RefreshSmartInfo`） |
| M-27 | 模式管理清空输入框点确定可能抛异常 | `ModeManage.cs` 已删 |
| M-29 | 救援工具按身份匹配盘只取第一条 | `FlyDisk.Rescue/` 已删 |
| M-31 | 测速工具 MiB 标 MB/s、跨条件比较 | `FlyDisk/Tools/BenchForm.cs` 已删 |
| M-32 | 检查器最小化后悬浮方块冻结 | 回退到 b660dbb 的 `Inspector`：最小化**不停表**（`_timer` 只在关窗停），`Render()` 仍每秒调 `SyncSpeedTile`（`Inspector.cs:111-113`、`:159-213`） |
| M-33 | 启动遮罩被关后主窗永久透明 | `SplashForm.cs` 已删；`Program.cs` 已无 `Opacity` / 遮罩段 |
| M-34 / M-35 | 重新联机回执被覆盖 / 整轮同步跑 UI 线程 | `Pages/ReonlinePage.cs` 已删（「重新联机」回到 `menuStrip` 菜单 + `PickerForm`，单块、异步） |
| L-08 | UI 5% 规则只算 58 B/槽、引擎另算 ghost | 回退后的 `L2Manage` 已把 ghost 算进估算与 5% 规则（`L2Manage.cs:1261-1275`、`:1335-1346`），且未知盘 ghost 取下限 2.0；UI 预算 5% vs 引擎 10%，UI 更严格，不会再出现“UI 合格、引擎拒绝” |
| L-13 | 多盘停止时「跳过本轮」标志被下一轮清掉 | 同 M-14（入口已删） |
| L-15 | 开机自启 `schtasks` 15 秒超时形同虚设 | `AutostartService.cs` 已删 |
| L-17 / L-18 | SMART 信息窗类型误判 / `async void` 无并发保护 | `Tools/SmartInfoForm.cs` 已删 |
| L-19 / L-20 / L-21 | 救援工具日志阈值不一致 / 自检要管理员 / 进程名守卫 | `FlyDisk.Rescue/` 已删 |
| L-22 | 报告窗在 UI 线程做多盘 IOCTL | `Tools/ReportForm.cs` 已删 |
| L-24 | 主题 / 语言切换不断 `new Font` | `UIThemeHelper.cs` 已删；当前 `new Font(` 只在构造期出现（`Form1.ApplyTitleFont` 一次、Designer 几处静态） |
| L-28 | 「关于」页重排震荡 | `Pages/AboutPage.cs` 已删 |

### 7.2 潜伏（5 条，写回链代码保留、强制安全下不可达）

`Form1.BuildSessionConfig` 恒为 `CachePolicy.For(null, config)` → `WriteThrough`、`JournalEnabled=false`，
`CachedPhysicalDisk` 不建 `_writeBack`（`CachedPhysicalDisk.cs:218` 仅写回策略构造）→ 下列路径整段不进入。
**恢复极速档前必须先修**。

| 编号 | 原问题 | 现状 |
| --- | --- | --- |
| S-01 | 写回唤醒信号只 `Set` 不 `Reset`，后半程空转 + 持续 fsync | 代码未改，写回线程不启动 ⇒ 潜伏 |
| S-02 | drain 放弃时连写回日志一起截断 | 代码未改；无 `_writeBack` ⇒ 不产生新日志；`DrainWrites()` 在无写回时为空操作 |
| M-01 | 双写守卫冻结瞬间已取出的脏块仍写源盘 | 代码未改，写回链不进入 ⇒ 潜伏 |
| M-03 | 写组所有权检查抛在 `try` 之外，永久持锁 | 写组只在 `WriteBackEnabled && Journal` 时启用 ⇒ 潜伏 |
| L-01 | 日志进入故障态后 `IsJournalHighWater` 抛异常 | 写回日志不启用 ⇒ 潜伏 |

> 残留 `wb.journal` 仍可能来自旧版本会话：`JournalUi` 的启动前强警告与重放三选**仍有效**（已接线，见 §5 批次 2）。

### 7.3 部分消失 / 降级（1 条）

| 编号 | 现状 |
| --- | --- |
| S-08 | **drain 弹窗那条死锁路径已不可达**：新 `Form1` 调 `session.Engine.Stop()` / `engine.Stop(verifyVolumes)` 都不传 `drainPrompt`（`Form1.cs:1992`、`:1957`），引擎不会在持锁期间同步 `Invoke` 等 UI。**但另一半仍在**：`OnFormClosing` 在 UI 线程逐个同步调 `TryStopForShutdown()`（`Form1.cs:2415-2422`），而正在跑的 `Stop` 若卡在“等在途命令真正退出”的无限循环里仍持着 `_lifecycleLock` ⇒ UI 线程死等（与 M-12 / M-13 同源）。 |

### 7.4 仍存在（45 条）

#### 严重（5 条）

| 编号 | 原问题 | 现状 / 复核依据 |
| --- | --- | --- |
| S-03 | worker 异常后线程退出、队列无人消费，I/O 悬挂 | 引擎未改；`ParallelTarget` 默认 `true` ⇒ 默认配置下就是活的 |
| S-04 | 停止被拒后克隆盘号不失效，下次误锁 / 误脱机别的盘 | 引擎未改 |
| S-05 | 手动挂载模式下停止安全门整段跳过 | 引擎未改 |
| S-06 | `_cloneDiskNumbers` 无同步并发读写 | 引擎未改 |
| S-07 | L2 检查点跳过空洞 ⇒ 检查点后环弹出无法重放、账本作废 | 引擎未改（决定保留 v5，S-07 为必修） |

#### 中等（24 条）

| 编号 | 原问题 | 现状 / 复核依据 |
| --- | --- | --- |
| M-02 | 并行读 read-around 回填不受写代次保护（L1 留旧数据） | 引擎未改；**强制安全下仍可达**：并行读走 `CachedPhysicalDisk.cs:1427`（只登记请求区间）、`:1445-1448`（预读在请求外）、`:1464`（只查 `firstBlock..lastBlock`）、`:1528-1548`；L1 现已默认开启 |
| M-04 | FLUSH 30 秒栅栏超时被当命令失败 | 引擎未改；`ParallelTarget=true` |
| M-05 | 错误完成全回 CheckCondition + 零 sense | 引擎未改 |
| M-06 | 每条 FLUSH 单独 `Task.Run`，并发无上限 | 引擎未改；`ParallelTarget=true` |
| M-07 | Stop 只等 2 秒就放弃在途 FLUSH，随后关后端 | 引擎未改 |
| M-08 | 停止后入队命令被静默丢弃，计数永久失真 | 引擎未改 |
| M-09 | “接收线程单线程”前提不成立时读可越过在途写 | 引擎未改；是否可能两条连接仍待真机 / 设计确认（未回源结论） |
| M-10 | `ISCSITarget.WriteCacheEnabled` 在并行外壳上静默空操作 | 引擎未改；`TargetService` 仍有直设内层的那一行兜着 |
| M-11 | 读栅栏只覆盖 4 种 WRITE，其它改数据命令绕开 | 引擎未改 |
| M-12 | 关机路径在 UI 线程执行且内部两处无界等待 | 引擎未改；`Form1.cs:2415-2422` 同步 `foreach TryStopForShutdown` |
| M-13 | 关机与正常停止共用生命周期锁，正常停止卡住时关机无法保命 | 引擎未改；`Form1.cs:2415-2422` |
| M-15 | 克隆盘差集把窗口内任何新盘都算进来（含 U 盘 / 脱机盘） | 引擎未改 |
| M-16 | 盘号扫描上限 0..`MaxProbedDiskNumber`，大号盘误判“没出现” | 引擎未改 |
| M-17 | `_cleanupPending` 置位无 try/finally，异常让引擎永久“停止中” | 引擎未改 |
| M-18 | 扩容失败后 L2 准入被越界槽永久堵死 | 引擎未改 |
| M-19 | 容器头 `SlotCount` 永不刷新，扩容量不生效且每次启动丢高半区 | 引擎未改 |
| M-20 | 检查点整份索引重写内联跑在 SCSI 命令路径上 | 引擎未改 |
| M-21 | L2 可信判据实现 fail-closed，但文档 / 注释仍写“内建盘放行” | **仍在且三处不一致**：`L2TrustPolicy.cs:63-78`（无设备类型分支）、`Form1.cs:1563` 注释、`AGENTS.md:170`（仍写“回退原判据：内建盘放行”）。行为安全，但文档误导 |
| M-22 | config / state 任何读取失败都当出厂重置并覆盖唯一 `.old` | `Models/ConfigService.cs:71`、`:125-130`（`overwrite: true`）；`StateService` 同结构未改 |
| M-23 | 停止多盘时任一会话抛异常即放弃其余会话停止 | **新 `Form1` 同结构**：`StopTarget` 的 `try` 包住整个 `foreach`，`catch` 在外层（`Form1.cs:1977-2057`） |
| M-24 | `Log()` 在句柄已销毁时 `InvokeRequired` 返回 false，后台线程直写控件 | **新 `Form1` 同代码**（`Form1.cs:2375-2393`） |
| M-26 | L2 管理保存“选了卷但上限 < 0.1 GiB”直接 return，丢掉整个窗口编辑 | **回退后的 `L2Manage.SaveAndClose` 仍是同样逻辑**（`L2Manage.cs:1571-1575`），且与“允许留空保存、启动前统一拦”口径相反 |
| M-28 | 端口只校验单值上限 65535，多盘“端口 + 序号”越界 | `Settings.Designer.cs:311`（Maximum 65535）、`Form1.cs:1466`（`_config.ListenPort + index`） |
| M-30 | 许可证 / 第三方版权声明未随发布物输出 | `FlyDisk.csproj:80` 只 `Include="Licenses\**"`；仓库根 `LICENSE`、`THIRD-PARTY-NOTICES.md` 未进包。**另**：`FlyDisk/Licenses/AntdUI-LICENSE-Apache-2.0.txt` 在 AntdUI 移除后已成过时文件，待清理 |

#### 轻微（16 条）

| 编号 | 原问题 | 现状 / 复核依据 |
| --- | --- | --- |
| L-02 | `CommandQueue` 信号量许可只增不减，worker 空转 | 引擎未改 |
| L-03 | 读校验失败被回成“写故障” sense | `FlyDisk.ISCSI` 未改 |
| L-04 | 每个会话清理 `端口+0..15` 门户会波及同批其它会话 | `IscsiInitiator.cs` 未改 |
| L-05 | 重新联机守卫不传块大小 | `JournalLocator` / `TargetService` 未改；强制安全下只对残留 `wb.journal` 的盘触发 |
| L-06 | 强制停止的后台登出可能摘掉随后新建会话的门户 | `TargetService.cs` 未改 |
| L-07 | `CommitLedger` 补救分支漏调 `MarkLogFault` | `SsdCacheService.cs` 未改 |
| L-09 | 容量预算未计入 `index.log` 与检查点临时文件 | **已回源确认仍在**：`ContainerFootprint` 只加 `cache.dat` + `index.bin`（`SsdCacheService.cs:553-568`） |
| L-10 | 运行中打开 L2 管理，健康账本被显示成“上次未正常关服” | **已回源确认仍在**：持有实例以 `FileShare.None` 打开 `index.log`（`L2LedgerLog.cs:283`）；只读探测 `TryReadFile`（`:421`）打不开就落 `Dirty`（`SsdCacheService.cs:810-814`） |
| L-11 | `LoadedSourceState` 只取检查点基线，忽略日志尾部 `CleanCommit` 基线 | **已回源确认仍在**：只在读取检查点头时赋值（`SsdCacheService.cs:2172`、`:2262`），`ApplyLogRecords`（`:2388+`）不更新 `_loadedSourceState` |
| L-12 | 校验器日志重放不校验“块号唯一”，与引擎判据不一致 | **已回源确认仍在**：`L2Verify.cs:552-603` 的重放直接 `map[op.Slot] = op.Block`（`:581`），不做块号去重；引擎侧有 `_blocksByIndex.ContainsKey`（`SsdCacheService.cs:2430`） |
| L-14 | 全部停止后状态栏仍拼上一次会话的“预热 x% / 写回待落盘 N” | **新 `Form1` 仍如此**：`BuildModeStatusText` 无条件读 `_lastStats`（`Form1.cs:2345-2356`），`RefreshStatus` 没有会话时不清 `_lastStats`（`:2243-2258`）。注：强制安全下预热 / 写回都不启用，值恒为 0，实际不会显示出来；恢复极速档后立即生效 |
| L-16 | 缩到托盘期间失败弹窗挂在已隐藏的主窗口上 | 托盘逻辑仍在（`Form1.cs:172-185`、`:2403-2404`；`Dialogs` 仍 `CenterParent`）；实际表现待真机确认 |
| L-23 | `volume_lock_probe.py` 环境误判与固定探测文件名副作用 | 脚本保留未改（`volume_lock_probe.py:456-476` 固定 `flydisk_lock_probe.bin`） |
| L-25 | 检查器列宽缓存只按语言维度，DPI 变化后不失效 | **回退后的 `Inspector` 仍有**：`EnsureMetrics` 只按 `Locale.Current` 缓存（`Inspector.cs:903-921`） |
| L-26 | 读速采样被非定时器路径污染，峰值虚高 | **回退后的 `Inspector` 仍有**：切页签 / 换盘 / 切语言 / 首帧都会调 `Render()`（`Inspector.cs:103`、`:108`、`:112`、`:115`、`:144`），每次都 `SampleReadSpeeds`（`:334-368`） |
| L-27 | 选择框 `BeginInvoke` 只判句柄存在、不判窗口正在关闭 | **回退后的 `PickerForm` 仍是** `if (IsHandleCreated) BeginInvoke(...)`（`PickerForm.cs:661`） |

### 7.5 回退带来的新差异（不在原 73 条里，供参考）

1. **`JournalUi.ConfirmReonline` 已成死代码**：旧 UI 在自动联机 / 菜单联机前会走 `JournalUi.ConfirmReonline`（强警告 + 二次确认后允许联机），
   回退后的 `Form1` 两处都直接 `TryReonlineDisk(diskNumber, out error)`（`Form1.cs:485`、`:2030`），引擎默认
   `allowNonEmptyJournal: false` 会直接拒绝。**结果**：盘上留有非空 `wb.journal` 时，界面没有任何逃生口能联机（只能启动加速重放 / 或手工处理日志）。
   是否有意接受这一点，待你拍板。
2. **`ParallelTarget` 默认仍为 `true`**：见本节开头。方案 §2.5 写了“改回 false”但没做——如果当初就是打算默认关并行外壳，这是一项漏做。
3. **`L2Manage.GhostFractionFor` 仍读 `DiskModes`**（`L2Manage.cs:1261-1266`）：强制安全模式下 `Form1` 忽略 `DiskModes`，
   但 L2 管理的「索引内存」显示 / 5% 规则还会按旧模式条目算 ghost（偏保守，不会导致引擎拒绝，只是显示的估计值可能比实际大）。
4. **`Form1.cs:1563` 的 L2 预检注释**仍是旧口径（“回退原判据：内建盘放行”），与 `L2TrustPolicy` 实际行为不符（即 M-21）。

## 8. 第二轮减法评估（重新评估，2026-12-19）

### 8.1 上一轮的问题

> **本节数字已被 §8.7 修正**：按用户 2026-12-19 口径，完全跑不到的 bug 视为不存在；写回链那 5 条不再计入，
> 可达口径的统计与修正后的砍单见 §8.7。

上一轮删了 10480 行，但**几乎全是界面**；剩下的可达 bug 里绝大部分在引擎层。
上一轮把引擎的重磅全部保留了：并行外壳（默认还开着）、L2 v5 日志（S-07 的根）、校验器、SMART 信任增强、多盘、关机收尾
—— 等于「砍了皮，没砍肉」。留写回死代码本身不产生可达 bug（只删入口是划算的），**不该按它算账**。

**结论：按「每块可达代码带多少条可达 S/M」砍，而不是按「是不是花边」或「有没有死代码」砍。**

### 8.2 0.9 发版包的生存判据

> **单盘、写透传、L1 + L2（只读缓存，账本只在正常停止时整份写一次）、iSCSI 自动登录、停止安全门。**
> 其余全部砍掉；砍掉的东西从 git 历史取回即可，不在仓库里留死代码。

### 8.3 A 组：必砍（按 bug 收益排序）

| 组 | 砍什么 | 具体动作 | 消掉的条目 | 代价 | 工作量 |
| --- | --- | --- | --- | --- | --- |
| A1 | **并行 target 外壳 + 并行读** | 删 `ScsiParallelTarget.cs`(875)、`IWriteGroupBlockDevice.cs`；`CachedPhysicalDisk` 删并行读三相与 read-around、回串行读；`TargetService` 直连 `VirtualSCSITarget`；`DiskConfig` 删 `Parallel*` 字段 | S-03、M-02、M-04、M-05、M-06、M-07、M-08、M-09、M-10、M-11、L-02（**11 条**，含 1 严重） | 读请求回到 0.1.8 的串行执行，失去读并行 / 队列重排性能 | 中 |
| A2 | **写回全家桶 + 三档模式残留** | 删 `WriteBackBuffer`(153)、`WriteBackJournal`(869)、`JournalLocator`(362)、`JournalUi`(233)、`DiskModeConfig`(302)、`CachePolicy`；`CachedPhysicalDisk` 删写回 / 组提交 / drain；`DiskConfig` / `AppState` / `Form1.BuildSessionConfig` 相关字段与接线；**双写守卫保留**（写透传也用） | S-01、S-02、M-03、L-01（4 条潜伏）+ L-05（1） = **5 条**；顺带消掉“ConfirmReonline 死代码”新差异 | 无（强制安全本来就不进入）；将来要写回从 git 取 | 中 |
| A3 | **L2 账本 W9 回退（v5→v4 简单整份索引）** | 从 `efbb941`（W9 的父提交）取回 `SsdCacheService.cs` / `L2LedgerFormat.cs`；删 `L2LedgerLog.cs`(519)；`L2Manage.TryClear` 去掉删日志的两行（wb.journal 仍不碰） | S-07、M-20、L-07、L-09、L-10、L-11（**6 条**，含 1 严重） | 回到 0.1.8 行为：正常关服才整份写索引，掉电 / 强杀只丢缓存索引（变冷）；W9 后没有提交动过这两个文件，取回几乎零冲突 | **小** |
| A4 | **删 L2 校验 / 修复** | 删 `L2Verify.cs`(1502) + 菜单项 + 预检里的「校验」分支；账本不一致只剩「清空 / 中止」 | L-12（1 条） | 坏账本不能“校验后保留”，只能清空重建（只是冷缓存） | 中 |
| A5 | **简化 L2 可信判据** | 删 `L2TrustPolicy`(81)、`SmartCounters`(489)、`SmartInfoReader`(177)、`RiskBypassForm`(71)、`AllowRiskBypass` 及审计字段；只按基础判据放行（盘原本脱机 + 账本属于本盘 + 干净），其余清空 / 中止 | M-21（1 条）+ 消掉 T6 分支与隐藏开关整套复杂度 | 没有「无视风险启动」；SMART 读不到也不再纠结；文档口径一并统一 | 中 |
| A6 | **删启动预热** | 删 `TargetService` / `SsdCacheService` 预热代码与相关统计 | 0 条（强制安全下本就不跑） | 无 | 小 |
| A7 | **删手动登录模式** | 固定自动登录；删 `EnableAutoIscsiLogin`、设置勾选、`TargetService` 手动分支与异步克隆盘轮询 | S-05（**1 严重**） | 想手动挂载的用户没有开关 | 小-中 |
| A8 | **删“容量缩放保留”** | L2 上限改动 = 清空重建；预检删缩 / 扩确认分支；容器头 `SlotCount` 只在新建时写即可 | M-19（1 条） | 改上限即丢缓存（只是冷启动） | 小-中 |
| A9 | **删关机收尾** | 删 `Form1.OnFormClosing` 的 `WindowsShutDown` 分支、`TargetService.TryStopForShutdown` / `StopForShutdownCore` / 关机预算；关机由下次启动按“不干净”处理（A5/A8 后就是清空重建） | S-08（残留那半）、M-12、M-13（**3 条**） | 关机 / 强杀后 L2 冷掉；源盘安全（写透传）；iSCSI 残留由启动期 `CleanupStale` 照旧清理 | 小 |

**A 组合计消掉 29 条**（活 + 潜伏），73 条里只剩 **22 条**。
注：M-01 的写回那一半随 A2 删除，但**写透传那一半仍存在**，所以 M-01 仍留在剩余清单里。

### 8.4 B 组：可选再砍（产品取舍，不砍也能发）

| 组 | 砍什么 | 具体动作 | 消掉的条目 | 代价 |
| --- | --- | --- | --- | --- |
| B1 | **单盘化** | 撤回 PR13 多盘：`Session` 列表 → 单会话；`PickerForm` 去多选；每盘 L2 表 → 单盘 L2 字段（0.1.8 的 `EnableSsdCache` / `SsdCachePath` / `SsdCacheMaxBytes`）；删 `L2Manage.cs`(1675) | M-23、M-28、L-04、M-26（**4 条**） | 不能同时加速多块盘；L2 配置回到设置窗里三个字段 |
| B2 | **删检查器** | 删 `Inspector.cs` / `Inspector.Designer.cs`(1267) + 菜单项 | L-25、L-26（**2 条**） | 没有实时命中率 / 读速观察窗 |
| B3 | 删占用查询 + 启动前占用检查 | `Occupancy.cs`(569) + `VolumeOccupancy.cs`(271) + `Engine/HandleScan/` | 0 条 | 失去“谁占着盘”的排查与脱机前预检（建议保留） |
| B4 | 删 `volume_lock_probe.py` | 开发脚本，本来就不进发布物 | L-23（1 条） | 失去 A-3 锁卷门禁脚本（可留可删） |

**A + B1 + B2 后剩 16 条；再加 B4 剩 15 条**。

### 8.5 砍完之后的剩余清单与处理建议

A 组后 22 条（B1+B2 后 16 条）分布：

- **严重 2 条**：S-04、S-06 —— 都在 `TargetService` 的克隆盘号列表，属小修：
  后台检查写列表与停止线程读列表并发（改不可变快照 / 加锁），拒绝停止路径清空 `_cloneDiskNumbers`。
- **中等 10–11 条**：M-01（写透传冻结竞态，逐段复查一次冻结标志即可）、M-15 / M-16 / M-17 / M-18 / M-22 / M-24 / M-30，
  B1 后另有 M-23 / M-26 / M-28 消失。其中 M-15 / M-16 是“克隆盘识别按身份 + 全量枚举”，M-30 是打包多拷两个文件。
- **轻微 6–9 条**：L-03、L-06、L-14、L-16（待真机）、L-27，B2 后 L-25 / L-26 消失，B4 后 L-23 消失。

也就是说：**真正要动手修的严重项从 10 → 2，且是几十行级别**；其余多数是几行的小修，不再是“引擎大手术”。

### 8.6 需要你敲定的四点

1. **A 组是否整包执行**（尤其 A3 与 A9 是行为回退最大的两条）：
   - A3：回到 0.1.8 的“正常关服才整份写索引”。掉电 / 强杀丢索引 = 丢缓存（变冷），但不再有 S-07 那类
     “探测判 Clean、装载却重放失败”的坑。
   - A9：Windows 关机时不再做停止收尾（不登出、不落账本）；下次启动判不干净 → 清空。若你希望关机仍尽量落账本，
     可以不做 A9，只修 M-12 / M-13（额外多一条小修，不减条目数）。
2. **B 组哪几项做**：B1（单盘化）是产品能力取舍、B2（删检查器）是观察能力取舍、B3 / B4 看是否顺手。
3. **剩余 16/22 条是否本轮一起修**：建议至少把 S-04 / S-06 与 M-17 / M-22 / M-24 / M-30 顺手修掉，其余另列。
4. **是否接受“彻底删”**：被砍的代码全部可从 `896706e` / `efbb941` / `2c0d5ec` 取回，不再在仓库里留死代码。

### 8.7 可达性口径修正（2026-12-19 用户拍板，取代 §7 / §8.3 的计数）

**用户口径**：完全运行不到的地方（保留代码、只删入口）的 bug **视为不存在**，不计入数量。
所以上一轮把写回链算成“5 条潜伏含 2 条严重”是错的算法；下文的数字才是对账口径。

#### 73 条按可达性重分

| 分类 | 数量 | 条目 |
| --- | --- | --- |
| **可触达（真正要算的）** | **42** | 见下 |
| 不可触达（当前构建跑不到 / 不触发，视为不存在） | 8 | 写回链 / 仅极速档：S-01、S-02、M-03、L-01、L-14、L-05；被当前代码兜住 / 未触发：M-10、M-11 |
| 非产品运行时 | 1 | L-23（`volume_lock_probe.py` 开发脚本，不进发布物） |
| 已消失（减法删掉） | 22 | 同 §7.1 |

不可触达 8 条的判据：
- S-01 / S-02 / M-03 / L-01：写回链（`_writeBack == null`、无日志、无写组）——保留代码、只删入口，按口径不算。
- L-14（状态栏残留预热 / 写回数字）：安全档恒 `PreheatActive=false`、`WriteBackEnabled=false`，那段永远不拼 → 不显现。
- L-05（重新联机守卫不传块大小）：只有存在非空 `wb.journal` 才走到；本版本造不出日志，无老用户 → 不算。
- M-10（WCE 在外壳上成空操作）：`TargetService` 另有一行直设内层真实 target 兜住，当前无现象。
- M-11（读栅栏漏 WRITE SAME / UNMAP 等）：内层对这些 opcode 一律回“不支持”，尚未触发。

#### 可触达 42 条分布

- **严重 6 条（其中 1 条降级）**：S-03、S-04、S-05、S-06、S-07、S-08（仅剩关机抢锁那半）。
- **中等 23 条**：M-01、M-02、M-04、M-05、M-06、M-07、M-08、M-09、M-12、M-13、M-15、M-16、M-17、M-18、M-19、M-20、M-21、M-22、M-23、M-24、M-26、M-28、M-30。
- **轻微 13 条**：L-02、L-03、L-04、L-06、L-07、L-09、L-10、L-11、L-12、L-16、L-25、L-26、L-27。

#### 修正后的砍单（只算可达 bug）

- **A2（删写回链）不再是必要项**：可达口径下收益 0 条，保留代码只删入口即可（按用户口径这种做法没问题）。
- **A6（删预热）**：收益 0 条，可做可不做。

| 组 | 动作 | 消掉的可达条目 | 消掉数 |
| --- | --- | --- | --- |
| A1 | 删并行 target 外壳 + 并行读 | S-03、M-02、M-04、M-05、M-06、M-07、M-08、M-09、L-02 | 9 |
| A3 | L2 账本 W9 回退到 v4（从 `efbb941` 取回） | S-07、M-20、L-07、L-09、L-10、L-11 | 6 |
| A4 | 删 L2 校验 / 修复（`L2Verify.cs`） | L-12 | 1 |
| A5 | 简化 L2 可信判据（删 SMART / 策略 / 风险绕过） | M-21 | 1 |
| A7 | 删手动登录模式（固定自动登录） | S-05 | 1 |
| A8 | 删“容量缩放保留”（改上限 = 清空重建） | M-19 | 1 |
| A9 | 删关机收尾 | S-08、M-12、M-13 | 3 |
| **A′ 合计** | | | **22** |

**A′ 后剩 20 条可达**；再做 B1（单盘化，消 M-23 / M-28 / L-04 / M-26 = 4）与 B2（删检查器，消 L-25 / L-26 = 2），**剩 14 条**：

- 严重 2 条：S-04、S-06（克隆盘号列表，小修）
- 中等 8 条：M-01、M-15、M-16、M-17、M-18、M-22、M-24、M-30
- 轻微 4 条：L-03、L-06、L-16（待真机）、L-27

注：只做 A′ 不做 B1 / B2 时为 20 条：中等另加 M-23、M-26、M-28，轻微另加 L-04、L-25、L-26。

## 9. 第二轮减法施工批次（2026-12-19 用户已批准“全部按方案来”）

**施工状态（2026-12-19）**：
- **批次 A ✅**（用户编译通过）：A3 v4 回退 / A4 删 L2Verify / A5 删可信策略 / A8 删缩放。新增语言键 7 个。
- **批次 B ✅ + 批次 C ✅**（用户编译通过）：A1 并行外壳、A7 手动登录、A9 关机收尾、B1 单盘化、B2 删检查器。
  落地细节：`L2Manage.cs` 的启动期提示与 `TryClear` 迁到 `FlyDisk/L2Maintenance.cs`；`DiskConfig` 改用
  `EnableSsdCache` / `SsdCacheVolume` / `SsdCacheMaxBytes` 单盘字段（`SsdCachePath` 仍为运行期）；设置里
  `groupBoxSsd` 改为「启用 L2 缓存 / 缓存卷下拉 / 上限 GiB / 摘要」，块大小固定按最小 4 KiB。
- **批次 D**：未开始（见下；已并入独立复审新增项，待用户确认范围）。

**已批准范围**：A′（A1 并行外壳、A3 L2 账本回退 v4、A4 删 L2 校验、A5 简化 L2 可信判据、A7 删手动登录、A8 删容量缩放保留、A9 删关机收尾）
+ B1 单盘化 + B2 删检查器 + 修剩余可达 14 条。
**不做**：A2（写回链保留、只删入口，按可达口径不再需要）、A6（预热可留）、B3（占用查询建议保留）、B4（`volume_lock_probe.py` 保留）。
**参考点**：`efbb941` = W9 的父提交（pre-W9 引擎状态）；`2c0d5ec` = 当前 HEAD。

> 施工按批交用户编译验证（不一次改完再交，避免 10 个子系统一起出错无法定位）。
> **禁止编译 / 运行 / 跑测试**；每批改完只做静态自检。

### 批次 A（L2 集群：A3 + A4 + A5 + A8）

- **A3**：`git show efbb941:FlyDisk/Engine/SsdCacheService.cs > ...`、`git show efbb941:FlyDisk/Engine/L2LedgerFormat.cs > ...`；
  删 `FlyDisk/Engine/L2LedgerLog.cs`。核对 W9 后对 `L2Manage.TryClear` 的 6 行（删日志）要回退成只删容器/索引、保留 `wb.journal`。
- **A4**：删 `FlyDisk/L2Verify.cs`；`Form1` 删 `_verifyL2MenuItem`、`校验L2ToolStripMenuItem_Click`、预检里的校验分支；
  `Program.cs` 如引用 L2Verify 一并清。
- **A5**：删 `FlyDisk/Engine/L2TrustPolicy.cs`、`SmartCounters.cs`、`SmartInfoReader.cs`、`RiskBypassForm.cs`；
  `Form1.PrepareL2BeforeStart` 只剩基础判据（不兼容/损坏/不属于本盘/脏/盘原本联机 → 清空 或 中止）；
  删 `ReadSourceWriteCounterEvidence` / `FormatL2TrustMessage`；删 `DiskConfig.AllowRiskBypass`、`AppState` 的
  `RiskBypassAccepted` / `LastL2RiskAcceptance*`、`Program.cs` 的 RiskBypassForm 确认段；
  `PhysicalDiskHandle.TryReadSmartCounters` 无引用后清理；`SsdCacheService` 里 `LedgerTrustEstablished` 门若在新版 Form1 已不传
  → 同步去掉（先核对 efbb941 版 SsdCacheService 的签名）。
- **A8**：`Form1.ConfirmCapacityChange` 只保留“超过卷可用空间 → 阻止启动”；去掉缩/扩确认与保留缩放文案；
  容器槽数与配置不同 → 与脏账本同样处理（清空 / 中止）。v4 回退后容器头每次启动会重写 `SlotCount`（M-19 自然消失，核对）。
- 顺带清理：语言包里仅 A4/A5 用到的键（校验窗、风险绕过、SMART 提示等）留到批次 C 文档同步时统一删，或本批一起删。

### 批次 B（引擎外壳清理：A1 + A7 + A9）

- **A1**：删 `FlyDisk/Engine/ScsiParallelTarget.cs`、`IWriteGroupBlockDevice.cs`；
  `TargetService` 去掉 `_targetShim` / 并行接线，直接使用 `VirtualSCSITarget`；
  `CachedPhysicalDisk` 删并行读三相 / `ReadParallel` / `TryReadAroundParallel` / throw；
  `DiskConfig` 删 `ParallelTarget` / `ParallelReadWorkers`（`ParallelIo` 看是否还有引用）；`CacheStats` 去掉并行统计字段（若 Form1/Inspector 引用一并删）。
- **A7**：删 `DiskConfig.EnableAutoIscsiLogin`、`Settings` 的 `chkAutoIscsiLogin`（Designer 一起）、`TargetService` 的手动登录分支与异步克隆盘轮询；
  自动登录成为唯一路径；`Form1.LogAutoMountResult` 相应简化（“自动登录开关”文案分支去掉）。
- **A9**：删 `Form1.OnFormClosing` 的 `CloseReason.WindowsShutDown` 分支；删 `TargetService.TryStopForShutdown` /
  `StopForShutdownCore` / `EffectiveShutdownFlushBudgetMs`（`StopCore(forceDirtyLedger)` 保留给 `ForceStop`）；
  `CloneVolumeFlush` 中仅供关机路径使用的无超时等待/预算接口若无引用一并删。
  退出流程改为：只要不是“加速中缩托盘”，直接关闭窗口（下次启动 `CleanupStale` + 账本不干净 → 清空）。

### 批次 C（界面收敛：B1 + B2 + 文档/语言包）

- **B1 单盘化**：
  - `Form1`：`List<Session>` → 单 `Session?`；删 `RunningCount` / `SessionCount` 多盘聚合、`Inspector` 的引擎列表传单实例；
    `BuildSessionConfig` 去掉 `ListenPort + index`、IQN 后缀；`StartAllAsync` / `StopTarget` 去循环；
  - `PickerForm`：删多选构造与复选框列表（`SelectedDisks` 等）；
  - `DiskConfig`：`L2Disks` / `L2DiskConfig` → 单盘字段（参照 0.1.8 的 `EnableSsdCache` / `SsdCachePath` / `SsdCacheMaxBytes`，
    以及当前 `SectorsPerBlock` / `BytesPerSector` 放哪要定）；
  - 删 `L2Manage.cs`；L2 配置入口恢复成设置里的简单控件（或极简单盘对话框）——**实施前先定用哪种**；
  - `StateService` / `Model` 对 `L2Disks` 的快照逻辑同步删；
  - 于是 M-23、M-28、L-04、M-26 消失。
- **B2**：删 `Inspector.cs` / `Inspector.Designer.cs`；`Form1` 删 `_inspector`、菜单项、`检查器ToolStripMenuItem_Click`、`OnFormClosed` 里的 Dispose 与“检查器”语言键。
- 文档 / 语言包：删已删功能的菜单/帮助/语言键；先保持可编译，README / AGENTS 全量同步放批次 D 末尾。

### 批次 D（修剩余可达 14 条）

| 编号 | 修法（小改） |
| --- | --- |
| S-04 | 拒绝停止 / 停止失败路径清空 `_cloneDiskNumbers`（`TargetService`） |
| S-06 | `_cloneDiskNumbers` 改不可变快照 / 加锁（与 S-04 一起） |
| M-01 | 写透传路径每段写前复查冻结标志 / 用冻结标志包住批次 |
| M-15 | 克隆盘识别按身份（型号\|序列号 == 源盘）筛选差集，不再把所有新盘算进来 |
| M-16 | 克隆盘扫描改用 `PhysicalDiskHandle.Enumerate()` 全量枚举（或放宽上限） |
| M-17 | `_cleanupPending` 的置位/清零用 try/finally 包住整段 `StopCore` |
| M-18 | 扩容失败后把越界槽放回“不可发放”/让 `EnsureSpace` 走淘汰，避免准入冻结 |
| M-22 | 配置/状态读取失败不再直接当出厂重置（只对“解析失败/版本不符”重置；IO 占用重试或原样报错） |
| M-24 | `Log()` 用 `IsHandleCreated && !IsDisposed` 判定，句柄不可用直接丢弃日志 |
| M-30 | csproj 把根 `LICENSE` / `THIRD-PARTY-NOTICES.md` 拷进输出；删过时的 AntdUI 许可证与声明 |
| L-03 | `VirtualSCSITarget` CRC 异常改回读错误 sense |
| L-06 | 强制停止后台登出与“同端口重连新建门户”互斥（或把登出改为同步/带代次校验） |
| L-16 | 托盘隐藏时弹窗 owner 为空/强制可见（待真机确认后改） |
| L-27 | `PickerForm` 的 `BeginInvoke` 改为带 `!IsDisposed && IsHandleCreated` 保护并 catch |

> 说明：A3 回退后 `L2Verify.cs` 一并删除，W9 的 `Recovered` 状态随之消失；`L2TrustPolicy` 删除后
> `L2LedgerProbe.Status` 只剩 `NoLedger / Clean / Dirty / Stale / Incompatible / Corrupt`。
> A1 删除并行外壳后，`ScsiParallelTarget` 相关全部条目（S-03、M-02、M-04~M-09、L-02）及其 `M-10/M-11` 都不复存在。

## 10. 独立复审结果并入（`docs/代码审查报告_20261219.md`）

> 复审对象 = 当前（批次 A/B/C 之后）工作树：v4 账本、单盘化、无多选 / 无检查器 / 无 L2Verify / 无关机收尾。
> 口径不变：**完全运行不到的死代码视为不存在**；已由减法方案主动删掉的路径不当作 bug。

### 10.1 不计（死代码 / 有意删除）

- **写回潜伏链**（强制安全模式下不可达，按口径不计）：报告 C-01（写回线程锁外写源盘）、H-15、H-16、
  中危写回残留日志 / `Freeze` 撕裂 / 多日志重放 / FLUSH 设计取舍、`PhysicalDiskHandle` 共享指针、
  预热停止竞态（`EnablePreheat` 默认关）。
- **A9 主动删除的关机停服**：报告 H-01 描述的是已批准的取舍（下次启动账本脏 → 预检清空），不补回。
- **多盘 / 检查器 / `L2Verify` 相关**：B1/B2/A4 删除后已无入口。
- **仅脚本 / 工具类**（非发布物运行时）：`smoke_stress.py`、`repro_bigread.py`、`w81_bench.ps1`、`smart_probe.cs`、
  `Handle2` 看门狗 / 权限细节 → 暂缓，等发版后另排。

### 10.2 已在原批次 D 清单内的（映射）

| 报告条目 | 原编号 |
| --- | --- |
| H-02 登出成功后停止被拒导致 `_cloneDiskNumbers` 残留 | S-04 / S-06 |
| H-03 `StopCore` 缺整体 try/finally | M-17 |
| 中：L2 扩容失败后永久停止准入 | M-18 |
| 中：ForceStop 后台登出竞态 | L-06 |
| 中：克隆盘判定过宽 | M-15 |
| 中：配置读取失败直接重置 | M-22 |
| 中：日志 / 控件访问竞态（`Log` 句柄保护） | M-24 |
| 许可证 / AntdUI 残留 | M-30 |
| Scsi sense | L-03 |
| 托盘弹窗 owner | L-16 |

（M-01、M-16、L-27 同样保留在原 D；L-27 因多选删除可能已自然消失，实施时核对。）

### 10.3 新增可达项 → 并入批次 D 增补（D+）

编号用 `N-xx`（独立复审新发现，已过滤死代码）：

| 新编号 | 报告条目 | 位置 / 问题 | 修法（小改） |
| --- | --- | --- | --- |
| N-01 | H-04 | `CloneVolumeFlush` / `VolumeOccupancy`：卷枚举 / 打开失败被当「无卷」放行（fail-open） | 区分「确认无卷」与枚举失败；任一错误 fail-closed（拒绝停止） |
| N-02 | H-05 | `TargetService`：Connect 成功后非克隆异常直接 `StopCore(restoreDeviceState:true)`，未先登出 | 若已登录先登出；登出失败保持脱机并带原因上抛 |
| N-03 | H-06 | `Form1.ConfirmL2LedgerUnused`：仅 L1 时探测异常 `return true`、`InvalidateLedgerAt` 失败仍放行 | 任一失败 fail-closed，中止启动 |
| N-04 | H-07 | v4 `SsdCacheService.WriteSnapshot`：`index.tmp → Replace/Move` 前未 `Flush(true)` | 关闭前补 `Flush(true)`（干净 + 脏账本都刷） |
| N-05 | H-08 | v4 装载不校验容器长度覆盖索引最大槽 | 装载时校验容器长度，不足判不自洽 |
| N-06 | H-09 | `DescribeAllL2Caches` 只扫固定卷，忽略配置的缓存卷（单盘化后为 `SsdCacheVolume`） | 扫描并入配置卷；或启动校验拒绝非固定卷 |
| N-07 | H-10 | `CacheService` 时间轮入链 Epoch 在 `_wheelLock` 外采样 | `NowSeconds` 移入锁内，入链只用锁内 `_currentEpoch` |
| N-08 | 中：首次/清空重建容量 | `Form1.PrepareL2BeforeStart` 对 `NoLedger` / 清空后直接放行，跳过 `ConfirmCapacityChange` | 清空后与新建路径也走容量超限阻止 |
| N-09 | 中：槽数预检口径 | `Form1.HandleSlotCountMismatch` 用夹取后的 `ComputeSlotCountFor` 比较，卷空间变少会误报容量变化 | 与 `ConfiguredSlotCountFor`（标称）比较；可用空间不足交 N-08 阻止 |
| N-10 | 中：预检与装载判据不一致 | 预检 `L2LedgerProbe` 不核对归属 / 块大小 / 槽数 / 正文哈希，装载期才抛 | 预检补齐与装载一致的判据，让用户能走清空分支 |
| N-11 | 中：`ConfirmReonline` 未接线 | 残留日志盘无法走 T6 强确认逃生口 | 重新联机路径接上 `JournalUi` 的强确认（或去掉失败文案中的误导） |
| N-12 | 中：设置 0% 淘汰 | `Settings` 允许 `EvictionThreshold=0%`，L1 会永久停收 | 下限改 1%（或引擎夹取并同步滑块） |
| N-13 | 中：设置窗 owner / 回滚 | `ShowDialog()` 无 owner；保存失败不回滚内存 `_config` | `ShowDialog(this)`；失败时保留旧 `_config` |
| N-14 | 中：占用扫描失败/进程权限 | 占用扫描失败当「无占用者」；`OpenProcess` 多申请 `PROCESS_VM_READ` 漏扫 | 扫描失败 fail-closed 或提示；去掉多余权限位 |
| N-15 | 中：`ThreadException` 后继续 | `ThreadException` 弹框后继续运行，`StartTarget` 前段异常落到崩溃框 | 按需改为致命退出或包住启动前段 try/catch |
| N-16 | 中：小 UI 清理 | `_lastStats` 停止后不清；`CapacityText` 硬编码「槽」；`ToolTip` 未释放；设置宽限窗口夹取不一致 | 顺手收（本地化 / Dispose / 清零） |

### 10.4 新增 → 单独批次 E（iSCSI fork 加固）

集中改 `FlyDisk.ISCSI`，不与 D 混，便于回滚：

- **致命 2 / E-01**：服务端网络输入校验——`ExpectedDataTransferLength` 上限 + 与 CDB 一致、
  `MaxRecvDataSegmentLength` 夹取 `[512, 262144]`、`ProcessPDU` 外层兜底 try → Reject/断连；至少增加连接方校验 /
  禁止 `0.0.0.0` 监听（同时 `Settings` 端口校验 `[1, 65535]`，回环强制或显式确认）。
- **E-02**：`CountdownLatch` 锁存器语义（`Add(0)` / 竞态）。
- **E-03**：Accept 循环仅监听器关闭时退出，其余异常记录后继续；`Stop()` 竞态保护。
- **E-04**：`Time2Wait` / `Retain` 夹取 `[0, 3600]`、long 换算、线程体 try。
- **E-05**：Data-Out 偏移 / 长度 / 标签校验；`VirtualSCSITarget.Write` 校验 `data.Length` 与 CDB 一致。
- **E-06**：登录失败会话清理（`RemoveSession`，不要每条失败连接 Sleep 22 秒）。
- **E-07**：连接缓冲限制头部声明总长度；`SynchronizeCache` LBA 负值 / 溢出拒绝。

### 10.5 待办顺序与拍板点

- **批次 D** = 原 §9 表 14 条 + §10.3 的 N-01～N-10（安全 / L2 边角），N-11～N-16 视情况顺手收。
- **批次 E** = §10.4（iSCSI fork 加固），建议 D 编译通过后单独做。
- 文档 / 帮助 / README / AGENTS / 语言包旧键清理仍放批次 D 末尾（或 D+E 完成后统一做）。
- **拍板点**：D 是否按「原 14 + N-01～N-10」执行；N-11～N-16 是否一并做；E 是否随后做。

### 10.6 最终选定修复范围与完成情况（2026-12-19 用户拍板）

面对 30 条全量清单，用户决定**只保留会影响实际使用 / 数据安全的高严重度项**，其余暂缓。
最终执行 **8 核心 + 2 顺手 + 1 合规 + CountdownLatch 重写 = 12 项**：

| 已做项 | 内容 |
| --- | --- |
| S-04 + S-06 | `_cloneDiskNumbers` 改不可变数组 + `Volatile`；登出成功后立即清空，拒绝停止不再留下过期盘号；守卫读一致快照 |
| M-15 + M-16 | 克隆盘差集按源盘身份过滤（兼容 INQUIRY 16 字符截断）；盘号扫描改用 `PhysicalDiskControl.GetPhysicalDiskIndexList()`，失败回退 0..255 |
| N-01 | `VolumeOccupancy` 区分「确认无卷」与「枚举/打开/IOCTL 失败」并传播错误；`CloneVolumeLock.Acquire` / `FlushDiskCore`、`Scan` 全部 fail-closed |
| N-02 | 启动通用异常若已建立 iSCSI 会话，先登出再恢复源盘联机；登出失败保持脱机并带原因上抛 |
| N-03 | `ConfirmL2LedgerUnused` 探测异常、`InvalidateLedgerAt` 失败一律中止启动 |
| N-05 | v4 `TryLoadIndex` 校验容器长度覆盖索引最大已登记槽 |
| M-22 | `ConfigService` / `StateService`：IO 读取失败重试 3 次后抛错，只有解析失败 / 版本不符才重置；`.old` 已有备份时先挪成 `.old.prev` |
| E-01（最小集） | `ExpectedDataTransferLength` 上限 256 MiB + DataSegmentLength 校验；`MaxRecvDataSegmentLength` 夹取 `[512, 262144]`；`ProcessConnectionBuffer` 分发外层 try → Reject + 断连；强制回环监听 + 端口 `[1,65535]` 校验（引擎 + 设置窗） |
| High 11 / E-02 | `CountdownLatch` 重写为 `lock + Monitor` 状态机（`Add(0)` 无操作；无提前放行 / 丢失唤醒；不再创建 EventWaitHandle） |
| N-08 + N-09 | `PrepareL2BeforeStart` 容量检查提前到最前（覆盖 NoLedger / 清空重建）；槽数预检改比 `ConfiguredSlotCountFor` 标称槽数 |
| M-17 | `StopCore` 整体 try/finally：异常路径同样 Release 缓存 → 关源盘句柄 → 清 `_cleanupPending` |
| M-30 | `FlyDisk.csproj` 输出根 `LICENSE` / `THIRD-PARTY-NOTICES.md`；删 `AntdUI-LICENSE-Apache-2.0.txt` 并清理过时声明 |

**明确暂缓**：原 D 的 M-01、M-18、M-24、L-03、L-06、L-16、L-27（多选删后已消失）；
N-04、N-06、N-07、N-10、N-11～N-16；E-03～E-07；文档 / 帮助 / README / AGENTS / 旧语言键全量清理。
以上待本轮编译验证后再决定是否补做。
