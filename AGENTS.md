# AGENTS.md

本文件供 AI 编码代理（Agent）阅读：项目结构、关键不变量、工作规则。

---

## 0. 新窗口先读这里

**只需要读两份**：本文件（工程约束与不变量）+ `D:\机械增压\FlyDisk_下一步工作清单与方案.md`（现状、下一步、决策点）。
其它文档按需查 `docs/README.md`（索引），不必通读。

**从工作区根目录（`D:\机械增压`）开新窗口**：先读 `D:\机械增压\AGENTS.md`（工作区地图与读取边界），再回到本文件。
**禁止递归扫描** `bin/`、`obj/`、`.vs/`、`docs/测试报告/`：前三个是生成物，最后一个是本机基准原始输出（已 git 忽略）。

**当前状态（2026-12-17 更新）**

- 分支 `feature/dual-mode`（**领先 `origin`，未推送**，见 `git log --oneline origin/feature/dual-mode..HEAD`）；**0.9.0-beta 已发布到 `hdd`（HDD-Supercharger）**：`main` 与 `feature/dual-mode` 已同步，tag `v0.9.0-beta`，发布包两套：`FlyDisk-v0.9.0-beta-win-x64.zip`（自包含）与 `FlyDisk-v0.9.0-beta-win-x64-lite.zip`（框架依赖，需 .NET 10 Desktop Runtime x64）。`origin` 未同步：`origin/feature/dual-mode` 仍在 `2451ca1`，`origin/main` 仍为 `0590664`；旧发布 tag `v0.2.0-beta` = `0247aab`。
- **0.9.0-beta 文档面（2026-12-16）**：README / README_en 重写并换新跑分截图，新增 `docs/教程_5分钟上手.md` 与 `docs/发布说明_v0.9.0-beta.md`，`TODO.md` 按剩余事项重写，读缓存 `原理演示.html` 补 L1/L2 标签与入口，新增 `原理演示_写入.html`；`UpdateService` 的版本与仓库地址改为 `XuanJade/HDD-Supercharger`；`FlyDisk.csproj` 版本升至 `0.9.0-beta`；帮助文档修正“只支持读缓存”等旧文案。测试 593/593。
- **静态测试 707/707 通过**（2026-12-17：W8.3 36 项 + W9 紧凑分帧日志/重放与写放大方案 A + L1 方案 A 默认值/迁移/预热测试；含 W8.2-4 K 停止安全门与 B-1/C-6；既有环境用例「缓冲排空后快路恢复」在系统内存越过 95% 水位时仍可能失败，以最新 RESULT 为准）。
- **Gate A 已完成（2026-12-17，不写产品代码；反作弊快筛按用户指示暂缓）**：POC-0 **判死**（同 target 第二次登录 `0xEFFF003F` 被拒；双 target 同一 LUN 触发 disk 158 + **partmgr 59**，第二块盘 Offline+ReadOnly；未装 MPIO）；W11 应用级基准无收益（热读 FlyDisk 缓存 156–219 MB/s < Windows 文件缓存 666 MB/s；写/复制慢于裸盘，极速·保护最慢）；E2 判定 L1 独立价值 <10%（实测为负）→ 需出 L1/预热简化书面计划（不改默认值）；L2 RTO 5.35 GiB 占用崩溃后全量校验 43.9–95.4 s，推算 256 GiB 约 35–76 min/1 TiB 约 2.3–5.1 h → **W9 优先**；附带发现 L2 校验后直接启动触发 partmgr 59/克隆盘只读（先联机再 `TryOffline` 脱机可恢复）。记录见 `docs/GateA_低成本生死判定_记录_20261217.md`，原始数据在 `docs/测试报告/GateA/`（git 忽略）。
- **启动兜底修复 + 启动冒烟（2026-12-17）**：`Program.Main` 改为顶层 try/catch + `Run()`；`SetUnhandledExceptionMode` / `ThreadException` / `AppDomain.UnhandledException` 提前到 `ApplicationConfiguration.Initialize()` 之后、`UIThemeHelper.Initialize()` 之前（后者在部分机器上会提前建出窗口句柄，原先必抛 `InvalidOperationException` 导致启动即崩）；`ReportCrash` 同时写 `debug-security.log`。新增仓库内 `smoke_startup.ps1`（管理员：启动真实 exe，断言窗口出现且不新增 `crash.log`，自动关闭；`-DryRun` 可非管理员验证路径）。构建 0 错误，593/593。
- **独立救援工具 FlyDisk.Rescue（2026-12-17）**：新增独立控制台项目 `FlyDisk.Rescue/`（不引用主程序 `FlyDisk.dll` / WinForms / AntdUI，仅依赖 `DiskAccessLibrary.Win32` 与 `ServiceController`）。提供 `--status`（只读状态）、`--restore` / `--cleanup` / `--online`（FlyDisk 运行中拒绝；只清理配置 IQN 会话与门户；联机 `persist=true`）、`--show-commands` / `--check` / `--repair`（默认 `chkdsk /scan`，`/f` 与 `/r` 强确认、拒绝系统盘）、`--self-test`。不改 `wb.journal` / `cache.dat` / `index.bin` / `config.json` / `state.json`；构建 0 错误、自检 26 项通过；**尚未并入发布 zip**。
- 已完成：W2–W7、W8.0（真机 6 条用例 2026-12-09 全过）、W8.1 的 P0/P1a/P1b-1/无锁队列/发送攒批；远程功能已下线；
  **AntdUI 界面已并回主线（2026-12-14，构建 0 错误、298/298；正式身份 FlyDisk.exe / %ProgramData%\FlyDisk / FlyDisk.SingleInstance）**。
- **界面重构（2026-12-09，7 项需求）已落地**：左导航 + 右内容区、主页双信息区 + 硬盘温度/状态卡片、机械硬盘小知识、
  快捷工具（快速测速 / 详细报告 / SMART）、重联硬盘页（多选 / 全部 / 停止后自动联机）、三档模式、任务计划开机自启。
  施工计划与逐批记录见 `docs/UI导航重构与主页改版_施工计划_20261209.md`。
- **W8.3 组提交（2026-12-16 已落地，593/593）**：`WriteBackJournal.AppendGroup` 组 fsync、`IWriteGroupBlockDevice`/`CachedPhysicalDisk` 组暂存与提交、`ScsiParallelTarget` 写队列成组（最多 64 条 / 2 MiB，FUA 后停收，无定时窗口，单条回退原路径）、`TargetService` 写组诊断计数；真机 4K 随机写三遍中位：极速·保护 QD32 9,671.13 IOPS（逐条 9.7×、写穿 22.0×）、QD1 829.23 IOPS（与逐条基本持平，相对写穿 1.7×，不宣称 QD1 达 3×）；真机进程强杀 + 日志重放 20 轮数据校验通过。实现与证据见 `docs/W8.3_组提交_实现与真机验收_20261216.md`；原始日志在 `docs/测试报告/W8.3/`（git 忽略）。
- **W8.2 数据安全收口（2026-12-15 起，主体完成）**：按 `D:\机械增压\FlyDisk_下一步工作清单与方案.md`（2026-12-15 评审修订版）执行，
  施工清单 `docs/数据安全收口_施工清单_20261214.md` 已同步修订：A-1 改 fail-closed（非空日志默认 T6 强警告）、新增 W8.2-3 L2 可信收紧、
  A-2a 背压有界（默认 30 s）、B-3/B-4 前移到 B-9 之前并补进程强杀恢复、故障注入为跨批强制项。
  进度：**W8.2-1/2/3/5/6/7/8/9/10、W8.2-4 的 B-1/C-6 与停止新方案 K 已落地（2026-12-16，557/557）**；W8.2-4 的 A-3 锁卷因真机 W8.2-0 发现锁卷期间 iSCSI Logout 固定返回 0xEFFF0040，已由候选 K 替换：正常停止按“锁卷 → 克隆盘临时脱机（persist=false）→ 锁保持中登出 → finally 解锁/关句柄”执行（占用/脱机失败按 VolumeBusy 拒绝并回滚；登出失败解锁并恢复联机）；真机验证占用拒绝约 32 ms、成功停止引擎 201–426 ms（锁+脱机+登出 172–406 ms）、32 MiB 脏数据哈希一致、事件日志无 157/51、下次启动克隆盘自动联机；完整记录见 docs/W8.2-4_停止方案评审与真机验证_20261215.md；R9 于 2026-12-16 空闲环境复测通过（16 MiB 工作集、8 KiB 块、三遍中位：4K QD1 13,974.78 IOPS、4K QD32 82,764.99 IOPS、64K 顺序 427.77 MB/s、1 MiB 顺序 704.00 MB/s；记录见 docs/W8.2-0_真机预验证记录_20261215.md §七）；T6 真机界面可执行项 2026-12-16 已验证（三档启动与状态栏、重联页、快速测速对比、自启任务创建/删除、120 DPI；记录见 docs/UI导航重构与主页改版_施工计划_20261209.md 末尾），仅剩硬件/重启受限项（真实 SMART 温度、实际重启自启、H 加速前后测速对比）；
  之后其余批次；**多会话 iSCSI 不再默认接续，须先过 Gate A**。
  理由：写回 / 日志 / 停止链上有 5 条"已确认写可能丢"的路径，多会话会成倍放大。
  2026-12-15 合并前的 UI 动画/调度改动已单独提交 `47353c3`（构建 0 错误、298/298），不混入 W8.2 提交。
  （AntdUI 并回主线已于 2026-12-14 完成：构建 0 错误、298/298，方案见归档 `归档/docs_20261214/AntdUI并回主线_施工计划_20261214.md`。）
