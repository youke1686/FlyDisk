# flydisk-next 发版减法方案（功能盘点 + 砍功能清单）

> 用途：**代理的工作草稿本**，不是给用户看的正式文档。正式问题清单见
> [`next分支讨论二.md`](next分支讨论二.md)（§五，73 条 S/M/L）与
> [`flydisk-next分支审查_问题清单.md`](flydisk-next分支审查_问题清单.md)（§1–§4，A/B/C）。
> 基线：`feature/dual-mode` @ `607ccb1`（本地分支 `xuanjade-next`，上一轮 `0590664` = tag `review-0590664`）。

## 0. 要解决的问题

不是「bug 太多」，是**没有冻结线**：现在只有一条 `feature/dual-mode`，开发者每轮收到反馈就一边修一边加新功能，
修复和新 bug 混在同一批提交里 → 永远修不完、永远发不出。

流程解：
- `xuanjade-next` 继续当实验田，他爱加什么加什么；
- 从 `607ccb1` 拉 **`release/0.9`**，只做**减法 + bug 修复**，不接受功能；
- 发版物只从 `release/0.9` 出。

## 1. 这个 fork 到底加了什么（相对我们的 `0292edb`）

概览：256 文件，+20627 / −17944。按「新增入口」归类，共 7 块：

| # | 新增能力 | 主要文件 | 一句话说明 | 有 bug 吗 |
| --- | --- | --- | --- | --- |
| F1 | 写回（WriteBack）全链路 | `Engine/CachedPhysicalDisk.cs`、`WriteBackBuffer.cs`、`WriteBackJournal.cs`、`JournalLocator.cs`、`IWriteGroupBlockDevice.cs`、`JournalUi.cs`、`ModeManage.cs` | SCSI 写进内存脏块表就回成功，后台线程按「写回窗口」批量落源盘；三模式：安全 / 极速 / 极速·保护（带 `wb.journal`） | 是，最密集（A-1/A-2/A-4/A-5 + S-01/S-02/M-01~03） |
| F2 | 并行 target 外壳 | `Engine/ScsiParallelTarget.cs` + `FlyDisk.ISCSI` 改动 | 把 SCSI 命令拆成「读 4 worker / 写 1 worker / 其他 1 worker」三类队列并行跑（`ParallelTarget`，fork 里默认 **true**） | 是（S-03/M-04~M-11/L-02/L-03） |
| F3 | L2 账本 v5 | `Engine/L2LedgerLog.cs`、`SsdCacheService.cs`、`L2TrustPolicy.cs`、`SmartInfoReader.cs`、`L2Verify.cs` | 账本从「停止时整份写一次」改成「检查点 + 增量日志」；可信判据改 fail-closed；SMART 0xF1 基线比对 | 是（S-07/M-18~M-21/L-05/L-07~L-12） |
| F4 | UI 整体重写 | AntdUI 依赖 + `NavItemsPanel`、`Pages/`、`SplashForm`、`UiCard`、`UiAnimationClock`、`TriviaRotation`、`MessageForm`、`UIThemeHelper`、`Theming/*` | 侧边导航 + 卡片式页面 + 启动动画 + 轮播小知识 + 新弹窗框架 | 是（M-24/M-25/M-32~M-35/L-16/L-24~L-28） |
| F5 | 独立救援程序 | `FlyDisk.Rescue/`（6 文件）、`volume_lock_probe.py` | 另起一个 exe，主程序起不来时用来清 iSCSI 会话 / 联机硬盘 / 处理脏日志 | 是（S-09/S-10/M-29/L-19~L-21/L-23） |
| F6 | 工具三件套 | `Tools/BenchForm.cs`、`Tools/ReportForm.cs`、`Tools/SmartInfoForm.cs` | 跑分、导出报告、看 SMART 详情 | 是（M-30/M-31/L-17/L-18/L-22） |
| F7 | 开机自启 | `AutostartService.cs` | 写计划任务/注册表，开机拉起主程序 | 是（L-15） |

其它非功能变更：远程形态**被删掉**、`third_party/ISCSI` 归档删除、L1 默认关闭（`SchemaVersion` 4）、
旧布局扫描、`原理演示_写入.html`、`docs/` 下新增 11 份施工/评审文档、`smoke_startup.ps1`。

## 2. 砍单

判据：① 收益只对自己、不碰加速核心；② 砍完老版本能力一点不丢；③ 收益是锦上添花、bug 是数据风险；
④ 收益是核心但 bug 可局部修 → 不砍，列必修。

### 2.1 直接删（5 项，约 16 条消失）

