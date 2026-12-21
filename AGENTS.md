# AGENTS.md

本文件供 AI 编码代理（Agent）阅读，用于快速了解本仓库（FlyDisk）的结构、技术背景与工作规则。
在执行任何任务前，请先完整阅读本文件并严格遵守其中的规则。

> **最高优先工作规则（先计划、后动手）**：任何修改都必须**先给出书面修改计划，等待用户明确确认后再动手**。
> **不得边想边改**，**不得未经确认就改动任何文件**。计划至少写清五点：**改哪些功能、每处怎么改、为什么、影响面 / 风险、需要用户敲定的具体细节**。其中需要用户敲定的具体细节部分不要使用提问工具，而是直接向用户详细说明情况，提问工具能显示的信息不多，不足以满足用户的需求。需要用户敲定的具体细节只有在确实需要的时候才有，不是必须的。
> **用户未确认 = 一律不动手**；计划被修改后要重新确认，不能拿"上次那份计划"当授权。
> 这条规则**优先于本文件其余所有内容**，也优先于任何"顺手改一下"的便利考虑。

***

## 一、项目概述

**FlyDisk** 是一款面向 **机械硬盘（HDD）** 的块级缓存加速器：用内存（L1）+ 另一块盘（L2，推荐 SSD）两级缓存，
加速目标机械盘上的热数据；对上层交出的仍是一块**普通本地固定盘**。

- **形态**：单进程 WinForms 程序（`FlyDisk.exe`，`requireAdministrator`），界面与引擎同程序集。
- **接管方式**：点「启动加速」后，程序把目标盘 **整盘脱机 + 独占打开**，再用**自研 iSCSI target**（协议层用现成库）
  把这块盘重新暴露给 Windows（只监听 `127.0.0.1`）。Windows 照常挂上盘上原有的 NTFS 卷、盘符回来，此后读写都先过缓存层。
- **为什么不用 WinFsp**：阶段一的 WinFsp 文件系统形态撞上驱动层硬边界（原神启动器判定"这不是正常本地卷"而灰掉按钮）。
  换成 iSCSI 块设备后，对外是 `disk.sys` 枚举出的**真实系统级磁盘**，问题消失。阶段一的代码与第三方资料已整体归档到 `废/`
  （**只读存档，不要在其中继续开发**）。
- **只做读缓存**：写路径是**写透传**（+ 写命中刷新 W1 + 块级失效），不做 WriteBack。
- **使用了 L2 的盘在停止加速后保持脱机是设计，不是 bug**（盘归本程序管，跨重启的 L2 缓存才敢采信）；要还盘给系统走菜单「重新联机硬盘」。**未使用 L2 的盘**在用户主动停止成功后由界面层**自动尝试联机一次**（失败只落主界面日志，可再用菜单重试）；启动失败清理 / 克隆盘重试 / 关机路径不联机。
- 项目处于 **Beta** 阶段，当前版本 **0.2.0-beta**，以 **GPL-3.0-or-later** 发布。

### 单进程内的分层（命名空间）

| 层 | 命名空间 | 主要内容 |
| --- | --- | --- |
| 界面层 | `FlyDisk` | `Form1`（启停 + 状态栏 + 菜单 + 日志 + **L2 启动前预检**）、`Settings`（基础/高级两栏）、`Inspector`（多盘可选盘）、`RemoteForm`、`PickerForm`（通用选择框；「启动加速」的多选模式带复选框）、`L2Manage`（每盘 L2 配置表）、`L2Verify` 的 UI 部分、`HelpDocument`、`UpdateService`、`Program` |
| 引擎层 | `FlyDisk.Engine` | `TargetService`、`CachedPhysicalDisk`、`PhysicalDiskHandle`、`IBlockSource`、`CacheService`（L1）、`SsdCacheService`（L2）、`RemotePeer` / `RemoteProtocol`、`IscsiInitiator`、`LogService`、`SystemMemory`、`L2Verifier` |
| 模型层 | `FlyDisk.Models` | `DiskConfig`、`CacheStats`、`ConfigService`、`ServiceConstants` |
| 主题层 | `FlyDisk.Theming` | `ThemeManager` / `ThemePalette` / `ThemedForm` / `ThemedTabControl` / `AppIcon` / `ShortcutIcon`（浅色 / 深色） |
| 本地化 | `FlyDisk.Localization` | `Locale` / `LocalizationManager`（zh-CN / en-US） |

- 主按钮是一条链：「启动加速 → 取消请求 → 停止加速」。启动 = **校验 → 整盘脱机 → 独占打开 → 装缓存 → 起 target →
  `IscsiInitiator` 自动登录**；启动失败时盘默认恢复成打开前的样子，例外只有两种：**克隆盘类失败**——源盘刻意保持脱机
  （整套重试必须从脱机起步才能绕开 Windows 的"冗余路径"判定）；以及**自动挂载会话登不掉**——此时联机会与残留克隆盘
  同时在线（双写风险），故源盘也保持脱机、由用户到「iSCSI 发起程序」手动断开。多盘时"全成或全不成"——本次已起来的
  其它会话会被停掉，那些盘按既定口径**保持脱机**，可用菜单「重新联机硬盘」还回。
- **用户可见的过程信息一律由界面层自己说**（主界面日志框 / 状态栏 / 弹窗）；引擎内部的异常、自检失败、降级处置只落盘诊断日志。

***

## 二、关键设计要点

改动下列代码前，务必先读懂并保持这些约束。
这些约束并不是不能改变的，只是代表项目的现状和设计思路，如果改变，需要同时对以下部分进行相应改变。

### 2.1 目标盘与启停

- **启动校验**：块大小 4 KB / 非系统盘 / 非本程序所在盘 / **非分页文件（pagefile.sys）所在盘** / 非只读 /
  **必须有稳定身份（`型号|序列号`，无序列号直接拒绝）** 为**硬拦**；
  机械盘、可移动介质只**警告**；L2 缓存目录必须与被加速盘**不同盘**（启动即拒绝同盘，纯写放大）。
  分页文件盘判据统一走 `PhysicalDiskHandle.DescribeTargetDiskBlockReason`（整盘脱机会让内核换页失败，直接蓝屏 `0x7A`）。
  身份串统一由 `PhysicalDiskHandle.DescribeIdentity` 产出（**没有**型号/容量回落；远程形态同样"无身份即拒绝"）。
- **占用口径（仅「校验 L2」前检查，界面层）**：未加速盘被普通软件占用时**必须允许直接启动加速**，不得因占用阻止启动（源盘被占用时也能通过脱机后的 `IOCTL_DISK_UPDATE_PROPERTIES` 正常启动，相关软件可继续使用）；占用只在「已加速状态下存在打开句柄 / iSCSI 连接 / 在途命令」时限制停止，这是占用方面唯一的限制。
  「校验 L2」入口仍在 `L2VerifyForm` 之前对选中的单块盘做检查（脱机盘跳过）：查到占用时打开占用查询结果框并分支选择
  「继续校验 / 终止校验」，扫描失败时也给出同样的继续 / 终止选项（因为 `OpenReadOnly` 同样会脱机）；
  启动预检里触发的校验不重复检查。引擎不参与这项判断（拦截一律在 UI）。菜单「占用查询」与停止失败分支的「检查占用」保持原样。
- **独占**：`IOCTL_DISK_SET_DISK_ATTRIBUTES`（`persist=true`）整盘脱机 + `dwShareMode=0` 独占打开。
  **原本联机的源盘脱机成功后必须立即发 `IOCTL_DISK_UPDATE_PROPERTIES` 刷新 partmgr 属性缓存**——否则紧接着登录同签名 iSCSI 克隆盘时，系统可能仍按旧状态把它判成源盘的冗余路径并置为脱机 + 只读（尤其源盘正被占用时更容易触发）。
  脱机 / 查询用的临时探针句柄一律按 `FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE` 打开
  （只要不许别人写就会撞上 `ERROR_SHARING_VIOLATION (32)`）；独占只由 `dwShareMode=0` 的那次打开保证。