- **W9 核心实现 + 写放大方案 A + L1 方案 A（2026-12-17 用户确认后落地，707/707）**：L2 账本升级 v5（检查点 13 B/条）+ LogVersion=2 紧凑分帧日志（24 B 帧头、最多 64 op/帧、Insert/Update 18 B、数据校验 32 位，批内顺序 flush；崩溃丢未落帧尾批仅缓存 miss）；v4 只读兼容并首次加载后迁移 v5；`L2Verify` 支持 v5/v4；`TryClear` 清日志但保留 `wb.journal`；Recovered 与 Clean 同等走 W8.2-3 可信门（联机/SMART 计数 Unknown 或 Changed 仍 T6/中止）。L1 方案 A：`EnableMemoryCache`/`EnablePreheat` 默认 false，预热要求 L1 开启；`ConfigSchemaVersion=4`，v2/v3 旧配置迁移时关闭 L1/预热并提示。免管理员/UAC 真机复测见下条；管理员权限的物理盘/iSCSI/L2Verify/SMART/USB T6 真机待补。
- **W9 写放大方案 A 真机复测（2026-12-17，`docs/测试报告/W9/raw_acceptance_20261217_compact.txt`）**：700k 块（8 KiB，5.34 GiB）强杀后 Recovered 重放 699,968 op、droppedTail=0、保留 99.9954%（未落帧尾批 32 op = 256 KiB 缓存 miss）、抽样 2000/2000 正确，load/重放 1.16 s、recover 进程 wall 1.78 s；M1 元数据写入 12,866,216 B / v4 同状态实际快照约 14,700,136 B = **0.875×（≤1.0× 通过）**；M2 多会话 10 轮写放大 **0.0084–0.0136×（≤0.1× 通过）**；v4 迁移通过。管理员权限的物理盘脱机/iSCSI/L2Verify/SMART/USB T6 真机待补。
- 已定未落地：Gate A 结论 POC-0 判死 → 不启动多会话 POC-1/W12；W9 管理员权限真机补测（物理盘校验/iSCSI/SMART/USB T6）与空闲窗口检查点优化；反作弊快筛暂缓；W8.4 本地 iSCSI 访问控制仍为公开发布前必做。
- **UI 动画/资源调度（2026-12-15）**：新增 `UiAnimationClock`（单一计时器、真实 dt、空闲自动停）；Inspector/Form1 隐藏或最小化时停 UI 轮询；`BriefView`/`SpeedTile` 复用绘图画刷并在隐藏时释放；快捷工具/关于页做静态页复用（隐藏/主题/语言时清缓存）；左侧导航高亮改为 `NavItemsPanel` 滑动胶囊；`RoundedCheckbox` 缩为 22 逻辑像素；About 页去掉重复主题应用并批量布局。
- 界面重构的**真机验收**可执行项已于 2026-12-16 执行（三档启动与状态栏 / 测速对比 / 自启任务创建删除 / 重联 / 120 DPI）；仍受硬件与重启限制：真实 SMART 温度读数、实际重启后的自启静默拉起、H 加速前后快速测速对比。
- 工作区可能领先远端：先 `git log --oneline origin/feature/dual-mode..HEAD` 看未推送提交。

**三条最容易忘记的约束**

1. 任何改动先写书面计划、等用户确认；**未确认 = 不动手**（见下方最高优先规则）。
2. 改核心路径（L1/L2/写回/停止/克隆盘）必须补测试并跑全量，不要只跑单场景。
3. 基准 `-WarmSeconds` **绝不能设 0**，否则测到冷盘、会误判成代码回归（§4.2）。

---

> 当前进度：W2–W7 已完成；**W8.0 停止安全门真机 6 条用例全部跑完**（安全属性全过，容器截断后校验不可用的缺陷已修）；W8.1 的 P0、P1a、P1b-1、接收/发送无锁化与 fork 攒批已落地；远程功能已整体下线（§2.5）；
> **2026-12-09 界面重构 7 项需求已落地**（左导航 / 主页双信息区 / 小知识 / 快捷工具 / 重联硬盘 / 三档模式 / 开机自启）；
> **2026-12-14 AntdUI 并回主线**（构建 0 错误、**298/298**），静态测试基线随之上调；P1b-2（源盘 OVERLAPPED）见 §2.8。

> **最高优先工作规则（先计划、后动手）**：任何修改都必须**先给出书面修改计划，等待用户明确确认后再动手**。
> 不得边想边改，不得未经确认改动任何文件。计划至少写清：改哪些功能、每处怎么改、为什么、影响面/风险、需要用户敲定的细节。
> **用户未确认 = 一律不动手**；计划被修改后要重新确认，不能拿“上次那份计划”当授权。
> 这条规则优先于本文件其余所有内容。

---

## 一、项目概述

**FlyDisk** 是面向机械硬盘（HDD）的块级缓存加速器：内存 L1 + 另一块盘 L2（推荐 SSD）两级缓存，对上层仍是一块普通本地固定盘。

- **形态**：单进程 WinForms（`FlyDisk.exe`，`requireAdministrator`），界面与引擎同程序集。
- **接管**：启动时整盘脱机 + 独占打开，用自研 iSCSI target 把盘重新暴露给 Windows（只监听 `127.0.0.1`）；Windows 挂回原有 NTFS 卷，读写先过缓存层。
- **为什么不用 WinFsp**：阶段一文件系统形态会被游戏启动器判定“不是正常本地卷”。iSCSI 块设备对外是 `disk.sys` 枚举出的真实磁盘。
- **读缓存 + 极速模式 RAM 写回（W6-2/W6-3）**：安全模式写透传；极速模式写先确认到 RAM（默认 2 秒窗口、脏上限 `min(1/8 物理内存, 2 GiB)`），后台按 LBA 合并落盘，FLUSH/FUA 同步落盘。可选的**掉电保护**（每盘 `wb.journal`）需该盘有 L2 卷。
- **停止后保持脱机是设计**：使用 L2 的盘停止后保持脱机；未使用 L2 的盘在用户主动停止成功后由界面层**自动尝试联机一次**。启动失败清理/克隆盘重试/关机路径不自动联机。
  2026-12-09 起另有配置项 `AutoReonlineAfterStop`（需求 2，默认关，「重联硬盘」页的开关）：打开后**连使用 L2 的盘**停止后也自动联机，
  代价是下次加速时该盘 L2 账本会被判过期、要先校验（界面红字警告，日志 `main.log.stoppedDiskAutoOnlineL2`）。默认口径不变。
- 项目 Beta，GPL-3.0-or-later。

### 单进程分层

| 层 | 命名空间 | 主要内容 |
|---|---|---|
| 界面层 | `FlyDisk` | `Form1`（AntdUI 窗口 + 左导航 + 页面宿主 + 启停/状态栏/日志/小知识）、`Settings`、`Inspector`、`PickerForm`、`L2Manage`、`ModeManage`、`L2Verify` UI、`HelpDocument`、`UpdateService`、`Program`、`MessageForm`/`SplashForm`/`UiAnimationClock`/`PickerList`/`SimpleList`/`UiCard`/`RoundedCheckbox`/`SplitterBar`/`UIThemeHelper`（AntdUI 弹窗、遮罩、统一动画时钟、列表与主题）、`TriviaRotation`、`AutostartService`、`Pages/ReonlinePage`、`Pages/AboutPage`、`Tools/`（SMART / 详细报告 / 快速测速） |
| 引擎层 | `FlyDisk.Engine` | `TargetService`、`CachedPhysicalDisk`、`PhysicalDiskHandle`、`IBlockSource`、`CacheService`（L1）、`SsdCacheService`（L2）、`IscsiInitiator`、`LogService`、`SystemMemory`、`L2Verifier`、`CloneVolumeFlush`/`CloneVolumeStopGate`、`ScsiParallelTarget`（W8.1）、`SmartCounterReader`/`SmartInfoReader`（SMART 展示，不参与账本判据） |
| 模型层 | `FlyDisk.Models` | `DiskConfig`/`DiskModeConfig`/`CachePolicy`、`CacheStats`、`ConfigService`、`ServiceConstants` |
| 主题层 | `FlyDisk.Theming` | `ThemeManager`/`ThemePalette`/`ThemedForm`/`ThemedTabControl`/`AppIcon`/`ShortcutIcon` |
| 本地化 | `FlyDisk.Localization` | `Locale`/`LocalizationManager`（zh-CN/en-US） |