| 砍什么 | 删哪些文件 / 入口 | 消失 | 理由 / 代价 |
| --- | --- | --- | --- |
| **F5 FlyDisk.Rescue 整个项目** | `FlyDisk.Rescue/` 全删、`FlyDisk.slnx` 引用、`volume_lock_probe.py`、导航入口 | S-09、S-10、M-29、M-30(部分)、L-19、L-20、L-21、L-23 | 主程序自己的 `JournalLocator` 已能启动重放；Rescue 反而自带 S-10「旧数据覆盖新数据」这种主程序没有的风险。建议整体移 `废/` 而不是硬删 |
| **F7 开机自启** | `AutostartService.cs` + 设置项 + 计划任务写入 | L-15 | 与「盘保持脱机」设计直接冲突（开机自动脱机 + 自动 iSCSI = 最易出「开机盘消失/蓝屏」）；我们仓库本来就把开机自动化归档为**未启用**，等于把否掉的东西捡回来 |
| **F6 测速 + 报告** | `Tools/BenchForm.cs`、`Tools/ReportForm.cs` + 菜单入口 | M-31、L-22 | 「看数据」不是「加速」；且 BenchForm 把 MiB 算的数标 MB/s，会误导对性能的判断 |
| **F4 装饰部分** | `SplashForm.cs`、`TriviaRotation.cs`、`UiAnimationClock` 装饰用途、`AboutPage` 动画段 | M-33、L-28、L-24、L-25 | M-33 = 启动遮罩被点掉后主窗永久透明不可见；纯装饰换开不了机，零收益 |
| **F4 「重新联机」独立页面** | `Pages/ReonlinePage.cs` + 导航项（回退到菜单「重新联机硬盘」） | M-34、M-35 | 菜单本来就能干；新页面在 UI 线程跑整轮 IOCTL |

### 2.2 留代码、关入口（3 项，约 11 条消失）

1. **写回默认改「安全（写透传）」** —— 实测性能提升来自读缓存，写回不是收益来源。
   默认关 ⇒ S-01、S-02、M-01、M-02、M-03 与上一轮 A-1/A-2/A-4/A-5 全部变潜伏；「极速 / 极速·保护」设置项保留。
   **但 S-02 仍必须修**（drain 放弃时连日志一起销毁，与默认值无关）。
2. **L2 账本 v5 退回 v4** —— 删 `L2LedgerLog.cs` 与检查点/重放入口，回到「停止时整份写一次」。
   L2 是读缓存，账本丢了只是缓存变冷，收益小、风险大。消掉 S-07、M-20、L-07、L-10、L-11、L-12。
3. **并行 target 的 FLUSH/FUA 特殊通道退回同步串行** —— 保留读并行（4 worker，性能来源），
   干掉「每条 FLUSH 一个线程池任务 + 30 s 栅栏 + Stop 只等 2 s」。消掉 M-04、M-06、M-07。

### 2.3 不砍，列必修

- 并行读 target **本体**（性能来源）→ 修 S-03、M-05、M-08。
- L2 可信判据 fail-closed（与「仅上次意外停服也要弹校验/清空/中止」的最新决策一致）→ M-21 属**口径对齐**。
- AntdUI + 新弹窗框架（回退成本 ≫ 收益），但**停止失败三分支 / drain 提示 / 强警告 T6 必须保持 `Dialogs.cs` T4 语义**。
- 克隆盘安全门 → S-04、S-05、S-06 必修（防 2026-12-07 登出抽走脏页事故）。
- 停止 / 关机生命周期 → S-08、M-12、M-13、M-14、M-17、M-23 必修。

## 3. 减法后的账

- 73 条 → **约 45 条**；
- 严重 10 → **必修 6**（S-02、S-03、S-04、S-05、S-06、S-08）+ 潜伏 1（S-01，建议顺手修）；
- 轻微 28 中约 20 条可**带病发版**（UI/字体/DPI/文案）；
- 真正卡发版的：严重 6 + 中等约 12。

## 4. 待用户拍板

1. 写回默认「安全」是否接受？（若不接受，S-01/S-02/M-01~03 必须先全修，发版会被拖住）
2. L2 v5：彻底退回 v4（删 `L2LedgerLog`）还是保留结构只关增量日志？倾向前者。
3. Rescue：硬删还是整体移 `废/`？倾向后者。
4. 开机自启是否影响用户日常使用？若要用，只能留，但必须单独做「开机时盘脱机」的严格校验。
5. Tools 粒度：砍测速 + 报告、**保留 SMART 查看器**（L2 判据排障要用，需修 L-17/L-18），是否可行？