- **首次启动确认**：`DiskConfig.WarningAccepted` 为 `false` 时，`Program.Main` 在语言确定后、旧 L2 检查前显示
  `WarningForm`（软件内的「使用前请知悉」副本）；点「同意并继续」才写入 `true` 并进入主界面，
  「不同意，退出」/ 关闭窗口直接退出进程，不触碰任何磁盘状态。写入失败只会在下次启动再问一次。
- **停止顺序（不可颠倒）**：**先确认没有发起程序还连着——有连接就拒绝停止**（判据 = 本机监听端口上还有 ESTABLISHED 的
  TCP 连接）→ 关 LUN 后端前的**空闲预检**（`_disk.IsIdle`，最多 2 秒；不空闲即判失败，此时一个字节都没动）→
  停 target → 关闭 LUN 后端（fence）→ 判空闲（2 秒）→ **提交账本（干净 / 脏）** → 释放（等真正空闲之后）→ 关句柄（**盘保持脱机**）。
  自动挂载会话的登出失败时，正常停止按 **0s / 0.5s / 1s** 重试 3 次；**关机路径仍只试一次**（避免拖慢关机）。
  本地会话的登出失败（`StopFailureKind.InitiatorLogoutFailed`）时，界面层会**自动执行安全停止**（`TargetService.ForceStopSafely`，
  不再弹三分支框）：记录占用诊断 → `VolumeOccupancy.FlushAndDismountVolumesForStop` 尽力刷新并卸载克隆盘卷（`\\?\GLOBALROOT\Device\HarddiskVolumeN`）
  → 再试一次登出 → 无论登出成败都走 `StopCore` 完整收尾（超时落脏账本、盘保持脱机）→ 后台再尝试登出/撤门户；
  只有该自动路径本身失败才回退到手动分支框。
  **2 秒只是"干净 / 脏"的判据，不是等待的终点**：没等到就落一份**脏账本**（索引头写 `~_containerId`，下次启动要求校验），
  然后**内联继续等**，直到真正空闲才执行释放；原"60 秒到点强制释放"已删除（会在命令仍在跑时释放 Slab 与句柄）。
  **永不强放**：释放与关句柄必须完整执行，卡住就无限期等。此期间 `TargetService.IsStopping=true`，
  禁止重入、改设置、校验、重新联机；强制停止开始时主界面日志会提示"可用任务管理器关闭本程序"。
  `StopCore` 整体包在 `try/finally` 中：任何异常路径也会释放缓存、关闭 / 恢复源盘句柄并清 `_cleanupPending`。
  三态差异：普通停止先做空闲预检、成功即干净账本；**强制停止**（`ForceStop`）跳过守卫与预检、超时落脏账本、
  完成后**不自动联机**；关机与强制停止同核心。多盘停止时界面按会话隔离异常，单个会话出错不中断其余盘的停止。
- **脏账本不碰容器**：`CommitLedger(Dirty)` 只写 `index.bin`，不 `FlushFileBuffers`、不 `Dispose` 容器——
  此刻可能仍有命令在写容器，而 `FileStream` 不是线程安全的。半成品条目由下次的逐块校验作废。
- **停止失败 → 三分支**（仅自动安全停止失败 / 远程 / 其他失败类型）：每块失败盘各问一次（`检查占用` / `强制停止` / `确认`，
  最右的"确认"= 什么都不做，关闭与 Esc 同义）。`检查占用` 打开「占用查询」，默认选中该盘（加速中时是它的克隆盘），仍需用户点「开始检查」。
  失败原因按 `EngineResult.FailureKind` 区分：登出失败（附返回码）/ 另有发起程序连接（附条数）/ 在途未结束。
  本地 `InitiatorLogoutFailed` 不走分支框，直接自动安全停止（见上）。