- 主按钮链：启动加速 → 取消请求 → 停止加速。启动 = 占用检查 → 校验 → 脱机 → 独占打开 → 装缓存 → 起 target → 自动登录；启动失败默认恢复原状，**克隆盘类失败例外**（源盘保持脱机，整套重试必须从脱机起步）。多盘“全成或全不成”，已起的其它会话全部停掉并保持脱机。
- 用户可见过程信息由界面层说；引擎异常/自检/降级只落诊断日志。

---

## 二、关键设计要点

改动下列代码前先读懂并保持约束；要改变必须同时改文档与测试。

### 2.1 目标盘与启停

- **启动异常兜底顺序（2026-12-17）**：`ApplicationConfiguration.Initialize()` 之后、`UIThemeHelper.Initialize()` 之前必须完成 `SetUnhandledExceptionMode(CatchException)` + `Application.ThreadException` + `AppDomain.CurrentDomain.UnhandledException` 注册。WinForms 规定线程上一旦创建过窗口句柄就不能再改异常模式，而 `UIThemeHelper.Initialize()` 的全局字体/AntdUI 初始化在部分机器上会提前建出句柄（本机实测必现）。`Main` 另包顶层 try/catch：写 `crash.log` / `debug-security.log` 并弹最小 MessageBox，避免启动阶段静默退出。
- **启动硬拦**：非系统盘/非程序所在盘/非 pagefile 所在盘/非只读/有稳定身份（`型号|序列号`，无序列号拒绝）；块大小 4 KiB；L2 不能与被加速盘同盘。机械盘/可移动介质只警告。判据统一走 `PhysicalDiskHandle`。
- **脱机前占用检查**：界面层在选盘与 L2 配置/容量校验后、任何盘脱机前，逐盘串行调用 Handle2 扫描；发现占用时红字提示，分支「继续启动/终止启动」。校验 L2 入口也先做一次；启动预检里触发的校验不重复。引擎不参与该判断。
- **独占**：`IOCTL_DISK_SET_DISK_ATTRIBUTES`（persist=true）整盘脱机 + `dwShareMode=0` 独占。探针句柄用 `FILE_SHARE_READ|WRITE|DELETE`；独占只由 `dwShareMode=0` 保证。
- **首次启动确认**：`WarningAccepted=false` 时在语言确定后、旧 L2 检查前显示 `WarningForm`；同意才写 true；不同意/关闭直接退出，不触碰磁盘。
- **停止顺序（不可颠倒）**：**⓪′ 锁卷→克隆盘临时脱机→锁保持中登出（W8.2-4 K）** → 拒绝仍有发起程序 ESTABLISHED 连接的停止 → `_disk.IsIdle` 空闲预检（最多 2 秒）→ 停 target → 关 LUN 后端（fence）→ 判空闲（2 秒）→ 提交账本（干净/脏）→ 等待真正空闲后释放 → 关句柄（盘保持脱机）。自动挂载登出失败按 0s/0.5s/1s 重试 3 次；关机只试一次。2 秒只是干净/脏判据，不是等待终点；没等到先落脏账本，再内联等到真正空闲。**永不强放**：释放/关句柄必须完整执行。停止期间 `IsStopping=true`，禁止重入/改设置/校验/联机。
- **停止安全门（W8.2-4 候选 K，2026-12-16 已实现；替换 W8.0 刷写+静默窗口门）**：登出 iSCSI 会话 = 从设备栈摘盘，必须在登出前确认并冻结克隆卷写入。`TargetService.StopRunningCore`：
  ① 对克隆盘每个卷打开句柄并 `FSCTL_LOCK_VOLUME`（`CloneVolumeLock`）：有打开文件/占用/无法锁 ⇒ 立即按 `VolumeBusy` 拒绝（target/会话/盘全在；实测 6–32 ms）；锁成功即把卷刷空并卸载；
  ② 保持锁句柄，对克隆盘整盘临时脱机（`PhysicalDiskHandle.TryOfflineClone`，`persist=false`；锁后仅数毫秒）；脱机失败 ⇒ 解锁并把已脱机盘恢复联机后拒绝（`VolumeBusy`）；
  ③ 保持锁句柄调用 `IscsiInitiator.Disconnect` 登出：磁盘已脱机，实际绕过设备忙 `0xEFFF0040`，登出时没有可写入缝隙；成功后 `Commit` 解锁/关句柄（设备随会话消失）；登出失败 ⇒ 解锁并 `TryOnline(isClone:true)` 恢复联机，走既有 `InitiatorLogoutFailed`/连接检查；`finally` 始终解锁/关句柄（未提交则恢复联机）。
  真机 2026-12-16：占用拒绝约 32 ms；成功停止引擎 201–426 ms（锁+脱机+登出 172–406 ms）；32 MiB 脏数据哈希一致；事件日志无 disk 157/51；下次启动克隆盘自动联机。候选 B（锁卷后直接掉连接产生 157/51）、J（带打开文件仍强制脱机）、C（登出时锁已释放）否决/不推荐；评审与实施记录见 docs/W8.2-4_停止方案评审与真机验证_20261215.md。
  **W8.2-4（C-6，2026-12-15）**：停止中主按钮变为「跳过本轮（强制停止）」：先 T3 危险确认，再通过 `TargetService.RequestSkipStop()` 让安全门尽快退出，随后 UI 调 `ForceStop`（一律脏账本）；界面状态栏显示「当前阶段 + 已用时」（`StopPhase`/`StopProgress` 回调，阶段含锁定克隆卷、临时脱机克隆盘、登出、等空闲、排空）。
**强制停止一律落脏账本**（`StopCore(forceDirtyLedger:true)`），分支框加 ⚠️ 丢数据警告；**关机**（W8.2-4 B-1，2026-12-15）仍保留刷写兜底：预算默认 **15 s 可配置**（`DiskConfig.ShutdownFlushBudgetMs`，夹到 [1,60] s），刷写超时也等待刷写线程真正退出后再拆 target，失败/超时落脏账本、不拒绝关机；**启动失败清理** `Stop(verifyVolumes:false)` 不跑停止安全门。旧 W8.0 刷写 + 600 ms 静默窗口门已从正常停止移除（`CloneVolumeStopGate.IsQuiet` 已删除，仅保留关机刷写兜底与账本判定 `DecideStoppedLedger`）；W8.0 真机 6 条用例记录保留为历史。
  **真机 6 条用例已于 2026-12-09 全部跑完**（记录见 `docs/W8.0_停止安全门_真机验收记录.md`）：安全属性全部通过——
  写入中拒绝、强制停止落脏账本、关机走"尽力刷 2 秒"超时分支、下次启动拒绝盲信并靠逐块校验修回 16 279 块。
  当日暴露并修复了一个"安全但不可恢复"的缺陷：容器被缩容截断后校验不可用、只能清空（见 §2.3 与 `TODO.md`）。
- **脏账本不碰容器**：`CommitLedger(Dirty)` 不 Flush、不 Dispose 容器（可能仍有命令写容器），只追加日志 `DirtyCommit`（W9；日志不可用时退写 v5 检查点）；下次启动探测为 `Dirty`，引擎拒绝装载、必须走校验/清空/中止。
- **停止失败 → 三分支**：检查占用/强制停止/确认；失败原因区分登出失败、另有发起程序连接、在途未结束、**VolumeBusy**。设备忙 `0xEFFF0040` 是 Windows 因占用拒绝移除设备，不是登出 API 坏；分支框先扫克隆盘占用（最多 3 个进程），完整清单落日志。扫描覆盖**裸卷** `\Device\HarddiskVolumeN` 与**裸盘** `\Device\HarddiskN\DRN`；不自动杀进程。W3 守卫**绝不探测克隆盘**（探测前跳过源盘/克隆盘，`Interlocked` 单飞），否则每 2 秒一份裸盘句柄会让停止一直设备忙。
- **占用查询**：菜单入口，只列联机盘；进度可取消；结果只读可复制。实现 `Engine/HandleScan/`（Handle2，MIT）+ `Engine/VolumeOccupancy.cs`；只对 File 类型句柄查名字，跳过本进程。
- **弹窗模板**：T1 告知/T2 失败/T3 确认/T4 分支/T5 崩溃。T4 无默认按钮，最右“什么都不做”，关闭/Esc 同义；正文结论→空行→明细→空行→“请…”；后果段 ⚠️ 打头。除崩溃兜底外禁止直接 `MessageBox.Show`。
- **自动挂载**：MSiSCSI 服务在跑 → AddPortal → Login；只清理本程序会话/门户，不停系统服务。`IsInformationalSession=false`、`IsPersistent=false`。登录失败 = 启动失败，引导关闭「启用自动 iSCSI 登录」后重试手动挂载。
- **源盘联机起步/克隆盘只读恢复**：源盘刚脱机后发 `IOCTL_DISK_UPDATE_PROPERTIES`，避免克隆盘被判冗余路径；克隆盘仍只读时 `TryOnline(isClone:true)` 先清只读位再联机；只对克隆盘做。
- **Gate A 观察（2026-12-17）**：L2 校验后源盘保持脱机直接启动也会触发 partmgr 59（克隆盘 3 被判冗余路径/只读）；先联机再用 `PhysicalDiskHandle.TryOffline`（带 `IOCTL_DISK_UPDATE_PROPERTIES`）脱机后启动正常。待 W10B/partmgr 59 专项评估启动路径是否需刷新属性。
- **运行期双写守卫（W3）**：每 2 秒复核源盘仍脱机 + 同签名在线盘（排除本会话克隆盘）；命中 `BlockWrites` 冻结写路径（SCSI Medium Error），读放行，只告警不自动停服。启动由 `PhysicalDiskHandle.Open` 自动脱机，失败拒绝启动。
- **多盘同时加速**：一块盘 = 一个 `TargetService`；每块盘一份 `DiskConfig.Clone()`，端口 = 配置端口+序号、IQN 加后缀；每盘独立 L2。全成或全不成，失败聚合一次弹窗；副本检查按会话级，克隆盘失败先摘 iSCSI 会话再停 target；整套重试只针对 `IscsiCloneCheckException`。
- **关机/注销**：走 `TryStopForShutdown()`——不做“有连接就拒绝”，卷刷写尽力而为，绝不外抛；只落诊断日志。

