// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using DiskAccessLibrary;
using ISCSI.Logging;
using ISCSI.Server;
using FlyDisk.Localization;
using FlyDisk.Models;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 目标生命周期：**校验 → 整盘脱机 → 独占打开 → 装缓存 → 起 iSCSI target**，以及反向的停止。
    ///
    /// 这就是阶段一的"服务宿主"在阶段二的位置——只是它不再挂文件系统，而是提供一个块设备。
    /// 单进程形态下它同时是 UI 的数据源（<see cref="CreateSnapshot"/>）。
    ///
    /// 启动顺序里有两条硬约束：
    /// 1. **先脱机再独占打开**：宿主 NTFS 必须先退场（否则两套 NTFS 同管一批扇区必然损坏），
    ///    脱机后卷被卸载，此时才拿得到 <c>dwShareMode = 0</c> 的独占句柄（见 <see cref="PhysicalDiskHandle"/>）；
    /// 2. **校验在脱机之前**：块大小、系统盘、可移动介质、是否机械盘、L2 目录是否落在同一块盘上——
    ///    这些都要在"还能读到卷/设备信息"的时候判定，且失败时系统状态一点都没动。
    ///
    /// 停止顺序：**先拒绝"还有连接在用时"的停止 → 停 target → 确认没有在途命令 → 冻结并落盘 L2 账本 →
    /// 关句柄（盘保持脱机）**。
    /// 关句柄不联机是刻意选择（盘归本程序管，见 <see cref="PhysicalDiskHandle"/> 类注释）。
    /// </summary>
    public sealed class TargetService
    {
        private readonly DiskConfig _config;

        /// <summary>本次会话的块几何（启动校验时按"该盘的 L2 条目 + 源盘扇区"推导，随后交给缓存与 LUN）</summary>
        private BlockGeometry? _geometry;

        /// <summary>本地源盘的身份串（未启动时为 null）：决定"用哪个 L2 条目的块大小"</summary>
        private string? _diskIdentity;

        /// <summary>本地形态的独占盘句柄（未启动时为 null）</summary>
        private PhysicalDiskHandle? _device;

        /// <summary>当前块源的描述（与 LUN 后端共用同一份身份信息）</summary>

        /// <summary>当前块源的描述：INQUIRY 上报与统计展示都取自它（**不区分形态**）</summary>
        private BlockSourceInfo? _sourceInfo;

        private CacheService? _cache;
        private CachedPhysicalDisk? _disk;

        /// <summary>本地会话开始时读到的 SMART 计数（用于停服时证明计数通道是活的；未读取时为 default）</summary>
        private SmartCounterSnapshot _sourceCountersAtStart;

        /// <summary>
        /// 本次会话登录后新出现的克隆盘号（iSCSI 会话枚举出来的那些盘）。
        /// 用途：占用查询的选盘框标注"(加速中)"；强制停止后"重新联机"的守卫（同签名双盘）。
        /// 停止时清空。
        /// </summary>
        private readonly List<int> _cloneDiskNumbers = new();

        /// <summary>克隆盘号（未加速 / 已停止时为空）</summary>
        public IReadOnlyList<int> CloneDiskNumbers => _cloneDiskNumbers;

        /// <summary>
        /// 手动挂载模式下的基线：target 启动时系统里已有的盘号。用户在「iSCSI 发起程序」里
        /// 手动登录后，新出现的差集才是克隆盘；<see cref="Target_OnAuthorizationRequest"/> 用它触发一次检查。
        /// </summary>
        private HashSet<int>? _manualDisksBeforeMount;
        private int _manualCloneCheckStarted;

        /// <summary>
        /// 手动挂载后发现克隆盘异常（脱机 / 只读 / 未出现）时抛出已本地化的说明，供界面写入主日志。
        /// 自动挂载模式不走它（那边由 <see cref="IscsiCloneCheckException"/> 统一处理）。
        /// </summary>
        public event Action<string>? OnCloneDiskIssue;

        /// <summary>W8.2-5：写回路径背压/排空等待超时导致健康降级（工作线程触发）。</summary>
        public event Action<string>? OnWriteBackDegraded;

        /// <summary>当前会话写回路径是否已降级（拒绝新写）。</summary>
        public bool WriteBackDegraded => _disk?.WriteBackDegraded == true;

        /// <summary>
        /// 运行期双写守卫触发（源盘被系统联机 / 同签名盘同时在线）时抛已本地化的说明。
        /// **写路径已经被冻结**；UI 收到后必须把"立即停止加速"明确告诉用户。
        /// </summary>
        public event Action<string>? OnSourceGuardFault;

        private System.Threading.Timer? _sourceGuardTimer;
        private volatile bool _sourceGuardEnabled;

        /// <summary>
        /// 守卫的单飞标志：0 = 空闲，1 = 有一轮正在探测。
        /// 盘忙时 <see cref="PhysicalDiskHandle.Probe"/> 可能变慢，而 Timer 仍每 2 秒回调一次；
        /// 不挡住重叠回调，句柄会越攥越多（甚至一直握着克隆盘），反过来卡住停止时的 iSCSI 登出。
        /// </summary>
        private int _sourceGuardBusy;

        // ===== 预热（W5）=====
        private long[] _preheatBlocks = Array.Empty<long>();
        private CancellationTokenSource? _preheatCts;
        private Task? _preheatTask;
        private int _preheatDone;
        private volatile bool _preheatActive;

        /// <summary>预热开始 / 进度 / 完成 / 取消的人类可读消息（UI 写主日志）。</summary>
        public event Action<string>? OnPreheatStatus;

        /// <summary>源盘属性 / 同签名盘复核周期；2 秒 ≤ 清单要求的 5 秒。</summary>
        private const int SourceGuardIntervalMs = 2000;

        private ISCSITarget? _target;
        private ISCSIServer? _server;
        // W8.1：并行外壳（ParallelTarget=true 时才创建；停止时用它把时延分解写进日志）
        private ScsiParallelTarget? _targetShim;
        private VirtualSCSITarget? _virtualTarget;
        private readonly object _lifecycleLock = new();
        private int _cleanupPending;

        /// <summary>
        /// W8.2-4（C-6）：用户点「跳过本轮（强制停止）」时置位；正常停止的安全门在轮次之间/静默
        /// 等待中检查它并尽快返回，让界面接着走 ForceStop。由界面在每次停止开始前重置。
        /// </summary>
        private volatile bool _skipStopRequested;

        /// <summary>写回日志重放/忽略或重放中途失败：停止时必须按脏账本落盘。</summary>
        private bool _journalDirtyLedgerRequired;
        private int _journalReplayedBlocks;
        private int _journalIgnoredBlocks;
        private long _journalReplayElapsedMs;

        /// <summary>本次启动从写回日志重放成功的块数（W8.2-1）。</summary>
        public int JournalReplayedBlocks => _journalReplayedBlocks;

        /// <summary>本次启动按用户二次确认忽略的写回日志块数（W8.2-1）。</summary>
        public int JournalIgnoredBlocks => _journalIgnoredBlocks;

        /// <summary>本次启动重放写回日志的耗时（毫秒，W8.2-1）。</summary>
        public long JournalReplayElapsedMs => _journalReplayElapsedMs;

        /// <summary>
        /// 关闭命令入口后，判定"是否还有在途命令"的等待上限（毫秒）。
        ///
        /// 它**只是一个判据**：等不到就落脏账本，然后继续等——真正的资源释放（④b/⑤）永远排在
        /// "真正空闲"之后，没有超时能越过它。见 docs/停机改造与占用查询_施工计划.md §4。
        /// </summary>
        private const int StopIdleProbeMs = 2000;

        /// <summary>
        /// 无限期等待在途命令时，每隔多久往诊断日志里写一行"仍在等待"。
        /// 只影响日志，不影响等待本身。
        /// </summary>
        private const int IdleLogIntervalMs = 60000;

        // ===== W8.0 停止安全门：摘设备之前先确认克隆卷"写空且静止"=====

        /// <summary>
        /// 单次 <c>FlushFileBuffers</c>（卷句柄）的等待上限（毫秒）。
        ///
        /// 30 秒是算出来的而不是拍的：极速模式的脏上限是 <c>min(物理内存/8, 2 GiB)</c>，最坏情况
        /// 2 GiB 积压要在机械盘上推完（≈150 MB/s）要十几秒，10 秒会把"正在正常刷"误判成失败。
        /// 超时**不是失败重试**，而是"无法确认"⇒ 拒绝停止（见 <see cref="VerifyCloneVolumesQuiet"/>）。
        /// </summary>
        private const int StopFlushBudgetMs = 30000;

        /// <summary>
        /// 刷写成功之后的"静默窗口"（毫秒）：这段时间内**还有写命令进来**就说明应用仍在写，
        /// 刷完的下一秒又会被写脏，不能摘设备。
        /// </summary>
        private const int StopQuietWindowMs = 600;

        /// <summary>刷写 + 静默窗口最多试几轮（持续写入时约 2 秒内出结论，再久也没意义）</summary>
        private const int StopFlushAttempts = 3;

        /// <summary>
        /// W8.2-4（B-1）：关机路径刷写预算默认值（毫秒）。由 2 s 放宽到 15 s，给机械盘一次真实
        /// 脏页积压留余量；可用 <see cref="DiskConfig.ShutdownFlushBudgetMs"/> 配置，夹到 [1 s, 60 s]。
        /// </summary>
        internal const int DefaultShutdownFlushBudgetMs = 15000;
        internal const int MinShutdownFlushBudgetMs = 1000;
        internal const int MaxShutdownFlushBudgetMs = 60000;

        /// <summary>把配置的关机刷写预算规整到安全范围（0/负数按默认 15 s）</summary>
        internal static int ClampShutdownFlushBudgetMs(int configuredMs)
        {
            int value = configuredMs <= 0 ? DefaultShutdownFlushBudgetMs : configuredMs;
            return Math.Clamp(value, MinShutdownFlushBudgetMs, MaxShutdownFlushBudgetMs);
        }

        /// <summary>当前配置生效的关机刷写预算（毫秒）</summary>
        public int EffectiveShutdownFlushBudgetMs => ClampShutdownFlushBudgetMs(_config.ShutdownFlushBudgetMs);

        /// <summary>
        /// 发起端：target 起来之后自动把盘挂回系统视野、停止时自动摘除（见 后续待办.md 待办 3）。
        /// 本程序同时是目标端与发起端，两条链各走各的（TalAloni 服务器 ↔ iscsidsc 客户端）。
        /// </summary>
        private readonly IscsiInitiator _initiator = new();

        public TargetService(DiskConfig config)
        {
            _config = config;
        }

        /// <summary>target 是否正在提供块设备</summary>
        public bool IsRunning => Volatile.Read(ref _server) != null;

        /// <summary>停服超时后仍有命令在途，后台持有资源直到命令退出；期间禁止重启或联机</summary>
        public bool IsStopping => Volatile.Read(ref _cleanupPending) != 0;

        /// <summary>上一次停止提交的账本类型（供界面在日志里写"干净 / 脏"）</summary>
        public LedgerCommit LastLedgerCommit { get; private set; }

        /// <summary>
        /// 上一次停止前"确认克隆卷已写空"花掉的毫秒数（0 = 本次没跑这道门：没有克隆盘 / 远程）。
        /// 只给界面写一行主日志用——停止偶尔会慢一两秒，用户应该看得到慢在哪。
        /// </summary>
        public long LastStopFlushMs { get; private set; }

        public DiskConfig Config => _config;

        /// <summary>当前块源的描述（未启动时为 null）</summary>
        public BlockSourceInfo? SourceInfo => _sourceInfo;

        /// <summary>当前本地目标盘的盘号（未启动时为 -1）。仅用于日志与提示文案</summary>
        public int LocalDiskNumber => _device?.DiskNumber ?? -1;

        /// <summary>监听端点文本（如 "127.0.0.1:3260"）</summary>
        public string ListenEndpoint => $"{_config.ListenAddress}:{_config.ListenPort}";

        /// <summary>缓存引擎（未启动时为 null；Inspector 要的统计走 <see cref="CreateSnapshot"/>）</summary>
        public CacheService? Cache => _cache;

        /// <summary>
        /// 发起程序登录成功（iSCSI 连接已建立）时触发，参数为发起程序名与它所在的端点。
        /// **在库的工作线程上抛出**——订阅方（UI）自行切回自己的线程。
        /// </summary>
        public event Action<string, string>? OnInitiatorConnected;

        /// <summary>
        /// 当前仍连着本 target 的 iSCSI 连接数：<c>0</c> = 没有发起程序挂着，<c>-1</c> = 查询失败（未知）。
        /// 库的公开 API 里没有会话查询（<c>SessionManager</c> 是 internal），所以判据取"本机监听端口上还有
        /// ESTABLISHED 的 TCP 连接"——它正是"上层还挂着这块盘"的信号，且不碰库的内部实现。
        /// **未知（-1）时调用方不应拒绝**：探不到不等于没人连着，否则会把用户卡死在停不下来的状态。
        /// </summary>
        public int GetActiveConnectionCount()
        {
            try
            {
                int count = 0;
                foreach (TcpConnectionInformation connection in
                         IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
                {
                    if (connection.State == TcpState.Established &&
                        connection.LocalEndPoint.Port == _config.ListenPort)
                    {
                        count++;
                    }
                }
                return count;
            }
            catch (Exception ex)
            {
                LogService.DebugFile(
                    $"iSCSI 目标：查询活动 TCP 连接失败（按“未知”处理，不拦停止）：{ex.Message}");
                return -1;
            }
        }

        /// <summary>
        /// 摘掉自动挂载的会话后，等那条 TCP 连接真正从 ESTABLISHED 列表里消失（最多约 2 秒）。
        /// 不等的话，紧接着的"有连接就拒绝停止"会把自己刚摘掉的那条又数进去，把用户卡住。
        /// 未知（-1）时直接返回——探不到不等于有人连着（口径同 <see cref="GetActiveConnectionCount"/>）。
        /// </summary>
        private void WaitForAutoConnectionGone()
        {
            for (int i = 0; i < 10; i++)
            {
                if (GetActiveConnectionCount() <= 0) return;
                Thread.Sleep(200);
            }
        }

        #region 启动与停止

        /// <summary>
        /// 【本地形态】启动。
        ///
        /// **预期内的失败通过返回值上报**（<see cref="EngineOutcome.Rejected"/>）：选错盘 / 参数不对。
        /// **"要不要清掉 / 要不要校验 L2 账本"一律不在这里判**——那全部由 UI 的启动前预检做完
        /// （`Form1.PrepareL2BeforeStart`），引擎只做加速，见 AGENTS.md §2.3 的职责边界。
        /// 异常只留给真出错（打开盘 / 建缓存 / 起 target 的意外），那时盘会恢复成打开前的样子。
        /// </summary>
        /// <param name="target">
        /// 用户刚刚在「选择硬盘」里选定的那块盘。**每次启动都要重新选**（见 后续待办.md 第一节的"选盘时机"）——
        /// 配置里只留一个"上次的选择"用于默认选中，绝不作为启动依据。
        /// </param>
        /// <param name="allowOnlineLedger">
        /// **仅当用户在预检里明确选了「无视风险启动」时为 true**：允许在"盘原本联机"时装载 L2 账本。
        /// 引擎不按设备类型自行放行，默认 false（见 AGENTS.md §2.3）。
        /// </param>
        public EngineResult Start(PhysicalDiskInfo target, bool allowOnlineLedger = false,
            bool ledgerTrustEstablished = false)
        {
            lock (_lifecycleLock)
            {
                EngineResult pending = EnsureCleanupComplete();
                if (!pending.Ok) return pending;
                return StartLocalCore(target, allowOnlineLedger, ledgerTrustEstablished);
            }
        }

        /// <summary>
        /// W6-3：掉电保护开启时，日志放在该盘 L2 缓存目录（<卷根>\FlyDisk.Cache\<身份散列>\wb.journal）。
        /// 没有 L2 卷就**不静默降级**：直接拒绝启动，让用户去「L2 管理」配置或取消掉电保护。
        /// </summary>
        private string? ResolveJournalPath(BlockSourceInfo info, CachePolicy policy, long identityHash)
        {
            if (!policy.JournalEnabled) return null;

            L2DiskConfig? entry = L2DiskConfig.Find(_config.L2Disks, _diskIdentity ?? string.Empty);
            if (entry == null || string.IsNullOrWhiteSpace(entry.CacheVolume))
            {
                throw new IOException(Locale.T("engine.journal.noVolume"));
            }

            long identity = entry.OwnerHash != 0 ? entry.OwnerHash : identityHash;
            string directory = SsdCacheService.GetDiskCacheDirectory(entry.CacheVolume, identity);
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                throw new IOException(Locale.T("engine.journal.dirFailed", directory, ex.Message), ex);
            }

            return Path.Combine(directory, WriteBackJournal.FileName);
        }

        /// <summary>
        /// W8.2-1：系统中是否有另一块同身份盘当前在线（会让写回日志重放不可证明）。
        /// 枚举失败按“无法证明”处理（返回 false，T6 仍会因 noProof 强警告）。
        /// </summary>
        private bool IsSameIdentityDiskOnline(BlockSourceInfo info)
        {
            try
            {
                long identity = SsdCacheService.ComputeIdentity(info);
                int selfDisk = _device?.DiskNumber ?? -1;
                foreach (PhysicalDiskInfo disk in PhysicalDiskHandle.Enumerate())
                {
                    if (!disk.IsOnline || disk.DiskNumber == selfDisk) continue;
                    BlockSourceInfo other = BlockSourceInfo.FromDisk(disk, false);
                    if (SsdCacheService.ComputeIdentity(other) == identity) return true;
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"写回日志预检：枚举同身份在线盘失败（按未证明处理）：{ex.Message}");
            }
            return false;
        }

        /// <summary>还在"停服收尾"里就不许启动（见 <see cref="IsStopping"/>）</summary>
        private EngineResult EnsureCleanupComplete()
        {
            return IsStopping ? EngineResult.Reject(Locale.T("engine.stop.pending")) : EngineResult.Success;
        }

        private EngineResult StartLocalCore(PhysicalDiskInfo target, bool allowOnlineLedger = false,
            bool ledgerTrustEstablished = false)
        {
            if (IsRunning) return EngineResult.Success;

            // 校验不通过（选错盘 / 参数不对）⇒ 直接把结果返回给 UI。
            // **此刻还没脱机**，所以用户中止时系统状态一点没动。
            _diskIdentity = PhysicalDiskHandle.DescribeIdentity(target);
            EngineResult rejected = Validate(target);
            if (!rejected.Ok) return rejected;

            // 诊断开关（逐笔高频痕迹是否落盘）必须在引擎起来之前设定
            LogService.TraceFileLoggingEnabled = _config.TraceFileLogging;

            // 走到这里才动系统状态：脱机 + 独占打开
            PhysicalDiskHandle device = PhysicalDiskHandle.Open(target.DiskNumber);
            _device = device;   // 先登记：异常路径上 StopCore 要靠它把盘恢复原状

            // 会话起点读一次 SMART（此时盘已脱机、没有别人能写它）；停服时再读一次做活性对账
            _sourceCountersAtStart = device.TryReadSmartCounters(out SmartCounterSnapshot startCounters)
                ? startCounters
                : default;
            try
            {
                BlockGeometry geometry = _geometry ?? BlockGeometry.Minimal(target.BytesPerSector, target.SizeBytes);
                LogService.DebugFileSession($"启动：磁盘 {target.DiskNumber}（{target.Model}），" +
                                            $"原状态 {(target.IsOnline ? "联机" : "脱机（接管）")}，" +
                                            $"扇区 {target.BytesPerSector} B × {geometry.SectorsPerBlock} = {geometry.BlockSize} B/块" +
                                            $"（Slab {geometry.SlabBytes / 1024} KiB / {geometry.SlotsPerSlab} 槽）");

                EngineResult result = RunWithSource(device,
                    device.ToBlockSourceInfo(allowOnlineLedger, ledgerTrustEstablished));
                if (result.Ok)
                {
                    StartSourceGuard();
                    StartPreheat();
                }
                return result;
            }
            catch (IscsiCloneCheckException)
            {
                // 克隆盘类失败**刻意让源盘保持脱机**：整套重试只有"从脱机状态起步"才能绕开
                // Windows 的"冗余路径"判定（见 TODO 的排障记录）。若恢复成联机再重试，等于原地重来一次。
                //
                // **必须先把刚建立的发起端会话摘掉**：整套重试会 new 一个 TargetService，新实例
                // 没有旧实例的 _hasSession，无法替它登出；旧会话留着会让下一次 Login 直接返回
                // ISDSC_TARGET_ALREADY_LOGGED_IN (0xEFFF003F)。这里 target 还没停，登出通常能成功。
                DisconnectInitiatorWithRetry();
                WaitForAutoConnectionGone();
                StopCore(restoreDeviceState: false);
                throw;
            }
            catch
            {
                // 走到这里的才是**真异常**（打开盘 / 建缓存 / 起 target / 自动登录的意外）：
                // 把刚开出来的东西全退回，并把盘恢复成打开前的样子（不把用户的盘留在"看不见"的状态）
                StopCore(restoreDeviceState: true);
                throw;
            }
        }

        /// <summary>W8.2-10（C-1）：预热退化上限 = min(maxBlocks, L1 槽数/4)；无硬上限时用 maxBlocks。</summary>
        internal static int ComputePreheatLimit(long l1HardCapBytes, int blockSize, int maxBlocks = 1 << 20)
        {
            if (l1HardCapBytes <= 0 || blockSize <= 0) return maxBlocks;
            long slots = l1HardCapBytes / blockSize;
            return (int)Math.Max(1, Math.Min(maxBlocks, slots / 4));
        }

        /// <summary>启动：建缓存 → 建 LUN 后端 → 起 target。它不碰块源的打开与关闭</summary>
        private EngineResult RunWithSource(IBlockSource source, BlockSourceInfo info)
        {
            _sourceInfo = info;
            _journalDirtyLedgerRequired = false;
            _journalReplayedBlocks = 0;
            _journalIgnoredBlocks = 0;
            _journalReplayElapsedMs = 0;

            BlockGeometry geometry = _geometry ?? BlockGeometry.Minimal(info.BytesPerSector, info.SizeBytes);
            _geometry = geometry;

            // 策略由 Form1.BuildSessionConfig 按盘解析一次；TargetService 只消费，不再解释模式字符串。
            // 直接构造 TargetService 的路径（测试）没有 RuntimePolicy 时回落到安全模式。
            CachePolicy policy = _config.RuntimePolicy ?? CachePolicy.For(null, _config);
            long identityHash = SsdCacheService.ComputeIdentity(info);

            // W8.2-1：写回日志是启动链的显式步骤（脱机独占打开之后、L1/L2 初始化之前）；
            // **不依赖本次是否启用 L2 / 是否极速 / 本次盘是否脱机**。无用户明确选择时 fail-closed。
            List<BlockRange> replayRanges;
            try
            {
                JournalStartupResult journalStartup = JournalStartup.Prepare(
                    _config, source, info, geometry, _diskIdentity, IsSameIdentityDiskOnline(info));
                replayRanges = journalStartup.InvalidationRanges;
                _journalReplayedBlocks = journalStartup.ReplayedBlocks;
                _journalIgnoredBlocks = journalStartup.IgnoredBlocks;
                _journalReplayElapsedMs = journalStartup.ReplayElapsedMs;
                if (journalStartup.DirtyLedgerRequired) _journalDirtyLedgerRequired = true;
            }
            catch
            {
                // 重放可能已经写了一部分源盘（或刚写前失败）；交由调用方清理并按脏账本处理。
                _journalDirtyLedgerRequired = true;
                throw;
            }

            _cache = new CacheService(_config, info, geometry, policy, replayRanges);
            string? journalPath = ResolveJournalPath(info, policy, identityHash);

            // W8.1：读路径拆不拆、源盘能并发几个，一次算清交给 LUN 后端。
            // 0 = 不拆（走 W7 的整条持锁串行读）；块源自己声明能并发几个是硬上限（远程 / 同步句柄都是 1）。
            int parallelSourceIo = 0;
            if (_config.ParallelTarget)
            {
                parallelSourceIo = Math.Max(1, Math.Min(_config.ParallelIo, source.MaxConcurrentIo));
                LogService.DebugFile($"[W8.1] 读路径三分相已启用：源盘并发 {parallelSourceIo}" +
                                     $"（配置 {_config.ParallelIo}，块源上限 {source.MaxConcurrentIo}）");
            }

            try
            {
                _disk = new CachedPhysicalDisk(source, _cache, geometry.BlockSize, policy, journalPath,
                    parallelSourceIo, identityHash, _journalReplayedBlocks, _journalDirtyLedgerRequired);
                _disk.OnWriteBackDegraded += reason => OnWriteBackDegraded?.Invoke(reason);
            }
            catch
            {
                // 日志重放/忽略已经影响源盘或缓存：停止时按脏账本。
                if (journalPath != null || _journalDirtyLedgerRequired) _journalDirtyLedgerRequired = true;
                throw;
            }
            // 候选必须在 target 接受命令之前收集：SsdCacheService 直接读槽数组，不是线程安全的。
            const int MaxPreheatBlocks = 1 << 20;
            int l1SlotCap = ComputePreheatLimit(_cache.L1HardCapBytes, geometry.BlockSize, MaxPreheatBlocks);
            _preheatBlocks = policy.PreheatEnabled ? _cache.CollectPreheatCandidates(2) : Array.Empty<long>();
            if (policy.PreheatEnabled && _preheatBlocks.Length == 0)
            {
                // W8.2-10（C-1）：优先退到 freq≥1；仍为空才考虑全部块，且上限按 L1 容量的 1/4，
                // 避免新 L2 把上百万块顺序灌进 L1、把真正的热块全挤掉。
                _preheatBlocks = _cache.CollectPreheatCandidates(1);
                if (_preheatBlocks.Length == 0)
                {
                    _preheatBlocks = _cache.CollectPreheatCandidates(0);
                    if (_preheatBlocks.Length > 0)
                    {
                        LogService.DebugFile(
                            $"预热：没有 freq≥2/1 的候选，退化为全部已填充块（按 L1 容量截断上限 {l1SlotCap} 块）");
                    }
                }
                else
                {
                    LogService.DebugFile($"预热：没有 freq≥2 的候选，优先使用 freq≥1 的 {_preheatBlocks.Length} 块");
                }
            }
            if (_preheatBlocks.Length > l1SlotCap)
            {
                Array.Resize(ref _preheatBlocks, l1SlotCap);
                LogService.DebugFile($"预热：候选超过上限 {l1SlotCap} 块（L1 容量的 1/4），按 LBA 截断");
            }

            // W6-2（P3）：极速模式写回时向 Windows 报告 WCE=1；安全模式仍是写透传（WCE=0）。
            // ⚠ 必须设在**内层** VirtualSCSITarget 上：ISCSITarget.WriteCacheEnabled 的 setter 只认
            //    VirtualSCSITarget，外面包了 ScsiParallelTarget 以后它会静默变成空操作——那等于
            //    我们做 RAM 写回、却告诉 Windows"没有写缓存"，FLUSH 就不再被当回事（丢数据级别）。
            bool writeBack = _config.RuntimePolicy?.Write == WritePolicy.Deferred;
            VirtualSCSITarget virtualTarget = new VirtualSCSITarget(new List<Disk> { _disk });
            virtualTarget.WriteCacheEnabled = writeBack;
            _virtualTarget = virtualTarget;

            // W8.1：并行外壳默认关闭。P0 阶段它与库的 SCSITarget 同构（单 worker、严格 FIFO），
            // 只多记"排队等了多久 / 执行花了多久"；命令类型分流、读路径出锁都留给 P1/P2。
            ScsiParallelTarget? parallelShim = null;
            SCSITargetInterface scsiTarget = virtualTarget;
            if (_config.ParallelTarget)
            {
                int readWorkers = Math.Clamp(_config.ParallelWorkers, 1, 16);
                parallelShim = new ScsiParallelTarget(virtualTarget, readWorkers);
                scsiTarget = parallelShim;
                LogService.DebugFile($"[W8.1] 并行目标已启用：读 worker {readWorkers}（其余命令仍单线程 FIFO）");
            }

            var target = new ISCSITarget(_config.TargetIqn, scsiTarget);
            target.WriteCacheEnabled = writeBack;
            target.OnStandardInquiry += Target_OnStandardInquiry;
            target.OnUnitSerialNumberInquiry += Target_OnUnitSerialNumberInquiry;
            target.OnAuthorizationRequest += Target_OnAuthorizationRequest;
            target.OnSessionTermination += Target_OnSessionTermination;

            var server = new ISCSIServer();
            // 先登记所有者：Start 部分成功后抛异常时，StopCore 也能关闭监听器。
            _target = target;
            _targetShim = parallelShim;
            _server = server;
            server.OnLogEntry += Server_OnLogEntry;
            server.AddTarget(target);

            // 基线必须在 listen **之前**取：手动挂载是用户点了 iSCSI 发起程序就可能立刻连上的，
            // 若在 Start 之后再扫描，极短窗口内的登录会看到 _manualDisksBeforeMount == null 而漏检。
            HashSet<int> disksBeforeMount = CaptureDisksBeforeMount(info);

            server.Start(new IPEndPoint(IPAddress.Parse(_config.ListenAddress), _config.ListenPort));

            // 目标已经 listen，立刻用发起端 API 把它挂回系统视野（"目标启动成功即自动挂载"）。
            // **登录失败 = 启动失败**（不可恢复）：盘已经脱机、缓存也已经建好，但 Windows 里看不到它，
            // 继续下去只会得到"加速了却用不了"。抛异常交给调用方整批终止，并把盘恢复成打开前的样子；
            // 引导用户到设置里关掉「启用自动 iSCSI 登录」后手动挂载。
            // 回环：目标端与发起端都在本机，门户就是本机监听地址。
            // 诊断基线（见 TraceSourceDiskAttributes）：登录前先复核一次源盘属性，此刻它理应仍是脱机。
            // 建立基线后，后续每次复核仅在读数**变化**时才落日志。
            _lastSourceOffline = null;
            _lastSourceReadOnly = null;
            TraceSourceDiskAttributes();

            // 登录前系统视野的基线已在 listen 之前取好（见上）；这里只复位手动模式状态。
            _manualDisksBeforeMount = null;
            Interlocked.Exchange(ref _manualCloneCheckStarted, 0);

            // 自动登录可以关闭（设置里「启用自动 iSCSI 登录」）：关闭时 target 照常 listen，
            // 由用户到「iSCSI 发起程序」里手动挂载；挂载成功后同样要检查克隆盘是否被系统判为冗余路径。
            if (_config.EnableAutoIscsiLogin)
            {
                bool mounted = _initiator.Connect(_config.TargetIqn, _config.ListenAddress, _config.ListenPort,
                    out string mountError);
                if (!mounted)
                {
                    throw new IscsiAutoLoginException(
                        Locale.T("engine.start.autoLoginFailed", mountError, _config.TargetIqn, ListenEndpoint));
                }

                // 登录完成后立刻复核：克隆盘从这一刻起进入系统视野；源盘的脱机若被系统回滚成联机，
                // 这里（以及运行期随每秒快照的复核）会记下「脱机 是→否」的变化，作为"倒置"的现场证据。
                TraceSourceDiskAttributes();

                // 克隆盘进系统视野后检查它有没有被系统保持脱机 / 只读（"被判为源盘的冗余路径"就是这种表现）。
                // **不通过就抛专用异常** ⇒ 调用方整批终止（这是"加速完了盘却用不了"唯一的自动发现点）。
                string? cloneProblem = CheckCloneDisk(disksBeforeMount);
                if (cloneProblem != null) throw new IscsiCloneCheckException(cloneProblem);
            }
            else
            {
                _manualDisksBeforeMount = disksBeforeMount;
                LogService.DebugFile("自动 iSCSI 登录已关闭（由用户手动挂载；登录后会在 OnAuthorizationRequest 里检查克隆盘）");
            }

            return EngineResult.Success;
        }

        /// <summary>
        /// 停止：**先确认克隆卷真的写完了**（W8.0）→ 再确认**没有发起程序还连着**（有则拒绝，且不动任何状态）
        /// → target 下线 → 等在途命令结束 → 冻结并落盘 L2 账本 → 关句柄。
        /// **盘保持脱机**（盘归本程序管）：想拿回原来的盘符要再启动本程序连接 iSCSI，
        /// 或调 <see cref="TryReonlineDisk"/>，或用「磁盘管理 → 联机」
        /// （后两者会让跨重启的 L2 缓存被判为过期而作废）。
        /// </summary>
        /// <param name="verifyVolumes">
        /// 是否先跑 **W8.0 停止安全门**（刷写克隆卷 + 静默窗口）。默认开。
        /// **只有"启动失败后的清理"会传 false**（<c>Form1.StopStartedAsync</c>）：那时用户还没开始用这块盘，
        /// 而清理绝不能被"卷上有人在写"挡住——否则"全成或全不成"会退化成"停不下来"。
        /// </param>
        /// <returns>成功返回 <see cref="EngineResult.Success"/>；被拒（例如还有别的 iSCSI 连接挂着）
        /// 返回 <see cref="EngineResult.Rejected"/>——**不再用异常表示"拒绝"**，好让调试器不被预期结果打断</returns>
        public EngineResult Stop(bool verifyVolumes = true, Func<DrainResult, int>? drainPrompt = null,
            Action<StopProgress>? onProgress = null)
        {
            lock (_lifecycleLock) return StopRunningCore(verifyVolumes, drainPrompt, onProgress);
        }

        /// <summary>W8.2-4（C-6）：请求跳过当前正常停止（安全门等待中尽快返回）；界面随后走 ForceStop。</summary>
        public void RequestSkipStop() => _skipStopRequested = true;

        /// <summary>W8.2-4（C-6）：重置跳过标志（每次停止开始前由界面调用）。</summary>
        public void ResetSkipStop() => _skipStopRequested = false;

        /// <summary>
        /// 摘除自动挂载会话；失败时重试，共 3 次，时间点 <b>0s / 0.5s / 1s</b>。
        ///
        /// 只在**正常停止**用：关机路径（<see cref="StopForShutdownCore"/>）仍只试一次，
        /// 避免拖慢关机。3 次都失败时保持原行为——后续的连接守卫会拒绝停止。
        /// </summary>
        /// <returns>是否已把自动挂载的会话摘掉（<c>false</c> = 三次都失败）</returns>
        private bool DisconnectInitiatorWithRetry()
        {
            const int attempts = 3;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (_skipStopRequested) return false;
                if (attempt > 0) Thread.Sleep(500);
                if (_initiator.Disconnect()) return true;
                LogService.DebugFile($"停止加速：iSCSI 会话登出失败（第 {attempt + 1}/{attempts} 次）");
            }
            return false;
        }

        private EngineResult StopRunningCore(bool verifyVolumes, Func<DrainResult, int>? drainPrompt = null,
            Action<StopProgress>? onProgress = null)
        {
            if (!IsRunning) return EngineResult.Success;

            void Report(StopPhase phase, int round = 0, int total = 0) =>
                onProgress?.Invoke(new StopProgress(phase, round, total));

            // 停止前再复核一次源盘属性：把「按停止这一刻源盘到底是什么状态」钉进诊断时间线。
            TraceSourceDiskAttributes();

            // 每次停止都从 0 起算：这一步没跑（清理路径 / 没有克隆盘）时界面不该报一个上次留下的耗时。
            LastStopFlushMs = 0;

            // ⓪′ 【W8.0 停止安全门】**必须在登出之前**：登出 iSCSI 会话就等于把设备从设备栈里摘掉，
            //     而 Windows 对克隆盘那份 NTFS 缓存（还没下发的脏页）只有我们主动刷才会写下去；
            //     摘完再判空闲永远来不及——2026-12-07 的「磁盘被意外移除 + $Mft 延迟写入失败」就是这么来的。
            //     这一步失败时**一个字节都没动**：target 还在、会话还在、盘还挂着。
            if (verifyVolumes)
            {
                if (_skipStopRequested)
                    return EngineResult.RejectStop(StopFailureKind.VolumeBusy,
                        Locale.T("stop.fail.skipRequested"), 0, 0);
                Report(StopPhase.CheckingVolumes, 1, StopFlushAttempts);
                if (!VerifyCloneVolumesQuiet(out string volumeProblem, onProgress))
                {
                    LogService.DebugFile($"停止加速：克隆卷尚未写空或无法确认，拒绝停止（{volumeProblem}）");
                    return EngineResult.RejectStop(StopFailureKind.VolumeBusy, volumeProblem, 0, 0);
                }
            }

            // ⓪ 先摘掉**本程序自己**自动挂载的那条会话（"停止加速即摘除"）。不摘的话，下面
            //    "有连接就拒绝停止"会把它数进去，用户就永远停不下来了；而且它正是"上层文件系统
            //    还挂着这块盘"本身，登出会让设备从设备栈安全移除，盘自然消失。
            //    摘完等 TCP 连接真正从 ESTABLISHED 列表里消失，再判有没有**别的**连接。
            //    登出失败时按 0s / 0.5s / 1s 重试 3 次（登出失败通常是设备暂时还被占用）。
            Report(StopPhase.LoggingOut);
            if (_skipStopRequested)
                return EngineResult.RejectStop(StopFailureKind.VolumeBusy,
                    Locale.T("stop.fail.skipRequested"), 0, 0);
            bool logoutOk = DisconnectInitiatorWithRetry();
            if (_skipStopRequested)
                return EngineResult.RejectStop(StopFailureKind.VolumeBusy,
                    Locale.T("stop.fail.skipRequested"), 0, 0);
            WaitForAutoConnectionGone();

            // 拒绝的理由：停止会把盘从**正在使用它的文件系统**脚下抽走（target 下线 + 关句柄 + 盘保持脱机），
            // 挂在 iSCSI 上的 NTFS 会当场收到介质错误——这跟运行中拔盘是同一件事。
            // （走到这里时上面那条自动连接已摘除，剩下的都是用户手动挂的"额外"连接。）
            int connections = GetActiveConnectionCount();
            if (connections > 0)
            {
                // 两种截然不同的原因，界面要分开说：
                // ① 本程序自己的会话登不出去（设备还被占用）——带登出返回码；
                // ② 另有发起程序挂着这块盘（用户手动挂的）——带连接数。
                return logoutOk
                    ? EngineResult.RejectStop(StopFailureKind.ExternalConnections,
                        Locale.T("stop.fail.connections"), connections, 0)
                    : EngineResult.RejectStop(StopFailureKind.InitiatorLogoutFailed,
                        Locale.T("stop.fail.logout"), connections, _initiator.LastLogoutRc);
            }

            // **关闭入口之前**先确认没有在途命令：不空闲就直接判失败。
            // 此刻 Close() 还没调用，盘与缓存都保持原样——"停止失败 = 什么都没动"才成立。
            Report(StopPhase.WaitingForIdle);
            if (_disk != null && !_disk.WaitForIdle(StopIdleProbeMs))
            {
                return EngineResult.RejectStop(StopFailureKind.InFlightBusy,
                    Locale.T("stop.fail.inflight"), connections, 0);
            }

            Report(StopPhase.Draining);
            DrainResult? drain = StopCore(restoreDeviceState: false, drainPrompt: drainPrompt);
            return EngineResult.SuccessWithDrain(drain);
        }

        /// <summary>
        /// 【W8.0 停止安全门】确认克隆盘上的卷"写空且静止"。
        ///
        /// 判据分两段，缺一不可：
        /// ① **刷写**——对克隆盘每个卷的句柄刷一遍（<see cref="CloneVolumeFlush"/>，内部是 <c>FlushFileBuffers</c>），
        ///    把 NTFS 压在系统缓存里、还没下发的脏页真正写进盘。刷完数据才"在盘上"；
        /// ② **静默窗口**——刷写只代表某一刻写完了，应用下一秒还能继续写。用本会话的
        ///    <see cref="CachedPhysicalDisk.WriteSectorsTotal"/> 看 <see cref="StopQuietWindowMs"/> 内
        ///    还有没有写命令进来；有就重刷，最多 <see cref="StopFlushAttempts"/> 轮。
        ///
        /// **拒绝的方向是刻意的**：拿不到句柄 / 刷写失败 / 超时 / 一直都在写 ⇒ 拒绝停止，**一个字节都不动**
        /// （target、会话、盘全保持原样）。用户此刻的安全出口只有"等写盘的程序停下来"；
        /// 确实要立刻摘盘就走分支框的「强制停止」，那条路会明确警告并落脏账本。
        /// 反过来把"做不到"当"没事"处理，正是 2026-12-07 卷损坏的成因。
        ///
        /// ⚠ 本方法跑在 <c>Task.Run</c> 的线程池线程上（启停已移到后台），可以安全 <see cref="Thread.Sleep"/>。
        /// </summary>
        /// <param name="problem">被拒时已本地化的原因（界面直接展示）</param>
        /// <returns>true = 可以安全摘盘</returns>
        private bool VerifyCloneVolumesQuiet(out string problem, Action<StopProgress>? onProgress = null)
        {
            problem = string.Empty;
            LastStopFlushMs = 0;

            int[] cloneDisks = _cloneDiskNumbers.ToArray();
            if (cloneDisks.Length == 0)
            {
                // 手动挂载模式下用户可能根本没连上来；没有克隆盘时也没有文件系统缓存可丢。
                return true;
            }

            long lastDeltaSectors = 0;
            for (int attempt = 1; attempt <= StopFlushAttempts; attempt++)
            {
                if (_skipStopRequested)
                {
                    problem = Locale.T("stop.fail.skipRequested");
                    return false;
                }
                onProgress?.Invoke(new StopProgress(StopPhase.CheckingVolumes, attempt, StopFlushAttempts));
                bool quiet = true;
                foreach (int diskNumber in cloneDisks)
                {
                    if (_skipStopRequested)
                    {
                        problem = Locale.T("stop.fail.skipRequested");
                        return false;
                    }
                    if (!TryProbeCloneDisk(diskNumber)) continue;

                    CloneVolumeFlushResult flush = CloneVolumeFlush.FlushDisk(diskNumber, StopFlushBudgetMs);
                    LastStopFlushMs += flush.ElapsedMs;
                    if (_skipStopRequested)
                    {
                        problem = Locale.T("stop.fail.skipRequested");
                        return false;
                    }

                    if (flush.Kind != CloneVolumeFlushKind.Ok && flush.Kind != CloneVolumeFlushKind.NoVolume)
                    {
                        // 句柄打不开 / 刷写失败 / 超时 / 上一轮还没退出：重试解决不了，直接拒绝。
                        problem = flush.Detail;
                        return false;
                    }

                    if (flush.Kind == CloneVolumeFlushKind.NoVolume) continue;   // 没有卷 ⇒ 没有缓存可丢

                    long before = _disk?.WriteSectorsTotal ?? 0;
                    // C-6：静默窗口按 50 ms 分片等待，用户点「跳过本轮」时尽快退出，不必等满整窗。
                    for (int waited = 0; waited < StopQuietWindowMs && !_skipStopRequested; waited += 50)
                        Thread.Sleep(Math.Min(50, StopQuietWindowMs - waited));
                    if (_skipStopRequested)
                    {
                        problem = Locale.T("stop.fail.skipRequested");
                        return false;
                    }
                    long after = _disk?.WriteSectorsTotal ?? 0;
                    long delta = after - before;
                    bool idle = _disk == null || _disk.IsIdle;

                    if (CloneVolumeStopGate.IsQuiet(flush.Kind, delta, idle))
                    {
                        LogService.DebugFile($"停止前确认：磁盘 {diskNumber} 的卷已写空，" +
                                             $"{StopQuietWindowMs} 毫秒内没有新写入");
                        continue;
                    }

                    quiet = false;
                    lastDeltaSectors = delta;
                    LogService.DebugFile($"停止前确认：磁盘 {diskNumber} 仍在写" +
                                         $"（{StopQuietWindowMs} 毫秒内 {delta} 扇区，在途命令={(idle ? "无" : "有")}），" +
                                         $"第 {attempt}/{StopFlushAttempts} 轮");
                }

                if (!quiet) continue;

                // 静默窗口通过后再**补刷一次**，然后立刻返回（紧接着调用方就登出）：
                // ① 把窗口期间可能积下的少量脏页推下去；② 让"最后一次刷写"紧贴摘盘，
                // 把"刷完又被写脏"的空档从"窗口 + 登出"缩到只有几毫秒。
                foreach (int diskNumber in cloneDisks)
                {
                    if (_skipStopRequested)
                    {
                        problem = Locale.T("stop.fail.skipRequested");
                        return false;
                    }
                    if (!TryProbeCloneDisk(diskNumber)) continue;

                    CloneVolumeFlushResult last = CloneVolumeFlush.FlushDisk(diskNumber, StopFlushBudgetMs);
                    LastStopFlushMs += last.ElapsedMs;
                    if (last.Kind != CloneVolumeFlushKind.Ok && last.Kind != CloneVolumeFlushKind.NoVolume)
                    {
                        problem = last.Detail;
                        return false;
                    }
                }

                LogService.DebugFile($"停止前确认：克隆卷已写空并补刷一次（共 {LastStopFlushMs} 毫秒），" +
                                     $"进入摘盘流程");
                return true;
            }

            int bytesPerSector = _disk?.BytesPerSector ?? 512;
            double mbPerSecond = lastDeltaSectors * bytesPerSector / (StopQuietWindowMs / 1000.0) / 1000000.0;
            problem = Locale.T("stop.fail.volumeStillWriting", StopQuietWindowMs / 1000.0,
                mbPerSecond.ToString("F1"));
            return false;
        }

        /// <summary>
        /// 停机前确认克隆盘还在系统里。盘号会因拔插 / 会话变化被别的盘复用，
        /// 绝不能因为一个过期的盘号去刷**别人的卷**（刷写本身无害，但会让停止无缘无故变慢或被拒）。
        /// 探测失败就跳过这块盘：盘都不在了，也就没有"它的卷"要刷。
        /// </summary>
        private static bool TryProbeCloneDisk(int diskNumber)
        {
            try
            {
                PhysicalDiskInfo info = PhysicalDiskHandle.Probe(diskNumber, logDetails: false);
                LogService.DebugFile($"停止前确认：克隆盘 {diskNumber} 在系统里（{info.Model}，" +
                                     $"{info.SizeBytes / 1024 / 1024 / 1024} GiB，联机={(info.IsOnline ? "是" : "否")}）");
                return true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"停止前确认：克隆盘 {diskNumber} 探测失败，跳过刷写（{ex.Message}）");
                return false;
            }
        }

        /// <summary>
        /// 关机路径的**尽力**刷写：不拒绝、不重试，只把"刷干净了没有"如实报给调用方。
        /// 刷不干净不算错误（关机不能因为一块盘卡住就不走），代价是账本按脏提交。
        /// </summary>
        private bool FlushCloneVolumesForShutdown()
        {
            try
            {
                int budgetMs = EffectiveShutdownFlushBudgetMs;
                bool allFlushed = true;
                foreach (int diskNumber in _cloneDiskNumbers.ToArray())
                {
                    if (!TryProbeCloneDisk(diskNumber)) continue;

                    // B-1：预算放宽到默认 15 s，并等刷写线程真正退出后再返回，
                    // 避免随后拆 target 时还有线程握着克隆卷句柄。
                    CloneVolumeFlushResult flush = CloneVolumeFlush.FlushDisk(diskNumber, budgetMs,
                        waitForThreadExit: true);
                    if (flush.Kind == CloneVolumeFlushKind.Ok || flush.Kind == CloneVolumeFlushKind.NoVolume) continue;

                    allFlushed = false;
                    LogService.DebugFile($"关机停止：克隆盘 {diskNumber} 没能刷空（{flush.Kind}，预算 {budgetMs} ms）：{flush.Detail}");
                }
                return allFlushed;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"关机停止：刷写克隆卷时异常（继续收尾）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// **关机 / 重启 / 注销**时的有序收尾（由界面层在 <c>CloseReason.WindowsShutDown</c> 分支调用）。
        ///
        /// 与 <see cref="Stop"/> 的区别有两处：① 这里**不做"有连接就拒绝停止"的守卫**；② 克隆卷只**尽力**刷写
        /// （<see cref="EffectiveShutdownFlushBudgetMs"/> 预算、失败不拒绝），刷不干净就按脏账本落盘（W8.0）。理由是——关机时
        /// L2 账本应尽量落盘，但前提是缓存表已经静止；因此即便发起程序登不出去，
        /// 也中止 iSCSI 服务、掐断会话。若在途 IO 未能结束则跳过提交，让下次启动要求校验。
        ///
        /// 代价（已知且接受）：那块盘会在关机流程里被"意外移除"，挂着的 NTFS 可能丢掉尚未下发的写。
        /// 依据是：Windows 本来就会在关机时拆掉这块盘，这里只是把这一刻提前；而运行中点「停止加速」
        /// 绝不能这么干（那是用户操作、盘还要继续用）——两处口径刻意不同，见 <see cref="Stop"/>。
        ///
        /// **绝不外抛**：抛出去会被 <c>Application.ThreadException</c> 兜住并弹窗，反而卡住关机。
        /// </summary>
        /// <returns>是否完成了收尾（<c>false</c> = 收尾过程出错，进程照常退出）</returns>
        public bool TryStopForShutdown()
        {
            lock (_lifecycleLock) return StopForShutdownCore();
        }

        private bool StopForShutdownCore()
        {
            if (!IsRunning) return !IsStopping;

            try
            {
                // ⓪′ 【W8.0】关机前**尽力**把克隆卷刷空：设备还在，刷得动，能少一次"关机把卷硬摘掉"。
                //    这一步不拒绝、不抛出：关机不能因为一块盘不肯闲着就不走。刷不干净就按脏账本落盘。
                bool volumesFlushed = FlushCloneVolumesForShutdown();

                // 先按正常路径摘一次自动挂载的会话（登不出去也不影响后面）。结果只用于日志区分。
                _initiator.Disconnect();
                bool orderlyUnmount = !_initiator.IsMounted;

                // 无论摘没摘干净，都走完整收尾：停 target（中止服务、掐断所有会话）→ 关 LUN 后端 →
                // 判空闲（超时落脏账本）→ 等真正空闲 → 释放 → 关句柄（盘保持脱机）。
                StopCore(restoreDeviceState: false, forceDirtyLedger: !volumesFlushed);

                LogService.DebugFile(orderlyUnmount
                    ? $"shutdown stop: orderly stop done; ledger={LastLedgerCommit}"
                    : $"shutdown stop: forced stop (initiator logout failed); ledger={LastLedgerCommit}");
                return true;
            }
            catch (Exception ex)
            {
                // 关机路径**绝不外抛**：异常会被 ThreadException 兜住并弹窗，从而卡住关机。
                LogService.DebugFile($"shutdown stop failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 【强制停止】不管前端、不看连接，直接掐断并收尾。
        ///
        /// 与 <see cref="Stop"/> 的差别：不做**卷刷写门**、不做连接守卫、不做空闲预检。
        ///
        /// **账本一律按脏提交**（W8.0）：它跳过了一切"等写完"的判断，Windows 侧可能有尚未下发的写丢失
        /// （等价于拔 U 盘），这时若还落一份"可信"账本，下次启动就会带着不确定的 L2 内容往上跑。
        /// 源盘始终在本程序独占手里、写路径是写透传，所以**源盘自身**不会因此与 L2 失配；脏账本防的是
        /// "克隆卷上丢了几个文件系统的写"这种不确定状态。
        /// **完成后盘保持脱机，不自动联机**。
        /// </summary>
        public EngineResult ForceStop()
        {
            lock (_lifecycleLock) return ForceStopCore();
        }

        private EngineResult ForceStopCore()
        {
            if (!IsRunning) return EngineResult.Success;

            TraceSourceDiskAttributes();

            // 【W8.0】**强制停止一律落脏账本**：它跳过连接守卫与空闲预检，还可能丢下尚未写盘的缓存数据。
            // 即便某一瞬间"看着空闲"，也不能把 L2 标成可信——下次启动多校验一次，好过带着不确定性往上叠。
            DrainResult? drain = StopCore(restoreDeviceState: false, forceDirtyLedger: true);

            // ⑥ 登出 / 撤门户：尽力而为，放到后台，失败只落诊断日志（不阻塞停止返回）
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { _initiator.Disconnect(); }
                catch (Exception ex) { LogService.DebugFile($"强制停止：后台摘除 iSCSI 会话失败：{ex.Message}"); }
            });

            return EngineResult.SuccessWithDrain(drain);
        }

        /// <summary>
        /// 展示用：用本会话已持有的独占句柄读一次源盘 SMART 原始页。
        ///
        /// **只读、不改盘、不参与 L2 账本判据**（判据只认 <see cref="SmartCounterReader"/> 的 0xF1 计数）。
        /// 主页温度卡片每 10 秒调一次；读不到（USB 桥不转发 SMART 等）返回 false，调用方显示"不可读"。
        /// </summary>
        public bool TryReadSmartPage(out byte[] page)
        {
            page = Array.Empty<byte>();
            PhysicalDiskHandle? device = _device;
            return device != null && device.TryReadSmartPage(out page);
        }

        /// <summary>
        /// 把**用户选定的那块本地盘**重新联机（等价于「磁盘管理 → 联机」），让它的卷与源盘符回到系统视野。
        ///
        /// 入参由界面给出——「重新联机源盘」菜单项复用了选盘对话框，只列脱机盘（见 后续待办.md 第十二节），
        /// 所以这里不再需要"记住上次用过的盘号"。
        ///
        /// **刻意不做成"停止即联机"**：停止后保持脱机是既定口径（盘归本程序管 ⇒ 跨重启的 L2 账本才敢直接采信），
        /// 所以联机是一个**用户显式触发**的独立动作（见 <see cref="PhysicalDiskHandle.TryOnline"/>）。
        ///
        /// 联机后那份跨重启的 L2 账本会自动作废：下次启动 <see cref="PhysicalDiskHandle.Probe"/> 会读到该盘已联机
        /// （<c>WasOnline = true</c>）⇒ <c>BlockSourceInfo.FromDisk</c> 标脏 ⇒ SsdCacheService 判其过期、要求校验。
        /// **热插拔盘例外**：预检会多给一个「无视风险启动」，用户选了才放行（见 <see cref="BlockSourceInfo.AllowOnlineLedger"/>），
        /// 所以对它们"联机"不必然等于"作废"。
        /// 无需额外代码，界面只负责把这件事提前告诉用户。
        /// </summary>
        /// <returns>成功 <c>true</c>；失败 <c>false</c> 且 <paramref name="error"/> 给出可读原因（不抛，供界面直接展示）</returns>
        public bool TryReonlineDisk(int diskNumber, out string error)
        {
            return TryReonlineDisk(diskNumber, allowNonEmptyJournal: false, out error);
        }

        /// <summary>
        /// W8.2-1：重新联机的完整版本。<paramref name="allowNonEmptyJournal"/> 只能由界面在
        /// T6 强警告 + 二次确认逃生口之后传 true；默认 false（有非空日志即拒绝联机）。
        /// </summary>
        public bool TryReonlineDisk(int diskNumber, bool allowNonEmptyJournal, out string error)
        {
            lock (_lifecycleLock) return TryReonlineDiskCore(diskNumber, allowNonEmptyJournal, out error);
        }

        private bool TryReonlineDiskCore(int diskNumber, bool allowNonEmptyJournal, out string error)
        {
            if (IsStopping)
            {
                error = Locale.T("engine.stop.pending");
                return false;
            }
            // ① 正在提供块设备时**绝对不能**联机：那块盘此刻是本程序的块源，联机等于让宿主 NTFS 与
            //    iSCSI 上的克隆盘同时管一批扇区（同签名双盘 + 双写），必然损坏数据。
            //    界面已把菜单项置灰，这里是兜底。
            if (IsRunning)
            {
                error = Locale.T("main.msg.reonlineRunningCannot");
                return false;
            }

            // ② 还有 iSCSI 连接挂着 → 那块克隆盘仍在系统视野里，此时联机源盘会出现两块同签名的盘
            int connections = GetActiveConnectionCount();
            if (connections > 0)
            {
                error = Locale.T("engine.reonline.connections", connections);
                return false;
            }

            if (diskNumber < 0)
            {
                error = Locale.T("engine.reonline.noDisk");
                return false;
            }

            // W8.2-1：带非空写回日志的盘默认拒绝重新联机（联机后系统可能覆盖尚未重放的已确认写）。
            try
            {
                PhysicalDiskInfo info = PhysicalDiskHandle.Probe(diskNumber);
                BlockSourceInfo sourceInfo = BlockSourceInfo.FromDisk(info, false);
                string identity = PhysicalDiskHandle.DescribeIdentity(info);
                if (!JournalLocator.CheckReonlineAllowed(_config, sourceInfo, identity,
                        allowNonEmptyJournal, out int pendingBlocks))
                {
                    error = Locale.T("engine.reonline.journalPending", diskNumber, pendingBlocks);
                    LogService.DebugFile($"重新联机被拒绝：磁盘 {diskNumber} 仍有 {pendingBlocks} 块写回日志待处理");
                    return false;
                }
                if (pendingBlocks > 0)
                {
                    LogService.DebugFile(
                        $"重新联机：用户完成强警告/二次确认后，放弃 {pendingBlocks} 块写回日志并继续联机磁盘 {diskNumber}");
                }
            }
            catch (Exception ex)
            {
                error = Locale.T("engine.reonline.journalCheckFailed", diskNumber, ex.Message);
                return false;
            }

            return PhysicalDiskHandle.TryOnline(diskNumber, out error);
        }

        /// <summary>
        /// 停机序列的唯一实现（见 docs/停机改造与占用查询_施工计划.md §4）：
        ///
        /// ① 停 target → ② 关 LUN 后端（fence）→ ③ 判空闲（2 秒）→ ④a 提交账本（干净/脏）→
        /// ④b 释放（等真正空闲之后）→ ⑤ 关源盘句柄。
        ///
        /// **④b 与 ⑤ 必须完整执行到底**：一旦开始就无限期等下去，不设超时、不跳过、不提前返回。
        /// 原"60 秒到点强制释放"已删除——那条路会在命令仍在跑时释放 Slab 与句柄，属于堆破坏。
        ///
        /// 等待是**内联**的：调用方本来就在后台线程上（`Form1.StopTarget` 的 `Task.Run`），
        /// 不再另起收尾线程。因此会话在收尾期间仍留在 <c>_sessions</c> 里，守卫与端口分配天然正确。
        /// </summary>
        /// <param name="restoreDeviceState">
        /// true = 把源盘恢复成打开前的样子（启动失败清理）；false = 盘保持脱机（盘归本程序管）。
        /// </param>
        /// <param name="forceDirtyLedger">
        /// true = **不问空闲与否，一律按脏账本提交**。目前只有两个调用方这么做：
        /// 强制停止（用户明知可能丢数据）、关机路径（克隆卷没刷干净）。
        /// </param>
        private DrainResult? StopCore(bool restoreDeviceState, bool forceDirtyLedger = false,
            Func<DrainResult, int>? drainPrompt = null)
        {
            // ⓪ 自动挂载会话由调用方在进入 StopCore 之前摘除：
            //    StopRunningCore 会按 0s / 0.5s / 1s 重试 3 次，StopForShutdownCore 只试一次。

            // ⓪ 先停预热与运行期守卫：预热线程持有 IO 锁，必须等它退出再关缓存。
            StopPreheat();
            _preheatBlocks = Array.Empty<long>();
            StopSourceGuard();

            // ① 先停 target：不再接受新命令、断开会话
            try
            {
                _server?.Stop();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"停止 iSCSI 服务端时出错（继续收尾）：{ex.Message}");
            }

            // W8.1：把本次会话的时延分解写一行（开关关着时至少给出回源统计）。
            // 放在这里：target 已停、不会再有新命令，而 _disk 还没 Close、计数仍然有效。
            LogParallelSummary();

            // W8.2-7（B-4）：先停并行外壳并 Join worker，再停内层 SCSITarget worker，最后才关 LUN 后端；
            // 原库 SCSITarget 的后台线程没有 Stop/Dispose，VirtualSCSITarget 也从未收尾 ⇒ 每次会话泄漏线程。
            try
            {
                _targetShim?.Stop();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"停止并行 SCSI 外壳时出错（继续收尾）：{ex.Message}");
            }
            try
            {
                _virtualTarget?.Stop();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"停止内层 VirtualSCSITarget 时出错（继续收尾）：{ex.Message}");
            }

            // ② 立刻关上 LUN 后端：库里 target 的命令队列**没有排空手段**，队列尾巴上的命令会在
            //    下面几步（关句柄、写账本）之后才被执行。让它们撞上"目标已停止"的 IO 错误，
            //    比让它们碰到已释放的句柄（ObjectDisposedException 会把工作线程带走）安全得多。
            CacheStats? stats = null;
            try
            {
                // 只要"本次会话有没有源盘 IO"，不要 DeviceDescription / 连接查询（停止中那两项没意义）
                var counters = new CacheStats();
                _cache?.FillSnapshot(counters);
                counters.SsdCacheEnabled = _config.EnableSsdCache;
                counters.WriteSectorsTotal = _disk?.WriteSectorsTotal ?? 0;
                stats = counters;
            }
            catch { /* 统计读不到不影响停止 */ }

            _disk?.Close();

            CachedPhysicalDisk? disk = _disk;
            CacheService? cache = _cache;
            PhysicalDiskHandle? device = _device;

            _server = null;
            _target = null;
            _targetShim = null;
            _virtualTarget = null;
            _disk = null;
            _cache = null;

            // 历史：远程形态已下线；这里不碰块源，只结束 iSCSI 这一层。
            _sourceInfo = null;
            _device = null;
            _cloneDiskNumbers.Clear();
            _manualDisksBeforeMount = null;
            Interlocked.Exchange(ref _manualCloneCheckStarted, 0);

            // ③ 判空闲：只用于决定账本是干净还是脏，不是等待的终点。
            //    双写守卫已冻结（源盘可能被系统联机 / 出现同签名盘）时，L2 同样不可信：
            //    必须按脏账本落盘，下次启动强制校验；绝不能把“源盘可能已被别人写过”的缓存标成干净。
            bool idle = disk == null || disk.WaitForIdle(StopIdleProbeMs);
            bool sourceFaulted = disk?.WritesBlocked == true;
            bool journalReplayed = disk?.JournalNeedsDirtyLedger == true || _journalDirtyLedgerRequired;
            LedgerCommit commit = CloneVolumeStopGate.DecideStoppedLedger(
                forceDirtyLedger, cache != null, idle, sourceFaulted, journalReplayed);
            DrainResult? drainResult = null;

            // 写回（干净路径）：target 已停、在途命令已退出，先把脏块刷到源盘，再冻结 L2 / 落账本。
            // 这样账本包含最后一批 UpdateBlock，容器与索引仍一致；失败会保留脏块重试，绝不带脏块退出。
            if (idle)
            {
                drainResult = DrainWritesWithPrompt(disk, drainPrompt);
                if (drainResult != null && drainResult.DroppedBlocks > 0)
                    commit = LedgerCommit.Dirty;
            }
            LastLedgerCommit = commit;

            if (commit == LedgerCommit.Dirty)
            {
                LogService.DebugFile(forceDirtyLedger
                    ? "停止：本次是强制停止 / 关机且克隆卷未刷干净，账本一律标记为脏（下次启动要求校验）"
                    : sourceFaulted
                        ? "停止：双写守卫已冻结写路径，本次账本标记为脏（下次启动要求校验）"
                        : journalReplayed
                            ? "停止：本次启动重放过写回日志，账本标记为脏（下次启动要求校验）"
                            : drainResult != null && drainResult.DroppedBlocks > 0
                                ? "停止：drain 放弃剩余脏块（超时/连续失败），本次账本标记为脏（下次启动要求校验）"
                                : "停止：在途命令 2 秒内未退出，本次账本将标记为脏（下次启动要求校验）");
            }

            // ④a 提交账本：脏路径只写 index.bin，不碰容器
            Volatile.Write(ref _cleanupPending, 1);
            try
            {
                // 干净停止才写"源盘写入基线"（脏账本本来就不采信，写了也没人用）
                L2SourceState? sourceState = commit == LedgerCommit.Clean && device != null
                    ? BuildSourceState(device, cache, stats)
                    : null;

                cache?.FreezeForShutdown();
                cache?.CommitLedger(commit, sourceState);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"提交 L2 账本时出错：{ex.Message}");
            }

            // ③ 继续（内联）：④b / ⑤ 必须等真正空闲，期间没有任何超时能越过
            if (!idle && disk != null)
            {
                long waitedMs = 0;
                while (!disk.WaitForIdle(IdleLogIntervalMs))
                {
                    waitedMs += IdleLogIntervalMs;
                    LogService.DebugFile($"停止：仍在等待在途命令退出（已 {waitedMs / 1000} 秒）");
                }
                LogService.DebugFile($"停止：在途命令已退出（共等待约 {waitedMs / 1000} 秒），继续释放资源");
            }

            // 写回（脏路径）：账本已按脏提交，等所有在途命令真正退出后再刷；源盘数据仍必须写完。
            if (!idle) drainResult = DrainWritesWithPrompt(disk, drainPrompt);

            // ④b 释放：关容器、清索引、归还 Slab
            try
            {
                cache?.Release();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"释放缓存引擎时出错：{ex.Message}");
            }

            // ⑤ 关源盘句柄（盘保持脱机）
            try
            {
                if (restoreDeviceState) device?.RestoreAndClose();
                else device?.Dispose();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"关闭源盘句柄时出错：{ex.Message}");
            }

            Volatile.Write(ref _cleanupPending, 0);
            return drainResult;
        }

        /// <summary>
        /// W8.2-6（A-4）：执行写回 drain；超时/连续失败时让界面在 继续等待 / 强制停止 / 取消停止 里选择。
        /// 没有界面回调的路径（强制停止/关机/启动失败清理）不能无限等，直接放弃剩余脏块并落脏账本。
        /// </summary>
        private static DrainResult? DrainWritesWithPrompt(CachedPhysicalDisk? disk,
            Func<DrainResult, int>? drainPrompt)
        {
            if (disk == null) return null;
            DrainResult result = disk.DrainWrites();
            while (result.Incomplete)
            {
                if (drainPrompt == null)
                {
                    LogService.DebugFile(
                        $"写回 drain 未完成（剩余 {result.RemainingBlocks} 块 / {result.RemainingBytes} 字节），" +
                        "无可交互界面，按强制停止放弃剩余脏块（落脏账本）");
                    result = disk.AbandonPendingWrites("drain 超时且无界面确认");
                    break;
                }

                int choice = drainPrompt(result);
                if (choice == 1)
                {
                    result = disk.AbandonPendingWrites("用户选择强制停止（放弃剩余脏块）");
                    break;
                }
                // 0 = 继续等待；2 = 取消停止：target 已停无法恢复，按继续等待处理，绝不悄悄丢数据
                LogService.DebugFile(choice == 2
                    ? "写回 drain 未完成：用户选择取消停止（保持不丢数据，继续等待下一轮）"
                    : "写回 drain 未完成：用户选择继续等待下一轮");
                result = disk.DrainWrites();
            }
            return result;
        }

        /// <summary>
        /// 干净停止时构造"源盘写入基线"：读一次 SMART，并用**本次会话的源盘 IO** 证明计数通道是活的。
        /// 读不到 / 证明不了都返回 Unknown（下次启动回退原判据），**绝不影响停止流程**。
        /// </summary>
        private L2SourceState BuildSourceState(PhysicalDiskHandle device, CacheService? cache, CacheStats? stats)
        {
            if (!device.TryReadSmartCounters(out SmartCounterSnapshot stop) || !stop.Valid)
            {
                LogService.DebugFile("停服：读不到源盘 SMART 写入计数 ⇒ 下次启动按“无法判断”处理");
                return L2SourceState.Unknown;
            }

            bool hadSourceIo = stats != null &&
                (stats.WriteSectorsTotal > 0 ||
                 (stats.SsdCacheEnabled ? stats.SsdMissBlocksTotal > 0 : stats.L1MissBlocksTotal > 0));
            bool countersMoved = _sourceCountersAtStart.Valid &&
                (stop.Written != _sourceCountersAtStart.Written || stop.Read != _sourceCountersAtStart.Read);
            bool inheritedLive = cache?.LoadedSourceState.Live ?? false;

            bool live;
            if (countersMoved)
            {
                live = true;
            }
            else if (hadSourceIo)
            {
                // 有回源读写、计数却一动不动 ⇒ 桥返回的是静态表，不能采信
                live = false;
                LogService.DebugFile("停服：本次会话有源盘 IO 但 SMART 计数没有变化 ⇒ 该盘计数不可信");
            }
            else
            {
                live = inheritedLive;
            }

            L2SourceFlags flags = L2SourceFlags.Valid | L2SourceFlags.HasBaseline;
            if (live) flags |= L2SourceFlags.Live;

            LogService.DebugFile(
                $"停服：SMART 写入计数 {stop.Written}、读取计数 {stop.Read}、通电 {stop.PowerCycles}、活性 {(live ? "已证明" : "未证明")}");

            return new L2SourceState
            {
                LbaWritten = unchecked((long)stop.Written),
                LbaRead = unchecked((long)stop.Read),
                PowerCycles = stop.PowerCycles,
                Flags = flags,
                StopUtcTicks = DateTime.UtcNow.Ticks
            };
        }

        #endregion

        #region 启动校验（全部在脱机之前做）

        /// <summary>
        /// 启动前校验（全部在脱机之前做）。
        ///
        /// **所有"拒绝"都通过返回值上报，不再抛异常**：它们是预期内的业务结果（选错盘 / 参数不对），
        /// 用异常上报会让调试器在抛出瞬间停下来，把真正该看的异常淹没掉。
        /// **L2 账本的一切判定都不在这里**（见 AGENTS.md §2.3 的职责边界，全部在 UI 的启动前预检）。
        /// </summary>
        private EngineResult Validate(PhysicalDiskInfo info)
        {
            if (info.DiskNumber < 0)
                return EngineResult.Reject(Locale.T("engine.start.noDisk"));

            // 必须有**稳定身份**（序列号）：身份串是"记住上次那块盘"与配置持久化的依据；
            // 无序列号时无法可靠区分同型号设备，宁可拒绝也不冒"指错盘"的风险。
            if (!PhysicalDiskHandle.HasStableIdentity(info))
                return EngineResult.Reject(Locale.T("engine.start.noIdentity", info.DiskNumber, info.Model));

            // ① 块几何：块 = 扇区 × 每块扇区数（扇区必须跟随源盘；块大小现在可以是任意值，
            //    但必须落在 [4 KiB, 1 MiB] 且是整扇区——推导与夹取集中在 Models.BlockGeometry）
            BlockGeometry geometry;
            try
            {
                geometry = _config.RuntimeGeometry
                           ?? BlockGeometry.ForDisk(_config, _diskIdentity, info.BytesPerSector, info.SizeBytes);
            }
            catch (Exception ex)
            {
                return EngineResult.Reject(Locale.T("engine.start.blockSize", info.BytesPerSector, ex.Message));
            }
            if (geometry.BlockSize <= 0 || geometry.BlockSize > ServiceConstants.MaxBlockSize)
            {
                return EngineResult.Reject(Locale.T("engine.start.blockSize",
                    info.BytesPerSector, $"{geometry.BlockSize} B"));
            }
            _geometry = geometry;

            // ② 不得是系统盘、不得是**本程序自己所在的那块盘**、也不得是**分页文件所在盘**：
            //    脱机是"整盘"动作，盘上所有卷会立刻消失——系统盘脱机会把 Windows 送走；
            //    程序所在盘脱机则会把本程序（以及存在盘上的配置/日志/缓存容器）一起送走；
            //    分页文件所在盘脱机则会让内核换页失败、当场蓝屏（KERNEL_DATA_INPAGE_ERROR 0x7A）。
            // 三条判据与「选择硬盘」对话框、以及 L2 校验/修复共用一份实现
            //（PhysicalDiskHandle.DescribeTargetDiskBlockReason）
            string blockedTarget = PhysicalDiskHandle.DescribeTargetDiskBlockReason(info.DiskNumber);
            if (blockedTarget.Length > 0)
            {
                return EngineResult.Reject(
                    Locale.T("engine.start.blockedTarget", info.DiskNumber, blockedTarget));
            }

            int systemDisk = PhysicalDiskHandle.GetSystemDiskNumber();
            int programDisk = PhysicalDiskHandle.GetProgramDiskNumber();

            if (programDisk < 0)
            {
                LogService.DebugFile("无法确定本程序所在的是哪块物理盘（在网络上运行？），已跳过“程序所在盘”这项校验");
            }
            string pageFileDisks = string.Join(", ", PhysicalDiskHandle.GetPageFileDiskNumbers());
            LogService.DebugFile($"校验基准：目标盘=磁盘 {info.DiskNumber}，系统盘=磁盘 {systemDisk}，程序所在盘=磁盘 {programDisk}，" +
                                 $"分页文件盘=磁盘 {(pageFileDisks.Length > 0 ? pageFileDisks : "（无）")}");

            // ③ 可移动介质：**只警告不拦**（2026-09-27 起），提示落在「选择硬盘」对话框里
            //    （用户选它的那一刻就看到，比启动后再打一行日志更及时）——见 PickerForm.BuildLocalDetail。

            // ④ 只读的盘没法做"写透传"
            if (info.IsReadOnly)
                return EngineResult.Reject(Locale.T("engine.start.readOnly", info.DiskNumber));

            // ⑤ 机械盘检查：**只警告不拦**（2026-09-27 起）。
            //    本程序的收益来自机械盘：SSD 做块级缓存通常净亏（阶段一实测：加速 SSD 源盘只有真盘的 34%，
            //    缓存的读写反而和源数据抢同一块盘）。但要允许"拿 SSD 先跑通链路/做对照"，
            //    所以只如实提示、由用户决定——**提示落在「选择硬盘」对话框里**（见 PickerForm.BuildLocalDetail）。
            if (!info.SeekPenaltyKnown)
            {
                LogService.DebugFile($"目标盘 {info.DiskNumber} 读不到“搜寻惩罚”属性，无法确认它是机械盘；仍按配置继续");
            }

            // ⑥ L2 缓存目录不能落在被加速的那块盘上（同盘 = 纯写放大；而且该盘马上要被脱机，卷会消失）
            if (_config.EnableSsdCache)
            {
                if (string.IsNullOrWhiteSpace(_config.SsdCachePath))
                {
                    return EngineResult.Reject(Locale.T("engine.start.noSsdPath"));
                }

                string root = Path.GetPathRoot(Path.GetFullPath(_config.SsdCachePath)) ?? string.Empty;
                int cacheDisk = PhysicalDiskHandle.GetDiskNumberOfVolume(root);
                if (cacheDisk == info.DiskNumber)
                {
                    return EngineResult.Reject(
                        Locale.T("engine.start.cacheOnTarget", _config.SsdCachePath, info.DiskNumber));
                }
                if (cacheDisk < 0)
                {
                    LogService.DebugFile($"{root} 无法对应到物理盘，已跳过“缓存目录同盘”校验");
                }

                // ⑥′ **账本状态一概不在这里判**（容器不属于本盘 / 盘原本联机 / 上次未正常关服 /
                //     容量变化或被可用空间夹取）——这些"要不要清掉、要不要校验、要不要缩放"的问题
                //     全部由 UI 的启动前预检问完再启动（`Form1.PrepareL2BeforeStart`），
                //     引擎只做加速；也因此**引擎这边不再有任何"要用户先拍板"的返回值**。
                //     见 AGENTS.md §2.3 的职责边界。
            }

            // ⑦ 监听地址要能解析（否则下面 IPAddress.Parse 会抛一个看不出原因的异常）
            if (!IPAddress.TryParse(_config.ListenAddress, out _))
                return EngineResult.Reject(Locale.T("engine.start.badListenAddress", _config.ListenAddress));

            if (string.IsNullOrWhiteSpace(_config.TargetIqn))
                return EngineResult.Reject(Locale.T("engine.start.emptyIqn"));

            return EngineResult.Success;
        }

        #endregion

        #region 统计快照

        /// <summary>给 UI 的统计快照：设备信息 + 块 IO 计数 + 两层缓存计数（只读计数器，不遍历集合）</summary>
        public CacheStats CreateSnapshot()
        {
            BlockSourceInfo? info = _sourceInfo;
            var stats = new CacheStats
            {
                Timestamp = DateTime.Now,
                IsRunning = IsRunning,
                PhysicalDiskNumber = _device?.DiskNumber ?? -1,
                DeviceModel = info?.Model ?? string.Empty,
                DeviceSerial = info?.SerialNumber ?? string.Empty,
                DeviceSizeBytes = info?.SizeBytes ?? 0,
                BytesPerSector = info?.BytesPerSector ?? 0,
                SectorsPerBlock = _geometry?.SectorsPerBlock ?? 0,
                BlockSizeBytes = _geometry?.BlockSize ?? 0,
                SlabBytes = _geometry?.SlabBytes ?? 0,
                DeviceWasOffline = info != null && !info.WasOnline,
                SourceGuardFaulted = _disk?.WritesBlocked ?? false,
                SourceGuardMessage = _disk?.WriteBlockMessage ?? string.Empty,
                PreheatEnabled = _config.RuntimePolicy?.PreheatEnabled == true && _preheatBlocks.Length > 0,
                PreheatActive = _preheatActive,
                PreheatTotalBlocks = _preheatBlocks.Length,
                PreheatDoneBlocks = Volatile.Read(ref _preheatDone),
                ActiveConnections = IsRunning ? GetActiveConnectionCount() : 0,
                Mode = _config.RuntimePolicy?.Mode ?? CacheMode.Safe,
                WriteStrategy = _config.RuntimePolicy?.Write ?? WritePolicy.WriteThrough,
                JournalEnabled = _config.RuntimePolicy?.JournalEnabled ?? false,
                DeferredWindowMs = _config.RuntimePolicy?.DeferredWindowMs ?? 0,
                StreamSampleEvery = _config.RuntimePolicy?.StreamSampleEvery ?? 0,
                ReadAround = _config.RuntimePolicy?.ReadAround ?? false,
                ReadAroundBlocks = _config.RuntimePolicy?.ReadAroundBlocks ?? 0,
                TargetIqn = _config.TargetIqn,
                ListenEndpoint = ListenEndpoint,
                ParallelTargetActive = _targetShim != null,
                ParallelWorkersEffective = _targetShim != null
                    ? Math.Clamp(_config.ParallelWorkers, 1, 16)
                    : 1,
                ReadCommandsTotal = _disk?.ReadCommandsTotal ?? 0,
                ReadSectorsTotal = _disk?.ReadSectorsTotal ?? 0,
                ReadFullHitCommandsTotal = _disk?.ReadFullHitCommandsTotal ?? 0,
                WriteCommandsTotal = _disk?.WriteCommandsTotal ?? 0,
                WriteSectorsTotal = _disk?.WriteSectorsTotal ?? 0,
                WriteBackEnabled = _disk?.WriteBackEnabled ?? false,
                PendingWriteBlocks = _disk?.PendingWriteBlocks ?? 0,
                PendingWriteBytes = _disk?.PendingWriteBytes ?? 0,
                WriteBackFlushesTotal = _disk?.WriteBackFlushesTotal ?? 0
            };

            _cache?.FillSnapshot(stats);

            // 运行期复核源盘属性（只在变化时落盘，见 TraceSourceDiskAttributes）：
            // 盯住「我们的脱机有没有被系统回滚成联机」——"倒置"现象的现场取证。
            TraceSourceDiskAttributes();
            return stats;
        }

        #region 源盘属性复核（诊断）

        /// <summary>上一次复核到的源盘属性；null = 本轮启动还没建立基线（见 <see cref="TraceSourceDiskAttributes"/>）</summary>
        private bool? _lastSourceOffline;
        private bool? _lastSourceReadOnly;

        /// <summary>
        /// 复核**源盘此刻的磁盘属性**（脱机 / 只读），只在**发生变化**时落一行诊断日志。
        ///
        /// 背景（2026-10 用户机排障）：有一类现象的链条是——启动前源盘联机 ⇒ 本程序把它脱机成功
        /// （t0 有"已脱机并打开"日志）⇒ 约 2 秒后克隆盘登录进入系统视野 ⇒ **系统把源盘的脱机回滚成联机**，
        /// 克隆盘反被系统当成"联机盘的冗余路径"而脱机（磁盘管理里显示"冗余路径"）。
        /// "t0 脱机成功"一直有日志，但"之后它是否还保持脱机"此前没有任何记录，这条复核就是补这段的：
        /// 调用点 = 登录前基线 / 登录完成后立刻 / 运行期随每秒快照 / 按停止前，各一次。
        ///
        /// 读数走我们持有的独占句柄（见 <see cref="PhysicalDiskHandle.TryGetCurrentAttributes"/>）；
        /// 读不到只记一行，**不影响任何行为**（纯诊断，不是修复）。
        /// </summary>
        private void TraceSourceDiskAttributes()
        {
            try
            {
                PhysicalDiskHandle? device = _device;
                if (device == null) return;   // 未运行：没有源盘可复核
                if (!device.TryGetCurrentAttributes(out bool offline, out bool readOnly)) return;
                if (_lastSourceOffline == offline && _lastSourceReadOnly == readOnly) return;

                string line = _lastSourceOffline == null
                    ? $"源盘属性复核：脱机={(offline ? "是" : "否")}，只读={(readOnly ? "是" : "否")}"
                    : $"源盘属性变化：脱机={(_lastSourceOffline.Value ? "是" : "否")}→{(offline ? "是" : "否")}，" +
                      $"只读={(_lastSourceReadOnly!.Value ? "是" : "否")}→{(readOnly ? "是" : "否")}";
                LogService.DebugFile(line);

                _lastSourceOffline = offline;
                _lastSourceReadOnly = readOnly;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"源盘属性复核失败：{ex.Message}");
            }
        }

        #endregion

        #region 双写守卫（W3）

        /// <summary>写路径是否已冻结（只对本地源盘；未运行时没有本地双写问题）。</summary>
        public bool SourceGuardFaulted => _disk?.WritesBlocked ?? false;

        /// <summary>冻结原因（已本地化）；未冻结时为 null。</summary>
        public string? SourceGuardMessage => _disk?.WriteBlockMessage;

        private void StartSourceGuard()
        {
            if (_device == null) return;   // 未运行：没有本地源盘
            StopSourceGuard();
            _sourceGuardEnabled = true;
            _sourceGuardTimer = new System.Threading.Timer(_ => CheckSourceGuard(), null,
                SourceGuardIntervalMs, SourceGuardIntervalMs);
        }

        private void StopSourceGuard()
        {
            _sourceGuardEnabled = false;
            System.Threading.Timer? timer = Interlocked.Exchange(ref _sourceGuardTimer, null);
            timer?.Dispose();
        }

        /// <summary>
        /// 运行期每 2 秒复核一次双写条件：
        /// ① 源盘是否被系统重新联机（本程序已独占，只能走我们的句柄看）；
        /// ② 是否出现**另一块**同“型号|序列号”且 online 的盘（排除本会话克隆盘）。
        /// 一旦命中只冻结写，不自动停服——停服要等用户在 UI 拍板；
        /// 读继续放行，避免只读程序被误伤。
        ///
        /// 同签名检查要等 <see cref="_cloneDiskNumbers"/> 已知（自动登录 / 手动登录检查完成后），
        /// 否则刚出现的克隆盘会被误判为“另一块同签名盘”。
        /// </summary>
        private void CheckSourceGuard()
        {
            // 单飞：上一轮没结束就跳过这一拍。绝不能排队——叠加的探测会同时握着多份裸盘句柄，
            // 其中就包括克隆盘；那会让停止时的 iSCSI 登出一直返回“设备忙”（0xEFFF0040）。
            if (Interlocked.Exchange(ref _sourceGuardBusy, 1) != 0) return;

            try
            {
                if (!_sourceGuardEnabled) return;
                CachedPhysicalDisk? disk = _disk;
                PhysicalDiskHandle? device = _device;
                if (disk == null || device == null || disk.WritesBlocked || !IsRunning) return;

                // ① 源盘仍必须脱机。读不到属性就跳过这一拍；下一拍再试，绝不据此误冻结。
                if (device.TryGetCurrentAttributes(out bool sourceOffline, out _) && !sourceOffline)
                {
                    FaultSourceGuard(Locale.T("engine.guard.sourceOnline"));
                    return;
                }

                // ② 同签名在线盘。克隆盘本身是预期的在线副本，必须排除。
                if (_cloneDiskNumbers.Count == 0) return;
                string identity = _diskIdentity ?? string.Empty;
                if (identity.Length == 0) return;

                // 克隆盘与源盘**在探测之前**就跳过：源盘被本程序独占、探也探不到；克隆盘更不该
                // 每 2 秒被打开一次——它正是停止时要登出的那块设备，任何裸盘句柄都可能让登出失败。
                var skip = new HashSet<int>(_cloneDiskNumbers) { device.DiskNumber };
                foreach (PhysicalDiskInfo other in ScanProbedDisks(skip))
                {
                    if (!other.IsOnline) continue;
                    if (!string.Equals(PhysicalDiskHandle.DescribeIdentity(other), identity,
                            StringComparison.Ordinal)) continue;

                    FaultSourceGuard(Locale.T("engine.guard.sameSignature", other.DiskNumber));
                    return;
                }
            }
            catch (Exception ex)
            {
                // Timer 回调逸出的异常会终结进程 ⇒ 必须在这里兜住
                LogService.DebugFile($"双写守卫复核异常：{ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _sourceGuardBusy, 0);
            }
        }

        /// <summary>冻结写路径并通知 UI；只告警一次，之后由用户决定何时停止。</summary>
        private void FaultSourceGuard(string message)
        {
            CachedPhysicalDisk? disk = _disk;
            if (disk == null || !disk.BlockWrites(message)) return;

            StopPreheat();
            StopSourceGuard();
            LogService.DebugFile($"双写守卫：{message}");
            try
            {
                OnSourceGuardFault?.Invoke(message);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"双写守卫通知 UI 失败：{ex.Message}");
            }
        }

        #endregion

        #region 预热（W5）

        /// <summary>启动预热：从已载入的 L2 索引中取 freq≥2 的块，延迟后按 LBA 顺序读回 L1。</summary>
        private void StartPreheat()
        {
            CachePolicy? policy = _config.RuntimePolicy;
            if (_disk == null || _preheatBlocks.Length == 0 || policy == null || !policy.PreheatEnabled)
            {
                LogService.DebugFile($"预热：未启动（候选 {_preheatBlocks.Length} 块，策略={(policy?.PreheatEnabled == true ? "开" : "关")}）");
                return;
            }

            StopPreheat();
            LogService.DebugFile($"预热：开始，候选 {_preheatBlocks.Length} 块，延迟 {policy.PreheatDelaySeconds} 秒，" +
                                 $"限速 {policy.PreheatRateMBps} MB/s，只读 L2");
            var cts = new CancellationTokenSource();
            _preheatCts = cts;
            Interlocked.Exchange(ref _preheatDone, 0);
            _preheatActive = true;
            NotifyPreheat(Locale.T("engine.preheat.start", _preheatBlocks.Length,
                policy.PreheatDelaySeconds, policy.PreheatRateMBps));
            _preheatTask = Task.Run(() => PreheatLoop(policy, cts.Token));
        }

        /// <summary>UI 可主动取消；停止加速时也会自动调用。</summary>
        public void CancelPreheat()
        {
            bool wasActive = _preheatActive;
            StopPreheat();
            if (wasActive) NotifyPreheat(Locale.T("engine.preheat.cancelled"));
        }

        private void StopPreheat()
        {
            CancellationTokenSource? cts = Interlocked.Exchange(ref _preheatCts, null);
            if (cts == null)
            {
                _preheatActive = false;
                return;
            }

            try { cts.Cancel(); } catch { /* 已释放 */ }
            Task? task = Interlocked.Exchange(ref _preheatTask, null);
            // 必须等预热线程真正退出再让调用方去关缓存：它可能正卡在 _ioLock 上。
            // 预热每块很短，取消后通常立即退出；这里不设超时，宁可等也不能让它在 Release 后碰缓存。
            try { task?.Wait(); }
            catch (AggregateException ex) when (ex.InnerException is OperationCanceledException) { }
            catch (Exception ex) { LogService.DebugFile($"预热停止等待异常：{ex.Message}"); }
            cts.Dispose();
            _preheatActive = false;
        }

        private void PreheatLoop(CachePolicy policy, CancellationToken ct)
        {
            long blockBytes = _geometry?.BlockSize ?? 0;
            long rateBytesPerSecond = Math.Max(0, policy.PreheatRateMBps) * 1_000_000L;
            try
            {
                if (policy.PreheatDelaySeconds > 0)
                {
                    Task.Delay(TimeSpan.FromSeconds(policy.PreheatDelaySeconds), ct).GetAwaiter().GetResult();
                }

                var clock = Stopwatch.StartNew();
                long attemptedBytes = 0;
                int lastPercent = -1;
                int total = _preheatBlocks.Length;

                for (int i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    CachedPhysicalDisk? disk = _disk;
                    if (disk == null) break;

                    disk.TryPreheatBlock(_preheatBlocks[i]);   // 只查 L1/L2，不回源、不写 L2
                    Interlocked.Exchange(ref _preheatDone, i + 1);
                    attemptedBytes += blockBytes;

                    int percent = total == 0 ? 100 : (int)((long)(i + 1) * 100 / total);
                    if (percent >= lastPercent + 10 || i == total - 1)
                    {
                        lastPercent = percent;
                        NotifyPreheat(Locale.T("engine.preheat.progress", percent));
                    }

                    if (rateBytesPerSecond > 0)
                    {
                        long targetMs = attemptedBytes * 1000 / rateBytesPerSecond;
                        long waitMs = targetMs - clock.ElapsedMilliseconds;
                        if (waitMs > 0)
                        {
                            Task.Delay((int)Math.Min(waitMs, 1000), ct).GetAwaiter().GetResult();
                        }
                    }
                }

                if (!ct.IsCancellationRequested)
                {
                    LogService.DebugFile($"预热：完成 {total} 块（只写 L1，未回源、未写 L2）");
                    NotifyPreheat(Locale.T("engine.preheat.done", total));
                }
            }
            catch (OperationCanceledException)
            {
                LogService.DebugFile("预热：已取消");
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"预热异常（已停止预热，不影响读写）：{ex.Message}");
                NotifyPreheat(Locale.T("engine.preheat.failed", ex.Message));
            }
            finally
            {
                _preheatActive = false;
            }
        }

        private void NotifyPreheat(string message)
        {
            try { OnPreheatStatus?.Invoke(message); }
            catch (Exception ex) { LogService.DebugFile($"预热状态通知失败：{ex.Message}"); }
        }

        #endregion

        #endregion

        #region 克隆盘检查（诊断）

        /// <summary>探测盘号的扫描上限。盘号只是枚举顺序，实际机器极少超过 8；多扫几个的代价可以忽略</summary>
        private const int MaxProbedDiskNumber = 32;

        /// <summary>
        /// 等克隆盘进系统视野的**保险丝**（毫秒）与轮询间隔。
        ///
        /// 它只是保险丝，不是判据：判据只关心"有没有新盘出现、它们是否健康"。
        /// 给得宽一些（10 秒），因为慢机器上 PnP 枚举可能拖到几秒。
        /// </summary>
        private const int CloneDiskWaitMs = 10000;
        private const int CloneDiskPollMs = 250;

        /// <summary>
        /// W8.2-7：登录前采集系统视野基线；若发现与源盘同身份、且不是源盘号的“残留克隆盘”
        /// （上次强杀的克隆盘在登录前就已在系统里），先再清一次残留会话并等待其消失；
        /// 仍残留则拒绝启动，避免 CheckCloneDisk 差集法把旧克隆盘漏掉。
        /// </summary>
        private HashSet<int> CaptureDisksBeforeMount(BlockSourceInfo sourceInfo)
        {
            List<PhysicalDiskInfo> baseline = ScanProbedDisks();
            int sourceDiskNumber = _device?.DiskNumber ?? -1;
            List<PhysicalDiskInfo> stale = baseline.FindAll(d => SameDiskIdentity(d, sourceInfo, sourceDiskNumber));
            if (stale.Count > 0)
            {
                string names = string.Join("、", stale.ConvertAll(d => $"磁盘 {d.DiskNumber}（{d.Model}）"));
                LogService.DebugFile($"启动前发现疑似上次强杀残留的克隆盘：{names}；再次执行残留清理并等待其消失");
                IscsiInitiator.CleanupStale(_config.TargetIqn, _config.ListenAddress, _config.ListenPort);
                long deadline = Environment.TickCount64 + 5000;
                do
                {
                    Thread.Sleep(200);
                    baseline = ScanProbedDisks();
                    stale = baseline.FindAll(d => SameDiskIdentity(d, sourceInfo, sourceDiskNumber));
                }
                while (stale.Count > 0 && Environment.TickCount64 < deadline);

                if (stale.Count > 0)
                {
                    string remain = string.Join("、", stale.ConvertAll(d => $"磁盘 {d.DiskNumber}"));
                    LogService.DebugFile($"启动前残留克隆盘未能自动清除：{remain}");
                    throw new IscsiCloneCheckException(Locale.T("engine.start.staleCloneDisk", remain));
                }
                LogService.DebugFile("启动前残留克隆盘已清除，继续启动");
            }

            if (_device != null && _device.TryGetCurrentAttributes(out bool sourceOffline, out _) && !sourceOffline)
            {
                LogService.DebugFile("启动前复核：源盘不是脱机状态（后续克隆盘检查将拒绝自动联机）");
            }
            var numbers = new HashSet<int>();
            foreach (PhysicalDiskInfo disk in baseline) numbers.Add(disk.DiskNumber);
            return numbers;
        }

        /// <summary>W8.2-7：判断物理盘是否与源盘同一稳定身份（排除源盘自身盘号）</summary>
        internal static bool SameDiskIdentity(PhysicalDiskInfo candidate, BlockSourceInfo source, int sourceDiskNumber)
        {
            if (candidate == null || source == null) return false;
            if (sourceDiskNumber >= 0 && candidate.DiskNumber == sourceDiskNumber) return false;
            if (candidate.SerialNumber.Length == 0 || source.SerialNumber.Length == 0) return false;
            if (!string.Equals(candidate.SerialNumber, source.SerialNumber, StringComparison.OrdinalIgnoreCase))
                return false;
            return string.Equals(candidate.Model, source.Model, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 【克隆盘可见性检查】登录成功后盯住"系统视野里**新出现**的盘"。
        ///
        /// **会话级判据**：新出现的盘**至少 1 块**，且**每一块都 online 且非只读**才算通过；
        /// 多块也可以（同一窗口里恰好有热插拔盘冒出来，只要它也正常就不误杀）。
        ///
        /// 返回 null = 通过；否则返回**已本地化**的失败原因，由调用方包成
        /// <see cref="IscsiCloneCheckException"/>，让整批启动终止。
        ///
        /// **为什么不再做身份筛选**：会话按"依次登录"执行，上一块盘的克隆盘在下一块登录前就已经在
        /// 系统视野里，所以差集里只会出现本会话的新盘——不需要"认领哪块是自己的"。
        /// （曾按"型号 + 容量"过滤，但 INQUIRY 会把产品串截到 16 字符，与源盘完整串不相等，
        ///   可能把真正的克隆盘也滤掉；会话级判据从根上不需要它。）
        ///
        /// ⚠ 本方法跑在 `Task.Run` 的线程池线程上（启停已移到后台）。
        /// ⚠ 已知盲区：上次崩溃残留的克隆盘在登录前就已在系统里，不落在差集里 ⇒ 本检查不报；
        /// 那种情形由启动期的 <see cref="IscsiInitiator.CleanupStale"/> 负责清理。
        /// </summary>
        private string? CheckCloneDisk(HashSet<int> diskNumbersBefore)
        {
            long deadline = Environment.TickCount64 + CloneDiskWaitMs;
            // 每块克隆盘只自动联机一次：失败后不再反复改系统状态，直接把原问题报给上层。
            var onlineAttempted = new HashSet<int>();
            while (true)
            {
                var appeared = new List<PhysicalDiskInfo>();
                foreach (int n in ScanProbedDiskNumbers())
                {
                    if (diskNumbersBefore.Contains(n)) continue;
                    try
                    {
                        appeared.Add(PhysicalDiskHandle.Probe(n));
                    }
                    catch (Exception ex)
                    {
                        // 探不到就没法判断：只落诊断，不据此误报
                        LogService.DebugFile($"克隆盘检查：新出现的磁盘 {n} 探测失败（{ex.GetType().Name}）：{ex.Message}");
                    }
                }

                if (appeared.Count > 0)
                {
                    string? problem = EvaluateAppearedDisks(appeared);
                    if (problem == null)
                    {
                        // W8.2-7：通过前再次确认源盘仍是脱机状态，避免同签名源盘已被系统联机时继续放行
                        if (_device == null ||
                            !_device.TryGetCurrentAttributes(out bool sourceStillOffline, out _) ||
                            !sourceStillOffline)
                        {
                            LogService.DebugFile(
                                "克隆盘检查：源盘不是脱机状态（或属性读不到），拒绝通过克隆盘检查（防止同签名双写）");
                            return Locale.T("engine.start.sourceNotOffline");
                        }
                        // 记下克隆盘号：占用查询要靠它标注"(加速中)"，重新联机的守卫也要用它
                        _cloneDiskNumbers.Clear();
                        foreach (PhysicalDiskInfo disk in appeared) _cloneDiskNumbers.Add(disk.DiskNumber);
                        return null;
                    }

                    // 系统把克隆盘判成"源盘的冗余路径"时会保持脱机/只读。源盘此刻必须仍是脱机，
                    // 克隆盘才是唯一在线副本；若源盘已被系统回滚成联机，绝不能把克隆盘也联机
                    // （两块同签名盘同时在线 = 双写）。读不到属性也按不安全处理。
                    if (_device == null ||
                        !_device.TryGetCurrentAttributes(out bool sourceOffline, out _) ||
                        !sourceOffline)
                    {
                        LogService.DebugFile(
                            "克隆盘检查：源盘不是脱机状态（或属性读不到），拒绝自动联机克隆盘（防止同签名双写）");
                        return problem;
                    }

                    bool attempted = false;
                    foreach (PhysicalDiskInfo disk in appeared)
                    {
                        if (disk.IsOnline) continue;
                        if (!onlineAttempted.Add(disk.DiskNumber)) continue;

                        attempted = true;
                        LogService.DebugFile(
                            $"克隆盘检查：磁盘 {disk.DiskNumber} 被系统判为脱机，尝试自动联机一次" +
                            "（源盘已脱机独占，克隆盘是唯一在线副本）");

                        if (PhysicalDiskHandle.TryOnline(disk.DiskNumber, out string onlineError, isClone: true))
                        {
                            Thread.Sleep(500);
                            try
                            {
                                PhysicalDiskInfo after = PhysicalDiskHandle.Probe(disk.DiskNumber);
                                LogService.DebugFile(
                                    $"克隆盘检查：自动联机后 磁盘 {disk.DiskNumber} " +
                                    $"脱机={(after.IsOnline ? "否" : "是")}，只读={(after.IsReadOnly ? "是" : "否")}");
                            }
                            catch (Exception ex)
                            {
                                LogService.DebugFile(
                                    $"克隆盘检查：自动联机后复探磁盘 {disk.DiskNumber} 失败：{ex.Message}");
                            }
                        }
                        else
                        {
                            LogService.DebugFile(
                                $"克隆盘检查：磁盘 {disk.DiskNumber} 自动联机失败：{onlineError}");
                        }
                    }

                    if (attempted)
                    {
                        // 给 partmgr / PnP 半秒沉降，再回到循环顶部重新判定；仍异常时由
                        // onlineAttempted 挡住重复联机，直接返回原问题。
                        Thread.Sleep(500);
                        continue;
                    }

                    return problem;
                }

                if (Environment.TickCount64 >= deadline)
                {
                    LogService.DebugFile($"克隆盘检查：{CloneDiskWaitMs} 毫秒内没等到新出现的磁盘" +
                                         "（自动挂载成功，但设备没进系统视野？）");
                    return Locale.T("engine.start.cloneDiskNotAppeared");
                }

                Thread.Sleep(CloneDiskPollMs);
            }
        }

        /// <summary>
        /// 新出现的盘必须**全部** online 且非只读（至少一块由调用方保证）。
        /// 正常只落诊断日志；返回 null = 通过，否则返回已本地化的原因。
        /// </summary>
        private static string? EvaluateAppearedDisks(IReadOnlyList<PhysicalDiskInfo> appeared)
        {
            foreach (PhysicalDiskInfo disk in appeared)
            {
                LogService.DebugFile($"克隆盘检查：新出现的磁盘 {disk.DiskNumber}（{disk.Model}，{disk.SizeText}），" +
                                     $"脱机={(disk.IsOnline ? "否" : "是")}，只读={(disk.IsReadOnly ? "是" : "否")}");

                // 只读与"冗余路径"共现（实测），但理论上也可能单独出现，故分开判、分开说
                if (!disk.IsOnline) return Locale.T("engine.start.cloneDiskOffline", disk.DiskNumber);
                if (disk.IsReadOnly) return Locale.T("engine.start.cloneDiskReadOnly", disk.DiskNumber);
            }
            return null;
        }

        /// <summary>
        /// 扫描此刻**能被探测到**的物理盘（返回信息快照，调用方不必再 Probe 一次）。
        ///
        /// **刻意不用 <see cref="PhysicalDiskHandle.Enumerate"/>**：它内部的 <c>GetPhysicalDiskIndexList</c>
        /// 会给每块盘取一次设备号，而在本程序**独占持有源盘**期间那个句柄开不出来（共享冲突 ⇒ 取号抛异常），
        /// 异常会掀翻整份清单——"登录前后各枚举一次"这条路就永远失败。这里逐号 Probe、失败即跳过：
        /// 独占中的源盘自然落在两侧清单之外，不影响取差集（我们要的是"新出现的盘"，不是源盘）。
        ///
        /// <paramref name="skip"/> 里的盘号**不会被打开**。运行期守卫用它跳过源盘与克隆盘：
        /// 克隆盘是停止时要登出的那块设备，守卫每 2 秒开它一次就可能让登出返回 0xEFFF0040（设备忙）。
        /// </summary>
        private static List<PhysicalDiskInfo> ScanProbedDisks(HashSet<int>? skip = null)
        {
            var disks = new List<PhysicalDiskInfo>();
            for (int n = 0; n < MaxProbedDiskNumber; n++)
            {
                if (skip != null && skip.Contains(n)) continue;
                try
                {
                    disks.Add(PhysicalDiskHandle.Probe(n, logDetails: false));
                }
                catch
                {
                    // 不存在 / 被本程序独占（源盘）/ 无介质：一律当作"不在视野里"
                }
            }
            return disks;
        }

        /// <summary>扫描此刻**能被探测到**的物理盘号（启动期取差集用；运行期守卫改用 <see cref="ScanProbedDisks"/>）</summary>
        private static HashSet<int> ScanProbedDiskNumbers()
        {
            var numbers = new HashSet<int>();
            foreach (PhysicalDiskInfo disk in ScanProbedDisks()) numbers.Add(disk.DiskNumber);
            return numbers;
        }

        #endregion

        #region ISCSI 事件（上报身份 + 会话日志）

        /// <summary>
        /// INQUIRY 标准数据：上报**底层盘自己的型号/固件**，而不是库默认的 "TalAloni" / "SCSI Disk 0"。
        /// 上层看到的就是这块盘的型号，属"保真"而非伪装（见 阶段二-iSCSI块设备形态.md §5.6）。
        /// 字段宽度是 SCSI 规定的（厂商 8 / 产品 16 / 固件 4），超长只能截断——真 SCSI 盘也一样受限。
        /// </summary>
        private void Target_OnStandardInquiry(object? sender, StandardInquiryEventArgs args)
        {
            BlockSourceInfo? info = _sourceInfo;
            if (info == null) return;

            if (info.VendorId.Length > 0) args.Data.VendorIdentification = Truncate(info.VendorId, 8);
            if (info.ProductId.Length > 0) args.Data.ProductIdentification = Truncate(info.ProductId, 16);
            if (info.FirmwareRevision.Length > 0) args.Data.ProductRevisionLevel = Truncate(info.FirmwareRevision, 4);

            if (info.ProductId.Length > 16)
            {
                LogService.DebugFile($"INQUIRY 产品串超出 16 字符已截断：“{info.ProductId}” → “{Truncate(info.ProductId, 16)}”");
            }
        }

        /// <summary>VPD 页 0x80：上报底层盘的真实序列号（库默认给的是 "00000000"）</summary>
        private void Target_OnUnitSerialNumberInquiry(object? sender, UnitSerialNumberInquiryEventArgs args)
        {
            BlockSourceInfo? info = _sourceInfo;
            if (info == null) return;
            if (info.SerialNumber.Length > 0) args.Page.ProductSerialNumber = Truncate(info.SerialNumber, 252);
        }

        /// <summary>发起程序登录：放行并记一笔（本机回环、无 CHAP，一律放行）。
        /// 这也是"iSCSI 连接成功"的信号，顺带抛给 UI 展示。</summary>
        private void Target_OnAuthorizationRequest(object? sender, AuthorizationRequestArgs args)
        {
            args.Accept = true;
            LogService.DebugFile($"发起程序登录：{args.InitiatorName}（{args.InitiatorEndPoint}）");
            OnInitiatorConnected?.Invoke(args.InitiatorName, Convert.ToString(args.InitiatorEndPoint) ?? string.Empty);

            // 手动挂载模式：登录事件就是"克隆盘应该出现了"的信号。不能在 target 工作线程上等
            // （CheckCloneDisk 最多轮询 10 秒），交给线程池；检查会顺带尝试把脱机克隆盘联机一次。
            if (!_config.EnableAutoIscsiLogin && _manualDisksBeforeMount != null &&
                Interlocked.Exchange(ref _manualCloneCheckStarted, 1) == 0)
            {
                HashSet<int> before = _manualDisksBeforeMount;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        string? problem = CheckCloneDisk(before);
                        if (problem == null)
                        {
                            LogService.DebugFile("手动挂载：克隆盘检查通过");
                        }
                        else
                        {
                            LogService.DebugFile($"手动挂载：{problem}");
                            OnCloneDiskIssue?.Invoke(problem);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"手动挂载：克隆盘检查异常（已忽略）：{ex.Message}");
                    }
                });
            }
        }

        private void Target_OnSessionTermination(object? sender, SessionTerminationArgs args)
        {
            LogService.DebugFile($"会话结束：{args.InitiatorName}（原因：{args.Reason}）");

            // 手动模式允许用户断开后再连；下一次登录要重新检查（上一次可能已把克隆盘联机）。
            if (!_config.EnableAutoIscsiLogin) Interlocked.Exchange(ref _manualCloneCheckStarted, 0);
        }

        /// <summary>
        /// 【W8.1 P0】停止时把本次会话的时延分解写一行诊断日志。
        ///
        /// 三个数是判断"瓶颈在哪"的全部依据：
        /// * **排队均** —— 发起端压进来之后、我们开始处理之前等了多久。QD1 时应接近 0；
        ///   它大说明 worker 忙不过来（并行化的收益就在这）。
        /// * **执行均** —— 从开始处理到出结果，含缓存查找、拷贝与回源。与"排队"分开看，
        ///   才知道慢在"我们的层"还是"没轮到"。
        /// * **回源均** —— 其中真正花在物理盘上的部分。执行均 ≈ 缓存工作 + 回源均×回源占比。
        ///
        /// 与 diskspd 的端到端时延对照：端到端 − 执行均 ≈ TCP 回环 + PDU 编解码 + 发送线程 + 发起端。
        /// 这个差值决定了 P2（内联快路）能把 QD1 压到多少。
        /// </summary>
        private void LogParallelSummary()
        {
            ScsiParallelTarget? shim = _targetShim;
            CachedPhysicalDisk? disk = _disk;
            if (shim == null && disk == null) return;

            try
            {
                string commands = shim == null
                    ? "命令统计：未启用并行外壳（ParallelTarget=false）"
                    : $"命令 {shim.CommandCount} 条：排队均 {shim.AverageQueueWaitMicroseconds:F1} µs" +
                      $"（峰值队列 {shim.PeakQueueDepth}），执行均 {shim.AverageExecMicroseconds:F1} µs";

                string phases = disk == null
                    ? string.Empty
                    : $"；三相 1/2/3 = {disk.AveragePhase1Microseconds:F1} / {disk.AveragePhase2Microseconds:F1}" +
                      $" / {disk.AveragePhase3Microseconds:F1} µs；回填 {disk.FilledBlocksTotal} 块" +
                      $"（放弃 {disk.StaleFillSkipsTotal}）；写回残留 {disk.PendingWriteBlocks} 块";

                string fastPath = disk == null
                    ? string.Empty
                    : $"；快路 {disk.FastPathHitsTotal} 次 / 并行读 {disk.ParallelReadsTotal} 次" +
                      $"（{disk.ParallelReadsTotal * 100.0 / Math.Max(1, shim?.CommandCount ?? 1):F1}% 的命令走并行）";

                string source = disk == null
                    ? string.Empty
                    : $"；回源 {disk.SourceReadsTotal} 次 共 {disk.SourceReadBytesTotal / 1048576.0:F1} MiB" +
                      $"，均 {disk.AverageSourceReadMicroseconds:F1} µs" +
                      $"；写源 {disk.SourceWritesTotal} 次 共 {disk.SourceWriteBytesTotal / 1048576.0:F1} MiB" +
                      $"，均 {disk.AverageSourceWriteMicroseconds:F1} µs";

                // 块级命中分布：L1 命中 / L1 未命中 / L2 命中 —— 用来判定"到底是谁在服务这些读"
                string hits = string.Empty;
                CacheStats? snapshot = null;
                if (disk != null && _cache != null)
                {
                    try
                    {
                        var s = new CacheStats();
                        _cache.FillSnapshot(s);
                        snapshot = s;
                        hits = $"；块 L1 命中 {s.L1HitBlocksTotal} / 未命中 {s.L1MissBlocksTotal}" +
                               $" / L2 命中 {s.SsdHitBlocksTotal}";
                    }
                    catch { /* 统计读不到不影响停止 */ }
                }

                // fork 侧的两个计数器：一条命令在我们这层之外还花了多少（接收解析 / 组包+发送）
                ISCSIServer? server = _server;
                string transport = server == null
                    ? string.Empty
                    : $"；接收 {server.ReceivedPduCount} 条 均 {server.AverageReceiveMicroseconds:F1} µs" +
                      $"（解析 {server.AverageParseMicroseconds:F1} / 校验 {server.AverageValidateMicroseconds:F1}" +
                      $" / 分发 {server.AverageDispatchMicroseconds:F1} / 入队 {server.AverageQueueMicroseconds:F1}）" +
                      $"；发送 {server.SentPduCount} 条 均 {server.AverageSendMicroseconds:F1} µs" +
                      $"（取响应 {server.AverageDequeueMicroseconds:F1} / 空判 {server.AveragePeekMicroseconds:F1}" +
                      $" / 组包 {server.AverageBuildMicroseconds:F1} / 送 {server.AverageSendMicroseconds:F1}）";

                LogService.DebugFile($"[W8.1 perf] {commands}{fastPath}{phases}{hits}{transport}{source}");
            }
            catch (Exception ex)
            {
                // 诊断失败绝不影响停止
                LogService.DebugFile($"停止：写并行统计时出错（已忽略）：{ex.Message}");
            }
        }

        /// <summary>库自己的日志：只落盘 Information 及以上（Warning/Error/Critical/Information）。
        /// Verbose 及以下包含"每条 SCSI 命令"那一档，落盘会淹掉账本。</summary>
        private void Server_OnLogEntry(object? sender, LogEntry entry)
        {
            if (entry.Severity > Severity.Information) return;
            LogService.DebugFile($"[iSCSI/{entry.Severity}] {entry.Message}");
        }

        private static string Truncate(string value, int maxLength)
            => value.Length <= maxLength ? value : value.Substring(0, maxLength);

        #endregion
    }

    /// <summary>
    /// 克隆盘可见性检查不通过（新出现的盘没出现 / 被判脱机 / 只读）。
    ///
    /// **专用类型**：调用方据此识别"可重试的克隆盘类失败"（整套停止再重试一次）；
    /// 其余异常一律视为不可恢复、直接终止整批启动。
    /// </summary>
    public sealed class IscsiCloneCheckException : Exception
    {
        public IscsiCloneCheckException(string message) : base(message) { }
    }

    /// <summary>
    /// 自动 iSCSI 登录失败。**不可恢复**：盘已脱机、缓存已建好，但 Windows 里看不到它。
    ///
    /// 调用方据此整批终止启动（**不**整套重试——登录失败重试一次通常还是失败），
    /// 消息里已经带上"去设置关掉自动登录 + 手动挂载"的引导。
    /// </summary>
    public sealed class IscsiAutoLoginException : Exception
    {
        public IscsiAutoLoginException(string message) : base(message) { }
    }

    /// <summary>引擎启动 / 停止的结果分类：决定 UI 怎么处理</summary>
    public enum EngineOutcome
    {
        /// <summary>成功（含"本来就在跑 / 本来就没在跑"这类无操作）</summary>
        Ok,
        /// <summary>被拒：直接提示用户即可（选错盘 / 参数不对 / 有别的程序占用连接……）</summary>
        Rejected
    }

    /// <summary>
    /// 引擎启动 / 停止的**返回值**。
    ///
    /// **为什么不抛异常**：这些是预期内的业务分支（用户选错盘、参数不对），不是"出错了"。
    /// 用异常上报会让调试器在抛出瞬间停下来（VS 默认在 CLR 异常上中断），把真正该看的异常淹没掉；
    /// 而且 <c>async void</c> 入口一旦漏 catch，还会直接进 <c>Application.ThreadException</c>。
    /// 异常只留给"真出错"（IO 失败、内存不足、库抛错、**L2 初始化失败**）。
    /// </summary>
    public sealed class EngineResult
    {
        private EngineResult(EngineOutcome outcome, string message,
            StopFailureKind failureKind = StopFailureKind.None, int connections = 0, uint logoutRc = 0,
            DrainResult? drain = null)
        {
            Outcome = outcome;
            Message = message;
            FailureKind = failureKind;
            Connections = connections;
            LogoutRc = logoutRc;
            Drain = drain;
        }

        /// <summary>结果分类（决定 UI 走哪个分支）</summary>
        public EngineOutcome Outcome { get; }

        /// <summary>给用户看的原因（已本地化）</summary>
        public string Message { get; }

        /// <summary>停止失败的具体原因（只有 <see cref="Stop"/> 会填）</summary>
        public StopFailureKind FailureKind { get; }

        /// <summary>拒绝时本机监听端口上残留的 ESTABLISHED 连接数</summary>
        public int Connections { get; }

        /// <summary>本程序自动挂载会话的登出返回码（0 = 成功或未尝试）</summary>
        public uint LogoutRc { get; }

        /// <summary>W8.2-6：本次停止的写回 drain 结果（成功停止时可能有放弃/超时信息）。</summary>
        public DrainResult? Drain { get; }

        /// <summary>是否成功</summary>
        public bool Ok => Outcome == EngineOutcome.Ok;

        /// <summary>成功（含"无需操作"）</summary>
        public static readonly EngineResult Success = new(EngineOutcome.Ok, string.Empty);

        /// <summary>成功并携带 drain 结果（W8.2-6）</summary>
        public static EngineResult SuccessWithDrain(DrainResult? drain) =>
            drain == null ? Success : new EngineResult(EngineOutcome.Ok, string.Empty, drain: drain);

        /// <summary>被拒：直接提示用户</summary>
        public static EngineResult Reject(string message) => new(EngineOutcome.Rejected, message);

        /// <summary>停止被拒：带上可区分的原因，供界面拼分支框正文</summary>
        public static EngineResult RejectStop(StopFailureKind kind, string message, int connections, uint logoutRc) =>
            new(EngineOutcome.Rejected, message, kind, connections, logoutRc);
    }

    /// <summary>停止失败的原因分类（界面据此决定正文与可选出口）</summary>
    public enum StopFailureKind
    {
        None = 0,
        /// <summary>本程序自动挂载的会话登不出去（设备仍被占用）</summary>
        InitiatorLogoutFailed = 1,
        /// <summary>另有发起程序挂着这块盘（用户手动挂的会话）</summary>
        ExternalConnections = 2,
        /// <summary>还有在途命令没结束（此时尚未关闭命令入口，什么都没动）</summary>
        InFlightBusy = 3,
        /// <summary>其他内部错误</summary>
        Internal = 4,
        /// <summary>
        /// 【W8.0】克隆卷还没写完 / 停不下来：刷写失败、卷句柄打不开、刷写超时，或静默窗口内仍有写入。
        /// 走到这里时**什么都还没动**（会话、盘、缓存全在），用户可以等写盘的程序停下来再试。
        /// </summary>
        VolumeBusy = 5,
    }

    /// <summary>W8.2-4（C-6）：正常停止的阶段（界面用 当前阶段 + 已用时 显示进度）。</summary>
    public enum StopPhase
    {
        /// <summary>确认克隆卷已写空（W8.0 停止安全门）</summary>
        CheckingVolumes = 0,
        /// <summary>登出本程序自动挂载的 iSCSI 会话</summary>
        LoggingOut = 1,
        /// <summary>等待在途命令结束</summary>
        WaitingForIdle = 2,
        /// <summary>排空写回缓冲并收尾</summary>
        Draining = 3,
    }

    /// <summary>W8.2-4（C-6）：一次停止进度（阶段 + 可选轮次）。</summary>
    public readonly struct StopProgress
    {
        public StopProgress(StopPhase phase, int round, int roundCount)
        {
            Phase = phase;
            Round = round;
            RoundCount = roundCount;
        }

        public StopPhase Phase { get; }
        public int Round { get; }
        public int RoundCount { get; }
    }
}