- **占用查询**（菜单栏「占用查询」，与加速状态无关）：选盘（只列**联机**盘，加速中的标 `(加速中)`，
  选盘框信息区底部标注 Handle2 署名）→ 进度（可取消，显示"已检查 N 个进程"）→ 结果（只读文本框，可选中复制）。
  实现 = `Engine/HandleScan/`（并入 Handle2，MIT）+ `Engine/VolumeOccupancy.cs`（盘号 → 卷设备路径前缀），
  判据是句柄原始名 `\Device\HarddiskVolumeN\`，与盘符/挂载点无关；只对 File 类型句柄查名字（同步管道会永久挂起），
  并跳过本进程。
- **弹窗模板**（`Dialogs.cs`）：T1 告知 / T2 失败 / T3 确认 / T4 分支 / T5 崩溃。T4 自绘、无默认按钮、
  最右固定"什么都不做"、关闭与 Esc 同义；除崩溃框外全部挂 owner。正文：结论 → 空行 → 明细 → 空行 → "请…"结尾，
  后果段用 ⚠️ 打头。禁止再直接调用 `MessageBox.Show`（崩溃兜底除外）。
- **未使用 L2 的盘在用户主动停止后自动联机**：`Form1.StopTarget` 在某个会话（本地、非远程）`Stop()` 成功后，
  若该会话 `Config.EnableSsdCache == false`，调用**一次** `TryReonlineDisk` 把盘还给系统（停止路径的重试只留给
  iSCSI 登出）；失败只落主界面日志，用户可用菜单重试。启动失败清理（`StopStartedAsync`）、克隆盘整套重试与
  关机路径**一律不联机**，盘保持脱机。
- **关机 / 重启 / 注销**：`Form1.OnFormClosing` 会走 `TargetService.TryStopForShutdown()`。它与 `Stop()` 的**唯一区别是不做
  "有连接就拒绝停止"的守卫**——关机时 L2 账本必须落盘，即便发起程序登不出去，也照样中止 iSCSI 服务、掐断会话再落账本。
  该路径**绝不外抛**（抛出会被 `ThreadException` 兜住并弹窗、反卡关机），收尾只落 `debug-security.log`。
  摘会话 / 停 target 之前，还会对克隆盘上的各卷尽力做一次 `FlushFileBuffers`（`VolumeOccupancy.FlushVolumesForShutdown`），
  降低"摘盘早于 NTFS 刷卷"丢写的风险；失败只记日志，绝不阻塞关机。
  **卷设备必须用 `\\?\GLOBALROOT` + `\Device\HarddiskVolumeN` 打开**（直接 `\Device\...` 在 Win32 下非法，曾导致刷卷静默失效）。
  运行中点「停止加速」则走正常路径；若登出失败，自动安全停止也会先做同样的刷卷 + 卸载（`FSCTL_LOCK_VOLUME` / `FSCTL_DISMOUNT_VOLUME`）
  再强制收尾。
- **自动挂载**（`Engine/IscsiInitiator.cs`）：`MSiSCSI 服务在跑 → AddIScsiSendTargetPortalW → LoginIScsiTargetW`；
  **只清理本程序的会话/门户，不停止系统 MSiSCSI 服务**。两处硬约束：`IsInformationalSession = false`（为真 PnP 不枚举 LUN）、
  `IsPersistent = false`（为真会写持久登录、与本程序全权管生管死冲突）。
  **登录失败 = 启动失败（不可恢复）**：`TargetService` 抛 `IscsiAutoLoginException`，整批启动终止、盘恢复成打开前的样子，
  消息里引导用户到设置关闭「启用自动 iSCSI 登录」后重试并手动挂载。设置项 `DiskConfig.EnableAutoIscsiLogin`
  （默认开）关闭时 target 照常 listen、不做登录也不做克隆盘检查，由用户到「iSCSI 发起程序」手动连接。
- **多盘同时加速（2026-10-13 落地；路线 A：多实例）**：主界面「启动加速」的选盘框可**多选**，选几块就同时加速几块。
  口径（改动集中在 `Form1`，引擎只改一处必须改的）：
  - **一块盘 = 一个 `TargetService` 实例**（`Form1.Session`）：所有盘（**包括第一块**）都走同一个 `CreateSession`，
    各自持有一份 `DiskConfig.Clone()` 副本（第一块不再直接持有全局 `_config`）——**端口 = 配置端口 + 序号、
    IQN = 配置 IQN + 后缀**（每块盘各用各的端点，互不干扰）。启动前界面校验「监听端口 + 序号」不超过 65535；
    引擎启动校验（本地与远程）强制监听地址为本机回环且端口在 `[1, 65535]`。
  - **每块盘各自一份 L2**：`DiskConfig.L2Disks` 按盘身份（`型号|序列号`）记录该盘的 L2 卷、上限与启用开关，
    容器放在 `<卷根>\FlyDisk.Cache\<设备身份散列>\`；**没有条目或条目 `Enabled=false`** 的盘只跑 L1 + 写透传；
    有条目但 `CacheVolume` 为空 / `MaxBytes <= 0` = **配置不完整**，启动会被拒绝（见 §2.3）。
  - **全成或全不成**：依次启动，任何一块失败即停止后续；已起来的会话**全部停掉**（盘保持脱机、不自动联机），
    失败原因**聚合成一次弹窗**。**不允许"部分成功"**——那等于静默回退，用户会以为整批都加速了。
  - **克隆盘检查是会话级的**：每个会话登录后立刻检查"本次登录新出现的盘"（≥1 块且全部 online、非只读）；
    自己登录的那块盘没出现 ⇒ `engine.start.cloneDiskNotAppeared`；出现但被判脱机/只读 ⇒ `cloneDiskOffline` / `cloneDiskReadOnly`。
  - **整套重试只针对克隆盘类失败**（`IscsiCloneCheckException`）：停止全部已起会话 → 等 1 秒 → **不重跑 L2 预检**
    （用户已拍过板）→ 重跑整批一次；其余失败（含登录失败）一律直接终止。
    克隆盘检查失败时，`TargetService` **先登出本轮自动挂载的会话**（按 0s / 0.5s / 1s 重试 3 次）再走 `StopCore`：
    不登出的话，界面的整套重试会新建引擎实例，而新实例对旧会话一无所知，登录可能被
    `0xEFFF003F`（该目标已有会话）拒绝。启动期 `CleanupStale` 连同 `-2`/`-3` 等派生 IQN 与对应端口范围一起清理，
    并对同一会话去重登出。克隆盘检查**不按身份过滤**新出现的盘（会话级差集即可；按型号过滤会被 iSCSI INQUIRY
    16 字符产品串截断误滤掉真正的克隆盘）；若克隆盘被系统判成冗余路径而脱机/只读，源盘保持脱机时允许对克隆盘清除只读并自动联机一次；
    盘号扫描优先用 `PhysicalDiskControl.GetPhysicalDiskIndexList()` 全量枚举，失败回退 `0..255`。
    **克隆盘盘符兜底**（2026-12-20 23:35）：克隆盘联机后 Windows 一般会自动把原盘符还原到克隆卷；但挂载数据库记录损坏 / 盘符被别的设备占用时，
    会出现"卷在线却没有任何盘符 ⇒ 此电脑里看不到加速盘、iSCSI 也正常监听"。`TargetService.RunWithSource` 在克隆盘检查通过后调用
    `VolumeOccupancy.EnsureCloneVolumeDriveLetter(cloneDisk, preferred)`：先轮询最多 5s 等 Windows 还原；仍无盘符则按偏好
    （`AppState.CloneDriveLetters[identity]` 记忆的盘符 > 源盘当前盘符）优先、其次 F:→Z: 第一个空闲盘符（`DriveInfo` + `QueryDosDeviceW` 判空闲），
    用 `SetVolumeMountPointW("X:\\", "\\?\Volume{...}\")` 挂上该盘容量最大的数据卷；实际盘符存入 `TargetService.CloneDriveLetter`，
    界面 `StartTargetCore` 成功后经 `RememberCloneDriveLetter` 写回 `state.json` 的 `CloneDriveLetters`（下次重启优先用它）。
  - **检查器覆盖所有会话**：简要页顶部有「选择盘」下拉（只有一块盘时隐藏）；详细页依次列出**所有盘**的完整信息，
    整段可复制。读速采样只在定时器节拍（及首次打开）进行，切页签 / 换盘 / 切语言不写采样环；列宽缓存键含 DPI。
    最小化时显示置顶 50×50 悬浮小方块，恢复时自动隐藏。
  - 与远程形态的关系不变：远程仍是**单会话**，且与本地加速互斥（本地有会话在跑时「远程」置灰）。
    远程的 L2 暂沿用旧版单盘字段（`EnableSsdCache` / `SsdCachePath` / `SsdCacheMaxBytes`）作兼容兜底。

### 2.2 L1（内存缓存）

- **非托管内存池**：`Marshal.AllocHGlobal` 直接向系统申请大块内存，绕过 GC；以 **64 MB Slab** 为目标单位、
  槽位大小 = 本次会话的块大小。块与扇区的对应是"`SectorsPerBlock` × `BytesPerSector`"，由 `Models.BlockGeometry`
  统一推导（见 docs/可变缓存块大小与扇区对齐_设计与决策.md）：有 L2 的盘用该盘 L2 条目里的扇区数，
  无 L2 / 停用 / 未设置时用 `ceil(4096 / 扇区)`；块必须落在 `[4 KiB, 1 MiB]` 且整扇区对齐。
  **非 2 幂块**（520 / 528 等）下 Slab 实际字节数 =「装得下的整数个块」（每个 Slab 浪费不足一个块），
  槽偏移公式仍是 `(槽号 + 1) × 块大小`。
- **索引**：一张 `ConcurrentDictionary<全局块号, 槽位 + 时间轮节点>`（键 = `LBA / SectorsPerBlock`）。块设备下没有文件，
  故**没有**"文件表 / `CacheEntry` / `BitArray`"（那是阶段一文件系统形态的产物）。
- **淘汰**：LRU——「时间桶 + 自排序队列」，在 `AcquireSlot` 里按需增量摘一批（O(K)，无需后台线程），另有 1 秒水位节拍主动摘最冷块。
  **L1 查找 / 提升 / 拷贝 / 失效共用 `_wheelLock`**，不得依赖宽限期保护裸指针；槽位带所属 Slab 与槽号，归还为 O(1)。
- **水位**：`EvictionThreshold`（默认 0.8，超线触发淘汰）必须小于 `StopCachingThreshold`（默认 0.9，超线只透传不缓存）。
  **Slab 归还系统**是水位能真回落的唯一办法（空闲链按 Slab 分组，整块空闲即 `NativeMemory.Free`）。
- **没有**「手动清空 / 归还 Slab」的入口；若将来要做，按「界面按钮 + 引擎方法」实现，不要恢复死代码。

### 2.3 L2（SSD 缓存）

- 在 SSD 上维护一个**按需、按 Slab（约 64 MB，装得下整数个块）整块增长**的容器（`cache.dat`）+ 一份账本（`index.bin`）：
  **只有 L2 槽位索引，只在正常关服时落盘一次**，且每次开机轮换容器身份戳（运行期零写盘）。掉电 / 强杀 / 崩溃会让身份戳对不上。
  容量**必须规整为整 Slab**；启动**不再一次性预分配整文件**（那是"大 L2 启动卡住"的根因），容器随写入按 Slab 扩展；
  扩展时用 `SetFileValidData` 免掉文件系统零填充（该卷不支持 VDL 语义 / 特权不可用 ⇒ 本会话回退纯 `SetLength`；
  扩展失败只关掉"扩容"能力、**不停用 L2**）。空闲栈按升序出槽，保证文件从头连续增长。
- **准入**：单条 **M 环（FIFO-reinsertion）+ ghost**；只有"回源读到整块"一个入口——可用槽位在保留量之上（**激进期**）就一律落位，
  不足之后（**保守期**）只收 ghost 命中的块；分界值 = `SsdConservativeThreshold`（默认 0.80，越界夹到 `[0.50, 0.99]`）。
  **L1 命中对 L2 完全静默**（两者必须正交：L1 管近期性，L2 管跨重启的长期保留）。
- **账本是否可信**由**一组判据**共同决定，不是单靠某一条。
  **基础判据**：(a) 打开时该盘**原本就脱机**（⇒ 上次运行之后没人能写它）；(b) 账本**属于本盘**且结构自洽（格式兼容、索引戳 == 容器戳）。
  盘原本联机、或上次未正常关服（身份戳不符）时**一律不采信**（唯一的"放行"是下面那条隐藏开关 + 用户明确选择）。
  **SMART 累计写入计数（0xF1）只是这组判据里的"可选增强项"，不是主判据**：相当一部分盘（桥接盘 / USB 盒 / 部分企业盘）根本不提供该项，
  读不到时**只能回退基础判据，不得据此判"不可信"**。
  **L2 可信判据（2026-11-21 重构，取代"按设备类型"口径）**：`PhysicalDiskInfo` 仍分可移动设备（`BusType` 为 USB/1394/SD/MMC 或 RMB）、
  热插拔盘（非上者且 `DeviceHotplug`）、内建盘，但**不再按类型决定"是否每次校验"**。正常关服时把**源盘 SMART 累计写入计数（0xF1）**
  写进账本（读得到才写）；下次启动预检：① 不兼容 / 损坏 ⇒ 清空 / 中止；② 状态不是 Clean（脏 / 失效）⇒ 校验 / 清空 / 中止，**不给绕过**；
  ③ 盘启动时联机 ⇒ 不读计数，直接不可信；④ 脱机时读计数：**可读、已证明可靠、与基线相等 ⇒ 放行**（所有类型），变了 ⇒ 不可信；
  ⑤ 读不到 / 未证明可靠 / 没基线 ⇒ **回退原判据**：内建盘放行，可移动 / 热插拔盘不可信。
  不可信提示统一为「校验 / 清空 / 中止」；`AllowRiskBypass`（config.json 隐藏开关，默认 false）打开后额外给「无视风险启动」，
  且首次启动要经过 `RiskBypassForm` 确认；它**不覆盖**脏 / 失效 / 旧格式 / 损坏 / 远程。
  引擎侧只认 `BlockSourceInfo.AllowOnlineLedger`（默认 false，只有用户选了「无视风险启动」才由 UI 置真），
  `SsdCacheService` 构造器判据为 `source.WasOnline && !source.AllowOnlineLedger`——**引擎不按设备类型自行放行**。
  **活性证明**：会话开始 / 停服各读一次计数，观察到 0xF1 或 0xF2 动过才算"可靠"；有源盘 IO 但计数不动 ⇒ 该盘计数作废。
  代价：SMART 读不到的桥 / 盘仍按旧口径（可移动设备每次校验）；设计全文见
  [`docs/L2可信判据改造_SMART写入计数与账本v4.md`](docs/L2可信判据改造_SMART写入计数与账本v4.md)。
- ★ **职责边界（2026-10-11 约定）：拦截一律在 UI（启动前预检），引擎只做加速。**
  所有"要不要清掉 / 要不要校验 / 要不要缩放 L2 账本"的判定与询问集中在 `Form1.PrepareL2BeforeStart`
  （在**脱机之前**问，用户中止时系统状态一点没动）；"清空"= **直接删账本文件**（`L2Manage.TryClear`，
  用引擎与校验器共同持有的单实例锁做闸）。引擎因此**不再有任何"要用户先拍板"的返回值**——
  `EngineResult` 只带一个 `EngineOutcome`（`Ok` / `Rejected`）加一条给用户看的消息，不再有 `L2Mismatch` /
  `L2NeedsVerify` 这类"要 UI 再去拍板"的返回；`Start` 也没有 `allowL2Reset` 这类授权参数。
- ★ **不静默回退**：引擎装载期只有两种结局——**确实没有账本**（容器与索引都不存在）⇒ 新建空缓存；
  **其余任何不自洽**（文件不成对 / 不属于本盘 / 盘原本联机 / 身份戳不符）⇒ 抛 `L2LedgerUnusableException`
  **终止启动**。**L2 初始化失败也不再静默降级为"仅 L1"**，而是报错并引导用户到设置里关闭 L2、
  或去「L2 管理」清理。只读探测（`LedgerStampMismatch` / `TryPeekContainerSlotCount` / `DescribeAllL2Caches` 等）
  仍留在引擎（二进制格式知识不外泄），但它们**只输出事实**；探测本身出意外时上抛，由 UI 报错中止。
- **「L2 管理」**（`L2Manage.cs`；入口 = 设置基础栏的「L2 管理」按钮）：**一扇窗的配置表**，
  列 = `要加速的盘 | L2 所在卷 | 上限 | 实占 | 每块扇区数 | 索引内存 | 启用 | 状态`；
  L2 所在卷是行内下拉、上限是行内输入（GiB）、每块扇区数是行内输入（失焦/保存静默夹取到
  `[ceil(4096/扇区), floor(1 MiB/扇区)]`），行内还有「索引内存」估算与底部合计。
  **每次修改上限都会按 5% 规则强制重算块大小**（假设 L2 占满时索引内存 ≤ 物理内存的 5%，取满足条件的
  最小 2 的幂扇区数）；手动改过也保留到下次改上限。**存在可识别容器后块大小锁定**（UI 只读，
  与 `Enabled` 无关），「清空缓存内容」/删除条目后解锁。
  「启用」是状态左侧的行内复选框：取消 = **本次只用 L1**，缓存文件与账本保留（带账本启动时走 `ConfirmL2LedgerUnused`，
  确认后账本被标记失效、下次启用需校验）；状态列的「待校验」= 账本已经失效或不可判定（索引戳 / 容器戳不一致），
  下次启用时需校验或重建；勾选切换**不会**把「待校验」洗成「正常」（启用/停用各有独立的状态文案）。
  **已初始化的行**（在配置的卷上找到了可识别缓存）盘与卷改为**只读文字**、不能改；点「清空缓存内容」后
  文件删干净、该行恢复为未初始化并重新可编辑。改盘 / 改卷只允许在未初始化行上做，且会把该行重置为「待配置」。
  新建 = 末尾加**空行**
  （卷与上限留空，不预填任何卷）；删除 = 移除条目**并删除缓存文件**（二次确认）；
  「清空缓存内容」= 保留配置、只删内容、实占归 0；未识别行只读；未接上的盘也能编辑卷与上限。
  **选了盘但卷为空 / 上限无效（< 0.1 GiB）的行 = 配置不完整**：允许留空保存（存 0），但启动前统一拦截、拒绝启动
  （`Form1.ValidateL2ConfigForStart`），绝不静默当成"这块盘不启用"；保存时不得因单行不完整而丢弃整个窗口的编辑。
  关闭时「确定」保存、「取消」不生效。
  目录统一为 `<卷根>\FlyDisk.Cache\<设备身份散列>\`，`SsdCacheService.DescribeAllL2Caches` 只扫
  `FlyDisk.Cache` 下的**一级子目录**（旧布局不再扫描）。
- **旧布局不再支持、不再迁移**：`<卷根>\FlyDisk.Cache\cache.dat|index.bin` 是历史布局；
  `Program.Main` 在创建主窗口前扫描各固定卷，发现就弹窗询问是否删除——
  **「否」= 退出程序**；删除失败只报错、不拦启动（旧文件已不再被任何代码读取）。
- **每盘一份 L2 配置**：`DiskConfig.L2Disks`（`DiskIdentity` + `OwnerHash` + `Enabled` + `CacheVolume` + `MaxBytes`）。
  条目存在且 `Enabled=true` = 该盘参与 L2；`Enabled=false` = 本次只用 L1（缓存文件与账本保留）；
  `CacheVolume` 为空或 `MaxBytes <= 0` = **配置不完整**（启用时启动会被拒绝；停用的条目不拦启动）。
  旧版单盘字段（`EnableSsdCache` / `SsdCachePath` / `SsdCacheMaxBytes`）**仅用于远程兜底**；
  本地形态不再读取它们（升级不再自动继承旧配置）。
- **启动前预检的顺序**：**先做配置完整性检查**（选中盘若有"有盘但卷为空 / 上限无效"的条目 ⇒
  `Form1.ValidateL2ConfigForStart` 整批拒绝启动）→ **按缓存卷汇总的容量合计检查**
  （`Form1.ValidateL2SpaceForStart`：同一卷上所有选中盘的 L2 上限合计放不下 ⇒ 整批拒绝启动）→ ① 容器属于本盘吗
  → ② 账本可信吗（盘原本联机 / 上次未正常关服；**远程不支持逐块校验**，
  只能清空）→ ③ 容量超限阻止启动 / 容量变化（缩 / 扩分别说明）。**校验没跑干净 ⇒ 中止启动、不做任何补救动作**。
  另外**本次不用 L2**（没有条目、或条目 `Enabled=false`）**却还留着这块盘的账本**时，仍先问一次（`ConfirmL2LedgerUnused`）：
  它只把身份戳改掉让账本失效（缓存文件保留），比清空保守——防的是用户误操作；用户拒绝则中止启动。
  **只对当前仍可信（索引戳 == 容器戳）的账本提示**；已经失效 / 不可判定的账本直接跳过，不再弹窗。
- **容量 / ghost 参数与本次配置不一致不再清空，改为缩放保留**：缩容**按位置截断**（保留低槽位那批块，与热度无关；
  按热度保留需要 compaction，会在启动时重新制造卡顿），扩容保留全部；**启动前由 UI 弹窗确认**（缩 / 扩分别说明），
  引擎只按"已确认"执行（确认在 UI 层，引擎不再拦）。
  容量**超过缓存盘可用空间时不再静默夹取，而是阻止启动**并提示该卷最多能放多少
  （`MIN_KEEP_FREE_BYTES = 1 GiB` 仍参与"最多能放多少"的计算；判据把 L2 已占用空间加回预算，否则同一份空间被扣两次）。
  **多盘共用同一个缓存卷时（同一卷上 ≥ 2 块选中盘）按"这些盘的合计上限"校验**：预算 = 卷可用空间 + 这些盘现有容器占用 − 1 GiB，
  合计放不下就整批拒绝启动（逐盘检查看不到彼此，不能只靠它；单盘仍走逐盘检查，行为与文案不变）。运行期每次扩 Slab 前也检查剩余空间，
  不足"本次增量 + 1 GiB"就只停扩容、不停 L2（防外部写入 / 另一个实例把卷占满）。
- **L2 校验 / 修复**（`L2Verify.cs`，整个功能单文件）：**绝不构造 `SsdCacheService`**（其构造器会轮换身份戳 ⇒ 账本当场作废）；
  槽位数以盘上记录为准；源盘只读句柄 + 保持脱机；修复只回写 L2 容器。入口先扫出所有 L2 目录、按容器头的归属散列
  把候选收窄到匹配的那块盘（多盘/多容器都适用；0 匹配则拒绝），再把该盘目录交给校验器。容器长度校验已放宽为
  "覆盖账本最大占用槽"。打开校验窗口前由 UI 先做一次占用检查（校验同样会脱机，见 §2.1）。
- **L2 运行期读写 IO 故障**：停用 L2、读取回源、写入失败作废受影响映射，未登记的新槽退回空闲栈；本次停止跳过账本提交，
  下一次启动要求校验或重建。源盘写请求失败可能已部分完成，必须作废整个请求涉及的 L1/L2 范围。

### 2.4 写路径

- 写直透物理盘（`FILE_FLAG_WRITE_THROUGH`，不经过系统写缓存）；写后**按块处置**被覆盖的块：整块被完整覆盖的块
  `UpdateBlock` 就地刷新已有副本（只刷已有副本、不占新槽，W1），残缺的首尾块才 `InvalidateRange` 作废。

### 2.5 远程形态（实验性）

- `RemotePeer` 是**对称的对端**（配对后两端共用同一类型），一条 TCP、两个阶段（配对 → 服务）、单 in-flight、
  心跳 5s/30s、块读写**沉默等待** + 重连后重发在途请求。协议常量与帧收发原语在 `RemoteProtocol.cs`
  （帧 magic `RCDH/RCDQ/RCDS/RCDP`，`Version=1`；**只有握手有超时** `HandshakeTimeoutMs=10s`，传输阶段刻意没有任何请求超时）。
- **重连的主动权永远在拨号方**（监听方只能守着端口等对方连回来）。重连比较必须保存并使用**重连前**的设备描述，
  不能用已被 `BeginService` 覆盖的字段。
- 监听/接受循环**必须循环且只在监听器真被关时才退出**（其余异常＝垃圾连接，记日志 `continue`，**不能**因一次垃圾连接杀掉 Accept 循环）。
  会话帧先检查长度再分配；超限写帧断开连接，避免未消耗的负载破坏后续帧解析。
- 远程大读写按协议上限 **1 MiB 分段**。入口（`RemoteForm`）**必须弹"不保证可用 / 不保证数据安全"的警告**（`OKCancel`，默认取消）。

### 2.6 诊断与日志

- `LogService`（`debug-security.log`，8MB 滚动）是**只落盘**的诊断账本，**没有**进程内展示型日志通道。
- 高频成功痕迹默认不落盘（前缀表 `LogService.TracePrefixes`），失败 / 异常 / 探针行始终落盘；
  需要完整逐笔账本时把 `config.json` 的 `TraceFileLogging` 设为 `true` 并重启（启动时界面日志会报当前模式）。

### 2.7 开机自动启动（AutoStart）

- **配置**：`DiskConfig.AutoStartEnabled`（默认 false）+ `AutoStartDiskIdentities`（显式盘身份列表，`型号|序列号`，默认空）。
  **不升 `SchemaVersion`**（版本不符会触发配置出厂重置）；`Clone()` 是浅拷贝，`Form1` 打开设置前深拷贝该列表，
  `Settings` 里选盘后整体替换为新列表。自动加速的盘必须由用户**显式勾选**（不沿用"上次加速的盘"）。
- **计划任务**（`AutoStartService`，仅一条 `\FlyDisk\AutoStart`）：登录触发（`LogonTrigger`，当前用户）、
  `InteractiveToken` + `HighestAvailable`（不弹 UAC）、参数 `--autostart`、`MultipleInstancesPolicy = IgnoreNew`、
  `ExecutionTimeLimit = PT0S`（不限时）。**没有**旧版的「开机保持脱机（SYSTEM）」任务（会破坏 L2 可信判据，见 `docs/未启用-开机自动化/README.md`）。
  设置窗口保存时开关变化 ⇒ `AutoStartService.Apply`（失败弹窗并把开关回滚为原值）；每次正常启动 ⇒ `Ensure` 幂等校正
  （任务缺失 / exe 路径或参数变了 ⇒ 重建；开关关了但任务还在 ⇒ 删除）；`--autostart` 启动时同样 `Ensure`。
- **`--autostart` 流程**（`Program.Main` 解析、`Form1.AutoStartAccelerationAsync`）：
  已有实例在跑 ⇒ 直接退出（不抢前台）；配置/状态出厂重置、未确认使用前提示、`AllowRiskBypass` 未确认、
  发现旧布局 L2 缓存或旧版本账本（`L2Manage.PromptRemove*` 传 `interactive: false`）⇒ **不弹窗、不自动启动，直接退出**（只写诊断日志）。
  主窗口正常显示；等所选盘**全部**出现（按盘身份轮询 `PhysicalDiskHandle.Enumerate`，2.5 秒一次、上限 180 秒；
  超时 / 缺盘 ⇒ 中止 + 日志 + 托盘气泡）；等待或启动期间用户点主按钮 / 打开设置 ⇒ 置 `_autoStartWaiting=false` 让位。
- **无交互预检**：`ValidateL2ConfigForStart` / `ValidateL2SpaceForStart` / `RunL2Preflight` / `PrepareL2BeforeStart` /
  `ConfirmL2LedgerUnused` / `HandleUnsuitableLedger` / `HandleBlockSizeMismatch` / `ConfirmCapacityChange` 均带
  `interactive` 参数（默认 true，手动启动路径不变）；自动启动传 false：**任何需要人工拍板的分支（配置不完整、容量超限、
  L2 不可信、需校验 / 清空、块大小不符、容量缩放、仅 L1 却留有可信账本…）一律中止**并在主界面日志写明原因，
  **绝不自动清空 / 校验 / 无视风险**。启动复用 `StartAllAsync`（全成或全不成 + 克隆盘类失败整套重试一次）；
  失败 / 中止只写日志与托盘气泡，不弹模态框（`AbortAutoStart` / `ShowAutoStartBalloon`）。
- **在线守卫**：`StartAllAsync` 在 `interactive=false` 时，每次启动前重新 `Probe` 目标盘；若**此刻联机**
  （脱机属性丢失 / 被手动联机 / 新接入盘等）⇒ 立即 `StartFailKind.Cancelled`，记录 `main.log.autostart.online` 并中止，
  绝不把联机盘从正在使用它的程序脚下强行脱机。配合持久化脱机（正常停止后源盘保持 offline，登录瞬间其卷不挂载），
  从根上排除"系统写源盘 + FlyDisk 写克隆盘"的双写 / L2 错位。注意：位于加速盘上的 Windows 开机自启程序在登录瞬间
  因盘符不存在会启动失败（顺序问题，非数据问题），需改为延迟启动 / 等盘就绪脚本或手动启动。
- **关机**：仍走 `Form1.OnFormClosing(WindowsShutDown)` → `TargetService.TryStopForShutdown()`；在拆会话 / 停 target 之前
  对 `CloneDiskNumbers` 里的克隆盘卷 `FlushFileBuffers`（`VolumeOccupancy.FlushVolumesForShutdown`，尽力而为、失败只记日志），
  降低"摘盘早于 NTFS 刷卷"丢写的风险；账本提交与保持脱机的口径不变。

### 2.8 后台服务模式（Windows 服务，2026-12-20）

> 目标：开机不等用户登录就把加速做完（Session 0 的 SCM 服务），界面退化为客户端；登录计划任务仅作未装服务时的回退。

- **服务管理**（`Service/ServiceManager.cs`）：服务名 `FlyDiskSvc`，`LocalSystem`，`SERVICE_AUTO_START`（自动），
  binPath `"<exe>" --service`。CLI：`FlyDisk.exe --install-service` / `--uninstall-service`（结果写
  `C:\ProgramData\FlyDisk\service-cli.log`，退出码 0/1；安装 = CreateService/ChangeServiceConfig → 写描述 → StartService →
  等 RUNNING ≤25s；卸载 = 先 STOP 等 ≤30s → DeleteService → 等移除）。安装成功后 `AutoStartService.Ensure` 会因
  `ServiceManager.IsInstalled()` 删除登录计划任务 `\FlyDisk\AutoStart`，并改为创建/校正托盘登录任务 `\FlyDisk\Tray`
  （`LogonTrigger` 当前用户 + `InteractiveToken` + `HighestAvailable`，参数 `--tray`——服务在 Session 0 无法显示托盘，
  由该任务登录后拉起界面客户端并只留托盘图标）；卸载成功时删除 `\FlyDisk\Tray`，且 `AutoStartEnabled` 仍开 ⇒ `AutoStartService.Apply(true)` 恢复 `\FlyDisk\AutoStart`。
  `--sync-tasks` 为无界面 CLI：按当前状态 `AutoStartService.Ensure` 同步这两条任务（退出码 0/1）。
- **服务宿主**（`Service/ServiceRuntime.cs`，入口 `--service`）：`Global\FlyDisk.ServiceHost` 互斥体防重复；
  `StartServiceCtrlDispatcherW` + `RegisterServiceCtrlHandlerExW`；接受 `STOP` / `SHUTDOWN` / `PRESHUTDOWN(0x0F)` / `INTERROGATE`。
  `EngineHostRuntime` 在一条 STA 线程上建 `ServiceSyncContext`（`BlockingCollection<Action>`），构造**不显示**的
  `Form1(autoStart:false, serviceHost:true, serviceClient:false)` 并复用其非交互启停链路；`ServiceHostInit()` →
  `ServiceMaybeAutoStart()` 按 `AutoStartDiskIdentities` 轮询等盘出现（`ServiceAutoWaitTimeoutMs = 600_000`）→
  `ServiceAccelerateCoreAsync(picked, requireOffline:true, interactive:false)`（全成或全不成、克隆盘重试一次、无交互预检）。
  `STOP` ⇒ `ServiceStopForControlAsync(false)`（先停加速再退出）；`SHUTDOWN`/`PRESHUTDOWN` ⇒ `ServiceStopForControlAsync(true)` → 每会话 `TryStopForShutdown()`。
- **IPC**（`Service/ServiceIpc.cs`）：命名管道 `FlyDiskService.v1`，`NamedPipeServerStreamAcl.Create` + `PipeSecurity`
  （仅 SYSTEM / Administrators 完全控制）+ `GetNamedPipeClientProcessId` 校验本机客户端；一问一答一行 JSON（camelCase）；
  命令 `ping` / `status` / `logs`（`after` 序号增量）/ `start`（`identities` + `skipL2Preflight` + `allowOnlineLedger`，
  `requireOffline:false`）/ `stop` / `cancelwait`（取消开机自动启动的等盘）/ `reloadconfig` /
  `inspect`（返回每个会话的完整 `CacheStats` 快照 + 稳定 key + 显示标签，供服务模式下的检查器使用）。
  服务进程内日志环形缓冲 `SvcConst.LogRingCapacity = 2000` 条（`ServiceHostRecordLog`）。
- **界面客户端**（`Form1.Service.cs`）：`Program.Main` 用 `ServiceIpcClient.IsServiceAvailable()` 判定；`serviceClient` 模式下
  **不调用** `IscsiInitiator.CleanupStale`（会误清服务的会话），线程池每 550ms 轮询 `status` + `logs` → `BeginInvoke` 渲染
  服务快照（`RefreshStatusForServiceClient`）；主按钮经 IPC 转发（启动前本地选盘 + `ValidateL2ConfigForStart/Space`，
  并在界面进程逐盘执行**交互式** `RunL2Preflight`——容量放大/缩小确认、校验、清空、无视风险启动都在界面里拍板，
  再带 `skipL2Preflight:true` + 每盘 `allowOnlineLedger` 交服务直接起引擎；服务端 `ServiceRequestStart` 收到后先重读
  `config.json`/`state.json` 再跳过无交互预检，避免“界面确认过、服务端又无交互重判而中止”）；开机自动启动仍保持无交互；
  设置保存后通知 `reloadconfig`；关闭窗口时服务在跑/忙 ⇒ 缩托盘（`serviceActive`）。
  **托盘与退出**（2026-12-20 晚）：界面进程（本地/服务客户端）的通知区图标**常驻可见**（`Visible = !_serviceHost`，窗口开着也在，切回窗口/弹自动启动气泡都不再隐藏它；仅无界面服务宿主不显示）；左键/双击还原主窗口，右键菜单「显示主窗口 / 退出 FlyDisk」（`ContextMenuStrip`，文案键 `tray.show` / `tray.exit`，切语言同步刷新）。托盘「退出」：本地加速/远程仍在跑时先确认（`tray.exit.title/body`）并由 `ExitFromTray` 走 `StopTarget` 安全收尾后 `_forceExit` 再关窗，启停中则提示等待（`tray.msg.busy`）；服务客户端空闲时退出只关界面，后台服务与加速照常运行。
  **标题版本号**：`app.title` 为 `FlyDisk v{0} - 机械硬盘加速器` / `FlyDisk v{0} - HDD Accelerator`，`ApplyDynamicText` 用 `UpdateService.CurrentVersion` 填入并同步到托盘提示。
  **登录托盘自启（`--tray`）**（2026-12-20 23:35 改）：服务模式重启登录后托盘图标自动出现——`Program.Main` 解析 `--tray`（已有实例时不抢前台直接退出；服务不可用则回退普通窗口启动）；
  `Form1(startInTray:true)` **不再**用"构造最小化+OnShown 里 Hide+改 ShowInTaskbar"那套（会重建窗口句柄，且登录时窗口状态与 `Application.Run(mainForm)` 生命周期竞态，实测曾整进程静默退出、托盘变幽灵图标）；改为重写 `SetVisibleCore`：首次显示请求直接吞掉（`CreateHandle()` 建句柄与消息循环，不显示窗口也不闪），`RestoreFromTray` 置 `_allowShow=true` 后正常显示。
  隐藏启动时主窗口不触发 `Load`，故服务客户端轮询在构造期启动（`StartServiceClientOnLoad` 幂等，`_svcPollingStarted` 守卫），窗口首次显示时状态已新鲜。
  生命周期写入 `debug-security.log`（`托盘自启：…` / `托盘：左键点击 → 还原主窗口` / `界面：OnFormClosing reason=…` / `界面：消息循环结束，进程退出。`），便于重启后排查。
  **服务模式功能口径**：检查器可用（`Inspector` 数据源抽象为 `InspectorTarget`：本地/远程在界面进程时包实时引擎，
  服务空闲或加速中经 IPC `inspect` 取快照，每秒现取）；
  校验 L2 / 重新联机硬盘在服务空闲（未加速/未启停/未等盘）时可用——由已提权的界面进程直接执行（`BlockServiceClientWhenActive` 守卫，
  服务在忙时提示先停止加速）；**「远程」在服务模式下恢复可用**：服务空闲/未连接时由界面进程承载（与原本地直连流程一致），
  服务仅在等盘（`Waiting`）时先 `cancelwait` 再放行，服务加速/启停中 `EnsureRemoteAllowed` 提示先停止加速；
  远程活动期间（`HasUiLocalActivity`：配对/监听/远程启动中/界面会话/启停中）`RefreshStatus` 临时走本地渲染分支，
  主按钮/检查器按远程会话工作，设置/校验 L2/重新联机/服务安装卸载置灰，远程全部收尾后自动回到服务客户端渲染；
  **安装/卸载后台服务**在本地加速或远程仍活动时直接拦截提示（`service.msg.stopBeforeInstall/Uninstall`），
  防止界面进程里的本地引擎在切到服务客户端后继续占着源盘、L2 容器与 3260 端口；安装时取消界面进程的自动启动等待。
  菜单「安装/卸载后台服务」走 `ServiceManager.Install/Uninstall` 并在客户端 / 本地模式间即时切换；
  **顶栏菜单宽度**：菜单栏 780px，8 项必须都放得下（`StyleMenuItems` 横向内边距 6；服务项文案必须短：zh「安装/卸载后台服务」、
  en「Install service / Remove service」，否则 MenuStrip 会直接把超宽项裁掉、界面上"消失"）。
- **`--autostart` 兼容**：若服务已安装且可用 ⇒ 直接退出（不重复拉起本地引擎）。
- **本地化**：新增 `menu.service.*` / `service.log.*` / `service.status.*` / `service.msg.*` / `service.err.*` / `tray.*` 等键，zh-CN 与 en-US 同步（各 709 键）。
- **实测注意**：服务进程停止时若克隆盘卷仍被系统占用，`LogoutIScsiTarget` 会返回 `0xEFFF0040 (ISDSC_DEVICE_BUSY_ON_SESSION)`，
  程序按设计自动转 `ForceStopSafely`（刷新 + 卸载卷 → 断会话 → 提交账本），日志显示账本干净；该路径耗时可达 ~30s（卷大时）。

***

## 三、目录结构

```
d:\projects\FlyDisk\
├── AGENTS.md                      # 本文件
├── README.md                      # 面向用户的项目说明（docs/README_en.md 为英文版）
├── TODO.md                        # ★ 唯一待办入口：现状 / 待施工（功能、远程、其他）
├── THIRD-PARTY-NOTICES.md         # 第三方组件与许可证清单
├── repro_bigread.py               # 性能实验：大文件随机读（默认只测被测盘；--compare <路径> 才与真盘并排对照；
│                                  #   --direct 用 FILE_FLAG_NO_BUFFERING 绕过 Windows 文件缓存）
├── smoke_stress.py                # ★ 冒烟压测（跨进程黑盒）：对已加速的盘符打压力并逐块校验，
│                                  #   最后要求人工停止加速后未加速回读一遍；报告与操作记录写 docs/测试报告/
├── 原理演示.html                   # 原理演示页
├── docs/
│   ├── README.md                  # docs 索引（区分当前有效文档与历史分支留档）
│   ├── README_en.md               # README 英文版
│   ├── 教程_5分钟上手.md          # 面向新用户的 5 分钟上手教程
│   ├── 发布说明_v0.2.0-beta.md    # 当前版本（0.2.0-beta）发布说明
│   ├── res/                       # README 用到的截图
│   ├── 未启用-开机自动化/         # 已停用的「开机自启 + 开机保持脱机」（不参与编译；见其中 README）
│   └── iSCSI克隆盘被判冗余路径_排障记录.md   # 已知缺陷的排障记录（根因待查明）
├── FlyDisk/                       # ★ 主程序：WinForms 管理员程序 + 引擎层
│   ├── FlyDisk.slnx / FlyDisk.csproj
│   ├── app.manifest               # requireAdministrator（脱机 + 独占 PhysicalDrive 必需）
│   ├── Program.cs                 # 入口（--service / --install-service / --uninstall-service / --sync-tasks / --autostart / --tray）+ 未处理异常兜底
│   ├── AutoStartService.cs        # 开机自动启动的计划任务管理（\FlyDisk\AutoStart；装了服务时 Sync 会删除任务）
│   ├── Form1.cs / Settings.cs / Inspector.cs / RemoteForm.cs / PickerForm.cs / L2Manage.cs
│   ├── Form1.Service.cs           # partial Form1：服务宿主逻辑 + 界面客户端（IPC 轮询/转发/服务菜单）
│   ├── Service/
│   │   ├── ServiceManager.cs      # FlyDiskSvc 的 SCM 安装/卸载/查询（advapi32 P/Invoke）
│   │   ├── ServiceRuntime.cs      # --service 入口：SCM 分发、控制处理、STA 引擎宿主
│   │   └── ServiceIpc.cs          # 命名管道 FlyDiskService.v1 协议与服务端/客户端
│   ├── L2Verify.cs                # L2 校验/修复（Engine.L2Verifier + L2VerifyForm，单文件）
│   ├── HelpDocument.cs / 帮助文档.html   # 帮助文档（单文件双语，嵌入 exe + 每次启动覆盖落盘）
│   ├── UpdateService.cs           # 检查更新（只比 csproj 里的 <Version> 是否不同）
│   ├── Engine/                    # namespace FlyDisk.Engine
│   ├── Models/                    # namespace FlyDisk.Models
│   ├── Theming/                   # 浅色 / 深色主题
│   ├── Localization/              # zh-CN.json / en-US.json（键按「模块.用途」命名）
│   ├── Licenses/                  # 随程序分发的许可证全文
│   ├── icons/                     # 应用图标（浅/深，ico + png + 源 svg）
│   └── bin/ obj/ .vs/             # 生成产物与 IDE 缓存（禁止手工修改）
├── FlyDisk.ISCSI/                 # iSCSI 库 fork（源于 ISCSI 1.5.6，LGPL-3.0-or-later）
│                                  #   主程序通过 ProjectReference 引用；含 SYNC CACHE / FUA / WCE / Stop()
│                                  #   与 E-01 输入校验、CountdownLatch 重写等加固
└── 废/                            # ★ 归档区：仅存档，不要在此继续开发
    ├── 阶段一-WinFsp文件系统层/     # 阶段一的文件系统实现
    ├── 阶段一-IPC与SCM/            # 阶段一双进程形态（Core / Service / IpcClient / ServiceControlService）
    ├── winfsp-native/ WinFsp.Native.Tests/ HelloFs/   # WinFsp 原生层实验与示例
    ├── 第三方-WinFsp资料/           # winfsp 上游源码 / wiki / fstools-master（fsx 等）
    ├── 第三方资料/                  # iSCSIConsole / DiskAccessLibrary 参考实现
    ├── 无关目录/                    # pcl / docker / ISCSIConsole 备份等
    ├── 阶段二-iSCSI块设备形态.md     # 阶段二立项与设计文档（历史）
    ├── 关于内存缓存的进一步讨论.md    # 缓存方案（L1 淘汰 / L2 淘汰结构）设计依据
    ├── 后续待办.md / 未解决的疑点.md / 深色主题.md / ...
    └── RamCacheDisk/ RamCashDisk/ TestApp/ 等废弃实验工程
```

> **注意**：`废/` 下的文档（`阶段二-iSCSI块设备形态.md`、`关于内存缓存的进一步讨论.md`、`后续待办.md`、`未解决的疑点.md` 等）
> 曾长期放在仓库根目录，源码注释里仍有对它们的引用；它们现在**已归档**。当前活跃文档只有 `README.md`、`TODO.md`
> 与 `docs/` 下的设计 / 排障记录。

> **注意**：`废/` 下的 `第三方资料` 目录，尽管标记为废，但依旧很有价值，标记为废只是避免上传到GitHub中带来不必要的麻烦，并不是说它已经没有价值了。

***

## 四、重要规则（必须严格遵守）

### 4.1 禁止编译、运行与 Git 操作

1. **禁止执行任何形式的编译 / 构建操作**：`dotnet build` / `publish` / `run`、MSBuild、Visual Studio 构建、任何脚本化构建命令。
2. **禁止运行项目、程序或可执行文件**：包括直接运行 `bin/` 下已生成的 `.exe`、挂载/卸载磁盘等系统级副作用操作、通过 docker 运行容器。
3. **禁止执行任何测试代码**：不得自行运行单元测试、集成测试或任何验证脚本。
4. **禁止使用Git**：不得使用任何 `git` 命令，除非用户明确说明授权。

> 原因：本项目涉及磁盘脱机 / 独占与挂载，编译产物运行会改动系统挂载点，风险较高。

### 4.2 修改后的验证方式

- 代码修改完成后，**一律交由用户在本地自行编译验证**，代理不得代替用户编译；
- 需要运行或测试任何代码时，**只提供命令与步骤说明，由用户手动执行并反馈结果**；
  - 我们的工作流程是代理修改，用户验证并反馈，代理再修改，用户再验证并反馈，如此往复；
  - 所以并不需要代理急于一次性完成所有修改并且确保无误，可以进行多次的实验反馈。
- 代理可做的静态检查仅限于：阅读代码、检索引用、确保修改在语法与逻辑上自洽。
- **提交 PR 前必须完整跑一次 `smoke_stress.py`**（把 `docs/测试报告/` 下本次生成的报告与操作记录一并提交）；
  报告头部带 `Body-SHA256`，用于证明正文没有被事后改动。跑法见脚本顶部的说明。

### 4.3 代码与文档约定

- 遵循项目现有风格：显式 `using`、中文注释与中文 UI 文案、`#region` 分区、Win32 P/Invoke 集中放在文件尾部的 `#region Win32 API` 中；
  每个源文件顶部带版权与授权声明。
- **命名空间按"层"划分**：新增文件按归属选 `FlyDisk`（界面）/ `FlyDisk.Engine`（引擎）/ `FlyDisk.Models`（配置与 DTO）/
  `FlyDisk.Theming` / `FlyDisk.Localization`。**不要**再引入 `RamCacheDisk.*` 这类阶段一命名空间。
- **本地化**：用户可见文本一律走 `Locale.T(key)`，中英各一份 JSON，键按「模块.用途」命名，改动需两份同步。
- **硬盘描述**：用户可见的盘名一律走 `DiskText`（`Wide` 供选择框行、`Full` 供弹窗/日志/标题、`Short` 供续报），
  禁止各处自拼 `磁盘 {0}（{1}）`；型号缺失统一「未知型号」，容量统一 TiB/GiB/MiB。
- **帮助文档**：`帮助文档.html` 是单文件双语，改中文段落必须同步改英文段落；它嵌在 exe 里，每次启动覆盖写一份到 `%ProgramData%\FlyDisk\`。
- **改代码同步更新本文件**；新的讨论与决策写进 `TODO.md`，结论收敛到 `TODO.md`。
- 不修改 `废/` 下的归档内容（需要时先取回）；不触碰 `bin/`、`obj/`、`.vs/`、`__pycache__/` 等生成目录。
- 更新代码后只需**关闭程序 → 重新编译 → 启动**即可生效（运行中编译会因 exe 被占用而失败；若目标正在运行，请先点「停止加速」
  ——直接退程序会让盘留在脱机状态）。

### 4.4 单位与口径

- **容量 = 1024 进制标 MiB / GiB / TiB，吞吐 = 10 进制标 MB/s**。要守的是**"标注必须与进制一致"**
  ——1024 进制的值不能写 `GB`（设置对话框那处已从 `(GB)` 改为 `(GiB)`）。
- 检查器里读速是 **UI 侧按秒采样差分**出来的（快照只有累计计数）：`加速后读取` = `ReadSectorsTotal` 增量，
  `原盘读取` = 回源块数 × 4 KiB；窗口 **1 秒**，单位 MB/s（10⁶）。

***

## 五、环境与依赖

| 项 | 说明 |
| --- | --- |
| 目标框架 | .NET 10.0（`net10.0-windows`） |
| 语言特性 | nullable、隐式 using；`AllowUnsafeBlocks` **必需**（`CacheService` 的指针操作 + `PhysicalDiskHandle` 的原始扇区读写） |
| 外部依赖 | 仓库内 fork `FlyDisk.ISCSI`（源于 `ISCSI` 1.5.6，iSCSI 协议层 / SCSI 命令分发，经 `ProjectReference` 引用）+ NuGet `DiskAccessLibrary.Win32` 1.6.3（`Disk` 基类与 Win32 助手），均 LGPL-3.0-or-later；`System.ServiceProcess.ServiceController` 10.0.12（拉起 MSiSCSI 服务，MIT） |
| 管理员权限 | `app.manifest` 声明 `requireAdministrator` |
| 数据目录 | `%ProgramData%\FlyDisk\`：`config.json`（**用户可手动修改**）+ `state.json`（程序本地状态，**不应手改**，顶部带多行注释）+ `debug-security.log` + `crash.log` + 落盘的帮助文档；L2 容器与索引在各缓存卷的 `FlyDisk.Cache\<设备身份散列>\`（`cache.dat` / `index.bin`，v4 账本头含源盘写入计数基线）。两个 JSON 都带 `SchemaVersion`，解析失败 / 版本不符 ⇒ 旧文件改名 `.old` 并出厂重置（不迁移；已有 `.old` 时先挪成 `.old.prev` 保留）；读取时 IO 失败（被杀软 / 备份程序短暂占用等）会重试 3 次，仍失败则抛 `IOException` 中止启动，绝不把它当成损坏去重置。升级到账本 v4 后**不支持降级**：旧 exe 会把 v4 当版本不符而启动失败，需手动删除缓存目录。旧布局（`FlyDisk.Cache` 根目录下的同名文件）不再支持，启动时提示删除 |
| 解决方案 | `FlyDisk/FlyDisk.slnx`（含主程序项目；其 `ProjectReference` 连带构建 `FlyDisk.ISCSI`） |
| 当前版本 | `0.2.0-beta`（`FlyDisk/FlyDisk.csproj` 的 `Version` / `AssemblyVersion` / `FileVersion`，修改时三行同步） |