### 2.2 L1（内存缓存）

- 非托管内存池：`Marshal.AllocHGlobal`，64 MB Slab 为目标，槽位=会话块大小。块几何由 `Models.BlockGeometry` 统一推导：有 L2 用该盘 L2 条目的 `SectorsPerBlock`，无 L2/停用/未设置用 `ceil(4096/扇区)`；块 4 KiB–1 MiB、整扇区对齐。非 2 幂块按“装得下的整数块”分 Slab，偏移 `(槽号+1)×块大小`。
- 索引 `ConcurrentDictionary<全局块号, SlotRef>`（键=LBA/SectorsPerBlock）；没有文件表/CacheEntry/BitArray。
- LRU：时间桶 + 自排序队列；`AcquireSlot` 按需摘一批，另有 1 秒水位节拍。查找/提升/拷贝/失效共用 `_wheelLock`；槽位带 Slab 与槽号，归还 O(1)。
- 水位：`EvictionThreshold` < `StopCachingThreshold`；安全模式取 config，极速 0.85/0.95。Slab 整块空闲才 `NativeMemory.Free`。
- **L1 硬上限（W2）**：`L1MaxBytes` 0=自动 25%（最低 256 MiB）、-1=按水位、正数=字节。`ResolveL1MaxBytes` 生效；超限先 LRU 腾槽，仍不够拒绝扩池。统计/检查器/设置页均暴露。
- **默认策略（2026-12-17 L1 方案 A，用户确认）**：`DiskConfig.EnableMemoryCache=false`、`EnablePreheat=false` 为默认值（新装与迁移后）；默认只用 L2 读缓存 + RAM 写回/写回日志；设置里保留手动重新开启 L1/预热的开关。旧配置（`ConfigSchemaVersion` v2/v3）在 `ConfigService.TryMigrate` 迁移到 v4 时关闭二者并给出一次性提示，其它配置保留。
- 没有手动清空/归还 Slab 入口；将来做按钮+引擎方法，不恢复死代码。

### 2.3 L2（SSD 缓存）

- 按需按 Slab 增长的 `cache.dat` + 账本 `index.bin`（v5 检查点，13 B/槽环条目 + 8 B ghost + 整段 FNV64 尾哈希，条目校验和由整段哈希覆盖）+ `index.log`（W9 LogVersion=2 紧凑分帧日志：24 B 帧头含 magic/载荷长/类型/frameSeq/头+载荷 32 位 FNV 校验，每帧最多 64 op / 4 KiB；Insert/Update 18 B（含 32 位块数据校验和），Invalidate 13 B、RingPush 6 B、RingPop/Discard 5 B）；运行期内存攒批，每 4096 op 或 32 MiB 数据执行 `cache.dat.Flush(true)` → 写 `DataBarrier` 帧 → 日志 `Flush(true)`；正常停止追加 `CleanCommit(源盘基线)`，脏停止追加 `DirtyCommit`（不碰容器）；日志 ≥64 MiB 时写检查点并轮换日志；日志写入/刷盘/检查点失败 ⇒ 停用 L2、旋转容器戳作废本次账本、不写 Clean 提交。崩溃丢失未落帧尾批（≤64 op，只造成缓存 miss）；尾帧半帧/坏帧整帧丢弃，非尾部帧坏/帧序号断号 fail-closed。v4 `index.bin` 只读兼容并在首次可信加载后一次性迁移 v5；v5 启动不再每次轮换容器戳，状态由日志最后提交/未提交决定；启动重放只校验最后一个 DataBarrier 之后尾部槽的 dataHash（不符当 miss）。容量规整到整 Slab；不一次性预分配；扩展优先 `SetFileValidData`，失败只停扩容不停 L2；空闲栈升序出槽。
- 准入：M 环（FIFO-reinsertion）+ ghost；只有“回源读到整块”入口。激进期有空槽就落，保守期只收 ghost 命中；保守线 `SsdConservativeThreshold`（安全 0.80，夹到 [0.50,0.99]）。L1 命中对 L2 静默。
- 顺序流采样：连续 ≥64 块视为顺序流，之后安全 1/8、极速 1/16 采样；只挡新块，已在 L2 的仍刷新。极速保守线 0.95、ghost 2.0。
  **账本可信判据（W8.2-3 已落地 2026-12-15，fail-closed）**：打开时原本脱机才可采信。联机/上次未正常关服/身份戳不符 ⇒ 不可信；正常停止写源盘 SMART 0xF1 基线。预检依次：损坏/旧格式 ⇒ 清空或中止；非 Clean ⇒ 校验/清空/中止（不可绕过）；盘原本联机 ⇒ 不可信；脱机可读计数且可靠、与基线相等 ⇒ 放行；**读不到/未证明可靠/无基线 ⇒ 一律不可信**（`L2TrustPolicy` 统一判定：内建/桥接/可移动/热插拔同一口径，进入 T6 强警告的校验/清空/中止，不再对"内建盘"自动放行）。隐藏 `AllowRiskBypass` 只对可解释的在线/计数变化/计数不可读/无基线情形给出 T6 强警告里的「无视风险启动」；每次风险接受写入 `state.json` 审计字段（`LastL2RiskAcceptance*`）与诊断日志；不覆盖脏/失效/旧格式/损坏。引擎只认 `BlockSourceInfo.LedgerTrustEstablished` 或显式 `AllowOnlineLedger`（风险接受），否则拒绝装载已有账本（`engine.l2.ledgerUntrustedUnproven`）。
- **职责边界**：要不要清/校验/缩放由 UI 在脱机前问（`Form1.PrepareL2BeforeStart`）；“清空”= `L2Manage.TryClear`（用引擎/校验器共同单实例锁做闸，W9 一并删除 `index.log`/`index.log.tmp`，永不删/改 `wb.journal`）。引擎不自作主张，不静默降级；L2 初始化不自洽抛 `L2LedgerUnusableException` 终止启动。只读探测只输出事实。
- **W9 账本状态与可信**：`TryReadLedgerStatusAt` 新增 `Recovered`（检查点+日志完整但上次未 Clean 提交）；`CleanCommit`/`DirtyCommit`/头与日志不匹配/日志损坏/戳不符分别映射 Clean/Dirty/Dirty/Dirty/Dirty；`Stale` 覆盖日志。`L2TrustPolicy` 把 Recovered 与 Clean 同口径处理：源盘原本脱机且 SMART 计数匹配才信任，联机/计数 Unknown/Changed 仍 fail-closed（T6 校验/清空/中止或显式风险接受）。`Form1` 预检对 Recovered 同样读取 SMART 证据；`L2Manage` 将 Recovered 视为可信账本展示。
- **L2 管理**：单窗口配置表，列=盘|卷|上限|实占|每块扇区|索引内存|启用|状态；卷/上限/扇区行内编辑；改上限按 5% 规则重算块大小；有可识别容器后块大小锁定；启用=本次参与，停用=只 L1 且保留文件；清空=删内容留配置；删除条目=删文件。配置不完整启动前统一拒绝。目录 `<卷根>\FlyDisk.Cache\<身份散列>\`，只扫一级子目录。
- **预热（W5）**：仅极速、且要求 L1 开启（`EnableMemoryCache=true`）；**2026-12-17 采用 L1 方案 A 后默认关闭**（`EnablePreheat=false`），用户手动启用 L1 + 预热才开启；仍延迟 10 秒，优先 L2 freq≥2，无则全部 L2 块（最多前 1M 块），约 100 MB/s 只读 L2、只填 L1；未命中不回源/不写 L2；与读写共用 `_ioLock`；停止/冻结取消并等待。状态栏/日志显示进度；配置 `EnablePreheat`、`PreheatDelaySeconds`、`PreheatRateMBps`、每盘 `PreheatEnabled`。
- **L2 元数据内存守卫（W4）**：58 B/槽 + 40 B/ghost；超物理内存 10% 拒绝启动；UI 预检与构造函数双守；ghost 数先 long 再夹 int；L2 管理的索引估算与 5% 规则口径一致。
- 旧布局 `<卷根>\FlyDisk.Cache\cache.dat|index.bin` 不再支持：启动扫描并询问删除；“否”=退出。
- 每盘 `L2Disks` 条目：`DiskIdentity/OwnerHash/Enabled/CacheVolume/MaxBytes`；旧 `EnableSsdCache`/`SsdCachePath`/`SsdCacheMaxBytes` 仅保留兼容（已无读者）。
- 启动预检顺序：配置完整性 → 同卷容量合计 → 容器归属 → 账本可信 → 容量超限/变化。本次不用 L2 但留着可信账本时，`ConfirmL2LedgerUnused` 只改身份戳让账本失效（保留文件），拒绝则中止。账本缩放按位置截断/保留并弹窗确认。容量不足阻止启动（保留 1 GiB 空闲）；多盘同卷按合计上限校验；运行期扩 Slab 前也查剩余空间。
- **校验/修复（`L2Verify.cs`）**：绝不构造 `SsdCacheService`（构造会轮换身份戳）；槽位数以盘上记录为准；源盘只读+保持脱机；只回写 L2 容器；按容器头归属散列收窄候选；打开前 UI 先做占用检查。
  **容器被截断后仍可校验**（2026-12-09）：索引记的槽数 > 容器槽数 = "容器被截断过"的签名，此时越界槽条目按"越界"丢弃、只校验容器范围内的块（与主装载 `TryLoadIndex` 的缩容口径一致）；反方向（索引 ≤ 容器）出现越界槽号仍按损坏拒绝。以前两侧都直接拒绝，于是"一次异常关机 + 容器曾缩容"只能清空整层缓存。
- **L2 运行期 IO 故障**：停用 L2、读回源、写失败作废受影响映射、未登记新槽退回空闲；本次停止跳过账本提交，下次要求校验/重建；源写失败可能已部分完成，作废整个请求涉及的 L1/L2 范围。

### 2.4 写路径

- 安全模式写直透物理盘（`FILE_FLAG_WRITE_THROUGH`）；写后按块处置：整块覆盖 `UpdateBlock`（只刷已有副本，W1），残缺首尾块作废。
- **W7 部分写合并（2026-12-07）**：写穿模式非整块覆盖时，块已在 L1/L2 则源写前 `CacheService.TryPeekBlock` 取旧整块打补丁，源写成功后 `UpdateBlock`；未命中不新建、仍作废。512 B/非对齐写不再踢掉整块；写回模式由 `WriteBackLocked` 天然覆盖。
- **W6-2 RAM 写回**：`Write=Deferred` 建 `WriteBackBuffer`（块号→整块）；写只拼块立即返回；读先查缓冲；部分写读旧块打补丁。脏上限 `min(物理内存/8,2 GiB)`（下限 max(64 块,64 MiB)），超限同步刷一批背压。后台每 `DeferredWindowMs`（默认 2000 ms）按 LBA 合并 ≤4 MiB 落盘；FLUSH/FUA 同步；落盘后刷新缓存副本，失败作废；盘尾只写 Size 内字节。
  **W8.1 增量**：后台落盘的**源写已移出 `_ioLock`**（锁内取批 → 锁外写源盘 → 锁内提交）。之前整批 4 MiB 都在锁里写（机械盘 ~30 ms），期间所有读连查缓存都进不来：真机实测 4K 随机 QD32 掉到 91 IOPS、排队 10–38 ms。提交时用 `WriteBackBuffer.TryRemove(block, expected)` 判定"这块还是不是我写下去的那一份"，被新写替换过的不刷新缓存。`StopCore` 在 Close 后、判空闲/账本前 `DrainWrites`，失败保留重试，绝不带脏块退出。WCE 只在 Deferred 上报 1。双写守卫冻结后 `Flush` 拒绝写源、`Drain` 放弃脏块并落脏账本。
- **W6-3 写回日志**：极速+有 L2 卷+用户勾选；`<L2目录>\wb.journal`，32 B 头 + 记录头(24 B)+整块数据+CRC32；写前 `Flush(true)` 成功才确认；启动 target 前重放，作废对应 L1/L2，强制脏账本；半条/CRC 不符截掉；源盘落盘后截回文件头；写日志失败停止接收新写。**W8.3 组提交（2026-12-16 已落地）**：见下方增量。
  **W8.2-1（fail-closed，已落地 2026-12-15）**：L2/缓存"清空"永不删除或修改 `wb.journal`（只删 cache.dat/index.bin 与 W9 的 index.log/index.log.tmp）；
  日志定位/判定/重放移出 `CachedPhysicalDisk` 构造器，作为启动链显式步骤（`JournalLocator`/`JournalStartup`：
  脱机独占打开后、初始化 L1/L2 前），候选卷 = L2Disks + AppState 快照（`L2DiskSnapshot.CacheVolume`），不再依赖本次模式/是否启用 L2；
  日志头升级 v2（64 B：身份散列+块大小/容量/扇区大小+会话标识），v1 仅兼容读取并按不可证明处理；
  **非空日志默认一律走 T6 强警告三选**（重放 / 忽略这些写需二次确认 / 先终止），静默重放首版不做；启动前无明确指令引擎拒绝启动；
  删除权只在 T6 二次确认，重放成功才自截断（v1 升级 v2）；重放失败保留日志并报告失败块号区间（再试幂等）；
  重联入口（Form1 / ReonlinePage / `TryReonlineDisk`）对非空日志默认拒绝 + 强警告 + 二次确认逃生口；重放/忽略后强制脏账本并暴露 `JournalReplayedBlocks`。
  **W8.2-2（A-5/C-2，已落地 2026-12-15）**：`Append` 失败只截回本次记录起点并 Flush(true)，保留此前已确认记录；截断失败关闭流、保留文件、置故障态拒新写；`Reset` 返回 bool + 失败原因，失败置故障态保留旧日志；`CachedPhysicalDisk` 日志超软上限且缓冲空时强制 Reset 并检查返回值；测试钩子 `WriteBackJournal.StreamFaultHook` / `SoftLimitOverrideBytes` 仅内部测试用。
  **W8.2-5（A-2a，已落地 2026-12-15）**：源写只保留 `WriteBatchToSource`（锁内同步刷 `WriteBatchLocked`/`FlushBatchLocked` 已删除）；写流程为锁外等待/预留日志容量 → 准备整块 → `_journalLock` 内 `Append+Flush(true)`（fsync 不持 `_ioLock`）→ 入缓冲表；日志 80% 高水位唤醒搬运工、100% 有界背压（默认 30 s，覆盖仅测试用），超时 IOException + 健康降级（拒绝新写、`OnWriteBackDegraded` 告警、已确认写保留可 drain）；有日志 FLUSH/FUA 直接成功，无日志等搬运工排空，`FlushRange` 转发 `Flush`；读栅栏只由 WRITE 命令推进。
  **W8.2-6（A-4/A-2b，已落地 2026-12-15）**：`DrainWrites` 返回 `DrainResult`（超时默认 60 s 可配置，`DrainTimeoutMs`；连续失败 3 次/超时返回 Incomplete，可再次调用继续等待）；双写冻结放弃剩余脏块（GuardFrozen、不写源盘）；停止时可交互选择继续等待/强制停止（放弃并落脏账本）/取消停止（不放弃数据继续等待）；停止结果经 `EngineResult.Drain` 带出，主界面 T1/T2 告知 + `state.json` 审计 `LastDropped*`；`ScsiParallelTarget` 改为读 N/写 1（严格 FIFO）/其余 1，FLUSH 不进队列并等待写栅栏，写按 [firstLba,lastLba] 登记 writeSeq，读只依赖重叠在途最大写序号并退回队尾短等（依赖只算一次）。
  **W8.2-7（B-3/B-4，已落地 2026-12-15）**：`ScsiParallelTarget` worker 循环与 `ExecuteOne` 异常边界（置 `WorkersFaulted`、错误完成当前/待执行命令、唤醒 FLUSH/读等待者）；`Stop()` 停队列、失败在途、Join worker 并等待 FLUSH 任务；`SCSITarget` 补 `Stop()`/`WorkerAlive` 与异常隔离，`TargetService.StopCore` 依次停并行外壳、内层 `VirtualSCSITarget` worker 后再关 LUN 后端；`IscsiInitiator.CleanupStale` 覆盖多盘 `-N` IQN 后缀与端口偏移、按会话去重登出；登录前检测同身份残留克隆盘（再清理/等待，仍残留则拒绝启动），克隆盘检查通过前复核源盘仍脱机。
  **W8.2-8/9/10（2026-12-15）**：B-9 `ParallelTarget` 默认 true（旧配置缺字段按 true，显式 false 保留；CacheStats/Inspector 显示生效路径）；B-5/B-6 删除 `third_party/ISCSI` 存档副本、`Licenses\**` 随构建/发布复制、THIRD-PARTY-NOTICES 11 个修改文件清单；B-2 无 L2/无断电保护极速红字状态 + 启动前红字强确认（保留模式不禁止）；C-1 预热退化优先 freq≥1 且上限 min(1M, L1 槽数/4)；C-3 日志单条记录上限 8 MiB；C-4 ConfigSchemaVersion=3 且 v2 保留迁移并一次性提示 L1 默认 25%；C-5 索引装载按容器头槽数再夹一次；C-7 删除 AppState 三个旧远程死字段并清理远程形态注释；README/README_en/帮助文档中英同步。
  **W8.3 组提交（2026-12-16）**：`WriteBackJournal.AppendGroup` 多条记录一次 `Flush(true)`，组失败只截回组起点、保留已确认组，截断失败置故障态拒新写；`CachedPhysicalDisk` 增加 `BeginWriteGroup` / `StageWriteInGroup` / `CommitWriteGroup` / `AbortWriteGroup`，同组同块按顺序 overlay 合并，组 fsync 成功后才入 RAM 写回缓冲并确认，水位/背压/唯一源写/范围栅栏不变；`ScsiParallelTarget` 写 worker 收集已排队连续 WRITE（同 LUN、≤64 条/2 MiB，FUA 后停收），**无定时窗**、队空立即提交；仅一条写回退原单条路径；FLUSH 仍由既有 fence 等待；`TargetService` 的 `[W8.1 perf]` 输出写组计数。真机 4K 随机写（8 sectors=4 KiB 块、512 MiB L2、64 MiB 文件、diskspd `-b4K -w100 -r -Su -L -W2 -t1 -d10`，三遍中位）：极速·保护组提交 QD1 829.23 IOPS / 3.24 MB/s / 1.206 ms、QD32 9,671.13 IOPS / 37.78 MB/s / 3.058 ms；逐条 fsync 基线 QD1 837.53 / 3.27 / 1.194、QD32 998.53 / 3.90 / 32.053；安全写穿 QD1 489.71 / 1.91 / 2.042、QD32 438.67 / 1.71 / 72.866。QD32 相对逐条 9.7×、相对写穿 22.0×；QD1 与单条路径 -1%（不劣化），相对写穿 1.7×（不宣称 QD1 达 3×）。真机进程强杀 + 日志重放 20 轮数据校验通过（克隆盘先按停止门同款摘除，非物理断电）；记录见 `docs/W8.3_组提交_实现与真机验收_20261216.md`。
  **性能口径（2026-12-07 修复）**：日志文件**绝不能用 `FileOptions.WriteThrough` 打开**——它按单次 `Write` 生效，逐块写 = 每 4 KiB 一次同步设备写，1 MiB 记录要 250 ms（4 MB/s 封顶，真机 CDM SEQ 写 3.3 MB/s 的根因）。现为“多次 Write + 一条记录一次 `Flush(true)`”，确认仍在 fsync 之后，耐久性不变；实测 1 MiB 记录 5.5 ms（190 MB/s）。见 `docs/W6-3_写回日志性能修复_记录.md`。

### 2.5 远程形态（**已下线**，2026-12-08）

- 原「远程加速」已整体移除（提交 `31013e2`、`4d7d1ba`）：删除 `RemotePeer`/`RemoteProtocol`/`RemoteForm`、
  远程菜单与 `0.0.0.0:10808` 监听、设置页「远程」分组、`DiskConfig.RemoteListenPort`/`RemotePeerAddress`
  与 31 个本地化键；`Session.IsRemote` 特例一并消失，**主线只剩本地盘一种形态**。
- 源码归档在仓库外 `D:\机械增压\归档\远程功能_20261208\`；下线理由与范围见 `归档\docs_20261209\远程功能下线_施工计划_20261209.md`（已移出仓库）。
- **将来若要做远程缓存，用标准 iSCSI initiator 作块源（对接任意 target），不要自建私有协议。**

### 2.6 诊断与日志

- `LogService`（`debug-security.log`，8 MB 滚动）只落盘，无进程内展示通道。高频成功痕迹默认不落盘（`TracePrefixes`），失败/异常/探针始终落盘；`config.json` 的 `TraceFileLogging` 打开完整逐笔。

### 2.7 双模式

- 每盘 `DiskModes`：`DiskIdentity + Mode(safe/speed) + JournalEnabled + DeferredWindowMs`；无条目=安全。
- 解析：`Form1.BuildSessionConfig` 按身份生成 `RuntimePolicy`，`TargetService` 传给 Cache/L2/Disk；无 policy 回落安全。
- 读侧已生效：L1 水位、L2 保守线/ghost、顺序流采样、极速 read-around（只填 L1）。
- **三档模式（2026-12-09，需求 7）**：界面上是**三选一**——安全 / 极速 / 极速·断电保护（`ModeTier`，见 `DiskModeConfig.ResolveTier/ApplyTier`）；
  内部仍是「Mode + JournalEnabled」两个字段，旧配置自动映射（safe→安全，speed+journal→极速·保护，speed→极速）。
  「极速·断电保护」要求该盘启用 L2（`DiskModeConfig.RequiresL2`），没有 L2 时下拉会退回「极速」并在状态列说明原因（不静默改值）。
- 模式 UI：左导航「模式选择」页（内嵌模式管理窗体，860×580，三档下拉）；只写极速条目，未接旧条目保留；运行中置灰，下次启动生效。状态栏“安全 N · 极速 M · 保护 K”；检查器列模式/读写策略/日志。
- **未做**：运行中切换立即重启会话；设置页 L1/L2 调参只读化（极速由 policy 覆盖）。阈值：安全取 config；极速固定；`DeferredWindowMs` 夹 [500,10000]；`JournalEnabled` 只在极速+本次 L2+勾选时有效。`SchemaVersion` 不升（加法字段）。
- 设计见 `docs/双模式设计_安全与极速.md`。

### 2.8 并行 target（W8.1，进行中）

- **开关**：`config.json` 的隐藏项 `ParallelTarget`（W8.2-8 起默认 true，界面不提供，会话启动时读一次）。false ⇒ 命令队列由库的 `SCSITarget` 管，与 W7 及以前逐行一致；true ⇒ 走 `ScsiParallelTarget`。Inspector 详细页显示当前生效路径。
- **P0（已落地）**：外壳与库的队列**同构**（单 worker、严格 FIFO），读写行为不变，只多记"排队等了多久 / 执行花了多久"；停止时在 `debug-security.log` 落一行 `[W8.1 perf]`（含回源次数/字节/均耗时）。用 `w81_bench.ps1` 做 QD 扫描、与 diskspd 端到端时延对照，回答"154 µs 里有多少是我们的层"。
- **已知的坑**：`ISCSITarget.WriteCacheEnabled` 的 setter 只认内部的 `VirtualSCSITarget`（`as` 转换失败即静默空操作）。包了外壳以后必须**直接设内层**，否则极速模式做 RAM 写回却告诉 Windows `WCE=0`，FLUSH 不再被当回事（丢数据级别）。有回归测试。
- **P1a（已落地）**：读路径拆成**相 1 查询（持 `_ioLock`）/ 相 2 回源（不持锁）/ 相 3 回填（持锁 + 写代次比对）**；`ScsiParallelTarget` 按命令类型分流——READ 走 K 个读 worker（`ParallelWorkers`，默认 4），**其余一切（写 / SYNCHRONIZE CACHE / INQUIRY）仍走单线程 FIFO**，写序与 FLUSH 屏障不变；W8.3 起写 worker 会把已排队的连续 WRITE 合并成组一次 fsync（队列空或单条立即走原路径，见 §2.4）。
  - **read-after-write**：读入队时记下"此前已入队几条非读命令"，执行前等它们全部完成（`WaitForWritesBefore`），否则读会越过前一条写拿到旧值。
  - **写等读**：写在动源盘前等重叠的在途读注销（`InFlightIoTable`）；**注销路径绝不取 `_ioLock`**（否则死锁）。超时 30 s ⇒ 该写按 IOException 失败。
  - **写代次**：每次源盘写完成后递增；读回填前比对，不一致就放弃回填（宁可少一次命中，不留陈旧副本）。跨 LBA 的并发写也会让别的读放弃回填——刻意保守。
  - **队列**：用自己的 `CommandQueue`，**每条命令 `Pulse` 一次**。库里的 `BlockingQueue` 只在"空→非空"Pulse 一次，一次压进 4 条只唤醒 1 个 worker（回归测试逮到过：4×120 ms 的读跑了 514 ms）；而用 `PulseAll` 又是惊群——真机实测排队 106 µs vs 执行 23 µs，改成单次 Pulse 后排队降到 13 µs、执行降到 12.9 µs（+25% 吞吐）。
- **P1b-1 快路（已落地）**：纯 L1 命中**一次 `_ioLock` 都不取**（`TryServeFromL1`：`TryPeekL1` 内部只有 `_wheelLock`，拷贝期间槽位不会被淘汰）。前提是**写回缓冲为空**——极速模式下写回只进缓冲、不更新 L1，缓冲非空时 L1 可能是旧值，必须退回三相慢路。`WriteBackBuffer.Count` 是 `Interlocked` 维护的，无锁读安全。真机：99.95% 的读命中，这条路径是 QD 吞吐的主路。
- **P1b-2（未做）**：源盘 `FILE_FLAG_OVERLAPPED` + N 条通道，把 `IBlockSource.MaxConcurrentIo` 提到 8。**当前它恒为 1**。真机数据说明它优先级低：整场 982 万条命令只回源 4 563 次（0.05%），源盘 QD 不是瓶颈。
- **P2（试过，已回退）**：把纯 L1 命中的小读直接放在接收线程上执行并回调，省掉"入队 + 唤醒 worker"两跳。
  **实测是负优化，已 `git revert`（ebdf8ce）**：4K 随机 QD1 从 **10,046 IOPS 掉到 235 IOPS**、QD32 从 30.9k 掉到 11.4k；日志里没有任何"内联执行失败"，说明这条路确实在执行，慢在别处。
  最可能的原因：内联回调发生在 `QueueCommand` **返回之前**，而收包侧是在 `QueueCommand` **之后**才把这条命令记成"运行中"的（`RunningSCSICommands` 等账目），两边时序对不上，响应被扣到下一个 PDU 才放行——表现就是每条命令多等一个往返。
  **要做这条，必须先让回包侧在 `QueueCommand` 之前完成记账**（改 fork 的 `ProcessPDU` 顺序），而不是在外壳里抢跑。
- **fork 增量（W8.1）**：实测每命令约 35 µs 里有 23 µs 落在我们代码之外（4K vs 64K 对照：固定成本 a≈35 µs、带宽 b≈2.1 ns/B）。为此在 fork 里加了两处**只加不删**的增量：
  1. `ISCSIServer.MinimumLogSeverity` / `VirtualSCSITarget.MinimumLogSeverity`：**先判级别再 `String.Format`**（上游是先格式化后丢弃，每条 PDU 2–3 次、每次 1–3 µs）；
  2. `ISCSIServer.ReceivedPduCount/AverageReceiveMicroseconds` 与 `SentPduCount/AverageSendMicroseconds`：接收解析与「组包+Send」的计时，随 `[W8.1 perf]` 行输出。
  3. **发送攒批（按字节封顶）**：`ProcessSendQueue` 从队列里攒响应、用 `Socket.Send(IList<ArraySegment<byte>>)` 一次发出；队列空就立即发（QD1 延迟不受影响）。**上限是 16 条 或 64 KiB，谁先到就发**——真机 A/B：一次发 1 MiB 会拖慢大块传输（1 MiB 顺序 QD1 从 331 掉到 119 MB/s），而 4K 响应攒满 16 条恰好就是 64 KiB。收发缓冲各 1 MiB。当前：**1 MiB 顺序 QD1 327 MB/s、4K 随机 QD32 30.9k IOPS、4K 随机 QD1 10.0k IOPS**。
  上游版权头未改；改动处统一带 `// FlyDisk 增量` 注释。
- **接收线程的分段实测（2026-12-08）**：`接收 21.3 µs（解析 0.8 / 校验 1.1 / 分发 1.4 / 入队 19.6）`。
  **结论：瓶颈不是 PDU 解析，而是我们自己 `QueueCommand` 里的入队**——旧实现 `lock` + `Monitor.Pulse`，4 个读 worker 同时抢，形成锁车队。
  已改成 `ConcurrentQueue`（无锁入队）+ `SemaphoreSlim`（每次入队放一个名额，语义与"每条命令 pulse 一次"一致，不惊群也不丢唤醒）。
  教训：改之前先分段量，别照直觉去优化 `DequeuePDU` 的分配——那一段只占 0.8 µs。
- **改无锁队列后的实测（2026-12-08）**：`接收 3.2 µs（解析 0.6 / 校验 1.0 / 分发 1.1 / 入队 1.8）`，**入队 19.6 → 1.8 µs（-91%），接收整段 21.3 → 3.2 µs（-85%）**；
  端到端随之抬升：**4K 随机 QD32 27→55k IOPS、QD64 35–52k→61k IOPS（238 MB/s）**。
- **发送路径分段实测（2026-12-08）**：`发送 18.7 µs（取响应 49.2 / 空判 0.1 / 组包 3.4 / 送 18.7）`。
  **结论：发送线程不是我们在算，是在等**——取响应 49.2 µs 是队列空时的等待（一半时间闲着），组包只占 3.4 µs；
  剩下 18.7 µs 的 `Socket.Send` 含**接收端反压**。佐证：同一通路 64K 大块能跑 366 MB/s，4K 只有 254 MB/s ——
  若是我方代码慢，两者应同速；真实瓶颈是"每秒能完成多少条 IO"（65k IOPS ≈ 15.3 µs/条），
  已进入 Windows iSCSI 发起端的每 IO 成本量级。
- **当前结论**：单会话通路已接近平台天花板（4K 65k IOPS / 254 MB/s，64K 366 MB/s，1 MiB 顺序 QD1 513 MB/s）。
  再往上只剩**多会话/多连接**这类结构性改动。QD1 仍是纯延迟问题（端到端 ~95–100 µs，我们进程内只占 ~26 µs）。
- 计划与决策见 `docs/数据安全收口_施工清单_20261214.md` §3.4（A-2：单写盘路径 + 两个水位 + 三层命令 + 范围化栅栏）；
  W8.1 原施工计划已归档到 `归档/docs_20261214/W8.1_并行target_POC_施工计划_20261214.md`（结论已在本节）。**改这些之前先读它**。

### 2.9 独立救援工具（FlyDisk.Rescue，2026-12-17）

- 定位：主程序起不来/崩溃后，用**不依赖主程序 UI 与引擎程序集**的独立 `FlyDisk.Rescue.exe` 查看状态、清理本程序 iSCSI 残留、联机被脱机的目标盘；可与 `FlyDisk.exe` 放在同一目录。
- 安全边界：FlyDisk.exe 运行中拒绝任何修改操作；只清理 `.TargetIqn` 对应的会话（含 `-2`、`-3` 后缀）和 `.ListenAddress`:`ListenPort` + 0..15 门户；联机只调用 `IOCTL_DISK_SET_DISK_ATTRIBUTES` 的 ONLINE 位且 `persist=true`，绝不做脱机/独占打开；不修改 `wb.journal` / `cache.dat` / `index.bin` / `config.json` / `state.json`。
- 诊断与修复：`--status` 只读探测磁盘/卷脏标志/BitLocker/历史目标盘/活动会话/journal/日志；`--check` 运行 `fsutil dirty query` + `chkdsk /scan`；`--repair` 运行 `/f`（`--deep` 为 `/r`），必须显式确认且拒绝系统盘。发现大于 64 B 的 `wb.journal` 时强警告但不处理，建议先启动 FlyDisk 走日志流程。
- 构建/自检见 §4.2；发布打包尚未并入双 zip（主程序当前自包含单文件，救援 exe 需单独 publish 或改共享运行时目录布局）。

---

## 三、目录结构（实际）

```text
D:\机械增压\FlyDisk\
├── AGENTS.md / TODO.md / README.md / THIRD-PARTY-NOTICES.md / LICENSE
├── 原理演示.html / 原理演示_写入.html
├── repro_bigread.py / smoke_stress.py / smoke_dual.py / smart_probe.cs / volume_lock_probe.py / w81_bench.ps1
├── smoke_startup.ps1        # 仓库内启动冒烟（管理员；真实 exe 启动/窗口/crash.log 检查）
├── flydisk_survey.json
├── docs/
│   ├── README.md                        # 文档索引（当前有效 / 已归档）
│   ├── 双模式设计_安全与极速.md
│   ├── 数据安全收口_施工清单_20261214.md     # W8.2：审查复核 + 施工清单（当前入口）
│   ├── 分支审查_flydisk-next_问题清单_20261213.md  # 审查原始证据（21 条）
│   ├── 多会话iSCSI_POC_施工计划.md
│   ├── W8.0_停止安全门_真机验收记录.md
│   ├── W6-3_写回日志性能修复_记录.md
│   ├── iSCSI克隆盘被判冗余路径_排障记录.md
│   ├── 教程_5分钟上手.md
│   ├── 发布说明_v0.9.0-beta.md
│   ├── 发布说明_v0.2.0-beta.md
│   ├── README_en.md
│   ├── res/
│   ├── 基准数据索引.md                  # W8.1 各轮基准对应哪个结论（原始输出在下方，已被 .gitignore 忽略）
│   ├── 测试报告/W8.1/                    # 基准原始输出（本机数据，不进 git）
│   └── 未启用-开机自动化/
├── FlyDisk.ISCSI/          # W6-1 fork：ISCSI/ + Utilities/，LGPL-3.0
├── FlyDisk.Rescue/        # 独立救援工具（控制台；不引用主程序 UI/引擎）
├── FlyDisk/                # 主程序 + 引擎
│   ├── FlyDisk.slnx / FlyDisk.csproj / app.manifest
│   ├── Form1.cs / Settings.cs / Inspector.cs / PickerForm.cs / L2Manage.cs / ModeManage.cs
│   ├── L2Verify.cs / HelpDocument.cs / 帮助文档.html / UpdateService.cs / Program.cs
│   ├── MessageForm.cs / SplashForm.cs / UiAnimationClock.cs / NavItemsPanel.cs / PickerList.cs / SimpleList.cs / UiCard.cs / RoundedCheckbox.cs / SplitterBar.cs / UIThemeHelper.cs  # AntdUI 弹窗/遮罩/列表/主题
│   ├── TriviaRotation.cs / AutostartService.cs     # 小知识轮换 / 任务计划自启
│   ├── Pages/     # 左导航里的页面（ReonlinePage / AboutPage）
│   ├── Tools/     # 快捷工具窗口（SmartInfoForm / ReportForm / BenchForm）
│   ├── Engine/ Models/ Theming/ Localization/ Licenses/ icons/
│   └── bin/ obj/ .vs/      # 生成产物，禁止手改
└── third_party/            # 上游参考/许可证，不参与编译
```

- 历史文档已移到仓库外 `D:\机械增压\归档\`（规划、评审、已完成的施工计划、中间基准轮次）；本仓库只保留当前代码与"现在还有用"的 `docs/`。索引见 `docs/README.md`。
- 路线/下一步看根目录 `..\FlyDisk_下一步工作清单与方案.md`；`TODO.md` 只保留功能/缺陷明细。

---

## 四、规则

### 4.1 代码与文档

- 显式 `using`、中文注释/UI、`#region`；Win32 P/Invoke 集中在文件尾 `#region Win32 API`；每个源文件顶部版权/授权。
- 命名空间按层：`FlyDisk` / `FlyDisk.Engine` / `FlyDisk.Models` / `FlyDisk.Theming` / `FlyDisk.Localization`；不要引入阶段一命名空间。
- 用户可见文本走 `Locale.T(key)`，中英 JSON 同步；盘名走 `DiskText`，容量 1024 进制、吞吐 10 进制。
- `帮助文档.html` 单文件双语，中英文同步；嵌 exe 并每次启动覆盖到 `%ProgramData%\FlyDisk\`。
- 改代码同步更新本文件；路线决策写根目录路线文件，功能明细写 `TODO.md`。
- 不修改 `bin/obj/.vs/__pycache__` 等生成目录；不修改第三方 fork 的上游版权头。

### 4.2 构建与测试

- 关闭正在运行的 FlyDisk（否则 DLL 被锁）后再编译。
- 构建：
  `dotnet build "D:\机械增压\FlyDisk\FlyDisk\FlyDisk.csproj" -c Debug -o "D:\机械增压\_build\UI" --nologo`
- 测试：
  `dotnet build "D:\机械增压\_测试\UI\UI.Tests.csproj" -c Debug -o "D:\机械增压\_build\UITests" --nologo`
  然后运行 `D:\机械增压\_build\UITests\FlyDisk.UI.Tests.exe`；当前为 **707/707**（2026-12-17 W9 紧凑分帧日志/写放大方案 A + L1 方案 A 落地后；含 W8.3 36 项、A-1/A-5/L2 可信/A-2a/A-4/A-2b/B-3/B-4/B-9/B-2/C 组/B-1/C-6、W9 与 L1 测试），以最新 RESULT 为准；
  唯一失败项「缓冲排空后快路恢复」在系统内存 > 95% 时必现（L1 被水位保护关闭），空闲时复跑即过。
  界面截图：`FlyDisk.UI.Tests.exe --shots` 会把主窗口各页与三个工具窗截图写到 `_build\UITests\shots\`。
- 基准：`w81_bench.ps1 -Drive <盘符> -SizeMB 64 -Tag hit-on`（diskspd QD 扫描，结果落 `docs/测试报告/W8.1`）。
- 启动冒烟（管理员 PowerShell；只启动程序并等待窗口，不会点“启动加速”或动任何盘）：
  `D:\机械增压\FlyDisk\smoke_startup.ps1`；非管理员可先 `-DryRun` 验证 exe 路径。
- 救援工具构建 / 自检（`--self-test` 非管理员可跑；真实磁盘操作需管理员运行 exe）：
  `dotnet build "D:\机械增压\FlyDisk\FlyDisk.Rescue\FlyDisk.Rescue.csproj" -c Debug -o "D:\机械增压\_build\Rescue" --nologo`
  `dotnet "D:\机械增压\_build\Rescue\FlyDisk.Rescue.dll" --self-test`
- **测量口径（2026-12-08 踩过坑）**：`-WarmSeconds` **绝不能设 0**。QD1 下 10 秒只读约 9 MB，16 MiB 工作集热不起来，测到的是冷读盘（4K 4.3 ms/次 ≈ 231 IOPS），曾被误判成"代码回归"并回退了一次改动。基线一律 `-WarmSeconds 3`（diskspd 64K 顺序 `-Sh`），同一文件 `-ReuseFile`，三遍取中位。
- 改核心路径（L1/L2/写回/停止/克隆盘）必须补测试并跑全量；不要只跑单个场景。

### 4.3 Git / 两个仓库 / PR

**三个 remote，不要混：**

| remote | URL | 用途 |
|---|---|---|
| `origin` | `https://github.com/XuanJade/FlyDisk-next.git` | 主开发仓库；**PR 以它为准** |
| `hdd` | `https://github.com/XuanJade/HDD-Supercharger.git` | 完整镜像/发布仓库；代码必须与 origin 同一提交 |
| `upstream` | `https://github.com/youke1686/FlyDisk.git` | 原作者仓库；**只 fetch，不 push** |

- 工作分支固定 `feature/dual-mode`；`main` 是发布/基线。不要在 `main` 上直接开发。
- **提交前**：`git remote -v` 确认三个 remote；`git status` 确认没有别人的未提交改动；`git fetch origin hdd`。
- 一个逻辑改动一个提交；提交信息中文，写清“做了什么 / 影响面 / 测试结果”。不要把代码、文档、无关修复混在一个提交。
- **推送**：
  ```text
  git push origin feature/dual-mode
  git push hdd feature/dual-mode
  ```
  两个仓库必须指向同一提交；不要只推一个。
- **开 PR**（没有 `gh` CLI，用浏览器）：
  - 主 PR：`https://github.com/XuanJade/FlyDisk-next/compare/main...feature/dual-mode?expand=1`
  - 镜像 PR：`https://github.com/XuanJade/HDD-Supercharger/compare/main...feature/dual-mode?expand=1`
  - base=`main`，head=`feature/dual-mode`；标题中文；正文至少写 **改了什么 / 为什么 / 影响面与风险 / 测试命令与结果**。
  - 只有 origin 的 PR 合并后，才把 `main` 快进到同一提交，再同步 `hdd` 的 `main`；不要长期让两个 main 分叉。
- **禁止**：`git push upstream`、对 `main` 强推、把未测试的 W8.1 hazard 改动直接合 main。
- **当前状态**：`feature/dual-mode` 可能领先远端；新窗口先 `git log --oneline origin/feature/dual-mode..HEAD` 看未推送提交，再决定 push/PR。
  - **2026-12-10 例外**：本次界面重构（7 项需求）按用户要求**只推 `hdd`（HDD-Supercharger），不推 `origin`**；
    两个 remote 会暂时分叉，下次同步前先确认用户意图。
  - **2026-12-14**：本地新增若干提交（文档整理、`3eae988` AntdUI 并线、文档同步），**尚未推送**；
    推送时按本节规则同时推 `origin` 与 `hdd`（除非用户另有指示）。
  - **2026-12-16**：按用户要求把 **0.9.0-beta** 发布到 `hdd`（`main` + `feature/dual-mode` + tag `v0.9.0-beta`），**未推 `origin`**；下次同步 `origin` 前先确认用户意图。

### 4.4 单位

- 容量 1024 进制标 MiB/GiB/TiB；吞吐 10 进制标 MB/s。检查器读速是 UI 按秒差分（`ReadSectorsTotal` 增量、回源块×4 KiB），窗口 1 秒。

---

## 五、环境与依赖

| 项 | 说明 |
|---|---|
| 目标框架 | .NET 10.0（`net10.0-windows`） |
| 语言 | nullable、隐式 using；`AllowUnsafeBlocks` 必需（CacheService 指针 + PhysicalDiskHandle 原始扇区） |
| 外部依赖 | `FlyDisk.ISCSI`（仓库内 fork，源自 NuGet ISCSI 1.5.6）+ `DiskAccessLibrary.Win32` 1.6.3，LGPL-3.0；`System.ServiceProcess.ServiceController` 10.0.12；`AntdUI` 2.4.22（Apache-2.0，WinForms 控件与主题） |
| 管理员 | `app.manifest` requireAdministrator |
| 数据目录 | `%ProgramData%\FlyDisk\`：`config.json`（可手改；`ConfigSchemaVersion=4`）、`state.json`（不要手改）、`debug-security.log`、`crash.log`、帮助文档；L2 在 `<卷根>\FlyDisk.Cache\<身份散列>\`（`cache.dat`/`index.bin` v5 检查点/`index.log`/可选 `wb.journal`）。JSON 有 `SchemaVersion`，不符改名 `.old` 出厂重置（v2/v3 由 `TryMigrate` 保留迁移到 v4）；v4 账本只读兼容并迁移到 v5，v5 不支持降级 |
| 解决方案 | `FlyDisk/FlyDisk.slnx`（主程序 + FlyDisk.ISCSI） |
